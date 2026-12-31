using Microsoft.Extensions.Logging.Abstractions;
using RDCore.CLI.Host.Handlers;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.CompiledDirectCallTests;
using static RDCore.Tests.Cli.CompiledErrorHandlingTests;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// The first use of an object variable declared <c>As New</c> that reads or calls a member of it, in the statements below, in a procedure without an error
/// handler: the interpreter runs that statement alone, which makes the object (MS-VBAL §5.2.3.1.4), and the rest of the procedure runs compiled. The same
/// goes for the first such use after a <c>Set</c> to <c>Nothing</c>. A program runs the same under both engines.
/// </summary>
[TestClass]
public sealed class CompiledAsNewFirstUseTests
{
    // a class that says when an object of it is made and destroyed, and whose Initialize raises an error when the program asks for one.
    private static readonly (string Name, string Source)[] Classes =
    [
        ("Item", ClassModule("Item",
            "Option Explicit",
            "Public Total As Long",
            "Public Title As String",
            "Private m As Long",
            "Private Sub Class_Initialize()",
            "    Debug.Print \"made\"",
            "    If Fails Then Err.Raise 1234, , \"no item\"",
            "    m = 5",
            "    Total = 7",
            "    Title = \"t\"",
            "End Sub",
            "Private Sub Class_Terminate()",
            "    Debug.Print \"gone\"",
            "End Sub",
            "Public Property Get Qty() As Long",
            "    Qty = m",
            "End Property",
            "Public Function Took(ByVal N As Long) As Long",
            "    m = m + N",
            "    Took = m",
            "End Function")),
        ("Shelf", ClassModule("Shelf",
            "Option Explicit",
            "Private Kept As New Item",
            "Public Sub Work()",
            "    Dim I As Long, S As Long",
            "    For I = 1 To 3",
            "        S = S + Kept.Qty",
            "    Next",
            "    Debug.Print S",
            "End Sub")),
    ];

    // Main calls Work, whose loop runs statements three times, and which prints S after it.
    private static string Looping(string declaration, params string[] statements) => Program([
        "Public Fails As Boolean",
        "Public Sub Main()",
        "    Work",
        "End Sub",
        "Private Function F(ByVal N As Long) As Long",
        "    Debug.Print \"F\" & N",
        "    F = N",
        "End Function",
        "Private Sub Work()",
        $"    Dim T As New {declaration}",
        "    Dim I As Long, S As Long",
        "    For I = 1 To 3",
        .. statements.Select(statement => "        " + statement),
        "    Next",
        "    Debug.Print S",
        "End Sub"]);

    // each way compiled code reads or calls a member of the variable's object: a member of its class called, a scalar public variable read, a String one.
    [TestMethod]
    [DataRow("S = S + T.Qty", "made ; 15 ; gone")]
    [DataRow("S = S + T.Total", "made ; 21 ; gone")]
    [DataRow("If T.Title = \"t\" Then S = S + 1", "made ; 3 ; gone")]
    public async Task TheFirstUseOfALocal_LeavesTheRestOfTheProcedureCompiled(string statement, string expected)
        => await AssertHandsOverAtMostAsync(Looping("Item", statement), "Work", atMost: 1, Classes, expected);

    // the object is made after the call to F in the member's argument, and F is not called again.
    [TestMethod]
    public async Task TheFirstUse_WithACallInItsArgument_MakesThatCallOnce()
        => await AssertHandsOverAtMostAsync(Looping("Item", "S = S + T.Took(F(I))"), "Work", atMost: 1, Classes, "F1 ; made ; F2 ; F3 ; 25 ; gone");

    // a variable of the module, whose object the first activation makes and the second one finds.
    [TestMethod]
    public async Task TheFirstUseOfAModuleVariable_LeavesTheRestOfTheProcedureCompiled()
        => await AssertHandsOverAtMostAsync(Program(
            "Public Fails As Boolean",
            "Private T As New Item",
            "Public Sub Main()",
            "    Work",
            "    Work",
            "End Sub",
            "Private Sub Work()",
            "    Dim I As Long, S As Long",
            "    For I = 1 To 3",
            "        S = S + T.Qty",
            "    Next",
            "    Debug.Print S",
            "End Sub"), "Work", atMost: 1, Classes, "| made ; 15 ; 15 |");

