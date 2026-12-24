using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// An array while an object element of it is given to a <c>ByRef</c> parameter (<strong>MS-VBAL §5.4.3.3</strong>, <strong>§5.3.1.11</strong>). A parameter
/// of the element's type is a second name for the element, and locks the array: error 10. One of another class or of <c>Object</c> is a variable of its own,
/// which doesn't, and the element its subscripts select in the array when the call returns is Set to what it holds.
/// </summary>
/// <remarks>
/// Observed in Excel: the first row of the locked array (QB106) and the first of the resized one (QB107). The other rows follow from these two, from the lock
/// an element of a number takes (<see cref="ReDimArrayLockTests"/>) and from QX08: a ReDim that keeps nothing, whose element is given back what the parameter
/// holds, Set or not. An element ReDim Preserve left out is error 9 (QX01). Erase ended Excel: error 9 there is RD-VBA's own rule.
/// </remarks>
[TestClass]
[TestCategory("MS-VBAL 5.4.3.3 ReDim Statement")]
public sealed class ReDimObjectElementLentTests
{
    private static readonly (string Name, string Source)[] Classes =
    [
        ("Box", ClassModule("Box", "Option Explicit", "Public N As Long")),
        // says when it ends.
        ("Thing", ClassModule("Thing", "Option Explicit", "Public Name As String",
            "Private Sub Class_Terminate()", "    Debug.Print \"end \" & Name", "End Sub")),
    ];

    // what each program has besides its own procedures and Main: an element 1 of Items that holds a Box whose N is 1.
    private static string Program(string elementType, string procedures, string main) => StandardModule("Program",
        "Option Explicit",
        "Private Type Rec", "    Items() As Box", "End Type",
        $"Public Items() As {elementType}",
        $"Private Others() As {elementType}",
        "Private Grid() As Box",
        "Private R As Rec",
        "Private Rs(0 To 1) As Rec",
        "Private Calls As Long",
        "Private Function NewBox(ByVal n As Long) As Box", "    Set NewBox = New Box", "    NewBox.N = n", "End Function",
        "Private Function Held(ByVal o As Object) As String", "    If o Is Nothing Then Held = \"Nothing\" Else Held = CStr(o.N)", "End Function",
        "Private Function Nxt() As Long", "    Calls = Calls + 1", "    Nxt = 1", "End Function",
        procedures.Replace(" ;; ", "\r\n"),
        "Public Sub Main()",
        "ReDim Items(0 To 1)", "ReDim Others(0 To 3)",
        "Set Items(1) = NewBox(1)",
        main.Replace(" ;; ", "\r\n"),
        "End Sub");

