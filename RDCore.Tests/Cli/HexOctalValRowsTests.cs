using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A hex or octal string converted by <c>CDbl</c>, <c>CLng</c>, <c>CLngLng</c> and read by <c>Val</c>, as MS-VBA reads it (rows H14-H18 of
/// rdc-claude/data/vba-probe-hex-string-widths.md, Excel 64-bit): the width is the count of significant digits, and <c>Val</c> reads no 16-digit hex.
/// </summary>
[TestClass]
public sealed class HexOctalValRowsTests
{
    [TestMethod]
    [DataRow("H14", "CDbl(\"&H0FFFFFFFF\")", "Double|-1")]
    [DataRow("H15", "CLng(\"&O37777777777\")", "Long|-1")]
    [DataRow("H16", "CLngLng(\"&O777777777777777777777\")", "LongLong|9223372036854775807")]
    [DataRow("H17", "Val(\"&H8000000000000000\")", "Double|0")]
    [DataRow("H18", "Val(\"&HFFFFFFFF\")", "Double|-1")]
    public async Task AHexOrOctalString_IsReadAsMSVBAReadsIt(string row, string expression, string expected)
    {
        var program = StandardModule("Program", "Option Explicit", "Public Sub Main()",
            $"    Dim v As Variant: v = {expression}", "    Debug.Print TypeName(v) & \"|\" & CStr(v)", "End Sub");
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            Assert.AreEqual(expected, (await RunAsync([], program, engine)).Single(), $"{row}, {engine}");
        }
    }
}
