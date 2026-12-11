using RDCore.Runtime.Compiled;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.CompiledErrorHandlingTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// A <c>Set</c> given a <c>New</c> (<strong>MS-VBAL §5.4.3.9</strong>, <strong>§5.6.8</strong>), of an object variable or of the function result variable:
/// compiled code makes the object as the interpreter makes it, with no support call, and the object runs its <c>Initialize</c> before the <c>Set</c> is
/// given it (<strong>MS-VBAL §5.3.1.10</strong>), and so is a <c>New</c> given to a procedure as an argument (<strong>MS-VBAL §5.3.1.11</strong>). The object
/// it replaces terminates once the new one is assigned; an error <c>Initialize</c> leaves unhandled is the <c>Set</c>'s, which assigns nothing. A program runs
/// as it does in the interpreter.
/// </summary>
[TestClass]
public sealed class CompiledNewTests
{
    // a class with no Initialize and no Terminate; one that says when it is made and when it terminates; one whose Initialize raises an error; one with a
    // record field of numbers.
    private static readonly (string Name, string Source)[] Classes =
    [
        ("Plain", ModuleWorkspace.ClassModule("Plain",
            "Option Explicit",
            "Public N As Long")),
        ("Greeter", ModuleWorkspace.ClassModule("Greeter",
            "Option Explicit",
            "Public N As Long",
            "Private Sub Class_Initialize()",
            "    Debug.Print \"hello\"",
            "End Sub",
            "Private Sub Class_Terminate()",
            "    Debug.Print \"bye\"",
            "End Sub")),
        ("Faulty", ModuleWorkspace.ClassModule("Faulty",
            "Option Explicit",
            "Private Sub Class_Initialize()",
            "    Err.Raise 5",
            "End Sub")),
        ("Recorded", ModuleWorkspace.ClassModule("Recorded",
            "Option Explicit",
            "Private Type TState",
            "    Size As Long",
            "End Type",
            "Private This As TState")),
    ];

    private static string Program(params string[] lines) => string.Join("\r\n", lines) + "\r\n";

    // the program run both ways, printing expected when there is one; then the statements the procedure named had the interpreter run as support calls.
    // Under the random walk-back any activation may be handed to the interpreter, which runs the statements after.
    private static async Task AssertMadeAsync(string program, string procedure, long supportCalls, string? expected,
        IReadOnlyList<(string Name, string Source)>? classes = null)
    {
        var compiled = await AssertAlikeAsync(program, classes ?? Classes, expected);
        Assert.IsTrue(compiled.TryGetValue(procedure, out var result), $"{procedure} was not called");
        var body = result.Body ?? throw new AssertFailedException($"{procedure}: {string.Join("; ", result.Reasons.Select(reason => $"{reason.Kind} {reason.Detail}"))}");
        if (CompiledExecution.HandsOverAtRandom)
        {
            return;
        }

        Assert.AreEqual(supportCalls, body.SupportCallsMade, $"{procedure}'s support calls");
    }

