using OmniSharp.Extensions.JsonRpc;
using OmniSharp.Extensions.JsonRpc.Server;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using OmniSharp.Extensions.LanguageServer.Protocol.Workspace;
using RDCore.LanguageServer.Progress;
using RDCore.LanguageServer.Runtime;
using RDCore.LanguageServer.Services.Diagnostics;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.LanguageServer.Workspace.States;
using RDCore.SDK.Server;
using RDCore.SDK.Server.Progress;
using RDCore.SDK.Server.Serialization;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;

namespace RDCore.LanguageServer.Diagnostics;

/// <summary>
/// Serves <c>workspace/diagnostic</c> (<strong>LSP 3.17</strong> §Workspace Diagnostics): the diagnostics of every module of the workspace, open or not - a
/// report for each, as the module's own pull answers it (<see cref="DocumentDiagnosticHandler"/>).
/// </summary>
/// <remarks>
/// <para>
/// A module whose result id the client sends (<c>previousResultIds</c>) and that has not changed since is reported <c>unchanged</c>; the result ids are the
/// document pull's, so a client can mix the two. A report's <c>version</c> is the client's for a document it has open, and <c>null</c> for one it has not.
/// </para>
/// <para>
/// A client that gives a <c>partialResultToken</c> is sent each module's <c>full</c> report as it is made (<c>$/progress</c>), then every <c>unchanged</c> report
/// in one message, and an empty answer; one that does not is answered every report at once. The work is reported module by module to the <c>workDoneToken</c>.
/// </para>
/// <para>
/// A change to any document, a save or any other message the server handles in order, that arrives while the modules are being analyzed, ends the pull,
/// answered <c>ServerCancelled</c> (-32802) to retrigger: the message, and the client's next request, do not wait for the whole workspace
/// (<see cref="IncomingDocumentChanges.WhileWorkspaceDiagnosticsCurrentAsync{T}"/>). The client is also asked to pull again
/// (<see cref="IWorkspaceRefresh.PullsDeclined"/>), since not every client does so on the error alone, and a save changes nothing that would have it asked.
/// A pull the client cancels asks for nothing.
/// </para>
/// <para>
/// What is found of a module is of the text the environment host has: the pull waits for the host to have every document as it is, each refresh that waits
/// for more edits started at once (<see cref="IDocumentLifecycleService.WhenAllSyncedAsync"/>). While a dialog of the program is open, the host has no other
/// text to take, and the pull is declined (<see cref="OpenDialogs"/>).
/// </para>
/// <para>
/// While the workspace is being defined in the host, the pull is declined too, or ends before its next module (<see cref="ISymbolSyncService.DeclinesPull"/>),
/// answered <c>ServerCancelled</c>, not to retrigger: the reports sent as partial results stand, and the client is asked to pull again after the sync, which
/// the pull doesn't wait for. A document's own pull is answered as always.
/// </para>
/// </remarks>
internal sealed class WorkspaceDiagnosticHandler(
    IWorkspaceDocumentService documents,
    IDocumentStateProvider states,
    IDocumentDiagnosticsService diagnostics,
    IDocumentLifecycleService lifecycle,
    ISymbolSyncService symbols,
    IWorkProgressReporter progress,
    IncomingDocumentChanges incoming,
    ILanguageServerFacade server,
    ISerializer serializer,
    OpenDialogs dialogs,
    IWorkspaceRefresh refresh,
    ProjectFileDiagnostics? projectFiles = null,
    OpenFormDocuments? openForms = null) : WorkspaceDiagnosticHandlerBase
{
    public override async Task<WorkspaceDiagnosticReport> Handle(WorkspaceDiagnosticParams request, CancellationToken cancellationToken)
    {
        // a document is the same document however its URI was written: a client writes the drive and its colon as it likes, as LSP lets it.
        var previous = (request.PreviousResultIds ?? new Container<PreviousResultId>())
            .GroupBy(result => result.Uri)
            .ToDictionary(group => group.Key, group => group.Last().Value);

        using var work = progress.BeginFor(request, ProgressMessages.AnalyzingWorkspace);
        var partial = request.PartialResultToken;

        // a dialog of the program that is open, or opens, ends the pull, answered ServerCancelled: the program waits for the client (OpenDialogs).
        var pull = incoming.WhileWorkspaceDiagnosticsCurrentAsync(cancellationToken,
            current => dialogs.UnlessADialogIsOpenAsync(current, async token =>
        {
            DeclineDuringASync();
            await lifecycle.WhenAllSyncedAsync(token);
            var modules =documents.GetAllDocuments().OrderBy(document => document.Id.Uri.ToString(), StringComparer.Ordinal).ToList();
            var answered = new List<WorkspaceDocumentDiagnosticReport>();
            var unchanged = new List<WorkspaceDocumentDiagnosticReport>();
            var formDocuments = new List<DocumentUri>();
            for (var index = 0; index < modules.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                var module = modules[index];
                if (request.WorkDoneToken is not null)
                {
                    work.Report(new WorkProgressStep(string.Format(ProgressMessages.ItemOf, module.Name, index + 1, modules.Count), 100 * index / modules.Count));
                }

                DeclineDuringASync();
                Answer(await ReportOfAsync(module, previous.GetValueOrDefault(module.Id.Uri), token));

                // the document of an RDForms form is not a module, and has findings of its own.
                if (module.Id.Uri.GetFileSystemPath() is var path && ProjectModuleKinds.IsRDFormsModule(path))
                {
                    var form = DocumentUri.FromFileSystemPath(FormDesigner.RDFormsDocumentOf(path));
                    formDocuments.Add(form);
                    Answer(ReportOf(form, await diagnostics.GetAsync(form.ToUri(), previous.GetValueOrDefault(form), token), openForms?.Of(form.GetFileSystemPath())?.Version));
                }
            }

            // a project's .rdproj that has something wrong with it (RDC31001); one that has nothing now, and was reported, is cleared as a module that is
            // gone.
            var projectReports = projectFiles is null ? [] : await projectFiles.CurrentAsync(token);
            foreach (var (uri, items) in projectReports)
            {
                Answer(ReportOf(uri, items, previous.GetValueOrDefault(uri)));
            }

            // a module the client has a result of and the workspace no longer has - taken out of the project, deleted - has nothing wrong with it any more: its
            // findings are cleared, with no result id to send again. A document the server still holds is the document pull's.
            var reported = modules.Select(module => module.Id.Uri).Concat(formDocuments).Concat(projectReports.Select(report => report.Uri)).ToHashSet();
            foreach (var gone in previous.Keys.Where(uri => !reported.Contains(uri) && !documents.TryGetDocument(uri.ToUri(), out _)))
            {
                Answer(new WorkspaceFullDocumentDiagnosticReport { Uri = gone, Version = null, Items = new Container<Diagnostic>() });
            }

            // a client pulls again and again while nothing changes: what says so is one message, and not one for each module of the workspace.
            if (unchanged.Count > 0)
            {
                Send(unchanged);
            }

            return answered;

            void Answer(WorkspaceDocumentDiagnosticReport report)
            {
                if (partial is null)
                {
                    answered.Add(report);
                }
                else if (report is WorkspaceUnchangedDocumentDiagnosticReport)
                {
                    unchanged.Add(report);
                }
                else
                {
                    Send([report]);
                }
            }

            // written by the repaired serializer, which OmniSharp's progress manager does not write a partial result with (WorkspaceDiagnosticReports).
            void Send(IReadOnlyList<WorkspaceDocumentDiagnosticReport> reports)
                => server.SendNotification(new ProgressParams { Token = partial!, Value = WorkspaceDiagnosticReports.ToJson(WorkspaceDiagnosticReports.PartialOf(reports), serializer) });
        }));

        try
        {
            return WorkspaceDiagnosticReports.Of(await pull);
        }
        // a pull declined during a sync or while a dialog is open is not to be retriggered: whoever declined it asks the client once that is over.
        catch (RpcErrorException ended) when (ended.Error is DiagnosticServerCancellationData { RetriggerRequest: true })
        {
            refresh.PullsDeclined();
            throw;
        }
    }

    private void DeclineDuringASync()
    {
        if (symbols.DeclinesPull())
        {
            throw OpenDialogs.Declined(WorkspaceMessages.PullDeclinedDuringASync);
        }
    }

    // a module's report, as its own pull answers it: unchanged since the result the client has, or every finding there is.
    private async Task<WorkspaceDocumentDiagnosticReport> ReportOfAsync(WorkspaceDocument module, string? previousResultId, CancellationToken token)
    {
        var result = await diagnostics.GetAsync(module.Id.Uri.ToUri(), previousResultId, token);
        var version = states.IsTracked(module.Id) && states.GetCurrentState(module.Id) is OpenedDocumentState ? module.Version : (int?)null;
        return ReportOf(module.Id.Uri, result, version);
    }

    private static WorkspaceDocumentDiagnosticReport ReportOf(DocumentUri uri, DocumentDiagnosticsResult result, int? version)
        => result.Unchanged
            ? new WorkspaceUnchangedDocumentDiagnosticReport { Uri = uri, Version = version, ResultId = result.ResultId }
            : new WorkspaceFullDocumentDiagnosticReport { Uri = uri, Version = version, ResultId = result.ResultId, Items = new Container<Diagnostic>(result.Diagnostics) };

    // a .rdproj's report, which no client has open as a document: its result id is what it says, so the client sends it back and is told when it changes.
    private static WorkspaceDocumentDiagnosticReport ReportOf(DocumentUri uri, IReadOnlyList<Diagnostic> items, string? previousResultId)
    {
        var resultId = "rdproj:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(string.Join('\n', items.Select(item => $"{item.Code?.String}|{item.Message}")))))[..16];
        return resultId == previousResultId
            ? new WorkspaceUnchangedDocumentDiagnosticReport { Uri = uri, Version = null, ResultId = resultId }
            : new WorkspaceFullDocumentDiagnosticReport { Uri = uri, Version = null, ResultId = resultId, Items = new Container<Diagnostic>(items) };
    }

    protected override DiagnosticsRegistrationOptions CreateRegistrationOptions(DiagnosticWorkspaceClientCapabilities capability, ClientCapabilities clientCapabilities)
        => DocumentDiagnosticHandler.PullDiagnostics;
}
