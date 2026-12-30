using System.Collections.Concurrent;
using RDCore.External;
using RDCore.Runtime.Compiled;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.Tests.Runtime.Libraries;

namespace RDCore.Tests.Cli;

/// <summary>
/// A <c>For Each</c> over an object asks the library's enumerator for each member with no call of its <c>MoveNext</c> and <c>Current</c>, unless something is to
/// see the calls. What the loop does is the same: the members it gives, when their objects end, and the errors it raises. Both engines.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.4.2.4 For Each Statement")]
public sealed class ForEachAskedDirectlyTests
{
    private static readonly (string Name, string Source)[] Classes =
    [
        // Dropping: its end lets go of the control variable, a module's.
        ("Noisy", ModuleWorkspace.ClassModule("Noisy",
            "Public Id As Long",
            "Public Dropping As Boolean",
            "Private Sub Class_Terminate()",
            "    P \"gone \" & Id",
            "    If Dropping Then",
            "        Kept.Remove 1",
            "        Control = Empty",
            "        P \"dropped\"",
            "    End If",
            "End Sub")),
        ("Other", ModuleWorkspace.ClassModule("Other", "Public Id As Long")),
        ("Bag", ModuleWorkspace.ClassModule("Bag",
            "Private mItems As New Collection",
            "Public Sub Add(ByVal v As Variant)", "mItems.Add v", "End Sub",
            "Public Property Get NewEnum() As IUnknown", "Attribute NewEnum.VB_UserMemId = -4", "Set NewEnum = mItems.[_NewEnum]", "End Property")),
        ("Failing", ModuleWorkspace.ClassModule("Failing",
            "Public Property Get NewEnum() As IUnknown", "Attribute NewEnum.VB_UserMemId = -4", "Err.Raise 1234", "End Property")),
    ];

    private static string ProgramOf(string[] walk) => string.Join("\r\n",
    [
        "Option Explicit",
        "Public Kept As Collection, Control As Variant",
        "Public Sub P(ByVal x As String)",
        "    Debug.Print x",
        "End Sub",
        "Public Sub Main()",
        "    On Error GoTo Failed",
        "    Walk 1",
        "    P \"end\"",
        "    Exit Sub",
        "Failed:",
        "    P \"error \" & Err.Number",
        "End Sub",
        "Private Function Noise(ByVal Id As Long) As Noisy",
        "    Set Noise = New Noisy",
        "    Noise.Id = Id",
        "End Function",
        "Private Function Made(ByVal Count As Long) As Collection",
        "    Dim i As Long",
        "    Set Made = New Collection",
        "    For i = 1 To Count",
        "        Made.Add Noise(i)",
        "    Next",
        "End Function",
        "Private Sub Walk(ByVal Depth As Long)",
        "    Dim c As Collection, t As Noisy, v As Variant, w As Variant, n As Long, s As String",
        .. walk,
        "End Sub",
        "",
    ]);

