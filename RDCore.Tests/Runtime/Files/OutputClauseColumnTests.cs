using RDCore.Runtime.Execution;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.SDK.Runtime.Abstract.Execution;
using System.IO.Abstractions.TestingHelpers;

namespace RDCore.Tests.Runtime.Files;

/// <summary>
/// <strong>MS-VBAL §5.4.5.8/.9</strong> the column <c>Spc</c> and <c>Tab</c> leave the line at, in <c>Print #</c> and <c>Write #</c>.
/// </summary>
/// <remarks>
/// Every expected text of a data row is what Excel wrote (16.0 build 20625).
/// </remarks>
[TestClass]
public sealed class OutputClauseColumnTests
{
    private const string OutputPath = "/ws/out.txt";

    [TestMethod]
    [DataRow("Print #1, \"abc\"; Tab(3); \"x\"", "abc\r\n  x\r\n", DisplayName = "Tab before the position")]
    [DataRow("Print #1, \"abc\"; Tab(4); \"x\"", "abcx\r\n", DisplayName = "Tab at the position")]
    [DataRow("Print #1, \"abc\"; Tab(5); \"x\"", "abc x\r\n", DisplayName = "Tab past the position")]
    [DataRow("Print #1, \"abc\"; Tab(1); \"x\"", "abc\r\nx\r\n", DisplayName = "Tab(1) after text")]
    [DataRow("Print #1, \"abc\"; Tab(0); \"x\"", "abc\r\nx\r\n", DisplayName = "Tab(0)")]
    [DataRow("Print #1, \"abc\"; Tab(-1); \"x\"", "abc\r\nx\r\n", DisplayName = "Tab(-1)")]
    [DataRow("Print #1, \"abc\"; Tab; \"x\"", "abc           x\r\n", DisplayName = "bare Tab")]
    [DataRow("Print #1, \"abc\"; Spc(0); \"x\"", "abcx\r\n", DisplayName = "Spc(0)")]
    [DataRow("Print #1, \"abc\"; Spc(-1); \"x\"", "abcx\r\n", DisplayName = "Spc(-1)")]
    [DataRow("Print #1, Tab(1); \"x\"", "x\r\n", DisplayName = "Tab(1) at the start of a line")]
    [DataRow("Print #1, \"abc\";\nPrint #1, Tab(4); \"x\"", "abcx\r\n", DisplayName = "Tab at the position, in the next statement")]
    [DataRow("Print #1, \"abc\"; Tab(4)", "abc\r\n", DisplayName = "Tab at the position, last")]
    [DataRow("Print #1, \"abc\"; Tab(3)", "abc\r\n  \r\n", DisplayName = "Tab before the position, last")]
    public void Print_MovesAsMsVbaDoes(string statements, string expected) => AssertWrites(statements, expected);

    [TestMethod]
    [DataRow("Write #1, \"a\", \"b\"", "\"a\",\"b\"\r\n", DisplayName = "no clause, comma")]
    [DataRow("Write #1, \"a\"; \"b\"", "\"a\",\"b\"\r\n", DisplayName = "no clause, semicolon")]
    [DataRow("Write #1, \"a\"; Spc(3); \"b\"", "\"a\",   \"b\"\r\n", DisplayName = "Spc between values")]
    [DataRow("Write #1, Spc(3); \"b\"", "   \"b\"\r\n", DisplayName = "Spc first")]
    [DataRow("Write #1, \"a\"; Spc(3)", "\"a\",   \r\n", DisplayName = "Spc last")]
    [DataRow("Write #1, \"a\"; Tab; \"b\"", "\"a\",,\"b\"\r\n", DisplayName = "bare Tab")]
    [DataRow("Write #1, \"a\"; Tab(10); \"b\"", "\"a\",     \"b\"\r\n", DisplayName = "Tab past the position")]
    [DataRow("Write #1, \"a\"; Tab(4); \"b\"", "\"a\",\r\n   \"b\"\r\n", DisplayName = "Tab(4) before the position")]
    [DataRow("Write #1, \"a\"; Tab(2); \"b\"", "\"a\",\r\n \"b\"\r\n", DisplayName = "Tab(2) before the position")]
    [DataRow("Write #1, Tab(3); \"b\"", "  \"b\"\r\n", DisplayName = "Tab first")]
    [DataRow("Write #1, 1; Spc(2); 2", "1,  2\r\n", DisplayName = "Spc between numbers")]
    [DataRow("Write #1, \"a\", Spc(3), \"b\"", "\"a\",   ,\"b\"\r\n", DisplayName = "Spc between commas")]
    public void Write_TakesSpcAndTab(string statements, string expected) => AssertWrites(statements, expected);

    // not recorded in Excel: the ';' that follows a value written right after a clause still writes its comma.
    [TestMethod]
    public void Write_ASemicolonAfterAValueThatFollowsAClause_WritesAComma()
        => AssertWrites("Write #1, Spc(3) \"b\"; \"c\"", "   \"b\",\"c\"\r\n");

    // not recorded in Excel.
    [TestMethod]
    public void Write_ASpcCountThatIsNotANumber_IsTypeMismatch()
    {
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData> { [OutputPath] = new(string.Empty) });

        var (_, outcome) = RuntimeSourceHarness.Run(
            fileSystem, [], $"Open \"{OutputPath}\" For Output As #1", "Write #1, \"a\"; Spc(\"x\"); \"b\"");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.Error, outcome.Kind);
        Assert.AreEqual((int)VBRuntimeErrorId.TypeMismatch, outcome.ErrorInfo!.ErrorId);
    }

    private static void AssertWrites(string statements, string expected)
    {
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData> { [OutputPath] = new(string.Empty) });
        string[] body = [$"Open \"{OutputPath}\" For Output As #1", .. statements.Split('\n'), "Close #1"];

        var (_, outcome) = RuntimeSourceHarness.Run(fileSystem, [], body);

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
        Assert.AreEqual(expected, fileSystem.File.ReadAllText(OutputPath));
    }
}
