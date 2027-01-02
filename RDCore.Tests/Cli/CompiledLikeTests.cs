using RDCore.Runtime.Compiled;
using static RDCore.Tests.Cli.CompiledErrorHandlingTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// <c>Like</c> (MS-VBAL §5.6.9.6) in compiled code: matched as the interpreter matches it, by the same matcher, whatever its operands are, and the error 93
/// of an invalid pattern raised where the match reaches it. What a pattern matches is <see cref="LikeOperatorTests"/>'.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.6.9.6 Binary 'Like' Operator")]
public sealed class CompiledLikeTests
{
    private static string Program(params string[] lines) => string.Join("\r\n", lines) + "\r\n";

    private static void AssertNoneStepped(CompilationResult result)
        => Assert.IsEmpty(result.Stepped, string.Join("; ", result.Stepped.Select(reason => $"{reason.Kind} {reason.Detail}")));

    // each statement that takes a condition or a value, of a constant pattern, a Const one, one in a variable and one joined as it runs; no instruction is the
    // interpreter's.
    [TestMethod]
    [DataRow("If S Like \"INV-####-*\" Then N = N + I", "10", DisplayName = "If")]
    [DataRow("If Not S Like P And I > 2 Or S Like \"[A-F]*\" Then N = N + I", "7", DisplayName = "Not, And, Or")]
    [DataRow("B = S Like \"*\" & CStr(I) & \"*\": If B Then N = N + I", "6", DisplayName = "a Let, and a pattern joined as it runs")]
    [DataRow("Select Case True: Case S Like \"X*\": N = -1: Case S Like Q: N = N + I: End Select", "10", DisplayName = "Select Case True")]
    [DataRow("Do While Left$(T, 1) Like \"[a-z]\": T = Mid$(T, 2): N = N + 1: Loop", "3", DisplayName = "Do While")]
    [DataRow("If I Like \"[2-3]\" Then N = N + I", "5", DisplayName = "a number, matched as its digits")]
    [DataRow("V = I: If V Like \"[!4]\" Then N = N + I", "6", DisplayName = "a Variant that holds a number")]
    [DataRow("V = S: If \"INV\" Like Left$(V, 3) Then N = N + I", "10", DisplayName = "a Variant's text in the pattern")]
    [DataRow("If Hex$(I + 9) Like \"[A-C]\" Then N = N + I", "6", DisplayName = "what a function of the library returns")]
    [DataRow("If \"b\" & Space$(I) Like Replace(\"a??\", \"A\", \"b\", 1, 1, vbTextCompare) Then N = N + I", "2", DisplayName = "a pattern such a function returns")]
    public async Task Like_IsMatchedInCompiledCode(string statement, string expected)
        => AssertNoneStepped(await AssertAlikeAsync(Program(
            "Private Const Q As String = \"*-0042\"",
            "Public Sub Main()",
            "    Debug.Print \"N=\" & Count(\"INV-2026-0042\", \"???\") & \".\"",
            "End Sub",
            "Private Function Count(ByVal S As String, ByVal P As String) As Long",
            "    Dim I As Long, N As Long, B As Boolean, T As String, V As Variant",
            "    T = \"abc1\"",
            "    For I = 1 To 4",
            $"        {statement}",
            "    Next",
            "    Count = N",
            "End Function"), "Count", recoveries: 0, expected: $"N={expected}."));