    // a variable of the class whose code runs, which each object of it has one of.
    [TestMethod]
    public async Task TheFirstUseOfAVariableOfMe_LeavesTheRestOfTheProcedureCompiled()
        => await AssertHandsOverAtMostAsync(Program(
            "Public Fails As Boolean",
            "Public Sub Main()",
            "    Dim S As Shelf",
            "    Set S = New Shelf",
            "    S.Work",
            "End Sub"), "Work", atMost: 1, Classes, "made ; 15 ; gone");

    // each Set to Nothing destroys the object, and the next use makes another: the interpreter is given those two statements each time around, at most.
    [TestMethod]
    public async Task TheFirstUseAfterASetToNothing_MakesAnotherObject_AndTheRestStaysCompiled()
        => await AssertHandsOverAtMostAsync(Looping("Item", "S = S + T.Took(I)", "Set T = Nothing"), "Work", atMost: 6, Classes,
            "made ; gone ; made ; gone ; made ; gone ; 21");

    // a member of a Collection (MS-VBAL §6.1.3.1.1.1) that is the first use of the variable.
    [TestMethod]
    public async Task TheFirstUseOfACollection_LeavesTheRestOfTheProcedureCompiled()
        => await AssertHandsOverAtMostAsync(Looping("Collection", "S = S + T.Count + I"), "Work", atMost: 1, Classes, "| 6 |");

    // and one that is the first after a Set to Nothing: the Collection it is read of is another one, which is empty.
    [TestMethod]
    public async Task TheFirstUseOfACollectionAfterASetToNothing_ReadsAnEmptyOne_AndTheRestStaysCompiled()
        => await AssertHandsOverAtMostAsync(Looping("Collection", "S = S * 10 + T.Count", "T.Add I", "S = S * 10 + T(1)", "Set T = Nothing"), "Work",
            atMost: 6, Classes, "| 10203 |");

    // an error the Initialize leaves unhandled is the statement's: its number, its line and the procedures it went through are those the interpreter gives.
    [TestMethod]
    public async Task AnErrorInTheInitialize_IsRaisedAtTheFirstUse()
        => await AssertHandsOverAtMostAsync(Looping("Item", "Fails = True", "S = S + T.Qty"), "Work", atMost: 0, Classes, "| made | 1234 ");

    // a program that stops in the Initialize the first use runs: stepped out of it, it waits in the procedure, and then goes on to its end.
    [TestMethod]
    public async Task AStopInTheInitialize_StepsOutToTheProcedure_AndGoesOn()
    {
        var interpreted = await SteppedOutOfInitializeAsync(VBExecutionEngine.Interpreter);
        var compiled = await SteppedOutOfInitializeAsync(VBExecutionEngine.Compiled);
        Assert.AreEqual(interpreted, compiled);
        StringAssert.Contains(compiled, "| made |", "made once, before the Stop");
        StringAssert.Contains(compiled, "Completed | 15 ; gone |");
    }

    private static async Task<string> SteppedOutOfInitializeAsync(VBExecutionEngine engine)
    {
        CompiledExecutionTests.RequirePayloads();
        var observed = "";
        (string Name, string Source)[] classes = [.. Classes.Select(each => (each.Name, each.Source.Replace("    m = 5", "    Stop\r\n    m = 5")))];
        await InspectAsync(classes, Looping("Item", "S = S + T.Qty"), async (provider, first, _) =>
        {
            Assert.AreEqual((ExecutionOutcome.Suspended, "Class_Initialize"), (first.Outcome, provider.Execution.Stack().Frames[0].Procedure), first.ErrorMessage);
            var resume = new HostDebugResumeHandler(provider, NullLogger<HostDebugResumeHandler>.Instance);
            var stepped = await resume.Handle(new HostDebugResumeParams { Step = StepKind.Out }, CancellationToken.None);
            Assert.AreEqual((ExecutionOutcome.Suspended, "Work"), (stepped.Outcome, provider.Execution.Stack().Frames[0].Procedure), stepped.ErrorMessage);
            var ended = await resume.Handle(new HostDebugResumeParams(), CancellationToken.None);
            Assert.AreEqual(ExecutionOutcome.Completed, ended.Outcome, ended.ErrorMessage);
            observed = $"{Observed(first)} / {Observed(stepped)} / {Observed(ended)}";
        }, debug: true, engine: engine);
        return observed;
    }
}
