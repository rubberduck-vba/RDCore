using RDCore.Runtime.Compiled;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.CompiledDirectCallTests;
using static RDCore.Tests.Cli.CompiledErrorHandlingTests;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §5.4.2.20</strong> a <c>RaiseEvent</c> of an event whose parameters are scalars or Strings passed by value is raised by compiled code:
/// its arguments evaluated once, each handler called in the order its <c>WithEvents</c> variable was assigned, with its own copy of them, on the subscribers
/// as the raise starts; an error a handler leaves unhandled ends the program, and no later handler runs. A program prints what it prints in the
/// interpreter.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.4.2.20 RaiseEvent Statement")]
public sealed class CompiledRaiseEventTests
{
    // a source whose raisers raise Tick unguarded, under On Error Resume Next and under On Error GoTo with numbered lines; a listener whose handler prints,
    // then does what its Mode says, then assigns its parameter; and a listener whose handler the interpreter runs (a For Each whose body it runs).
    private static readonly (string Name, string Source)[] Classes =
    [
        ("Src", ClassModule("Src",
            "Option Explicit",
            "Public Event Tick(ByVal N As Long)",
            "Public Event Said(ByVal Text As String, ByVal N As Double)",
            "Public Sub FireText(ByVal N As Long)",
            "    Dim T As String",
            "    T = \"t\" & N",
            "    RaiseEvent Said(T, N / 2)",
            "    RaiseEvent Said(vbNullString, 0)",
            "    Debug.Print \"said \" & T",
            "End Sub",
            "Public Sub Fire(ByVal N As Long)",
            "    RaiseEvent Tick(N)",
            "    Debug.Print \"fired\"",
            "End Sub",
            "Public Sub FireGuarded(ByVal N As Long)",
            "    On Error Resume Next",
            "    RaiseEvent Tick(N + 1)",
            "    Debug.Print \"guarded \" & Err.Number",
            "End Sub",
            "Public Sub FireNumbered(ByVal N As Long)",
            "    On Error GoTo Caught",
            "10  RaiseEvent Tick(N * 2)",
            "20  Debug.Print \"not reached\"",
            "    Exit Sub",
            "Caught:",
            "    Debug.Print \"caught \" & Err.Number & \" at \" & Erl",
            "End Sub",
            "Private Sub Class_Terminate()",
            "    Debug.Print \"src gone\"",
            "End Sub")),
        ("Sink", ClassModule("Sink",
            "Option Explicit",
            "Public WithEvents S As Src",
            "Public Name As String",
            "Public Mode As Long",
            "Private Sub S_Tick(ByVal N As Long)",
            "    Debug.Print Name & N",
            "    Select Case Mode",
            "    Case 1",
            "        Drop",
            "    Case 2",
            "        Set S = Nothing",
            "    Case 3",
            "        Err.Raise 5",
            "    Case 4",
            "        If N < 3 Then S.Fire N + 1",
            "    End Select",
            "    N = N * 10",
            "End Sub",
            "Private Sub S_Said(ByVal Text As String, ByVal N As Double)",
            "    Debug.Print Name & \" \" & Text & \"|\" & (StrPtr(Text) = 0) & \" \" & N",
            "    Text = Text & \"!\"",
            "End Sub",
            "Private Sub Class_Terminate()",
            "    Debug.Print Name & \" gone\"",
            "End Sub")),
        ("Slow", ClassModule("Slow",
            "Option Explicit",
            "Public WithEvents S As Src",
            "Private Sub S_Tick(ByVal N As Long)",
            "    Dim C As New Collection, V As Variant",
            "    C.Add N",
            "    For Each V In C",
            "        Debug.Print \"slow\" & V",
            "    Next",
            "End Sub")),
    ];

    // the module the programs share: three listeners, made named, and what a Mode 1 handler does (Drop).
    private static string Program(params string[] main)
        => CompiledDirectCallTests.Program([
            "Option Explicit",
            "Private A As Sink, B As Sink, C As Sink",
            "Public Sub Main()",
            "    Dim X As Src",
            "    Set X = New Src",
            "    Set A = Make(\"a\")",
            "    Set B = Make(\"b\")",
            "    Set C = Make(\"c\")",
            .. main,
            "End Sub",
            "Private Function Make(ByVal Name As String) As Sink",
            "    Set Make = New Sink",
            "    Make.Name = Name",
            "End Function",
            "Public Sub Drop()",
            "    Set B = Nothing",
            "    Set C.S = Nothing",
            "End Sub"]);

