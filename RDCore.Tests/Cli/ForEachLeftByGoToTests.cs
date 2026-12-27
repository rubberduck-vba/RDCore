using RDCore.CLI.Host.Handlers;
using RDCore.Runtime.Compiled;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Cli;

/// <summary>
/// A <c>For Each</c> over an object that a <c>GoTo</c> leaves keeps its enumerator, which holds no member of a <c>Collection</c> or a
/// <c>Dictionary</c> any more (MS-VBA, observed in Excel; RD-VBAL §5.4.2.4): the loop goes on when the program comes back, and each object ends when the
/// program's own references to it do. Both engines.
/// </summary>
[TestClass]
public sealed class ForEachLeftByGoToTests
{
    private static readonly (string, string) Noisy = ("Noisy", ModuleWorkspace.ClassModule("Noisy",
        "Public Id As Integer",
        "Private Sub Class_Terminate()",
        "    Debug.Print \"gone \" & Id",
        "End Sub"));

    private static readonly string[] Made = [
        "Private Function Made() As Collection",
        "    Dim c As New Collection, x As Noisy, i As Integer",
        "    For i = 1 To 3",
        "        Set x = New Noisy",
        "        x.Id = i",
        "        c.Add x",
        "    Next i",
        "    Set Made = c",
        "End Function",
        "Private Function Keyed() As Object",
        "    Dim c As Object, x As Noisy, i As Integer",
        "    Set c = CreateObject(\"Scripting.Dictionary\")",
        "    For i = 1 To 3",
        "        Set x = New Noisy",
        "        x.Id = i",
        "        c.Add x, 0",
        "    Next i",
        "    Set Keyed = c",
        "End Function"];

    private static async Task<(string Printed, ExecutionOutcome Outcome)> RunAsync(string[] walk, VBExecutionEngine engine)
    {
        var program = string.Join("\r\n", ["Option Explicit", "Public Sub Main()", "    Walk", "    Debug.Print \"returned\"", "End Sub", "Private Sub Walk()",
            .. walk, "End Sub", .. Made, ""]);
        (string, ExecutionOutcome) result = default;
        using var running = CompiledExecution.Running(engine);
        await ModuleWorkspace.InspectAsync([Noisy], program, (_, run, _) =>
        {
            var lines = run.Output.Select(line => line.Trim());
            if (run.Outcome != ExecutionOutcome.Completed)
            {
                lines = lines.Append($"unhandled {run.ErrorNumber}");
            }

            result = (string.Join("|", lines), run.Outcome);
            return Task.CompletedTask;
        }, engine: engine);
        return result;
    }

    private static async Task AssertPrintsAsync(string expected, params string[] walk)
    {
        Assert.AreEqual(expected, (await RunAsync(walk, VBExecutionEngine.Interpreter)).Printed, "interpreted");
        Assert.AreEqual(expected, (await RunAsync(walk, VBExecutionEngine.Compiled)).Printed, "compiled");
    }

    // the loop over source is left on its first pass, and the variables are let go of.
    private static string[] LeftBy(string source, string jump) => [
        "Dim v As Variant, c As Object",
        "Set c = " + (source == "d" ? "Keyed()" : "Made()"),
        "For Each v In " + (source == "d" ? "c" : source),
        "    " + jump,
        "Next v",
        "Past:",
        "Debug.Print \"left\"",
        "Set c = Nothing",
        "v = Empty",
        "Debug.Print \"emptied\""];

    // observed in Excel, with three members.
    [TestMethod]
    [DataRow("Made()", "GoTo Past", "left|gone 1|gone 2|gone 3|emptied|gone 1|gone 2|gone 3|returned", DisplayName = "GK1, a function's, by GoTo")]
    [DataRow("Made()", "Exit For", "left|gone 1|gone 2|gone 3|emptied|gone 1|gone 2|gone 3|returned", DisplayName = "GK2, a function's, by Exit For")]
    [DataRow("c", "GoTo Past", "left|gone 2|gone 3|gone 1|emptied|returned", DisplayName = "GK3, a variable's, by GoTo")]
    [DataRow("d", "GoTo Past", "left|gone 2|gone 3|gone 1|emptied|returned", DisplayName = "GM4, a Dictionary's keys, by GoTo")]
    public async Task TheMembersOfACollectionWhoseLoopIsLeft_GoWhenTheProgramLetsGoOfThem(string source, string jump, string expected)
        => await AssertPrintsAsync(expected, LeftBy(source, jump));

