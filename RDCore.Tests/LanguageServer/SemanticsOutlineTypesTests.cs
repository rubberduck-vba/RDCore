using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol;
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
/// types), as a description of the same declaration says them, and not only the intrinsic types.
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
        "Private Type TShape",
        "    Tint As Colour",
        "End Type",
        "Private this As TShape",
        "Public Function Grow(ByVal by As Colour, ByVal other As Shape) As Shape",
        "End Function",
        "Public Property Get Size() As Long",
        "End Property");

    private static async Task<ModuleOutline> OutlineAsync()
    {
        var document = new WorkspaceDocument("Shape.cls", Root, Shape, version: 1);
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
        libraries.SymbolsUnder(Arg.Any<Uri>()).Returns(call => [.. new LibrarySymbolProvider(call.Arg<Uri>(), standard).ProvideSymbols()]);
        var options = Options.Create(new SdkAppOptions { Workspace = new SdkWorkspaceOptions { WorkspaceUri = Root, Language = "vba" } });
        var workspace = new RenameService(
            documents, parsing, OneProject.Composer(documents, parsing, libraries, options), libraries, options, NullLogger<RenameService>.Instance,
            OneProject.Registry());
        var semantics = new SemanticsDescriptionService(
            workspace, Substitute.For<IDocumentDiagnosticsService>(), documents, parsing, new IntrinsicSymbolResolver(), options);

        return (await semantics.OutlineAsync(uri, CancellationToken.None))!;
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
    public async Task AMemberOfAUserDefinedType_IsOutlinedWithItsType()
    {
        var type = (await OutlineAsync()).Entries.Single(each => each.Name == "TShape");

        Assert.AreEqual("Tint As Colour", Assert.ContainsSingle(type.Children).Declaration);
    }
}
