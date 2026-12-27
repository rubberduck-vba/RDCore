using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using RDCore.LanguageServer;
using RDCore.LanguageServer.Debugging;
using RDCore.LanguageServer.Diagnostics;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Runtime;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.SDK.Extensibility;
using RDCore.SDK.Platform;
using RDCore.SDK.Server;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Server.Progress;
using RDCore.SDK.Server.Services;
using RDCore.SDK.Server.Services.States;
using System.Reflection;

namespace RDCore.Tests.LanguageServer;

// the language server's application, of substitutes, told that the client's settings changed.
internal static class CoreLanguageServerAppForSettings
{
    public static CoreLanguageServerApp Create(IDocumentDiagnosticsService diagnostics, IPlatformOrchestrationService orchestration)
    {
        var documents = Substitute.For<IWorkspaceDocumentService>();
        var parsing = Substitute.For<IParsingClientService>();
        var publisher = Substitute.For<IDiagnosticsPublisher>();
        return new CoreLanguageServerApp(Options.Create(new SdkAppOptions()), Substitute.For<IServerStateProvider>(), Substitute.For<IPlatformCompositionService>(),
            orchestration, Substitute.For<IExtensionsProvider>(), Substitute.For<IHealthCheckService<CoreLanguageServerApp>>(), Substitute.For<ILanguageServerProtocolTransportLayer>(),
            Substitute.For<IWorkspaceService>(), documents, Substitute.For<IWorkspaceProjects>(), parsing, Substitute.For<ISymbolSyncService>(), diagnostics,
            publisher, new EditStatusPublication(Substitute.For<IEditStatusMonitor>(), documents, parsing, diagnostics, publisher,
                NullLogger<EditStatusPublication>.Instance),
            Substitute.For<IClientInteractionRelay>(), Substitute.For<ISessionStopRelay>(), Substitute.For<IWorkProgressReporter>(),
            Substitute.For<IWorkspaceRefresh>(), NullLogger<CoreLanguageServerApp>.Instance);
    }

    public static Task ChangeSettingsAsync(CoreLanguageServerApp app)
        => (Task)typeof(CoreLanguageServerApp).GetMethod("OnLiveSettingsChangedAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(app, [null])!;
}
