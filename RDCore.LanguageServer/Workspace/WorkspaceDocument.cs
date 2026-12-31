using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.SDK.Workspace;

namespace RDCore.LanguageServer.Workspace;

/// <summary>
/// A document the language server tracks: its text, and the version of it the client and the server agree on.
/// </summary>
/// <remarks>
/// While a client has the document open, the text is the client's (<strong>LSP 3.17</strong> §Text Document Synchronization): the server has no say in what it
/// says, and the <see cref="Version"/> is the client's own, which only goes up. That the text is not what is on disk is a different fact,
/// <see cref="IsDirty"/>, and the version says nothing of it.
/// </remarks>
internal record class WorkspaceDocument
{
    public WorkspaceDocument(string relativePath, string workspaceRoot, int version = 1) : this(relativePath, workspaceRoot, string.Empty, version) { }
    public WorkspaceDocument(string relativePath, string workspaceRoot, string content, int version = 1)
    {
        // a path that is absolute is the document's own: a document the client opens need not be in the workspace folder.
        // a path that climbs out of the folder (..\Shared\Util.bas) is the file it names: the address a client has it by.
        var path = Path.Combine(workspaceRoot, relativePath);
        Id = new TextDocumentIdentifier(WorkspacePaths.Climbs(relativePath) ? Path.GetFullPath(path) : path);
        Version = version;
        Text = content;

        WorkspaceRoot = workspaceRoot;
        RelativePath = relativePath;
        Projects = [workspaceRoot];
    }

    /// <summary>
    /// A document the client holds that is no file (<c>untitled:Untitled-1</c>): addressed by the URI the client gives it, which is its
    /// <see cref="RelativePath"/> too. It is a module of no project (<see cref="IsLone"/>).
    /// </summary>
    public WorkspaceDocument(Uri documentUri, string content, int version = 1)
    {
        Id = new TextDocumentIdentifier(documentUri);
        Version = version;
        Text = content;

        WorkspaceRoot = string.Empty;
        RelativePath = documentUri.ToString();
        Projects = [];
    }

    /// <summary>
    /// The folder of the project that loaded the document first, which its diagnostics are the ones of: a language server keeps one set of them for a document,
    /// whatever number of projects list it.
    /// </summary>
    public string WorkspaceRoot { get; }
    public string RelativePath { get; }

    /// <summary>
    /// The folders of the projects the document is a module of, <see cref="WorkspaceRoot"/> first: a file that several projects list is one document - one text,
    /// one version, opened once by a client - and a module of each, with a copy of its own as in Visual Basic 6.
    /// </summary>
    public IReadOnlyList<string> Projects { get; init; }

    /// <summary>
    /// Whether the document is a module of no project: one the client opened that no project lists, a file or not. It is a project of its own, which the host
    /// analyzes in a session of its own (<see cref="ProjectRoot"/>).
    /// </summary>
    public bool IsLone => Projects.Count == 0;

    /// <summary>
    /// The language the client says the document is written in: the <c>languageId</c> it opened it with (<strong>LSP 3.17</strong> §TextDocumentItem);
    /// <see langword="null"/> for a document no client has opened. A file's extension says its language: this says the language of a document that is
    /// the source file of no language, as an <c>untitled:</c> buffer is
    /// (<see cref="SDK.Server.Configuration.SdkWorkspaceOptions.AlwaysHasFileLevelStatements"/>).
    /// </summary>
    public string? LanguageId { get; init; }

    /// <summary>
    /// A unique identifier for the document, represented as a URI.
    /// </summary>
    /// <remarks>
    /// The URI of a file is its absolute path on disk, with the <c>file</c> scheme. A document the client holds that is no file is addressed by the URI the client
    /// gives it, of whatever scheme (<strong>LSP 3.17</strong> §URI).
    /// </remarks>
    public TextDocumentIdentifier Id { get; }

    /// <summary>
    /// Whether the document is a file: one that is no file is the client's alone, and no module of the workspace (<see cref="ProjectRoot"/>).
    /// </summary>
    public bool IsFile => Id.Uri.Scheme == Uri.UriSchemeFile;

