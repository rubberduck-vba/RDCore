using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using OmniSharp.Extensions.LanguageServer.Protocol.Window;
using RDCore.LanguageServer.Assistant;
using RDCore.LanguageServer.Workspace;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Semantics.Refactoring;
using RDCore.SDK.Server.Commands;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Server.ProtocolExtensions;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Symbols;
using System.IO.Abstractions;

namespace RDCore.LanguageServer.Refactoring;

/// <summary>
/// <c>rdcore.portForm</c> (<see cref="ServerCommands.PortForm"/>): ports a form to RDForms (<see cref="FormPorter"/>), in an edit the client is asked to apply
/// (<strong>LSP 3.17</strong> §workspace/applyEdit).
/// </summary>
/// <remarks>
/// <para>
/// The argument is the URI of the form's <c>.frm</c>. The answer is <c>{ "notices": [...] }</c>: what the port warns about, then what it did, each a
/// <see cref="RefactorNotice"/>.
/// </para>
/// <para>
/// A client may leave an edit made in part, so everything that refuses the port is checked before the edit is sent: what the client can do
/// (<see cref="CanApply"/>), that the client's text of the form is what its file has, and what <see cref="FormPorter"/> refuses. An edit the client does not
/// say it applied is a refusal, which says to undo what was made of it.
/// </para>
/// <para>
/// The user is told of a port in one message, with the number of warnings. Each warning is written to the client's log, with its file and its line when it
/// has a line.
/// </para>
/// </remarks>
internal sealed class PortFormCommand(
    RenameService rename,
    IClientEdits client,
    IFileSystem fileSystem,
    IOptions<SdkAppOptions> options,
    ILanguageServerFacade server,
    OmniSharp.Extensions.JsonRpc.ISerializer serializer,
    ILogger<PortFormCommand> logger) : IServerCommand
{
    public string Name => ServerCommands.PortForm;

    // whether a client can make the port's edit: it renames, creates and deletes files, and the project lists the .rdform once the client tells of the rename.
    // How it handles a failure is not asked: what the client does not undo, the user is told to.
    internal static bool CanApply(ClientCapabilities? client)
        => client.AppliesEdits() && client.TakesFileRename() && client.TakesResourceOperation(ResourceOperationKind.Create)
            && client.TakesResourceOperation(ResourceOperationKind.Delete);

    public async Task<JToken?> ExecuteAsync(JArray? arguments, IServerCommandContext context, CancellationToken token)
    {
        if (arguments is not { Count: >= 1 } || arguments[0] is not JValue { Type: JTokenType.String } argument)
        {
            throw new ArgumentException($"{Name} takes the URI of a form.", nameof(arguments));
        }

        if (!CanApply(client.Capabilities))
        {
            throw new ServerCommandRefusedException(FormPortText.ClientCannot);
        }

        var uri = DocumentUri.From(argument.Value<string>()!);
        var file = Path.GetFileName(uri.GetFileSystemPath());
        if (await rename.ComposeAsync(token) is not { } workspace || workspace.DocumentOf(uri.ToUri()) is not { } form || !form.Module.Document.IsFile
            || form.Part.Composed is not { } composed)
        {
            throw new ServerCommandRefusedException(FormPortText.NotAForm(file));
        }

        var port = await PortAsync(workspace, form.Part, form.Module, composed, token);
        if (port.Refusal is { } refusal)
        {
            throw new ServerCommandRefusedException(refusal.Message);
        }

        await ApplyAsync(file, Versioned(port.Edit, workspace, form.Part, form.Module.Document), token);
        Tell(file, port);
        return new JObject
        {
            ["notices"] = new JArray(port.Findings.Concat(port.Notes).Select(notice => JToken.Parse(serializer.SerializeObject(notice)))),
        };
    }

    private async Task<FormPort> PortAsync(
        RenameWorkspace workspace, RenameWorkspace.ProjectPart part, RenameWorkspace.DocumentModule form, RenameWorkspace.ComposedProject composed,
        CancellationToken token)
    {
        // MS-VBAL §3.4: the project is composed of its modules as written, which a split one's program is not.
        if (part.Modules.FirstOrDefault(module => module.Split) is { } split)
        {
            throw new ServerCommandRefusedException(RenameWorkspace.SplitMessageOf(part, split, SymbolUri.ModuleNameOf(split.Module))!);
        }

        // an unsaved form's text is not its file's, and is refused for not being saved.
        var document = form.Document;
        if (!document.IsDirty)
        {
            await ThrowIfNotTheFilesTextAsync(document, token);
        }

        // the workspace keeps the companion file and not why it could not be read.
        Exception? companionProblem = null;
        if (document.Companion.IsEmpty)
        {
            FormDesigner.ReadCompanion(fileSystem, document.Id.Uri.GetFileSystemPath(), document.Text, out companionProblem);
        }

        // the workspace is in the language its first project's file says, which is not that of a project whose own file says none.
        var language = SupportedLanguages.OfProject(workspace.Parts[0].ProjectInfo) is null ? options.Value.Workspace.SupportedLanguage : SupportedLanguages.RDVBA;
        return FormPorter.Port(
            new FormPortRequest(form.Module, form.WrittenIn, document.Text, document.IsDirty, target => FormPorter.IsTaken(fileSystem, target.LocalPath),
                document.Companion.IsEmpty ? null : document.Companion.ToArray(), companionProblem,
                FormPortUnit.Of(part.ProjectInfo, language), options.Value.Environment.AnsiCodePage,
                uri => part.Modules.FirstOrDefault(module => module.WrittenIn.AbsoluteUri == uri.AbsoluteUri)?.Document.Text)
            {
                Project = Listed(part),
                Others = [.. workspace.Parts.Where(other => !ReferenceEquals(other, part) && other.Root.Length > 0).Select(Listed)],
            },
            composed.Composition, composed.Modules);

        FormPortProject Listed(RenameWorkspace.ProjectPart other)
        {
            var documents = other.Modules.Select(module => module.Document).Concat(other.WithoutTree).DistinctBy(each => each.Id.Uri)
                .ToDictionary(each => each.Id.Uri.ToUri(), each => each.Text);
            return FormPortProject.Of(other.ProjectInfo, language, [.. documents.Keys], form.WrittenIn, file => documents[file]) with
            {
                Composed = () => other.Composed is var (bound, modules) ? (bound, modules) : null,
            };
        }
    }

    // the edits are placed in the client's text and the client writes that text to the file: letters it read in another encoding would be lost. Line endings
    // are the client's to choose, and move no position.
    private async Task ThrowIfNotTheFilesTextAsync(WorkspaceDocument document, CancellationToken token)
    {
        var path = document.Id.Uri.GetFileSystemPath();
        ModuleFileText file;
        try
        {
            ProjectFilePaths.ThrowIfRefused(fileSystem, fileSystem.Path.GetDirectoryName(path) ?? path, fileSystem.Path.GetFileName(path));
            file = ModuleFileText.Decode(await fileSystem.File.ReadAllBytesAsync(path, token), options.Value.Environment.AnsiCodePage);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
        {
            throw Refused(exception.Message, exception);
        }

        if (!string.Equals(WithOneLineEnding(file.Text), WithOneLineEnding(document.Text), StringComparison.Ordinal))
        {
            throw new ServerCommandRefusedException(FormPortText.TextIsNotTheFiles(fileSystem.Path.GetFileName(path), file.Encoding.WebName));
        }
    }

    private static string WithOneLineEnding(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    // the edit, with the version of each module the client has open: it refuses the edit when one changed since. The form's code is edited under the name of
    // the .rdform, which is not open and has no version: an edit of the .frm that changes nothing, before its rename, has the version the port was made of.
    private static WorkspaceEdit Versioned(WorkspaceEdit edit, RenameWorkspace workspace, RenameWorkspace.ProjectPart part, WorkspaceDocument form)
    {
        var versions = part.Modules.Select(module => module.Document).Where(document => workspace.IsOpen(document.Id))
            .DistinctBy(document => document.Id.Uri).ToDictionary(document => document.Id.Uri, document => document.Version);
        var changes = edit.DocumentChanges!.Select(change => change.TextDocumentEdit is { } edited && versions.ContainsKey(edited.TextDocument.Uri)
            ? At(edited.TextDocument.Uri, edited.Edits)
            : change);
        return new WorkspaceEdit
        {
            DocumentChanges = new Container<WorkspaceEditDocumentChange>(versions.ContainsKey(form.Id.Uri) ? changes.Prepend(At(form.Id.Uri, [])) : changes),
        };

        WorkspaceEditDocumentChange At(DocumentUri document, IEnumerable<TextEdit> edits) => new(new TextDocumentEdit
        {
            TextDocument = new OptionalVersionedTextDocumentIdentifier { Uri = document, Version = versions[document] },
            Edits = new TextEditContainer(edits),
        });
    }

    private async Task ApplyAsync(string file, WorkspaceEdit edit, CancellationToken token)
    {
        ApplyWorkspaceEditResponse applied;
        try
        {
            applied = await client.ApplyAsync(FormPortText.Title, edit.For(client.Capabilities), token);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // the client answered an error, and may have made a part of the edit.
            throw Refused(FormPortText.NotApplied(file, exception.Message), exception);
        }

        if (!applied.Applied)
        {
            throw new ServerCommandRefusedException(FormPortText.NotApplied(file, applied.FailureReason));
        }
    }

    private void Tell(string file, FormPort port)
    {
        foreach (var finding in port.Findings)
        {
            server.Window.Log(new LogMessageParams { Type = MessageType.Warning, Message = FormPortText.Placed(finding) });
        }

        foreach (var note in port.Notes)
        {
            server.Window.Log(new LogMessageParams { Type = MessageType.Info, Message = note.Message });
        }

        server.Window.ShowMessage(new ShowMessageParams
        {
            Type = port.Findings.Count > 0 ? MessageType.Warning : MessageType.Info, Message = FormPortText.Ported(file, port.Findings.Count),
        });
    }

    // a refusal the client shows its user on one line, and the whole of what caused it in the server's log.
    private ServerCommandRefusedException Refused(string message, Exception cause)
    {
        logger.LogWarning(cause, "⚠️ rdcore.portForm was refused: {message}", message);
        return new ServerCommandRefusedException(message);
    }
}
