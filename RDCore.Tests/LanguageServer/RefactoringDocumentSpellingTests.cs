using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Refactoring;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.Parsing;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Runtime.StdLib;
using RDCore.Symbols;
using RDCore.Tests.Runtime.Libraries;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Server.Services;
using RDCore.SDK.Workspace;
using RDCore.Tests.Diagnostics;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// A refactoring is the same whichever way the client writes the address of a document (<strong>LSP 3.17</strong> §URI): <c>file:///C:/</c> as HexIDE does,
/// <c>file:///c:/</c>, or <c>file:///c%3A/</c> as VS Code does name one file. The parse a document first has came back from the parser as JSON, and the
/// text a refactoring edits is parsed again at the address the language server holds for the document: the two are the one document, and the check that no
/// name refers to something else afterwards (<c>BindingCheck</c>) says so.
/// </summary>
[TestClass]
public sealed class RefactoringDocumentSpellingTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-spelling-ws");

    private const string Program = "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\nPublic Sub Main()\r\n    Dim c As Object\r\n    Set c = New Collection\r\n    c.Add 1\r\nEnd Sub\r\n";

    // the address of a file as a client writes it: the drive letter as written, and its colon as is or as %3A.
    internal static Uri Written(string path, string form)
    {
        var text = path.Replace('\\', '/');
        if (text.Length > 1 && text[1] == ':')
        {
            var drive = form.StartsWith("file:///C", StringComparison.Ordinal) ? char.ToUpperInvariant(text[0]) : char.ToLowerInvariant(text[0]);
            text = drive + (form.Contains("%3A", StringComparison.Ordinal) ? "%3A" : ":") + text[2..];
            return new Uri("file:///" + text);
        }

        return new Uri("file://" + text);
    }

    // a parse as the language server has it from the parser: written as JSON and read again.
    private static ModuleParseResult OnTheWire(Uri address, string text)
        => PlatformJsonEnvelope.Of(new ModuleParser().Parse(address, text)).Unwrap<ModuleParseResult>();

    private static (DeclareAsClassService Service, RenameService Rename) Workspace()
    {
        var documents = Substitute.For<IWorkspaceDocumentService>();
        var parsing = Substitute.For<IParsingClientService>();
        documents.WorkspaceRoot.Returns(Root);
        var document = new WorkspaceDocument("Program.bas", Root, Program, version: 3);
        WorkspaceDocument[] all = [document];
        documents.GetAllDocuments().Returns(all);
        documents.IsOpen(Arg.Any<TextDocumentIdentifier>()).Returns(true);
        var uri = document.Id.Uri.ToUri();
        var parse = OnTheWire(uri, ParsingClientService.ModuleSourceOf(document));
        documents.TryGetDocument(uri, out Arg.Any<WorkspaceDocument>()).Returns(call => { call[1] = document; return true; });
        parsing.ParseDocumentAsync(uri, Arg.Any<CancellationToken>()).Returns(Task.FromResult(parse));
        parsing.TryGetCached(uri, document.Version, out Arg.Any<ModuleParseResult>()).Returns(call => { call[2] = parse; return true; });
        parsing.ParseFragmentAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(OnTheWire(call.Arg<Uri>(), call.Arg<string>())));

        var source = new InMemoryLibrarySource(new LibraryDescription { Name = "Lab" });
        var libraries = Substitute.For<IReferencedLibraryService>();
        libraries.SymbolsUnder(Arg.Any<Uri>()).Returns(call => [.. new LibrarySymbolProvider(
            call.Arg<Uri>(), ReferencedLibraries.Load(source, [new LibraryIdentity("Lab")], [StandardLibrary.LibraryName]), true).ProvideSymbols()]);
        var options = Options.Create(new SdkAppOptions { Workspace = new SdkWorkspaceOptions { WorkspaceUri = Root, Language = "vba" } });
        var rename = new RenameService(
            documents, parsing, OneProject.Composer(documents, parsing, libraries, options), libraries, options, NullLogger<RenameService>.Instance,
            OneProject.Registry());
        return (new DeclareAsClassService(rename, parsing), rename);
    }

    [TestMethod]
    [DataRow("file:///C:/", DisplayName = "file:///C:/")]
    [DataRow("file:///c:/", DisplayName = "file:///c:/")]
    [DataRow("file:///c%3A/", DisplayName = "file:///c%3A/")]
    public async Task DeclareAsClass_IsTheSame_WhicheverWayTheClientWritesTheAddress(string form)
    {
        var (service, rename) = Workspace();
        var request = Written(Path.Combine(Root, "Program.bas"), form);
        var module = (await rename.ComposeAsync(CancellationToken.None))!.ModulesOf(request).Single();
        Console.WriteLine($"SPELLING form={form} request={request.AbsoluteUri} held={module.Document.Id.Uri.ToUri().AbsoluteUri} written={module.WrittenIn.AbsoluteUri}");

        var answer = await service.DeclareAsync(request, new SourceRange(3, 9, 3, 9), CancellationToken.None);

        Assert.IsNull(answer.Refusal, answer.Refusal);
        Assert.IsNotNull(answer.Edits);
    }
}
