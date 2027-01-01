using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RDCore.LanguageServer.Completion;
using RDCore.LanguageServer.Refactoring;
using RDCore.LanguageServer.Debugging;
using RDCore.LanguageServer.Diagnostics;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Runtime;
using RDCore.LanguageServer.SemanticTokens;
using RDCore.LanguageServer.Server;
using RDCore.LanguageServer.Services.Platform;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.LanguageServer.Workspace.States;
using RDCore.SDK.Client;
using RDCore.SDK.Formatting;
using RDCore.SDK.Platform;
using RDCore.SDK.Server;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Server.Services;
using RDCore.SDK.Workspace;
using System.IO.Abstractions;
using RDCore.Symbols;

namespace RDCore.LanguageServer;

/// <summary>
/// The services that make a process the platform's coordinator: the workspace, the parser and the host it talks to, and the debugging of the program that runs in it. What a
/// language server and a debug adapter have in common - they are two ways to talk to one platform.
/// </summary>
internal static class LanguageServerServices
{
    /// <summary>
    /// Registers the platform services in the <em>external</em> container.
    /// </summary>
    /// <param name="services">The container the application is built from.</param>
    /// <param name="version">
    /// The version of the application, which the workspace is checked against: the numeric <c>AssemblyName.Version</c>, not the
    /// informational one, because <c>WorkspaceService.LoadAsync</c> compares a project's version against it as a <see cref="Version"/>,
    /// and <c>new Version("0.1.0+&lt;sha&gt;")</c> would throw. That check is a no-op today: the loader re-stamps the project with
    /// this same version (see the <c>ProjectFile</c> copy constructor).
    /// </param>
    /// <param name="runsOneProgram">
    /// Whether the platform is brought up for one program, as the debug adapter brings it up for a launch: its environment host may then call the libraries
    /// the program's execution policy trusts in its own process. The language server's platform takes code from any client, and says <see langword="false"/>.
    /// </param>
    public static IServiceCollection AddPlatformCoordination(this IServiceCollection services, Version version, bool runsOneProgram)
    {
        services
            .AddTransient<IHealthCheckService<RDCoreServerProxy>, HealthCheckService<RDCoreServerProxy>>()
            .AddSingleton(provider => new RDCoreServerProxyFactory(provider, runsOneProgram))
            .AddSingleton<WorkspaceSettled>()
            .AddSingleton<IPlatformCompositionService, PlatformCompositionService>()
            .AddSingleton<IPlatformOrchestrationService, PlatformOrchestrationService>()
            .AddSingleton<Runtime.HostProgramLane>(_ => new Runtime.HostProgramLane())
            .AddSingleton<Runtime.RunSessionBroker>()
            .AddSingleton<Runtime.CliOutputRelay>()
            .AddSingleton<Runtime.ExtensionClientRequestRelay>();

        // workspace loader: the project file, its documents, and their load-state machine.
        // IFileSystem is already registered by AppHost; the workspace services take the split
        // abstractions, so project them here.
        services
            .AddSingleton(version)
            // the language the workspace is written in, which the client says when it starts the server and again when it initializes it:
            // asked for when it is needed, never kept from before.
            .AddSingleton<Func<SupportedLanguage>>(sp => () => sp.GetRequiredService<IOptions<SdkAppOptions>>().Value.Workspace.SupportedLanguage)
            .AddSingleton<IPath>(sp => sp.GetRequiredService<IFileSystem>().Path)
            .AddSingleton<IFile>(sp => sp.GetRequiredService<IFileSystem>().File)
            .AddSingleton<IDirectory>(sp => sp.GetRequiredService<IFileSystem>().Directory)
            .AddSingleton<IProjectFileService, ProjectFileService>()
            .AddSingleton<IDocumentStateProvider, DocumentStateProvider>()
            .AddSingleton<IWorkspaceProjects, WorkspaceProjects>()
            .AddSingleton<IWorkspaceDocumentService, WorkspaceDocumentService>()
            .AddSingleton<IWorkspaceService, WorkspaceService>()
            .AddSingleton<IParsingClientService, ParsingClientService>()
            // the modules each project refuses, which the sync and every diagnostics pull ask for.
            .AddSingleton<RefusedModules>()
            .AddSingleton<ISemanticTokensService, SemanticTokensService>()
            .AddSingleton<RDCore.LanguageServer.Formatting.CodeFormattingService>()
            .AddSingleton<ClientVerbRegistry>()
            // what a form designer asks, and the process that draws its forms, which the first picture starts.
            .AddSingleton(sp => new Designer.FormDrawing(
                () => Designer.FormDrawingChild.Start(sp.GetRequiredService<IPlatformEnvironment>(), sp.GetRequiredService<IPlatformCompositionService>(),
                    sp.GetRequiredService<ILogger<Designer.FormDrawing>>()),
                sp.GetRequiredService<Designer.DesignerCode>().ProjectFolderOf,
                sp.GetRequiredService<ILogger<Designer.FormDrawing>>()))
            .AddSingleton<Designer.DesignerCode>()
            .AddSingleton<Designer.DesignerFiles>()
            .AddSingleton<Designer.DesignerRequests>()
            .AddSingleton<RDCore.SDK.Server.Progress.IWorkProgressReporter>(_ => new RDCore.SDK.Server.Progress.WorkProgressReporter())
            // the workspace as it was composed last, which completion, signature help and rename reuse for as long as no module changed.
            .AddSingleton(_ => new RDCore.Symbols.WorkspaceCompositionCache())
            // and what the editor's requests read of it, which a request that no change came before doesn't make again.
            .AddSingleton<KeptProjects>()
            // the annotations of the platform's extensions, which completion offers after a `'@`.
            .AddSingleton<PlatformAnnotations>()
            .AddSingleton<ICompletionService, CompletionService>()
            // the files a rename stages beside the files it replaces (a UserForm's .frx), deleted with the server.
            .AddSingleton(sp => new RDCore.SDK.Server.StagedFiles(sp.GetRequiredService<IFileSystem>()))
            .AddSingleton<RenameService>()
            .AddSingleton<RDCore.LanguageServer.Symbols.SemanticsDescriptionService>()
            // the tools an assistant calls (rdcore/tools/*): each reads what the handler of the same LSP request reads.
            .AddSingleton<WorkspaceSymbolSearch>()
            .AddSingleton<RDCore.LanguageServer.Assistant.AssistantDocuments>()
            .AddSingleton<RDCore.SDK.Server.Assistant.IAssistantTool, RDCore.LanguageServer.Assistant.GetDiagnosticsTool>()
            .AddSingleton<RDCore.SDK.Server.Assistant.IAssistantTool, RDCore.LanguageServer.Assistant.FindSymbolTool>()
            .AddSingleton<RDCore.SDK.Server.Assistant.IAssistantTool, RDCore.LanguageServer.Assistant.ReferencesTool>()
            .AddSingleton<RDCore.SDK.Server.Assistant.IAssistantTool, RDCore.LanguageServer.Assistant.DefinitionTool>()
            .AddSingleton<RDCore.SDK.Server.Assistant.IAssistantTool, RDCore.LanguageServer.Assistant.DescribeAtTool>()
            .AddSingleton<RDCore.SDK.Server.Assistant.IAssistantTool, RDCore.LanguageServer.Assistant.OutlineTool>()
            // the catalog is the server's (CoreLanguageServerApp.ConfigureServices): the tools that fix code ask for the code actions, which are of the
            // server's container.
            .AddSingleton<RDCore.LanguageServer.Refactoring.ExtractMethodService>()
            .AddSingleton<RDCore.LanguageServer.Refactoring.MoveMemberService>()
            .AddSingleton<RDCore.LanguageServer.Refactoring.EncapsulateFieldService>()
            .AddSingleton<RDCore.LanguageServer.Refactoring.ImplementInterfaceService>()
            .AddSingleton<RDCore.LanguageServer.Refactoring.FactoryMethodService>()
            .AddSingleton<RDCore.LanguageServer.Refactoring.MoveCloserToUsageService>()
            .AddSingleton<RDCore.LanguageServer.Refactoring.DeclareAsClassService>()
            .AddSingleton<RDCore.LanguageServer.Refactoring.GenerateFromUseService>()
            .AddSingleton<RDCore.LanguageServer.Refactoring.ParameterReorderService>()
            .AddSingleton<RDCore.LanguageServer.Refactoring.InlineMemberService>()
            .AddSingleton<IDocumentDiagnosticsService, DocumentDiagnosticsService>()
            // the codes disabled for the workspace's documents: the user's, which change while the server runs, and the workspace's.
            .AddSingleton<IDisabledDiagnostics>(provider => new DisabledDiagnostics(
                provider.GetRequiredService<IOptions<SdkAppOptions>>(), provider.GetRequiredService<ILiveSettings>(), provider.GetRequiredService<IWorkspaceRefresh>(),
                () => provider.GetRequiredService<IWorkspaceDocumentService>().WorkspaceRoot, provider.GetService<IWorkspaceSettings>()))
            .AddSingleton<IDiagnosticsPublisher, DiagnosticsPublisher>()
            .AddSingleton<IProjectDiagnosticsProviders, ProjectDiagnosticsProviders>()
            .AddSingleton<ProjectFileDiagnostics>()
            .AddSingleton<IWorkspaceRefresh>(_ => new WorkspaceRefresh(WorkspaceRefresh.Burst))
            .AddSingleton<IDocumentLifecycleService, DocumentLifecycleService>()
            // the text of the open form documents (.xaml): one for the handlers that keep it, the rename and the assistant's tools that read it.
            .AddSingleton<OpenFormDocuments>()
            // intrinsic-only type resolution until project/library symbols can be composed.
            .AddSingleton<RDCore.SDK.Runtime.Abstract.Execution.ISymbolResolver>(provider => new IntrinsicSymbolResolver(
                provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<RDCore.SDK.Server.Configuration.SdkAppOptions>>().Value.Environment.Is64Bit))
            .AddSingleton<IReferencedLibraryService, ReferencedLibraryService>()
            .AddSingleton<IReferencedProjectService, ReferencedProjectService>()
            // the branches of each module the host evaluated as not live when it last defined the module's symbols.
            .AddSingleton<ModuleLiveBranches>()
            .AddSingleton<ISymbolSyncService, SymbolSyncService>()
            .AddSingleton<IWorkspaceReloadService, WorkspaceReloadService>()
            .AddSingleton<WorkspaceFileOperationService>()
            .AddSingleton<RDCore.LanguageServer.Server.Handlers.Workspace.IWatchedFileChanges, RDCore.LanguageServer.Server.Handlers.Workspace.WatchedFileChanges>()
            .AddSingleton<RDCore.LanguageServer.Server.Handlers.Workspace.WorkspaceFolderChanges>()
            .AddSingleton<RDCore.LanguageServer.Server.Handlers.Workspace.WorkspaceFileSystemWatcher>()
            .AddSingleton<IProgramDebugService, ProgramDebugService>()
            .AddSingleton<RDCore.LanguageServer.Debugging.IEditStatusMonitor, RDCore.LanguageServer.Debugging.EditStatusMonitor>()
            .AddSingleton<RDCore.LanguageServer.Debugging.EditStatusPublication>()
            .AddSingleton<HostOutputRelay>()
            .AddSingleton<ISessionStopRelay, SessionStopRelay>()
            // a pull declined while a dialog of the program was open is made again once it closes: the client is asked to pull its diagnostics again.
            .AddSingleton(provider => new OpenDialogs { PullAgain = provider.GetRequiredService<IWorkspaceRefresh>().PullsDeclined })
            .AddSingleton<IClientInteractionRelay, ClientInteractionRelay>()
            // the indenter settings of Rubberduck, offered once and imported on demand (rdcore.importIndenterSettings).
            .AddSingleton(provider => new IndenterSettingsOffer(
                provider.GetRequiredService<IFileSystem>(),
                IndenterSettingsOffer.MarkerIn(provider.GetRequiredService<IPlatformEnvironment>().UserDataDirectory)));
        return services;
    }

