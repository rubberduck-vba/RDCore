using static RDCore.Tests.Cli.CompiledDirectCallTests;
using static RDCore.Tests.Cli.CompiledErrorHandlingTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// An element of an array of <c>String</c>s of variable length, compiled: read as the text it holds, and let-assigned the text as it is (<strong>MS-VBAL
/// §5.4.3.8</strong>, <strong>§5.6.13</strong>), in the cell the array holds it in, as a String variable is. An element of a fixed-length String type, which
/// pads or truncates what it is assigned, is the interpreter's, and so is a subscript outside its dimension, which raises error 9. A program runs the same
/// either way.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.6.13 Index Expressions")]
public sealed class CompiledTextElementTests
{
    // each element written, appended to, measured, compared and joined, none of it the interpreter's.
    [TestMethod]
    public async Task AStringElement_IsReadAndWrittenInCompiledCode()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Built()",
            "End Sub",
            "Private Function Built() As String",
            "    Dim A(1 To 3) As String, I As Long, N As Long, S As String",
            "    For I = 1 To 3",
            "        A(I) = \"n\" & I",
            "        A(I) = A(I) & \"!\"",
            "        N = N + Len(A(I))",
            "        If A(I) = \"n2!\" Then S = S & \"[\" & A(I) & \"]\" Else S = S & A(I)",
            "    Next",
            "    Built = S & N",
            "End Function"), "Built", recoveries: 0, expected: "| n1![n2!]n3!9 |");

    // an element printed is its text, with no space around it.
    [TestMethod]
    public async Task AStringElementPrinted_IsItsText()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Listed",
            "End Sub",
            "Private Sub Listed()",
            "    Dim A(1 To 2) As String, I As Long",
            "    A(1) = \"one\"",
            "    For I = 1 To 2",
            "        Debug.Print A(I); \"-\"; (A(I))",
            "    Next",
            "End Sub"), "Listed", recoveries: 0, expected: "| one-one ; - |");

    // a String assigned is a copy: an element keeps the text it was assigned when what it was assigned from is assigned another, and the other way around.
    [TestMethod]
    public async Task AStringElement_KeepsTheTextItWasAssigned()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Copied()",
            "End Sub",
            "Private Function Copied() As String",
            "    Dim A(1 To 2) As String, T As String",
            "    T = \"t\"",
            "    A(1) = T",
            "    A(2) = A(1)",
            "    T = \"u\"",
            "    A(1) = A(1) & T",
            "    T = A(2)",
            "    A(2) = \"w\"",
            "    Copied = A(1) & \",\" & A(2) & \",\" & T",
            "End Function"), "Copied", recoveries: 0, expected: "| tu,w,t |");

    // MS-VBAL §5.4.3.3-4: an element a ReDim made is the zero-length string, one a ReDim Preserve kept is what it was, and an Erase of a fixed-size array
    // makes each the zero-length string again.
    [TestMethod]
    public async Task AStringElement_IsFoundInTheArrayAReDimOrAnEraseLeft()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Resized()",
            "End Sub",
            "Private Function Resized() As String",
            "    Dim A() As String, F(1 To 2) As String, I As Long",
            "    For I = 1 To 3",
            "        ReDim Preserve A(1 To I)",
            "        A(I) = A(I) & I",
            "        Resized = Resized & A(1) & A(I) & \",\"",
            "    Next",
            "    ReDim A(1 To 2)",
            "    Resized = Resized & \"<\" & A(1) & A(2) & \">\"",
            "    F(1) = \"f\"",
            "    Erase F",
            "    F(2) = F(1) & \"g\"",
            "    Resized = Resized & F(1) & F(2)",
            "End Function"), "Resized", recoveries: 0, expected: "| 11,12,13,<>g |");

    // MS-VBAL §5.6.13: a subscript outside its dimension, written or read, is error 9, and the element beside it is as it was.
    [TestMethod]
    public async Task ASubscriptOutsideTheDimension_IsSubscriptOutOfRange()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Outside()",
            "End Sub",
            "Private Function Outside() As String",
            "    Dim A(1 To 2, 0 To 1) As String, T As String, I As Long",
            "    On Error Resume Next",
            "    A(2, 1) = \"a\"",
            "    I = 3",
            "    A(I, 1) = \"b\"",
            "    Outside = Err.Number",
            "    Err.Clear",
            "    T = \"t\"",
            "    T = A(2, I)",
            "    Outside = Outside & \",\" & Err.Number & \",\" & T & \",\" & A(2, 1) & A(1, 1)",
            "End Function"), "Outside", recoveries: 2, expected: "| 9,9,t,a |");

    // MS-VBAL §5.3.1.11: an array parameter is the caller's array, whose elements the callee reads and writes.
    [TestMethod]
    public async Task AnElementOfAnArrayParameter_IsTheCallers()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Dim A(0 To 2) As String",
            "    A(1) = \"m\"",
            "    Filled A",
            "    Debug.Print A(0) & A(1) & A(2)",
            "End Sub",
            "Private Sub Filled(ByRef Items() As String)",
            "    Dim I As Long",
            "    For I = LBound(Items) To UBound(Items)",
            "        Items(I) = \"(\" & Items(I) & I & \")\"",
            "    Next",
            "End Sub"), "Filled", recoveries: 0, expected: "| (0)(m1)(2) |");

    // an element of an array field of the record a class holds its state in, found where the record holds the array.
    [TestMethod]
    public async Task AnElementOfAnArrayFieldOfARecord_IsReadAndWrittenWhereTheRecordHoldsIt()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Dim C As Crew",
            "    Set C = New Crew",
            "    C.Sign 1, \"Ann\"",
            "    C.Sign 2, \"Bo\"",
            "    C.Sign 1, \"Al\"",
            "    Debug.Print C.Roll",
            "End Sub"), "Sign", recoveries: 0, classes: [("Crew", ModuleWorkspace.ClassModule("Crew",
                "Option Explicit",
                "Private Type TCrew",
                "    Names(1 To 2) As String",
                "End Type",
                "Private this As TCrew",
                "Public Sub Sign(ByVal Place As Long, ByVal Name As String)",
                "    If this.Names(Place) = \"\" Then this.Names(Place) = Name Else this.Names(Place) = this.Names(Place) & \"+\" & Name",
                "End Sub",
                "Public Function Roll() As String",
                "    Roll = this.Names(1) & \";\" & this.Names(2)",
                "End Function"))], expected: "| Ann+Al;Bo |");

    // a value let-coerced to String (MS-VBAL §5.5.1.2.4): a whole number, and what a Variant holds. Null is error 94, which the interpreter raises, and the
    // element is as it was.
    [TestMethod]
    public async Task AStringElement_IsAssignedTheValueLetCoercedToString()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Coerced(7, \"v\")",
            "End Sub",
            "Private Function Coerced(ByVal N As Long, ByVal V As Variant) As String",
            "    Dim A(1 To 3) As String, Nothings As Variant",
            "    Nothings = Null",
            "    A(1) = N",
            "    A(2) = V",
            "    A(3) = \"kept\"",
            "    On Error Resume Next",
            "    A(3) = Nothings",
            "    Coerced = A(1) & A(2) & A(3) & Err.Number",
            "End Function"), "Coerced", recoveries: 1, expected: "| 7vkept94 |");

    // a String with an odd number of bytes, which compiled code holds no text of: the interpreter reads the element, its last byte with it.
    [TestMethod]
    public async Task AStringElementThatEndsWithALoneByte_IsTheInterpretersToRead()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Odd()",
            "End Sub",
            "Private Function Odd() As String",
            "    Dim A(1 To 2) As String, T As String, I As Long",
            "    A(1) = LeftB$(\"abc\", 3)",
            "    For I = 1 To 2",
            "        A(2) = A(1)",
            "        T = A(2)",
            "    Next",
            "    Odd = LenB(A(1)) & LenB(A(2)) & LenB(T)",
            "End Function"), classes: null, expected: "| 333 |");

    // an element of a fixed-length String type is padded or truncated to its length (MS-VBAL §5.5.1.2.5).
    [TestMethod]
    public async Task AFixedLengthStringElement_IsPaddedOrTruncated()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Fixed()",
            "End Sub",
            "Private Function Fixed() As String",
            "    Dim A(1 To 2) As String * 3, I As Long",
            "    For I = 1 To 2",
            "        A(I) = Mid$(\"abcdef\", I * 2)",
            "    Next",
            "    A(2) = \"z\"",
            "    Fixed = \"<\" & A(1) & \",\" & A(2) & \">\"",
            "End Function"), classes: null, expected: "| <bcd,z  > |");

    // an element given to a call inside a condition, and one read in a text after a call that assigned it: MS-VBA reads it when the & is computed, after the
    // call (RD-VBAL §5.6.9.2).
    [TestMethod]
    public async Task AStringElementInAnInstructionThatCalls_IsReadAfterTheCall()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Called()",
            "End Sub",
            "Private Function Called() As String",
            "    Dim A(1 To 2) As String, I As Long, T As String",
            "    A(1) = \"a\"",
            "    A(2) = \"long\"",
            "    For I = 1 To 2",
            "        If IsLong(A(I)) Then T = T & A(I)",
            "    Next",
            "    T = T & Changed(A) & A(1)",
            "    Called = T",
            "End Function",
            "Private Function IsLong(ByVal S As String) As Boolean",
            "    IsLong = Len(S) > 2",
            "End Function",
            "Private Function Changed(ByRef Items() As String) As String",
            "    Items(1) = \"new\"",
            "    Changed = \"-\"",
            "End Function"), classes: null, expected: "| long-new |");
}