    // the program run both ways, printing expected; the raisers named compiled, none of their statements a support call, and the handlers called by them
    // all: each of a Sink through its typed entry (directs); with others, each called once, through its typed entry or its binding (calls).
    private static async Task AssertRaisedAsync(string program, string expected, string[] raisers, long directs, long? calls = null)
    {
        var compiled = await AssertAlikeAsync(program, Classes, expected);
        long direct = 0, indirect = 0;
        foreach (var raiser in raisers)
        {
            Assert.IsTrue(compiled.TryGetValue(raiser, out var result), $"{raiser} was not called");
            Assert.IsNotNull(result.Body, $"{raiser}: {string.Join("; ", result.Reasons.Select(reason => $"{reason.Kind} {reason.Detail}"))}");
            Assert.IsEmpty(result.SupportCalls, $"{raiser} support calls: {string.Join("; ", result.SupportCalls.Select(reason => $"{reason.Kind} {reason.Detail}"))}");
            Assert.AreEqual(0, result.Body.SupportCallsMade, $"{raiser}'s support calls made");
            (direct, indirect) = (direct + result.Body.DirectCalls, indirect + result.Body.IndirectCalls);
        }

        // under the random walk-back an activation may be handed to the interpreter, which then raises the event.
        if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.IsTrue(direct >= directs, $"handlers called through their typed entry: {direct}");
            Assert.AreEqual(calls ?? directs, direct + indirect, "handlers called");
        }
    }

    // none, one, two and three listeners, called in the order they were attached, each given the argument as it was evaluated: a handler that assigns its
    // parameter does not change what the next one is given.
    [TestMethod]
    public async Task EachHandler_IsCalledInAttachOrder_WithItsOwnCopyOfTheArgument()
        => await AssertRaisedAsync(Program(
                "    X.Fire 1",
                "    Set B.S = X",
                "    X.Fire 2",
                "    Set A.S = X",
                "    X.Fire 3",
                "    Set C.S = X",
                "    X.Fire 4"),
            "fired ; b2 ; fired ; b3 ; a3 ; fired ; b4 ; a4 ; c4 ; fired", ["Fire"], directs: 6);

    // a handler that destroys a later listener, and detaches another: the destroyed one is not called, its Class_Terminate printed when it went; the detached
    // one is, as the subscribers are the ones the raise started with.
    [TestMethod]
    public async Task AListenerDestroyedByAnEarlierHandler_IsSkipped_AndOneDetachedIsStillCalled()
        => await AssertRaisedAsync(Program(
                "    A.Mode = 1",
                "    Set A.S = X",
                "    Set B.S = X",
                "    Set C.S = X",
                "    X.Fire 1",
                "    X.Fire 2"),
            "a1 ; b gone ; c1 ; fired ; a2 ; fired", ["Fire"], directs: 3);

    // a handler that lets go of the last reference to its own listener: the listener goes once its handler returned, before the next one is called.
    [TestMethod]
    public async Task AListenerThatDestroysItself_GoesOnceItsHandlerReturned()
        => await AssertRaisedAsync(Program(
                "    B.Mode = 1",
                "    Set A.S = X",
                "    Set B.S = X",
                "    Set C.S = X",
                "    X.Fire 1"),
            "a1 ; b1 ; b gone ; c1 ; fired", ["Fire"], directs: 3);

    // handlers that set their WithEvents variable to Nothing, the last reference to the source but the one its raiser runs on: the source goes once the
    // raiser returned, and the next raise has no listener.
    [TestMethod]
    public async Task HandlersThatLetGoOfTheSource_EndTheRaiseBeforeItGoes()
        => await AssertRaisedAsync(Program(
                "    A.Mode = 2",
                "    B.Mode = 2",
                "    Set A.S = X",
                "    Set B.S = X",
                "    Set X = Nothing",
                "    A.S.Fire 1",
                "    Debug.Print \"after\""),
            "a1 ; b1 ; fired ; src gone ; after", ["Fire"], directs: 2);

    // a handler that raises error 5 (observed in Excel): no later handler runs, and neither does the rest of the raiser or of its caller, whatever On Error
    // each has.
    [TestMethod]
    [DataRow("", "Fire", "a2", DisplayName = "no On Error")]
    [DataRow("On Error Resume Next", "Fire", "a2", DisplayName = "On Error Resume Next in the raiser's caller")]
    [DataRow("On Error GoTo Failed", "Fire", "a2", DisplayName = "On Error GoTo in the raiser's caller")]
    [DataRow("", "FireGuarded", "a3", DisplayName = "On Error Resume Next in the raiser")]
    [DataRow("", "FireNumbered", "a4", DisplayName = "On Error GoTo in the raiser")]
    public async Task AnErrorAHandlerLeaves_EndsTheProgram_AndNoLaterHandlerRuns(string onError, string raiser, string printed)
        => await AssertRaisedAsync(Program(
                "    " + onError,
                "    A.Mode = 3",
                "    Set A.S = X",
                "    Set B.S = X",
                $"    X.{raiser} 2",
                "    Debug.Print \"after\"",
                "    Exit Sub",
                "Failed:",
                "    Debug.Print \"main \" & Err.Number"),
            $"RuntimeError | {printed} | 5 ", [raiser], directs: 1);

    // the same of an event compiled code leaves to the interpreter: its parameter is passed by reference.
    [TestMethod]
    [DataRow("", "On Error Resume Next", DisplayName = "in the raiser")]
    [DataRow("On Error Resume Next", "", DisplayName = "in the raiser's caller")]
    public async Task AnErrorAHandlerOfAnEventTheInterpreterRaisesLeaves_EndsTheProgram(string inMain, string inRaiser)
    {
        (string Name, string Source)[] classes =
        [
            ("Mover", ClassModule("Mover",
                "Option Explicit",
                "Public Event Moved(ByRef X As Long)",
                "Public Sub Fire()",
                "    Dim K As Long",
                "    " + inRaiser,
                "    RaiseEvent Moved(K)",
                "    Debug.Print \"fired\"",
                "End Sub")),
            ("Hears", ClassModule("Hears",
                "Option Explicit",
                "Public WithEvents M As Mover",
                "Private Sub M_Moved(ByRef X As Long)",
                "    Debug.Print \"moved\"",
                "    Err.Raise 5",
                "End Sub")),
        ];

        _ = await AssertAlikeAsync(CompiledDirectCallTests.Program(
            "Public Sub Main()",
            "    Dim H As New Hears",
            "    " + inMain,
            "    Set H.M = New Mover",
            "    H.M.Fire",
            "    Debug.Print \"after\"",
            "End Sub"), classes, "RuntimeError | moved | 5 ");
    }

    // a handler that handles its own error returns: the next handler and the raiser go on, and an error of the raiser's own is its On Error's again.
    [TestMethod]
    public async Task AfterAHandlerThatHandlesItsError_TheRaisersOwnErrorIsHandled()
    {
        (string Name, string Source)[] classes =
        [
            ("Teller", ClassModule("Teller",
                "Option Explicit",
                "Public Event Told(ByVal N As Long)",
                "Public Sub Fire()",
                "    On Error Resume Next",
                "    RaiseEvent Told(1)",
                "    Err.Raise 6",
                "    Debug.Print \"raiser \" & Err.Number",
                "End Sub")),
            ("Hears", ClassModule("Hears",
                "Option Explicit",
                "Public WithEvents T As Teller",
                "Private Sub T_Told(ByVal N As Long)",
                "    On Error Resume Next",
                "    Err.Raise 5",
                "    Debug.Print \"handler \" & Err.Number",
                "End Sub")),
        ];

        _ = await AssertAlikeAsync(CompiledDirectCallTests.Program(
            "Public Sub Main()",
            "    Dim H As New Hears, Other As New Hears",
            "    Set H.T = New Teller",
            "    Set Other.T = H.T",
            "    H.T.Fire",
            "End Sub"), classes, "Completed | handler 5 ; handler 5 ; raiser 6 | ");
    }

    // a handler that raises the event again on the same source: each raise calls every listener, the inner ones before the outer one goes on.
    [TestMethod]
    public async Task AHandlerThatRaisesTheEventAgain_HasEachRaiseCallEveryListener()
        => await AssertRaisedAsync(Program(
                "    A.Mode = 4",
                "    Set A.S = X",
                "    Set B.S = X",
                "    X.Fire 1"),
            "a1 ; a2 ; a3 ; b3 ; fired ; b2 ; fired ; b1 ; fired", ["Fire"], directs: 6);

    // an event given a String and a Double: each handler is given the text, vbNullString as itself, and a handler that assigns its parameter changes
    // neither what the next one is given nor the raiser's variable. A listener whose class handles no Said between them is passed over.
    [TestMethod]
    public async Task AStringArgument_IsGivenToEachHandlerAsItWasEvaluated()
        => await AssertRaisedAsync(Program(
                "    Dim Deaf As New Slow",
                "    Set A.S = X",
                "    Set Deaf.S = X",
                "    Set B.S = X",
                "    X.FireText 3"),
            "a t3|False 1.5 ; b t3|False 1.5 ; a |True 0 ; b |True 0 ; said t3", ["FireText"], directs: 4);

    // a handler of another class, which the interpreter may run (a For Each whose body it runs), beside two compiled code runs: each called in order, once.
    [TestMethod]
    public async Task AHandlerOfAnotherClass_IsCalledInItsTurn()
        => await AssertRaisedAsync(Program(
                "    Dim Late As New Slow",
                "    Set A.S = X",
                "    Set Late.S = X",
                "    Set B.S = X",
                "    X.Fire 7"),
            "a7 ; slow7 ; b7 ; fired", ["Fire"], directs: 2, calls: 3);

    // events compiled code leaves to the interpreter (an argument by reference, a Variant, an argument that calls a function) run as they do there, beside
    // one it raises.
    [TestMethod]
    public async Task EventsTheInterpreterRaises_RunAsTheyDoThere()
    {
        (string Name, string Source)[] classes =
        [
            ("Kinds", ClassModule("Kinds",
                "Option Explicit",
                "Public Event Moved(ByRef X As Long)",
                "Public Event Named(ByVal S As String)",
                "Public Event Held(ByVal V As Variant)",
                "Public Event Counted(ByVal N As Long)",
                "Public Sub Fire()",
                "    Dim K As Long",
                "    K = 1",
                "    RaiseEvent Moved(K)",
                "    Debug.Print \"k\" & K",
                "    RaiseEvent Named(\"k\" & K)",
                "    RaiseEvent Held(K)",
                "    RaiseEvent Counted(Twice(K))",
                "End Sub",
                "Private Function Twice(ByVal N As Long) As Long",
                "    Twice = N * 2",
                "End Function")),
            ("Hears", ClassModule("Hears",
                "Option Explicit",
                "Public WithEvents K As Kinds",
                "Private Sub K_Moved(ByRef X As Long)",
                "    X = X + 1",
                "    Debug.Print \"moved\" & X",
                "End Sub",
                "Private Sub K_Named(ByVal S As String)",
                "    Debug.Print \"named \" & S",
                "End Sub",
                "Private Sub K_Held(ByVal V As Variant)",
                "    Debug.Print \"held\" & V",
                "End Sub",
                "Private Sub K_Counted(ByVal N As Long)",
                "    Debug.Print \"counted\" & N",
                "End Sub")),
        ];

        _ = await AssertAlikeAsync(CompiledDirectCallTests.Program(
            "Public Sub Main()",
            "    Dim H As New Hears",
            "    Set H.K = New Kinds",
            "    H.K.Fire",
            "End Sub"), classes, "moved2 ; k2 ; named k2 ; held2 ; counted4");
    }

    // a raise, its handler included, makes no object: a thousand of them allocate less than one object each. The bytes are those of the thread that runs the
    // program, which calls the probe on it. The first call of FireMany makes what is made once.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ARaisedEvent_AllocatesNothing()
    {
        const int Turns = 1000;
        CompiledExecutionTests.RequirePayloads();
        var marks = new List<long>(4);
        var probe = new ProbeLibrary { CalledBack = () => marks.Add(GC.GetAllocatedBytesForCurrentThread()) };
        (string Name, string Source)[] classes =
        [
            ("Many", ClassModule("Many",
                "Option Explicit",
                "Public Event Tick(ByVal N As Long)",
                "Public Sub FireMany()",
                "    Dim I As Long",
                "    Probe.CallBack",
                $"    For I = 1 To {Turns}",
                "        RaiseEvent Tick(I)",
                "    Next",
                "    Probe.CallBack",
                "End Sub")),
            ("Adds", ClassModule("Adds",
                "Option Explicit",
                "Public WithEvents M As Many",
                "Public Total As Long",
                "Private Sub M_Tick(ByVal N As Long)",
                "    Total = Total + N",
                "End Sub")),
        ];
        using var running = CompiledExecution.Running(VBExecutionEngine.Compiled);
        await ModuleWorkspace.InspectAsync(classes, CompiledDirectCallTests.Program(
            "Public Sub Main()",
            "    Dim A As New Adds",
            "    Set A.M = New Many",
            "    A.M.FireMany",
            "    A.M.FireMany",
            "    Debug.Print A.Total",
            "End Sub"), (provider, result, _) =>
        {
            Assert.AreEqual("1001000", string.Join(" | ", result.Output.Select(line => line.Trim())));
            var raiser = CompiledExecutionTests.ByName(provider)["FireMany"];
            Assert.IsNotNull(raiser.Body, string.Join("; ", raiser.Reasons.Select(reason => $"{reason.Kind} {reason.Detail}")));
            return Task.CompletedTask;
        }, libraries: probe.Libraries, engine: VBExecutionEngine.Compiled);

        Assert.HasCount(4, marks, "two marks in each of two calls");
        if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.IsLessThan(12L * Turns, marks[3] - marks[2], $"{Turns} raises allocated {marks[3] - marks[2]:N0} bytes");
        }
    }
}
