using Microsoft.Extensions.Logging.Abstractions;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.LanguageServer.Workspace.States;
using System.IO.Abstractions.TestingHelpers;
using Range = OmniSharp.Extensions.LanguageServer.Protocol.Models.Range;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// <strong>LSP 3.17</strong> §Text Document Synchronization: while a client has a document open its text is the client's, and the server follows its versions.
/// </summary>
[TestClass]
public sealed class WorkspaceDocumentLifecycleTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-lifecycle-ws");

    private readonly MockFileSystem _files = new();
    private readonly DocumentStateProvider _state = new(NullLogger<DocumentStateProvider>.Instance);

    private WorkspaceDocumentService Sut()
    {
        var service = new WorkspaceDocumentService(_state, NullLogger<WorkspaceDocumentService>.Instance, _files.Path, _files.File);
        service.Initialize(Root);
        return service;
    }

    private static Uri UriOf(string name) => new(Path.Combine(Root, name));

    private static TextDocumentContentChangeEvent Full(string text) => new() { Text = text };

    private static TextDocumentContentChangeEvent Edit(int line, int start, int end, string text)
        => new() { Range = new Range(new Position(line, start), new Position(line, end)), Text = text };

    private static DocumentState StateOf(DocumentStateProvider state, Uri uri) => state.GetCurrentState(new TextDocumentIdentifier(uri));

    // ---- a renamed file's companion ----

    [TestMethod]
    [DataRow("Form1.rdform", false, false, DisplayName = "ported: the .frx is not the .rdform's")]
    [DataRow("Form1.rdform", true, false, DisplayName = "ported, and open at its new path")]
    [DataRow("Renamed.frm", false, true, DisplayName = "renamed: the .frx goes with it")]
    [DataRow("Renamed.frm", true, true, DisplayName = "renamed, and open at its new path")]
    public async Task AMovedForm_KeepsItsCompanion_OnlyWhileItsExtensionIsTheSame(string newName, bool openThere, bool kept)
    {
        const string form = "VERSION 5.00\r\nBegin {C62A69F0-16DC-11CE-9E98-00AA00574A4F} Form1 \r\n   OleObjectBlob   =   \"Form1.frx\":0000\r\nEnd\r\n";
        _files.AddFile(Path.Combine(Root, "Form1.frm"), new MockFileData(form));
        _files.AddFile(Path.Combine(Root, "Form1.frx"), new MockFileData([1, 2, 3]));
        var sut = Sut();
        var id = new TextDocumentIdentifier(UriOf("Form1.frm"));
        var moved = new TextDocumentIdentifier(UriOf(newName));
        _state.Initialize([id]);
        await sut.TryLoadAsync(id);
        if (openThere)
        {
            // the client opens the new path before it says the file was renamed, and the old companion is not there to be read with it.
            _files.RemoveFile(Path.Combine(Root, "Form1.frx"));
            sut.Open(moved.Uri.ToUri(), newName.EndsWith(".frm", StringComparison.Ordinal) ? form : "Option Explicit\r\n", version: 1);
        }

        Assert.IsTrue(sut.Move(id, moved));

        Assert.IsTrue(sut.TryGetDocument(moved.Uri.ToUri(), out var document));
        CollectionAssert.AreEqual(kept ? new byte[] { 1, 2, 3 } : [], document.Companion.ToArray());
    }

    // ---- an open document whose file is gone ----

    private async Task<(WorkspaceDocumentService Sut, TextDocumentIdentifier Id)> OpenAndGoneAsync()
    {
        _files.AddFile(Path.Combine(Root, "Mod1.bas"), new MockFileData("on disk"));
        var sut = Sut();
        var id = new TextDocumentIdentifier(UriOf("Mod1.bas"));
        _state.Initialize([id]);
        await sut.TryLoadAsync(id);
        sut.Open(id.Uri.ToUri(), "the client's", version: 2);
        _files.RemoveFile(Path.Combine(Root, "Mod1.bas"));
        sut.Leave(id, Root);
        Assert.IsFalse(sut.TryGetDocument(id.Uri.ToUri(), out _));
        return (sut, id);
    }

    [TestMethod]
    public async Task AnOpenDocumentWhoseFileIsGone_IsADocumentAgain_OnceItIsSaved()
    {
        var (sut, id) = await OpenAndGoneAsync();

        Assert.IsTrue(sut.Saved(id.Uri.ToUri(), null));

        Assert.IsTrue(sut.TryGetDocument(id.Uri.ToUri(), out var document));
        Assert.AreEqual("the client's", document.Text);
        Assert.IsTrue(document.IsLone);
    }

    [TestMethod]
    public async Task AnOpenDocumentWhoseFileIsGone_IsNothingAnyMore_OnceItIsClosed()
    {
        var (sut, id) = await OpenAndGoneAsync();

        Assert.IsNull(await sut.CloseAsync(id.Uri.ToUri()));

        Assert.IsFalse(_state.IsTracked(id));
        Assert.AreEqual(DocumentChangeOutcome.NotOpen, sut.Change(id.Uri.ToUri(), 3, [Full("late")]));
    }

    [TestMethod]
    public async Task AnOpenDocumentWhoseFileIsGone_IsWhatTheClientOpensThereNext()
    {
        var (sut, id) = await OpenAndGoneAsync();

        sut.Open(id.Uri.ToUri(), "opened again", version: 1);

        Assert.AreEqual(DocumentChangeOutcome.Applied, sut.Change(id.Uri.ToUri(), 2, [Full("edited")]));
        Assert.IsTrue(sut.TryGetDocument(id.Uri.ToUri(), out var document));
        Assert.AreEqual("edited", document.Text);
        Assert.IsFalse(document.IsLone);
    }

    // a project that is not the workspace's first moves its documents (Move): the one the client keeps open at the old path is set aside as well.
    [TestMethod]
    public async Task AMovedDocument_ThatIsOpenAtBothPaths_IsTheOneOfTheNewPath_AndOfTheOldOneWhenItIsMovedBack()
    {
        _files.AddFile(Path.Combine(Root, "Mod1.bas"), new MockFileData("on disk"));
        var sut = Sut();
        var id = new TextDocumentIdentifier(UriOf("Mod1.bas"));
        var moved = new TextDocumentIdentifier(UriOf("Mod2.bas"));
        _state.Initialize([id]);
        await sut.TryLoadAsync(id);
        sut.Open(id.Uri.ToUri(), "old path", version: 7);
        sut.Open(moved.Uri.ToUri(), "new path", version: 1);

        Assert.IsTrue(sut.Move(id, moved));
        Assert.IsFalse(sut.TryGetDocument(id.Uri.ToUri(), out _));

        Assert.AreEqual(DocumentChangeOutcome.Applied, sut.Change(id.Uri.ToUri(), 8, [Full("undone")]));
        Assert.IsTrue(sut.Move(moved, id));
        Assert.IsTrue(sut.TryGetDocument(id.Uri.ToUri(), out var document));
        Assert.AreEqual("undone", document.Text);
        Assert.IsFalse(document.IsLone);
        Assert.IsFalse(sut.TryGetDocument(moved.Uri.ToUri(), out _));
    }

    // ---- didOpen ----

    [TestMethod]
    public void AnOpenedDocument_IsTrackedWithTheTextAndTheVersionTheClientGave()
    {
        var sut = Sut();

        var document = sut.Open(UriOf("Mod1.bas"), "Sub Foo()\r\nEnd Sub", version: 7);

        Assert.AreEqual(7, document.Version);
        Assert.IsFalse(document.IsDirty, "what the editor opens is what is on disk");
        Assert.IsTrue(sut.TryGetDocument(UriOf("Mod1.bas"), out var found));
        Assert.AreEqual("Sub Foo()\r\nEnd Sub", found.Text);
        Assert.IsInstanceOfType<OpenedDocumentState>(StateOf(_state, UriOf("Mod1.bas")));
    }

    // a workspace that could not be loaded (a project file that is not JSON) leaves no root: what the client opens is a document all the same, addressed by
    // its own path, where it used to fail with "The path is empty (relativeTo)".
    [TestMethod]
    public void ADocument_OpenedWhenNoWorkspaceWasLoaded_IsOpenedAllTheSame()
    {
        var sut = new WorkspaceDocumentService(_state, NullLogger<WorkspaceDocumentService>.Instance, _files.Path, _files.File);

        var document = sut.Open(UriOf("Mod1.bas"), "Sub Foo()\r\nEnd Sub", version: 1);

        Assert.IsTrue(sut.TryGetDocument(UriOf("Mod1.bas"), out var found));
        Assert.AreEqual("Sub Foo()\r\nEnd Sub", found.Text);
        Assert.AreEqual(1, document.Version);
    }

    [TestMethod]
    public void ADocumentThatIsNotInTheWorkspaceFolder_IsOpenedAllTheSame()
    {
        var elsewhere = new Uri(Path.Combine(Path.GetTempPath(), "somewhere-else", "Loose.rdc"));
        var sut = Sut();
        sut.Initialize(Root);

        sut.Open(elsewhere, "PRINT 1", version: 1);

        Assert.IsTrue(sut.TryGetDocument(elsewhere, out var found));
        Assert.AreEqual("PRINT 1", found.Text);
    }

    // LSP 3.17 §URI: a document's URI need not be a file's. One that is not is the client's, addressed by the URI it gives, and no module of the workspace.
    private static readonly Uri Untitled = new("untitled:Untitled-1");

    [TestMethod]
    public void ADocumentThatIsNoFile_IsTheURIOfTheClient()
    {
        var sut = Sut();

        sut.Open(Untitled, "Sub Foo()\r\nEnd Sub", version: 1);

        Assert.IsTrue(sut.TryGetDocument(Untitled, out var found));
        Assert.AreEqual(Untitled, found.Id.Uri.ToUri(), "what is published for it is published at the address the client knows it by");
        Assert.IsFalse(found.IsFile);
        Assert.AreEqual(Untitled, found.ProjectRoot, "a project of its own");
        Assert.IsTrue(sut.TryGetModule(Untitled, out _), "its text is code");
        Assert.IsEmpty(sut.GetAllDocuments(), "no module of the workspace");
    }

    [TestMethod]
    public async Task ADocumentThatIsNoFile_IsGoneOnceClosed_AndNothingIsReadFromDisk()
    {
        _files.AddFile("Untitled-1", new MockFileData("not the client's"));
        var sut = Sut();
        sut.Open(Untitled, "Sub Foo()\r\nEnd Sub", version: 1);

        Assert.IsNull(await sut.CloseAsync(Untitled));
        Assert.IsFalse(sut.TryGetDocument(Untitled, out _));
    }

    // VS Code writes a drive's colon escaped (file:///c%3A/...): the address is the document's, however it is spelled.
    [TestMethod]
    public void ADocument_IsFound_HoweverItsAddressIsSpelled()
    {
        var sut = Sut();
        var plain = UriOf("Mod(1).bas");
        var escaped = new Uri(plain.AbsoluteUri.Replace("Mod(1)", "Mod%281%29", StringComparison.Ordinal));
        Assert.AreNotEqual(plain, escaped, "a Uri compares the spelling");

        sut.Open(escaped, "Sub Foo()\r\nEnd Sub", version: 1);

        Assert.IsTrue(sut.TryGetDocument(plain, out var found));
        Assert.IsTrue(sut.TryGetDocument(escaped, out _));
        Assert.AreEqual("Mod(1)", found.Name);
        Assert.AreEqual("Mod(1).bas", found.RelativePath);
    }

    [TestMethod]
    public async Task ADocumentThatWasMissing_IsOpenedWithTheTextOfTheClient()
    {
        var sut = Sut();
        sut.Initialize(Root);
        var id = new TextDocumentIdentifier(UriOf("Gone.bas"));
        _state.Initialize([id]);
        await sut.TryLoadAsync(id);
        Assert.IsInstanceOfType<MissingDocumentState>(StateOf(_state, UriOf("Gone.bas")));

        sut.Open(UriOf("Gone.bas"), "Sub Back()\r\nEnd Sub", version: 1);

        Assert.IsInstanceOfType<OpenedDocumentState>(StateOf(_state, UriOf("Gone.bas")));
        Assert.IsTrue(sut.TryGetDocument(UriOf("Gone.bas"), out var found));
        Assert.AreEqual("Sub Back()\r\nEnd Sub", found.Text);
    }

    // ---- didChange ----

    [TestMethod]
    public void TheWholeText_ReplacesTheText()
    {
        var sut = Sut();
        sut.Open(UriOf("Mod1.bas"), "old", 1);

        var outcome = sut.Change(UriOf("Mod1.bas"), 2, [Full("new")]);

        Assert.AreEqual(DocumentChangeOutcome.Applied, outcome);
        sut.TryGetDocument(UriOf("Mod1.bas"), out var found);
        Assert.AreEqual("new", found.Text);
        Assert.AreEqual(2, found.Version);
        Assert.IsTrue(found.IsDirty);
    }

    [TestMethod]
    public void IncrementalEdits_AreAppliedInOrder_EachToWhatTheOneBeforeLeft()
    {
        var sut = Sut();
        sut.Open(UriOf("Mod1.bas"), "Sub Foo()\r\nEnd Sub", 1);

        // Foo -> Bar, and then the Bar that is there now -> Baz.
        sut.Change(UriOf("Mod1.bas"), 2, [Edit(0, 4, 7, "Bar"), Edit(0, 4, 7, "Baz")]);

        sut.TryGetDocument(UriOf("Mod1.bas"), out var found);
        Assert.AreEqual("Sub Baz()\r\nEnd Sub", found.Text);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public void AVersionThatIsNotLater_IsOutOfDate_AndLeavesTheDocumentAlone(int version)
    {
        var sut = Sut();
        sut.Open(UriOf("Mod1.bas"), "kept", 2);

        var outcome = sut.Change(UriOf("Mod1.bas"), version, [Full("stale")]);

        Assert.AreEqual(DocumentChangeOutcome.OutOfDate, outcome);
        sut.TryGetDocument(UriOf("Mod1.bas"), out var found);
        Assert.AreEqual("kept", found.Text);
        Assert.AreEqual(2, found.Version);
    }

    [TestMethod]
    public void AChangeToADocumentThatIsNotOpen_IsIgnored()
        => Assert.AreEqual(DocumentChangeOutcome.NotOpen, Sut().Change(UriOf("Nope.bas"), 2, [Full("x")]));

    [TestMethod]
    public void TheVersionsOfTheClient_AreKeptAsTheyAre_NotCounted()
    {
        var sut = Sut();
        sut.Open(UriOf("Mod1.bas"), "a", 10);

        sut.Change(UriOf("Mod1.bas"), 15, [Full("b")]);

        sut.TryGetDocument(UriOf("Mod1.bas"), out var found);
        Assert.AreEqual(15, found.Version);
    }

    // ---- didSave ----

    [TestMethod]
    public void WhenTheClientSaves_TheChangesAreNotUnsavedAnyMore_AndTheVersionIsTheSame()
    {
        var sut = Sut();
        sut.Open(UriOf("Mod1.bas"), "a", 1);
        sut.Change(UriOf("Mod1.bas"), 2, [Full("b")]);

        Assert.IsTrue(sut.Saved(UriOf("Mod1.bas"), text: null));

        sut.TryGetDocument(UriOf("Mod1.bas"), out var found);
        Assert.IsFalse(found.IsDirty);
        Assert.AreEqual(2, found.Version);
        Assert.AreEqual("b", found.Text);
    }

    [TestMethod]
    public void TheTextTheClientSaves_WhenItSaysWhatItIs_IsTheTextOfTheDocument()
    {
        var sut = Sut();
        sut.Open(UriOf("Mod1.bas"), "a", 1);

        sut.Saved(UriOf("Mod1.bas"), "saved text");

        sut.TryGetDocument(UriOf("Mod1.bas"), out var found);
        Assert.AreEqual("saved text", found.Text);
        Assert.IsFalse(found.IsDirty);
    }

    [TestMethod]
    public void ASaveOfADocumentThatIsNotThere_IsNotOne()
        => Assert.IsFalse(Sut().Saved(UriOf("Nope.bas"), null));

    // ---- didClose ----

    [TestMethod]
    public async Task ADocumentThatIsAFile_IsWhatIsOnDiskOnceTheClientClosesIt_AtALaterVersion()
    {
        var path = Path.Combine(Root, "Mod1.bas");
        _files.AddFile(path, new MockFileData("on disk"));
        var sut = Sut();
        sut.Initialize(Root);
        sut.Open(UriOf("Mod1.bas"), "unsaved edits", 1);
        sut.Change(UriOf("Mod1.bas"), 2, [Full("more unsaved edits")]);

        var closed = await sut.CloseAsync(UriOf("Mod1.bas"));

        Assert.IsNotNull(closed);
        Assert.AreEqual("on disk", closed.Text);
        Assert.AreEqual(3, closed.Version, "what was derived from the text of the client has to be derived again");
        Assert.IsFalse(closed.IsDirty);
        Assert.IsInstanceOfType<LoadedDocumentState>(StateOf(_state, UriOf("Mod1.bas")));
    }

    [TestMethod]
    public async Task ADocumentFromOutsideTheWorkspace_IsNotTrackedOnceTheClientClosesIt_ThoughItIsAFile()
    {
        // the workspace has no claim on it: it is addressed by its own path, and is the client's.
        var elsewhere = new Uri(Path.Combine(Path.GetTempPath(), "rdcore-elsewhere", "Program1.rdc"));
        _files.AddFile(elsewhere.LocalPath, new MockFileData("on disk"));
        var sut = Sut();
        sut.Open(elsewhere, "the client's text", 1);

        var closed = await sut.CloseAsync(elsewhere);

        Assert.IsNull(closed);
        Assert.IsFalse(sut.TryGetDocument(elsewhere, out _));
        Assert.IsFalse(_state.IsTracked(new TextDocumentIdentifier(elsewhere)));
    }

    [TestMethod]
    public async Task ADocumentThatIsNotAFile_IsNotTrackedOnceTheClientClosesIt()
    {
        var sut = Sut();
        sut.Open(UriOf("Untitled.bas"), "text", 1);

        var closed = await sut.CloseAsync(UriOf("Untitled.bas"));

        Assert.IsNull(closed);
        Assert.IsFalse(sut.TryGetDocument(UriOf("Untitled.bas"), out _));
        Assert.IsFalse(_state.IsTracked(new TextDocumentIdentifier(UriOf("Untitled.bas"))));
    }

    [TestMethod]
    public async Task ADocumentThatIsClosedTwice_IsClosedOnce()
    {
        var sut = Sut();
        sut.Open(UriOf("Untitled.bas"), "text", 1);
        await sut.CloseAsync(UriOf("Untitled.bas"));

        Assert.IsNull(await sut.CloseAsync(UriOf("Untitled.bas")));
    }

    // ---- what the project says of a document ----

    [TestMethod]
    public async Task WhatTheProjectSaysADocumentModuleIs_IsTheDocuments_LoadedBeforeOrAfter_AndAnEditKeepsIt()
    {
        var sut = Sut();
        var sheet = new TextDocumentIdentifier(UriOf("GameSheet.doccls"));
        var book = new TextDocumentIdentifier(UriOf("ThisWorkbook.doccls"));
        _files.AddFile(sheet.Uri.GetFileSystemPath(), new MockFileData("Option Explicit\r\n"));
        _state.Initialize([sheet]);
        await sut.TryLoadAsync(sheet);

        sut.SetDocumentModules(Root, [KeyValuePair.Create(sheet, RDCore.SDK.Workspace.DocClassType.ExcelWorksheet), KeyValuePair.Create(book, RDCore.SDK.Workspace.DocClassType.ExcelWorkbook)]);
        var opened = sut.Open(book.Uri.ToUri(), "Option Explicit\r\n", version: 1);
        sut.Change(book.Uri.ToUri(), 2, [Full("Option Explicit\r\n' edited\r\n")]);

        Assert.IsTrue(sut.TryGetDocument(sheet.Uri.ToUri(), out var loaded));
        Assert.AreEqual(RDCore.SDK.Workspace.DocClassType.ExcelWorksheet, loaded.Super, "a document loaded before the project said it");
        Assert.AreEqual(RDCore.SDK.Workspace.DocClassType.ExcelWorkbook, opened.Super, "a document the client opens after");
        Assert.IsTrue(sut.TryGetDocument(book.Uri.ToUri(), out var edited));
        Assert.AreEqual("Option Explicit\r\n' edited\r\n", edited.Text);
        Assert.AreEqual(RDCore.SDK.Workspace.DocClassType.ExcelWorkbook, edited.Super, "an edit of the text");

        sut.SetDocumentModules(Root, []);
        Assert.IsTrue(sut.TryGetDocument(sheet.Uri.ToUri(), out var unsaid));
        Assert.IsNull(unsaid.Super, "a project that no longer says it");
    }

    [TestMethod]
    public void OfAFileTwoProjectsList_TheProjectThatSaidItFirst_SaysWhatItIs()
    {
        var sut = Sut();
        var shared = new TextDocumentIdentifier(UriOf("Shared.doccls"));

        sut.SetDocumentModules(Root, [KeyValuePair.Create(shared, RDCore.SDK.Workspace.DocClassType.ExcelWorksheet)]);
        sut.SetDocumentModules(Path.Combine(Root, "Other"), [KeyValuePair.Create(shared, RDCore.SDK.Workspace.DocClassType.WordDocument)]);
        sut.SetDocumentModules(Root, [KeyValuePair.Create(shared, RDCore.SDK.Workspace.DocClassType.ExcelWorkbook)]);

        Assert.AreEqual(RDCore.SDK.Workspace.DocClassType.ExcelWorkbook, sut.Open(shared.Uri.ToUri(), string.Empty, version: 1).Super);
    }
}
