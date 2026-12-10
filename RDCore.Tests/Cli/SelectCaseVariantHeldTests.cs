using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// RD-VBAL §5.4.2.10, MS-VBAL §5.4.2.10 and §5.6.9.5: an element of an array a <c>Variant</c> holds is read as a <c>Variant</c> (the expression's declared
/// type is the Variant's), so a <c>Select Case</c> over it compares each <c>Case</c> with it as a Variant compares, the value of the clause as it is. Only a
/// selector declared as an intrinsic type converts the value of a clause to it.
/// <c>Case Is &lt; 5.4</c> and the six selectors of the last test are observed in Excel and VB6; the other rows follow from the same comparison.
/// Each row runs on both engines.
/// </summary>
[TestClass]
public sealed class SelectCaseVariantHeldTests
{
    private static async Task<string> Run(string declarations, string body, VBExecutionEngine engine)
    {
        var program = "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\n" + declarations
            + "Private Sub P(ByVal v As Variant)\r\nDebug.Print CStr(v)\r\nEnd Sub\r\nPublic Sub Main()\r\nOn Error Resume Next\r\n"
            + string.Join("\r\n", body.Split(" ;; ")) + "\r\nEnd Sub\r\n";
        return string.Join("/", await RunAsync([], program, null!, engine));
    }

    private static async Task AssertBothAsync(string body, string expected, string declarations = "")
    {
        CompiledExecutionTests.RequirePayloads();
        Assert.AreEqual(expected, await Run(declarations, body, VBExecutionEngine.Interpreter), "interpreter");
        Assert.AreEqual(expected, await Run(declarations, body, VBExecutionEngine.Compiled), "compiled");
    }

    private const string Held = "Dim a(1) As Integer, va ;; a(0) = 5 ;; va = a ;; ";

    [TestMethod]
    [DataRow("Select Case va(0) ;; Case Is < 5.4: P \"case\" ;; Case Else: P \"else\" ;; End Select", "case", DisplayName = "Case Is < 5.4")]
    [DataRow("Select Case va(0) ;; Case 5 To 5.4: P \"case\" ;; Case Else: P \"else\" ;; End Select", "case", DisplayName = "Case 5 To 5.4")]
    [DataRow("Select Case va(0) ;; Case 5.0: P \"case\" ;; Case Else: P \"else\" ;; End Select", "case", DisplayName = "Case 5.0")]
    [DataRow("Select Case va(0) ;; Case 5.4: P \"case\" ;; Case Else: P \"else\" ;; End Select", "else", DisplayName = "Case 5.4 is not 5")]
    public async Task AnElementOfAnArrayAVariantHolds_IsComparedAsAVariant(string select, string expected)
        => await AssertBothAsync(Held + select, expected);

    // a declared Integer converts the value of the clause to Integer: 5.4 is 5, and 5 < 5 is False (RD-VBAL §5.4.2.10).
    [TestMethod]
    public async Task ADeclaredIntegerSelector_ConvertsTheValueOfTheClause()
        => await AssertBothAsync("Dim i As Integer: i = 5 ;; Select Case i ;; Case Is < 5.4: P \"case\" ;; Case Else: P \"else\" ;; End Select", "else");

    // six selectors: a String selector compares as text, a Variant holding a String compares as numbers with a number.
    [TestMethod]
    public async Task SixSelectors_AreComparedByTheirDeclaredType()
        => await AssertBothAsync(string.Join(" ;; ",
            "Select Case Chr$(57) ;; Case Is > 10: P \"Case\" ;; Case Else: P \"Else\" ;; End Select",
            "Select Case Mid$(\"9\", 1) ;; Case Is > 10: P \"Case\" ;; Case Else: P \"Else\" ;; End Select",
            "Select Case Mid(\"9\", 1) ;; Case Is > 10: P \"Case\" ;; Case Else: P \"Else\" ;; End Select",
            "Select Case Format$(9) ;; Case Is > 10: P \"Case\" ;; Case Else: P \"Else\" ;; End Select",
            "Select Case Str$(19) ;; Case Is > 10: P \"Case\" ;; Case Else: P \"Else\" ;; End Select",
            "Select Case Str(19) ;; Case Is > 10: P \"Case\" ;; Case Else: P \"Else\" ;; End Select"),
            "Case/Case/Else/Case/Else/Case");
}
