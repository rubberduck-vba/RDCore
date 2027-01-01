using Microsoft.Extensions.Logging;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using System.Runtime.CompilerServices;

namespace RDCore.LanguageServer.Workspace.Services;

// the text of each RDForms form document (.xaml) the client has open, which is not a module: the lifecycle service is told only that it is another text, and
// nothing parses it here. A rename reads it from another thread than the one the messages arrive on, so a text and its version are replaced together.
internal sealed class OpenFormDocuments(ILogger<OpenFormDocuments> logger)
{
    // the text and version of an open document, and what was made of the two (ParseOf), which goes with them.
    private sealed class OpenDocument(string text, int version)
    {
        public string Text { get; } = text;

        public int Version { get; } = version;

        // by the parse of the form's module, which the table does not keep alive: a module that is no longer loaded leaves nothing here.
        public ConditionalWeakTable<ModuleParseResult, ModuleParseResult> Parses { get; } = new();
    }

    private readonly CountedMap<string, OpenDocument> _documents = new(WorkspacePaths.Comparer);

    // another number once a document was opened, changed or closed: what is made of the open texts is kept until then (CountedMap).
    public long Changes => _documents.Changes;

    public static bool Is(DocumentUri uri)
        => FormDesigner.IsRDFormsDocument(uri.Path);

    // the address of the module of the form whose document that is; none for a document that is not a form's.
    public static Uri? ModuleUriOf(DocumentUri uri)
        => Is(uri) && PathOf(uri) is { } path
            ? DocumentUri.FromFileSystemPath(FormDesigner.RDFormsModuleOf(path)).ToUri()
            : null;

    // that module, found by its address and not looked for among the documents: a workspace has as many pulls as forms. None when no form has the document.
    public static WorkspaceDocument? ModuleOf(DocumentUri uri, IWorkspaceDocumentService documents)
        => ModuleUriOf(uri) is { } address && documents.TryGetModule(address, out var module) ? module : null;

    public void Opened(DocumentUri uri, string text, int version)
    {
        if (PathOf(uri) is { } path)
        {
            _documents[path] = new(text, version);
        }
    }

    public void Changed(DocumentUri uri, int version, IEnumerable<TextDocumentContentChangeEvent> changes)
    {
        if (PathOf(uri) is not { } path)
        {
            return;
        }

        if (!_documents.TryGetValue(path, out var document))
        {
            logger.LogWarning("🐛 A change to '{uri}' (v{version}) was ignored: the document is not open.", uri, version);
            return;
        }

        if (version <= document.Version)
        {
            logger.LogWarning("🐛 A change to '{uri}' was ignored: v{version} is not later than v{current}.", uri, version, document.Version);
            return;
        }

        _documents[path] = new(DocumentText.Apply(document.Text, changes), version);
    }

    public void Closed(DocumentUri uri)
    {
        if (PathOf(uri) is { } path)
        {
            _documents.TryRemove(path);
        }
    }

    // by the path of the file; none for one the client does not have open.
    public (string Text, int Version)? Of(string path) => _documents.TryGetValue(path, out var document) ? (document.Text, document.Version) : null;

    // the parse a form's module is read with while its document, at the path, is open with another text than the one the parse has: what `read` makes of the
    // open text, made once for the text and the parse, so that what is composed of it is reused. The parse as it is for a document that is not open, or whose
    // text is the parse's own.
    public ModuleParseResult ParseOf(string path, ModuleParseResult parse, Func<string, ModuleParseResult> read)
    {
        if (!_documents.TryGetValue(path, out var document) || string.Equals(document.Text, parse.Designer?.DesignerText, StringComparison.Ordinal))
        {
            return parse;
        }

        // one is kept for each document: two requests at once read it once, and a new parse of the module replaces the last.
        lock (document)
        {
            if (!document.Parses.TryGetValue(parse, out var made))
            {
                made = read(document.Text);
                document.Parses.Clear();
                document.Parses.Add(parse, made);
            }

            return made;
        }
    }

    // a document that is no file (untitled:, git:) is not a form's.
    private static string? PathOf(DocumentUri uri)
        => string.Equals(uri.Scheme, Uri.UriSchemeFile, StringComparison.OrdinalIgnoreCase) ? uri.GetFileSystemPath() : null;
}
