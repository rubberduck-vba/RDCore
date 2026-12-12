using NSubstitute;
using RDCore.LanguageServer.Diagnostics;
using RDCore.SDK.Extensibility.Diagnostics;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// The diagnostics service of a test that is not about what the editor shows: it shows nothing.
/// </summary>
internal static class NoEditorDiagnostics
{
    /// <summary>
    /// A service whose documents have no diagnostics.
    /// </summary>
    public static IDocumentDiagnosticsService Service()
    {
        var service = Substitute.For<IDocumentDiagnosticsService>();
        service.GetPhaseAsync(Arg.Any<Uri>(), Arg.Any<AnalysisPhase>(), Arg.Any<CancellationToken>())
            .Returns(call => DocumentDiagnosticsResult.Fresh(1, []));
        return service;
    }
}
