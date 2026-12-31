using Microsoft.Extensions.Logging;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using RDCore.LanguageServer.Server.Handlers.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.SDK.Platform.Protocol;

namespace RDCore.LanguageServer.Designer;

// rdcore/designer/files: workspace/didDeleteFiles and workspace/didCreateFiles, for a client that can send neither. What those show the user is in the answer.
internal sealed class DesignerFiles(WorkspaceFileOperationService files, ILogger<DesignerFiles> logger)
{
    // the client, once it is connected: no request is read before that.
    public ILanguageServerFacade? Server { get; set; }

    // what is deleted comes first: a file that is named in both was made again.
    public async Task<DesignerFilesResult> FilesAsync(DesignerFilesParams request, CancellationToken token)
    {
        var problems = new List<string>();
        await DoAsync(request.Deleted, files.DeletedAsync);
        await DoAsync(request.Created, files.CreatedAsync);
        return new DesignerFilesResult { Problem = problems.Count == 0 ? null : string.Join(" ", problems.Distinct()) };

        // as for the notifications, an operation that has started is not cancelled: the files are what they are.
        async Task DoAsync(IReadOnlyList<Uri> uris, Func<IEnumerable<Uri>, CancellationToken, Task<WorkspaceFileOperationResult?>> operation)
        {
            if (uris.Count > 0)
            {
                problems.AddRange((await WorkspaceFileOperationFilters.ProblemsOfAsync(
                    operation([.. uris.Select(WorkspaceFileOperationFilters.LocalUri)], CancellationToken.None), Server!, logger)).Select(problem => problem.Message));
            }
        }
    }
}
