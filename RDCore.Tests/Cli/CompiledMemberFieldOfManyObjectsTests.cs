using Microsoft.Extensions.Logging.Abstractions;
using RDCore.CLI.Host.Handlers;
using RDCore.Runtime.Compiled;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.CompiledDirectCallTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// A public variable (MS-VBAL §5.6.12) that one access of compiled code reads or writes of many objects in turn, those of an array: the access looks the
/// variable up once for a class, and finds the cell each object holds it in. What it reads and writes is each object's own, as in the interpreter: of a class
/// that has a <c>Property</c> for the variable, of an object made before the class was edited, of one whose variable was given an address.
/// </summary>
[TestClass]
public sealed class CompiledMemberFieldOfManyObjectsTests
{
    // a cap on a hang, not a budget: the wait is on the program itself.
    private static readonly TimeSpan SafetyCap = TimeSpan.FromMinutes(5);

    // Square implements IShape's variables as properties, and declares its own variables in another order: its second one is not its size.
    private static readonly (string Name, string Source)[] Classes =
    [
        ("Point", ModuleWorkspace.ClassModule("Point", "Option Explicit",
            "Public X As Long",
            "Public Y As Long",
            "Public Name As String",
            "Public Function Placed() As Boolean",
            "    Placed = VarPtr(X) <> 0",
            "End Function",
            "Public Function Seen() As Long",
            "    Seen = X",
            "End Function")),
        ("IShape", ModuleWorkspace.ClassModule("IShape", "Option Explicit",
            "Public Tag As Long",
            "Public Size As Long")),
        ("Square", ModuleWorkspace.ClassModule("Square", "Option Explicit",
            "Implements IShape",
            "Private mSide As Long",
            "Private mTag As Long",
            "Private mSize As Long",
            "Private Property Get IShape_Tag() As Long",
            "    IShape_Tag = mTag",
            "End Property",
            "Private Property Let IShape_Tag(ByVal Value As Long)",
            "    mTag = Value",
            "End Property",
            "Private Property Get IShape_Size() As Long",
            "    IShape_Size = mSize * 100",
            "End Property",
            "Private Property Let IShape_Size(ByVal Value As Long)",
            "    mSize = Value",
            "End Property")),
    ];

    // the program run by engine, twice in its session: what each run did, and what was compiled for the first.
    private static async Task<(string First, string Second, IReadOnlyDictionary<string, CompilationResult> Compiled)> RunTwiceAsync(string program,
        VBExecutionEngine engine)
    {
        (string, string, IReadOnlyDictionary<string, CompilationResult>) made = default;
        using var running = CompiledExecution.Running(engine);
        await ModuleWorkspace.InspectAsync(Classes, program, async (provider, run, runAgain) =>
        {
            var compiled = CompiledExecutionTests.ByName(provider);
            made = (Observed(run), Observed(await runAgain()), compiled);
        }, engine: engine);
        return made;
    }

    // the program run by each engine, each run printing expected: the body of its function Walked.
    private static async Task<CompiledBody> AssertWalkedAsync(string expected, params string[] walked)
    {
        CompiledExecutionTests.RequirePayloads();
        var program = Program(["Option Explicit", "Public Sub Main()", "    Debug.Print Walked()", "End Sub", .. walked]);
        var interpreted = await RunTwiceAsync(program, VBExecutionEngine.Interpreter);
        var run = await RunTwiceAsync(program, VBExecutionEngine.Compiled);

        StringAssert.Contains(interpreted.First, $"| {expected} |");
        Assert.AreEqual(interpreted.First, run.First);
        Assert.AreEqual(interpreted.First, run.Second, "the program run again");
        Assert.IsTrue(run.Compiled.TryGetValue("Walked", out var result), "Walked was not called");
        return result.Body ?? throw new AssertFailedException($"Walked: {string.Join("; ", result.Reasons.Select(reason => $"{reason.Kind} {reason.Detail}"))}");
    }

