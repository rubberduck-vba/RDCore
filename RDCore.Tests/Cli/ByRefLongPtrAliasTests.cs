using RDCore.Runtime.Compiled;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Cli;

/// <summary>
/// A <c>LongPtr</c> is an alias of <c>LongLong</c> in a 64-bit environment and of <c>Long</c> in a 32-bit one (<strong>MS-VBAL §2.2</strong>), so a variable
/// declared as either name is one a <c>ByRef</c> parameter declared as the other is a second name for (<strong>MS-VBAL §5.3.1.11</strong>), in both engines,
/// and a variable of any other type is a mismatch. A <c>LongPtr</c> counts a loop, selects a <c>Case</c> and is converted as what it
/// is an alias of.
/// </summary>
/// <remarks>
/// Each variable is 41, and the procedure given it adds 1: 42 is a variable passed by reference, 41 a copy. Observed in Excel (64-bit) for a variable, an
/// element of an array, a field of a record, a call bound late, and a mismatch between a <c>Long</c> and a <c>LongPtr</c>. The rows of an event, of
/// <c>CallByName</c>, of a <c>Variant</c> and of a 32-bit environment follow from MS-VBAL §2.2.
/// </remarks>
[TestClass]
[TestCategory("MS-VBAL 5.3.1.11 Procedure Invocation Argument Processing")]
public sealed class ByRefLongPtrAliasTests
{
    private static string Program(params string[] lines) => string.Join("\r\n", ["Attribute VB_Name = \"Program\"", "Option Explicit", .. lines, ""]);

    private static string Bump(string parameter) => $"Private Sub Bump(ByRef p As {parameter})\r\n    p = p + 1\r\nEnd Sub";

    // what the program printed, or the error it ended with; and what was compiled of it.
    private static async Task<(string Printed, IReadOnlyDictionary<string, CompilationResult> Compiled)> RunAsync(
        VBExecutionEngine engine, bool is64Bit, string program, IReadOnlyList<(string Name, string Source)> classes)
    {
        (string Printed, IReadOnlyDictionary<string, CompilationResult> Compiled) made = (string.Empty, new Dictionary<string, CompilationResult>());
        await ModuleWorkspace.InspectAsync(classes, program, (provider, run, _) =>
        {
            made = (run.Outcome is ExecutionOutcome.Completed
                ? string.Join(" | ", run.Output.Select(line => line.Trim()))
                : $"{run.Outcome} {run.ErrorNumber} {run.ErrorMessage}", CompiledExecutionTests.ByName(provider));
            return Task.CompletedTask;
        }, engine: engine, environment: profile => profile with { Is64Bit = is64Bit });
        return made;
    }

    // the program printing the same in both engines, each named in what is compared, so that a failure says which one differs; and each procedure named
    // compiled when the compiled engine runs it.
    private static async Task AssertPrintsAsync(string expected, bool is64Bit, string program, IReadOnlyList<(string Name, string Source)>? classes = null,
        params string[] compiled)
    {
        CompiledExecutionTests.RequirePayloads();
        var interpreted = await RunAsync(VBExecutionEngine.Interpreter, is64Bit, program, classes ?? []);
        var run = await RunAsync(VBExecutionEngine.Compiled, is64Bit, program, classes ?? []);

        Assert.AreEqual($"interpreter: {expected}; compiled: {expected}", $"interpreter: {interpreted.Printed}; compiled: {run.Printed}");
        foreach (var name in compiled)
        {
            Assert.IsTrue(run.Compiled.TryGetValue(name, out var result) && result.Body is not null, $"{name} is compiled");
        }
    }

    // both procedures are compiled in the compiled engine, whose call shares the variable's cell by its kind.
    [TestMethod]
    [DataRow(true, "LongLong", "LongPtr", DisplayName = "64-bit, a LongLong to a LongPtr")]
    [DataRow(true, "LongPtr", "LongLong", DisplayName = "64-bit, a LongPtr to a LongLong")]
    [DataRow(false, "Long", "LongPtr", DisplayName = "32-bit, a Long to a LongPtr")]
    [DataRow(false, "LongPtr", "Long", DisplayName = "32-bit, a LongPtr to a Long")]
    public async Task AVariable_GivenToAParameterOfTheOtherName_IsTheVariable(bool is64Bit, string variable, string parameter)
        => await AssertPrintsAsync("42", is64Bit, Program(
            Bump(parameter),
            $"Private Function Bumped() As {variable}",
            $"    Dim v As {variable}",
            "    v = 41",
            "    Bump v",
            "    Bumped = v",
            "End Function",
            "Public Sub Main()",
            "    Debug.Print Bumped()",
            "End Sub"), null, "Bump", "Bumped");

