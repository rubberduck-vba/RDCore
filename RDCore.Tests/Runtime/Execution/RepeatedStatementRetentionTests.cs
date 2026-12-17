using NSubstitute;
using RDCore.Parsing;
using RDCore.Runtime.Execution;
using RDCore.Runtime.LanguageCore.Instructions;
using RDCore.Runtime.LanguageCore.StdLib;
using RDCore.Runtime.Semantics;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;

namespace RDCore.Tests.Runtime.Execution;

/// <summary>
/// What the evaluator keeps of a statement - the bound trees of its expressions, how the arguments of its calls map to parameters - is kept once, however
/// often the statement runs. A statement that gives the evaluator a node or a list made for the occasion is a new one to it each time: it is decided again,
/// and what is kept of each run stays until the program ends.
/// </summary>
[TestClass]
[TestCategory("RD-VBAL §5.0.3 Semantic Analysis")]
public sealed class RepeatedStatementRetentionTests
{
    private static readonly Uri Root = new("file://rdcore-test");
    private static readonly SourceRange R = SourceRange.Empty;

    private sealed class Provider(IEnumerable<Symbol> symbols) : ISymbolProvider
    {
        public IEnumerable<Symbol> ProvideSymbols() => symbols;
    }

    private static InstructionList Lower(params string[] procedureBody) => Lower(1, procedureBody);

    // the body written copies times, one after another: each copy's nodes are its own.
    private static InstructionList Lower(int copies, params string[] procedureBody)
    {
        var parse = new ModuleParser().Parse(new Uri("file:///c:/ws/Mod1.bas"), $"Sub Foo()\r\n{string.Join("\r\n", procedureBody)}\r\nEnd Sub\r\n");
        Assert.IsTrue(parse.IsSuccess, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));

        return InstructionListLowering.Lower(new StatementBlock([.. Enumerable.Repeat(
            parse.SyntaxTree!.Children.OfType<MemberDeclarationNode>().Single().Children, copies).SelectMany(body => body.Select(node => node with { }))])).InstructionList;
    }

    // a class with a default member Item(Key), a property Size with a Let, one Other with a Set, an event Changed(Value), and a Sub Go that is the statement:
    // Main calls it on an object of its own, that many times.
    private static (int ArgumentSites, int BoundExpressions) KeptAfter(int runs, string statement, int copies = 1)
    {
        var bodies = new Dictionary<SemanticId, InstructionList>();
        var own = new VBClassModuleSymbol(Root, Root, "Own");
        var type = VBClassType.FromClassModule(own);

        static VBParameterSymbol[] Parameters(VBTypeMemberSymbol member, string name, VBType type)
            => [VBParameterSymbol.ImplicitMe(Root, member.Uri, R), new VBParameterSymbol(Root, member.Uri, name, R, R, ParameterKind.ExplicitByVal, type)];

        var get = new VBPropertyGetMemberSymbol(Root, own.Uri, ScopeKind.Instance, "Item", R, R, AccessModifier.Public);
        var item = (VBTypeMemberSymbol)(get with { ResolvedType = VBStringType.TypeInfo, Parameters = [.. Parameters(get, "Key", VBStringType.TypeInfo)] })
            .With(SymbolProperties.UserMemId, WellKnownDispIds.Value);
        var size = new VBPropertyLetMemberSymbol(
            Root, own.Uri, "Size", ScopeKind.Instance, SymbolKindExt.Property, VBVoidType.TypeInfo, R, R, AccessModifier.Public);
        size = size with { Parameters = [.. Parameters(size, "Value", VBLongType.TypeInfo)] };
        var other = new VBPropertySetMemberSymbol(
            Root, own.Uri, "Other", ScopeKind.Instance, SymbolKindExt.Property, VBVoidType.TypeInfo, R, R, AccessModifier.Public);
        other = other with { Parameters = [.. Parameters(other, "Value", type)] };
        var changed = new VBEventMemberSymbol(Root, own.Uri, "Changed", ScopeKind.Instance, R, R, AccessModifier.Public);
        changed = changed with { Parameters = [new VBParameterSymbol(Root, changed.Uri, "Value", R, R, ParameterKind.ExplicitByVal, VBLongType.TypeInfo)] };
        var go = new VBProcedureMemberSymbol(
            Root, own.Uri, "Go", ScopeKind.Instance, SymbolKindExt.Procedure, VBVoidType.TypeInfo, R, R, AccessModifier.Public);
        go = go with { Parameters = [VBParameterSymbol.ImplicitMe(Root, go.Uri, R)] };
        (bodies[item.SemanticId], bodies[size.SemanticId], bodies[other.SemanticId], bodies[go.SemanticId])
            = (Lower("Item = Key"), Lower(), Lower(), Lower(copies, statement));
        own = own with { Members = [item, size, other, changed, go], DefaultInterfaceMembers = [item, size, other, go] };

        var module = new VBStandardModuleSymbol(Root, Root, "Module1");
        var main = new VBProcedureMemberSymbol(
            Root, module.Uri, "Main", ScopeKind.Module, SymbolKindExt.Procedure, VBVoidType.TypeInfo, R, R, AccessModifier.Public);
        main = main with
        {
            Locals = [new VBLocalVariableSymbol(main.Uri, main.Uri, "o", ScopeKind.Local, R, R, ResolvedType: VBClassType.FromClassModule(own))],
        };
        bodies[main.SemanticId] = Lower("Set o = New Own", "o.Go");

        var session = RuntimeSessionComposer.Compose(new RuntimeEnvironmentProfile(Is64Bit: true, 0, 1252, false), [],
            [new StdLibSymbolProvider(Root, true), new Provider([module, own, item, size, other, changed, go, main])], output: new RuntimeOutputBuffer());
        var pipeline = RuntimeExecutionPipeline.Create(session, bodies, Substitute.For<IErrorDetailsRecorder>());
        for (var run = 0; run < runs; run++)
        {
            var outcome = pipeline.Invoker.Invoke(main, session.Symbols.Resolver, []);
            Assert.IsTrue(outcome.IsSuccess, $"{outcome.ErrorInfo?.Description} (internal error: {outcome.IsInternalError})");
        }

        return (pipeline.Expressions.ArgumentSites, pipeline.Expressions.BoundExpressions);
    }

    [TestMethod]
    [DataRow("RaiseEvent Changed(7)", DisplayName = "an event raised with an argument (MS-VBAL 5.4.2.20)")]
    [DataRow("Debug.Print Me!Name", DisplayName = "a dictionary access (MS-VBAL 5.6.14)")]
    [DataRow("Size = 5", DisplayName = "a property of the class's own, let-assigned by its name (MS-VBAL 5.4.3.8)")]
    [DataRow("Set Other = Me", DisplayName = "a property of the class's own, Set by its name (MS-VBAL 5.4.3.9)")]
    public void AStatement_IsKeptOnce_HoweverOftenItRuns(string statement)
    {
        var once = KeptAfter(1, statement);

        Assert.IsGreaterThan(0, once.ArgumentSites, "the statement makes a call whose arguments are mapped");
        Assert.AreEqual(once, KeptAfter(20, statement));
    }

    // a program of more call sites than the evaluator remembers runs the others all the same, and nothing more is kept for them.
    [TestMethod]
    public void TheCallSitesKept_AreNoMoreThanTheLimit()
    {
        var kept = KeptAfter(1, "RaiseEvent Changed(7)", RuntimeExpressionEvaluator.MaxArgumentSites + 1);

        Assert.AreEqual(RuntimeExpressionEvaluator.MaxArgumentSites, kept.ArgumentSites);
    }
}
