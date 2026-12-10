using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// The type of <c>Len</c> and <c>LenB</c> of a record (<strong>MS-VBAL §6.1.2.11.1.22</strong>): an <c>Integer</c> when the size fits one, a
/// <c>Long</c> past 32767, never an Overflow (observed in Excel, 64-bit); <c>Len</c> of a <c>String</c> is a <c>Long</c>.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 6.1.2.11.1.22 Len / LenB")]
public sealed class LenOfRecordTypeTests
{
    // TSmall: Integer 2 + Long 4 + Double 8 unpadded; padded, the Long aligns to 4 and the Double to 8: 2 + 2 + 4 + 8 = 16.
    private const int SmallLen = 2 + 4 + 8;
    private const int SmallLenB = 2 + 2 + 4 + 8;

    // TBig: String * 10000 is 10000 bytes for Len, 20000 for LenB; 3001 Doubles are 8 each.
    private const int BigLen = 10000 + 3001 * 8;
    private const int BigLenB = 2 * 10000 + 3001 * 8;

    private const string Program =
        "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\n" +
        "Private Type TSmall\r\n    a As Integer\r\n    b As Long\r\n    c As Double\r\nEnd Type\r\n" +
        "Private Type TBig\r\n    s As String * 10000\r\n    d(0 To 3000) As Double\r\nEnd Type\r\n" +
        "Public Sub Main()\r\n" +
        "    Dim r As TSmall, big As TBig, v As Variant\r\n" +
        "    Debug.Print TypeName(Len(r)) & \"|\" & Len(r)\r\n" +
        "    Debug.Print TypeName(LenB(r)) & \"|\" & LenB(r)\r\n" +
        "    Debug.Print TypeName(Len(big)) & \"|\" & Len(big)\r\n" +
        "    Debug.Print TypeName(LenB(big)) & \"|\" & LenB(big)\r\n" +
        "    Debug.Print TypeName(Len(big) + 0) & \"|\" & (Len(big) + 0)\r\n" +
        "    Debug.Print TypeName(Len(\"abc\"))\r\n" +
        "    v = Len(r)\r\n" +
        "    Debug.Print TypeName(v)\r\n" +
        "End Sub\r\n";

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task LenAndLenBOfARecord_AreAnIntegerWhenTheSizeFits_AndALongPast32767(VBExecutionEngine engine)
    {
        var output = await RunAsync([], Program, engine);

        string[] expected =
        [
            $"Integer|{SmallLen}", $"Integer|{SmallLenB}", $"Long|{BigLen}", $"Long|{BigLenB}", $"Long|{BigLen}", "Long", "Integer",
        ];
        CollectionAssert.AreEqual(expected, output.Select(line => line.Trim()).ToArray(), engine.ToString());
    }
}