    // the one variable is of the same type and width under both names, and the caller's is still one that its own declared type is read and written as.
    [TestMethod]
    [DataRow(true, "LongLong", "LongPtr", "LongLong 20 8", DisplayName = "64-bit, a LongLong to a LongPtr")]
    [DataRow(true, "LongPtr", "LongLong", "LongLong 20 8", DisplayName = "64-bit, a LongPtr to a LongLong")]
    [DataRow(false, "Long", "LongPtr", "Long 3 4", DisplayName = "32-bit, a Long to a LongPtr")]
    [DataRow(false, "LongPtr", "Long", "Long 3 4", DisplayName = "32-bit, a LongPtr to a Long")]
    public async Task BothNames_SayTheSameOfTheVariable(bool is64Bit, string variable, string parameter, string type)
        => await AssertPrintsAsync($"41 {type} | 42 {type} | 42 {type} | 84 {type}", is64Bit, Program(
            $"Private Sub Change(ByRef p As {parameter})",
            "    Debug.Print p & \" \" & TypeName(p) & \" \" & VarType(p) & \" \" & LenB(p)",
            "    p = p + 1",
            "    Debug.Print p & \" \" & TypeName(p) & \" \" & VarType(p) & \" \" & LenB(p)",
            "End Sub",
            "Public Sub Main()",
            $"    Dim v As {variable}",
            "    v = 41",
            "    Change v",
            "    Debug.Print v & \" \" & TypeName(v) & \" \" & VarType(v) & \" \" & LenB(v)",
            "    v = v * 2",
            "    Debug.Print v & \" \" & TypeName(v) & \" \" & VarType(v) & \" \" & LenB(v)",
            "End Sub"));

    // the parameter is where the variable is, and is still the variable once its address is taken; it counts a loop as the variable would.
    [TestMethod]
    [DataRow(true, "LongLong", "LongPtr", DisplayName = "64-bit, a LongLong to a LongPtr")]
    [DataRow(true, "LongPtr", "LongLong", DisplayName = "64-bit, a LongPtr to a LongLong")]
    [DataRow(false, "Long", "LongPtr", DisplayName = "32-bit, a Long to a LongPtr")]
    [DataRow(false, "LongPtr", "Long", DisplayName = "32-bit, a LongPtr to a Long")]
    public async Task TheParameter_IsAtTheVariablesAddress_AndCountsALoopInIt(bool is64Bit, string variable, string parameter)
        => await AssertPrintsAsync("True | 4", is64Bit, Program(
            "Private At As LongPtr",
            $"Private Sub Count(ByRef p As {parameter})",
            "    Debug.Print VarPtr(p) = At",
            "    For p = 1 To 3",
            "    Next",
            "End Sub",
            "Public Sub Main()",
            $"    Dim v As {variable}",
            "    At = VarPtr(v)",
            "    Count v",
            "    Debug.Print v",
            "End Sub"));

