using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.CompiledDirectCallTests;
using static RDCore.Tests.Cli.CompiledErrorHandlingTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// An object lives for as long as one of its members runs (<strong>MS-VBAL §5.3.1.10</strong>), however the last variable that held it lets go of it
/// meanwhile: its <c>Class_Terminate</c> runs once, after the member's last statement, and the member reads and writes its fields until then.
/// </summary>
[TestClass]
public sealed class CompiledMemberHoldTests
{
    // what the program does is kept as text and printed at the end, not printed as it goes. Lost has a member for each way its last reference goes; each
    // notes its field after, so an object let go of too early notes another number, or Class_Terminate's note out of its place.
    private static readonly (string Name, string Source)[] Classes =
    [
        ("IRun", ModuleWorkspace.ClassModule("IRun", "Option Explicit",
            "Public Function Run(ByVal N As Long) As Long",
            "End Function")),
        ("Lost", ModuleWorkspace.ClassModule("Lost",
            "Attribute VB_PredeclaredId = True",
            "Option Explicit",
            "Implements IRun",
            "Public Id As Long",
            "Public Event Gone(ByVal N As Long)",
            "Public Function Direct(ByVal N As Long) As Long",
            "    Set Holder = Nothing",
            "    Id = Id + N",
            "    Note 1, Id",
            "    Direct = Id",
            "End Function",
            "Public Function Siblings(ByVal N As Long) As Long",
            "    If N = 0 Then Siblings = Direct(1) Else Siblings = Siblings(N - 1) + 10",
            "    Note 2, Id",
            "End Function",
            "Private Function IRun_Run(ByVal N As Long) As Long",
            "    Holder.Forget",
            "    Note 3, Id + N",
            "    IRun_Run = Id",
            "End Function",
            "Public Sub Forget()",
            "    Set Holder = Nothing",
            "    Set Runner = Nothing",
            "End Sub",
            "Public Function Remove(ByVal N As Long) As Long",
            "    Set Holder = Nothing",
            "    Kept.Remove N",
            "    Note 4, Id",
            "    Remove = Id",
            "End Function",
            "Public Function Tell(ByVal N As Long) As Long",
            "    Set Holder = Nothing",
            "    RaiseEvent Gone(N)",
            "    Note 5, Id",
            "    Tell = Id",
            "End Function",
            "Public Function Again(ByVal N As Long) As Long",
            "    Set Holder = Nothing",
            "    Set Holder = Me",
            "    Set Holder = Nothing",
            "    Note 6, Id + N",
            "    Again = Id",
            "End Function",
            "Public Function Handled(ByVal N As Long) As Long",
            "    On Error Resume Next",
            "    Set Holder = Nothing",
            "    Err.Raise 1000 + N",
            "    Note 7, Err.Number + Id",
            "    Handled = Id",
            "End Function",
            "Public Function Failing(ByVal N As Long) As Long",
            "    Set Holder = Nothing",
            "    Id = Id + 1",
            "    Err.Raise 1000 + N",
            "End Function",
            "Public Function InLocal(ByVal N As Long) As Long",
            "    Dim Mine As Lost",
            "    Set Mine = Me",
            "    Set Holder = Nothing",
            "    Note 8, Mine.Id + N",
            "    InLocal = Id",
            "End Function",
            "Public Function Calling(ByVal N As Long) As Long",
            "    Calling = Other.CalledBack(Id) + N",
            "    Note 9, Id",
            "End Function",
            "Public Function CalledBack(ByVal N As Long) As Long",
            "    If Not Holder Is Nothing Then CalledBack = Holder.Direct(N)",
            "    Set Other = Nothing",
            "    Note 10, Id",
            "End Function",
            "Public Sub Taking(ByVal Given As Lost)",
            "    Set Holder = Nothing",
            "    Note 11, Given.Id",
            "End Sub",
            "Private Sub Closing(ByVal N As Long)",
            "    Note N, Id",
            "End Sub",
            "Private Sub Class_Terminate()",
            "    Closing 99",
            "End Sub")),
        // a class with no Class_Terminate, whose record compiled code Sets by itself: the object each half of a pair holds is let go of with nothing else of
        // the program looking at the stack.
        ("Half", ModuleWorkspace.ClassModule("Half", "Option Explicit",
            "Private Type State",
            "    Id As Long",
            "    Partner As Half",
            "End Type",
            "Private this As State",
            "Public Sub Join(ByVal Other As Half, ByVal Id As Long)",
            "    this.Id = Id",
            "    Set this.Partner = Other",
            "End Sub",
            "Public Sub Cut()",
            "    Set this.Partner = Nothing",
            "End Sub",
            "Public Function Number() As Long",
            "    Number = this.Id",
            "End Function",
            "Public Function Ask(ByVal How As Long) As Long",
            "    Ask = this.Partner.Answer(How)",
            "End Function",
            "Public Function Answer(ByVal How As Long) As Long",
            "    If How = 1 Then Answer = Number()",
            "    If How = 2 Then CutInside Else this.Partner.Cut",
            "    Answer = Answer * 10 + Number()",
            "End Function",
            "Private Sub CutInside()",
            "    this.Partner.Cut",
            "End Sub")),
        ("Listener", ModuleWorkspace.ClassModule("Listener", "Option Explicit",
            "Public WithEvents Source As Lost",
            "Private Sub Source_Gone(ByVal N As Long)",
            "    Set Source = Nothing",
            "    Note 50, N",
            "End Sub")),
    ];

