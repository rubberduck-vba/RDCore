using RDCore.SDK.Runtime.Abstract.Execution;
using System.IO.Abstractions.TestingHelpers;

namespace RDCore.Tests.Runtime.Files;

/// <summary>
/// <strong>MS-VBAL §5.4.5.11</strong> where a <c>Put</c> writes after a <c>Get</c> past the end of the file, and what a <c>Get</c> or a <c>Seek</c> past
/// the end does to the file, as observed in Excel, against a fake file system. In the expected files, <c>.</c> is a zero byte.
/// </summary>
[TestCategory(TestCategories.Wide)]
[TestClass]
public sealed class PutAfterGetPastTheEndTests
{
    private const string Root = "/ws";
    private const string DataFile = Root + "/r.dat";
    private const string Random8 = "Open \"/ws/r.dat\" For Random As #1 Len = 8";
    private const string Binary = "Open \"/ws/r.dat\" For Binary As #1";

    // the error, Loc, Seek and EOF
    private const string State = "P Err.Number ;; P Loc(1) ;; P Seek(1) ;; P EOF(1)";

    // runs the body on a file of size a's, then closes it; P x prints x, and p and q are the Integers written as WX and YZ.
    private static (string Printed, string File) Run(int size, string open, string body)
    {
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>(), currentDirectory: Root);
        fileSystem.Directory.CreateDirectory(Root);
        fileSystem.AddFile(DataFile, new MockFileData(new string('a', size)));

        var output = new RuntimeOutputBuffer();
        var program = $"Dim g As Integer, p As Integer, q As Integer, l As Long ;; p = &H5857 ;; q = &H5A59 ;; {open} ;; {body} ;; Close #1";
        var lines = program.Split(" ;; ").Select(line => line.StartsWith("P ") ? "Debug.Print " + line[2..] : line).Prepend("On Error Resume Next");
        var (_, outcome) = RuntimeSourceHarness.Run(fileSystem, [], output, standardLibrary: true, [.. lines]);
        Assert.AreNotEqual(RDCore.Runtime.Execution.RuntimeExecutionOutcomeKind.Error, outcome.Kind, outcome.ErrorInfo?.Verbose);

