using RDCore.Runtime.Compiled;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.CompiledBareCallTests;
using static RDCore.Tests.Cli.CompiledDirectCallTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// A call compiled code makes of a small member of a class with no activation of it, on a variable, through an interface, on a class's default instance or
/// on the object of a <c>With</c> block: what the program prints and the error it raises are what they are when the interpreter runs it. The first time
/// compiled code calls a member on an object, whichever object, it calls it as any other.
/// </summary>
[TestClass]
public sealed class CompiledBareMemberCallTests
{
    private static (string Name, string Source) Class(string name, params string[] body) => (name, ModuleWorkspace.ClassModule(name, body));

    private static readonly (string Name, string Source) Sums = Class("Sums",
        "Attribute VB_PredeclaredId = True",
        "Option Explicit",
        "Public Sum As Long",
        "Public Sub Add(ByVal n As Long)",
        "    Sum = Sum + n",
        "End Sub",
        "Public Function Plus(ByVal n As Long) As Long",
        "    Plus = Sum + n",
        "End Function",
        "Public Property Get Total() As Long",
        "    Total = Sum",
        "End Property",
        "Public Property Let Total(ByVal n As Long)",
        "    Sum = n",
        "End Property",
        "Public Sub Take(ByRef n As Long)",
        "    n = n + Sum + 1",
        "End Sub",
        "Public Sub AddOwn()",
        "    Add 1",
        "    Add 2",
        "End Sub",
        "Public Function IsItself() As Boolean",
        "    Dim other As Sums",
        "    Set other = Me",
        "    IsItself = other Is Me",
        "End Function");

    // the ways a member is called on an object, five times over.
    [TestMethod]
    [DataRow("a.Add i", 4, DisplayName = "a Sub that writes a field")]
    [DataRow("r = a.Plus(i)", 4, DisplayName = "a function that reads one")]
    [DataRow("a.Plus i", 4, DisplayName = "a function whose result nothing reads")]
    [DataRow("r = a.Plus(i) * 2 + a.Plus(r)", 9, DisplayName = "two calls in an expression")]
    [DataRow("a.Total = i", 4, DisplayName = "a Property Let")]
    [DataRow("r = a.Total", 4, DisplayName = "a Property Get")]
    [DataRow("a.Take r", 4, DisplayName = "a variable given by reference")]
    [DataRow("a.Take (r)", 4, DisplayName = "a value given by reference")]
    [DataRow("With a: .Add i: r = .Plus(r): End With", 8, DisplayName = "the object of a With block")]
    [DataRow("If i Mod 2 = 0 Then Set c = a Else Set c = b|c.Add i", 4, DisplayName = "two objects in turn")]
    [DataRow("Set a = New Sums: a.Add i", 4, DisplayName = "a new object each time")]
    [DataRow("a.Add i: Set a = Nothing: Set a = b", 4, DisplayName = "the variable set to Nothing after the call")]
    [DataRow("a.AddOwn", 0, DisplayName = "a member that calls others of its own object")]
    [DataRow("r = a.IsItself", 0, DisplayName = "a member that reads Me")]
    [DataRow("If i = 3 Then Set a = Nothing|a.Add i: r = Err.Number: Err.Clear|If a Is Nothing Then Set a = b", 3, DisplayName = "on Nothing once")]
    public async Task AMemberOfAnObject_IsCalledWithNoActivation(string body, int bare)
        => StringAssert.StartsWith(await AssertAlikeAsync(Printing([
            "Private Function Go() As String",
            "    On Error Resume Next",
            "    Dim i As Long, r As Long, a As Sums, b As Sums, c As Sums",
            "    Set a = New Sums: Set b = New Sums",
            "    For i = 1 To 5",
            .. body.Split('|').Select(line => "        " + line),
            "        Go = Go & r & \",\" & a.Sum & \",\" & b.Sum & \"e\" & Err.Number & \" \"",
            "    Next",
            "End Function"]), bare, classes: Sums), "Completed");

