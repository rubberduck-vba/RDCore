using RDCore.Runtime.Compiled;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §5.4.3.3</strong> "If the redimensioned variable is currently locked by a ByRef formal parameter runtime Error 10 is raised" - as MS-VBA
/// reads it: an array is locked while an element of it is passed by reference, or a <c>For Each</c> over it runs, and a locked array is not re-dimensioned,
/// erased or assigned another.
/// </summary>
/// <remarks>
/// The whole array passed by reference is not locked: the parameter is another name for the variable, and sees what a <c>ReDim</c> of either gives it. The
/// expectations are what MS-VBA prints for the same code, recorded in Excel, except where a test's comment says otherwise.
/// </remarks>
[TestClass]
[TestCategory("MS-VBAL 5.4.3.3 ReDim Statement")]
public sealed class ReDimArrayLockTests
{
    private const string Module = "Public arr() As Long\r\nPublic v As Variant\r\nPublic calls As Long";

    private static Task<string[]> RunAsync(string procedures, params string[] body)
        => ArrayStatementTargetTests.RunProgramAsync(Module, procedures, body);

    #region the whole array, passed by reference

    [TestMethod]
    public async Task ReDim_OfTheVariable_WhileACalleeHoldsTheWholeArrayByRef_IsNotLocked_AndTheParameterSeesIt()
        => CollectionAssert.AreEqual(new[] { "0 5" },
            await RunAsync(
                "Public Sub Hold(ByRef p() As Long)\r\nOn Error Resume Next\r\nReDim arr(1 To 5)\r\nDebug.Print Err.Number & \" \" & UBound(p)\r\nEnd Sub",
                "ReDim arr(1 To 3)", "Hold arr"));

    [TestMethod]
    public async Task ReDim_OfAnotherModulesVariable_NamedThroughTheModule_WhileACalleeHoldsItByRef_IsNotLocked()
        => CollectionAssert.AreEqual(new[] { "0" },
            await RunAsync(
                "Public Sub Hold(ByRef p() As Long)\r\nOn Error Resume Next\r\nReDim Mod2.Items(1 To 5)\r\nDebug.Print Err.Number\r\nEnd Sub",
                "ReDim Mod2.Items(1 To 3)", "Hold Mod2.Items"));

    [TestMethod]
    public async Task AnotherModulesArray_NamedThroughTheModule_PassedByRef_IsTheParameter()
        => CollectionAssert.AreEqual(new[] { "9" },
            await RunAsync(
                "Public Sub Grow(ByRef p() As Long)\r\nReDim p(1 To 9)\r\nEnd Sub",
                "ReDim Mod2.Items(1 To 3)", "Grow Mod2.Items", "Debug.Print UBound(Mod2.Items)"));

    [TestMethod]
    public async Task ReDim_OfTheParameterItself_IsWhatPassingItByRefIsFor()
        => CollectionAssert.AreEqual(new[] { "9" },
            await RunAsync(
                "Public Sub Grow(ByRef p() As Long)\r\nReDim p(1 To 9)\r\nEnd Sub",
                "ReDim arr(1 To 3)", "Grow arr", "Debug.Print UBound(arr)"));

    [TestMethod]
    public async Task ReDim_OfAParameterThatWasPassedDownAChainOfByRefCalls_IsStillTheParameters()
        => CollectionAssert.AreEqual(new[] { "7" },
            await RunAsync(
                "Public Sub First(ByRef p() As Long)\r\nSecond p\r\nEnd Sub\r\nPublic Sub Second(ByRef q() As Long)\r\nReDim q(1 To 7)\r\nEnd Sub",
                "ReDim arr(1 To 3)", "First arr", "Debug.Print UBound(arr)"));

    [TestMethod]
    public async Task ReDim_OfAVariableNoParameterHolds_IsNeverLocked()
        => CollectionAssert.AreEqual(new[] { "4" },
            await RunAsync(
                "Public Sub Other(ByRef p() As Long)\r\nReDim arr(1 To 4)\r\nEnd Sub",
                "Dim mine() As Long", "ReDim mine(1 To 2)", "Other mine", "Debug.Print UBound(arr)"));

    #endregion

    #region an element, passed by reference

