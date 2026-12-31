using RDCore.LanguageServer.Symbols;
using RDCore.Parsing;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.Runtime.LanguageCore.Static;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using RDCore.Symbols;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Tests.Semantics.Static;

/// <summary>
/// What a class module may declare about events (<strong>MS-VBAL §5.2.4.3</strong>, <strong>§5.2.3.1.2</strong>,
/// <strong>§5.3.1.8</strong>), checked on the symbols real source builds.
/// </summary>
/// <remarks>
/// <c>Source</c> declares <c>Event Changed(ByVal Value As Long)</c> and <c>Event Bump(ByRef Count As Long)</c>; each test
/// brings the class module <c>Sink</c> it checks.
/// </remarks>
[TestClass]
[TestCategory("MS-VBAL 5.3.1.8 Event Handler Declarations")]
public sealed class ClassModuleEventSemanticsTests
{
    private static readonly Uri Root = new("file://rdcore-test");

    private static Uri ModuleUri(string name) => new UriBuilder(Root) { Fragment = name }.Uri;

    private static (Uri Uri, ModuleType ModuleType, ModuleParseResult Parse) Class(string name, string body)
        => (ModuleUri(name), ModuleType.ClassModule, new ModuleParser().Parse(
            new Uri($"file:///c:/ws/{name}.cls"), $"Attribute VB_Name = \"{name}\"\r\n{body}"));

    private const string Source = "Public Event Changed(ByVal Value As Long)\r\nPublic Event Bump(ByRef Count As Long)\r\n";

    private static ImmutableArray<VBCompileErrorInfo> Check(string sinkBody, string name = "Sink")
    {
        var resolver = WorkspaceSymbolResolver.Compose(
            Root, [Class("Source", Source), Class("Silent", "Public Sub Quiet()\r\nEnd Sub\r\n"), Class(name, sinkBody)], new IntrinsicSymbolResolver(), true);
        var module = Assert.IsInstanceOfType<VBClassModuleSymbol>(resolver.ResolveType(name, ScopeKind.Global, ModuleUri(name)).Symbol);
        // every handler that does not match is refused here, as one with code in it is.
        return [.. ClassModuleEventSemantics.Evaluate(module, resolver), .. ClassModuleEventSemantics.CheckHandlers(module, resolver, designer: null, _ => true)];
    }

    private static void AssertOnly(VBCompileErrorId expected, ImmutableArray<VBCompileErrorInfo> errors)
        => Assert.AreEqual(expected, errors.Single().VBCompileErrorId, string.Join("; ", errors.Select(error => error.Verbose)));

    #region Event declarations

    [TestMethod]
    public void AValidSink_HasNoErrors()
        => Assert.IsEmpty(Check(
            "Private WithEvents Src As Source\r\n" +
            "Private Sub Src_Changed(ByVal Value As Long)\r\nEnd Sub\r\n" +
            "Private Sub Src_Bump(ByRef Count As Long)\r\nEnd Sub\r\n"));

    [TestMethod]
    public void AnEventNameWithAnUnderscore_IsInvalid()
        => AssertOnly(VBCompileErrorId.InvalidEventName, Check("Public Event Bad_Name()\r\n"));

    [TestMethod]
    public void AnEventDeclaredTwice_IsADuplicateDeclaration()
        => AssertOnly(VBCompileErrorId.DuplicateDeclaration, Check("Public Event Moved()\r\nEvent MOVED(ByVal X As Long)\r\n"));

    #endregion

    #region WithEvents variables

    [TestMethod]
    public void AWithEventsVariable_OfAClassWithEvents_IsValid()
        => Assert.IsEmpty(Check("Private WithEvents Src As Source\r\n"));

    [TestMethod]
    public void AWithEventsVariable_AsObject_IsInvalid()
        => AssertOnly(VBCompileErrorId.InvalidWithEventsType, Check("Private WithEvents Src As Object\r\n"));

    [TestMethod]
    public void AWithEventsVariable_AsAnIntrinsicType_IsInvalid()
        => AssertOnly(VBCompileErrorId.InvalidWithEventsType, Check("Private WithEvents Src As Long\r\n"));

    [TestMethod]
    public void AWithEventsVariable_OfAClassWithNoEvents_IsInvalid()
        => AssertOnly(VBCompileErrorId.InvalidWithEventsType, Check("Private WithEvents Src As Silent\r\n"));

