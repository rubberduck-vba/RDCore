using RDCore.Runtime.Compiled;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Cli;

/// <summary>
/// The number of an <c>Error</c> statement (<strong>MS-VBAL §5.4.4.3</strong>) as MS-VBA takes it: coerced to a <c>Long</c>, then 1 to 65535 raises that
/// number and anything else raises error 5 (observed in Excel). Both engines.
/// </summary>
[TestClass]
public sealed class ErrorStatementTests
{
    private static async Task AssertPrints(string program, params string[] expected)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            ExecuteResult? result = null;
            using var running = CompiledExecution.Running(engine);
            await ModuleWorkspace.InspectAsync([], "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\n" + program, (_, run, _) =>
            {
                result = run;
                return Task.CompletedTask;
            }, engine: engine);

            CollectionAssert.AreEqual(expected, result!.Output.Select(line => line.Trim()).ToArray(),
                $"{engine}: {result.Outcome} {result.ErrorNumber} {result.ErrorMessage}");
        }
    }

    [TestMethod]
    [DataRow("1", 1)]
    [DataRow("5", 5)]
    [DataRow("9", 9)]
    [DataRow("40000", 40000)]
    [DataRow("65535", 65535)]
    [DataRow("65536", 5)]
    [DataRow("0", 5)]
    [DataRow("-1", 5)]
    [DataRow("0.4", 5)]
    [DataRow("0.6", 1)]
    [DataRow("1.5", 2)]
    [DataRow("65535.4", 65535)]
    [DataRow("65535.6", 5)]
    [DataRow("3000000000#", 6)]
    [DataRow("\"40000\"", 40000)]
    [DataRow("\"x\"", 13)]
    [DataRow("Null", 94)]
    [DataRow("Empty", 5)]
    [DataRow("CDec(40000)", 40000)]
    [DataRow("True", 5)]
    [DataRow("n", 40000, DisplayName = "a Long variable")]
    [DataRow("v", 40000, DisplayName = "a Variant holding a Long")]
    [DataRow("1 \\ 0", 11, DisplayName = "an error in the number expression")]
    public Task ErrorStatement_RaisesWhatMSVBARaises(string number, int raised)
        => AssertPrints(
            $"Public Sub Main()\r\nDim n As Long, v As Variant\r\nn = 40000: v = n\r\nOn Error Resume Next\r\nError {number}\r\nDebug.Print Err.Number\r\nEnd Sub\r\n",
            raised.ToString());

    [TestMethod]
    [DataRow("Error 40000", "40000|Application-defined or object-defined error|1000095")]
    [DataRow("Error 0", "5|Invalid procedure call or argument|1000005")]
    [DataRow("Err.Raise 40000", "40000|Application-defined or object-defined error|1000095")]
    public Task ErrorStatement_DescribesTheErrorItRaises(string statement, string printed)
        => AssertPrints(
            $"Public Sub Main()\r\nOn Error Resume Next\r\n{statement}\r\nDebug.Print Err.Number & \"|\" & Err.Description & \"|\" & Err.HelpContext\r\nEnd Sub\r\n",
            printed);

    [TestMethod]
    public Task ErrorStatement_InACalledProcedure_IsHandledByTheCaller()
        => AssertPrints(string.Join("\r\n",
            "Private Sub Raise_(ByVal n As Long)",
            "    Error n",
            "    Debug.Print \"not reached\"",
            "End Sub",
            "Public Sub Main()",
            "    On Error GoTo Handler",
            "    Raise_ 40000",
            "    Raise_ 0",
            "    Debug.Print \"end\"",
            "    Exit Sub",
            "Handler:",
            "    Debug.Print Err.Number",
            "    Resume Next",
            "End Sub",
            string.Empty), "40000", "5", "end");
}