    // the lines the program prints, joined, in each engine.
    private static async Task AssertPrintsAsync(string expected, string program)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            Assert.AreEqual(expected, string.Join(" | ", await RunAsync(Classes, program, engine)), engine.ToString());
        }
    }

    [TestMethod]
    [DataRow("Box", "Box", "ReDim Preserve Items(0 To 5)", DisplayName = "a class, ReDim Preserve")]
    [DataRow("Box", "Box", "ReDim Items(0 To 5)", DisplayName = "a class, ReDim")]
    [DataRow("Box", "Box", "Erase Items", DisplayName = "a class, Erase")]
    [DataRow("Box", "Box", "Items = Others", DisplayName = "a class, another array assigned")]
    [DataRow("Object", "Object", "ReDim Preserve Items(0 To 5)", DisplayName = "Object")]
    [DataRow("Variant", "Variant", "ReDim Preserve Items(0 To 5)", DisplayName = "a Variant that holds an object")]
    [DataRow("Box", "Variant", "ReDim Preserve Items(0 To 5)", DisplayName = "a class, given to a Variant")]
    public Task TheArray_WhileAParameterIsTheElement_IsLocked_AndFreeAfterTheCall(string elementType, string parameterType, string statement)
        => AssertPrintsAsync("10 | 1 holds 1 | 2", Program(elementType,
            $"Private Sub Hold(ByRef o As {parameterType}) ;; On Error Resume Next ;; {statement} ;; Debug.Print Err.Number ;; End Sub",
            "Hold Items(1) ;; Debug.Print UBound(Items) & \" holds \" & Held(Items(1)) ;; ReDim Items(0 To 2) ;; Debug.Print UBound(Items)"));

    // one parameter that is the element locks the array, whatever else is given it.
    [TestMethod]
    public Task TheArray_WhileOneOfTwoParametersIsTheElement_IsLocked()
        => AssertPrintsAsync("10 | 1", Program("Box",
            "Private Sub Hold(ByRef o As Object, ByRef b As Box) ;; On Error Resume Next ;; ReDim Preserve Items(0 To 5) ;; Debug.Print Err.Number ;; End Sub",
            "Hold Items(1), Items(1) ;; Debug.Print UBound(Items)"));

    [TestMethod]
    public Task TheArray_IsLocked_ForAsLongAsAnInnerCallIsGivenTheElement()
        => AssertPrintsAsync("10 | 4 | 4 holds 1", Program("Box",
            "Private Sub Hold(ByRef b As Box) ;; On Error Resume Next ;; ReDim Preserve Items(0 To 5) ;; Debug.Print Err.Number ;; End Sub"
                + " ;; Private Sub Outer(ByRef o As Object) ;; Hold Items(1) ;; ReDim Preserve Items(0 To 4) ;; Debug.Print UBound(Items) ;; End Sub",
            "Outer Items(1) ;; Debug.Print UBound(Items) & \" holds \" & Held(Items(1))"));

    [TestMethod]
    public Task TheArray_OnceTheProcedureGivenTheElementRaisedAnError_IsNotLocked()
        => AssertPrintsAsync("5 | 0 5", Program("Box",
            "Private Sub Fail(ByRef b As Box) ;; Err.Raise 5 ;; End Sub",
            "On Error Resume Next ;; Fail Items(1) ;; Debug.Print Err.Number ;; Err.Clear ;; ReDim Preserve Items(0 To 5)"
                + " ;; Debug.Print Err.Number & \" \" & UBound(Items)"));

    [TestMethod]
    [DataRow("Box", "Object", "ReDim Preserve Items(0 To 5)", "Set o = NewBox(2)", "5 holds 2", DisplayName = "ReDim Preserve, the parameter Set")]
    [DataRow("Box", "Object", "ReDim Preserve Items(0 To 5)", "", "5 holds 1", DisplayName = "ReDim Preserve")]
    [DataRow("Box", "Object", "ReDim Items(0 To 5)", "Set o = NewBox(2)", "5 holds 2", DisplayName = "ReDim, the parameter Set")]
    [DataRow("Box", "Object", "ReDim Items(0 To 5)", "", "5 holds 1", DisplayName = "ReDim")]
    [DataRow("Box", "Object", "Items = Others", "Set o = NewBox(2)", "3 holds 2", DisplayName = "another array assigned, the parameter Set")]
    [DataRow("Object", "Box", "ReDim Items(0 To 5)", "Set o = NewBox(2)", "5 holds 2", DisplayName = "an Object element given to a class")]
    public Task AnElementGivenToAParameterOfAnotherType_IsSet_InTheArrayTheVariableHoldsAfterTheCall(
        string elementType, string parameterType, string statement, string set, string expected)
        => AssertPrintsAsync($"{expected} | Nothing", Program(elementType,
            $"Private Sub Grow(ByRef o As {parameterType}) ;; {statement} ;; {set} ;; End Sub",
            "Grow Items(1) ;; Debug.Print UBound(Items) & \" holds \" & Held(Items(1)) ;; Debug.Print Held(Others(1))"));

    // the array is found again as the argument names it, and the element by its subscripts, not by its place among the elements.
    [TestMethod]
    [DataRow("Grid", "Grid(1, 1)", "ReDim Grid(0 To 1, 0 To 1)", "ReDim Grid(0 To 3, 0 To 3)", DisplayName = "two dimensions")]
    [DataRow("Program.Items", "Program.Items(1)", "ReDim Items(0 To 1)", "ReDim Items(0 To 3)", DisplayName = "named through its module")]
    [DataRow("R.Items", "R.Items(1)", "ReDim R.Items(0 To 1)", "ReDim R.Items(0 To 3)", DisplayName = "a field of a record")]
    public Task TheArrayOfAnElement_HoweverItIsNamed_IsFoundAgain(string array, string element, string before, string statement)
        => AssertPrintsAsync("3 holds 2", Program("Box",
            $"Private Sub Grow(ByRef o As Object) ;; {statement} ;; Set o = NewBox(2) ;; End Sub",
            $"{before} ;; Set {element} = NewBox(1) ;; Grow {element} ;; Debug.Print UBound({array}) & \" holds \" & Held({element})"));

    // a With block of the record, whose field the callee re-dimensions.
    [TestMethod]
    public Task TheArrayOfAnElement_NamedInAWithBlock_IsFoundAgain()
        => AssertPrintsAsync("3 holds 2", Program("Box",
            "Private Sub Grow(ByRef o As Object) ;; ReDim R.Items(0 To 3) ;; Set o = NewBox(2) ;; End Sub",
            "ReDim R.Items(0 To 1) ;; With R ;; Grow .Items(1) ;; End With ;; Debug.Print UBound(R.Items) & \" holds \" & Held(R.Items(1))"));

    // as the element of an array of objects (ObjectTargetFoundAgainTests).
    [TestMethod]
    public Task TheArrayOfAnElement_SelectedByACall_IsSelectedTwice()
        => AssertPrintsAsync("2 calls 2", Program("Box",
            "Private Sub Renew(ByRef o As Object) ;; Set o = NewBox(2) ;; End Sub",
            "ReDim Rs(1).Items(0 To 1) ;; Renew Rs(Nxt()).Items(1) ;; Debug.Print Held(Rs(1).Items(1)) & \" calls \" & Calls"));

    // a call that raises an error gives nothing back, to the array the procedure made either.
    [TestMethod]
    public Task AnErrorInTheProcedure_AfterItResizedTheArray_LeavesTheElementAsItWas()
        => AssertPrintsAsync("5 | 5 holds 1", Program("Box",
            "Private Sub GrowAndFail(ByRef o As Object) ;; ReDim Preserve Items(0 To 5) ;; Set o = NewBox(2) ;; Err.Raise 5 ;; End Sub",
            "On Error Resume Next ;; GrowAndFail Items(1) ;; Debug.Print Err.Number ;; Debug.Print UBound(Items) & \" holds \" & Held(Items(1))"));

    // MS-VBAL §5.3.1.10: with no such element left to hold it, the object the procedure Set ends when the call is over, before error 9 is handled.
    [TestMethod]
    [DataRow("Erase Items", DisplayName = "Erase")]
    [DataRow("ReDim Preserve Items(0 To 0)", DisplayName = "ReDim Preserve below the element")]
    public Task AnObjectWhoseElementIsGone_IsASubscriptOutOfRange_AndEndsWithTheCall(string statement)
        => AssertPrintsAsync("end a | set | end b | error 9", StandardModule("Program",
            "Option Explicit",
            "Private Items() As Thing",
            "Private Function Named(ByVal n As String) As Thing", "    Set Named = New Thing", "    Named.Name = n", "End Function",
            "Private Sub Lose(ByRef o As Object)", "    " + statement, "    Set o = Named(\"b\")", "    Debug.Print \"set\"", "End Sub",
            "Public Sub Main()", "    On Error Resume Next", "    ReDim Items(0 To 1)", "    Set Items(1) = Named(\"a\")", "    Lose Items(1)", "    Debug.Print \"error \" & Err.Number", "End Sub"));
}