        var file = string.Concat(fileSystem.File.ReadAllBytes(DataFile).Select(value => value == 0 ? '.' : (char)value));
        return (string.Concat(output.Lines.Select(line => line.Trim() + "|")), file);
    }

    private static string A(int count) => new('a', count);

    private static string Zeros(int count) => new('.', count);

    [TestMethod]
    public void APut_AfterAGetOfTheRecordAfterTheEnd_WritesThatRecord()
    {
        var (printed, file) = Run(13, "Open \"/ws/r.dat\" For Random As #1 Len = 64", $"Get #1, 2, g ;; {State} ;; g = 6 ;; Put #1, , g ;; {State}");

        Assert.AreEqual("0|2|3|True|0|3|4|True|", printed);
        Assert.AreEqual(A(13) + Zeros(51) + "\u0006.", file);
    }

    [TestMethod]
    [DataRow(5, 2, 3, "0|3|4|True|", DisplayName = "the record after the end, of a file that ends inside one")]
    [DataRow(8, 2, 0, "0|3|4|True|", DisplayName = "the record after the end")]
    [DataRow(5, 4, 19, "0|5|6|True|", DisplayName = "further, of a file that ends inside a record")]
    [DataRow(8, 4, 16, "0|5|6|True|", DisplayName = "further")]
    public void APut_AfterAGetFurtherPastTheEnd(int size, int record, int zeros, string expected)
    {
        var (printed, file) = Run(size, Random8, $"Get #1, {record}, g ;; Put #1, , p ;; {State}");

        Assert.AreEqual(expected, printed);
        Assert.AreEqual(A(size) + Zeros(zeros) + "WX", file);
    }

    [TestMethod]
    [DataRow(8, "Get #1, 3, g ;; Get #1, , g", 8, "0|4|5|True|0|5|6|True|", DisplayName = "get 3, get")]
    [DataRow(8, "Get #1, 2, g ;; Get #1, , g ;; Get #1, , g", 0, "0|4|5|True|0|5|6|True|", DisplayName = "get 2, get, get")]
    [DataRow(16, "Get #1, 2, g ;; Get #1, , g", 0, "0|3|4|True|0|4|5|True|", DisplayName = "the last record, then past the end")]
    [DataRow(13, "Get #1, 2, g ;; Get #1, , g", 0, "0|3|4|True|0|4|5|True|", DisplayName = "a partial record, then past the end")]
    public void APut_AfterTwoGetsPastTheEnd(int size, string gets, int zeros, string expected)
    {
        var (printed, file) = Run(size, Random8, $"{gets} ;; {State} ;; Put #1, , p ;; {State}");

        Assert.AreEqual(expected, printed);
        Assert.AreEqual(A(size) + Zeros(zeros) + "WX", file);
    }

    [TestMethod]
    public void TwoPuts_AfterAGetPastTheEnd()
    {
        var (printed, file) = Run(8, Random8, $"Get #1, 3, g ;; Put #1, , p ;; Put #1, , q ;; {State}");

        Assert.AreEqual("0|5|6|True|", printed);
        Assert.AreEqual(A(8) + Zeros(8) + "WX" + Zeros(14) + "YZ", file);
    }

    [TestMethod]
    public void AGet_AfterAPutThatFollowsAGetPastTheEnd_ReadsTheRecordAfterThePut()
    {
        var (printed, file) = Run(8, Random8, $"Get #1, 3, g ;; Put #1, , p ;; g = 0 ;; Get #1, , g ;; P g ;; {State}");

        Assert.AreEqual("0|0|5|6|True|", printed);
        Assert.AreEqual(A(8) + Zeros(8) + "WX", file);
    }

    [TestMethod]
    [DataRow(13, DisplayName = "the record holds the Integer")]
    [DataRow(9, DisplayName = "the file cuts the Integer")]
    public void APut_AfterAGetOfAPartialRecord(int size)
    {
        var (printed, file) = Run(size, Random8, $"Get #1, 2, g ;; Put #1, , p ;; {State}");

        Assert.AreEqual("0|3|4|True|", printed);
        Assert.AreEqual(A(size) + "WX", file);
    }

    [TestMethod]
    [DataRow(24, 1, "0|2|3|False|", "aaaaaaaaWXaaaaaaaaaaaaaa", DisplayName = "inside")]
    [DataRow(16, 2, "0|3|4|False|", "aaaaaaaaaaaaaaaaWX", DisplayName = "the last whole record")]
    public void APut_AfterAGetInsideTheFile(int size, int record, string expected, string expectedFile)
    {
        var (printed, file) = Run(size, Random8, $"Get #1, {record}, g ;; Put #1, , p ;; {State}");

        Assert.AreEqual(expected, printed);
        Assert.AreEqual(expectedFile, file);
    }

    [TestMethod]
    [DataRow("Put #1, 3, p", "0|3|4|", "aaaaaaaa........WX", DisplayName = "a record number")]
    [DataRow("Put #1, 5, p ;; Put #1, , q", "0|6|7|", "aaaaaaaa........................WX......YZ", DisplayName = "a record number further, then no number")]
    [DataRow("Seek #1, 3 ;; Put #1, , p", "0|3|4|", "aaaaaaaa........WX", DisplayName = "a Seek")]
    [DataRow("Seek #1, Seek(1) ;; Put #1, , p", "0|5|6|", "aaaaaaaa........................WX", DisplayName = "a Seek to where Seek already is")]
    public void ARecordNumberOrASeek_AfterAGetPastTheEnd(string statements, string expected, string expectedFile)
    {
        var (printed, file) = Run(8, Random8, $"Get #1, 4, g ;; {statements} ;; P Err.Number ;; P Loc(1) ;; P Seek(1)");

        Assert.AreEqual(expected, printed);
        Assert.AreEqual(expectedFile, file);
    }

    [TestMethod]
    [DataRow(Random8, "Get #1, 2, g", "0|2|3|5|True|", DisplayName = "Random, the record after the end")]
    [DataRow(Random8, "Get #1, 5, g", "0|5|6|5|True|", DisplayName = "Random, further")]
    [DataRow(Binary, "Get #1, 20, g", "0|21|22|5|True|", DisplayName = "Binary")]
    public void AGet_PastTheEnd_DoesNotLengthenTheFile(string open, string get, string expected)
    {
        var (printed, file) = Run(5, open, $"{get} ;; P Err.Number ;; P Loc(1) ;; P Seek(1) ;; P LOF(1) ;; P EOF(1)");

        Assert.AreEqual(expected, printed);
        Assert.AreEqual(A(5), file);
    }

    [TestMethod]
    [DataRow(Random8, "Seek #1, 5", "0|4|5|5|", DisplayName = "Random")]
    [DataRow(Binary, "Seek #1, 20", "0|19|20|5|", DisplayName = "Binary")]
    public void ASeek_PastTheEnd_DoesNotLengthenTheFile(string open, string seek, string expected)
    {
        var (printed, file) = Run(5, open, $"{seek} ;; P Err.Number ;; P Loc(1) ;; P Seek(1) ;; P LOF(1)");

        Assert.AreEqual(expected, printed);
        Assert.AreEqual(A(5), file);
    }

    [TestMethod]
    [DataRow("Get #1, 5, l", "0|10|11|True|", "aaaaaaWX", DisplayName = "a Long the file ends inside")]
    [DataRow("Get #1, 7, g", "0|10|11|True|", "aaaaaaWX", DisplayName = "just past the end")]
    [DataRow("Get #1, 12, g", "0|15|16|True|", "aaaaaa.....WX", DisplayName = "further")]
    [DataRow("Get #1, 7, g ;; Get #1, , g", "0|12|13|True|", "aaaaaaWX", DisplayName = "two Gets")]
    [DataRow("Get #1, 2, g", "0|5|6|False|", "aaaWXa", DisplayName = "inside")]
    public void ABinaryPut_AfterAGetPastTheEnd(string gets, string expected, string expectedFile)
    {
        var (printed, file) = Run(6, Binary, $"{gets} ;; Put #1, , p ;; {State}");

        Assert.AreEqual(expected, printed);
        Assert.AreEqual(expectedFile, file);
    }

    [TestMethod]
    [DataRow("Get #1, 5, l", "0|12|13|True|", "aaaaaaWXYZ", DisplayName = "a Long the file ends inside")]
    [DataRow("Get #1, 12, g", "0|17|18|True|", "aaaaaa.....WXYZ", DisplayName = "further")]
    public void TwoBinaryPuts_AfterAGetPastTheEnd_AreWrittenOneAfterTheOther(string get, string expected, string expectedFile)
    {
        var (printed, file) = Run(6, Binary, $"{get} ;; Put #1, , p ;; Put #1, , q ;; {State}");

        Assert.AreEqual(expected, printed);
        Assert.AreEqual(expectedFile, file);
    }

    [TestMethod]
    public void ABinaryGet_AfterAPutThatFollowsAGetPastTheEnd_GoesOnFromThePut()
    {
        var (printed, file) = Run(6, Binary, $"Get #1, 5, l ;; Put #1, , p ;; g = 77 ;; Get #1, , g ;; P g ;; {State}");

        Assert.AreEqual("0|0|12|13|True|", printed);
        Assert.AreEqual("aaaaaaWX", file);
    }

    [TestMethod]
    public void ALineInput_AfterABinaryGetPastTheEnd_FindsNothing()
    {
        var (printed, file) = Run(6, Binary, $"Get #1, 5, l ;; Dim s As String ;; s = \"-\" ;; Line Input #1, s ;; P s ;; {State}");

        Assert.AreEqual("-|62|8|9|True|", printed);
        Assert.AreEqual(A(6), file);
    }

    [TestMethod]
    [DataRow("Get #1, 7, g", "0|8|9|True|", DisplayName = "past the end")]
    [DataRow("Get #1, 7, g ;; Get #1, , e", "0|8|9|True|", DisplayName = "past the end, then nothing")]
    [DataRow("Get #1, 7, e", "0|6|7|False|", DisplayName = "nothing, just past the end")]
    [DataRow("Get #1, 20, e", "0|19|20|False|", DisplayName = "nothing, further")]
    [DataRow("Seek #1, 20 ;; Get #1, , e", "0|19|20|False|", DisplayName = "nothing, after a Seek")]
    public void EOF_AfterABinaryGet_IsOfWhatWasAskedFor(string gets, string expected)
    {
        var (printed, file) = Run(6, Binary, $"Dim e As String ;; {gets} ;; {State}");

        Assert.AreEqual(expected, printed);
        Assert.AreEqual(A(6), file);
    }
}
