using Microsoft.Extensions.Logging.Abstractions;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.LanguageServer.Workspace.Services;
using Range = OmniSharp.Extensions.LanguageServer.Protocol.Models.Range;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// The text of an open RDForms form document is the client's: what it opened, with its changes applied, until it is closed.
/// </summary>
[TestClass]
public sealed class OpenFormDocumentsTests
{
    private static readonly string Folder = Path.Combine(Path.GetTempPath(), "rdcore-open-forms-ws");
    private static readonly DocumentUri Document = DocumentUri.From(Path.Combine(Folder, "Board.xaml"));

    private readonly OpenFormDocuments _sut = new(NullLogger<OpenFormDocuments>.Instance);

    private (string Text, int Version)? Held => _sut.Of(Document.GetFileSystemPath());

    private static TextDocumentContentChangeEvent Change(int line, int start, int end, string text) => new() { Range = new Range(line, start, line, end), Text = text };

    [TestMethod]
    public void TheChangesOfANotification_AreAppliedInOrder_EachToTheTextTheOneBeforeLeft()
    {
        _sut.Opened(Document, "ab\ncd\n", 1);

        _sut.Changed(Document, 2, [Change(1, 0, 0, "xy"), Change(1, 1, 3, "-")]);

        Assert.AreEqual(("ab\nx-d\n", 2), Held);
    }

    [TestMethod]
    public void AChangeWithNoRange_IsTheWholeText()
    {
        _sut.Opened(Document, "ab", 1);

        _sut.Changed(Document, 2, [new TextDocumentContentChangeEvent { Text = "new" }]);

        Assert.AreEqual(("new", 2), Held);
    }

    [TestMethod]
    [DataRow(3, DisplayName = "the same version")]
    [DataRow(2, DisplayName = "an earlier version")]
    public void AChangeThatIsNotLater_IsIgnored(int version)
    {
        _sut.Opened(Document, "ab", 3);

        _sut.Changed(Document, version, [new TextDocumentContentChangeEvent { Text = "old" }]);

        Assert.AreEqual(("ab", 3), Held);
    }

    [TestMethod]
    public void AChangeBeforeTheDocumentIsOpened_KeepsNothing()
    {
        _sut.Changed(Document, 2, [new TextDocumentContentChangeEvent { Text = "x" }]);

        Assert.IsNull(Held);
    }

    [TestMethod]
    public void ADocumentThatIsNoFile_IsNotKept()
    {
        var untitled = DocumentUri.From("untitled:" + Document.Path);

        _sut.Opened(untitled, "x", 1);

        Assert.IsNull(_sut.Of(untitled.GetFileSystemPath()));
    }

    [TestMethod]
    public void AUriWithPercentEncodedCharacters_IsFoundByThePathOfTheFile()
    {
        var path = Path.Combine(Folder, "Mon tableau é.xaml");
        var encoded = DocumentUri.From(path).ToString();
        StringAssert.Contains(encoded, "%20");

        _sut.Opened(DocumentUri.From(encoded), "x", 1);

        Assert.AreEqual(("x", 1), _sut.Of(DocumentUri.From(path).GetFileSystemPath()));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public void ADriveLetterInTheOtherCase_IsTheSameFile()
    {
        _sut.Opened(DocumentUri.From("file:///C%3A/ws/Board.xaml"), "x", 1);

        Assert.AreEqual(("x", 1), _sut.Of(DocumentUri.From("file:///c%3A/ws/Board.xaml").GetFileSystemPath()));
    }

    [TestMethod]
    [DataRow("Board.xaml", true)]
    [DataRow("Board.XAML", true)]
    [DataRow("Board.rdform", false)]
    [DataRow("Board.xaml.bas", false)]
    public void AFormDocument_IsKnownByItsExtension(string fileName, bool expected)
        => Assert.AreEqual(expected, OpenFormDocuments.Is(DocumentUri.From(Path.Combine(Folder, fileName))));
}
