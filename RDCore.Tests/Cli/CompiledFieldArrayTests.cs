using static RDCore.Tests.Cli.CompiledDirectCallTests;
using static RDCore.Tests.Cli.CompiledErrorHandlingTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// An array field compiled: an array variable of a module, of the class a member is of, or a <c>Static</c> array of a procedure, whose elements compiled
/// code finds in the array the variable's cell holds each time (<strong>MS-VBAL §5.6.13</strong>), as it finds an element of an array variable of the
/// procedure. A program runs the same either way.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.6.13 Index Expressions")]
public sealed class CompiledFieldArrayTests
{
    private static readonly (string Name, string Source)[] Grids =
    [
        ("Grid", ModuleWorkspace.ClassModule("Grid",
            "Option Explicit",
            "Private mCells() As Long",
            "Private Sub Class_Initialize()",
            "    ReDim mCells(1 To 3)",
            "End Sub",
            "Public Sub Add(ByVal Amount As Long)",
            "    Dim I As Long",
            "    For I = 1 To 3",
            "        mCells(I) = mCells(I) + Amount * I",
            "    Next",
            "End Sub",
            "Public Function Sum() As Long",
            "    Dim I As Long",
            "    For I = LBound(mCells) To UBound(mCells)",
            "        Sum = Sum + mCells(I)",
            "    Next",
            "End Function")),
    ];

    // an array of a module, written and read in a loop, its bounds read with LBound and UBound.
    [TestMethod]
    public async Task AnElementOfAModulesArray_IsReadAndWrittenInTheArrayItHolds()
        => await AssertAlikeAsync(Program(
            "Private mLongs() As Long",
            "Public Sub Main()",
            "    ReDim mLongs(1 To 5)",
            "    Fill",
            "    Debug.Print mLongs(1) & \",\" & mLongs(5) & \",\" & mLongs(3)",
            "End Sub",
            "Private Sub Fill()",
            "    Dim I As Long",
            "    For I = LBound(mLongs) To UBound(mLongs)",
            "        mLongs(I) = I * I",
            "    Next",
            "    For I = 2 To 5",
            "        mLongs(I) = mLongs(I) + mLongs(I - 1)",
            "    Next",
            "End Sub"), "Fill", recoveries: 0, expected: "| 1,55,14 |");

    // MS-VBAL §5.4.3.3: a procedure called between two element writes gives the variable another array, keeping the elements it held; what is written
    // after the call is written in that array. The ReDim in the called procedure is compiled code's too.
    [TestMethod]
    public async Task AnElementOfAModulesArray_IsFoundInTheArrayACallLeftItHolding()
        => await AssertAlikeAsync(Program(
            "Private mItems() As Long",
            "Public Sub Main()",
            "    ReDim mItems(1 To 2)",
            "    Debug.Print Grown() & \",\" & UBound(mItems) & \",\" & mItems(4)",
            "End Sub",
            "Private Function Grown() As Long",
            "    Dim I As Long",
            "    mItems(1) = 7",
            "    Grow",
            "    For I = 1 To UBound(mItems)",
            "        mItems(I) = mItems(I) + I",
            "        Grown = Grown * 10 + mItems(I)",
            "    Next",
            "End Function",
            "Private Sub Grow()",
            "    ReDim Preserve mItems(1 To 4)",
            "End Sub"), "Grown", recoveries: 0, expected: "| 8234,4,4 |");

    // an array of the class a member is of: each object holds its own, which its members read and write.
    [TestMethod]
    public async Task AnElementOfAnObjectsArray_IsReadAndWrittenInTheArrayThatObjectHolds()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Dim A As Grid, B As Grid",
            "    Set A = New Grid",
            "    Set B = New Grid",
            "    A.Add 1",
            "    A.Add 2",
            "    B.Add 10",
            "    Debug.Print A.Sum & \",\" & B.Sum",
            "End Sub"), "Add", recoveries: 0, classes: Grids, expected: "| 18,60 |");

    // MS-VBAL §5.2.3.1.1: a Static array keeps its elements from one call of its procedure to the next.
    [TestMethod]
    public async Task AnElementOfAStaticArray_KeepsWhatItWasAssignedFromCallToCall()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Counted 1",
            "    Counted 1",
            "    Counted 2",
            "    Debug.Print Counted(1) & \",\" & Counted(2) & \",\" & Counted(3)",
            "End Sub",
            "Private Function Counted(ByVal K As Long) As Long",
            "    Static Seen(1 To 3) As Long",
            "    Seen(K) = Seen(K) + 1",
            "    Counted = Seen(K)",
            "End Function"), "Counted", recoveries: 0, expected: "| 3,2,1 |");

    // a fixed array of Strings and one of Variants of a module: a String element holds the text assigned to it, a Variant element the value, of its type.
    [TestMethod]
    public async Task AnElementOfAModulesArrayOfStringsOrVariants_HoldsWhatItWasAssigned()
        => await AssertAlikeAsync(Program(
            "Private mNames(1 To 3) As String",
            "Private mValues(1 To 3) As Variant",
            "Public Sub Main()",
            "    Named",
            "    Debug.Print mNames(2) & mValues(3) & TypeName(mValues(3)) & Len(mNames(1) & mNames(3))",
            "End Sub",
            "Private Sub Named()",
            "    Dim I As Long",
            "    For I = 1 To 3",
            "        mNames(I) = CStr(I)",
            "        mValues(I) = I * 1.5",
            "    Next",
            "End Sub"), "Named", recoveries: 0, expected: "| 24.5Double2 |");

    // a subscript outside the array's dimension: error 9, raised where the interpreter raises it, the element written nowhere.
    [TestMethod]
    public async Task AnElementOutsideAModulesArray_RaisesError9()
        => await AssertAlikeAsync(Program(
            "Private mLongs(1 To 2) As Long",
            "Public Sub Main()",
            "    Debug.Print Outside() & \",\" & mLongs(1) & \",\" & mLongs(2)",
            "End Sub",
            "Private Function Outside() As Long",
            "    On Error Resume Next",
            "    mLongs(1) = 5",
            "    mLongs(3) = 6",
            "    Outside = Err.Number",
            "End Function"), expected: "| 9,5,0 |");
}
