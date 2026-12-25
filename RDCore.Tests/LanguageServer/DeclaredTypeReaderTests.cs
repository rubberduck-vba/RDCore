using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.LanguageServer.Completion;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Refactoring;
using RDCore.LanguageServer.Services.Refactoring;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.Parsing;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Runtime.StdLib;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;
using RDCore.Symbols;
using RDCore.Tests.Runtime.Libraries;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// What an editor feature reads of a class it reaches through the type of an <c>As</c> clause, with the workspace composed from the modules' text.
/// </summary>
[TestClass]
public sealed class DeclaredTypeReaderTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-declared-type-readers-ws");

    private readonly IWorkspaceDocumentService _documents = Substitute.For<IWorkspaceDocumentService>();
    private readonly IParsingClientService _parsing = Substitute.For<IParsingClientService>();
    private readonly IWorkspaceProjects _projects = OneProject.Registry();

    private const string ClassHeader = "VERSION 1.0 CLASS\r\nBEGIN\r\n  MultiUse = -1  'True\r\nEND\r\n";

    // a class that names itself.
    private static readonly (string File, string Text) Widget = ("Widget.cls", ClassHeader +
        "Attribute VB_Name = \"Widget\"\r\nPublic Sub Grow()\r\nEnd Sub\r\nPublic Function Again() As Widget\r\nEnd Function\r\n"
        + "Public Sub Resize(ByVal factor As Long)\r\nEnd Sub\r\n");

    // two classes that name each other.
    private static readonly (string File, string Text) Gear = ("Gear.cls", ClassHeader +
        "Attribute VB_Name = \"Gear\"\r\nPublic Property Get Cog() As Cog\r\nEnd Property\r\nPublic Sub Spin()\r\nEnd Sub\r\n");

    private static readonly (string File, string Text) Cog = ("Cog.cls", ClassHeader +
        "Attribute VB_Name = \"Cog\"\r\nPublic Property Get Gear() As Gear\r\nEnd Property\r\nPublic Sub Turn()\r\nEnd Sub\r\n");

    // completion after `o.` of an Object lists the members of the classes the code Sets it to objects of: here, the class a declaration names.
    [TestMethod]
    [DataRow("Dim w As Widget", "Set o = w", "Grow", false, DisplayName = "a variable of a class")]
    [DataRow("Dim w As Widget", "Set o = w", "Grow", true, DisplayName = "a variable of a class listed after the module")]
    [DataRow("Dim w As Widget", "Set o = w.Again", "Grow", false, DisplayName = "a member of a class that names itself")]
    [DataRow("Dim g As Gear", "Set o = g.Cog", "Turn", false, DisplayName = "a member of one of two classes that name each other")]
    [DataRow("Dim c As Cog", "Set o = c.Gear", "Spin", false, DisplayName = "a member of the other of the two")]
    public async Task AnObjectSetToAValueDeclaredAsAClass_IsOfferedTheClasssMembers(string declaration, string set, string member, bool mainFirst)
    {
        var main = $"Attribute VB_Name = \"Main\"\r\nPublic Sub Run()\r\n    {declaration}\r\n    Dim o As Object\r\n    {set}\r\n    o.|\r\nEnd Sub\r\n";

        CollectionAssert.Contains(await LabelsAsync(main, mainFirst, Widget, Gear, Cog), member);
    }

    [TestMethod]
    public async Task AnObjectSetToAValueDeclaredAsAReferencedProjectsClass_IsOfferedTheClasssMembers()
    {
        var otherRoot = Path.Combine(Path.GetTempPath(), "rdcore-declared-type-readers-other");
        var gadget = new WorkspaceDocument("Gadget.cls", otherRoot, ClassHeader +
            "Attribute VB_Name = \"Gadget\"\r\nAttribute VB_Exposed = True\r\nPublic Sub Grow()\r\nEnd Sub\r\n");
        var main = new WorkspaceDocument("Main.bas", Root, "Attribute VB_Name = \"Main\"\r\nPublic Sub Run()\r\n    Dim w As Other.Gadget\r\n"
            + "    Dim o As Object\r\n    Set o = w\r\n    o.\r\nEnd Sub\r\n");
        var primary = new RDCoreProject { Name = "Main", References = [new RDCoreReference { Name = "Other", IsProject = true }] };
        _projects.Projects.Returns(
        [
            new WorkspaceProject(Root, new ProjectFile(Root, primary)),
            new WorkspaceProject(otherRoot, new ProjectFile(otherRoot, new RDCoreProject { Name = "Other" })),
        ]);
        _documents.GetProjectDocuments(otherRoot).Returns([gadget]);
        HasDocuments([main, gadget]);

        var list = await Sut(LibrarySymbolProvider.Load(new InMemoryLibrarySource(), primary))
            .CompleteDocumentAsync(main.Id.Uri.ToUri(), new Position(5, 6), CancellationToken.None);

        CollectionAssert.Contains(list.Items.Select(item => item.Label).ToArray(), "Grow");
    }

    [TestMethod]
    [DataRow(false, DisplayName = "the class listed before the module")]
    [DataRow(true, DisplayName = "the class listed after the module")]
    public async Task AnArgumentOfAMemberOfAVariableDeclaredAsAClass_IsHintedWithItsParametersName(bool mainFirst)
    {
        var main = new WorkspaceDocument("Main.bas", Root, "Attribute VB_Name = \"Main\"\r\nPublic Sub Run()\r\n    Dim w As Widget\r\n    w.Resize 2\r\nEnd Sub\r\n");
        var widget = new WorkspaceDocument(Widget.File, Root, Widget.Text);
        HasDocuments(mainFirst ? [main, widget] : [widget, main]);
        foreach (var document in new[] { main, widget })
        {
            var uri = document.Id.Uri.ToUri();
            _parsing.ParseDocumentAsync(uri, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new ModuleParser().Parse(uri, ParsingClientService.ModuleSourceOf(document))));
        }

        var libraries = Libraries(ReferencedLibraries.Load(new InMemoryLibrarySource(), [], [StandardLibrary.LibraryName]));
        var options = Vba();
        var handler = new InlayHintHandler(new RenameService(_documents, _parsing, OneProject.Composer(_documents, _parsing, libraries, options, _projects),
            libraries, options, NullLogger<RenameService>.Instance, _projects), options);

        var hints = await handler.Handle(new InlayHintParams
        {
            TextDocument = new TextDocumentIdentifier(main.Id.Uri),
            Range = new OmniSharp.Extensions.LanguageServer.Protocol.Models.Range(0, 0, 5, 0),
        }, CancellationToken.None);

        CollectionAssert.Contains(hints!.Select(hint => hint.Label.String).ToArray(), "[factor:]");
    }

    // the labels of the list at the `|` of the module Main, in a workspace of it and the classes.
    private async Task<string[]> LabelsAsync(string main, bool mainFirst, params (string File, string Text)[] classes)
    {
        var lines = main.Split("\r\n");
        var line = Array.FindIndex(lines, text => text.Contains('|'));
        var position = new Position(line, lines[line].IndexOf('|'));
        var source = main.Replace("|", string.Empty);

        var mainDocument = ("Main.bas", source);
        Has(mainFirst ? [mainDocument, .. classes] : [.. classes, mainDocument]);
        var list = await Sut().CompleteFragmentAsync("Main", source, position, CancellationToken.None);
        return [.. list.Items.Select(item => item.Label)];
    }

    private void Has(IEnumerable<(string File, string Text)> modules)
        => HasDocuments([.. modules.Select(module => new WorkspaceDocument(module.File, Root, module.Text))]);

    private void HasDocuments(WorkspaceDocument[] documents)
    {
        _parsing.ParseFragmentAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(new ModuleParser().Parse(call.Arg<Uri>(), call.Arg<string>())));

        _documents.WorkspaceRoot.Returns(Root);
        _documents.GetAllDocuments().Returns(documents);
        foreach (var document in documents)
        {
            var uri = document.Id.Uri.ToUri();
            _documents.TryGetDocument(uri, out Arg.Any<WorkspaceDocument>()).Returns(call => { call[1] = document; return true; });
            var parse = new ModuleParser().Parse(uri, document.Text);
            _parsing.TryGetCached(uri, out Arg.Any<ModuleParseResult>()).Returns(call => { call[1] = parse; return true; });
        }
    }

    private CompletionService Sut(ReferencedLibraries? referenced = null)
    {
        var source = new InMemoryLibrarySource();
        var libraries = Libraries(referenced ?? ReferencedLibraries.Load(source, [], [StandardLibrary.LibraryName]));
        var options = Vba();
        return new CompletionService(
            _documents, _parsing, OneProject.Composer(_documents, _parsing, libraries, options, _projects), libraries, source, new ClientVerbRegistry(), options,
            NullLogger<CompletionService>.Instance, _projects);
    }

    private static IReferencedLibraryService Libraries(ReferencedLibraries loaded)
    {
        var libraries = Substitute.For<IReferencedLibraryService>();
        libraries.Libraries.Returns(loaded);
        libraries.SymbolsUnder(Arg.Any<Uri>()).Returns(call => [.. new LibrarySymbolProvider(call.Arg<Uri>(), loaded, true).ProvideSymbols()]);
        return libraries;
    }

    private static IOptions<SdkAppOptions> Vba()
        => Options.Create(new SdkAppOptions { Workspace = new SdkWorkspaceOptions { WorkspaceUri = Root, Language = "vba" } });
}
