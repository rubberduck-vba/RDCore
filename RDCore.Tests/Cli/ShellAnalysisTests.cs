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
    private static async Task<Diagnostic[]> AnalyzeAsync(params (int Number, string Statement)[] lines)
    {
        var (parse, semantics) = await ShellHost.ComposeScaffold().AnalyzeAsync(lines);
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
}