    // what a member does to its own object, the calls counted in the member itself: its calls of others, a field it gives by reference to one that reads the
    // same field, a call of itself, and the last variable that refers to its object set to Nothing while it runs.
    [TestMethod]
    [DataRow("AddTwice", 9, DisplayName = "calls of a member that writes a field")]
    [DataRow("DoubleOwn", 4, DisplayName = "a field given by reference to a member that reads it too")]
    [DataRow("Down", 0, DisplayName = "a member that calls itself")]
    [DataRow("Leave", 0, DisplayName = "the variable set to Nothing by the member called on it")]
    public async Task AMemberThatReachesItsOwnObject_LeavesItAsTheInterpreterDoes(string member, int bare)
        => StringAssert.StartsWith(await AssertAlikeAsync(Program(
            "Public Held As Own, Trail As String",
            "Public Sub Main()",
            "    Dim i As Long",
            "    For i = 1 To 5",
            "        Set Held = New Own",
            "        Held.x = i",
            $"        Held.{member} i",
            "        If Held Is Nothing Then Trail = Trail & \"none \" Else Trail = Trail & Held.x & \" \"",
            "    Next",
            "    Debug.Print Trail",
            "End Sub"), bare, caller: member, classes: Class("Own",
                "Public x As Long",
                "Public Sub Add(ByVal n As Long)", "    x = x + n", "End Sub",
                "Public Sub Take(ByRef n As Long)", "    n = n + x + 1", "End Sub",
                "Public Sub AddTwice(ByVal n As Long)", "    Add n", "    Add n", "End Sub",
                "Public Sub DoubleOwn(ByVal n As Long)", "    Take x", "End Sub",
                "Public Function Down(ByVal n As Long) As Long", "    x = x + 1", "    If n > 0 Then Down = Down(n - 1) + 1", "End Function",
                "Public Sub Leave(ByVal n As Long)", "    Set Held = Nothing", "    x = x + n", "    Trail = Trail & x & \" \"", "End Sub",
                "Private Sub Class_Terminate()", "    Trail = Trail & \"gone\" & x & \" \"", "End Sub")), "Completed");

    // a variable declared WithEvents is one a member is called on as any other, and the events the object raises are still handled.
    [TestMethod]
    public async Task AMemberOfAnObjectHeldWithEvents_IsCalledAndItsEventsAreHandled()
        => StringAssert.Contains(await AssertAlikeAsync(Printing(
            "Private Function Go() As String",
            "    Dim i As Long, l As Listener",
            "    Set l = New Listener",
            "    For i = 1 To 5",
            "        l.Hear i",
            "    Next",
            "    Go = l.Heard",
            "End Function"), bare: null, classes:
            [
                Class("Bell", "Public Event Rang(ByVal n As Long)", "Private x As Long", "Public Sub Add(ByVal n As Long)", "    x = x + n", "End Sub",
                    "Public Sub Ring()", "    RaiseEvent Rang(x)", "End Sub"),
                Class("Listener", "Private WithEvents mBell As Bell", "Public Heard As String", "Private Sub Class_Initialize()", "    Set mBell = New Bell", "End Sub",
                    "Public Sub Hear(ByVal n As Long)", "    mBell.Add n", "    mBell.Ring", "End Sub",
                    "Private Sub mBell_Rang(ByVal n As Long)", "    Heard = Heard & n & \" \"", "End Sub"),
            ]), "| 1 3 6 10 15 |");

    // the default instance is made by the interpreter at the first call.
    [TestMethod]
    public async Task AMemberOfTheDefaultInstance_IsCalledWithNoActivation()
        => StringAssert.Contains(await AssertAlikeAsync(Printing(
            "Private Function Go() As String",
            "    Dim i As Long, r As Long",
            "    Sums.Sum = 10",
            "    For i = 1 To 5",
            "        r = r + Sums.Plus(i)",
            "    Next",
            "    Go = r",
            "End Function"), bare: 4, classes: Sums), "| 65 |");

