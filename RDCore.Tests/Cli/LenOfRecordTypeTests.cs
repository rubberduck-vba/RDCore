using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// The type of <c>Len</c> of a record (<strong>MS-VBAL §6.1.2.11.1.22</strong>): an <c>Integer</c> in MS-VBA, 64-bit too (Excel), where
/// <c>Len</c> of a <c>String</c> is a <c>Long</c>.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 6.1.2.11.1.22 Len / LenB")]
public sealed class LenOfRecordTypeTests
{
    private const string Program =
        "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\n" +
        "Private Type TR\r\n    I As Integer\r\n    L As Long\r\n    D As Double\r\nEnd Type\r\n" +
        "Public Sub Main()\r\n" +
        "    Dim r As TR, v As Variant\r\n" +
        "    Debug.Print TypeName(Len(r)); \"|\"; Len(r); \"|\"; TypeName(Len(\"abc\")); \"|\"; TypeName(LenB(r)); \"|\"; LenB(r)\r\n" +
        "    v = Len(r)\r\n" +
        "    Debug.Print TypeName(v); \"|\"; v\r\n" +
        "End Sub\r\n";

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task LenOfARecord_IsAnInteger_AndLenOfAStringStaysALong(VBExecutionEngine engine)
    {
        var output = await RunAsync([], Program, engine);

        // 2 + 4 + 8 = 14 bytes, unpadded; LenB is the padded 16 (8-byte alignment of the Double). LenB's type is pinned as it is today.
        Assert.AreEqual("Integer| 14 |Long|Long| 16", output[0], engine.ToString());
        Assert.AreEqual("Integer| 14", output[1], engine.ToString());
    }
}
