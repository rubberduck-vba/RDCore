using NSubstitute;
using RDCore.Runtime.LanguageCore.Flow;
using RDCore.Runtime.LanguageCore.Static.Abstract;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Runtime.Execution;

/// <summary>
/// What cannot be told apart from the VBA library's VarPtr, StrPtr or ObjPtr counts as one: a name of the three that has no scope to be bound in, or that
/// binds to nothing, keeps a session's trusted libraries in the external host.
/// </summary>
[TestClass]
public sealed class SessionAddressSitesTests
{
    private static SimpleNameExpressionNode NameOf(string identifier)
        => new(new(TestUri.TestModuleUri().AbsolutePath, [60]), TestLocations.TestLocation, identifier);

    [TestMethod]
    [DataRow("varptr", "VarPtr")]
    [DataRow("StrPtr", "StrPtr")]
    [DataRow("Other", null)]
    public void AName_WithNoScopeToBeBoundIn_CountsAsTheFunctionItNames(string written, string? expected)
        => Assert.AreEqual(expected, SessionAddressSites.FirstIn(NameOf(written), context: null));

    [TestMethod]
    public void AName_ThatBindsToNothing_CountsAsTheFunctionItNames()
    {
        var resolver = Substitute.For<ISymbolResolver>();
        var context = new StaticEvaluationContext(resolver, new LexicalScope(StaticSymbol.GlobalUri, LexicalScopeKind.Global, parent: null, []));

        Assert.AreEqual("ObjPtr", SessionAddressSites.FirstIn(NameOf("ObjPtr"), context));
        resolver.ReceivedWithAnyArgs().ResolveValue(default(string)!, default, default!);
    }

    // MS-VBAL §5.4.2.20: the name after RaiseEvent is an event's; its arguments are evaluated.
    [TestMethod]
    [DataRow("StrPtr", "Other", null, DisplayName = "an event named like the function")]
    [DataRow("Other", "StrPtr", "StrPtr", DisplayName = "an argument that names it")]
    public void ARaiseEvent_CountsAsTheFunctionItsArgumentsName(string raised, string argument, string? expected)
    {
        var raise = new KeywordStatementNode(
            new(TestUri.TestModuleUri().AbsolutePath, [61]), TestLocations.TestLocation, Tokens.RaiseEvent, [NameOf(raised), NameOf(argument)]);

        Assert.AreEqual(expected, FlowSymbols.ExpressionsOf(raise).OfType<SimpleNameExpressionNode>()
            .Select(name => SessionAddressSites.FirstIn(name, context: null)).FirstOrDefault(name => name is not null));
    }
}
