using Microsoft.Extensions.Logging;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using System.Collections.Concurrent;

namespace RDCore.LanguageServer.Workspace.Services;

// the text of each RDForms form document (.xaml) the client has open, which is not a module: the lifecycle service is never told of it, and nothing parses it
// here. A rename reads it from another thread than the one the messages arrive on, so a text and its version are replaced together.
internal sealed class OpenFormDocuments(ILogger<OpenFormDocuments> logger)
{
    private readonly ConcurrentDictionary<string, (string Text, int Version)> _documents = new(WorkspacePaths.Comparer);

    public static bool Is(DocumentUri uri)
        => Path.GetExtension(uri.Path).Equals(FormDesigner.RDFormsDocumentExtension, StringComparison.OrdinalIgnoreCase);

    public void Opened(DocumentUri uri, string text, int version)
    {
        if (PathOf(uri) is { } path)
        {
            _documents[path] = (text, version);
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

        _documents[path] = (DocumentText.Apply(document.Text, changes), version);
    }

    public void Closed(DocumentUri uri)
    {
        if (PathOf(uri) is { } path)
        {
            _documents.TryRemove(path, out _);
        }
    }

    // by the path of the file; none for one the client does not have open.
    public (string Text, int Version)? Of(string path) => _documents.TryGetValue(path, out var document) ? document : null;

    // a document that is no file (untitled:, git:) is not a form's.
    private static string? PathOf(DocumentUri uri)
        => string.Equals(uri.Scheme, Uri.UriSchemeFile, StringComparison.OrdinalIgnoreCase) ? uri.GetFileSystemPath() : null;
}
