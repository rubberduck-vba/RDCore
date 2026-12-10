using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §5.4.2.20</strong> (With), <strong>MS-VBAL §5.3.1.11</strong>: a <c>ByRef</c> record parameter is the caller's record,
/// so a <c>With</c> block over it writes and reads the array of records in a field of the caller's record, an element at a time,
/// and the callee sees what another callee wrote.
/// </summary>
[TestClass]
public sealed class WithByRefRecordArrayFieldTests
{
    private const string Types =
        "Private Type ArrayLong4\r\n    Item(0 To 3) As Long\r\nEnd Type\r\n"
        + "Private Type ArrayByte16\r\n    Item(0 To 15) As Byte\r\nEnd Type\r\n"
        + "Private Type ShoupTable\r\n    Item(0 To 15) As ArrayLong4\r\nEnd Type\r\n"
        + "Private Type Ctx\r\n    KeyTable As ShoupTable\r\n    HashArray As ArrayByte16\r\nEnd Type\r\n";

    // a GHASH table, as an AES-GCM module keeps one: Fill writes the table through With, Upd flips a byte through With, Mult reads both
    private const string Nested = Types
        + "Private Sub Fill(u As ShoupTable)\r\n    Dim lIdx As Long, uTemp As ArrayLong4\r\n    With u\r\n        .Item(1).Item(0) = 5\r\n"
        + "        For lIdx = 2 To UBound(.Item)\r\n            uTemp = .Item(lIdx - 1)\r\n            uTemp.Item(0) = uTemp.Item(0) + 1\r\n"
        + "            .Item(lIdx) = uTemp\r\n        Next\r\n    End With\r\nEnd Sub\r\n"
        + "Private Sub Mult(u As ShoupTable, a As ArrayByte16)\r\n    Dim n As Long\r\n    n = a.Item(15) And &HF\r\n"
        + "    Debug.Print n; u.Item(n).Item(0)\r\nEnd Sub\r\n"
        + "Private Sub Upd(u As ShoupTable, a As ArrayByte16)\r\n    With a\r\n        .Item(15) = .Item(15) Xor 255\r\n        Mult u, a\r\n"
        + "    End With\r\nEnd Sub\r\n"
        + "Public Sub Main()\r\n    Dim c As Ctx\r\n    Fill c.KeyTable\r\n    Upd c.KeyTable, c.HashArray\r\nEnd Sub\r\n";

    private static string Module(string body) => "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\n" + body;

    private static async Task<string> RunAsync(string source, VBExecutionEngine engine)
        => string.Join("|", await ModuleWorkspace.RunAsync([], Module(source), engine));


    // a record whose first field is a record that holds an array of records that hold arrays (ShoupTable): where that field starts in Ctx is where the
    // record does, and it is as wide as its 16 elements are, which puts HashArray after it and not on it.
    private const string Small = Types
        + "Private Type TA\r\n    Item(0 To 15) As Long\r\nEnd Type\r\nPrivate Type CA\r\n    K As TA\r\n    H As ArrayByte16\r\nEnd Type\r\n"
        + "Private Type TB\r\n    Item(0 To 1) As ArrayLong4\r\nEnd Type\r\nPrivate Type CB\r\n    K As TB\r\nEnd Type\r\n"
        + "Private Type CC\r\n    K As ShoupTable\r\nEnd Type\r\n"
        + "Private Sub W(u As ShoupTable)\r\n    With u\r\n        .Item(1).Item(0) = 5\r\n    End With\r\nEnd Sub\r\n"
        + "Private Sub N(u As ShoupTable)\r\n    u.Item(1).Item(0) = 5\r\nEnd Sub\r\n"
        + "Private Sub V(u As ShoupTable)\r\n    With u\r\n        Debug.Print .Item(1).Item(0)\r\n    End With\r\nEnd Sub\r\n"
        + "Private Sub X(u As ShoupTable)\r\n    With u\r\n        Debug.Print UBound(.Item)\r\n    End With\r\nEnd Sub\r\n"
        + "Private Sub YA(u As TA)\r\n    Debug.Print UBound(u.Item)\r\nEnd Sub\r\n"
        + "Private Sub YB(u As TB)\r\n    Debug.Print UBound(u.Item)\r\nEnd Sub\r\n"
        + "Private Sub Y(u As ShoupTable)\r\n    Debug.Print UBound(u.Item)\r\nEnd Sub\r\n";

    [TestMethod]
    [DataRow("Dim t As ShoupTable: Y t", "15", DisplayName = "a record variable (the control)")]
    [DataRow("Dim a As CA: YA a.K", "15", DisplayName = "a record field holding an array of Longs")]
    [DataRow("Dim b As CB: YB b.K", "1", DisplayName = "a record field holding 2 records that hold arrays")]
    [DataRow("Dim d As CC: Y d.K", "15", DisplayName = "the only field of a record, holding 16 records that hold arrays")]
    [DataRow("Y c.KeyTable", "15", DisplayName = "a field before another, holding records that hold arrays: the bounds")]
    [DataRow("N c.KeyTable: Debug.Print c.KeyTable.Item(1).Item(0)", "5", DisplayName = "an element written through the parameter")]
    [DataRow("W c.KeyTable: Debug.Print c.KeyTable.Item(1).Item(0)", "5", DisplayName = "an element written through With on the parameter")]
    [DataRow("c.KeyTable.Item(1).Item(0) = 7: V c.KeyTable", "7", DisplayName = "an element read through With on the parameter")]
    [DataRow("X c.KeyTable", "15", DisplayName = "the bounds through With on the parameter")]
    [DataRow("With c.KeyTable: .Item(1).Item(0) = 5: End With: Debug.Print c.KeyTable.Item(1).Item(0)", "5", DisplayName = "With on the field itself")]
    public async Task ARecordFieldHoldingRecordsThatHoldArrays_GivenByReference_IsTheCallersField(string body, string expected)
    {
        var program = Small + "Public Sub Main()\r\n    Dim c As Ctx\r\n    " + body + "\r\nEnd Sub\r\n";
        Assert.AreEqual(expected, await RunAsync(program, VBExecutionEngine.Interpreter), "interpreted");
        Assert.AreEqual(expected, await RunAsync(program, VBExecutionEngine.Compiled), "compiled");
    }

    // Fill writes element 1 as 5 and each next one as the one before plus 1, so element 15 is 19;
    // Upd flips the byte 0 to 255, and 255 And &HF is 15: Mult prints both.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task TheGhashModule_PrintsTheLastElementOfTheTable(VBExecutionEngine engine)
        => Assert.AreEqual("15  19", await RunAsync(Nested, engine));
}