    // three objects of one class, walked twice: each of the accesses written in the function looks its variable up once, however many objects it meets.
    [TestMethod]
    [DataRow("Walked = Walked * 2 + Points(I).X + Points(I).Y", 4, "1089", DisplayName = "an element of an array")]
    [DataRow("Set P = Points(I): Walked = Walked * 2 + P.X + P.Y", 4, "1089", DisplayName = "an object variable set to each")]
    [DataRow("With Points(I): Walked = Walked * 2 + .X + .Y: End With", 4, "1089", DisplayName = "a With block of each")]
    [DataRow("Set Points(I) = New Point: Points(I).X = Points(I).X + I + Pass: Walked = Walked * 2 + Points(I).X + Points(I).Y", 6, "169",
        DisplayName = "an object made in place of the one before it")]
    public async Task AVariableOfManyObjectsOfAClass_IsLookedUpOnce_AndIsEachObjectsOwn(string body, int accesses, string expected)
    {
        var walked = await AssertWalkedAsync(expected, [
            "Private Function Walked() As Long",
            "    Dim Points(1 To 3) As Point, P As Point, I As Long, Pass As Long",
            "    For I = 1 To 3",
            "        Set Points(I) = New Point",
            "        Points(I).X = I",
            "        Points(I).Y = I * 10",
            "    Next",
            "    For Pass = 1 To 2",
            "        For I = 1 To 3",
            .. body.Split(": ").Select(line => "            " + line),
            "        Next",
            "    Next",
            "End Function"]);

        // the program is run twice, and what it is compiled to, which counts, is kept from one run to the next: each run looks a variable up once.
        const int Runs = 2;
        // under the random walk-back any activation may be handed to the interpreter, which looks every member up.
        if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.IsGreaterThanOrEqualTo((long)accesses * Runs, walked.MembersLookedUp, "each access is compiled code's");
            Assert.IsLessThanOrEqualTo((long)walked.MemberFields.Count * Runs, walked.MembersLookedUp, "each access looks its variable up once a run");
        }
    }

    // a String variable, of the objects in turn.
    [TestMethod]
    public async Task ATextVariableOfManyObjects_IsEachObjectsOwn()
        => _ = await AssertWalkedAsync("abcabc",
            "Private Function Walked() As String",
            "    Dim Points(1 To 3) As Point, I As Long, Pass As Long",
            "    For I = 1 To 3",
            "        Set Points(I) = New Point",
            "        Points(I).Name = Chr$(96 + I)",
            "    Next",
            "    For Pass = 1 To 2",
            "        For I = 1 To 3",
            "            Walked = Walked & Points(I).Name",
            "        Next",
            "    Next",
            "End Function");

    // the declared class, whose variable is read and written, and a class that implements it with a Property, in turn at one access.
    [TestMethod]
    public async Task ObjectsOfTheDeclaredClassAndOfOneThatImplementsIt_InTurn_HaveTheirVariableOrTheirProperty()
        => _ = await AssertWalkedAsync("21430",
            "Private Function Walked() As Long",
            "    Dim Shapes(1 To 4) As IShape, I As Long",
            "    For I = 1 To 4",
            "        If I Mod 2 = 1 Then Set Shapes(I) = New IShape Else Set Shapes(I) = New Square",
            "    Next",
            "    For I = 1 To 4",
            "        Shapes(I).Size = I",
            "    Next",
            "    For I = 1 To 4",
            "        Walked = Walked * 10 + Shapes(I).Size",
            "    Next",
            "End Function");

    // an element that holds Nothing between two that hold an object: error 91 at that one, which leaves the variable assigned as it was.
    [TestMethod]
    public async Task AnElementThatHoldsNothing_BetweenTwoObjects_RaisesError91()
        => _ = await AssertWalkedAsync("1091003",
            "Private Function Walked() As Long",
            "    Dim Points(1 To 3) As Point, I As Long, V As Long",
            "    For I = 1 To 3 Step 2",
            "        Set Points(I) = New Point",
            "        Points(I).X = I",
            "    Next",
            "    On Error Resume Next",
            "    For I = 1 To 3",
            "        Err.Clear",
            "        V = 0",
            "        V = Points(I).X",
            "        Walked = Walked * 1000 + V + Err.Number",
            "    Next",
            "End Function");

    // the variable of one of the objects was given an address, where it is held from then on: it is written there, and its class reads what was written.
    [TestMethod]
    public async Task AVariableGivenAnAddress_AmongObjectsWhoseWasNot_IsWrittenWhereItIsHeld()
        => _ = await AssertWalkedAsync("101102103",
            "Private Function Walked() As Long",
            "    Dim Points(1 To 3) As Point, I As Long",
            "    For I = 1 To 3",
            "        Set Points(I) = New Point",
            "        Points(I).X = I",
            "    Next",
            "    If Not Points(2).Placed() Then Exit Function",
            "    For I = 1 To 3",
            "        Points(I).X = Points(I).X + 100",
            "    Next",
            "    For I = 1 To 3",
            "        Walked = Walked * 1000 + Points(I).Seen()",
            "    Next",
            "End Function");

    // a variable added to the class while the program waits: the objects made before the edit were given it, those made after it have it from the start, and one
    // access reads and writes it of all of them.
    [TestMethod]
    public async Task AVariableAddedToTheClassWhileTheProgramWaits_IsEachObjectsOwn_MadeBeforeTheEditOrAfterIt()
    {
        CompiledExecutionTests.RequirePayloads();
        var spot = ModuleWorkspace.ClassModule("Spot", "Option Explicit", "Public X As Long", "Public Y As Long");
        var program = Program(
            "Option Explicit",
            "Private Spots(1 To 4) As Spot",
            "Public Sub Main()",
            "    Fill 1, 2",
            "    Debug.Print Summed(2)",
            "    Stop",
            "    Fill 3, 4",
            "    Debug.Print Summed(4)",
            "End Sub",
            "Private Sub Fill(ByVal Lowest As Long, ByVal Highest As Long)",
            "    Dim I As Long",
            "    For I = Lowest To Highest",
            "        Set Spots(I) = New Spot",
            "        Spots(I).X = I",
            "    Next",
            "End Sub",
            "Private Function Summed(ByVal N As Long) As Long",
            "    Dim I As Long",
            "    For I = 1 To N",
            "        Summed = Summed * 100 + Spots(I).X",
            "    Next",
            "End Function");
        var editedSpot = spot.Replace("Public Y As Long", "Public Y As Long\r\nPublic Z As Long", StringComparison.Ordinal);
        var edited = program.Replace("        Summed = Summed * 100 + Spots(I).X\r\n",
            "        Spots(I).Z = Spots(I).Z + I * 10\r\n        Summed = Summed * 100 + Spots(I).X + Spots(I).Z\r\n", StringComparison.Ordinal);
        Assert.AreNotEqual(spot, editedSpot);
        Assert.AreNotEqual(program, edited);

        await ModuleWorkspace.InspectAsync([("Spot", spot)], program, async (provider, stopped, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
            CollectionAssert.AreEqual(new[] { "102" }, stopped.Output.Select(line => line.Trim()).ToArray());
            var before = BodyOf(provider, "Summed");

            _ = await ModuleWorkspace.ReloadAsync(provider, ("Spot", ModuleType.ClassModule, editedSpot), ("Program", ModuleType.StdModule, edited));
            var resumed = await new HostDebugResumeHandler(provider, NullLogger<HostDebugResumeHandler>.Instance)
                .Handle(new HostDebugResumeParams(), CancellationToken.None).WaitAsync(SafetyCap);

            Assert.AreEqual(ExecutionOutcome.Completed, resumed.Outcome, resumed.ErrorMessage);
            CollectionAssert.AreEqual(new[] { "11223344" }, resumed.Output.Select(line => line.Trim()).ToArray());
            Assert.AreNotSame(before, BodyOf(provider, "Summed"), "the edited function was compiled");
        }, debug: true, engine: VBExecutionEngine.Compiled);
    }
}
