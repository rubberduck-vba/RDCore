using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §5.3.1.11</strong> A <c>ParamArray</c> written as an argument of a late-bound call is VBC09305, Invalid ParamArray use. The refused
/// statements, <c>o.Fill (p)</c> and the element are what MS-VBA reported in Excel (64-bit, build 16.0.20625).
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.3.1.11 Argument Lists")]
public sealed class LateBoundParamArrayUseTests
{
    private static readonly IReadOnlyList<(string Name, string Source)> Classes =
        [("Taker", ClassModule("Taker",
            "Public Sub Take(ByRef a As Variant)", "End Sub",
            "Public Sub TakeVal(ByVal a As Variant)", "End Sub",
            "Public Function Fn(ByRef a As Variant) As Variant", "End Function",
            "Public Property Let Item(ByRef key As Variant, ByVal value As Variant)", "End Property",
            "Public Function Thing() As Object", "End Function"))];

    private static Task<string[]> ErrorsOf(string statement)
        => LoadErrorsAsync(Classes,
            "Attribute VB_Name = \"Program\"\r\n"
            + "Public Sub Main(ParamArray p() As Variant)\r\n    Dim o As Object, w As Variant, t As Taker, x As Variant, v As Variant\r\n"
            + "    Set o = New Taker\r\n    Set w = New Taker\r\n    Set t = New Taker\r\n"
            + $"    {statement}\r\nEnd Sub\r\n");

    [TestMethod]
    [DataRow("o.Take p")]
    [DataRow("w.Take p", DisplayName = "a Variant receiver")]
    [DataRow("Call o.Take(p)")]
    [DataRow("x = o.Fn(p)")]
    [DataRow("o.Take a:=p")]
    [DataRow("With o: .Take p: End With")]
    [DataRow("t.Thing.Take p", DisplayName = "a chain")]
    [DataRow("o.Two \"k\", p", DisplayName = "beside another argument")]
    [DataRow("If o.Fn(p) + 1 > 1 Then v = 1", DisplayName = "inside an expression")]
    [DataRow("o.Item(p) = 1", DisplayName = "an assigned property")]
    public async Task AParamArray_GivenToALateBoundCall_IsInvalidParamArrayUse(string statement)
        => StringAssert.StartsWith(Assert.ContainsSingle(await ErrorsOf(statement)), RDCore.Runtime.LanguageCore.Exceptions.VBCompileError_InvalidParamArrayUse);

    [TestMethod]
    [DataRow("o.Take (p)", DisplayName = "in parentheses: a copy")]
    [DataRow("o.Take p(0)")]
    [DataRow("x = o.Fn(p(0))")]
    [DataRow("v = p: o.Take v", DisplayName = "a copy in a Variant")]
    [DataRow("x = UBound(p)")]
    [DataRow("o.Take UBound(p)")]
    [DataRow("t.Take p(0)")]
    [DataRow("t.TakeVal p", DisplayName = "early bound, ByVal")]
    public async Task AParamArray_UsedAnyOtherWay_Compiles(string statement)
        => Assert.IsEmpty(await ErrorsOf(statement));
}
