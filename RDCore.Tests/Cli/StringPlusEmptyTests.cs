using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §5.6.9.3.2</strong> a <c>String</c> and <c>Empty</c> joined by <c>+</c>, in either order: the <c>String</c>, as MS-VBA has it (recorded in
/// Excel, 64-bit). Each program runs in the interpreter and in compiled code.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.6.9.3.2 Binary '+' Operator")]
public sealed class StringPlusEmptyTests
{
    // the body runs in a procedure of its own; R is the result it shows, with its type.
    private static async Task<string> RunAsync(string body, VBExecutionEngine engine)
        => string.Join("/", await ModuleWorkspace.RunAsync([], ModuleWorkspace.StandardModule("Program",
            ["Option Explicit", "Public Sub Main()", "    Debug.Print Shown()", "End Sub",
                "Private Function Shown() As String", "    Dim R As Variant", .. body.Split(" ;; "),
                "    Shown = TypeName(R) & \" \" & R", "End Function"]), engine));

    [TestMethod]
    [DataRow("R = Empty + \"abc\"", "String abc", DisplayName = "Empty first")]
    [DataRow("R = \"abc\" + Empty", "String abc", DisplayName = "Empty second")]
    [DataRow("R = Empty + \"5\"", "String 5", DisplayName = "a String that reads as a number")]
    [DataRow("Dim V As Variant ;; V = \"abc\" ;; R = Empty + V", "String abc", DisplayName = "a Variant that holds a String")]
    [DataRow("Dim S As String ;; S = \"abc\" ;; R = R + S", "String abc", DisplayName = "a Variant that was assigned nothing")]
    [DataRow("Dim I As Long ;; For I = 1 To 3 ;; R = R + \"x\" ;; Next", "String xxx", DisplayName = "text built up in a Variant")]
    [DataRow("Dim A(1 To 2) As Variant ;; R = A(1) + \"x\"", "String x", DisplayName = "an element of a Variant array that was assigned nothing")]
    [DataRow("Dim A(0 To 1) As Variant ;; R = \"5\" + A(0)", "String 5", DisplayName = "an empty element of a Variant array second")]
    [DataRow("Dim V As Variant, F As String * 5 ;; F = \"5\" ;; R = V + F ;; R = R & \"|\"", "String 5    |", DisplayName = "a fixed-length String second")]
    [DataRow("Dim V As Variant, F As String * 5 ;; F = \"5\" ;; R = F + V ;; R = R & \"|\"", "String 5    |", DisplayName = "a fixed-length String first")]
    [DataRow("R = TypeName(Empty + \"\") & Len(Empty + \"\")", "String String0", DisplayName = "an empty String")]
    public async Task AStringPlusEmpty_IsTheString(string body, string expected) => await AssertBothEnginesAsync(body, expected);

    [TestMethod]
    [DataRow("R = \"5\" + 1", "Double 6", DisplayName = "a String and a number are added")]
    [DataRow("R = Empty + Empty", "Integer 0", DisplayName = "two Empty values are added")]
    [DataRow("R = \"5\" - Empty", "Double 5", DisplayName = "a String less Empty is a number")]
    [DataRow("Dim V As Variant ;; R = \"5\" * V", "Double 0", DisplayName = "a String times Empty is a number")]
    [DataRow("Dim V As Variant ;; R = V / \"5\"", "Double 0", DisplayName = "Empty divided by a String is a number")]
    [DataRow("Dim V As Variant ;; On Error Resume Next ;; R = V - \"x\" ;; R = Err.Number", "Long 13", DisplayName = "Empty less a String that is no number is a type mismatch")]
    [DataRow("R = \"abc\" + Null", "Null", DisplayName = "a String and Null are Null")]
    public async Task AnyOtherOperation_IsArithmetic(string body, string expected) => await AssertBothEnginesAsync(body, expected);

    private static async Task AssertBothEnginesAsync(string body, string expected)
    {
        Assert.AreEqual(expected, await RunAsync(body, VBExecutionEngine.Interpreter), "interpreter");
        Assert.AreEqual(expected, await RunAsync(body, VBExecutionEngine.Compiled), "compiled");
    }
}
