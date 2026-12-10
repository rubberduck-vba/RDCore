using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A hex or octal string converted by <c>CDbl</c>, <c>CLng</c>, <c>CLngLng</c> and read by <c>Val</c>, as MS-VBA reads it (observed in Excel, 64-bit):
/// the width is the count of significant digits, and <c>Val</c> reads no 16-digit hex.
/// </summary>
[TestClass]
public sealed class HexOctalStringTests
{
    [TestMethod]
    [DataRow("CDbl(\"&H0FFFFFFFF\")", "Double|-1")]
    [DataRow("CLng(\"&O37777777777\")", "Long|-1")]
    [DataRow("CLngLng(\"&O777777777777777777777\")", "LongLong|9223372036854775807")]
    [DataRow("Val(\"&H8000000000000000\")", "Double|0")]
    [DataRow("Val(\"&HFFFFFFFF\")", "Double|-1")]
    public async Task AHexOrOctalString_IsReadAsMSVBAReadsIt(string expression, string expected)
    {
        var program = StandardModule("Program", "Option Explicit", "Public Sub Main()",
            $"    Dim v As Variant: v = {expression}", "    Debug.Print TypeName(v) & \"|\" & CStr(v)", "End Sub");
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            Assert.AreEqual(expected, (await RunAsync([], program, engine)).Single(), $"{expression}, {engine}");
        }
    }
}