    /// <summary>
    /// The root the document's module is addressed under (<see cref="SDK.Model.Symbols.SymbolUri.RootOf"/>): the workspace's, or, for a document that is no file
    /// or of a server with no workspace, its own address.
    /// </summary>
    public Uri ProjectRoot => SDK.Model.Symbols.SymbolUri.RootOf(Id.Uri.ToUri(), WorkspaceRoot);
    /// <summary>
    /// Gets the name of the file, without its extension.
    /// </summary>
    public string Name => Path.GetFileNameWithoutExtension(Id.Uri.GetFileSystemPath());
    /// <summary>
    /// Gets the name of the file, including its extension.
    /// </summary>
    public string FileName => $"{Name}{Extension}";
    /// <summary>
    /// Gets the relative path of the file with respect to the workspace root directory.
    /// </summary>
    public string Folder => Path.GetDirectoryName(Id.Uri.GetFileSystemPath()) ?? string.Empty;
    /// <summary>
    /// Gets the file extension.
    /// </summary>
    public string Extension => Path.GetExtension(Id.Uri.GetFileSystemPath()).ToLowerInvariant();

    /// <summary>
    /// The version of the text: the one the client gave it while it has the document open, and which only goes up; a count of the edits the server made to it
    /// otherwise.
    /// </summary>
    /// <remarks>
    /// Whatever is derived from the text - a parse, the symbols and the model of the host, the diagnostics - is of one version of it, and is only as good as that
    /// version is the current one.
    /// </remarks>
    public int Version { get; init; }

    /// <summary>
    /// Whether the text has changes that are not saved: it is not what is on disk.
    /// </summary>
    public bool IsDirty { get; init; }

    /// <summary>
    /// Gets the text content of the document.
    /// </summary>
    /// <remarks>
    /// The text content is only available when the document is in the <c>Loaded</c> or <c>Opened</c> state, and is empty otherwise.
    /// </remarks>
    public string Text { get; init; }

    /// <summary>
    /// The content of the document's companion file, when it is a form module that keeps its designer data in one (a UserForm's <c>.frx</c>,
    /// <see cref="RDCore.SDK.Workspace.Forms.FormDesigner.CompanionOf"/>); empty otherwise, and when the file is missing.
    /// </summary>
    /// <remarks>
    /// Read from disk with the text, unless it is an RDForms form's <c>.xaml</c> that the client has open: it is then that text, or the last one that was a
    /// form while that text is not one. An edit of the module's text keeps it.
    /// </remarks>
    public ReadOnlyMemory<byte> Companion { get; init; }

    /// <summary>
    /// What host document the project says the document's module is the code of (<see cref="RDCoreModule.Super"/>), which makes it a document module
    /// (<see cref="ModuleKinds.Of(DocClassType?, string?, string?)"/>); <see langword="null"/> for any other module, and for a document no project lists as
    /// one.
    /// </summary>
    /// <remarks>
    /// The project's, not the text's: the document service stamps it from what the project lists (<c>IWorkspaceDocumentService.SetDocumentModules</c>), and an
    /// edit of the text keeps it.
    /// </remarks>
    public DocClassType? Super { get; init; }

    /// <summary>
    /// The document with the specified text, an edit the server made: one version later, and with changes that are not saved.
    /// </summary>
    public WorkspaceDocument WithText(string text) => this with { Text = text, Version = Version + 1, IsDirty = true };

    /// <summary>
    /// The document with the specified text, as the client has it at the specified version: with changes that are not saved.
    /// </summary>
    /// <param name="text">The text the client has.</param>
    /// <param name="version">The version the client gives it.</param>
    public WorkspaceDocument WithText(string text, int version) => this with { Text = text, Version = version, IsDirty = true };

    /// <summary>
    /// The document with changes that are saved: what is on disk. The version is the same, for the text is.
    /// </summary>
    public WorkspaceDocument AsSaved() => this with { IsDirty = false };
}
