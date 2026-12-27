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
/// classes of an object, from what the project <c>Set</c>s it to, marked as inferred, and the members of those classes it is accessed by; and what an
/// undeclared name's uses make it.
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

        Public Sub Ledger()
            Dim book As Object
            Set book = New Account
            book.Deposit 50
            Debug.Print book.Balance
            book.Withdraw 10
        End Sub

        Public Sub FromDeclared()
            Dim a As Account
            Dim o As Object
            Set o = a
            o.Deposit 1
        End Sub

        Public Sub FromAMember()
            Dim a As Account
            Dim o As Object
            Set o = a.Peer
        End Sub
        """;

    // a class of the workspace, which Main Sets an Object to.
    private const string Account = """
        VERSION 1.0 CLASS
        BEGIN
          MultiUse = -1  'True
        END
        Attribute VB_Name = "Account"
        Option Explicit

        Public Balance As Currency

        Public Sub Deposit(ByVal Amount As Currency)
            Balance = Balance + Amount
        End Sub

        Public Function Peer() As Account
        End Function
        """;

    // a script that Sets a variable to an object of its class block: a script declares no types.
    private const string Ledger = """
        Class Wallet
            Public Cash
            Public Sub Add(ByVal Amount)
                Cash = Cash + Amount
            End Sub
        End Class

        Dim purse
        Set purse = New Wallet
        purse.Add 50
        WScript.Echo purse.Cash
        """;

    private static Uri Document(string fileName) => DocumentUri.From(Path.Combine(Root, fileName)).ToUri();

    private static RenameService Workspace()
    {
        var documents = Substitute.For<IWorkspaceDocumentService>();
        var parsing = Substitute.For<IParsingClientService>();
        documents.WorkspaceRoot.Returns(Root);
        WorkspaceDocument[] modules =
            [new("Main.bas", Root, Main, version: 1), new("Account.cls", Root, Account, version: 1), new("Ledger.vbs", Root, Ledger, version: 1)];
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
            => [.. new LibrarySymbolProvider(call.Arg<Uri>(), ReferencedLibraries.Load(source, [], [StandardLibrary.LibraryName]), true).ProvideSymbols()]);
        libraries.DescribedSymbolsOf(Arg.Any<Uri>(), Arg.Any<string>())
            .Returns(call => LibrarySymbolProvider.ReadDescribed(source, call.Arg<Uri>(), call.Arg<string>(), true));
        var options = Options.Create(new SdkAppOptions { Workspace = new SdkWorkspaceOptions { WorkspaceUri = Root, Language = "vba" } });
        return new RenameService(
            documents, parsing, OneProject.Composer(documents, parsing, libraries, options), libraries, options, NullLogger<RenameService>.Instance,
            OneProject.Registry(),
            librarySource: source);
    }

    // the position of a name of Main, inside the one line that writes the text that holds it.
    private static Position At(string written, string name) => At(Main, written, name);

    // the position of a name of a source, inside the one line that writes the text that holds it.
    private static Position At(string source, string written, string name)
    {
        var lines = source.ReplaceLineEndings("\n").Split('\n');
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

    [TestMethod]
    public async Task AHoverOverAnObjectSetToAMemberDeclaredAsAClass_SaysItMayBeThatClass()
    {
        var hover = await MarkdownAsync("Set o = a.Peer", "o");

        StringAssert.Contains(hover, SymbolTexts.Candidates("o", ["Account"], isComplete: true, isInferred: true, CultureInfo.CurrentUICulture));
    }

    // a member of an object the code Sets to a class is the member completion lists after the '.', and a hover over it is the hover over its declaration.
    [TestMethod]
    [DataRow("Main.bas", "book.Deposit 50", "Deposit", "Account.cls", "Public Sub Deposit(", DisplayName = "a method of a class module")]
    [DataRow("Main.bas", "Debug.Print book.Balance", "Balance", "Account.cls", "Public Balance As Currency", DisplayName = "a field of a class module")]
    [DataRow("Ledger.vbs", "purse.Add 50", "Add", "Ledger.vbs", "Public Sub Add(", DisplayName = "a method of a script's class block")]
    [DataRow("Ledger.vbs", "WScript.Echo purse.Cash", "Cash", "Ledger.vbs", "Public Cash", DisplayName = "a field of a script's class block")]
    [DataRow("Main.bas", "o.Deposit 1", "Deposit", "Account.cls", "Public Sub Deposit(", DisplayName = "a method of a value declared as the class")]
    public async Task AMemberOfAnObjectOfAnInferredClass_IsHoveredAsItsDeclaration(
        string document, string written, string name, string declaredIn, string declaration)
    {
        var workspace = (await Workspace().ComposeAsync(CancellationToken.None))!;
        var declared = workspace.Hover(Document(declaredIn), At(SourceOf(declaredIn), declaration, name));
        Assert.IsNotNull(declared, $"the hover over {name} where it is declared");

        var used = workspace.Hover(Document(document), At(SourceOf(document), written, name));

        Assert.IsNotNull(used, $"a hover over {name} in '{written}'");
        Assert.AreEqual(declared.Value.Hover.Declaration, used.Value.Hover.Declaration);
        Assert.AreEqual(declared.Value.Hover.Container, used.Value.Hover.Container);
    }

    // the class the object is inferred to be of declares no Withdraw: the hover says nothing rather than guess.
    [TestMethod]
    public async Task AMemberNoInferredClassDeclares_HasNoHover()
    {
        var workspace = (await Workspace().ComposeAsync(CancellationToken.None))!;
        var receiver = workspace.Hover(Document("Main.bas"), At("book.Withdraw 10", "book"))?.Hover.Candidates;
        CollectionAssert.AreEqual(new[] { "Account" }, receiver?.Candidates.ToArray(), "the premise: book is inferred to be an Account");

        Assert.IsNull(workspace.Hover(Document("Main.bas"), At("book.Withdraw 10", "Withdraw")));
    }

    private static string SourceOf(string fileName) => fileName switch
    {
        "Main.bas" => Main,
        "Account.cls" => Account,
        _ => Ledger,
    };

    private static async Task<string> MarkdownAsync(string written, string name)
    {
        var request = new HoverParams { TextDocument = new TextDocumentIdentifier(DocumentUri.From(Document("Main.bas"))), Position = At(written, name) };

        var hover = await new HoverHandler(Workspace()).Handle(request, CancellationToken.None);

        Assert.IsNotNull(hover, $"a hover over {name}");
        return hover.Contents.MarkupContent!.Value;
    }
}
