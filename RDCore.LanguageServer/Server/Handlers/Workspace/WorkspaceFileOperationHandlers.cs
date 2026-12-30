using MediatR;
using Microsoft.Extensions.Logging;
using OmniSharp.Extensions.JsonRpc;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using OmniSharp.Extensions.LanguageServer.Protocol.Window;
using OmniSharp.Extensions.LanguageServer.Protocol.Workspace;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Server;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;

namespace RDCore.LanguageServer.Server.Handlers.Workspace;

/// <summary>
/// What the file operations a client tells the server about are filtered by: the source files of every language the platform serves, the companion files of
/// designers (a form's <c>.frx</c>), which a project may list, and folders.
/// </summary>
/// <remarks>
/// A folder is what a client renames or deletes with the source files it holds, so every folder is of interest; the server keeps of it what is the project's
/// (<see cref="WorkspaceFileOperationService"/>).
/// </remarks>
internal static class WorkspaceFileOperationFilters
{
    public static Container<FileOperationFilter> All { get; } = new(SupportedLanguages.All
        .SelectMany(language => language.FileTypes)
        .Concat(FormDesigner.CompanionExtensions.Values.Select(extension => "*" + extension))
        .Distinct()
        .Select(fileType => Filter($"**/{fileType}", FileOperationPatternKind.File))
        .Append(Filter("**/*", FileOperationPatternKind.Folder)));

    /// <summary>
    /// <c>workspace.fileOperations.didRename</c>, as the server's <c>initialize</c> result states it: <see cref="DidRenameWorkspaceFilesHandler"/> is not an
    /// OmniSharp handler, which OmniSharp would state for it.
    /// </summary>
    public static DidRenameFileRegistrationOptions.StaticOptions DidRename { get; } = new() { Filters = All };

    /// <summary>
    /// The file a client's URI names, read as a document URI is: a client escapes a drive letter's colon (file:///c%3A/...), which <see cref="Uri.LocalPath"/>
    /// of the URI as it arrived does not undo.
    /// </summary>
    public static Uri LocalUri(Uri uri) => DocumentUri.From(uri.OriginalString).ToUri();

    private static FileOperationFilter Filter(string glob, FileOperationPatternKind kind) => new()
    {
        Scheme = "file",
        Pattern = new FileOperationPattern { Glob = glob, Matches = kind, Options = new FileOperationPatternOptions { IgnoreCase = true } },
    };

    // the environment host and the symbols are done some time after the operation is: the client is told then what they made of the workspace.
    public static async Task ReportCompletedAsync(Task<WorkspaceReloadResult> completed, ILanguageServerFacade server, ILogger logger)
    {
        try
        {
            // the operation was started by the service that puts the client's operations in order.
#pragma warning disable VSTHRD003
            WorkspaceChangeReport.Send(server, await completed);
#pragma warning restore VSTHRD003
        }
        catch (OperationCanceledException) when (completed.IsCanceled)
        {
            // the server is stopping: there is nobody to tell. A request that failed by being cancelled is not that, and is logged below.
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "❌ The environment host and the symbols could not be made what the client's file operations left the project.");
        }
    }

    /// <summary>
    /// Tells the client what came of a file operation, once the documents of the workspace are what the project lists: a handler that awaits it keeps the notifications that
    /// follow it in the client's order behind it. The environment host and the symbols follow, and the client is told what they made of the workspace when they are done:
    /// nothing waits for them.
    /// </summary>
    public static async Task ReportAsync(Task<WorkspaceFileOperationResult?> operation, ILanguageServerFacade server, ILogger logger)
    {
        foreach (var problem in await ProblemsOfAsync(operation, server, logger))
        {
            server.Window.ShowMessage(problem);
        }
    }

    /// <summary>
    /// What a file operation could not make of the project, once it is done, for the caller to tell the client; empty when nothing went wrong. The client is told what the
    /// environment host and the symbols made of the workspace, as <see cref="ReportAsync"/> does.
    /// </summary>
    public static async Task<IReadOnlyList<ShowMessageParams>> ProblemsOfAsync(Task<WorkspaceFileOperationResult?> operation, ILanguageServerFacade server, ILogger logger)
    {
        try
        {
            // the operation was started by the handler that received the notification, in the service that puts the client's operations in order.
#pragma warning disable VSTHRD003
            if (await operation is not { } result)
#pragma warning restore VSTHRD003
            {
                return [];
            }

            // the end of the operation is watched before anything the client is told can fail.
            _ = ReportCompletedAsync(result.Completed, server, logger);
            return [.. result.NotAdded.Select(file => new ShowMessageParams
            {
                Type = MessageType.Warning,
                Message = string.Format(WorkspaceMessages.FileNotAddedModuleNameTaken, file.RelativeUri, file.ModuleName),
            })];
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "❌ The client's file operations could not be made the project's.");
            return [new ShowMessageParams { Type = MessageType.Error, Message = string.Format(WorkspaceMessages.ProjectFileNotWritten, exception.Message) }];
        }
    }
}