    // a LongPtr counts as the integer it is an alias of, wherever it is: up, by a step, down by one, left by an Exit For, and to an end converted to its type.
    // Each loop prints how many times its body ran, the counter after it, and the counter's type.
    [TestMethod]
    [DataRow(true, "", "    Dim i As LongPtr", "i", "LongLong", DisplayName = "64-bit, a local")]
    [DataRow(true, "Private i As LongPtr", "", "i", "LongLong", DisplayName = "64-bit, a module variable")]
    [DataRow(true, "", "    Static i As LongPtr", "i", "LongLong", DisplayName = "64-bit, a Static")]
    [DataRow(true, "", "    Dim a(0 To 1) As LongPtr", "a(1)", "LongLong", DisplayName = "64-bit, an element of an array")]
    [DataRow(false, "", "    Dim i As LongPtr", "i", "Long", DisplayName = "32-bit, a local")]
    [DataRow(false, "Private i As LongPtr", "", "i", "Long", DisplayName = "32-bit, a module variable")]
    [DataRow(false, "", "    Static i As LongPtr", "i", "Long", DisplayName = "32-bit, a Static")]
    [DataRow(false, "", "    Dim a(0 To 1) As LongPtr", "a(1)", "Long", DisplayName = "32-bit, an element of an array")]
    public async Task ALongPtr_CountsALoop(bool is64Bit, string ofTheModule, string ofTheProcedure, string counter, string type)
    {
        string[] Loop(string clause, string leave) =>
        [
            "    n = 0", $"    For {counter} = {clause}", leave, "        n = n + 1", "    Next",
            $"    Debug.Print n & \" \" & {counter} & \" \" & TypeName({counter})",
        ];

        await AssertPrintsAsync($"3 4 {type} | 3 13 {type} | 3 -1 {type} | 3 4 {type} | 3 4 {type}", is64Bit, Program(
        [
            ofTheModule,
            "Public Sub Main()",
            ofTheProcedure,
            "    Dim n As Long",
            .. Loop("1 To 3", ""),
            .. Loop("1 To 10 Step 4", ""),
            .. Loop("5 To 1 Step -2", ""),
            .. Loop("1 To 10", $"        If {counter} = 4 Then Exit For"),
            .. Loop("1 To 2.6", ""),
            "End Sub",
        ]));
    }

    // the loop is compiled in the compiled engine.
    [TestMethod]
    [DataRow(true, DisplayName = "64-bit")]
    [DataRow(false, DisplayName = "32-bit")]
    public async Task ALoopCountedInALongPtr_IsCompiled(bool is64Bit)
        => await AssertPrintsAsync("10", is64Bit, Program(
            "Private Function Added(ByVal n As Long) As LongPtr",
            "    Dim i As LongPtr, k As LongPtr",
            "    For i = 1 To n",
            "        k = k + i",
            "    Next",
            "    Added = k",
            "End Function",
            "Public Sub Main()",
            "    Debug.Print Added(4)",
            "End Sub"), null, "Added");

    // past the largest Long, a 64-bit LongPtr counts on; a 32-bit one overflows at the Next, which leaves it as it was.
    [TestMethod]
    [DataRow(true, "2 0 2147483648", DisplayName = "64-bit")]
    [DataRow(false, "2 6 2147483647", DisplayName = "32-bit")]
    public async Task ALongPtrCounter_HasTheRangeOfItsAlias(bool is64Bit, string expected)
        => await AssertPrintsAsync(expected, is64Bit, Program(
            "Public Sub Main()",
            "    Dim i As LongPtr, n As Long",
            "    On Error GoTo Done",
            "    For i = 2147483646 To 2147483647",
            "        n = n + 1",
            "    Next",
            "Done:",
            "    Debug.Print n & \" \" & Err.Number & \" \" & i",
            "End Sub"));

    // a For whose end raised an error has an end of 0, and a step of 1 for a counter of an integer type (RD-VBAL §5.4.2.3): the body runs once. A step of 0
    // would run it until the Exit For. The Long is a control.
    [TestMethod]
    [DataRow(true, "LongPtr", DisplayName = "64-bit, a LongPtr")]
    [DataRow(false, "LongPtr", DisplayName = "32-bit, a LongPtr")]
    [DataRow(true, "Colour", DisplayName = "64-bit, an Enum")]
    [DataRow(true, "Long", DisplayName = "64-bit, a Long")]
    public async Task ACounterWhoseForFailed_StepsBy1(bool is64Bit, string counter)
        => await AssertPrintsAsync("1 1", is64Bit, Program(
            "Private Enum Colour",
            "    Red = 41",
            "End Enum",
            "Public Sub Main()",
            $"    Dim i As {counter}, n As Long, k As Long",
            "    On Error Resume Next",
            "    For i = 1 To 10 \\ n",
            "        k = k + 1",
            "        If k > 2 Then Exit For",
            "    Next",
            "    Debug.Print i & \" \" & k",
            "End Sub"));

