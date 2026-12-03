using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A <c>Byte</c> compared with a <c>Boolean</c> is compared as <c>Byte</c>s, <c>True</c> being 255 as <strong>MS-VBAL §5.5.1.2.2</strong> let-coerces it to
/// a Byte, where <strong>MS-VBAL §5.6.9.5</strong>'s table makes the effective type an Integer and <c>True</c> -1. Observed in Excel (oracle small-values
/// S02, S02b) and vb6.exe (parity-029 small-misc, <c>CByte(1) &gt; True</c> is False).
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.6.9.5 Relational Operators")]
public sealed class ByteComparedWithBooleanTests
{
    private static Task<string[]> RunAsync(params string[] body)
        => ModuleWorkspace.RunAsync([],
            "Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\nOn Error Resume Next\r\n"
            + $"{string.Join("\r\n", body)}\r\nDebug.Print Err.Number\r\nEnd Sub\r\n");

    [TestMethod]
    [DataRow("CByte(1) > True", "False")]
    [DataRow("CByte(0) > True", "False")]
    [DataRow("CByte(255) > True", "False")]
    [DataRow("CByte(1) > False", "True")]
    [DataRow("CByte(1) = True", "False")]
    [DataRow("CByte(255) = True", "True")]
    [DataRow("True < CByte(1)", "False")]
    [DataRow("CByte(1) < True", "True")]
    [DataRow("CByte(0) = False", "True")]
    [DataRow("CByte(1) <> True", "True")]
    public async Task AByteAndABoolean_AreComparedAsBytes(string expression, string expected)
        => CollectionAssert.AreEqual(new[] { expected, "0" }, await RunAsync($"Debug.Print {expression}"));

    // the other integral types keep the specification's table: an Integer or a Long compares with True as -1 (Excel: oracle small-values S02, S02b).
    [TestMethod]
    [DataRow("CInt(1) > True", "True")]
    [DataRow("CLng(1) > True", "True")]
    [DataRow("CByte(0) > CInt(-1)", "True")]
    public async Task AnIntegerAndABoolean_AreComparedAsIntegers(string expression, string expected)
        => CollectionAssert.AreEqual(new[] { expected, "0" }, await RunAsync($"Debug.Print {expression}"));

    [TestMethod]
    public async Task ADeclaredByteAndABoolean_AreComparedAsBytes()
        => CollectionAssert.AreEqual(new[] { "False", "True", "0" },
            await RunAsync("Dim b As Byte: b = 1", "Dim t As Boolean: t = True", "Debug.Print b > t", "Debug.Print b < t"));
}
