using RDCore.Runtime.Compiled;
using static RDCore.Tests.Cli.CompiledDirectCallTests;
using static RDCore.Tests.Cli.CompiledErrorHandlingTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// An element of an array of <c>Variant</c>s let-coerced to <c>String</c> (<c>T = V(R, C) &amp; ""</c>), read where the array holds it by compiled code, as a
/// <c>Variant</c> variable is: the text the interpreter's let-coercion writes of a whole number, a <c>Single</c>, a <c>Double</c>, a <c>String</c>
/// or <c>Empty</c> (MS-VBAL §5.5.1.2.4, §5.5.1.2.11). What compiled code writes no text of is the interpreter's, once. A program runs the same either way.
/// </summary>
[TestClass]
public sealed class CompiledVariantElementTextTests
{
    // the text of an element, joined to nothing, joined to Strings and assigned as it is: no statement is the interpreter's.
    [TestMethod]
    public async Task ANumberAStringOrEmpty_IsReadAsText_InCompiledCode()
    {
        var result = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Dim V(1 To 12) As Variant",
            "    V(1) = CByte(200)",
            "    V(2) = 300",
            "    V(3) = -70000",
            "    V(4) = 5^",
            "    V(5) = 0.1!",
            "    V(6) = 1.5",
            "    V(7) = 1E+20",
            "    V(8) = -0.5",
            "    V(9) = \"text\"",
            "    V(10) = \"\"",
            "    V(11) = vbNullString",
            "    Debug.Print Texts(V)",
            "End Sub",
            "Private Function Texts(ByRef V() As Variant) As String",
            "    Dim I As Long, T As String, S As String",
            "    For I = 1 To 12",
            "        T = V(I) & \"\"",
            "        S = S & T & \"<\" & V(I) & \">\"",
            "        T = V(I)",
            "        S = S & T & \",\"",
            "    Next",
            "    Texts = S",
            "End Function"), "Texts", recoveries: 0,
            expected: "| 200<200>200,300<300>300,-70000<-70000>-70000,5<5>5,0.1<0.1>0.1,1.5<1.5>1.5,1E+20<1E+20>1E+20,-0.5<-0.5>-0.5,"
                + "text<text>text,<>,<>,<>, |");
        AssertNotStepped(result);
    }

    // the array a Variant variable holds, whose elements are Variants, Strings (Split) or numbers held as bytes, in one dimension and in two. The variable is
    // passed by reference: the frame holds an array passed by value in no Variant's cell, and each element of it is the interpreter's to read, as text or not.
    [TestMethod]
    public async Task AnElementOfTheArrayAVariantHolds_IsReadAsText_InCompiledCode()
    {
        var program = Program(
            "Public Sub Main()",
            "    Dim L(0 To 1) As Long, D(0 To 1) As Double, G(0 To 1, 1 To 2) As Variant, V As Variant",
            "    L(1) = -7",
            "    D(1) = 2.25",
            "    G(0, 1) = 1.5",
            "    G(1, 1) = \"b\"",
            "    G(0, 2) = 3",
            "    V = L",
            "    Debug.Print Row(V)",
            "    V = D",
            "    Debug.Print Row(V)",
            "    V = Split(\"a,b\", \",\")",
            "    Debug.Print Row(V)",
            "    V = Array(0.5, \"c\")",
            "    Debug.Print Row(V)",
            "    V = G",
            "    Debug.Print Block(V)",
            "End Sub",
            "Private Function Row(ByRef V As Variant) As String",
            "    Dim I As Long, S As String",
            "    For I = 0 To 1",
            "        S = S & V(I) & \"|\"",
            "    Next",
            "    Row = S",
            "End Function",
            "Private Function Block(ByRef V As Variant) As String",
            "    Dim R As Long, C As Long, S As String",
            "    For C = 1 To 2",
            "        For R = 0 To 1",
            "            S = S & V(R, C) & \"|\"",
            "        Next",
            "    Next",
            "    Block = S",
            "End Function");
        foreach (var procedure in new[] { "Row", "Block" })
        {
            AssertNotStepped(await AssertAlikeAsync(program, procedure, recoveries: 0, expected: "| 0|-7| ; 0|2.25| ; a|b| ; 0.5|c| ; 1.5|b|3|| |"));
        }
    }

    // an element of a ParamArray is the caller's variable, whatever its type (MS-VBAL §5.3.1.5).
    [TestMethod]
    public async Task AnElementOfAParamArray_IsTheTextOfTheCallersVariable()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Dim L As Long, D As Double, S As String, W As Variant",
            "    L = 12",
            "    D = 2.5",
            "    S = \"s\"",
            "    W = \"w\"",
            "    Debug.Print Listed(L, D, S, W, 1.5, \"x\")",
            "End Sub",
            "Private Function Listed(ParamArray P() As Variant) As String",
            "    Dim I As Long, T As String",
            "    For I = 0 To 5",
            "        T = T & P(I) & \"|\"",
            "    Next",
            "    Listed = T",
            "End Function"), expected: "| 12|2.5|s|w|1.5|x| |");

    // what compiled code writes no text of is let-coerced once, by the interpreter, which raises its error once; the next element is compiled code's again.
    // Null joined to a String is the String (MS-VBAL §5.6.9.4). An element outside the array is error 9.
    [TestMethod]
    public async Task AnyOtherElement_IsTheInterpretersToRead()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Dim V(1 To 9) As Variant",
            "    V(1) = 1.5@",
            "    V(2) = #1/2/2003#",
            "    V(3) = True",
            "    V(4) = Null",
            "    Set V(5) = New Valued",
            "    V(6) = Array(1, 2)",
            "    V(7) = 5",
            "    Set V(8) = Nothing",
            "    Texts V",
            "End Sub",
            "Private Sub Texts(ByRef V() As Variant)",
            "    Dim I As Long, T As String",
            "    On Error Resume Next",
            "    For I = 1 To 10",
            "        T = \"?\"",
            "        T = V(I) & \"\"",
            "        Debug.Print T & \" \" & Err.Number",
            "        Err.Clear",
            "    Next",
            "End Sub"),
            classes: [("Valued", ModuleWorkspace.ClassModule("Valued",
                "Public Property Get Value() As Long", "Attribute Value.VB_UserMemId = 0", "    Debug.Print \"read\"", "    Value = 7", "End Property"))],
            expected: "| 1.5 0 ; 1/2/2003 0 ; True 0 ; 0 ; read ; 7 0 ; ? 13 ; 5 0 ; ? 91 ; 0 ; ? 9 |");

    // the text of an element or of a Variant variable, compared with a String and with another such text, under the comparison mode of the module
    // (MS-VBAL §5.6.9.5): no condition is the interpreter's.
    [TestMethod]
    [DataRow("Option Compare Binary", "| nl,enl,enl,ngl,nl, ; nl,enl,enl,ngl,nl, |", DisplayName = "Option Compare Binary")]
    [DataRow("Option Compare Text", "| nl,enl,enl,gl,nl, ; nl,enl,enl,gl,nl, |", DisplayName = "Option Compare Text")]
    public async Task TheTextOfAVariant_IsComparedWithAString_InCompiledCode(string comparison, string expected)
    {
        var program = Program(
            comparison,
            "Public Sub Main()",
            "    Dim V(1 To 5) As Variant, I As Long, T As String",
            "    V(1) = 10",
            "    V(2) = \"\"",
            "    V(4) = \"B\"",
            "    V(5) = 9",
            "    Debug.Print OfElements(V)",
            "    For I = 1 To 5",
            "        T = T & OfAVariable(V(I))",
            "    Next",
            "    Debug.Print T",
            "End Sub",
            "Private Function OfElements(ByRef V() As Variant) As String",
            "    Dim I As Long, S As String",
            "    For I = 1 To 5",
            "        If V(I) & \"\" = \"\" Then S = S & \"e\"",
            "        If V(I) & \"\" <> \"b\" Then S = S & \"n\"",
            "        If \"9\" < V(I) & \"\" Then S = S & \"g\"",
            "        If (V(I) & \"x\") < V(I) & \"y\" Then S = S & \"l\"",
            "        S = S & \",\"",
            "    Next",
            "    OfElements = S",
            "End Function",
            "Private Function OfAVariable(ByVal W As Variant) As String",
            "    Dim S As String",
            "    If W & \"\" = \"\" Then S = S & \"e\"",
            "    If W & \"\" <> \"b\" Then S = S & \"n\"",
            "    If \"9\" < W & \"\" Then S = S & \"g\"",
            "    If (W & \"x\") < W & \"y\" Then S = S & \"l\"",
            "    OfAVariable = S & \",\"",
            "End Function");
        foreach (var procedure in new[] { "OfElements", "OfAVariable" })
        {
            AssertNotStepped(await AssertAlikeAsync(program, procedure, recoveries: 0, expected: expected));
        }
    }

    // the same comparison as the condition of a loop, assigned to a Boolean, and as an operand of Not and of And.
    [TestMethod]
    public async Task TheTextOfAVariantCompared_IsAnOperandAndAValue_InCompiledCode()
        => AssertNotStepped(await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Dim V(1 To 5) As Variant",
            "    V(1) = 7",
            "    V(2) = \"a\"",
            "    V(4) = 7",
            "    V(5) = \"stop\"",
            "    Debug.Print Counted(V)",
            "End Sub",
            "Private Function Counted(ByRef V() As Variant) As Long",
            "    Dim I As Long, N As Long, B As Boolean",
            "    I = 1",
            "    Do While V(I) & \"\" <> \"stop\"",
            "        B = V(I) & \"\" = \"\"",
            "        If B Then N = N + 1",
            "        If Not V(I) & \"\" = \"7\" Then N = N + 10",
            "        If I > 1 And V(I) & \"\" = \"7\" Then N = N + 100",
            "        I = I + 1",
            "    Loop",
            "    Counted = N",
            "End Function"), "Counted", recoveries: 0, expected: "| 121 |"));

    // Null joined to Null is Null (MS-VBAL §5.6.9.4), which no comparison is true of. A number is compared with the text as a number when it is no Variant, and
    // ranked below it when it is one (RD-VBAL §5.6.9.5): "5.0" is 5, and the text of a Variant 5 is not equal to a Variant 5.
    [TestMethod]
    public async Task ANullAndANumber_AreNotComparedAsText()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Dim V(1 To 4) As Variant",
            "    V(1) = Null",
            "    V(2) = #1/2/2003#",
            "    V(3) = \"5.0\"",
            "    V(4) = 5",
            "    Debug.Print Compared(V, Null, 5)",
            "End Sub",
            "Private Function Compared(ByRef V() As Variant, ByVal Z As Variant, ByVal F As Variant) As String",
            "    Dim I As Long, S As String",
            "    For I = 1 To 4",
            "        S = S & \"<\"",
            "        If V(I) & Z = \"\" Then S = S & \"a\"",
            "        If V(I) & Z <> \"\" Then S = S & \"b\"",
            "        If V(I) & \"\" = \"1/2/2003\" Then S = S & \"c\"",
            "        If V(I) & \"\" = 5 Then S = S & \"d\"",
            "        If V(I) & \"\" = F Then S = S & \"e\"",
            "        S = S & \">\"",
            "    Next",
            "    Compared = S",
            "End Function"), expected: "| <><bc><bd><bd> |");

    // a condition that compares the text of a Date gives the interpreter that one test: the activation, with no error handler, is not handed over for good.
    [TestMethod]
    [DataRow("Replace(V(I) & \"\", \"1\", \"\") = \"\"", "| 4 |", DisplayName = "given to a function")]
    [DataRow("V(I) & \"\" = \"1\"", "| 3 |", DisplayName = "compared as it is")]
    public async Task AConditionThatReadsTheTextOfADate_LeavesTheActivationCompiled(string condition, string expected)
    {
        var compiled = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Dim V(1 To 3) As Variant",
            "    V(1) = 11",
            "    V(2) = #1/2/2003#",
            "    V(3) = \"1\"",
            "    Debug.Print Blanks(V)",
            "End Sub",
            "Private Function Blanks(ByRef V() As Variant) As Long",
            "    Dim I As Long",
            "    For I = 1 To 3",
            $"        If {condition} Then Blanks = Blanks + I",
            "    Next",
            "End Function"), expected: expected);
        var body = compiled["Blanks"].Body;
        Assert.IsNotNull(body, "Blanks is compiled");
        AssertNotStepped(compiled["Blanks"]);
        if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.AreEqual(0, body.WalkBacks, "Blanks' walk-backs");
        }
    }

    // a function of the workspace called left of an element is called once, whatever the element holds: joined to it in one String expression, and given
    // with its text to a call statement, which stays a support call.
    [TestMethod]
    public async Task ACallLeftOfAnElement_IsMadeOnce()
    {
        var compiled = await AssertAlikeAsync(Program(
            "Private Calls As Long",
            "Public Sub Main()",
            "    Dim V(1 To 3) As Variant",
            "    V(1) = #1/2/2003#",
            "    V(2) = True",
            "    V(3) = \"x\"",
            "    Joined V",
            "    Debug.Print \"calls \" & Calls",
            "    Given V",
            "    Debug.Print \"calls \" & Calls",
            "End Sub",
            "Private Function Counted(ByVal N As Long) As Long",
            "    Calls = Calls + 1",
            "    Counted = N * 10",
            "End Function",
            "Private Sub Joined(ByRef V() As Variant)",
            "    Dim I As Long, T As String",
            "    For I = 1 To 3",
            "        T = Counted(I) & \":\" & V(I)",
            "        Debug.Print T",
            "    Next",
            "End Sub",
            "Private Sub Given(ByRef V() As Variant)",
            "    Dim I As Long",
            "    For I = 1 To 3",
            "        Take Counted(I), V(I) & \"\"",
            "    Next",
            "End Sub",
            "Private Sub Take(ByVal N As Long, ByVal S As String)",
            "    Debug.Print N & \"=\" & S",
            "End Sub"), expected: "| 10:1/2/2003 ; 20:True ; 30:x ; calls 3 ; 10=1/2/2003 ; 20=True ; 30=x ; calls 6 |");
        Assert.IsNotNull(compiled["Joined"].Body, "Joined is compiled");
        Assert.IsNotNull(compiled["Given"].Body, "Given is compiled");
        AssertNotStepped(compiled["Given"]);
    }

    private static void AssertNotStepped(CompilationResult result)
        => Assert.IsEmpty(result.Stepped, $"stepped: {string.Join("; ", result.Stepped.Select(reason => $"{reason.Kind} {reason.Detail} {reason.Location}"))}");
}