    // the value of a Case is converted to the type of a LongPtr selector, and "1.6" is 2; a LongPtr is compared with a Single selector at its exact value,
    // which no Single is (RD-VBAL §5.4.2.10).
    [TestMethod]
    [DataRow(true, DisplayName = "64-bit")]
    [DataRow(false, DisplayName = "32-bit")]
    public async Task ASelectCase_TakesALongPtrAsItsAlias(bool is64Bit)
        => await AssertPrintsAsync("match | else", is64Bit, Program(
            "Public Sub Main()",
            "    Dim p As LongPtr, s As Single, v As Variant",
            "    p = 2",
            "    v = \"1.6\"",
            "    Select Case p",
            "        Case v: Debug.Print \"match\"",
            "        Case Else: Debug.Print \"else\"",
            "    End Select",
            "    p = 16777217",
            "    s = 16777216",
            "    Select Case s",
            "        Case p: Debug.Print \"match\"",
            "        Case Else: Debug.Print \"else\"",
            "    End Select",
            "End Sub"));

    // CallByName converts what it gives a ByVal LongPtr parameter, or a LongPtr variable of the object, and a LongPtr it gives a parameter of another type.
    [TestMethod]
    [DataRow(true, "LongLong", DisplayName = "64-bit")]
    [DataRow(false, "Long", DisplayName = "32-bit")]
    public async Task CallByName_ConvertsToAndFromALongPtr(bool is64Bit, string type)
        => await AssertPrintsAsync($"3 {type} 41 Double | 41 {type} 41 Double | 7 {type}", is64Bit, Program(
            "Public Sub Main()",
            "    Dim t As New Taker, v As LongPtr",
            "    v = 41",
            "    CallByName t, \"Take\", VbMethod, \"3\", v",
            "    CallByName t, \"Take\", VbMethod, v, v",
            "    CallByName t, \"Held\", VbLet, \"7\"",
            "    Debug.Print t.Held & \" \" & TypeName(t.Held)",
            "End Sub"),
            [
                ("Taker", ModuleWorkspace.ClassModule("Taker", "Option Explicit", "Public Held As LongPtr",
                    "Public Sub Take(ByVal p As LongPtr, ByVal d As Double)",
                    "    Debug.Print p & \" \" & TypeName(p) & \" \" & d & \" \" & TypeName(d)", "End Sub")),
            ]);

    // a LongPtr operand is read where it is written, before the call right of it changes the variable, as an operand of its alias is (RD-VBAL §5.6.9.2).
    [TestMethod]
    [DataRow(true, DisplayName = "64-bit")]
    [DataRow(false, DisplayName = "32-bit")]
    public async Task ALongPtrOperand_IsReadBeforeACallThatChangesIt(bool is64Bit)
        => await AssertPrintsAsync("1 11", is64Bit, Program(
            "Private Function Changed(ByRef p As LongPtr) As LongPtr",
            "    p = p + 10",
            "    Changed = 0",
            "End Function",
            "Public Sub Main()",
            "    Dim v As LongPtr, r As LongPtr",
            "    v = 1",
            "    r = v + Changed(v)",
            "    Debug.Print r & \" \" & v",
            "End Sub"));

    // passed on by reference, to a parameter of the first name and to a Variant, it is still the first caller's variable.
    [TestMethod]
    [DataRow(true, "LongLong", "LongPtr", "LongLong", DisplayName = "64-bit, a LongLong to a LongPtr")]
    [DataRow(true, "LongPtr", "LongLong", "LongLong", DisplayName = "64-bit, a LongPtr to a LongLong")]
    [DataRow(false, "Long", "LongPtr", "Long", DisplayName = "32-bit, a Long to a LongPtr")]
    [DataRow(false, "LongPtr", "Long", "Long", DisplayName = "32-bit, a LongPtr to a Long")]
    public async Task TheParameter_PassedOn_IsStillTheCallersVariable(bool is64Bit, string variable, string parameter, string type)
        => await AssertPrintsAsync($"{type} | 44", is64Bit, Program(
            $"Private Sub Outer(ByRef p As {parameter})",
            "    p = p + 1",
            "    Inner p",
            "    Held p",
            "End Sub",
            $"Private Sub Inner(ByRef q As {variable})",
            "    q = q + 1",
            "End Sub",
            "Private Sub Held(ByRef w As Variant)",
            "    w = w + 1",
            "    Debug.Print TypeName(w)",
            "End Sub",
            "Public Sub Main()",
            $"    Dim v As {variable}",
            "    v = 41",
            "    Outer v",
            "    Debug.Print v",
            "End Sub"));

