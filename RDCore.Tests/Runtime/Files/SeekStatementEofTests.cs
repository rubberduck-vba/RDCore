using RDCore.SDK.Runtime.Abstract.Execution;
using System.IO.Abstractions.TestingHelpers;

namespace RDCore.Tests.Runtime.Files;

/// <summary>
/// <strong>MS-VBAL §5.4.5.3</strong>: <c>EOF</c> after a <c>Seek</c> statement and after a record number, and a <c>Seek</c> past the end of a sequential
/// file, as observed in Excel 16.0.20625, against a fake file system. In the expected files, <c>.</c> is a zero byte.
/// </summary>
[TestCategory(TestCategories.Wide)]
[TestClass]
public sealed class SeekStatementEofTests
{
    private const string Root = "/ws";
    private const string DataFile = Root + "/r.dat";
    private const string Random8 = "Open \"/ws/r.dat\" For Random As #1 Len = 8";
    private const string Binary = "Open \"/ws/r.dat\" For Binary As #1";

    // the error, Loc, Seek and EOF
    private const string State = "P Err.Number ;; P Loc(1) ;; P Seek(1) ;; P EOF(1)";

    // runs the body on a file of that content, then closes it; P x prints x, and p and q are the Integers written as WX and YZ.
    private static (string Printed, string File) Run(string content, string open, string body)
    {
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>(), currentDirectory: Root);
        fileSystem.Directory.CreateDirectory(Root);
        fileSystem.AddFile(DataFile, new MockFileData(content));

        var output = new RuntimeOutputBuffer();
        var program = $"Dim g As Integer, p As Integer, q As Integer ;; p = &H5857 ;; q = &H5A59 ;; {open} ;; {body} ;; Close #1";
        var lines = program.Split(" ;; ").Select(line => line.StartsWith("P ") ? "Debug.Print " + line[2..] : line).Prepend("On Error Resume Next");
        var (_, outcome) = RuntimeSourceHarness.Run(fileSystem, [], output, standardLibrary: true, [.. lines]);
        Assert.AreNotEqual(RDCore.Runtime.Execution.RuntimeExecutionOutcomeKind.Error, outcome.Kind, outcome.ErrorInfo?.Verbose);

        var file = string.Concat(fileSystem.File.ReadAllBytes(DataFile).Select(value => value == 0 ? '.' : (char)value));
        return (string.Concat(output.Lines.Select(line => line.Trim() + "|")), file);
    }

    private static string A(int count) => new('a', count);

    [TestMethod]
    [DataRow(6, Binary, "Get #1, 7, g ;; Seek #1, 1", "0|0|1|False|", DisplayName = "Binary, back to the start")]
    [DataRow(6, Binary, "Get #1, 7, g ;; Seek #1, 20", "0|19|20|False|", DisplayName = "Binary, past the end")]
    [DataRow(8, Random8, "Get #1, 4, g ;; Seek #1, 1", "0|0|1|False|", DisplayName = "Random, back to the start")]
    [DataRow(8, Random8, "Get #1, 4, g ;; Seek #1, 9", "0|8|9|False|", DisplayName = "Random, past the end")]
    public void ASeekStatement_AfterAGetPastTheEnd_ClearsEOF(int size, string open, string statements, string expected)
    {
        var (printed, file) = Run(A(size), open, $"{statements} ;; {State}");

        Assert.AreEqual(expected, printed);
        Assert.AreEqual(A(size), file);
    }

    [TestMethod]
    [DataRow(Random8, "Seek #1, 5", "0|4|5|False|", DisplayName = "Random")]
    [DataRow(Binary, "Seek #1, 20", "0|19|20|False|", DisplayName = "Binary")]
    public void ASeekStatement_PastTheEnd_WithNothingRead_LeavesEOFFalse(string open, string seek, string expected)
    {
        var (printed, _) = Run(A(5), open, $"{seek} ;; {State}");

        Assert.AreEqual(expected, printed);
    }

    [TestMethod]
    [DataRow("Put #1, 3, p", "0|3|4|True|", "aaaaaaaa........WX", DisplayName = "a record number")]
    [DataRow("Put #1, 5, p ;; Put #1, , q", "0|6|7|True|", "aaaaaaaa........................WX......YZ", DisplayName = "a record number, then none")]
    [DataRow("Seek #1, 3 ;; Put #1, , p", "0|3|4|False|", "aaaaaaaa........WX", DisplayName = "a Seek")]
    [DataRow("Seek #1, Seek(1) ;; Put #1, , p", "0|5|6|False|", "aaaaaaaa........................WX", DisplayName = "a Seek to where Seek already is")]
    public void APut_AfterAGetPastTheEnd_KeepsWhatASeekOrTheGetLeft(string statements, string expected, string expectedFile)
    {
        var (printed, file) = Run(A(8), Random8, $"Get #1, 4, g ;; {statements} ;; {State}");

        Assert.AreEqual(expected, printed);
        Assert.AreEqual(expectedFile, file);
    }

    [TestMethod]
    [DataRow(6, Binary, "Get #1, 7, g ;; Put #1, 2, p", "0|3|4|True|", "aWXaaa", DisplayName = "Binary, inside the file")]
    [DataRow(6, Binary, "Get #1, 7, g ;; Put #1, 12, p", "0|13|14|True|", "aaaaaa.....WX", DisplayName = "Binary, past the end")]
    [DataRow(24, Random8, "Get #1, 6, g ;; Put #1, 1, p", "0|1|2|True|", "WXaaaaaaaaaaaaaaaaaaaaaa", DisplayName = "Random")]
    [DataRow(24, Random8, "Get #1, 6, g ;; Put #1, 2, p ;; Get #1, 1, g", "0|1|2|False|", "aaaaaaaaWXaaaaaaaaaaaaaa",
        DisplayName = "Random, then a Get that finds its bytes")]
    public void ARecordNumber_AfterAGetPastTheEnd_LeavesEOFToTheNextGet(int size, string open, string statements, string expected, string expectedFile)
    {
        var (printed, file) = Run(A(size), open, $"{statements} ;; {State}");

        Assert.AreEqual(expected, printed);
        Assert.AreEqual(expectedFile, file);
    }

    [TestMethod]
    [DataRow("Output", "Print #1, \"ab\"; ;; Seek #1, 6", "0|2|", "ab", DisplayName = "Output")]
    [DataRow("Output", "Print #1, \"ab\"; ;; Seek #1, 6 ;; Print #1, \"c\";", "0|6|", "ab...c", DisplayName = "Output, then Print")]
    [DataRow("Append", "Seek #1, 6", "0|2|", "ab", DisplayName = "Append")]
    [DataRow("Append", "Seek #1, 6 ;; Print #1, \"c\";", "0|6|", "ab...c", DisplayName = "Append, then Print")]
    public void ASeek_PastTheEnd_OfAWrittenFile_LengthensOnlyWithAPrint(string mode, string statements, string expected, string expectedFile)
    {
        var (printed, file) = Run("ab", $"Open \"/ws/r.dat\" For {mode} As #1", $"{statements} ;; P Err.Number ;; P LOF(1)");

        Assert.AreEqual(expected, printed);
        Assert.AreEqual(expectedFile, file);
    }

    [TestMethod]
    public void ASeek_PastTheEnd_OfAnInputFile_IsAtEOF()
    {
        var (printed, file) = Run("ab", "Open \"/ws/r.dat\" For Input As #1", $"Seek #1, 6 ;; {State.Replace("P Loc(1) ;; ", "")} ;; P LOF(1)");

        Assert.AreEqual("0|6|True|2|", printed);
        Assert.AreEqual("ab", file);
    }
}
