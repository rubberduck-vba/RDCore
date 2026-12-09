using static RDCore.Tests.Cli.CompiledDirectCallTests;
using static RDCore.Tests.Cli.CompiledErrorHandlingTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// An element of the array a <c>Variant</c> holds, whose elements are of a type known only when it is read, compiled: one of a scalar kind read as the
/// Variant that holds its value, and let-assigned a value let-coerced to its kind (<strong>MS-VBAL §5.4.3.8</strong>, <strong>§5.5.1.2.12</strong>); and a
/// <c>String</c> let-assigned to an element of an array of Variants, which then holds a copy of it. A program runs the same either way. The procedure
/// each test is about does the Lets; <c>Main</c> reads what they left and prints it.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.6.13 Index Expressions")]
public sealed class CompiledHeldElementTests
{
    // each scalar kind, assigned a value of its own kind through the Variant and read back as a Variant of its subtype; the arrays the Variant was given are
    // copies, which keep what they held.
    [TestMethod]
    public async Task AnElementOfAScalarArrayAVariantHolds_IsReadAsAVariantOfItsKind()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Dim Seen(0 To 8) As Variant, K As Long, S As String",
            "    Kinds Seen",
            "    For K = 0 To 8",
            "        S = S & VarType(Seen(K)) & \":\" & Seen(K) & \",\"",
            "    Next",
            "    Debug.Print S",
            "End Sub",
            "Private Sub Kinds(ByRef Seen() As Variant)",
            "    Dim Y(0) As Byte, N(0) As Integer, L(0) As Long, D(0) As Double, C(0) As Currency, B(0) As Boolean, T(0) As Date",
            "    Dim yv As Byte, nv As Integer, lv As Long, dv As Double, cv As Currency, bv As Boolean, tv As Date, V As Variant",
            "    yv = 200: nv = -7: lv = 70000: dv = 1.5: cv = 2.25: bv = True: tv = #1/2/2000#",
            "    V = Y",
            "    V(0) = yv",
            "    Seen(0) = V(0)",
            "    V = N",
            "    V(0) = nv",
            "    Seen(1) = V(0)",
            "    V = L",
            "    V(0) = lv",
            "    Seen(2) = V(0)",
            "    V = D",
            "    V(0) = dv",
            "    Seen(3) = V(0)",
            "    V = C",
            "    V(0) = cv",
            "    Seen(4) = V(0)",
            "    V = B",
            "    V(0) = bv",
            "    Seen(5) = V(0)",
            "    V = T",
            "    V(0) = tv",
            "    Seen(6) = V(0)",
            "    Seen(7) = L(0)",
            "    Seen(8) = D(0)",
            "End Sub"), "Kinds", recoveries: 0, expected: "| 17:200,2:-7,3:70000,5:1.5,6:2.25,11:True,7:1/2/2000,3:0,5:0, |");

    // an element read and written in a loop, the array kept from one to the next, and found again once the Variant is given another array.
    [TestMethod]
    public async Task AnElementOfAScalarArrayAVariantHolds_IsFoundInTheArrayItHoldsNow()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Dim Seen(1 To 4) As Variant",
            "    Summed Seen",
            "    Debug.Print Seen(1) & \",\" & Seen(2) & \",\" & TypeName(Seen(2)) & \",\" & Seen(3) & \",\" & Seen(4)",
            "End Sub",
            "Private Sub Summed(ByRef Seen() As Variant)",
            "    Dim A(1 To 2) As Long, B(1 To 2) As Double, V As Variant, I As Long, S As Double",
            "    A(1) = 1",
            "    A(2) = 2",
            "    B(1) = 0.5",
            "    B(2) = 0.25",
            "    V = A",
            "    For I = 1 To 2",
            "        V(I) = V(I) * 10",
            "        S = S + V(I)",
            "    Next",
            "    V = B",
            "    For I = 1 To 2",
            "        S = S + V(I)",
            "    Next",
            "    V(1) = 4",
            "    Seen(1) = S",
            "    Seen(2) = V(1)",
            "    Seen(3) = B(1)",
            "    Seen(4) = A(1)",
            "End Sub"), "Summed", recoveries: 0, expected: "| 30.75,4,Double,0.5,1 |");

    // MS-VBAL §5.5.1.2.1, §5.5.1.2.3: a value let-coerced to the element's kind, a Double rounded half to even; one the kind cannot hold is error 6, and a
    // String converted to a number: the interpreter runs those 2 Lets. The element keeps what it held where the Let failed.
    [TestMethod]
    public async Task AnElementOfAScalarArrayAVariantHolds_IsAssignedTheValueLetCoercedToItsKind()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Dim Seen(0 To 4) As Variant",
            "    Coerced Seen",
            "    Debug.Print Seen(0) & \",\" & Seen(1) & \",\" & Seen(2) & \",\" & Seen(3) & \",\" & Seen(4)",
            "End Sub",
            "Private Sub Coerced(ByRef Seen() As Variant)",
            "    Dim N(0 To 3) As Integer, V As Variant, D As Double, L As Long, I As Long",
            "    V = N",
            "    D = 2.5",
            "    V(0) = D",
            "    D = 3.5",
            "    V(1) = D",
            "    On Error Resume Next",
            "    L = 40000",
            "    V(2) = L",
            "    Seen(4) = Err.Number",
            "    V(3) = \"12\"",
            "    For I = 0 To 3",
            "        Seen(I) = V(I)",
            "    Next",
            "End Sub"), "Coerced", recoveries: 2, expected: "| 2,4,0,12,6 |");

    // MS-VBAL §5.5.1.2.12: a String assigned to an element of an array of Variants is a copy, of the String subtype, which keeps the text it was assigned.
    [TestMethod]
    public async Task AStringAssignedToAVariantElement_IsACopyOfIt()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Dim A(1 To 3) As Variant",
            "    Copied A",
            "    Debug.Print A(1) & \",\" & A(2) & \",\" & A(3) & \",\" & TypeName(A(2)) & VarType(A(3))",
            "End Sub",
            "Private Sub Copied(ByRef A() As Variant)",
            "    Dim T As String, I As Long",
            "    T = \"t\"",
            "    For I = 1 To 3",
            "        A(I) = T & I",
            "    Next",
            "    T = \"u\"",
            "    A(2) = T",
            "    T = \"w\"",
            "End Sub"), "Copied", recoveries: 0, expected: "| t1,u,t3,String8 |");

    // a String assigned to an element of the array of Variants a Variant holds; and to an element that holds an array, which the assignment lets go of:
    // the interpreter runs that one Let.
    [TestMethod]
    public async Task AStringAssignedToAnElementThatHoldsAnArray_ReplacesIt()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Dim A(1 To 2) As Variant, Held As Variant",
            "    Held = A",
            "    A(1) = Array(1, 2)",
            "    Replaced A, Held",
            "    Debug.Print Held(1) & Held(2) & \",\" & A(1) & TypeName(A(1))",
            "End Sub",
            "Private Sub Replaced(ByRef A() As Variant, ByRef Held As Variant)",
            "    Dim I As Long",
            "    For I = 1 To 2",
            "        Held(I) = \"v\" & I",
            "    Next",
            "    A(1) = \"s\"",
            "End Sub"), "Replaced", recoveries: 1, expected: "| v1v2,sString |");

    // an element of an array of Strings a Variant holds, which a Let coerces what it is assigned to; written and read as the interpreter does.
    [TestMethod]
    public async Task AnElementOfAStringArrayAVariantHolds_IsTheInterpretersToAssign()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Joined()",
            "End Sub",
            "Private Function Joined() As String",
            "    Dim V As Variant, I As Long",
            "    V = Split(\"a,b\", \",\")",
            "    For I = 0 To 1",
            "        V(I) = V(I) & I",
            "    Next",
            "    V(1) = 5",
            "    Joined = V(0) & V(1) & TypeName(V(1))",
            "End Function"), expected: "| a05String |");
}