    private static string Holding(params string[] main) => Program([
        "Option Explicit",
        "Public Holder As Lost",
        "Public Other As Lost",
        "Public Runner As IRun",
        "Public Kept As Collection",
        "Private Ear As Listener",
        "Private Notes(1 To 40) As Long",
        "Private Count As Long",
        "Public Sub Note(ByVal What As Long, ByVal N As Long)",
        "    Count = Count + 1",
        "    Notes(Count) = What * 10000 + N",
        "End Sub",
        "Public Sub DropByRef(ByRef Given As Lost)",
        "    Set Given = Nothing",
        "End Sub",
        "Private Sub MakeHolder(ByVal Id As Long)",
        "    Set Holder = New Lost",
        "    Holder.Id = Id",
        "End Sub",
        "Public Sub Main()",
        "    Dim I As Long, Line As String",
        "    Count = 0",
        "    Work",
        "    For I = 1 To Count",
        "        Line = Line & Notes(I) & \" \"",
        "    Next",
        "    Debug.Print \"<\" & Line & \">\"",
        "End Sub",
        "Private Sub Work()",
        .. main,
        "End Sub"]);

    [TestMethod]
    [DataRow("MakeHolder 5: Note 0, Holder.Direct(2)", "10007 990007 7", DisplayName = "the only variable that holds it is Set to Nothing by the member")]
    [DataRow("MakeHolder 5: Note 0, Holder.Siblings(3)", "10006 20006 20006 20006 20006 990006 36", DisplayName = "by a sibling, called by recursive calls")]
    [DataRow("MakeHolder 5: Set Runner = Holder: Note 0, Runner.Run(2)", "30007 990005 5", DisplayName = "by a member of the object called on the variable itself, inside one called through an interface")]
    [DataRow("MakeHolder 5: Set Kept = New Collection: Kept.Add Holder: Note 0, Holder.Remove(1)", "40005 990005 5", DisplayName = "removed from the collection that still held it")]
    [DataRow("MakeHolder 5: Set Ear = New Listener: Set Ear.Source = Holder: Note 0, Holder.Tell(2)", "500002 50005 990005 5", DisplayName = "by the handler of an event the member raises, whose variable still held it")]
    [DataRow("MakeHolder 5: Note 0, Holder.Again(2)", "60007 990005 5", DisplayName = "the member holds it in the variable again, and lets go of it again")]
    [DataRow("MakeHolder 5: Note 0, Holder.Handled(2)", "71007 990005 5", DisplayName = "an error after it, handled in the member")]
    [DataRow("MakeHolder 5: Note 0, Holder.InLocal(2)", "80007 990005 5", DisplayName = "a variable of the member holds it last")]
    [DataRow("MakeHolder 5: Set Other = New Lost: Other.Id = 8: Note 0, Holder.Calling(2)", "10010 100008 990008 90010 990010 12", DisplayName = "two objects whose members call each other, each let go of by the other's")]
    [DataRow("MakeHolder 5: Holder.Taking Holder", "110005 990005", DisplayName = "a parameter of the member holds it last")]
    [DataRow("Lost.Id = 3: Set Holder = Lost: Set Lost = Nothing: Note 0, Holder.Direct(1): Note 1, Lost.Id", "10004 990004 4 10000", DisplayName = "it was the class's default instance")]
    public async Task AnObjectLetGoOfWhileItsMemberRuns_TerminatesOnceTheMemberReturned(string work, string expected)
        => await AssertAlikeAsync(Holding("    " + work), Classes, $"<{expected} >");

    // the last holder is a field of another object's record, which compiled code lets go of while the member runs on its object: the object keeps what it
    // holds until the member returned, also when a call of another of its members was over by then, or is the one that has it let go of.
    [TestMethod]
    [DataRow(0, "7", DisplayName = "by the member that was called on it")]
    [DataRow(1, "77", DisplayName = "after another member of it ran")]
    [DataRow(2, "7", DisplayName = "inside another member of it, which returns first")]
    public async Task AnObjectCompiledCodeLetsGoOf_KeepsItsFieldsUntilItsMemberReturned(int how, string expected)
        => await AssertAlikeAsync(Holding(
            "    Dim First As Half",
            "    Dim Second As Half",
            "    Set First = New Half",
            "    Set Second = New Half",
            "    Second.Join First, 7",
            "    First.Join Second, 5",
            "    Set Second = Nothing",
            $"    Note 0, First.Ask({how})"), Classes, $"<{expected} >");

