using NSubstitute;
using RDCore.Parsing;
using RDCore.Runtime.Execution.External.Native;
using RDCore.Runtime.LanguageCore.Instructions;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Semantics;

namespace RDCore.Tests.Runtime.Execution;

/// <summary>
/// Whether a session's trusted libraries may run in the process that runs the program is decided once, at its first trusted call: a session that gave
/// the program an address of its own before then keeps the external host, whatever code it holds then.
/// </summary>
[TestClass]
public sealed class SessionTrustedLibrariesTests
{
    private static readonly IReadOnlyDictionary<SemanticId, InstructionList> NoCode = new Dictionary<SemanticId, InstructionList>();

    private static IRuntimeSession Session()
    {
        var session = Substitute.For<IRuntimeSession>();
        session.Environment.Returns(new RuntimeEnvironmentProfile(Is64Bit: System.Environment.Is64BitProcess, 0, 1252, false));
        session.Symbols.Scopes.Returns(ScopeTreeBuilder.Build([], Substitute.For<IProjectVisibility>()));
        return session;
    }

    [TestMethod]
    public void ASessionThatGaveAnAddress_KeepsTheExternalHost_NamingWhatGaveIt()
    {
        var session = Session();

        SessionTrustedLibraries.AddressGiven(session, "StrPtr");
        SessionTrustedLibraries.AddressGiven(session, "VarPtr");

        Assert.AreEqual((TrustedDeclareHostReason.GivesAnAddress, "StrPtr"), SessionTrustedLibraries.Of(session).Decide(session, NoCode));
    }

    [TestMethod]
    public void ASessionThatGaveNoAddress_MayRunItsTrustedLibrariesInProcess()
    {
        var session = Session();

        Assert.IsNull(SessionTrustedLibraries.Of(session).Decide(session, NoCode));
    }

    // a library loaded in this process stays loaded: an address given after the decision does not move the session's libraries.
    [TestMethod]
    public void TheDecision_IsKeptForTheSession()
    {
        var session = Session();
        var libraries = SessionTrustedLibraries.Of(session);
        Assert.IsNull(libraries.Decide(session, NoCode));

        SessionTrustedLibraries.AddressGiven(session, "VarPtr");

        Assert.IsNull(libraries.Decide(session, NoCode));
    }

    // a procedure of the session, parsed and lowered from its source as the session's bodies are, with no workspace and no scope for it to be bound in.
    private static IReadOnlyDictionary<SemanticId, InstructionList> BodiesOf(params string[] body)
    {
        var uri = new Uri("file:///c:/ws/Mod1.bas");
        var parse = new ModuleParser().Parse(uri, $"Sub Foo()\r\n{string.Join("\r\n", body)}\r\nEnd Sub\r\n");
        Assert.IsTrue(parse.IsSuccess, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));
        var member = parse.SyntaxTree!.Children.OfType<MemberDeclarationNode>().Single();
        var lowered = InstructionListLowering.Lower(new StatementBlock([.. member.Children]), new InstructionLoweringOptions());
        Assert.IsEmpty(lowered.Errors);
        return new Dictionary<SemanticId, InstructionList> { [new SemanticId(new Uri("file:///c:/ws/Mod1.bas#Mod1.Foo"))] = lowered.InstructionList };
    }

    // today WhyExternal keeps the libraries of a session whose code gives an address in the external host, so no such session is in address mode, whatever
    // its libraries and the host allow: this expectation changes with that clause.
    [TestMethod]
    [DataRow("Dim n As Long: n = VarPtr(n)", "VarPtr")]
    [DataRow("Dim n As Long: Select Case 1: Case VarPtr(n): End Select", "VarPtr")]
    [DataRow("Dim s As String: Dim p As LongPtr: p = StrPtr(s)", "StrPtr")]
    [DataRow("Dim p As LongPtr: p = Bar(AddressOf Foo)", "AddressOf")]
    public void ASessionWhoseCodeGivesAnAddress_WithItsLibrariesInProcess_IsNotInAddressMode(string statements, string site)
    {
        var session = Session();
        var bodies = BodiesOf(statements.Split(": "));

        Assert.IsFalse(SessionTrustedLibraries.GivesProcessAddresses(session, bodies, librariesInProcess: true));
        Assert.AreEqual((TrustedDeclareHostReason.GivesAnAddress, site), SessionTrustedLibraries.WhyExternal(session, bodies), "what keeps it out");
    }

    [TestMethod]
    public void ASessionWhoseCodeGivesNoAddress_IsNotInAddressMode()
    {
        var session = Session();
        var bodies = BodiesOf("Dim n As Long", "n = 1");

        Assert.IsNull(SessionTrustedLibraries.WhyExternal(session, bodies));
        Assert.IsFalse(SessionTrustedLibraries.GivesProcessAddresses(session, bodies, librariesInProcess: true));
    }
}