    // an element of an array, a field of a record, an element of an array field, and a module variable; and nothing beside them is written.
    [TestMethod]
    [DataRow(true, "LongLong", "LongPtr", DisplayName = "64-bit, a LongLong to a LongPtr")]
    [DataRow(true, "LongPtr", "LongLong", DisplayName = "64-bit, a LongPtr to a LongLong")]
    [DataRow(false, "Long", "LongPtr", DisplayName = "32-bit, a Long to a LongPtr")]
    [DataRow(false, "LongPtr", "Long", DisplayName = "32-bit, a LongPtr to a Long")]
    public async Task AnElementAFieldAndAModuleVariable_AreGivenWhereTheyAre(bool is64Bit, string variable, string parameter)
        => await AssertPrintsAsync("0 42 0 | 0 42 0 42 0 0 | 42", is64Bit, Program(
            "Private Type TPlaces",
            $"    Before As {variable}",
            $"    F As {variable}",
            $"    G(0 To 2) As {variable}",
            $"    After As {variable}",
            "End Type",
            $"Private Kept As {variable}",
            Bump(parameter),
            "Public Sub Main()",
            $"    Dim a(0 To 2) As {variable}, x As TPlaces",
            "    a(1) = 41",
            "    Bump a(1)",
            "    Debug.Print a(0) & \" \" & a(1) & \" \" & a(2)",
            "    x.F = 41",
            "    x.G(1) = 41",
            "    Bump x.F",
            "    Bump x.G(1)",
            "    Debug.Print x.Before & \" \" & x.F & \" \" & x.G(0) & \" \" & x.G(1) & \" \" & x.G(2) & \" \" & x.After",
            "    Kept = 41",
            "    Bump Kept",
            "    Debug.Print Kept",
            "End Sub"));

    private static (string Name, string Source)[] Bumper(string parameter)
        =>
        [
            ("Bumper", ModuleWorkspace.ClassModule("Bumper", "Option Explicit",
                $"Public Sub Bump(ByRef p As {parameter})", "    p = p + 1", "End Sub",
                $"Public Sub BumpFirst(ByRef a() As {parameter})", "    a(0) = a(0) + 1", "End Sub")),
        ];

    // a call through an Object, whose arguments are matched to the parameters when it is made: a variable, and a whole array.
    [TestMethod]
    [DataRow(true, "LongLong", "LongPtr", DisplayName = "64-bit, a LongLong to a LongPtr")]
    [DataRow(true, "LongPtr", "LongLong", DisplayName = "64-bit, a LongPtr to a LongLong")]
    [DataRow(false, "Long", "LongPtr", DisplayName = "32-bit, a Long to a LongPtr")]
    [DataRow(false, "LongPtr", "Long", DisplayName = "32-bit, a LongPtr to a Long")]
    public async Task AVariableAndAnArray_GivenLateBound_AreGivenByReference(bool is64Bit, string variable, string parameter)
        => await AssertPrintsAsync("42 | 42", is64Bit, Program(
            "Public Sub Main()",
            $"    Dim o As Object, v As {variable}, a() As {variable}",
            "    Set o = New Bumper",
            "    v = 41",
            "    o.Bump v",
            "    Debug.Print v",
            "    ReDim a(0 To 1)",
            "    a(0) = 41",
            "    o.BumpFirst a",
            "    Debug.Print a(0)",
            "End Sub"), Bumper(parameter));

    // CallByName gives the variable as a call bound late does.
    [TestMethod]
    [DataRow(true, "LongLong", "LongPtr", DisplayName = "64-bit, a LongLong to a LongPtr")]
    [DataRow(true, "LongPtr", "LongLong", DisplayName = "64-bit, a LongPtr to a LongLong")]
    [DataRow(false, "Long", "LongPtr", DisplayName = "32-bit, a Long to a LongPtr")]
    [DataRow(false, "LongPtr", "Long", DisplayName = "32-bit, a LongPtr to a Long")]
    public async Task AVariable_GivenByCallByName_IsTheVariable(bool is64Bit, string variable, string parameter)
        => await AssertPrintsAsync("42", is64Bit, Program(
            "Public Sub Main()",
            $"    Dim b As New Bumper, v As {variable}",
            "    v = 41",
            "    CallByName b, \"Bump\", VbMethod, v",
            "    Debug.Print v",
            "End Sub"), Bumper(parameter));