    // an object of a class with no Initialize, made in a loop: each turn the variable holds the new object, whose public variable is written and read.
    [TestMethod]
    public async Task ASetOfNew_OfAClassWithNoInitialize_IsCompiled()
        => await AssertMadeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Made(3)",
            "End Sub",
            "Private Function Made(ByVal N As Long) As Long",
            "    Dim P As Plain, I As Long, T As Long",
            "    For I = 1 To N",
            "        Set P = New Plain",
            "        P.N = P.N + I",
            "        T = T + P.N",
            "    Next",
            "    Made = T",
            "End Function"), "Made", supportCalls: 0, expected: "| 6 |");

    // an object whose Initialize says it is made, in a loop: it is made where the Set is, before the statement after it; the object it replaces terminates
    // once it is assigned, after the new one's Initialize.
    [TestMethod]
    public async Task ASetOfNew_RunsInitializeBeforeTheSet_AndTheReplacedObjectTerminatesAfter()
        => await AssertMadeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Made(2)",
            "End Sub",
            "Private Function Made(ByVal N As Long) As Long",
            "    Dim G As Greeter, I As Long",
            "    For I = 1 To N",
            "        Debug.Print I",
            "        Set G = New Greeter",
            "        G.N = I * 10",
            "        Debug.Print G.N",
            "    Next",
            "    Set G = Nothing",
            "    Made = N",
            "End Function"), "Made", supportCalls: 0, expected: "| 1 ; hello ; 10 ; 2 ; hello ; bye ; 20 ; bye ; 2 |");

    // a Set of the function result variable to a New: the caller is given the object, which terminates when nothing holds it.
    [TestMethod]
    public async Task ASetOfTheFunctionResultToNew_IsCompiled()
        => await AssertMadeAsync(Program(
            "Public Sub Main()",
            "    Dim G As Greeter",
            "    Set G = Fresh()",
            "    Debug.Print G.N",
            "End Sub",
            "Private Function Fresh() As Greeter",
            "    Set Fresh = New Greeter",
            "End Function"), "Fresh", supportCalls: 0, expected: "| hello ; 0 ; bye |");

    // an error Initialize leaves unhandled is the Set's: the activation's handler is given it, and the variable is assigned nothing.
    [TestMethod]
    public async Task AnErrorInInitialize_IsTheSets_AndAssignsNothing()
        => await AssertMadeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Tried()",
            "End Sub",
            "Private Function Tried() As Long",
            "    Dim F As Faulty",
            "    On Error Resume Next",
            "    Set F = New Faulty",
            "    Tried = Err.Number * 10 - (F Is Nothing)",
            "End Function"), "Tried", supportCalls: 0, expected: "| 51 |");

    // the same error with no handler: the program stops with it, raised in Initialize, the caller located at the Set (line 5), as the interpreter stops it.
    [TestMethod]
    public async Task AnErrorInInitialize_WithNoHandler_StopsTheProgramAtTheSet()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Tried()",
            "End Sub",
            "Private Function Tried() As Long",
            "    Dim F As Faulty",
            "    Set F = New Faulty",
            "    Tried = 1",
            "End Function"), Classes, expected: "| 5 VBA00005 Invalid procedure call or argument @7:4 | Class_Initialize@7:4 < Tried@5:4 < Main@1:16");

    // a New of a class of the standard library, made by the runtime as the interpreter makes it.
    [TestMethod]
    public async Task ASetOfNew_OfALibraryClass_RunsAsInTheInterpreter()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Counted(3)",
            "End Sub",
            "Private Function Counted(ByVal N As Long) As Long",
            "    Dim C As Collection, I As Long",
            "    Set C = New Collection",
            "    For I = 1 To N",
            "        C.Add I",
            "    Next",
            "    Counted = C.Count",
            "End Function"), Classes, expected: "| 3 |");

    // objects made and let go of turn after turn: each is a new object, its variables as they are in one made first, whatever object was let go of before it;
    // two made one after the other are two objects.
    [TestMethod]
    public async Task ObjectsMadeAndLetGoOf_TurnAfterTurn_AreEachANewObject()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Dim A As Plain, B As Plain, I As Long, Wrong As Long",
            "    For I = 1 To 40",
            "        Set A = New Plain",
            "        If A.N <> 0 Then Wrong = Wrong + 1",
            "        A.N = I",
            "        Set B = New Plain",
            "        If A Is B Then Wrong = Wrong + 1",
            "        If B.N <> 0 Then Wrong = Wrong + 1",
            "        B.N = -I",
            "        If A.N <> I Then Wrong = Wrong + 1",
            "        Set A = Nothing",
            "    Next",
            "    Debug.Print Wrong",
            "End Sub"), Classes, expected: "| 0 |");

    // an object made again where one was destroyed: it terminates when the last of the variables that hold it lets go of it, as the first did.
    [TestMethod]
    public async Task AnObjectMadeWhereOneWasDestroyed_TerminatesWhenItsLastHolderLetsGo()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Dim A As Greeter, B As Greeter, I As Long",
            "    For I = 1 To 3",
            "        Set A = New Greeter",
            "        Set B = A",
            "        Set A = Nothing",
            "        Debug.Print \"held \" & I",
            "        Set B = Nothing",
            "    Next",
            "End Sub"), Classes, expected: "| hello ; held 1 ; bye ; hello ; held 2 ; bye ; hello ; held 3 ; bye |");

    // an object that many variables held, then one held by two: each terminates when its last holder lets go of it.
    [TestMethod]
    public async Task AnObjectMadeAfterOneManyHeld_TerminatesWhenItsLastHolderLetsGo()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Dim H(1 To 20) As Greeter, A As Greeter, B As Greeter, I As Long",
            "    Set A = New Greeter",
            "    For I = 1 To 20",
            "        Set H(I) = A",
            "    Next",
            "    Set A = Nothing",
            "    Erase H",
            "    Debug.Print \"erased\"",
            "    Set A = New Greeter",
            "    Set B = A",
            "    Set A = Nothing",
            "    Debug.Print \"held\"",
            "    Set B = Nothing",
            "    Debug.Print \"done\"",
            "End Sub"), Classes, expected: "| hello ; bye ; erased ; hello ; held ; bye ; done |");

    // an object a New made that nothing keeps, passed to a procedure that does not keep it: it terminates at the end of the statement that made it.
    [TestMethod]
    public async Task ANewThatNothingKeeps_TerminatesAtTheEndOfItsStatement()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Named(New Greeter)",
            "    Debug.Print \"after\"",
            "End Sub",
            "Private Function Named(ByVal G As Greeter) As String",
            "    G.N = 7",
            "    Named = \"named \" & G.N",
            "End Function"), Classes, expected: "| hello ; named 7 ; bye ; after |");

    // MS-VBAL §5.3.1.11: a New given to a parameter passed by value, in a call statement, in a loop: compiled code makes the object, which runs its Initialize
    // before the call, and the call, with no support call; the object, which nothing keeps, terminates at the end of the statement.
    [TestMethod]
    public async Task ANewGivenToAProcedure_IsMadeByCompiledCode_AndTerminatesAtTheEndOfItsStatement()
        => await AssertMadeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Kept(2)",
            "End Sub",
            "Private Function Kept(ByVal N As Long) As Long",
            "    Dim I As Long",
            "    For I = 1 To N",
            "        Debug.Print I",
            "        Keep New Greeter",
            "        Debug.Print I * 10",
            "    Next",
            "    Kept = N",
            "End Function",
            "Private Sub Keep(ByVal G As Greeter)",
            "    G.N = 7",
            "    Debug.Print G.N",
            "End Sub"), "Kept", supportCalls: 0, expected: "| 1 ; hello ; 7 ; bye ; 10 ; 2 ; hello ; 7 ; bye ; 20 ; 2 |");

    // a New given to a parameter passed by reference, which the procedure Sets to Nothing: compiled code makes the object and the call, and the object
    // terminates where it does in the interpreter (MS-VBA's output for this one is not observed: the engines are compared).
    [TestMethod]
    public async Task ANewGivenByReference_LetGoOfByTheProcedure_TerminatesAsInTheInterpreter()
        => await AssertMadeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Cleared()",
            "End Sub",
            "Private Function Cleared() As Long",
            "    Clear New Greeter",
            "    Debug.Print \"after\"",
            "    Cleared = 1",
            "End Function",
            "Private Sub Clear(G As Greeter)",
            "    Set G = Nothing",
            "    Debug.Print \"cleared\"",
            "End Sub"), "Cleared", supportCalls: 0, expected: null);

    // an error Initialize leaves unhandled, of a New given to a procedure, is the call statement's: the procedure is not called.
    [TestMethod]
    public async Task AnErrorInTheInitializeOfANewArgument_IsTheCallStatements_AndNothingIsCalled()
        => await AssertMadeAsync(Program(
            "Private Taken As Long",
            "Public Sub Main()",
            "    Debug.Print Tried()",
            "End Sub",
            "Private Function Tried() As Long",
            "    On Error Resume Next",
            "    Take New Faulty",
            "    Tried = Err.Number * 10 + Taken",
            "End Function",
            "Private Sub Take(ByVal F As Faulty)",
            "    Taken = Taken + 1",
            "End Sub"), "Tried", supportCalls: 0, expected: "| 50 |");

    // two New arguments of a call statement: the one right of the other is made first, and the objects terminate when the statement is over, in the order of
    // the parameters (ObjectArgumentOrderTests, as MS-VBA does).
    [TestMethod]
    public async Task TwoNewArguments_AreMadeRightToLeft_AndTerminateInTheOrderOfTheParameters()
        => await AssertMadeAsync(Program(
            "Public Made As Long",
            "Public Sub Main()",
            "    Debug.Print Paired()",
            "End Sub",
            "Private Function Paired() As Long",
            "    Both New Numbered, New Numbered",
            "    Debug.Print \"after\"",
            "    Paired = Made",
            "End Function",
            "Private Sub Both(ByVal A As Numbered, ByVal B As Numbered)",
            "    Debug.Print \"both \" & A.Id & B.Id",
            "End Sub"), "Paired", supportCalls: 0, expected: "| made 1 ; made 2 ; both 21 ; gone 2 ; gone 1 ; after ; 2 |",
            classes: [.. Classes, ("Numbered", ModuleWorkspace.ClassModule("Numbered",
                "Option Explicit",
                "Public Id As Long",
                "Private Sub Class_Initialize()",
                "    Made = Made + 1",
                "    Id = Made",
                "    Debug.Print \"made \" & Id",
                "End Sub",
                "Private Sub Class_Terminate()",
                "    Debug.Print \"gone \" & Id",
                "End Sub"))]);

    // a New in an Initialize and in a Terminate: the object a field holds terminates after its holder's Terminate, the one a local of the Terminate holds
    // as the Terminate ends.
    [TestMethod]
    public async Task ANewInInitializeAndInTerminate_TerminatesWhenItsHolderLetsGo()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Dim P As Parent",
            "    Set P = New Parent",
            "    Debug.Print \"made\"",
            "    Set P = Nothing",
            "    Debug.Print \"done\"",
            "End Sub"), [.. Classes, ("Parent", ModuleWorkspace.ClassModule("Parent",
                "Option Explicit",
                "Private Held As Greeter",
                "Private Sub Class_Initialize()",
                "    Debug.Print \"parent\"",
                "    Set Held = New Greeter",
                "End Sub",
                "Private Sub Class_Terminate()",
                "    Dim T As Greeter",
                "    Debug.Print \"parent bye\"",
                "    Set T = New Greeter",
                "    T.N = 1",
                "End Sub"))], expected: "| parent ; hello ; made ; parent bye ; hello ; bye ; bye ; done |");

    // an object of a class with a record field of numbers, destroyed by a Set: letting go of it allocates what a Set of Nothing to a variable that holds
    // none does. Each level of a recursion makes one and, as it returns, Sets its variable to Nothing; each level of another Sets a variable that never
    // held one. Each recursion descends several times to each depth. Under the random walk-back the interpreter runs some of the levels.
    // no other test runs beside it, as for CompiledObjectReferenceTests.GivingAReferenceOn_AllocatesNothing: a collection another test brings on shows in
    // what the thread of the run allocated.
    [TestMethod]
    [DoNotParallelize]
    public async Task AnObjectWithARecordField_DestroyedByASet_AllocatesAsASetOfAnEmptyVariable()
    {
        CompiledExecutionTests.RequirePayloads();
        const int Shallow = 20;
        const int Deep = 220;
        const int Descents = 5;
        var probe = new ProbeLibrary();
        int[] depths = [.. Enumerable.Repeat(Shallow, Descents), .. Enumerable.Repeat(Deep, Descents)];
        var calls = new[] { "Holding", "Unheld" }.SelectMany(name => depths.SelectMany(depth => new[]
        {
            $"    {name} {depth}",
            "    Probe.Mark \"done\"",
        }));
        var program = Program([
            "Public Sub Main()",
            .. calls,
            "End Sub",
            "Private Sub Holding(ByVal Depth As Long)",
            "    Dim R As Recorded",
            "    Set R = New Recorded",
            "    If Depth > 1 Then",
            "        Holding Depth - 1",
            "    Else",
            "        Probe.Mark \"begun\"",
            "    End If",
            "    Set R = Nothing",
            "End Sub",
            "Private Sub Unheld(ByVal Depth As Long)",
            "    Dim R As Recorded",
            "    If Depth > 1 Then",
            "        Unheld Depth - 1",
            "    Else",
            "        Probe.Mark \"begun\"",
            "    End If",
            "    Set R = Nothing",
            "End Sub"]);
        await ModuleWorkspace.InspectAsync(Classes, program, (_, run, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.Completed, run.Outcome, run.ErrorMessage);
            return Task.CompletedTask;
        }, libraries: probe.Libraries, engine: VBExecutionEngine.Compiled);

        Assert.HasCount(2 * 2 * depths.Length, probe.AllocatedAtMarks, "a mark at the bottom of each descent and one after it");
        if (!CompiledExecution.HandsOverAtRandom)
        {
            var holding = Returning(probe.AllocatedAtMarks, 0);
            var unheld = Returning(probe.AllocatedAtMarks, 2 * depths.Length);
            Assert.IsLessThan(1d, Math.Abs(holding - unheld),
                $"a level allocated {holding:N1} bytes as it let go of its object, {unheld:N1} when it held none");
        }

        // what a level allocates as it returns: the least a deep descent allocated as it returned, less the least a shallow one did, each counted from the
        // second descent of its depth, the first having made what the others use again. What the thread of the run allocates once, at a time no level
        // decides, such as a collection in the middle of a return, is in one return only; what each level allocates is in every one.
        static double Returning(IReadOnlyList<long> marks, int first)
        {
            long Least(int from) => Enumerable.Range(from + 1, Descents - 1)
                .Min(descent => marks[first + (2 * descent) + 1] - marks[first + (2 * descent)]);
            return (Least(Descents) - Least(0)) / (double)(Deep - Shallow);
        }
    }
}