    [TestMethod]
    public void AWithEventsVariable_OfTheClassThatContainsIt_IsInvalid()
        => AssertOnly(VBCompileErrorId.InvalidWithEventsType, Check("Public Event Moved()\r\nPrivate WithEvents Me2 As Sink\r\n"));

    [TestMethod]
    public void AWithEventsVariable_OfATypeThatIsNotKnown_IsNotReported()
        // nothing says it is wrong: it is not resolved, which is not the same thing.
        => Assert.IsEmpty(Check("Private WithEvents Src As Missing\r\n"));

    #endregion

    #region Handlers

    [TestMethod]
    public void AHandlerNamedInAnotherCase_IsCheckedAsAHandler()
        => AssertOnly(VBCompileErrorId.InvalidEventHandler, Check(
            "Private WithEvents Src As Source\r\n" +
            "Private Function SRC_changed(ByVal Value As Long)\r\nEnd Function\r\n"));

    [TestMethod]
    public void AHandlerThatIsAFunction_IsInvalid()
        => AssertOnly(VBCompileErrorId.InvalidEventHandler, Check(
            "Private WithEvents Src As Source\r\nPrivate Function Src_Changed(ByVal Value As Long) As Long\r\nEnd Function\r\n"));

    [TestMethod]
    public void AHandlerThatIsAPropertyLet_IsInvalid()
        => AssertOnly(VBCompileErrorId.InvalidEventHandler, Check(
            "Private WithEvents Src As Source\r\nPublic Property Let Src_Changed(ByVal Value As Long)\r\nEnd Property\r\n"));

    [TestMethod]
    public void AHandlerWithTooFewParameters_IsInvalid()
        => AssertOnly(VBCompileErrorId.InvalidEventHandler, Check("Private WithEvents Src As Source\r\nPrivate Sub Src_Changed()\r\nEnd Sub\r\n"));

    [TestMethod]
    public void AHandlerWithTooManyParameters_IsInvalid()
        => AssertOnly(VBCompileErrorId.InvalidEventHandler, Check(
            "Private WithEvents Src As Source\r\nPrivate Sub Src_Changed(ByVal Value As Long, ByVal More As Long)\r\nEnd Sub\r\n"));

    [TestMethod]
    public void AHandlerParameterOfAnotherType_IsInvalid()
        => AssertOnly(VBCompileErrorId.InvalidEventHandler, Check(
            "Private WithEvents Src As Source\r\nPrivate Sub Src_Changed(ByVal Value As String)\r\nEnd Sub\r\n"));

    [TestMethod]
    public void AHandlerParameterOfAnotherMechanism_IsInvalid()
        => AssertOnly(VBCompileErrorId.InvalidEventHandler, Check(
            "Private WithEvents Src As Source\r\nPrivate Sub Src_Changed(ByRef Value As Long)\r\nEnd Sub\r\n"));

    [TestMethod]
    public void AHandlerParameterThatIsOptional_IsInvalid()
        => AssertOnly(VBCompileErrorId.InvalidEventHandler, Check(
            "Private WithEvents Src As Source\r\nPrivate Sub Src_Changed(Optional ByVal Value As Long)\r\nEnd Sub\r\n"));

    [TestMethod]
    [DataRow("Public Property Get Src_Changed() As Long\r\nEnd Property\r\n", DisplayName = "a Property Get")]
    [DataRow("Private Src_Changed As Long\r\n", DisplayName = "a variable")]
    public void AMemberNamedForAnEventThatIsNoProcedure_IsNoHandler(string member)
        => Assert.IsEmpty(Check("Private WithEvents Src As Source\r\n" + member));