    [TestMethod]
    [DataRow("ReDim arr(1 To 5)", DisplayName = "ReDim")]
    [DataRow("ReDim Preserve arr(1 To 5)", DisplayName = "ReDim Preserve")]
    [DataRow("Erase arr", DisplayName = "Erase")]
    public async Task TheArray_WhileACalleeHoldsAnElementOfItByRef_IsLocked_Error10(string statement)
        => CollectionAssert.AreEqual(new[] { "10", "3" },
            await RunAsync(
                $"Public Sub Hold(ByRef x As Long)\r\nOn Error Resume Next\r\n{statement}\r\nDebug.Print Err.Number\r\nEnd Sub",
                "ReDim arr(1 To 3)", "Hold arr(1)", "Debug.Print UBound(arr)"));

    [TestMethod]
    public async Task TheArray_WhileACalleeHoldsAnElementOfItByRef_IsNotAssignedAnother_Error10()
        => CollectionAssert.AreEqual(new[] { "10 3" },
            await RunAsync(
                "Public Sub Hold(ByRef x As Long)\r\nOn Error Resume Next\r\nDim other() As Long\r\nReDim other(1 To 7)\r\narr = other\r\nDebug.Print Err.Number & \" \" & UBound(arr)\r\nEnd Sub",
                "ReDim arr(1 To 3)", "Hold arr(1)"));

