using Microsoft.Extensions.Logging.Abstractions;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics;
using RDCore.SDK.Model.Diagnostics;
using RDCore.Diagnostics.Analyzers;
using RDCore.Diagnostics.Handlers;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Platform.Protocol;

namespace RDCore.Tests.Cli;

/// <summary>
/// What an <c>ANALYZE</c> of the shell's program says of it, before it is run: the module is the client's own, of a project that lists none
/// (<c>ReplWorkspace</c>), defined in the host as such (<c>DefineSymbolsParams.SessionModule</c>), and the host's model of it is what the analyzers read.
/// </summary>
[TestClass]
public sealed class ShellAnalysisTests
{
    private static Task<Diagnostic[]> AnalyzeAsync(params (int Number, string Statement)[] lines) => AnalyzeAsync(ShellHost.ComposeScaffold(), lines);

    private static async Task<Diagnostic[]> AnalyzeAsync(ShellHost shell, params (int Number, string Statement)[] lines)
    {
        var (parse, semantics) = await shell.AnalyzeAsync(lines);
        var handler = new DiagnoseDocumentHandler(
            new DiagnosticFactory(), [new OptionExplicitAnalyzer(), new AssignmentNotUsedAnalyzer()], NullLogger<DiagnoseDocumentHandler>.Instance);
        var result = await handler.Handle(new DiagnoseDocumentParams
        {
            Json = PlatformJson.Serialize(new DiagnoseDocumentPayload(parse.SyntaxTree!.SourceLocation.Uri!, 1, parse, semantics, AnalysisPhase.All)),
        }, CancellationToken.None);
        return [.. result.Diagnostics];
    }

    private static int Count(Diagnostic[] found, string code) => found.Count(diagnostic => diagnostic.Code!.Value.String == code);

    [TestMethod, Timeout(60_000)]
    [DataRow("PRINT 1 / 0", DisplayName = "Print literal / literal 0")]
    [DataRow("N = 1 / 0", DisplayName = "an assignment of literal / literal 0")]
    public async Task ADivisionByZeroInTheProgram_IsAnError_BeforeTheProgramIsRun(string statement)
    {
        var found = await AnalyzeAsync((10, "DIM N AS LONG"), (20, statement));

        Assert.AreEqual(1, Count(found, "VBR00011"), string.Join(", ", found.Select(diagnostic => diagnostic.Code)));
    }

    [TestMethod, Timeout(60_000)]
    public async Task ADivisionByZeroReachedThroughAConstantAndAnExpression_IsAnError_BeforeTheProgramIsRun()
    {
        var found = await AnalyzeAsync((10, "CONST Z = 0"), (20, "DIM N AS LONG"), (30, "N = 10 / (Z * 2)"));

        Assert.AreEqual(1, Count(found, "VBR00011"), string.Join(", ", found.Select(diagnostic => diagnostic.Code)));
    }

    [TestMethod, Timeout(60_000)]
    public async Task AValueNeverRead_IsAFinding_BeforeTheProgramIsRun()
    {
        var found = await AnalyzeAsync((10, "DIM N AS LONG"), (20, "N = 1"));

        Assert.AreEqual(1, Count(found, "RDC01022"), string.Join(", ", found.Select(diagnostic => diagnostic.Code)));
    }

    [TestMethod, Timeout(60_000)]
    public async Task AnEmptyProgram_IsAModuleTheHostHas_WhichHasNoOptionExplicitInBASIC()
    {
        var (_, semantics) = await ShellHost.ComposeScaffold().AnalyzeAsync([]);

        Assert.IsNotNull(semantics, "the host has the module, whatever it holds");
        Assert.IsNull(semantics.OptionExplicit, "BASIC has no Option Explicit to be missing (RDC00101 is VBA's)");
    }

    // a Print to a file channel relies on the state of the files, which an analysis does not know: what it raises is not known to be the code's.
    [TestMethod, Timeout(60_000)]
    public async Task APrintToAFile_IsAssumed_SoWhatItRaisesIsNotStated()
    {
        var found = await AnalyzeAsync((10, "PRINT #1, 1 / 0"));

        Assert.AreEqual(0, Count(found, "VBR00011"), string.Join(", ", found.Select(diagnostic => diagnostic.Code)));
    }

    // an analysis evaluates what a bare Print is given, and raises what it raises; it writes nothing the user is shown. The division after the Print is what
    // shows the analysis went through the Print and on: a sweep that stopped at the first would say nothing of its output either.
    [TestMethod, Timeout(60_000)]
    public async Task AnAnalysisOfABarePrint_EvaluatesItsItems_AndWritesNothingToTheSessionsOutput()
    {
        var shell = ShellHost.ComposeScaffold();

        var found = await AnalyzeAsync(shell, (10, "PRINT \"x\""), (20, "PRINT 1 / 0"));

        Assert.AreEqual(1, Count(found, "VBR00011"), string.Join(", ", found.Select(diagnostic => diagnostic.Code)));
        Assert.IsEmpty(shell.Printed.Lines, string.Join("|", shell.Printed.Lines));
    }

    [TestMethod, Timeout(60_000)]
    public async Task ABarePrint_StillPrints_WhenTheProgramRuns_AndWhenALineIsTyped()
    {
        var program = await ShellHost.Compose().RunAsync([(10, "PRINT 1 + 1")]);
        var typed = await ShellHost.Compose().ImmediateAsync([(10, "DIM N AS LONG")], "PRINT 3");

        Assert.AreEqual("2", string.Concat(program.Output).Trim(), $"{program.Outcome}: {program.ErrorNumber} {program.ErrorMessage}");
        Assert.AreEqual("3", string.Concat(typed.Output).Trim(), $"{typed.Outcome}: {typed.ErrorNumber} {typed.ErrorMessage}");
    }
}
