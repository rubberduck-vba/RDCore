using RDCore.Runtime.Execution;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.SDK.Runtime.Abstract;
using RDCore.SDK.Runtime.Abstract.Execution;
using System.IO.Abstractions.TestingHelpers;

namespace RDCore.Tests.Runtime.Files;

/// <summary>
/// <strong>MS-VBAL §5.4.5.1.1</strong> the errors of a file number that cannot be an <c>Integer</c>. The expected values are those observed in
/// Excel, where they differ from MS-VBAL.
/// </summary>
[TestCategory(TestCategories.Wide)]
[TestClass]
public sealed class FileNumberErrorTests
{
    private const string Root = "/ws";

    private static (IRuntimeSession Session, RuntimeExecutionOutcome Outcome) Run(params string[] body)
    {
        var fileSystem = new MockFileSystem();
        fileSystem.Directory.CreateDirectory(Root);
        return RuntimeSourceHarness.Run(fileSystem, [], body);
    }

    private static void AssertError(VBRuntimeErrorId expected, RuntimeExecutionOutcome outcome)
    {
        Assert.AreEqual(RuntimeExecutionOutcomeKind.Error, outcome.Kind);
        Assert.AreEqual((int)expected, outcome.ErrorInfo!.ErrorId, outcome.ErrorInfo.Verbose);
    }

    [TestMethod]
    [DataRow("Open \"/ws/c.txt\" For Output As #n")]
    [DataRow("Print #n, \"x\"")]
    [DataRow("Write #n, \"x\"")]
    [DataRow("Line Input #n, s")]
    [DataRow("Input #n, s")]
    [DataRow("Seek #n, 1")]
    [DataRow("Width #n, 10")]
    [DataRow("Lock #n")]
    [DataRow("Unlock #n")]
    [DataRow("Put #n, , s")]
    [DataRow("Get #n, , s")]
    [DataRow("Close #n")]
    public void AFileNumberPastAnInteger_IsOverflow(string statement)
    {
        var (_, outcome) = Run("Dim n As Long, s As String", "n = 40000", statement);

        AssertError(VBRuntimeErrorId.Overflow, outcome);
    }

    [TestMethod]
    [DataRow("-40000", VBRuntimeErrorId.Overflow)]
    [DataRow("#1/2/2026#", VBRuntimeErrorId.Overflow)]
    [DataRow("\"abc\"", VBRuntimeErrorId.TypeMismatch)]
    [DataRow("Null", VBRuntimeErrorId.InvalidUseOfNull)]
    public void AFileNumberThatIsNoInteger_RaisesTheErrorOfTheCoercion(string value, VBRuntimeErrorId expected)
    {
        var (_, outcome) = Run("Dim n As Variant", $"n = {value}", "Close n");

        AssertError(expected, outcome);
    }

    [TestMethod]
    public void AnErrorOfTheFileNumberExpression_IsRaisedAsItIs()
    {
        var (_, outcome) = Run("Dim z As Long", "Close 1 / z");

        AssertError(VBRuntimeErrorId.DivisionByZero, outcome);
    }

    [TestMethod]
    [DataRow("-1")]
    [DataRow("600")]
    [DataRow("32767")]
    public void AnIntegerOutsideTheFileNumbers_IsStillBadFileNameOrNumber(string value)
    {
        var (_, outcome) = Run($"Close {value}");

        AssertError(VBRuntimeErrorId.BadFileNameOrNumber, outcome);
    }

    [TestMethod]
    [DataRow("0")]
    [DataRow("Empty")]
    [DataRow("512")]
    [DataRow("2")]
    public void Close_OfANumberWithNoFile_IsNoError(string value)
    {
        var (session, outcome) = Run(
            "Dim f As Variant",
            $"Open \"{Root}/a.txt\" For Output As #1",
            $"f = {value}",
            "Close #f");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
        Assert.HasCount(1, session.Files.Open);
    }

    [TestMethod]
    public void Close_WithANumberThatOverflows_ClosesNoFile()
    {
        var (session, outcome) = Run(
            $"Open \"{Root}/a.txt\" For Output As #1",
            $"Open \"{Root}/b.txt\" For Output As #2",
            "Close 1, 40000");

        AssertError(VBRuntimeErrorId.Overflow, outcome);
        Assert.HasCount(2, session.Files.Open);
    }
}