    // the error leaves the member, which the object then goes with; the caller handles it after.
    [TestMethod]
    public async Task AnErrorThatLeavesTheMember_LetsGoOfItsObject()
        => await AssertAlikeAsync(Holding(
            "    Dim R As Long",
            "    On Error Resume Next",
            "    MakeHolder 5",
            "    R = Holder.Failing(2)",
            "    Note 1, Err.Number",
            "    MakeHolder 6",
            "    Note 2, Holder.Direct(1)"), Classes, "<990006 11002 10007 990007 20007 >");

    // the caller's loop begins the same activation of the member again for each object: what one call kept is not the next one's.
    [TestMethod]
    public async Task EachObjectOfALoop_IsLetGoOfByItsOwnCall()
        => await AssertAlikeAsync(Holding(
            "    Dim I As Long",
            "    For I = 1 To 3",
            "        MakeHolder I",
            "        If I = 2 Then Holder.Siblings 0 Else Holder.Direct 0",
            "    Next"), Classes, "<10001 990001 10003 20003 990003 10003 990003 >");

    // a member of Caller calls another of its own, which calls the library: the two run on the one object, which Holder holds.
    private static readonly (string Name, string Source)[] Callers =
    [
        ("Caller", ModuleWorkspace.ClassModule("Caller", "Option Explicit",
            "Public Function Run(ByVal N As Long) As Long",
            "    Run = Inner(N)",
            "End Function",
            "Private Function Inner(ByVal N As Long) As Long",
            "    Probe.CallBack",
            "    Inner = N",
            "End Function")),
    ];

    private static readonly string Calling = Program(
        "Public Holder As Caller",
        "Public Sub Main()",
        "    If Holder Is Nothing Then Set Holder = New Caller",
        "    Work",
        "End Sub",
        "Private Sub Work()",
        "    Dim R As Long",
        "    R = Holder.Run(3)",
        "End Sub");

    private static (VBRuntimeObjectId Object, IBindingHandle Cell) HolderOf(IRuntimeSession session)
    {
        Assert.IsTrue(session.Symbols.TryResolveValue("Program", GlobalSymbols.UnresolvedSymbol, out var module));
        Assert.IsTrue(session.Symbols.TryResolveValue("Holder", module!, out var holder));
        var cell = session.Symbols.Resolver.GetValue(holder!);
        return (((VBRuntimeValue<VBRuntimeObjectId>)cell.Value).StoredValue, cell);
    }

    // what looks at the stack sees each member that runs hold its object, whichever engine runs it.
    [TestMethod]
    [DataRow(VBExecutionEngine.Compiled)]
    [DataRow(VBExecutionEngine.Interpreter)]
    public async Task WhatLooksAtTheStack_SeesEachMemberHoldItsObject(VBExecutionEngine engine)
    {
        var probe = new ProbeLibrary();
        await ModuleWorkspace.InspectAsync(Callers, Calling, async (provider, first, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Completed, first.Outcome, first.ErrorMessage);
            var (looked, after) = (0, 0);
            probe.CalledBack = () =>
            {
                _ = provider.Session.CallStack.Current;
                looked = provider.Session.Objects.RefCount(HolderOf(provider.Session).Object);
            };
            Assert.AreEqual(ExecutionOutcome.Completed, (await runAgain()).Outcome);
            after = provider.Session.Objects.RefCount(HolderOf(provider.Session).Object);
            Assert.AreEqual((3, 1), (looked, after), "Holder, Run and Inner; then Holder alone");
        }, libraries: probe.Libraries, engine: engine);
    }

    // a .NET exception that goes by a running member - a defect of the platform - leaves the object held by what held it before the call: once that lets go
    // of it, it is destroyed. Compiled code's own (CompiledActivation.AbandonDirectCall): where values are held boxed nothing is compiled, and the interpreter
    // unwinds nothing a defect goes by, which the wipe that ends the program clears (SessionWipe).
    [TestMethod]
    public async Task AnExceptionThatGoesByAMember_LeavesItsObjectHeldAsItWas()
    {
        CompiledExecutionTests.RequirePayloads();
        var probe = new ProbeLibrary();
        await ModuleWorkspace.InspectAsync(Callers, Calling, async (provider, first, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Completed, first.Outcome, first.ErrorMessage);
            probe.CalledBack = () => throw new OutOfMemoryException("thrown by the probe of the tests");
            _ = await Assert.ThrowsAsync<Exception>(runAgain);

            var session = provider.Session;
            var (instance, cell) = HolderOf(session);
            Assert.AreEqual(1, session.Objects.RefCount(instance));
            Assert.IsTrue(session.ReleaseReference(instance, cell), "nothing else holds it");
            Assert.IsFalse(session.Symbols.TryGetInstance(instance, out _));
        }, libraries: probe.Libraries, engine: VBExecutionEngine.Compiled);
    }
}