    // what a member does to its object is done once: one that could give up after it wrote a field is called with an activation.
    [TestMethod]
    [DataRow("x = x + n", 4, 0, DisplayName = "a field written last")]
    [DataRow("x = x + n|y = n", 4, 0, DisplayName = "written, then another with what cannot fail")]
    [DataRow("x = x + n|y = y + 1", 0, 0, DisplayName = "written, then another counted")]
    [DataRow("x = x + n|y = n \\ (n - 3)", 0, 0, DisplayName = "written, then a division")]
    [DataRow("x = x + n \\ (n - 3)", 3, 1, DisplayName = "a division, then written")]
    [DataRow("x = x + n * 536870912", 1, 3, DisplayName = "an overflow before it is written")]
    [DataRow("If n = 3 Then Err.Raise 1000, \"T\", \"no\"|x = x + n", 3, 1, DisplayName = "an error raised in one branch")]
    public async Task AMemberThatWritesAField_WritesItOnce(string body, int bare, int givenUp)
        => await AssertAlikeAsync(Printing(
            "Private Function Go() As String",
            "    On Error Resume Next",
            "    Dim i As Long, t As New T",
            "    Set t = New T",
            "    For i = 1 To 5",
            "        t.Run i",
            "        Go = Go & t.x & \",\" & t.y & \"e\" & Err.Number & \" \"",
            "        Err.Clear",
            "    Next",
            "End Function"), bare, givenUp, classes: Class("T", ["Public x As Long, y As Long", "Public Sub Run(ByVal n As Long)",
                .. body.Split('|').Select(line => "    " + line), "End Sub"]));

    // an error nothing handles has the line, the number and the stack trace the interpreter gives.
    [TestMethod]
    public async Task AMemberThatFails_RaisesTheErrorTheInterpreterRaises()
        => StringAssert.Contains(await AssertAlikeAsync(Printing(
            "Private Function Go() As String",
            "    Dim i As Long, a As Sums",
            "    Set a = New Sums",
            "    For i = 1 To 40",
            "        a.Add 100000000",
            "    Next",
            "End Function"), bare: 20, givenUp: 1, classes: Sums), "Add@");

    // a call through an interface finds the member of each object's own class, and its fields.
    [TestMethod]
    public async Task TwoClassesBehindOneInterface_AreCalledInTurnWithNoActivation()
        => StringAssert.Contains(await AssertAlikeAsync(Printing(
            "Private Function Go() As String",
            "    Dim i As Long, r As Long, s As IShape, a As IShape, b As IShape",
            "    Set a = New Square: Set b = New Strip",
            "    For i = 1 To 6",
            "        If i Mod 2 = 0 Then Set s = a Else Set s = b",
            "        s.Grow i",
            "        r = r * 10 + s.Area",
            "    Next",
            "    Go = r",
            "End Function"), bare: 8, classes:
            [
                Class("IShape", "Public Sub Grow(ByVal n As Long)", "End Sub", "Public Property Get Area() As Long", "End Property"),
                Class("Square", "Implements IShape", "Private unused As Double, side As Long",
                    "Private Sub IShape_Grow(ByVal n As Long)", "    side = side + n", "End Sub",
                    "Private Property Get IShape_Area() As Long", "    IShape_Area = side * side", "End Property"),
                Class("Strip", "Implements IShape", "Private length As Long",
                    "Private Sub IShape_Grow(ByVal n As Long)", "    length = length + n * 2", "End Sub",
                    "Private Property Get IShape_Area() As Long", "    IShape_Area = length", "End Property"),
            ]), "Completed");

    // each scalar type as a field, a parameter and a result.
    [TestMethod]
    [DataRow("Byte")]
    [DataRow("Integer")]
    [DataRow("LongLong")]
    [DataRow("LongPtr")]
    [DataRow("Boolean")]
    [DataRow("Currency")]
    [DataRow("Single")]
    [DataRow("Double")]
    [DataRow("Date")]
    public async Task AFieldOfEachScalarType_IsReadAndWritten(string type)
        => await AssertAlikeAsync(Printing(
            "Private Function Go() As String",
            $"    Dim i As Long, v As {type}, t As T",
            "    Set t = New T",
            "    For i = 1 To 4",
            "        v = i",
            "        v = t.Swapped(v)",
            "        Go = Go & CStr(v) & \" \"",
            "    Next",
            "End Function"), bare: 3, classes: Class("T", $"Private x As {type}", $"Public Function Swapped(ByVal n As {type}) As {type}",
                "    Swapped = x", "    x = n", "End Function"));

