using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Forms.Xaml;
using RDCore.LanguageServer.Diagnostics;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Refactoring;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.Parsing;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Runtime.StdLib;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Symbols;
using RDCore.Tests.Runtime.Libraries;
using Range = OmniSharp.Extensions.LanguageServer.Protocol.Models.Range;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// A control of a form is declared where the text of the form writes its name: in the document of an RDForms form, or in the designer block of a Visual Basic
/// 6.0 one. The text of a UserForm writes none.
/// </summary>
[TestClass]
public sealed class FormControlNavigationTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-control-navigation-ws");

    private const string Xaml = "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"Board\">\n"
        + "  <Frame Name=\"Box\">\n"
        + "    <TextBox Name=\"Text1\" />\n"
        + "  </Frame>\n"
        + "  <CommandButton Name=\"Choice\" Index=\"0\" />\n"
        + "  <CommandButton Name=\"Choice\" Index=\"1\" />\n"
        + "</Form>\n";

    private const string VisualBasic6 = "VERSION 5.00\r\nBegin VB.Form Board\r\n   Begin VB.Frame Box\r\n      Begin VB.TextBox Text1\r\n      End\r\n   End\r\n"
        + "   Begin VB.CommandButton Choice\r\n      Index = 0\r\n   End\r\n   Begin VB.CommandButton Choice\r\n      Index = 1\r\n   End\r\nEnd\r\n";

    private const string UserForm = "VERSION 5.00\r\nBegin {C62A69F0-16DC-11CE-9E98-00AA00574A4F} Board \r\n   OleObjectBlob   =   \"Board.frx\":0000\r\nEnd\r\n";

    private const string Code = "Attribute VB_Name = \"Board\"\r\nAttribute VB_PredeclaredId = True\r\nOption Explicit\r\n"
        + "Public Sub Work()\r\n    Text1.Tag = 1\r\n    Me.Choice(0).Tag = 2\r\nEnd Sub\r\n";

    private const string Main = "Attribute VB_Name = \"Main\"\r\nPublic Sub Main()\r\n    Board.Text1.Tag = 1\r\nEnd Sub\r\n";

    private readonly IWorkspaceDocumentService _documents = Substitute.For<IWorkspaceDocumentService>();
    private readonly IParsingClientService _parsing = Substitute.For<IParsingClientService>();
    private readonly OpenFormDocuments _openForms = new(NullLogger<OpenFormDocuments>.Instance);

    [ClassInitialize]
    public static void RegisterTheFormReader(TestContext _) => FormDesigner.Register(FormXamlDocumentReader.Instance);

    private static DocumentUri Document(string fileName) => DocumentUri.From(Path.Combine(Root, fileName));

    private static readonly IOptions<SdkAppOptions> Settings
        = Options.Create(new SdkAppOptions { Workspace = new SdkWorkspaceOptions { WorkspaceUri = Root, Language = SupportedLanguages.VB6.Id } });

    private RenameService Service(string formFile, string code, FormDescriptor? designer, ReadOnlyMemory<byte> companion = default)
    {
        var form = new WorkspaceDocument(formFile, Root, code, version: 1) { Companion = companion };
        var main = new WorkspaceDocument("Main.bas", Root, Main, version: 1);
        _documents.WorkspaceRoot.Returns(Root);
        _documents.GetAllDocuments().Returns([form, main]);
        foreach (var document in new[] { form, main })
        {
            var uri = document.Id.Uri.ToUri();
            var parse = new ModuleParser().Parse(uri, ParsingClientService.ModuleSourceOf(document));
            _documents.TryGetDocument(uri, out Arg.Any<WorkspaceDocument>()).Returns(call => { call[1] = document; return true; });
            _parsing.ParseDocumentAsync(uri, Arg.Any<CancellationToken>()).Returns(Task.FromResult(document == form ? parse with { Designer = designer } : parse));
        }

        var libraries = Substitute.For<IReferencedLibraryService>();
        libraries.SymbolsUnder(Arg.Any<Uri>()).Returns(call
            => [.. new LibrarySymbolProvider(call.Arg<Uri>(), ReferencedLibraries.Load(new InMemoryLibrarySource(), [], [StandardLibrary.LibraryName]), true)
                .ProvideSymbols()]);
        return new RenameService(_documents, _parsing, OneProject.Composer(_documents, _parsing, libraries, Settings), libraries, Settings,
            NullLogger<RenameService>.Instance, OneProject.Registry(), openForms: _openForms);
    }

    private RenameService RDFormsForm(string? open = null)
    {
        if (open is not null)
        {
            _openForms.Opened(Document("Board.xaml"), open, 4);
        }

        return Service("Board.rdform", Code, FormXamlDocumentReader.DescriptorOf(Xaml), System.Text.Encoding.UTF8.GetBytes(Xaml));
    }

    // the name in the code, on the line the text is first in.
    private static Position At(string text, string written, string name)
    {
        var lines = text.Split("\r\n");
        var line = Array.FindIndex(lines, each => each.Contains(written, StringComparison.Ordinal));
        return new Position(line, lines[line].IndexOf(name, lines[line].IndexOf(written, StringComparison.Ordinal), StringComparison.Ordinal) + 1);
    }

    private static async Task<(string, Range)[]> DefinitionsAsync(RenameService service, string fileName, Position position)
    {
        var composed = await service.ComposeAsync(CancellationToken.None);
        var links = composed!.Definitions(Document(fileName).ToUri(), position);
        CollectionAssert.AreEqual(
            links.Select(link => (link.TargetUri, link.TargetRange)).ToArray(),
            composed.Declarations(Document(fileName).ToUri(), position).Select(link => (link.TargetUri, link.TargetSelectionRange)).ToArray(),
            "it is declared where it is defined");
        return [.. links.Select(link => (Path.GetFileName(link.TargetUri.GetFileSystemPath()), link.TargetSelectionRange))];
    }

    [TestMethod]
    [DataRow("Text1.Tag", "Text1", 2, 19, DisplayName = "a control in a container")]
    [DataRow("Me.Choice", "Choice", 4, 23, DisplayName = "a control array: its first element")]
    public async Task AControlOfAnRDFormsForm_IsDefinedInTheDocumentOfTheForm(string written, string name, int line, int character)
        => CollectionAssert.AreEqual(
            new[] { ("Board.xaml", new Range(line, character, line, character + name.Length)) },
            await DefinitionsAsync(RDFormsForm(), "Board.rdform", At(Code, written, name)));

    [TestMethod]
    public async Task AControlNamedInAnotherModule_IsDefinedInTheDocumentOfTheForm()
        => CollectionAssert.AreEqual(
            new[] { ("Board.xaml", new Range(2, 19, 2, 24)) }, await DefinitionsAsync(RDFormsForm(), "Main.bas", At(Main, "Board.Text1", "Text1")));

    [TestMethod]
    public async Task AControl_IsDefinedInTheOpenTextOfTheDocument()
        => CollectionAssert.AreEqual(
            new[] { ("Board.xaml", new Range(3, 19, 3, 24)) },
            await DefinitionsAsync(RDFormsForm(open: "<!-- mine -->\n" + Xaml), "Board.rdform", At(Code, "Text1.Tag", "Text1")));

    [TestMethod]
    [DataRow("Text1.Tag", "Text1", 3, 23, DisplayName = "a control in a container")]
    [DataRow("Me.Choice", "Choice", 6, 26, DisplayName = "a control array: its first element")]
    public async Task AControlOfAVisualBasic6Form_IsDefinedInTheDesignerBlockOfItsModule(string written, string name, int line, int character)
    {
        var text = VisualBasic6 + Code;

        CollectionAssert.AreEqual(
            new[] { ("Board.frm", new Range(line, character, line, character + name.Length)) },
            await DefinitionsAsync(Service("Board.frm", text, FormDesigner.Read(text)), "Board.frm", At(text, written, name)));
    }

    // its .frx names it, which is no text: the form's module is where it leads, and the module's first line is no reference to it.
    [TestMethod]
    public async Task AControlOfAUserForm_IsDefinedByTheFormsModule_AndHasNoPlaceAmongItsReferences()
    {
        var text = UserForm + Code;
        var designer = new FormDescriptor("Board", FormDesignerKind.MSForms, new FormControlClass("MSForms", "UserForm", FormDesigner.MSFormsClassId),
            new Dictionary<string, string>(), [new FormControlDescriptor("Text1", new FormControlClass("MSForms", "TextBox"), TabIndex: null, Index: null, [])]);
        var service = Service("Board.frm", text, designer);
        var at = At(text, "Text1.Tag", "Text1");

        CollectionAssert.AreEqual(new[] { ("Board.frm", new Range(0, 0, 0, 0)) }, await DefinitionsAsync(service, "Board.frm", at));
        var (references, _) = (await service.ComposeAsync(CancellationToken.None))!.References(Document("Board.frm").ToUri(), at, includeDeclaration: true);
        Assert.HasCount(2, references);
        Assert.IsFalse(references.Any(reference => reference.Range.Start.Line == 0));
    }

    [TestMethod]
    [DataRow(true, new[] { "Board.xaml 2:19", "Board.rdform 4:4", "Main.bas 2:10" }, DisplayName = "with its declaration")]
    [DataRow(false, new[] { "Board.rdform 4:4", "Main.bas 2:10" }, DisplayName = "without it")]
    public async Task TheReferencesOfAControl_HaveItsDeclaration_WhenItIsAskedFor(bool includeDeclaration, string[] expected)
    {
        var composed = await RDFormsForm().ComposeAsync(CancellationToken.None);

        var (references, _) = composed!.References(Document("Board.rdform").ToUri(), At(Code, "Text1.Tag", "Text1"), includeDeclaration);

        CollectionAssert.AreEquivalent(expected, references.Select(reference
            => $"{Path.GetFileName(reference.Uri.GetFileSystemPath())} {reference.Range.Start.Line}:{reference.Range.Start.Character}").ToArray());
    }

    // the control is a property of the form's class, which the call hierarchy lists.
    [TestMethod]
    public async Task AControlInTheCallHierarchy_IsInTheDocumentOfTheForm()
    {
        var composed = await RDFormsForm().ComposeAsync(CancellationToken.None);

        var located = composed!.Locate(composed.PrepareHierarchy(Document("Board.rdform").ToUri(), At(Code, "Text1.Tag", "Text1"), types: false)!);

        Assert.AreEqual(("Board.xaml", new Range(2, 19, 2, 24)), (Path.GetFileName(located!.Value.Uri.GetFileSystemPath()), located.Value.SelectionRange));
    }

    // the host states the facts of the form's module: its document is no module of it.
    [TestMethod]
    public async Task ADescriptionOfAControl_IsLocatedInTheDocumentOfTheForm_WithTheFactsOfTheFormsModule()
    {
        var diagnostics = Substitute.For<IDocumentDiagnosticsService>();
        var service = new SemanticsDescriptionService(RDFormsForm(), diagnostics, _documents, _parsing, new IntrinsicSymbolResolver(), Settings);

        var described = await service.DescribeAsync(Document("Main.bas").ToUri(), At(Main, "Board.Text1", "Text1"), CancellationToken.None);

        Assert.AreEqual("Text1", described.Symbol?.Name);
        Assert.AreEqual("Board.xaml", Path.GetFileName(described.Symbol!.Location!.Value.Uri.LocalPath));
        Assert.AreEqual(2, described.Symbol.Location.Value.Range.Start.Line);
        await diagnostics.Received().SemanticsAsync(
            Arg.Is<Uri>(uri => uri.AbsoluteUri == Document("Board.rdform").ToUri().AbsoluteUri), Arg.Any<CancellationToken>());
    }
}