    /// <summary>
    /// Registers the two components every platform is made of: the parsing server, and the environment host that owns the runtime session.
    /// </summary>
    /// <param name="orchestration">The service that owns the platform's components.</param>
    public static IPlatformOrchestrationService RegisterCorePlatformComponents(this IPlatformOrchestrationService orchestration)
        => orchestration
            .RegisterCoreComponent(factory =>
                factory.Create(CoreServerComponent.ParsingServer,
                    new CorePlatformClientCapabilities
                    {
                        Parsing = new ParserCapabilities
                        {
                            ParseFullDocument = new ParseFullDocument(true)
                        }
                    }))
            .RegisterCoreComponent(factory =>
                factory.Create(CoreServerComponent.EnvironmentHost,
                    new CorePlatformClientCapabilities
                    {
                        EnvironmentHost = new EnvironmentHostCapabilities
                        {
                            DefineSymbols = new DefineSymbols(true),
                            SessionStatus = new SessionStatus(true),
                            SessionExecute = new SessionExecute(true),
                            SessionDiscard = new SessionDiscard(true),
                            ProjectReload = new ProjectReload(true),
                            ProjectAnalysis = new ProjectAnalysis(true),
                            ProgramDebugging = new ProgramDebugging(true),
                            SessionMemoryAccess = new SessionMemoryAccess(true),
                        }
                    }));
}