    private static async Task<string> PrintedAsync(VBExecutionEngine engine, string[] walk, ExternalWorld? outside = null)
    {
        var printed = string.Empty;
        using var running = CompiledExecution.Running(engine);
        await ModuleWorkspace.InspectAsync(Classes, ProgramOf(walk), (_, run, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.Completed, run.Outcome, $"{engine}: {run.ErrorMessage} {string.Join("; ", run.Diagnostics ?? [])}");
            printed = string.Join("|", run.Output.Select(line => line.Trim()));
            return Task.CompletedTask;
        }, libraries: outside is null ? null : new ModuleWorkspace.WorkspaceLibraries([], new InMemoryLibrarySource(), Outside: outside), engine: engine);
        return printed;
    }

    private static async Task AssertPrintsAsync(string expected, params string[] walk)
    {
        Assert.AreEqual(expected, await PrintedAsync(VBExecutionEngine.Interpreter, walk), "interpreted");
        Assert.AreEqual(expected, await PrintedAsync(VBExecutionEngine.Compiled, walk), "compiled");
    }

    // lets every call through, and keeps which members of an enumerator were called.
    private sealed class Watching : IExternalCallInterceptor
    {
        public ConcurrentQueue<string> Seen { get; } = [];

        public ExternalCallDecision Intercept(ExternalCallRequest request, IRuntimeSession session)
        {
            if (request.Member.Name is "MoveNext" or "Current")
            {
                Seen.Enqueue(request.Member.Name);
            }

            return ExternalCallDecision.Allow;
        }
    }

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AnInterceptor_SeesEachCallOfTheEnumerator(VBExecutionEngine engine)
    {
        var watching = new Watching();

        var printed = await PrintedAsync(engine, ["Set c = New Collection", "c.Add 1: c.Add 2", "For Each v In c", "    P v", "Next"],
            ExternalWorld.None with { Interceptors = [watching] });

        Assert.AreEqual("1|2|end", printed);
        Assert.AreEqual("MoveNext Current MoveNext Current MoveNext", string.Join(" ", watching.Seen));
    }

    // 13 is raised by the Next, which is past that member by then: a program that goes back to the loop goes on with the member after it.
    [TestMethod]
    public Task AMemberOfAnotherClass_IsError13AtTheNext_AndTheLoopCanGoOnPastIt()
        => AssertPrintsAsync("1|after 13|1|3|over 0|gone 1|gone 3|end",
            "Set c = New Collection",
            "c.Add Noise(1): c.Add New Other: c.Add Noise(3)",
            "On Error Resume Next",
            "For Each t In c",
            "Back:",
            "    P t.Id",
            "Next",
            "If Err.Number <> 0 Then P \"after \" & Err.Number: Err.Clear: GoTo Back",
            "P \"over \" & Err.Number");

    [TestMethod]
    public Task MembersOfEveryKind_AreAssignedAsTheyAre()
        => AssertPrintsAsync("Integer 1|String text|Null|Empty|Error|Variant() 2|Collection|Nothing|Date 1/2/2026|over Empty|end",
            "Set c = New Collection",
            "c.Add 1: c.Add \"text\": c.Add Null: c.Add Empty: c.Add CVErr(2042): c.Add Array(1, 2): c.Add New Collection: c.Add t: c.Add #1/2/2026#",
            "For Each v In c",
            "    Select Case TypeName(v)",
            "        Case \"Integer\", \"String\", \"Date\": P TypeName(v) & \" \" & v",
            "        Case \"Variant()\": P TypeName(v) & \" \" & v(1)",
            "        Case Else: P TypeName(v)",
            "    End Select",
            "Next",
            "P \"over \" & TypeName(v)");

    [TestMethod]
    public Task MembersAddedAndRemovedInTheLoop_AreNotTheLoops()
        => AssertPrintsAsync("1|2|3|gone 1|gone 2|left 2|gone 3|gone 9|end",
            "Set c = Made(3)",
            "For Each t In c",
            "    P t.Id",
            "    If t.Id = 1 Then c.Remove 1: c.Remove 1: c.Add Noise(9)",
            "Next",
            "P \"left \" & c.Count");

    // the last object ends with the loop that holds it, not at the Next that reached it.
    [TestMethod]
    public Task TheObjectsOfACollectionEmptiedInTheLoop_EndWhenTheLoopIsOver()
        => AssertPrintsAsync("1|2|gone 1|gone 2|over|end",
            "Set c = Made(2)",
            "For Each t In c",
            "    P t.Id",
            "    Do While c.Count > 0: c.Remove 1: Loop",
            "Next",
            "P \"over\"");

    [TestMethod]
    public Task NestedLoopsOverOneCollection_AndALoopThatRunsAgainInside_HaveEachTheirOwnPlace()
        => AssertPrintsAsync("1: 1-1 1-2 2-1 2-2|2: 1-1 1-2 2-1 2-2|2 over|1 over|end",
            "Set c = New Collection",
            "c.Add 1: c.Add 2",
            "For Each v In c",
            "    For Each w In c",
            "        s = s & \" \" & v & \"-\" & w",
            "    Next",
            "    If v = 2 Then P Depth & \":\" & s",
            "    If v = 2 And Depth = 1 Then Walk 2",
            "Next",
            "P Depth & \" over\"");

    // the loop left holds no member: the one the Next goes to is held by the control variable and by the Next itself. That Next runs the Terminate of the object
    // before it, which empties the control variable.
    [TestMethod]
    public Task TheObjectANextReaches_IsHeldUntilTheNextIsOver()
        => AssertPrintsAsync("gone 1|dropped|gone 2|Empty|Noisy|Empty over|end",
            "Set Kept = Made(3)",
            "Kept(1).Dropping = True",
            "For Each Control In Kept",
            "    n = n + 1",
            "    If n = 1 Then GoTo Away",
            "Back:",
            "    If n > 1 Then P TypeName(Control)",
            "Next",
            "P TypeName(Control) & \" over\"",
            "Exit Sub",
            "Away:",
            "Kept.Remove 1",
            "GoTo Back");

    // the loop started again has an enumerator of its own, and the one before it is gone. The new one's first member can't be assigned, so the Next goes on
    // with the one that is gone, which is error 438.
    [TestMethod]
    public Task ALoopResumedAtItsHeader_WhoseFirstMemberIsNotAssigned_IsError438AtItsNext()
        => AssertPrintsAsync("1 id 1|1 handler 5|gone 2|gone 3|2 handler 424|2 id 1|2 handler 438|2 past|gone 9|gone 1|end",
            "Dim o As Object",
            "On Error GoTo Failed",
            "Set c = Made(3)",
            "n = 1",
            "Retry:",
            "For Each o In c",
            "    P n & \" id \" & o.Id",
            "    If n = 1 Then Err.Raise 5",
            "Next",
            "P n & \" past\"",
            "Exit Sub",
            "Failed:",
            "P n & \" handler \" & Err.Number",
            "If n = 1 Then n = 2: Set c = New Collection: c.Add 5: c.Add Noise(9): Resume Retry",
            "Resume Next");

    [TestMethod]
    public Task ALoopLeftByGoToAndStartedAgain_WhoseFirstMemberIsNotAssigned_IsError438AtItsNext()
        => AssertPrintsAsync("1 id 1|2 handler 424|2 id 1|2 handler 438|2 past|gone 2|gone 3|gone 1|end",
            "Dim o As Object",
            "On Error GoTo Failed",
            "Set Kept = Made(3)",
            "Set c = Kept",
            "n = 1",
            "Retry:",
            "For Each o In c",
            "    P n & \" id \" & o.Id",
            "    If n = 1 Then GoTo Away",
            "Next",
            "P n & \" past\"",
            "Set Kept = Nothing",
            "Exit Sub",
            "Away:",
            "n = 2: Set c = New Collection: c.Add 5",
            "GoTo Retry",
            "Failed:",
            "P n & \" handler \" & Err.Number",
            "Resume Next");

    [TestMethod]
    public Task AClassThatReturnsItsCollectionsEnumerator_IsWalkedAsTheCollectionIs()
        => AssertPrintsAsync("7|eight|over Empty|end",
            "Dim b As New Bag",
            "b.Add 7: b.Add \"eight\"",
            "For Each v In b",
            "    P v",
            "    b.Add 9",
            "Next",
            "P \"over \" & TypeName(v)");

    [TestMethod]
    public Task AnErrorOfTheEnumerationMember_IsTheStatements()
        => AssertPrintsAsync("error 1234", "Dim f As New Failing", "For Each v In f", "    P \"never\"", "Next");

    // MoveNext, Current and Reset called by the program itself move the same enumerator, and none of a loop's.
    [TestMethod]
    public Task TheMembersOfAnEnumerator_AreCalledByTheirNames()
        => AssertPrintsAsync("True 1|10|20|True 2|False|True 1|end",
            "Dim e As Object",
            "Set c = New Collection",
            "c.Add 10: c.Add 20",
            "Set e = c.[_NewEnum]",
            "P e.MoveNext & \" \" & e.Current / 10",
            "For Each v In c",
            "    P v",
            "Next",
            "P e.MoveNext & \" \" & e.Current / 10",
            "P e.MoveNext",
            "e.Reset",
            "P e.MoveNext & \" \" & e.Current / 10");
}
