using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.LanguageServer.Navigation;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Refactoring;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.Parsing;
using RDCore.Runtime.LanguageCore.Refactoring;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Runtime.StdLib;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;
using RDCore.Symbols;
using RDCore.Tests.Runtime.Libraries;
using System.Globalization;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// What a hover says a name may hold where its declaration does not say: the subtypes of a <c>Variant</c> local, from the writes that reach the read; the
/// classes of an object, from what the project <c>Set</c>s it to, marked as inferred; and what an undeclared name's uses make it.
/// </summary>
[TestClass]
public sealed class CandidateHoverTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-candidate-hover-ws");

    // a library whose class is created by name.
    private static readonly LibraryDescription Lab = new()
    {
        Name = "Lab",
        Classes =
        [
            new ClassDescription
            {
                Name = "Shelf",
                ProgId = "Lab.Shelf",
                IsCreatable = true,
                Members = [new MemberDescription { Name = "Fill", Kind = RDCore.SDK.Runtime.Libraries.MemberKind.Method }],
            },
        ],
    };

    // each case is a procedure of its own, and each line the hover is asked at is written once.
    private const string Main = """
        Attribute VB_Name = "Main"
        Option Explicit

        Public Sub BothWrites(ByVal Flag As Boolean)
            Dim v As Variant
            If Flag Then v = 1 Else v = "a"
            Debug.Print v + 0
        End Sub

        Public Sub OneReaches()
            Dim w As Variant
            w = 1
            Debug.Print w * 2
            w = "a"
        End Sub

        Public Sub Unknown(ByVal Flag As Boolean, ByVal Given As Variant)
            Dim u As Variant
            If Flag Then u = 1 Else u = Given
            Debug.Print u - 1
        End Sub

        Public Sub Created()
            Dim o As Object
            Set o = CreateObject("Lab.Shelf")
            o.Fill
        End Sub

        Public Sub CreatedVariant()
            Dim c As Variant
            Set c = CreateObject("Lab.Shelf")
            c.Fill
        End Sub

        Public Sub Undeclared()
            Set d = CreateObject("Lab.Shelf")
            d.Fill
        End Sub

        Public Sub Declared()
            Dim n As Long
            n = 1
            Debug.Print n / 2
        End Sub
        """;

    private static Uri Document(string fileName) => DocumentUri.From(Path.Combine(Root, fileName)).ToUri();

    private static RenameService Workspace()
    {
        var documents = Substitute.For<IWorkspaceDocumentService>();
        var parsing = Substitute.For<IParsingClientService>();
        documents.WorkspaceRoot.Returns(Root);
        WorkspaceDocument[] modules = [new("Main.bas", Root, Main, version: 1)];
        documents.GetAllDocuments().Returns(modules);
        foreach (var module in modules)
        {
            var uri = module.Id.Uri.ToUri();
            parsing.ParseDocumentAsync(uri, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new ModuleParser().Parse(uri, ParsingClientService.ModuleSourceOf(module))));
        }

        var source = new InMemoryLibrarySource(Lab);
        var libraries = Substitute.For<IReferencedLibraryService>();
        libraries.SymbolsUnder(Arg.Any<Uri>()).Returns(call
            => [.. new LibrarySymbolProvider(call.Arg<Uri>(), ReferencedLibraries.Load(source, [], [StandardLibrary.LibraryName])).ProvideSymbols()]);
        libraries.DescribedSymbolsOf(Arg.Any<Uri>(), Arg.Any<string>())
            .Returns(call => LibrarySymbolProvider.ReadDescribed(source, call.Arg<Uri>(), call.Arg<string>()));
        var options = Options.Create(new SdkAppOptions { Workspace = new SdkWorkspaceOptions { WorkspaceUri = Root, Language = "vba" } });
        return new RenameService(
            documents, parsing, OneProject.Composer(documents, parsing, libraries, options), libraries, options, NullLogger<RenameService>.Instance,
            OneProject.Registry(),
            librarySource: source);
    }

    // the position of a name of Main, inside the one line that writes the text that holds it.
    private static Position At(string written, string name)
    {
        var lines = Main.ReplaceLineEndings("\n").Split('\n');
        var line = Array.FindIndex(lines, text => text.Contains(written));
        Assert.AreEqual(line, Array.FindLastIndex(lines, text => text.Contains(written)), $"'{written}' is written once");
        var word = System.Text.RegularExpressions.Regex.Match(written, $@"\b{name}\b");
        Assert.IsTrue(word.Success, $"'{name}' is a word of '{written}'");
        return new Position(line, lines[line].IndexOf(written) + word.Index + 1);
    }

    private static async Task<NameCandidate?> CandidatesAsync(string written, string name)
        => (await Workspace().ComposeAsync(CancellationToken.None))!.Hover(Document("Main.bas"), At(written, name))?.Hover.Candidates;

    [TestMethod]
    public async Task AVariantRead_HasTheSubtypesOfTheWritesThatReachIt()
    {
        var found = await CandidatesAsync("Debug.Print v + 0", "v");

        CollectionAssert.AreEquivalent(new[] { "Integer", "String" }, found?.Candidates.ToArray());
        Assert.IsTrue(found!.IsComplete);
        Assert.IsFalse(found.IsInferred, "a subtype is what the code writes, not an inference");
    }

    // the write after the read gives the variable a String, which never reaches the read.
    [TestMethod]
    public async Task AWriteThatDoesNotReachTheRead_IsNotOneOfItsSubtypes()
        => CollectionAssert.AreEqual(new[] { "Integer" }, (await CandidatesAsync("Debug.Print w * 2", "w"))?.Candidates.ToArray());

    [TestMethod]
    public async Task AWriteOfAValueOfNoKnownSubtype_LeavesTheSubtypesOpen()
    {
        var found = await CandidatesAsync("Debug.Print u - 1", "u");

        Assert.IsNotNull(found);
        CollectionAssert.Contains(found.Candidates.ToArray(), "Integer");
        Assert.IsFalse(found.IsComplete);
    }

    [TestMethod]
    [DataRow("o.Fill", "o", DisplayName = "an Object")]
    [DataRow("c.Fill", "c", DisplayName = "a Variant")]
    [DataRow("d.Fill", "d", DisplayName = "a name nothing declares")]
    public async Task AnObjectCreatedByName_IsInferredToBeOfItsLibrarysClass(string written, string name)
    {
        var found = await CandidatesAsync(written, name);

        CollectionAssert.AreEqual(new[] { "Lab.Shelf" }, found?.Candidates.ToArray());
        Assert.IsTrue(found!.IsInferred);
    }

    [TestMethod]
    public async Task ANameOfADeclaredType_HasNoCandidates()
        => Assert.IsNull(await CandidatesAsync("Debug.Print n / 2", "n"));

    [TestMethod]
    public async Task AHoverOverAnUndeclaredName_SaysWhatItIsInferredToBe_AndNoDeclaration()
    {
        var hover = await MarkdownAsync("d.Fill", "d");

        Assert.AreEqual(SymbolTexts.Candidates("d", ["Lab.Shelf"], isComplete: true, isInferred: true, CultureInfo.CurrentUICulture), hover);
    }

    [TestMethod]
    public async Task AHoverOverAnObject_SaysItsDeclaration_ThenWhatItIsInferredToBe()
    {
        var hover = await MarkdownAsync("o.Fill", "o");

        StringAssert.StartsWith(hover, "```vba\nDim o As Object\n```\n\n"
            + SymbolTexts.Candidates("o", ["Lab.Shelf"], isComplete: true, isInferred: true, CultureInfo.CurrentUICulture));
    }

    private static async Task<string> MarkdownAsync(string written, string name)
    {
        var request = new HoverParams { TextDocument = new TextDocumentIdentifier(DocumentUri.From(Document("Main.bas"))), Position = At(written, name) };

        var hover = await new HoverHandler(Workspace()).Handle(request, CancellationToken.None);

        Assert.IsNotNull(hover, $"a hover over {name}");
        return hover.Contents.MarkupContent!.Value;
    }
}
