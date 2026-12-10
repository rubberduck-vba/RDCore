using RDCore.Runtime.Compiled;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.CompiledDirectCallTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// A call compiled code makes of a member of an object (MS-VBAL §5.6.12), of the default member of one (MS-VBAL §5.6.13), or a Property Let of one: the
/// member the object's class invokes for it, the member implementing it on an object of a class that implements the declared class as an interface
/// (MS-VBAL §5.3.1.9), is looked up once for a class, and again only on an object of another class than at the last call. A program runs the same either way.
/// </summary>
[TestClass]
[TestCategory(TestCategories.Slow)]
public sealed class CompiledMemberLookupTests
{
    private static readonly (string Name, string Source)[] Classes =
    [
        ("Squares", ModuleWorkspace.ClassModule("Squares", "Option Explicit",
            "Private m As Long",
            "Public Property Let Bias(ByVal N As Long)",
            "    m = N",
            "End Property",
            "Public Function Value(ByVal N As Long) As Long",
            "Attribute Value.VB_UserMemId = 0",
            "    Value = N * N + m",
            "End Function")),
        ("Cubes", ModuleWorkspace.ClassModule("Cubes", "Option Explicit",
            "Implements Squares",
            "Private m As Long",
            "Private Property Let Squares_Bias(ByVal N As Long)",
            "    m = N * 100",
            "End Property",
            "Private Function Squares_Value(ByVal N As Long) As Long",
            "    Squares_Value = N * N * N + m",
            "End Function")),
        ("Ones", ModuleWorkspace.ClassModule("Ones", "Option Explicit",
            "Public Function Value(ByVal N As Long) As Long",
            "Attribute Value.VB_UserMemId = 0",
            "    Value = N",
            "End Function")),
        ("Twos", ModuleWorkspace.ClassModule("Twos", "Option Explicit",
            "Public Function Value(ByVal N As Long, Optional ByVal M As Long = 10) As Long",
            "    Value = N + M",
            "End Function",
            "Public Function Twice(ByVal N As Long) As Long",
            "Attribute Twice.VB_UserMemId = 0",
            "    Twice = N * 2",
            "End Function")),
        ("Blank", ModuleWorkspace.ClassModule("Blank", "Option Explicit",
            "Public Count As Long")),
    ];

    // the program run to its end with engine: what it did, and the bodies compiled for it, by name.
    private static async Task<(string Observed, IReadOnlyDictionary<string, CompilationResult> Compiled)> RunAsync(string program, VBExecutionEngine engine)
    {
        (string, IReadOnlyDictionary<string, CompilationResult>) made = default;
        using var running = CompiledExecution.Running(engine);
        await ModuleWorkspace.InspectAsync(Classes, program, (provider, run, _) =>
        {
            made = (Observed(run), CompiledExecutionTests.ByName(provider));
            return Task.CompletedTask;
        }, engine: engine);
        return made;
    }

    private static CompiledBody Body(IReadOnlyDictionary<string, CompilationResult> compiled, string name)
    {
        Assert.IsTrue(compiled.TryGetValue(name, out var result), $"{name} was not called");
        return result.Body
            ?? throw new AssertFailedException($"{name}: {string.Join("; ", result.Reasons.Select(reason => $"{reason.Kind} {reason.Detail}"))}");
    }

