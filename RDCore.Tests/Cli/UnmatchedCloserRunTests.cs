using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Workspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A block closer with no opener is the compile error named after it, whether the module has a <c>#If</c> or none (<strong>MS-VBAL §3.4</strong> reads the
/// live lines): each row is a case measured in Excel (MS-VBA 16.0, one fresh instance for each).
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 3.4 Conditional Compilation")]
public sealed class UnmatchedCloserRunTests
{
    private static string Program(params string[] body)
        => string.Join("\r\n", ["Attribute VB_Name = \"Program\"", "Public Sub Main()", "    Dim i As Long", "    i = 1", .. body, "End Sub", ""]);

    [TestMethod]
    [DataRow(new[] { "End If" }, "End If without block If", DisplayName = "End If")]
    [DataRow(new[] { "Next" }, "Next without For", DisplayName = "Next")]
    [DataRow(new[] { "Loop" }, "Loop without Do", DisplayName = "Loop")]
    [DataRow(new[] { "Wend" }, "Wend without While", DisplayName = "Wend")]
    [DataRow(new[] { "End Select" }, "End Select without Select Case", DisplayName = "End Select")]
    [DataRow(new[] { "End With" }, "End With without With", DisplayName = "End With")]
    [DataRow(new[] { "#If False Then", "End If", "#End If", "Next" }, "Next without For", DisplayName = "Next, after a dead End If, which is ignored")]
    [DataRow(new[] { "#If True Then", "#End If", "Wend" }, "Wend without While", DisplayName = "Wend, in a module with a #If")]
    [DataRow(new[] { "#If True Then", "#End If", "End Select" }, "End Select without Select Case", DisplayName = "End Select, in a module with a #If")]
    public async Task AnUnmatchedCloser_IsTheCompileErrorNamedAfterIt(string[] lines, string description)
    {
        var result = await ModuleWorkspace.RunWithSyntaxErrorsAsync(Program(lines));

        Assert.AreEqual(ExecutionOutcome.SyntaxError, result.Outcome, result.ErrorMessage);
        Assert.IsTrue(result.Diagnostics!.Any(error => error.StartsWith(description, StringComparison.Ordinal)), string.Join("; ", result.Diagnostics!));
    }

    [TestMethod]
    public async Task ADeadEndIfAlone_IsNoError_AndTheModuleRuns()
    {
        var result = await ModuleWorkspace.RunWithSyntaxErrorsAsync(Program("#If False Then", "End If", "#End If", "Debug.Print \"dead End If only: ran\""));

        Assert.AreEqual(ExecutionOutcome.Completed, result.Outcome, $"{result.ErrorMessage} {string.Join("; ", result.Diagnostics ?? [])}");
        CollectionAssert.AreEqual(new[] { "dead End If only: ran" }, result.Output.ToArray());
    }
}
