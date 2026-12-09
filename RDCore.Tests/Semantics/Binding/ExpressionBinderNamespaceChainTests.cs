using NSubstitute;
using RDCore.Runtime.LanguageCore.Binding;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.Runtime.LanguageCore.Static.Abstract;
using RDCore.Runtime.LanguageCore.Symbols;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;

namespace RDCore.Tests.Semantics.Binding;

/// <summary>
/// The binder and a member access chain whose owners are namespaces (MS-VBAL §5.6.12): each level is classified from what its owner was
/// classified as, and the chain below it is not resolved again.
/// </summary>
[TestClass]
public sealed class ExpressionBinderNamespaceChainTests
{
    private static readonly Uri Root = new("file://rdcore-test");
    private static readonly SourceRange R = SourceRange.Empty;
    private int _nodes;

    private SyntaxNodeId NextId() => new(TestUri.TestModuleUri().AbsolutePath, [++_nodes]);

    private SimpleNameExpressionNode NameOf(string identifier) => new(NextId(), TestLocations.TestLocation, identifier);

    private MemberAccessExpressionNode AccessOf(ExpressionNode owner, string member) => new(NextId(), TestLocations.TestLocation, owner, NameOf(member));

    // Enclosing.Enclosing. ... .Enclosing.Module1.Count, each Enclosing a member of the enclosing project (MS-VBAL §5.6.12), the outermost one a name.
    private (ExpressionNode Expression, ExpressionNode[] Levels) ChainOf(int projects)
    {
        ExpressionNode current = NameOf("Enclosing");
        var levels = new List<ExpressionNode> { current };
        foreach (var member in Enumerable.Repeat("Enclosing", projects - 1).Concat(["Module1", "Count"]))
        {
            current = AccessOf(current, member);
            levels.Add(current);
        }

        return (current, [.. levels]);
    }

    private static (StaticEvaluationContext Context, ISymbolResolver Resolver, VBModuleFieldVariableMemberSymbol Count) ContextOfChain()
    {
        var project = new VBProjectSymbol(Root, "Enclosing");
        var module = new VBStandardModuleSymbol(Root, Root, "Module1");
        var count = new VBModuleFieldVariableMemberSymbol(Root, module.Uri, "Count", ScopeKind.Module, VBLongType.TypeInfo, R, R, AccessModifier.Public);
        var tree = ProjectVisibility.ScopeTreeOf([module]);

        var resolver = Substitute.For<ISymbolResolver>();
        resolver.ResolveValue("Enclosing", ScopeKind.Local, Arg.Any<Uri>()).Returns(SymbolResolutionResult.Resolved(project));
        resolver.ResolveMember(project, "Enclosing", Arg.Any<Uri>()).Returns(SymbolResolutionResult.Resolved(project));
        resolver.ResolveMember(project, "Module1", Arg.Any<Uri>()).Returns(SymbolResolutionResult.Resolved(module));
        resolver.ResolveMember(module, "Count", Arg.Any<Uri>()).Returns(SymbolResolutionResult.Resolved(count));
        return (new StaticEvaluationContext(resolver, tree.ScopeFor(module.Uri)) { Evaluations = new ExpressionEvaluations() }, resolver, count);
    }

    // the levels recorded from the root out, as an evaluation records an operand before the expression that has it.
    private static ExpressionBindings Bound(StaticEvaluationContext context, ExpressionNode[] levels)
    {
        var bindings = new ExpressionBindings();
        foreach (var level in levels)
        {
            bindings.Record(context, level, StaticSemanticsEvaluationResult.Success(VBUnknownType.TypeInfo));
        }

        return bindings;
    }

    private int MembersResolvedBinding(int projects)
    {
        var (context, resolver, _) = ContextOfChain();
        var (_, levels) = ChainOf(projects);

        Bound(context, levels);

        return resolver.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(ISymbolResolver.ResolveMember));
    }

    [TestMethod]
    public void AChainOfNamespaces_ResolvesEachLevelOnce_AndNotTheChainBelowItAgain()
    {
        var shorter = MembersResolvedBinding(6);
        var longer = MembersResolvedBinding(12);

        // a chain twice as deep costs twice as much: what resolved the chain again at each level cost four times as much.
        Assert.IsTrue(longer <= 2 * shorter, $"{shorter} members resolved for a chain of 6 projects, {longer} for a chain of 12");
    }

    // v.c.c.c. ... : members of a Variant variable, each level asked whether its owner is a namespace before it is evaluated as a value.
    private int NamesResolvedEvaluatingValueChain(int levels)
    {
        var module = new VBStandardModuleSymbol(Root, Root, "Module1");
        var field = new VBModuleFieldVariableMemberSymbol(Root, module.Uri, "v", ScopeKind.Module, VBVariantType.TypeInfo, R, R, AccessModifier.Public);
        var tree = ProjectVisibility.ScopeTreeOf([module]);
        var resolver = Substitute.For<ISymbolResolver>();
        resolver.ResolveValue("v", ScopeKind.Local, Arg.Any<Uri>()).Returns(SymbolResolutionResult.Resolved(field));
        var context = new StaticEvaluationContext(resolver, tree.ScopeFor(module.Uri));
        ExpressionNode expression = NameOf("v");
        for (var level = 0; level < levels; level++)
        {
            expression = AccessOf(expression, "c");
        }

        ExpressionStaticSemanticsEvaluator.Evaluate(context, expression);

        return resolver.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(ISymbolResolver.ResolveValue));
    }

    [TestMethod]
    public void EvaluatingAChainOfMembers_ClassifiesEachOwnerFromItsOwn_AndNotTheChainBelowItAgain()
    {
        var shorter = NamesResolvedEvaluatingValueChain(6);
        var longer = NamesResolvedEvaluatingValueChain(12);

        Assert.IsTrue(longer <= 2 * shorter, $"{shorter} names resolved for a chain of 6 members, {longer} for a chain of 12");
    }

    [TestMethod]
    public void AMemberOfTheLastNamespaceOfAChain_IsBoundToTheMember()
    {
        var (context, _, count) = ContextOfChain();
        var (expression, levels) = ChainOf(3);

        var node = Bound(context, levels).NodeOf(expression);

        var bound = Assert.IsInstanceOfType<BoundQualifiedName>(node);
        Assert.AreSame(count, bound.Member);
    }
}
