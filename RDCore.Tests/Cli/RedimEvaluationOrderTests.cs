using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Cli;

/// <summary>
/// The order a <c>ReDim</c> evaluates its parts in (MS-VBAL §5.4.3.3, which gives none): every bound first, then the subscripts of the target, as
/// <strong>MS-VBA</strong> does it (observed in Excel, 16.0.20625). <c>F</c> and <c>Bad</c> write their tag to <c>S</c>, which shows the order;
/// <c>Note</c> adds it and the error of the statement to <c>R</c>. Each program runs in the interpreter and in compiled code.
/// </summary>
[TestClass]
public sealed class RedimEvaluationOrderTests
{
    private static readonly string[] Declarations =
    [
        "Private Type TKid", "    Vals() As Long", "End Type",
        "Private Type TRow", "    Kids(1 To 3) As TKid", "    Vals() As Long", "End Type",
        "Private Recs(1 To 3) As TRow",
        "Private Grid(1 To 2, 1 To 2) As TRow",
        "Private Rows() As TRow",
        "Private Arr() As Long",
        "Private S As String",
        "Private R As String",
        "Private Function F(ByVal n As Long, ByVal k As String) As Long", "    S = S & k", "    F = n", "End Function",
        "Private Function Bad(ByVal n As Long, ByVal k As String) As Long", "    S = S & k", "    Err.Raise n", "End Function",
        "Private Function Grow() As Long", "    S = S & \"g\"", "    ReDim Arr(1 To 4)", "    Arr(1) = 40", "    Grow = 5", "End Function",
        "Private Function GrowRows() As Long", "    ReDim Rows(1 To 5)", "    GrowRows = 3", "End Function",
        "Private Function Outcome() As String",
        "    If Err.Number = 0 Then Outcome = \"ok\" Else Outcome = \"err \" & Err.Number",
        "    Err.Clear",
        "End Function",
        "Private Sub Note(ByVal k As String)", "    R = R & k & \" \" & S & \" \" & Outcome() & \"; \"", "    S = \"\"", "End Sub",
        "Private Sub Held(ByRef x As Long)", "    On Error Resume Next", "    ReDim Arr(1 To F(9, \"b\"))", "    Note \"locked\"", "End Sub",
    ];

    [TestMethod]
    [TestCategory("MS-VBAL 5.4.3.3 ReDim Statement")]
    [DataRow("ReDim Recs(F(1, \"a\")).Kids(F(2, \"b\")).Vals(F(1, \"c\") To F(2, \"d\")) ;; R = \"order \" & S & \" UBound \" & UBound(Recs(1).Kids(2).Vals)",
        "order cdba UBound 2", DisplayName = "two index lists")]
    [DataRow("ReDim Recs(F(1, \"t\")).Vals(F(1, \"a\") To F(3, \"b\"), F(1, \"c\") To F(2, \"d\")) ;; R = \"order \" & S",
        "order abcdt", DisplayName = "two dimensions")]
    [DataRow("ReDim Recs(2).Vals(1 To 2): Recs(2).Vals(1) = 7 ;; ReDim Preserve Recs(F(2, \"a\")).Vals(F(1, \"b\") To F(3, \"c\")): Note \"preserve\"",
        "preserve bca ok;", DisplayName = "Preserve")]
    [DataRow("ReDim Recs(F(1, \"a\")).Vals(F(2, \"b\")), Recs(F(2, \"c\")).Vals(F(2, \"d\")): Note \"list\"",
        "list badc ok;", DisplayName = "two arrays in one statement")]
    [DataRow("With Recs(F(3, \"w\")) ;; ReDim .Kids(F(1, \"a\")).Vals(F(1, \"b\") To F(2, \"c\")) ;; End With ;; Note \"with\"",
        "with wbca ok;", DisplayName = "in a With block")]
    [DataRow("ReDim Grid(F(1, \"a\"), F(2, \"b\")).Vals(F(1, \"c\")): Note \"two subscripts\"",
        "two subscripts cab ok;", DisplayName = "two subscripts in one list")]
    [DataRow("ReDim Recs(Bad(11, \"a\")).Vals(Bad(13, \"b\")): Note \"both raise\"",
        "both raise b err 13;", DisplayName = "a bound and a subscript that both raise")]
    [DataRow("ReDim Recs(F(9, \"a\")).Vals(Bad(13, \"b\")): Note \"out of range and raises\"",
        "out of range and raises b err 13;", DisplayName = "a bound that raises, a subscript out of range")]
    [DataRow("ReDim Recs(F(9, \"a\")).Vals(F(1, \"b\")): Note \"out of range\"",
        "out of range ba err 9;", DisplayName = "a subscript out of range")]
    [DataRow("ReDim Arr(1 To 2): Arr(1) = 7 ;; ReDim Preserve Arr(1 To Grow()): R = R & \"top \" & UBound(Arr) & \" first \" & Arr(1) & \"; \": Note \"simple\"",
        "top 5 first 40; simple g ok;", DisplayName = "a bound that re-dimensions the array")]
    [DataRow("ReDim Arr(1 To 4) ;; Held Arr(1)",
        "locked b err 10;", DisplayName = "a locked array")]
    [DataRow("ReDim Rows(1 To 2) ;; ReDim Rows(1).Vals(1 To GrowRows()) ;; R = Outcome() & \" records \" & UBound(Rows) & \" top \" & UBound(Rows(1).Vals)",
        "ok records 5 top 3", DisplayName = "a bound that re-dimensions the array of the target")]
    public async Task TheBounds_AreEvaluated_BeforeTheTarget(string body, string expected)
    {
        var program = string.Join("\r\n",
        [
            "Attribute VB_Name = \"Program\"", "Option Explicit", .. Declarations,
            "Public Sub Main()", "    On Error Resume Next", .. body.Split(" ;; "), "    Debug.Print R", "End Sub", "",
        ]);

        CompiledExecutionTests.RequirePayloads();
        Assert.AreEqual(expected, string.Join("|", await ModuleWorkspace.RunAsync([], program, VBExecutionEngine.Interpreter)), "interpreter");
        Assert.AreEqual(expected, string.Join("|", await ModuleWorkspace.RunAsync([], program, VBExecutionEngine.Compiled)), "compiled");
    }
}