/// <summary>
/// <c>workspace/didCreateFiles</c>: the client created files or folders, and the source files are modules of the project.
/// </summary>
internal sealed class DidCreateWorkspaceFilesHandler(
    WorkspaceFileOperationService files,
    ILanguageServerFacade server,
    ILogger<DidCreateWorkspaceFilesHandler> logger) : DidCreateFileHandlerBase
{
    public override async Task<Unit> Handle(DidCreateFileParams request, CancellationToken cancellationToken)
    {
        var uris = request.Files.Select(file => WorkspaceFileOperationFilters.LocalUri(file.Uri)).ToList();
        await WorkspaceFileOperationFilters.ReportAsync(files.CreatedAsync(uris, CancellationToken.None), server, logger);
        return Unit.Value;
    }

    protected override DidCreateFileRegistrationOptions CreateRegistrationOptions(FileOperationsWorkspaceClientCapabilities capability, ClientCapabilities clientCapabilities)
        => new() { Filters = WorkspaceFileOperationFilters.All };
}

/// <summary>
/// <c>workspace/didRenameFiles</c>: the client renamed or moved files or folders, and the project lists them where they are now.
/// </summary>
/// <remarks>
/// The notification is read as <see cref="DidRenameWorkspaceFilesParams"/>, which OmniSharp does not register: the server says it handles it in its
/// <c>initialize</c> result (<see cref="WorkspaceFileOperationFilters.DidRename"/>).
/// </remarks>
internal sealed class DidRenameWorkspaceFilesHandler(
    WorkspaceFileOperationService files,
    ILanguageServerFacade server,
    ILogger<DidRenameWorkspaceFilesHandler> logger) : IJsonRpcNotificationHandler<DidRenameWorkspaceFilesParams>
{
    public async Task<Unit> Handle(DidRenameWorkspaceFilesParams request, CancellationToken cancellationToken)
    {
        // read as a document URI is: a client escapes a drive letter's colon (file:///c%3A/...).
        var renames = request.Files.Select(file => (DocumentUri.From(file.OldUri).ToUri(), DocumentUri.From(file.NewUri).ToUri())).ToList();

        // the notification is in the lane the document notifications are in, and is answered once the rename is made: a client closes the old path and opens the
        // new one before it says the file was renamed, and what it sends after that is not read before the rename is done.
        await WorkspaceFileOperationFilters.ReportAsync(files.RenamedAsync(renames, CancellationToken.None), server, logger);
        return Unit.Value;
    }
}

/// <summary>
/// <c>workspace/didDeleteFiles</c>: the client deleted files or folders, and the project no longer lists them.
/// </summary>
internal sealed class DidDeleteWorkspaceFilesHandler(
    WorkspaceFileOperationService files,
    ILanguageServerFacade server,
    ILogger<DidDeleteWorkspaceFilesHandler> logger) : DidDeleteFileHandlerBase
{
    public override async Task<Unit> Handle(DidDeleteFileParams request, CancellationToken cancellationToken)
    {
        var uris = request.Files.Select(file => WorkspaceFileOperationFilters.LocalUri(file.Uri)).ToList();
        await WorkspaceFileOperationFilters.ReportAsync(files.DeletedAsync(uris, CancellationToken.None), server, logger);
        return Unit.Value;
    }

    protected override DidDeleteFileRegistrationOptions CreateRegistrationOptions(FileOperationsWorkspaceClientCapabilities capability, ClientCapabilities clientCapabilities)
        => new() { Filters = WorkspaceFileOperationFilters.All };
}

/// <summary>
/// <c>workspace/willRenameFiles</c> of a staged file (<see cref="StagedFiles"/>): before the client puts it in place, the server deletes it when the file it
/// replaces changed since it was staged, and the client's rename of it fails.
/// </summary>
/// <remarks>
/// The request is read as <see cref="WillRenameWorkspaceFilesParams"/>, which OmniSharp does not register: the server says it handles it in its
/// <c>initialize</c> result (<see cref="StagedFiles.WillRename"/>), for staged files only. It answers without an edit.
/// </remarks>
internal sealed class WillRenameStagedFilesHandler(StagedFiles staged) : IJsonRpcRequestHandler<WillRenameWorkspaceFilesParams, WorkspaceEdit?>
{
    public Task<WorkspaceEdit?> Handle(WillRenameWorkspaceFilesParams request, CancellationToken cancellationToken)
    {
        foreach (var file in request.Files.Select(file => DocumentUri.From(file.OldUri)).Where(file => StagedFiles.IsStaged(file.GetFileSystemPath())))
        {
            staged.Verify(file);
        }

        return Task.FromResult<WorkspaceEdit?>(null);
    }
}