    // a RaiseEvent gives the event's parameter the variable.
    [TestMethod]
    [DataRow(true, "LongLong", "LongPtr", DisplayName = "64-bit, a LongLong to a LongPtr")]
    [DataRow(true, "LongPtr", "LongLong", DisplayName = "64-bit, a LongPtr to a LongLong")]
    [DataRow(false, "Long", "LongPtr", DisplayName = "32-bit, a Long to a LongPtr")]
    [DataRow(false, "LongPtr", "Long", DisplayName = "32-bit, a LongPtr to a Long")]
    public async Task AVariable_RaisedToAnEventParameterOfTheOtherName_IsTheVariable(bool is64Bit, string variable, string parameter)
        => await AssertPrintsAsync("42", is64Bit, Program(
            "Public Sub Main()",
            "    Dim l As New Listener",
            "    l.Go",
            "End Sub"),
            [
                ("Widget", ModuleWorkspace.ClassModule("Widget", "Option Explicit", $"Public Event Changed(ByRef n As {parameter})",
                    "Public Sub Fire()", $"    Dim v As {variable}", "    v = 41", "    RaiseEvent Changed(v)", "    Debug.Print v", "End Sub")),
                ("Listener", ModuleWorkspace.ClassModule("Listener", "Option Explicit", "Private WithEvents w As Widget",
                    "Public Sub Go()", "    Set w = New Widget", "    w.Fire", "End Sub",
                    $"Private Sub w_Changed(ByRef n As {parameter})", "    n = n + 1", "End Sub")),
            ]);

    // a control, which the alias has no part in: what is in parentheses, or computed, is a value the parameter is given a copy of (MS-VBAL §5.6.6).
    [TestMethod]
    [DataRow(true, "LongLong", "LongPtr", DisplayName = "64-bit, a LongLong to a LongPtr")]
    [DataRow(false, "Long", "LongPtr", DisplayName = "32-bit, a Long to a LongPtr")]
    public async Task AValueOfTheVariable_IsACopy(bool is64Bit, string variable, string parameter)
        => await AssertPrintsAsync("41", is64Bit, Program(
            Bump(parameter),
            "Public Sub Main()",
            $"    Dim v As {variable}",
            "    v = 41",
            "    Bump (v)",
            "    Bump v + 0",
            "    Debug.Print v",
            "End Sub"));

    // an Enum is the declared type Long (MS-VBAL §5.2.3.4). The Long parameter is a control, which the alias has no part in; a 32-bit
    // LongPtr is a Long.
    [TestMethod]
    [DataRow(true, "Long", DisplayName = "64-bit, to a Long")]
    [DataRow(false, "LongPtr", DisplayName = "32-bit, to a LongPtr")]
    public async Task AVariableOfAnEnum_IsGivenAsTheLongItIs(bool is64Bit, string parameter)
        => await AssertPrintsAsync("42", is64Bit, Program(
            "Private Enum Colour",
            "    Red = 41",
            "End Enum",
            Bump(parameter),
            "Public Sub Main()",
            "    Dim v As Colour",
            "    v = Red",
            "    Bump v",
            "    Debug.Print v",
            "End Sub"));

    // a variable of a type the parameter's name does not stand for in the environment. The last row of each environment is a control, with no LongPtr in it.
    [TestMethod]
    [DataRow(true, "Long", "LongPtr", DisplayName = "64-bit, a Long to a LongPtr")]
    [DataRow(true, "LongPtr", "Long", DisplayName = "64-bit, a LongPtr to a Long")]
    [DataRow(true, "Variant", "LongPtr", DisplayName = "64-bit, a Variant to a LongPtr")]
    [DataRow(true, "LongLong", "Long", DisplayName = "64-bit, a LongLong to a Long")]
    [DataRow(false, "Integer", "LongPtr", DisplayName = "32-bit, an Integer to a LongPtr")]
    [DataRow(false, "LongPtr", "Integer", DisplayName = "32-bit, a LongPtr to an Integer")]
    [DataRow(false, "Integer", "Long", DisplayName = "32-bit, an Integer to a Long")]
    public async Task AVariableOfAnotherType_IsAByRefArgumentTypeMismatch(bool is64Bit, string variable, string parameter)
    {
        var errors = await ModuleWorkspace.LoadErrorsAsync([], Program(
            Bump(parameter),
            "Public Sub Main()",
            $"    Dim v As {variable}",
            "    Bump v",
            "End Sub"), profile => profile with { Is64Bit = is64Bit });

        StringAssert.Contains(string.Join(" | ", errors), "ByRef argument type mismatch");
    }
}
