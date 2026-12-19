using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.LanguageServer.Diagnostics;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Refactoring;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.Parsing;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Runtime.StdLib;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;
using RDCore.Symbols;
using RDCore.Tests.Cli;
using RDCore.Tests.Runtime.Libraries;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// <c>rdcore/semantics/outline</c>: what a module declares is outlined with the types the project declares (its classes, enumerations and user-defined
/// types), as a description of the same declaration says them, and not only the intrinsic types. An array is written as its declaration writes it: its bounds
/// and its element type (MS-VBAL §5.2.3.1.3, §5.3.1.4).
/// </summary>
[TestClass]
public sealed class SemanticsOutlineTypesTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-outline-types-ws");

    private static readonly string Shape = ModuleWorkspace.ClassModule("Shape",
        "Option Explicit",
        "Public Enum Colour",
        "    Red",
        "End Enum",
        "Private Const GridSize As Long = 3",
        "Private Type TShape",
        "    Tint As Colour",
        "    State(1 To GridSize, 1 To GridSize) As Colour",
        "End Type",
        "Private this As TShape",
        "Private rows() As Shape",
        "Public Function AllRows() As Shape()",
        "End Function",
        "Public Function Grow(ByVal by As Colour, ByVal other As Shape) As Shape",
        "End Function",
        "Public Property Get Size() As Long",
        "End Property");

    private static readonly Uri Uri = new WorkspaceDocument("Shape.cls", Root, Shape, version: 1).Id.Uri.ToUri();

    private static async Task<ModuleOutline> OutlineAsync() => (await Service().OutlineAsync(Uri, CancellationToken.None))!;

    private static SemanticsDescriptionService Service(string name = "Shape.cls", string? text = null)
    {
        var document = new WorkspaceDocument(name, Root, text ?? Shape, version: 1);
        var uri = document.Id.Uri.ToUri();
        var documents = Substitute.For<IWorkspaceDocumentService>();
        documents.WorkspaceRoot.Returns(Root);
        documents.GetAllDocuments().Returns([document]);
        documents.TryGetDocument(uri, out Arg.Any<WorkspaceDocument>()).Returns(call => { call[1] = document; return true; });
        documents.TryGetModule(uri, out Arg.Any<WorkspaceDocument>()).Returns(call => { call[1] = document; return true; });
        var parsing = Substitute.For<IParsingClientService>();
        parsing.ParseDocumentAsync(uri, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new ModuleParser().Parse(uri, ParsingClientService.ModuleSourceOf(document))));
        var libraries = Substitute.For<IReferencedLibraryService>();
        var standard = ReferencedLibraries.Load(new InMemoryLibrarySource(), [], [StandardLibrary.LibraryName]);
        libraries.SymbolsUnder(Arg.Any<Uri>()).Returns(call => [.. new LibrarySymbolProvider(call.Arg<Uri>(), standard, true).ProvideSymbols()]);
        var options = Options.Create(new SdkAppOptions { Workspace = new SdkWorkspaceOptions { WorkspaceUri = Root, Language = "vba" } });
        var workspace = new RenameService(
            documents, parsing, OneProject.Composer(documents, parsing, libraries, options), libraries, options, NullLogger<RenameService>.Instance,
            OneProject.Registry());
        return new SemanticsDescriptionService(
            workspace, Substitute.For<IDocumentDiagnosticsService>(), documents, parsing, new IntrinsicSymbolResolver(), options);
    }

    [TestMethod]
    [DataRow("Grow", "Public Function Grow(ByVal by As Colour, ByVal other As Shape) As Shape", "Shape", DisplayName = "a function of the project's types")]
    [DataRow("this", "Private this As TShape", "TShape", DisplayName = "a variable of a user-defined type of the module")]
    [DataRow("Size", "Public Property Get Size() As Long", "Long", DisplayName = "a property of an intrinsic type")]
    public async Task AMember_IsOutlinedWithTheTypesItIsDeclaredWith(string name, string declaration, string declaredType)
    {
        var entry = (await OutlineAsync()).Entries.Single(each => each.Name == name);

        Assert.AreEqual(declaration, entry.Declaration);
        Assert.AreEqual(declaredType, entry.DeclaredType);
    }

    [TestMethod]
    [DataRow("Tint", "Tint As Colour", DisplayName = "a field of an Enum of the module")]
    [DataRow("State", "State(1 To GridSize, 1 To GridSize) As Colour", DisplayName = "a fixed-size array field of an Enum of the module, by its bounds")]
    public async Task AMemberOfAUserDefinedType_IsOutlinedWithItsType(string name, string declaration)
    {
        var type = (await OutlineAsync()).Entries.Single(each => each.Name == "TShape");

        Assert.AreEqual(declaration, type.Children.Single(each => each.Name == name).Declaration);
    }

    [TestMethod]
    [DataRow("rows", "Private rows() As Shape", DisplayName = "a dynamic array of a class of the project")]
    [DataRow("AllRows", "Public Function AllRows() As Shape()", DisplayName = "a function that returns an array of a class of the project")]
    public async Task AnArray_IsOutlinedByItsBoundsAndItsElementType(string name, string declaration)
    {
        var entry = (await OutlineAsync()).Entries.Single(each => each.Name == name);

        Assert.IsTrue(entry.IsArray, "the premise: its declared type is an array");
        Assert.AreEqual(declaration, entry.Declaration);
    }

    // describe_at and outline say one declaration the same way: what the outline writes is what a description of it at its name writes.
    [TestMethod]
    public async Task AnArrayMemberOfAUserDefinedType_IsDescribedAsItIsOutlined()
    {
        var service = Service();
        var lines = Shape.Split("\r\n");
        var line = Array.FindIndex(lines, text => text.TrimStart().StartsWith("State(", StringComparison.Ordinal));
        var at = new Position(line, lines[line].IndexOf("State", StringComparison.Ordinal) + 1);

        var described = await service.DescribeAsync(Uri, at, CancellationToken.None);
        var outlined = (await service.OutlineAsync(Uri, CancellationToken.None))!.Entries.Single(each => each.Name == "TShape").Children
            .Single(each => each.Name == "State");

        Assert.AreEqual("State", described.Symbol?.Name, "the premise: the position is the field's name");
        Assert.AreEqual(outlined.Declaration, described.Symbol!.Declaration);
    }

    [TestMethod]
    public async Task AUserFormWithoutItsFrx_IsOutlinedAsAFormWithADesigner()
    {
        const string form = "VERSION 5.00\r\nBegin {C62A69F0-16DC-11CE-9E98-00AA00574A4F} Form1 \r\n   OleObjectBlob   =   \"Form1.frx\":0000\r\nEnd\r\n" +
                            "Attribute VB_Name = \"Form1\"\r\nOption Explicit\r\nPrivate Sub UserForm_Click()\r\nEnd Sub\r\n";
        var document = new WorkspaceDocument("Form1.frm", Root, form, version: 1);

        var outline = await Service("Form1.frm", form).OutlineAsync(document.Id.Uri.ToUri(), CancellationToken.None);

        Assert.IsTrue(outline!.HasDesigner);
    }
}