    // a field given an address while the program runs is the same variable, whichever way it is read and written. The object holds it otherwise from then on, so
    // the calls after that are made with an activation: also when a Static one of its members declares was given a place in the object meanwhile, where the
    // object then holds its fields otherwise too.
    [TestMethod]
    [DataRow("If i = 3 Then t.Locate", 2, DisplayName = "the field alone")]
    [DataRow("If i = 2 Then t.Counts|If i = 4 Then t.Locate", 3, DisplayName = "after a Static of the object")]
    public async Task AFieldGivenAnAddressBetweenTwoCalls_IsStillTheObjects(string between, int bare)
        => StringAssert.Contains(await AssertAlikeAsync(Printing([
            "Private Function Go() As String",
            "    Dim i As Long, t As T",
            "    Set t = New T",
            "    For i = 1 To 6",
            "        t.Add i",
            .. between.Split('|').Select(line => "        " + line),
            "    Next",
            "    Go = t.x",
            "End Function"]), bare, classes: Class("T", "Public x As Long, at As Variant", "Public Sub Add(ByVal n As Long)", "    x = x + n", "End Sub",
                "Public Sub Counts()", "    Static n As Long", "    n = n + 1", "End Sub", "Public Sub Locate()", "    at = VarPtr(x)", "End Sub")), "| 21 |");

    // the object is let go of by the statement after the call: its Class_Terminate runs there, and reads what the member wrote.
    [TestMethod]
    public async Task AnObjectLetGoOfAfterTheCall_IsTerminatedThere()
        => StringAssert.Contains(await AssertAlikeAsync(Program(
            "Public Trail As String",
            "Public Sub Main()",
            "    Go",
            "    Debug.Print Trail",
            "End Sub",
            "Private Sub Go()",
            "    Dim i As Long, t As T",
            "    For i = 1 To 3",
            "        Set t = New T",
            "        t.Add i",
            "        Trail = Trail & \"called \"",
            "        Set t = Nothing",
            "        Trail = Trail & \"after \"",
            "    Next",
            "End Sub"), bare: 2, classes: Class("T", "Private x As Long", "Public Sub Add(ByVal n As Long)", "    x = x + n", "End Sub",
                "Private Sub Class_Terminate()", "    Trail = Trail & \"gone\" & x & \" \"", "End Sub")),
            "called gone1 after called gone2 after called gone3 after");

    // a member called where the call stack has no room for it is error 28, as it is when it is called with an activation.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AMemberCalledAtTheTopOfTheCallStack_RaisesError28WhereTheInterpreterDoes()
        => StringAssert.Contains(await AssertAlikeAsync(Program(
            "Private a As New Sums",
            "Public Sub Main()",
            "    Debug.Print Go()",
            "End Sub",
            "Private Function Go() As String",
            "    On Error Resume Next",
            "    Dim n As Long",
            "    For n = 4994 To 5000",
            "        a.Sum = 0",
            "        Down n",
            "        Go = Go & a.Sum & \"e\" & Err.Number & \" \"",
            "        Err.Clear",
            "    Next",
            "End Function",
            "Private Sub Down(ByVal n As Long)",
            "    Dim held As String",
            "    If n > 0 Then Down n - 1",
            "    a.Add 1",
            "End Sub"), bare: null, classes: Sums), "0e28");