    // a Property Let, the default member and the same member named, on an object of the declared class, then of a class implementing it: three calls
    // looked up for each class, whatever the number of times they are made. Then the default member on objects of the two classes in turn: looked up at
    // each call.
    [TestMethod]
    public async Task TheMemberAClassInvokesForACall_IsLookedUpOnceForTheClass()
    {
        var program = Program(
            "Public Sub Main()",
            "    Dim S As Squares, T As String",
            "    Set S = New Squares",
            "    T = Summed(S) & \",\"",
            "    Set S = New Cubes",
            "    Debug.Print T & Summed(S) & \",\" & Alternated()",
            "End Sub",
            "Private Function Summed(ByVal S As Squares) As Long",
            "    Dim I As Long, T As Long",
            "    For I = 1 To 3",
            "        S.Bias = I",
            "        T = T + S(I) + S.Value(I)",
            "    Next",
            "    Summed = T",
            "End Function",
            "Private Function Alternated() As Long",
            "    Dim A As Squares, B As Squares, S As Squares, I As Long, T As Long",
            "    Set A = New Squares",
            "    Set B = New Cubes",
            "    For I = 1 To 4",
            "        If I Mod 2 = 1 Then Set S = A Else Set S = B",
            "        T = T + S(I)",
            "    Next",
            "    Alternated = T",
            "End Function");
        CompiledExecutionTests.RequirePayloads();
        var interpreted = await RunAsync(program, VBExecutionEngine.Interpreter);
        var (observed, compiled) = await RunAsync(program, VBExecutionEngine.Compiled);
        Assert.AreEqual(interpreted.Observed, observed);
        StringAssert.Contains(observed, "| 40,1272,82 |");

        // under the random walk-back any activation may be handed to the interpreter, which looks every member up.
        if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.AreEqual(6L, Body(compiled, "Summed").MembersLookedUp, "Summed's three calls, for each of the two classes");
            Assert.AreEqual(4L, Body(compiled, "Alternated").MembersLookedUp, "Alternated's call, for an object of another class each time");
        }
    }

    // one call site given an object of another class at each pass: As Object, a member of the same name taking another number of arguments, another
    // default member, an object with no such member (error 438) and Nothing (error 91); declared as a class, an object of the class, one of a class
    // implementing it, and Nothing, whose class is not looked up. What is called is the member the object of each pass invokes, as the interpreter calls it.
    [TestMethod]
    public async Task OneCallSite_GivenObjectsOfOtherClasses_CallsTheMemberEachObjectInvokes()
    {
        var program = Program(
            "Public Sub Main()",
            "    Debug.Print Late() & \"|\" & Declared()",
            "End Sub",
            "Private Function Pick(ByVal I As Long) As Object",
            "    Select Case I Mod 4",
            "        Case 1: Set Pick = New Ones",
            "        Case 2: Set Pick = New Twos",
            "        Case 3: Set Pick = New Blank",
            "    End Select",
            "End Function",
            "Private Function Late() As String",
            "    Dim O As Object, I As Long, T As String",
            "    On Error Resume Next",
            "    For I = 1 To 8",
            "        Set O = Pick(I)",
            "        Err.Clear",
            "        T = T & O.Value(I) & \":\" & O(I)",
            "        T = T & \"/\" & Err.Number & \",\"",
            "    Next",
            "    Late = T",
            "End Function",
            "Private Function Declared() As String",
            "    Dim S As Squares, I As Long, R As Long, T As String",
            "    On Error Resume Next",
            "    For I = 1 To 6",
            "        Select Case I Mod 3",
            "            Case 1: Set S = New Squares",
            "            Case 2: Set S = New Cubes",
            "            Case 0: Set S = Nothing",
            "        End Select",
            "        Err.Clear",
            "        R = -1",
            "        R = S(I)",
            "        T = T & R & \"/\" & Err.Number & \",\"",
            "    Next",
            "    Declared = T",
            "End Function");
        CompiledExecutionTests.RequirePayloads();
        var interpreted = await RunAsync(program, VBExecutionEngine.Interpreter);
        var (observed, compiled) = await RunAsync(program, VBExecutionEngine.Compiled);
        Assert.AreEqual(interpreted.Observed, observed);
        StringAssert.Contains(observed, "| 1:1/0,12:4/0,/438,/91,5:5/0,16:12/0,/438,/91,|1/0,8/0,-1/91,16/0,125/0,-1/91, |");

        // under the random walk-back any activation may be handed to the interpreter, which looks every member up.
        if (!CompiledExecution.HandsOverAtRandom)
        {
            var stepped = string.Join("; ", compiled["Declared"].Stepped.Select(reason => $"{reason.Kind} {reason.Detail}"));
            Assert.AreEqual(4L, Body(compiled, "Declared").MembersLookedUp,
                $"Declared's call, for each object of another class than the last, Nothing not ({stepped})");
        }
    }
}
