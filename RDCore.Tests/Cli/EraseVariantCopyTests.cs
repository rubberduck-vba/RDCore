using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Cli;

/// <summary>
/// <c>Erase</c> of a <c>Variant</c> that holds a copy of a fixed-size array (<strong>MS-VBAL §5.4.3.4</strong>): the copy is left with no elements, as a
/// resizable array is. A <c>Variant</c> reference parameter given the fixed-size array itself is that array, and resets its elements (observed in Excel).
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.4.3.4 Erase Statement")]
public sealed class EraseVariantCopyTests
{
    // body: the lines of Main, ";;" between them.
    private static string Program(string body)
        => ModuleWorkspace.StandardModule("Program",
        [
            "Option Explicit",
            "Private Type Holder",
            "    F As Variant",
            "End Type",
            "Private M As Variant",
            "Public Sub Main()",
            "    Dim a(1 To 3) As Long, w As Variant, x(0 To 1) As Variant, h As Holder, b() As Long",
            "    a(1) = 7",
            .. body.Split(";;").Select(line => "    " + line.Trim()),
            "End Sub",
            "Private Sub Show(ByRef v As Variant)",
            "    On Error Resume Next",
            "    Dim bounds As String",
            "    bounds = \"err\"",
            "    bounds = LBound(v) & \"-\" & UBound(v)",
            "    If Err.Number <> 0 Then bounds = \"err \" & Err.Number",
            "    Debug.Print TypeName(v) & \" \" & bounds",
            "End Sub",
            "Private Sub Wipe(ByRef p As Variant)",
            "    Erase p",
            "End Sub",
            "Private Sub WipeOn(ByRef p As Variant)",
            "    Wipe p",
            "End Sub",
            "Private Function Erased() As Variant",
            "    Dim a(1 To 3) As Long",
            "    Erased = a",
            "    Erase Erased",
            "    Dim kind As String",
            "    kind = TypeName(Erased)",
            "    Erased = kind",
            "End Function",
            "Private Function ErasedDynamic() As Variant",
            "    Dim b() As Long",
            "    ReDim b(0 To 2)",
            "    ErasedDynamic = b",
            "    Erase ErasedDynamic",
            "    Dim kind As String",
            "    kind = TypeName(ErasedDynamic)",
            "    ErasedDynamic = kind",
            "End Function",
        ]);

    [TestMethod]
    [DataRow("w = a ;; Erase w ;; Show w ;; Debug.Print a(1)", "Long() err 9|7", DisplayName = "a local")]
    [DataRow("M = a ;; Erase M ;; Show M", "Long() err 9", DisplayName = "a module variable")]
    [DataRow("x(1) = a ;; Erase x(1) ;; Show x(1) ;; Debug.Print a(1)", "Long() err 9|7", DisplayName = "an element of a Variant array")]
    [DataRow("h.F = a ;; Erase h.F ;; Show h.F", "Long() err 9", DisplayName = "a Variant field of a record")]
    [DataRow("w = a ;; Erase w ;; ReDim w(0 To 4) ;; Show w", "Long() 0-4", DisplayName = "a ReDim after the Erase")]
    [DataRow("w = a ;; ReDim w(0 To 1) As Long ;; Show w", "Long() 0-1", DisplayName = "a ReDim with no Erase")]
    [DataRow("w = Array(1, 2) ;; Erase w ;; Show w", "Variant() err 9", DisplayName = "an array of Array()")]
    [DataRow("w = a ;; Wipe w ;; Show w ;; Debug.Print a(1)", "Long() err 9|7", DisplayName = "a ByRef Variant given a Variant with a copy")]
    [DataRow("w = a ;; WipeOn w ;; Show w", "Long() err 9", DisplayName = "passed on to another ByRef Variant")]
    [DataRow("Debug.Print Erased()", "Long()", DisplayName = "a Variant function's result")]
    [DataRow("Debug.Print ErasedDynamic()", "Long()", DisplayName = "a Variant function's result holding a dynamic array")]
    public Task ACopy_IsLeftWithNoElements(string body, string expected) => AssertOutput(body, expected);

    [TestMethod]
    [DataRow("Wipe a ;; Debug.Print UBound(a) & \" \" & a(1)", "3 0", DisplayName = "a ByRef Variant given the fixed array")]
    [DataRow("WipeOn a ;; Debug.Print UBound(a) & \" \" & a(1)", "3 0", DisplayName = "passed on to another ByRef Variant")]
    [DataRow("ReDim b(0 To 2) ;; Wipe b ;; Show b", "Long() err 9", DisplayName = "a ByRef Variant given a dynamic array")]
    public Task AnArrayItselfGivenByReference_IsErasedAsWhatItIs(string body, string expected) => AssertOutput(body, expected);

    private static async Task AssertOutput(string body, string expected)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var output = await ModuleWorkspace.RunAsync([], Program(body), engine);

            Assert.AreEqual(expected, string.Join("|", output), engine.ToString());
        }
    }
}
