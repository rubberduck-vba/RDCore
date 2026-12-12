using NSubstitute;
using RDCore.Runtime.Execution.External.Native;
using RDCore.Runtime.LanguageCore.Instructions;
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
}
