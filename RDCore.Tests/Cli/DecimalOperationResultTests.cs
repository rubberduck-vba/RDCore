using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Cli;

/// <summary>
/// <c>+ - * /</c> with a <c>Decimal</c> operand (<strong>MS-VBAL §5.6.9.3</strong>), as MS-VBA has them: the result is a <c>Decimal</c> whatever is on the
/// other side, a <c>Date</c> included (observed in Excel; RD-VBAL 5.6.9.3). <c>CDec(1.5)</c> is <c>d</c> in each program.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.6.9.3 Arithmetic Operators")]
public sealed class DecimalOperationResultTests
{
    // each statement prints the type and the value of its result, or the number of the error it raises.
    private static string Program(string[] expressions)
        => ModuleWorkspace.StandardModule("Program",
        [
            "Option Explicit",
            "Public Sub Main()",
            "    Dim d As Variant, e As Variant, v As Variant",
            "    d = CDec(\"1.5\") : e = CDec(1)",
            "    On Error Resume Next",
            .. expressions.Select(x => $"    v = Empty : Err.Clear : v = {x} : Show v, Err.Number"),
            "End Sub",
            "Private Sub Show(ByVal v As Variant, ByVal n As Long)",
            "    If n <> 0 Then",
            "        Debug.Print \"err \" & n",
            "    ElseIf IsNull(v) Then",
            "        Debug.Print \"Null\"",
            "    Else",
            "        Debug.Print TypeName(v) & \" \" & CStr(v)",
            "    End If",
            "End Sub",
        ]);

    private static async Task AssertResults(params (string Expression, string Expected)[] rows)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var output = await ModuleWorkspace.RunAsync([], Program([.. rows.Select(row => row.Expression)]), engine);

            CollectionAssert.AreEqual(
                rows.Select(row => $"{row.Expression} => {row.Expected}").ToArray(),
                rows.Select((row, at) => $"{row.Expression} => {(at < output.Length ? output[at] : "nothing")}").ToArray(), engine.ToString());
        }
    }

    [TestMethod]
    public Task ADivision_WithADecimalOnEitherSide_IsADecimal()
        => AssertResults(
            ("CDec(\"7.5\") / 2#", "Decimal 3.75"),
            ("CDec(\"7.5\") / \"2\"", "Decimal 3.75"),
            ("CDec(\"7.5\") / CCur(2)", "Decimal 3.75"),
            ("CDec(\"7.5\") / CDate(2)", "Decimal 3.75"),
            ("2# / CDec(\"7.5\")", "Decimal 0.2666666666666666666666666667"),
            ("CCur(2) / CDec(\"7.5\")", "Decimal 0.2666666666666666666666666667"),
            ("CDec(\"7.5\") / CSng(2)", "Decimal 3.75"),
            ("CDec(1) / 2# / 3", "Decimal 0.1666666666666666666666666667"),
            ("e / True", "Decimal -1"),
            ("e / \"0.5\"", "Decimal 2"),
            ("Empty / e", "Decimal 0"),
            ("e / 3#", "Decimal 0.3333333333333333333333333333"),
            ("1# / CDec(3)", "Decimal 0.3333333333333333333333333333"),
            ("CDate(3) / CDec(2)", "Decimal 1.5"));

    [TestMethod]
    public Task ADivision_WithADecimal_RaisesTheErrorsOfADecimal()
        => AssertResults(
            ("e / 1E+300", "err 6"),
            ("e / 1E-30", "err 11"),
            ("1E+300 / e", "err 6"),
            ("e / 0#", "err 11"),
            ("0# / CDec(0)", "err 11"),
            ("e / \"abc\"", "err 13"),
            ("e / Null", "Null"),
            ("e / Empty", "err 11"));

    [TestMethod]
    public Task ASumADifferenceAndAProduct_WithADecimal_AreDecimals_WithADateToo()
        => AssertResults(
            ("CDate(2) * d", "Decimal 3"),
            ("d * CDate(2)", "Decimal 3"),
            ("CDate(2) + d", "Decimal 3.5"),
            ("d + CDate(2)", "Decimal 3.5"),
            ("CDate(2) - d", "Decimal 0.5"),
            ("d - CDate(2)", "Decimal -0.5"),
            ("CCur(2) * d", "Decimal 3"),
            ("d * CCur(2)", "Decimal 3"),
            ("e + 0.5", "Decimal 1.5"),
            ("e * 0.1", "Decimal 0.1"),
            ("e - CCur(0.5)", "Decimal 0.5"),
            ("e * 1E+300", "err 6"),
            ("e + 1E+300", "err 6"));

    // no Double on the way: the digits a Double cannot hold are kept.
    [TestMethod]
    public Task ADateWithADecimal_KeepsTheDigitsOfTheDecimal()
        => AssertResults(
            ("CDate(2) * CDec(\"1.0000000000000000000001\")", "Decimal 2.0000000000000000000002"),
            ("CDate(2) + CDec(\"1.0000000000000000000001\")", "Decimal 3.0000000000000000000001"),
            ("CDec(\"1.0000000000000000000001\") - CDate(2)", "Decimal -0.9999999999999999999999"),
            ("CDate(1) / CDec(\"0.3\")", "Decimal 3.3333333333333333333333333333"));
}
