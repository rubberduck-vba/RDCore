using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §3.3.2</strong> the prefix and the digits of a hexadecimal or octal literal are read in either case, in code and in a directive.
/// </summary>
[TestClass]
[TestCategory("RD-VBAL §3.2.0 Literal Expressions")]
public sealed class RadixLiteralCaseTests
{
    private static string Module(params string[] lines)
        => $"Attribute VB_Name = \"Program\"\r\n{string.Join("\r\n", lines)}\r\n";

    [TestMethod]
    public async Task ARadixLiteral_IsANumber_InEitherCase()
    {
        var source = Module(
            "Public Sub Main()",
            "Debug.Print &hff & \" \" & &o17 & \" \" & &HfF & \" \" & &hFF& & \" \" & &O17",
            "Debug.Print &hffff & \" \" & &hffff& & \" \" & TypeName(&hff&)",
            "Dim x&, hff$",
            "hff = \"z\"",
            "x& = &h10",
            "Debug.Print x& & \" \" & hff",
            "End Sub");

        CollectionAssert.AreEqual(new[] { "255 15 255 255 15", "-1 65535 Long", "16 z" }, await RunAsync([], source));
    }

    [TestMethod]
    public async Task ARadixLiteral_IsANumberInADirective_InEitherCase()
    {
        var source = Module(
            "#Const Mask = &o17",
            "Public Sub Main()",
            "#If Mask = 15 And &hfF& = 255 Then",
            "Debug.Print \"yes\"",
            "#Else",
            "Debug.Print \"no\"",
            "#End If",
            "End Sub");

        CollectionAssert.AreEqual(new[] { "yes" }, await RunAsync([], source));
    }
}