    // error 93 where the match reaches the invalid element, and none where it does not (observed in MS-VBA: LikeOperatorTests), the pattern parsed when the
    // procedure is compiled or as it runs. The interpreter raises it, once for each.
    [TestMethod]
    [DataRow("\"a[z-a]\"", DisplayName = "a constant pattern")]
    [DataRow("P", DisplayName = "a pattern in a variable")]
    public async Task AnInvalidPattern_RaisesError93_WhereTheMatchReachesIt(string pattern)
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Tried(\"b\", \"a[z-a]\") & \" \" & Tried(\"a\", \"a[z-a]\") & \" \" & Tried(\"ab\", \"a[z-a]\")",
            "End Sub",
            "Private Function Tried(ByVal S As String, ByVal P As String) As Long",
            "    Dim B As Boolean",
            "    On Error Resume Next",
            $"    B = S Like {pattern}",
            "    Tried = Err.Number",
            "    If B Then Tried = Tried + 1000",
            "End Function"), "Tried", recoveries: 1, expected: "0 0 93");

    // with no handler, the error ends the program, at the operation.
    [TestMethod]
    public async Task AnInvalidPattern_WithNoHandler_EndsTheProgram()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print IsIt(\"a\")",
            "End Sub",
            "Private Function IsIt(ByVal S As String) As Boolean",
            "    IsIt = S Like \"[\"",
            "End Function"), "IsIt", recoveries: 0, walkBacks: 1, expected: " 93 ");

    // what the value of a Variant is let-coerced to, or is not: Null gives Null, an array has no text (13), and an object is its default member's value.
    // The operation is compiled code's, which gives the interpreter the values it writes no text of.
    [TestMethod]
    [DataRow("V = \"abc\"", "True", DisplayName = "a String")]
    [DataRow("V = Empty", "False", DisplayName = "Empty")]
    [DataRow("V = Null", "Null", DisplayName = "Null")]
    [DataRow("V = #1/2/2020#", "False", DisplayName = "a Date")]
    [DataRow("V = Array(1)", "e13", DisplayName = "an array")]
    [DataRow("Set V = New Named", "True", DisplayName = "an object with a default member")]
    public async Task LikeOfAVariant_IsOfTheTextOfItsValue(string held, string expected)
    {
        var compiled = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print \"(\" & Tried() & \")\"",
            "End Sub",
            "Private Function Tried() As String",
            "    Dim V As Variant, R As Variant",
            $"    {held}",
            "    On Error Resume Next",
            "    R = V Like \"a*\"",
            "    If Err.Number <> 0 Then",
            "        Tried = \"e\" & Err.Number",
            "    ElseIf IsNull(R) Then",
            "        Tried = \"Null\"",
            "    Else",
            "        Tried = CStr(R)",
            "    End If",
            "End Function"),
            [("Named", ModuleWorkspace.ClassModule("Named", "Public Property Get Value() As String", "Attribute Value.VB_UserMemId = 0", "    Value = \"abc\"", "End Property"))],
            expected: $"({expected})");
        var tried = compiled["Tried"];
        Assert.IsNotNull(tried.Body, "Tried is not compiled");
        Assert.IsFalse(tried.Stepped.Any(reason => reason.Detail == "Like"), "the interpreter runs the operation");
    }

    // the comparison mode of the module.
    [TestMethod]
    [DataRow("Binary", "False", DisplayName = "Binary")]
    [DataRow("Text", "True", DisplayName = "Text")]
    public async Task Like_IsMatchedInTheComparisonModeOfTheModule(string compare, string expected)
        => AssertNoneStepped(await AssertAlikeAsync(Program(
            $"Option Compare {compare}",
            "Public Sub Main()",
            "    Debug.Print IsIt(\"ABC\") & \".\"",
            "End Sub",
            "Private Function IsIt(ByVal S As String) As Boolean",
            "    IsIt = S Like \"a[a-c]c\"",
            "End Function"), "IsIt", recoveries: 0, expected: $"{expected}."));

    // the mode of the module the operation is in, whichever module calls it.
    [TestMethod]
    public async Task Like_InAModuleCalledByAnotherOfAnotherMode_IsMatchedInItsOwn()
    {
        var compiled = await AssertAlikeAsync(Program(
            "Option Compare Binary",
            "Public Sub Main()",
            "    Dim F As New Folded",
            "    Debug.Print Exact(\"ABC\") & F.Alike(\"ABC\") & Exact(\"ABC\") & \".\"",
            "End Sub",
            "Private Function Exact(ByVal S As String) As Boolean",
            "    Exact = S Like \"a[a-c]c\"",
            "End Function"),
            [("Folded", ModuleWorkspace.ClassModule("Folded", "Option Compare Text", "Public Function Alike(ByVal S As String) As Boolean",
                "    Alike = S Like \"a[a-c]c\"", "End Function"))],
            expected: "FalseTrueFalse.");
        AssertNoneStepped(compiled["Exact"]);
        AssertNoneStepped(compiled["Alike"]);
    }

    // each call of the operands is made once, the left one first, an invalid pattern included: the interpreter given the statement makes neither again.
    [TestMethod]
    public async Task LikeOfWhatCallsReturn_MakesEachCallOnce_InOrder()
        => await AssertAlikeAsync(Program(
            "Private Calls As String",
            "Public Sub Main()",
            "    Debug.Print Tried(\"a*\") & \" \" & Tried(\"[\") & \" \" & Calls",
            "End Sub",
            "Private Function Given(ByVal S As String) As String",
            "    Calls = Calls & S",
            "    Given = S",
            "End Function",
            "Private Function Tried(ByVal P As String) As Long",
            "    Dim B As Boolean",
            "    On Error Resume Next",
            "    B = Given(\"ab\") Like Given(P)",
            "    Tried = Err.Number",
            "    If B Then Tried = Tried + 1000",
            "End Function"), "Tried", recoveries: 1, expected: "1000 93 aba*ab[");
}