    // a procedure the member calls, loaded again, the class as it was: the next call runs it as it now is.
    [TestMethod]
    public async Task AProcedureTheMemberCalls_LoadedAgain_IsCalledAsItNowIs()
    {
        CompiledExecutionTests.RequirePayloads();
        static string Calling(string twice) => Program(
            "Public Sub Main()",
            "    Debug.Print Outer(3)",
            "End Sub",
            "Public Function Twice(ByVal x As Long) As Long",
            $"    Twice = {twice}",
            "End Function");
        var outer = ModuleWorkspace.StandardModule("Callers",
            "Private t As New T",
            "Public Function Outer(ByVal n As Long) As Long",
            "    Dim i As Long, u As Long",
            "    For i = 1 To n",
            "        u = u + t.Middle(i)",
            "    Next",
            "    Outer = u",
            "End Function");

        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            using var running = CompiledExecution.Running(engine);
            await ModuleWorkspace.InspectAsync([Class("T", "Public Function Middle(ByVal n As Long) As Long", "    Middle = Twice(n) + 1", "End Function")], Calling("x * 2"), async (provider, first, _) =>
            {
                StringAssert.Contains(Observed(first), "| 15 |");
                StringAssert.Contains(Observed(await RunWithAsync(provider, Calling("x * 3"))), "| 21 |", engine.ToString());
                if (engine is VBExecutionEngine.Compiled && !CompiledExecution.HandsOverAtRandom)
                {
                    Assert.IsGreaterThan(0L, BodyOf(provider, "Outer").BareCalls);
                }
            }, engine: engine, modules: [("Callers", outer)]);
        }
    }

    // an object a variable of a module keeps from one run to the next, its class edited between them: the calls of the next run are of the class as it is then.
    [TestMethod]
    public async Task AnObjectKeptWhileItsClassIsEdited_IsCalledAsItsClassNowIs()
    {
        CompiledExecutionTests.RequirePayloads();
        static string Adding(string added) => ModuleWorkspace.ClassModule("T", "Public x As Long", "Public Sub Add(ByVal n As Long)", $"    x = x + {added}", "End Sub");
        var callers = ModuleWorkspace.StandardModule("Callers",
            "Private t As T",
            "Public Function Outer(ByVal n As Long) As Long",
            "    Dim i As Long",
            "    If t Is Nothing Then Set t = New T",
            "    For i = 1 To n",
            "        t.Add i",
            "    Next",
            "    Outer = t.x",
            "End Function");
        var program = Program("Public Sub Main()", "    Debug.Print Outer(3)", "End Sub");
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            using var running = CompiledExecution.Running(engine);
            await ModuleWorkspace.InspectAsync([("T", Adding("n"))], program, async (provider, first, _) =>
            {
                StringAssert.Contains(Observed(first), "| 6 |", engine.ToString());
                var before = engine is VBExecutionEngine.Compiled ? BodyOf(provider, "Outer") : null;
                Assert.IsEmpty(await ModuleWorkspace.ReloadOnlyAsync(provider, ["T"], ("T", ModuleType.ClassModule, Adding("n * 100")),
                    ("Callers", ModuleType.StdModule, callers), ("Program", ModuleType.StdModule, program)));
                StringAssert.Contains(Observed(await RunWithAsync(provider, program)), "| 606 |", engine.ToString());
                if (engine is VBExecutionEngine.Compiled && !CompiledExecution.HandsOverAtRandom)
                {
                    Assert.AreEqual(2L, before!.BareCalls);
                    Assert.AreEqual(2L, BodyOf(provider, "Outer").BareCalls);
                }
            }, engine: engine, modules: [("Callers", callers)]);
        }
    }

    // under a debugger, which may stop in any member, every call has its activation.
    [TestMethod]
    public async Task UnderADebugger_NoMemberIsCalledWithNoActivation()
    {
        CompiledExecutionTests.RequirePayloads();
        using var running = CompiledExecution.Running(VBExecutionEngine.Compiled);
        await ModuleWorkspace.InspectAsync([Sums], Printing(
            "Private Function Go() As String",
            "    Dim i As Long, a As Sums",
            "    Set a = New Sums",
            "    For i = 1 To 3",
            "        a.Add i",
            "    Next",
            "    Go = a.Sum",
            "End Function"), (provider, run, _) =>
        {
            StringAssert.Contains(Observed(run), "| 6 |");
            if (!CompiledExecution.HandsOverAtRandom)
            {
                Assert.AreEqual(0L, BodyOf(provider, "Go").BareCalls);
            }

            return Task.CompletedTask;
        }, debug: true, engine: VBExecutionEngine.Compiled);
    }
}
