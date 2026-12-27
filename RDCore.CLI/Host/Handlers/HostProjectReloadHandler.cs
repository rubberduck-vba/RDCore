using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RDCore.Runtime.Support.Host;
using RDCore.Runtime.Execution;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;
using RDCore.SDK.Platform.Components;
using RDCore.Symbols;
using System.IO.Abstractions;

namespace RDCore.CLI.Host.Handlers;

/// <summary>
/// Handles <c>rdcore/host/project/reload</c>: composes the runtime session this host owns again, from the project file as it is now - what a client that
/// rewrote the <c>.rdproj</c> is given, the modules it lists now being the session's.
/// </summary>
/// <remarks>
/// The session is composed anew, as it is at start-up, and the language server defines the workspace in it again. A program that is running or waits keeps
/// the session it runs in: nothing is composed, and the result says why. A module the project gained meanwhile is not of the program, which is not resumed
/// while the project lists it, and is part of the session once the program is over. The language the request names is the project's from then on, the
/// session it keeps included once it is composed again. A request that names none, or names a language the platform does not serve, keeps the language
/// the project was written in.
/// </remarks>
internal sealed class HostProjectReloadHandler(
    IEnvironmentSessionProvider sessionProvider,
    IProjectFileLoader projectFileLoader,
    IOptions<SdkAppOptions> options,
    ILogger<HostProjectReloadHandler> logger,
    // where the projects the project references are read; omitted, the machine's file system.
    IFileSystem? fileSystem = null) : RDCoreRequestHandler<HostProjectReloadParams, HostProjectReloadResult>
{
    protected override async Task<HostProjectReloadResult> HandleAsync(HostProjectReloadParams request, CancellationToken token)
    {
        if (!sessionProvider.IsComposed)
        {
            return new HostProjectReloadResult();
        }

        // the language server decides the project's language, as it does at start-up, when it hands this host its decision as a setting.
        var workspace = options.Value.Workspace;
        if (request.Language is { } id)
        {
            if (SupportedLanguages.TryGet(id, out var named))
            {
                workspace.Language = named.Id;
            }
            else
            {
                logger.LogWarning("⚠️ The project file was reloaded in a language the platform does not serve ('{id}'); the project keeps its language.", id);
            }
        }

        var language = workspace.SupportedLanguage;
        var root = SymbolUri.FolderOf(request.WorkspaceRoot);
        var project = await projectFileLoader.LoadOrSynthesizeAsync(root, language);
        if (sessionProvider.Execution.State is not ProgramState.Idle)
        {
            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation("📌 The project file changed while a program is {state}: the runtime session is kept.", sessionProvider.Execution.State);
            }

            Gained(project, request.KnownModules);
            return new HostProjectReloadResult { IsProgramRunning = true };
        }

        // the projects it references are read again too: their own references are the libraries their code binds against.
        var referenced = await ProjectReferenceTree.OfHostAsync(fileSystem ?? new FileSystem(), projectFileLoader, root, project.ProjectInfo, logger, token);

        // the session that is left is wiped as an End wipes it, as a structural edit of a type does (HeldDefinitions): what it holds is freed, and no
        // Terminate runs.
        if (sessionProvider.IsComposed)
        {
            SessionWipe.End(sessionProvider.Session);
        }

        // in the environment the host's settings say now, in the project's language: the settings are the workspace's, settled.
        sessionProvider.Compose(workspace.WithDefines(project.ProjectInfo), SymbolUri.Root(project.Uri), RuntimeEnvironmentProfile.Of(options.Value, language),
            [.. referenced.Select(each => new ReferencedProject(each.Name, each.Project))], request.KnownModules);

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("🔄 Runtime session composed again from the project file: {modules} module(s), in {language}.",
                sessionProvider.ModuleCount, language.Name);
        }

        // the modules the session was composed of, a block of a file one of them.
        return new HostProjectReloadResult { Composed = true, ModuleCount = sessionProvider.ModuleCount };
    }

    // a module the project gained while the program is in progress is not of the program, which is not resumed without it, and is defined once the program is
    // over (HeldDefinitions.Added); one it gained and no longer lists is taken out again. A module whose name changed is gained by its new name, which a file
    // the client has not saved has in the client's buffer only.
    private void Gained(ProjectFile project, IReadOnlyDictionary<string, IReadOnlyList<DeclaredModule>>? known)
    {
        var session = sessionProvider.Session;
        var listed = sessionProvider.ModulesOf(project.ProjectInfo, SymbolUri.Root(project.Uri), known);
        foreach (var module in listed.Where(module => !session.Symbols.TryGetModule(module.Uri, out _)))
        {
            HeldDefinitions.Added(session, module);
        }

        foreach (var added in HeldDefinitions.AddedWhileTheProgramIsInProgress(session)
            .Where(added => !listed.Any(module => string.Equals(module.Name, added, StringComparison.OrdinalIgnoreCase))))
        {
            HeldDefinitions.Discarded(session, added);
        }
    }
}