    private static string[] OutAndBack(string declarations, string fill, string source, string away, string print) => [
        "Dim v As Variant, n As Integer, " + declarations,
        fill,
        "For Each v In " + source,
        "    n = n + 1",
        "    If n = 1 Then GoTo Away",
        "Back:",
        "    Debug.Print " + print,
        "Next v",
        "Debug.Print \"over\"",
        "Exit Sub",
        "Away:",
        away,
        "GoTo Back"];

    [TestMethod]
    public async Task ALoopOverAFunctionsCollection_GoesOnAfterAGoTo()
        => await AssertPrintsAsync("1|2|3|over|gone 1|gone 2|gone 3|returned", OutAndBack("c As Collection", "", "Made()", "", "v.Id"));

    [TestMethod]
    public async Task ALoopOverADictionary_GoesOnAfterAGoTo()
        => await AssertPrintsAsync("1|2|3|over|gone 1|gone 2|gone 3|returned", OutAndBack("c As Object", "Set c = Keyed()", "c", "", "v.Id"));

    // observed in Excel: a header that fails when the loop would start again leaves the loop the GoTo left, and its Next goes on over the collection
    // before.
    [TestMethod]
    public async Task AHeaderThatFails_WhenALoopLeftByGoToStartsAgain_LeavesTheNextToGoOnOverTheCollectionBefore()
        => await AssertPrintsAsync("1-Integer err 0; 2-Integer err 424; 2-Integer err 0; 2-Integer err 0; after 0; done 3|returned",
            "Dim w As Variant, v As Variant, c As Collection, keep As Collection, r As String",
            "On Error Resume Next",
            "For w = 1 To 2",
            "    Set c = Nothing",
            "    If w = 1 Then Set c = New Collection: c.Add 10: c.Add 20: c.Add 30: Set keep = c",
            "    Err.Clear",
            "    For Each v In c",
            "        r = r & w & \"-\" & TypeName(v) & \" err \" & Err.Number & \"; \"",
            "        If w = 1 Then GoTo Continue",
            "        If Len(r) > 300 Then Exit For",
            "        Err.Clear",
            "    Next v",
            "    r = r & \"after \" & Err.Number & \"; \"",
            "Continue:",
            "Next w",
            "Debug.Print r & \"done \" & keep.Count");

    // not observed in Excel: the object nothing holds any more is destroyed where the program removes it, and is not given out after that.
    [TestMethod]
    public async Task AMemberRemovedAndDestroyedWhileTheLoopIsLeft_IsPassedOver()
        => await AssertPrintsAsync("gone 2|1|3|over|gone 1|gone 3|returned", OutAndBack("c As Collection", "Set c = Made()", "c", "c.Remove 2", "v.Id"));

    // a Collection destroyed while its loop is left was not observed in Excel: all that is held to here is that the run ends.
    [TestMethod]
    [DataRow("Set c = Made()", DisplayName = "objects")]
    [DataRow("Set c = New Collection: c.Add 10: c.Add 20: c.Add 30", DisplayName = "numbers")]
    public async Task ACollectionDestroyedWhileItsLoopIsLeft_EndsTheRunWithNoException(string fill)
    {
        var walk = OutAndBack("c As Collection", fill, "c", "Set c = Nothing", "TypeName(v)");
        Assert.AreEqual(ExecutionOutcome.Completed, (await RunAsync(walk, VBExecutionEngine.Interpreter)).Outcome, "interpreted");
        Assert.AreEqual(ExecutionOutcome.Completed, (await RunAsync(walk, VBExecutionEngine.Compiled)).Outcome, "compiled");
    }

    // an enumerator that names no collection keeps what it holds, however its loop is left.
    [TestMethod]
    public async Task ALoopOverMatches_GoesOnAfterAGoTo_WithEveryMatch()
        => await AssertPrintsAsync("1|2|3|over|returned", OutAndBack("r As New RegExp", "r.Global = True: r.Pattern = \"\\d\"", "r.Execute(\"123\")", "", "v.Value"));

    [TestMethod]
    public async Task AnInnerLoopLeftOnEveryPassOfTheOuterOne_StartsAgain()
        => await AssertPrintsAsync("1-10|2-10|done|returned",
            "Dim v As Variant, w As Variant, c As New Collection",
            "c.Add 10: c.Add 20",
            "For Each w In Array(1, 2)",
            "    For Each v In c",
            "        Debug.Print w & \"-\" & v",
            "        GoTo NextOuter",
            "    Next v",
            "NextOuter:",
            "Next w",
            "Debug.Print \"done\"");
}
