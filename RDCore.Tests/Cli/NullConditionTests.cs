using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A condition that has the data value Null is False and raises nothing (<strong>MS-VBAL 5.6.16.3</strong>, the boolean-expression every <c>If</c>,
/// <c>ElseIf</c> and loop condition is, <strong>MS-VBAL 5.4.2.8</strong>); vb6.exe takes the Else of <c>If Null Then</c> (parity-029 small-misc).
/// Each row runs in the interpreter and in compiled code, which agree.
/// </summary>
[TestClass]
public sealed class NullConditionTests
{
    private static async Task<string> Run(VBExecutionEngine engine, string body)
    {
        string[] lines =
        [
            "Attribute VB_Name = \"Program\"",
            "Option Explicit",
            "Public Sub Main()",
            "    Dim v As Variant, n As Long",
            "    " + string.Join("\r\n    ", body.Split(" ;; ")),
            "End Sub",
        ];
        return string.Join("/", await RunAsync([], string.Join("\r\n", lines) + "\r\n", engine));
    }

    private static async Task AssertBothAsync(string body, string printed)
    {
        Assert.AreEqual(printed, await Run(VBExecutionEngine.Interpreter, body), "interpreter");
        Assert.AreEqual(printed, await Run(VBExecutionEngine.Compiled, body), "compiled");
    }

    // MS-VBAL 5.4.2.8, 5.6.16.3; vb6.exe: parity-029 small-misc. The repro runs under On Error Resume Next and Err stays 0.
    [TestMethod]
    [DataRow("On Error Resume Next ;; If Null Then Debug.Print \"then\" Else Debug.Print \"else\" ;; Debug.Print Err.Number", "else/0",
        DisplayName = "an inline If of the Null literal")]
    [DataRow("If Null Then ;; Debug.Print \"then\" ;; Else ;; Debug.Print \"else\" ;; End If ;; Debug.Print Err.Number", "else/0",
        DisplayName = "an If block of the Null literal")]
    [DataRow("v = Null ;; If v Then ;; Debug.Print \"then\" ;; Else ;; Debug.Print \"else\" ;; End If ;; Debug.Print Err.Number", "else/0",
        DisplayName = "an If block of a Variant holding Null")]
    [DataRow("If False Then ;; Debug.Print \"then\" ;; ElseIf Null Then ;; Debug.Print \"elseif\" ;; Else ;; Debug.Print \"else\" ;; End If", "else",
        DisplayName = "an ElseIf of Null")]
    [DataRow("If Not Null Then ;; Debug.Print \"then\" ;; Else ;; Debug.Print \"else\" ;; End If", "else",
        DisplayName = "Not Null, which is Null")]
    [DataRow("If Null And True Then ;; Debug.Print \"then\" ;; Else ;; Debug.Print \"else\" ;; End If", "else",
        DisplayName = "Null And True, which is Null")]
    [DataRow("If Null Or True Then ;; Debug.Print \"then\" ;; Else ;; Debug.Print \"else\" ;; End If", "then",
        DisplayName = "Null Or True, which is True")]
    [DataRow("If Null And False Then ;; Debug.Print \"then\" ;; Else ;; Debug.Print \"else\" ;; End If", "else",
        DisplayName = "Null And False, which is False")]
    public async Task ANullCondition_OfAnIf_IsFalse(string body, string printed) => await AssertBothAsync(body, printed);

    // MS-VBAL 5.4.2.4 - 5.4.2.7: the conditions of the loops are boolean-expressions too.
    [TestMethod]
    [DataRow("While Null ;; n = n + 1 ;; Wend ;; Debug.Print n", "0", DisplayName = "While...Wend never runs")]
    [DataRow("Do While Null ;; n = n + 1 ;; Loop ;; Debug.Print n", "0", DisplayName = "Do While never runs")]
    [DataRow("Do Until Null ;; n = n + 1 ;; If n = 3 Then Exit Do ;; Loop ;; Debug.Print n", "3", DisplayName = "Do Until runs on, as its condition is False")]
    [DataRow("Do ;; n = n + 1 ;; Loop While Null ;; Debug.Print n", "1", DisplayName = "Loop While ends after the body")]
    [DataRow("Do ;; n = n + 1 ;; If n = 3 Then Exit Do ;; Loop Until Null ;; Debug.Print n", "3", DisplayName = "Loop Until runs on, as its condition is False")]
    [DataRow("v = Null ;; Do While v ;; n = n + 1 ;; Loop ;; Debug.Print n", "0", DisplayName = "Do While of a Variant holding Null")]
    public async Task ANullCondition_OfALoop_IsFalse(string body, string printed) => await AssertBothAsync(body, printed);

    // the conditions that were never Null are as they were: a number is True when it is not zero, Empty is False, and a String no number reads as is Type mismatch.
    [TestMethod]
    [DataRow("If True Then Debug.Print \"then\" Else Debug.Print \"else\"", "then", DisplayName = "True")]
    [DataRow("If False Then Debug.Print \"then\" Else Debug.Print \"else\"", "else", DisplayName = "False")]
    [DataRow("If 2 Then Debug.Print \"then\" Else Debug.Print \"else\"", "then", DisplayName = "a number that is not zero")]
    [DataRow("If v Then Debug.Print \"then\" Else Debug.Print \"else\"", "else", DisplayName = "Empty")]
    [DataRow("On Error Resume Next ;; If \"x\" Then n = 1 ;; Debug.Print Err.Number", "13", DisplayName = "a String that is no number")]
    public async Task AConditionThatIsNotNull_IsAsItWas(string body, string printed) => await AssertBothAsync(body, printed);
}