    // the shape a control's type library gives them, whatever their names.
    [TestMethod]
    [DataRow("ByVal Button As Integer, ByVal Shift As Integer, ByVal x As Long, ByVal y As Long", true, DisplayName = "a ListView's mouse event")]
    [DataRow("KeyCode As Integer, ByVal Shift As Integer", true, DisplayName = "a ListView's key event")]
    [DataRow("ByVal Button As Long, ByVal Shift As Long, ByVal x As Long, ByVal y As Long", false, DisplayName = "a Chart's mouse event")]
    [DataRow("Button As Integer, Shift As Integer, X As Single, Y As Single", false, DisplayName = "all by reference")]
    [DataRow("ByVal Percent As Integer", false, DisplayName = "one Integer")]
    [DataRow("", false, DisplayName = "no parameters")]
    public void AMouseOrKeyEvent_IsToldByItsFirstTwoParameters(string parameters, bool expected)
    {
        var resolver = WorkspaceSymbolResolver.Compose(Root, [Class("Raiser", $"Public Event Raised({parameters})\r\n")], new IntrinsicSymbolResolver(), true);
        var raiser = Assert.IsInstanceOfType<VBClassModuleSymbol>(resolver.ResolveType("Raiser", ScopeKind.Global, ModuleUri("Raiser")).Symbol);

        Assert.AreEqual(expected, ClassModuleEventSemantics.IsAMouseOrKeyEvent(raiser.Events.Single()));
    }

    [TestMethod]
    public void AHandlerMayRenameItsParameters_AndLeaveTheMechanismImplicit()
        // MS-VBAL §5.3.1.8: the parameters can differ in name and in whether the mechanism is written out.
        => Assert.IsEmpty(Check(
            "Private WithEvents Src As Source\r\n" +
            "Private Sub Src_Bump(Total As Long)\r\nEnd Sub\r\n" +
            "Private Sub Src_Changed(ByVal Other As Long)\r\nEnd Sub\r\n"));

    [TestMethod]
    public void AProcedureNamedForAVariableButNotForAnEventOfIt_IsNoHandler()
        => Assert.IsEmpty(Check("Private WithEvents Src As Source\r\nPrivate Sub Src_Other(ByVal Anything As String)\r\nEnd Sub\r\n"));

    [TestMethod]
    public void AProcedureNamedForAVariableThatIsNotWithEvents_IsNoHandler()
        => Assert.IsEmpty(Check("Private Plain As Source\r\nPrivate Sub Plain_Changed()\r\nEnd Sub\r\n"));

    // a procedure that counts how often its name is read.
    private sealed record class CountedProcedure : VBProcedureMemberSymbol
    {
        private readonly StrongBox<int> _reads;

        public CountedProcedure(VBProcedureMemberSymbol procedure, StrongBox<int> reads) : base(procedure)
        {
            _reads = reads;
        }

        public override string Name
        {
            get
            {
                _reads.Value++;
                return base.Name;
            }
        }
    }

    [TestMethod]
    public void TheProceduresOfAClass_AreNotReadAgain_ForEachEventOfEachVariable()
    {
        var events = string.Concat(Enumerable.Range(0, 20).Select(index => $"Public Event Raised{index}()\r\n"));
        var variables = string.Concat(Enumerable.Range(0, 10).Select(index => $"Private WithEvents Src{index} As Raiser\r\n"));
        var procedures = string.Concat(Enumerable.Range(0, 10).Select(index => $"Private Sub Src{index}_Raised{index}()\r\nEnd Sub\r\nPrivate Sub Other{index}()\r\nEnd Sub\r\n"));
        var resolver = WorkspaceSymbolResolver.Compose(Root, [Class("Raiser", events), Class("Sink", variables + procedures)], new IntrinsicSymbolResolver(), true);
        var sink = Assert.IsInstanceOfType<VBClassModuleSymbol>(resolver.ResolveType("Sink", ScopeKind.Global, ModuleUri("Sink")).Symbol);
        var reads = new StrongBox<int>();
        sink = sink with { Members = [.. sink.Members.Select(member => member is VBProcedureMemberSymbol procedure ? new CountedProcedure(procedure, reads) : member)] };

        reads.Value = 0;
        var handlers = ClassModuleEventSemantics.HandlersIn(sink, resolver, designer: null).ToList();

        Assert.HasCount(10, handlers);
        // 20 procedures, once or twice each; one look at each for each of the 200 events would be 4,000.
        Assert.IsInRange(20, 60, reads.Value);
    }

    [TestMethod]
    public void EachInvalidHandler_IsReportedOnItsOwn()
    {
        var errors = Check(
            "Private WithEvents Src As Source\r\n" +
            "Private Sub Src_Changed()\r\nEnd Sub\r\n" +
            "Private Sub Src_Bump(ByVal Count As Long)\r\nEnd Sub\r\n");

        Assert.HasCount(2, errors);
        Assert.IsTrue(errors.All(error => error.VBCompileErrorId == VBCompileErrorId.InvalidEventHandler));
    }

    #endregion
}