    // an object element given to a parameter of its own type is the element, as a number is. One given to a parameter of another type isn't, and locks nothing:
    // ObjectByRefArgumentTests. Excel recorded ReDim Preserve for a class, and Erase for elements of Object. The ReDim row follows the rule measured for a
    // Long, and "end a" and "after" follow from reference counting.
    [TestMethod]
    [DataRow("ReDim Preserve Items(0 To 5)", DisplayName = "ReDim Preserve")]
    [DataRow("ReDim Items(0 To 5)", DisplayName = "ReDim")]
    [DataRow("Erase Items", DisplayName = "Erase")]
    public async Task TheArray_WhileACalleeHoldsAnObjectElementOfItByRef_IsLocked_Error10(string statement)
    {
        // says when it ends: once, with the array.
        (string Name, string Source)[] classes =
        [
            ("Thing", ModuleWorkspace.ClassModule("Thing", "Option Explicit", "Public Name As String",
                "Private Sub Class_Terminate()", "    Debug.Print \"end \" & Name", "End Sub")),
        ];
        var program = ModuleWorkspace.StandardModule("Program",
            "Option Explicit",
            "Private Items() As Thing",
            "Private Sub Hold(ByRef o As Thing)", "    On Error Resume Next", "    " + statement, "    Debug.Print Err.Number", "End Sub",
            "Public Sub Main()", "    ReDim Items(0 To 1)", "    Set Items(1) = New Thing", "    Items(1).Name = \"a\"", "    Hold Items(1)",
            "    Debug.Print UBound(Items) & \" \" & Items(1).Name", "    Erase Items", "    Debug.Print \"after\"", "End Sub");

        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            Assert.AreEqual("10 | 1 a | end a | after", string.Join(" | ", await ModuleWorkspace.RunAsync(classes, program, engine)), engine.ToString());
        }
    }

    [TestMethod]
    public async Task AnArrayAVariantHolds_WhileACalleeHoldsAnElementOfItByRef_IsLocked_Error10()
        => CollectionAssert.AreEqual(new[] { "10" },
            await RunAsync(
                "Public Sub Hold(ByRef x As Variant)\r\nOn Error Resume Next\r\nReDim v(1 To 5)\r\nDebug.Print Err.Number\r\nEnd Sub",
                "v = Array(1, 2, 3)", "Hold v(1)"));

    [TestMethod]
    public async Task TheArray_OnceTheCallThatHeldAnElementOfItHasReturned_IsNoLongerLocked()
        => CollectionAssert.AreEqual(new[] { "6" },
            await RunAsync(
                "Public Sub Hold(ByRef x As Long)\r\nEnd Sub",
                "ReDim arr(1 To 3)", "Hold arr(1)", "ReDim arr(1 To 6)", "Debug.Print UBound(arr)"));

    // an element given to a ParamArray, read through it first, does not lock its array, where one given to a ByRef parameter does.
    [TestMethod]
    [DataRow("ReDim arr(1 To 5)", DisplayName = "ReDim")]
    [DataRow("ReDim Preserve arr(1 To 4)", DisplayName = "ReDim Preserve")]
    [DataRow("Erase arr", DisplayName = "Erase")]
    public async Task TheArray_WhileAParamArrayHoldsAnElementOfIt_IsNotLocked(string statement)
        => CollectionAssert.AreEqual(new[] { "0 7" },
            await RunAsync(
                $"Public Sub Hold(ParamArray p() As Variant)\r\nOn Error Resume Next\r\nDim before As Long\r\nbefore = p(0)\r\n{statement}\r\n"
                    + "Debug.Print Err.Number & \" \" & before\r\nEnd Sub",
                "ReDim arr(1 To 3)", "arr(1) = 7", "Hold arr(1)"));

    // MS-VBAL §5.3.1.11: an element is a variable, and what the parameter is assigned is what the element holds.
    [TestMethod]
    [DataRow("Public Sub Bump(ByRef x As Long)\r\nx = x + 1\r\nEnd Sub", DisplayName = "A Long parameter")]
    [DataRow("Public Sub Bump(ByRef x As Variant)\r\nx = x + 1\r\nEnd Sub", DisplayName = "A Variant parameter")]
    public async Task AnElement_PassedByRef_IsWhatTheCalleeAssigns(string procedure)
        => CollectionAssert.AreEqual(new[] { "2" },
            await RunAsync(procedure, "ReDim arr(1 To 3)", "arr(2) = 1", "Bump arr(2)", "Debug.Print arr(2)"));

    [TestMethod]
    public async Task AnElementOfAnArrayAVariantHolds_PassedByRef_IsWhatTheCalleeAssigns()
        => CollectionAssert.AreEqual(new[] { "3" },
            await RunAsync("Public Sub Bump(ByRef x As Variant)\r\nx = x + 1\r\nEnd Sub", "v = Array(1, 2, 3)", "Bump v(1)", "Debug.Print v(1)"));

    // an argument is evaluated once: its subscript too, when there is no such element, which is error 9 (recorded in Excel).
    [TestMethod]
    public async Task AnElementOutsideTheBounds_PassedByRef_HasItsSubscriptEvaluatedOnce()
        => CollectionAssert.AreEqual(new[] { "1 9" },
            await RunAsync(
                "Private Function NextIndex() As Long\r\ncalls = calls + 1\r\nNextIndex = 9\r\nEnd Function\r\nPublic Sub Hold(ByRef x As Long)\r\nEnd Sub",
                "On Error Resume Next", "ReDim arr(1 To 3)", "calls = 0", "Hold arr(NextIndex())", "Debug.Print calls & \" \" & Err.Number"));

    [TestMethod]
    public async Task AnElementInsideTheBounds_PassedByRef_HasItsSubscriptEvaluatedOnce()
        => CollectionAssert.AreEqual(new[] { "1 0" },
            await RunAsync(
                "Private Function NextIndex() As Long\r\ncalls = calls + 1\r\nNextIndex = 2\r\nEnd Function\r\nPublic Sub Hold(ByRef x As Long)\r\nEnd Sub",
                "On Error Resume Next", "ReDim arr(1 To 3)", "calls = 0", "Hold arr(NextIndex())", "Debug.Print calls & \" \" & Err.Number"));

    // a subscript that raises an error raises it once: the argument is not evaluated again as a value.
    [TestMethod]
    public async Task AnElementWhoseSubscriptRaises_PassedByRef_HasItsSubscriptEvaluatedOnce()
        => CollectionAssert.AreEqual(new[] { "1 5" },
            await RunAsync(
                "Private Function NextIndex() As Long\r\ncalls = calls + 1\r\nErr.Raise 5\r\nEnd Function\r\nPublic Sub Hold(ByRef x As Long)\r\nEnd Sub",
                "On Error Resume Next", "ReDim arr(1 To 3)", "calls = 0", "Hold arr(NextIndex())", "Debug.Print calls & \" \" & Err.Number"));

    [TestMethod]
    public async Task AnElementOfAFixedSizeArray_PassedByRef_IsWhatTheCalleeAssigns()
        => CollectionAssert.AreEqual(new[] { "42" },
            await RunAsync("Public Sub Answer(ByRef x As Long)\r\nx = 42\r\nEnd Sub", "Dim fixedArr(1 To 3) As Long", "Answer fixedArr(2)", "Debug.Print fixedArr(2)"));

    #endregion

    #region an element of an array of records, passed by reference by compiled code

    // Lines(2) given to Price, which writes its Total, then runs what is given: in Price, or in a procedure Price calls. What both engines print is the same.
    private static string RecordProgram(string inPrice, string inFurther = "", string field = "", string caller = "Price Lines(I)", string shown = "")
        => CompiledDirectCallTests.Program(
            "Option Explicit",
            "Private Type TLine", "    Quantity As Long", "    Price As Double", "    Total As Double", "    " + field,
            "End Type",
            "Private Lines() As TLine",
            "Private Others() As TLine",
            "Public Sub Main()",
            "    ReDim Lines(1 To 3)",
            "    ReDim Others(1 To 7)",
            "    Lines(2).Quantity = 4: Lines(2).Price = 0.5",
            "    Caller",
            "    Debug.Print \"|\"; UBound(Lines); Lines(2).Total" + shown,
            "End Sub",
            "Private Sub Caller()",
            "    Dim I As Long",
            "    I = 2",
            "    " + caller,
            "End Sub",
            "Private Sub Price(ByRef Line As TLine)",
            "    Line.Total = Line.Quantity * Line.Price",
            "    " + inPrice,
            "End Sub",
            "Private Sub Further()",
            "    " + inFurther,
            "End Sub");

    // the program run both ways, printing expected, and the call of Caller made by compiled code, directly or through the invoker: not handed to the
    // interpreter as a support call.
    private static async Task AssertCallerCallsAsync(string program, string expected, IReadOnlyList<(string Name, string Source)>? classes = null,
        long expectedCalls = 1)
    {
        var compiled = await CompiledErrorHandlingTests.AssertAlikeAsync(program, classes, expected);
        if (!CompiledExecution.HandsOverAtRandom)
        {
            var caller = compiled["Caller"];
            var body = caller.Body ?? throw new AssertFailedException("Caller is not compiled");
            Assert.AreEqual(expectedCalls, body.DirectCalls + body.IndirectCalls,
                $"the calls Caller made in compiled code; support calls: {string.Join("; ", caller.SupportCalls.Select(reason => $"{reason.Kind} {reason.Detail}"))}");
        }
    }

    [TestMethod]
    [DataRow("ReDim Lines(1 To 5)", DisplayName = "ReDim")]
    [DataRow("ReDim Preserve Lines(1 To 5)", DisplayName = "ReDim Preserve")]
    [DataRow("Erase Lines", DisplayName = "Erase")]
    [DataRow("Lines = Others", DisplayName = "another array assigned")]
    public async Task ARecordArray_WhileACalleeHoldsAnElementOfItByRef_IsLocked_Error10_InBothEngines(string statement)
        => await AssertCallerCallsAsync(RecordProgram($"On Error Resume Next: {statement}: Debug.Print Err.Number;"), "10 | 3  2");

    [TestMethod]
    [DataRow("ReDim Lines(1 To 5)", DisplayName = "ReDim")]
    [DataRow("Erase Lines", DisplayName = "Erase")]
    public async Task ARecordArray_WhileACalleeHoldsAnElementOfItByRef_IsLocked_ThroughAFurtherCall_Error10(string statement)
        => await AssertCallerCallsAsync(RecordProgram("On Error Resume Next: Further: Debug.Print Err.Number;", statement), "10 | 3  2");

    // Price calling back the procedure that gives it the element: the call of a procedure whose compilation is under way is made through the invoker, which
    // gives the callee's frame the element's cell, and the array is locked alike.
    [TestMethod]
    public async Task ARecordArray_WhileARecursiveCalleeHoldsAnElementOfItByRef_IsLocked_Error10()
        => await AssertCallerCallsAsync(CompiledDirectCallTests.Program(
            "Option Explicit",
            "Private Type TLine", "    Quantity As Long", "    Price As Double", "    Total As Double", "End Type",
            "Private Lines() As TLine",
            "Private Depth As Long",
            "Public Sub Main()",
            "    Dim Spare As TLine",
            "    ReDim Lines(1 To 3)",
            "    Lines(2).Quantity = 4: Lines(2).Price = 0.5",
            "    Price Spare",
            "    Debug.Print \"|\"; UBound(Lines); Lines(2).Total",
            "End Sub",
            "Private Sub Caller()",
            "    Dim I As Long",
            "    I = 2",
            "    Price Lines(I)",
            "End Sub",
            "Private Sub Price(ByRef Line As TLine)",
            "    Line.Total = Line.Quantity * Line.Price",
            "    Depth = Depth + 1",
            "    If Depth = 1 Then",
            "        Caller",
            "    Else",
            "        On Error Resume Next",
            "        ReDim Lines(1 To 5)",
            "        Debug.Print Err.Number;",
            "    End If",
            "End Sub"), "10 | 3  2");

    // a callee that raises lets go of the lock as it fails: the caller's handler re-dimensions the array.
    [TestMethod]
    public async Task ARecordArray_OnceTheCalleeGivenAnElementRaised_IsNoLongerLocked()
        => await AssertCallerCallsAsync(RecordProgram("Err.Raise 5",
                caller: "On Error GoTo Failed\r\n    Price Lines(I)\r\n    Exit Sub\r\nFailed:\r\n    Debug.Print Err.Number; Lines(I).Total;\r\n    ReDim Lines(1 To 6)"),
            "5  2 | 6  0");

    // an object a variable of the callee holds ends while the array is still locked: as the callee returns, or at its Set to Nothing (both recorded in Excel),
    // and as an error leaves it, which follows from the first. A ReDim after the call finds the array locked no more.
    [TestMethod]
    [DataRow("", DisplayName = "as the callee returns")]
    [DataRow("Set E = Nothing", DisplayName = "at Set to Nothing")]
    [DataRow("Err.Raise 5", DisplayName = "as an error leaves the callee")]
    public async Task ARecordArray_WhileWhatACalleeGivenAnElementHoldsEnds_IsLocked_Error10(string last)
        => await AssertCallerCallsAsync(EndingProgram(
            "Private Sub Caller()",
            "    On Error Resume Next",
            "    Take Lines(2)",
            "End Sub",
            "Private Sub Take(ByRef L As TLine)",
            "    Dim E As Ending",
            "    Set E = New Ending",
            "    L.Price = 5",
            "    " + last,
            "End Sub"), "10 3 5 ; 4 6", Ending);

    // the same of a call made through the invoker, of a procedure whose compilation is under way, lent elements of two arrays: the caller can
    // resize the first right after it.
    [TestMethod]
    public async Task ArraysOfRecords_WhileWhatARecursiveCalleeGivenAnElementOfEachHoldsEnds_AreLocked_Error10()
        => await AssertCallerCallsAsync(EndingProgram(
            "Private Sub Caller()",
            "    Dim P As TLine, Q As TLine",
            "    Take P, Q",
            "End Sub",
            "Private Sub Again()",
            "    Take Lines(2), Others(1)",
            "    ReDim Preserve Lines(1 To 3)",
            "End Sub",
            "Private Sub Take(ByRef L As TLine, ByRef M As TLine)",
            "    Dim E As Ending",
            "    Depth = Depth + 1",
            "    If Depth = 1 Then",
            "        Again",
            "    Else",
            "        Set E = New Ending",
            "        L.Price = 5",
            "    End If",
            "End Sub"), "10 3 5 ; 4 6", Ending);

    // the same array lent at two depths, the inner call made through the invoker: it lets go of its own lock, and the outer call's stays.
    [TestMethod]
    public async Task ARecordArray_AfterAnInnerCallGivenAnElementReturned_IsStillLockedForTheOuterOne_Error10()
        => await AssertCallerCallsAsync(RecordProgram(
            "If Line.Quantity = 4 Then Line.Quantity = 8: Further: On Error Resume Next: ReDim Lines(1 To 5): Debug.Print Err.Number;", "Price Lines(2)"),
            "10 | 3  4");

    // MS-VBA lets go of the lock before what the callee returned is assigned: the object the Variant held ends then, and re-dimensions the array (recorded in
    // Excel). The call of a procedure whose compilation is under way is made through the invoker.
    [TestMethod]
    public async Task ARecordArray_AsTheResultOfARecursiveCalleeGivenAnElementIsAssigned_IsNoLongerLocked()
        => await AssertCallerCallsAsync(EndingProgram(
            "Private Sub Caller()",
            "    Dim P As TLine, V As Variant",
            "    V = F(P)",
            "End Sub",
            "Private Sub Again()",
            "    Dim V As Variant",
            "    Set V = New Ending",
            "    V = F(Lines(2))",
            "End Sub",
            "Private Function F(ByRef L As TLine) As Variant",
            "    Depth = Depth + 1",
            "    If Depth = 1 Then",
            "        Again",
            "    Else",
            "        L.Price = 5",
            "        F = 1",
            "    End If",
            "End Function"), "0 9 5 ; 4 6", Ending);

    // Main runs Caller, then prints the error the Class_Terminate of an Ending had from its ReDim of Lines, and gives Lines and Others other bounds.
    private static string EndingProgram(params string[] procedures)
        => CompiledDirectCallTests.Program([
            "Option Explicit",
            "Public Type TLine", "    Price As Long", "End Type",
            "Public Lines() As TLine",
            "Private Others() As TLine",
            "Public Seen As Long",
            "Private Depth As Long",
            "Public Sub Main()",
            "    ReDim Lines(1 To 3)",
            "    ReDim Others(1 To 2)",
            "    Seen = -1",
            "    Caller",
            "    Debug.Print Seen & \" \" & UBound(Lines) & \" \" & Lines(2).Price",
            "    ReDim Lines(1 To 4)",
            "    ReDim Others(1 To 6)",
            "    Debug.Print UBound(Lines) & \" \" & UBound(Others)",
            "End Sub",
            .. procedures]);

    private static readonly (string Name, string Source)[] Ending =
    [
        ("Ending", ModuleWorkspace.ClassModule("Ending", "Option Explicit", "Private Sub Class_Terminate()", "    On Error Resume Next",
            "    ReDim Preserve Lines(1 To 9)", "    Seen = Err.Number", "End Sub")),
    ];

    // what the callee writes, the element's own fields, whatever they are, and through a further procedure given the parameter, is the element's.
    [TestMethod]
    [DataRow("", "", "", "| 3  4", DisplayName = "numbers")]
    [DataRow("Name As String", "Line.Name = \"x\"", "; Lines(2).Name", "| 3  4 x", DisplayName = "a String field")]
    [DataRow("Cells(0 To 2) As Long", "Line.Cells(1) = 7", "; Lines(2).Cells(1)", "| 3  4  7", DisplayName = "an array field")]
    public async Task AnElementOfARecordArray_PassedByRef_IsWhatTheCalleeWrites(string field, string write, string shown, string expected)
        => await AssertCallerCallsAsync(
            RecordProgram($"Twice Line\r\nEnd Sub\r\nPrivate Sub Twice(ByRef Line As TLine)\r\n    Line.Total = Line.Total * 2\r\n    {write}", field: field, shown: shown),
            expected);

    // an element a With block of it, or a call that gave it by reference, read through its cell before: the callee writes the same element.
    [TestMethod]
    [DataRow("With Lines(I): .Price = 1: End With", DisplayName = "a With block before")]
    [DataRow("Price Lines(I): Lines(I).Price = 1", DisplayName = "a call before")]
    public async Task AnElementOfARecordArrayReadThroughItsCellBefore_PassedByRef_IsWhatTheCalleeWrites(string before)
        => await AssertCallerCallsAsync(RecordProgram("Twice Line\r\nEnd Sub\r\nPrivate Sub Twice(ByRef Line As TLine)\r\n    Line.Total = Line.Total * 2",
                caller: $"{before}\r\n    Price Lines(I)"),
            "| 3  8", expectedCalls: before.StartsWith("Price", StringComparison.Ordinal) ? 2 : 1);

    // a record that can hold an object - a Variant field - is given as the interpreter gives it: what the callee writes is the element's.
    [TestMethod]
    public async Task AnElementOfARecordArrayWithAVariantField_PassedByRef_IsWhatTheCalleeWrites()
        => await CompiledErrorHandlingTests.AssertAlikeAsync(
            RecordProgram("Line.V = \"x\"", field: "V As Variant", shown: "; Lines(2).V"), expected: "| 3  2 x");

    // no such element: error 9 at the call, raised as the interpreter raises it, and the callee not entered; under On Error Resume Next and unhandled.
    [TestMethod]
    [DataRow("On Error Resume Next: I = 9: Price Lines(I): Debug.Print Err.Number;", "9 | 3  0", DisplayName = "handled")]
    [DataRow("I = 0: Price Lines(I)", "| 9 ", DisplayName = "unhandled")]
    public async Task AnElementOutsideARecordArray_PassedByRef_IsError9AtTheCall(string caller, string expected)
        => await CompiledErrorHandlingTests.AssertAlikeAsync(RecordProgram("Debug.Print \"entered\";", caller: caller), expected: expected);

    // a record that holds an object is given as the interpreter gives it, which counts its references: the object the callee replaces is let go of then,
    // and the one it Set when the array is erased.
    [TestMethod]
    public async Task AnElementOfARecordArrayHoldingAnObject_PassedByRef_LetsGoOfItsObjectsInOrder()
        => await CompiledErrorHandlingTests.AssertAlikeAsync(
            RecordProgram("Set Line.Held = New Thing: Line.Held.Name = \"b\": Debug.Print \"set\";", field: "Held As Thing",
                caller: "Set Lines(I).Held = New Thing: Lines(I).Held.Name = \"a\": Price Lines(I): Erase Lines: ReDim Lines(1 To 3)"),
            [("Thing", ModuleWorkspace.ClassModule("Thing", "Option Explicit", "Public Name As String", "Private Sub Class_Terminate()", "    Debug.Print \"-\"; Name;", "End Sub"))],
            expected: "-aset-b|");

    // the shape of the bench case Arrays.BenchRecordElementArgument: each element given to a compiled procedure directly, with no frame, no support call.
    [TestMethod]
    public async Task TheBenchCaseOfElementsPassedByRef_IsCalledDirectly()
    {
        var result = await CompiledErrorHandlingTests.AssertAlikeAsync(CompiledDirectCallTests.Program(
            "Option Explicit",
            "Private Type OrderLine", "    Quantity As Long", "    Price As Double", "    Total As Double", "End Type",
            "Public Sub Main()",
            "    Debug.Print Priced()",
            "End Sub",
            "Private Sub Price(ByRef Line As OrderLine)",
            "    Line.Total = Line.Quantity * Line.Price",
            "End Sub",
            "Private Function Priced() As Double",
            "    Dim Lines() As OrderLine",
            "    ReDim Lines(1 To 100)",
            "    Dim I As Long",
            "    For I = 1 To 100",
            "        Lines(I).Quantity = I Mod 10 + 1",
            "        Lines(I).Price = 0.25",
            "        Price Lines(I)",
            "    Next",
            "    Priced = Lines(99).Total + Lines(100).Total",
            "End Function"), "Priced", recoveries: 0, expected: "2.75");
        Assert.IsEmpty(result.Stepped, string.Join("; ", result.Stepped.Select(reason => $"{reason.Kind} {reason.Detail}")));
        Assert.IsEmpty(result.SupportCalls, string.Join("; ", result.SupportCalls.Select(reason => $"{reason.Kind} {reason.Detail}")));
        if (!CompiledExecution.HandsOverAtRandom)
        {
            // the ReDim, which the interpreter runs: none of the 100 calls, each made directly.
            Assert.AreEqual(1, result.Body!.SupportCallsMade, "support calls made");
            Assert.AreEqual(100, result.Body.DirectCalls, "calls made directly");
        }
    }

    #endregion

    #region For Each

    [TestMethod]
    [DataRow("ReDim arr(1 To 5)", DisplayName = "ReDim")]
    [DataRow("Erase arr", DisplayName = "Erase")]
    public async Task TheArray_WhileAForEachOverItRuns_IsLocked_Error10(string statement)
        => CollectionAssert.AreEqual(new[] { "10" },
            await RunAsync(string.Empty,
                "On Error Resume Next", "ReDim arr(1 To 3)", "Dim x As Variant", "For Each x In arr", statement, "Exit For", "Next", "Debug.Print Err.Number"));

    [TestMethod]
    public async Task TheArray_OnceTheForEachOverItIsOver_IsNoLongerLocked()
        => CollectionAssert.AreEqual(new[] { "0 5" },
            await RunAsync(string.Empty,
                "On Error Resume Next", "ReDim arr(1 To 3)", "Dim x As Variant", "For Each x In arr", "Next", "ReDim arr(1 To 5)", "Debug.Print Err.Number & \" \" & UBound(arr)"));

    #endregion
}
