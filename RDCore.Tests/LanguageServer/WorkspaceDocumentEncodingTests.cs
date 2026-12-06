using Microsoft.Extensions.Logging.Abstractions;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.LanguageServer.Workspace.States;
using System.IO.Abstractions.TestingHelpers;
using System.Text;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// A module file the language server reads keeps its encoding: a Windows-1252 file is read with its accented letters.
/// </summary>
[TestClass]
public sealed class WorkspaceDocumentEncodingTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-ls-encoding-ws");
    private static readonly string Module = Path.Combine(Root, "Module1.bas");
    private static readonly Encoding Windows1252 = CodePagesEncodingProvider.Instance.GetEncoding(1252)!;

    private const string Text = "Attribute VB_Name = \"Module1\"\r\nPublic Sub Café()\r\nEnd Sub\r\n";

    [TestMethod]
    public async Task AWindows1252Document_IsReadWithItsAccentedLetters()
    {
        var files = new MockFileSystem(new Dictionary<string, MockFileData> { [Module] = new(Windows1252.GetBytes(Text)) });
        var (documents, uri, id) = Workspace(files);

        Assert.IsTrue(await documents.TryLoadAsync(id));
        Assert.IsTrue(documents.TryGetDocument(uri.ToUri(), out var loaded));
        Assert.AreEqual(Text, loaded.Text);
    }

    // the workspace as it is once it has found the module: the module is tracked, and not yet loaded.
    private static (WorkspaceDocumentService Documents, DocumentUri Uri, TextDocumentIdentifier Id) Workspace(MockFileSystem files)
    {
        var state = new DocumentStateProvider(NullLogger<DocumentStateProvider>.Instance);
        var documents = new WorkspaceDocumentService(state, NullLogger<WorkspaceDocumentService>.Instance, files.Path, files.File);
        documents.Initialize(Root);
        var uri = DocumentUri.FromFileSystemPath(Module);
        var id = new TextDocumentIdentifier(uri);
        state.Initialize([id]);
        return (documents, uri, id);
    }
}
