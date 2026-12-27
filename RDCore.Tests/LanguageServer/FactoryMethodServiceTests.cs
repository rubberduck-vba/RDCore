using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Refactoring;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.Parsing;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Runtime.StdLib;
using RDCore.SDK.Semantics;
using RDCore.SDK.Semantics.Refactoring;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Server.Services;
using RDCore.SDK.Workspace;
using RDCore.Symbols;
using RDCore.Tests.Cli;
using RDCore.Tests.Runtime.Libraries;
using RDCore.Tests.Symbols;
using System.Reflection;
using Range = OmniSharp.Extensions.LanguageServer.Protocol.Models.Range;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// Add Factory Method asked of a range of a class module that has a default instance: a <c>Public Function Create</c>, written before the class's first
/// procedure, that sets each <c>Public</c> writable property of a new object from a parameter and returns it, as the interface the class implements when it
/// implements one; what is not offered, and what is refused; the code action that offers it; and the program, run in RDCore's runtime, as the factory leaves
/// it.
/// </summary>
[TestClass]
public sealed class FactoryMethodServiceTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-factorymethod-ws");

    private const string ClassHeader = "VERSION 1.0 CLASS\r\nBEGIN\r\n  MultiUse = -1  'True\r\nEND\r\n";

    // a class with a default instance: line 4 is its VB_Name, line 5 its VB_PredeclaredId, line 6 its Option Explicit.
    private static string Predeclared(string name, string body) => ClassHeader +
        $"Attribute VB_Name = \"{name}\"\r\n" +
        "Attribute VB_PredeclaredId = True\r\n" +
        "Option Explicit\r\n" +
        body;

    // Quantity, Customer and Shelf are Public and writable; Total is read-only, Secret is Friend, and Item takes an index.
    private static readonly string Order = Predeclared("Order",
        "Public Quantity As Long\r\n" +
        "Private mCustomer As String\r\n" +
        "Private mShelf As Collection\r\n" +
        "\r\n" +
        "Public Property Get Customer() As String\r\n" +
        "    Customer = mCustomer\r\n" +
        "End Property\r\n" +
        "\r\n" +
        "Public Property Let Customer(ByVal value As String)\r\n" +
        "    mCustomer = value\r\n" +
        "End Property\r\n" +
        "\r\n" +
        "Public Property Get Shelf() As Collection\r\n" +
        "    Set Shelf = mShelf\r\n" +
        "End Property\r\n" +
        "\r\n" +
        "Public Property Set Shelf(ByVal value As Collection)\r\n" +
        "    Set mShelf = value\r\n" +
        "End Property\r\n" +
        "\r\n" +
        "Public Property Get Total() As Long\r\n" +
        "    Total = Quantity * 2 ' a comment that writes QuantityValue declares nothing\r\n" +
        "End Property\r\n" +
        "\r\n" +
        "Friend Property Let Secret(ByVal value As Long)\r\n" +
        "End Property\r\n" +
        "\r\n" +
        "Public Property Let Item(ByVal index As Long, ByVal value As Variant)\r\n" +
        "End Property\r\n");

    private const string OrderFactory =
        "Public Function Create(ByVal QuantityValue As Long, ByVal CustomerValue As String, ByVal ShelfValue As Collection) As Order\r\n" +
        "    Dim result As Order\r\n" +
        "    Set result = New Order\r\n" +
        "    result.Quantity = QuantityValue\r\n" +
        "    result.Customer = CustomerValue\r\n" +
        "    Set result.Shelf = ShelfValue\r\n" +
        "    Set Create = result\r\n" +
        "End Function\r\n";

    private const string IPrintable = ClassHeader +
        "Attribute VB_Name = \"IPrintable\"\r\n" +
        "Option Explicit\r\n" +
        "Public Sub PrintOut()\r\n" +
        "End Sub\r\n";

    private const string ISized = ClassHeader +
        "Attribute VB_Name = \"ISized\"\r\n" +
        "Option Explicit\r\n" +
        "Public Function Size() As Long\r\n" +
        "End Function\r\n";

    private static string Implementing(string name, params string[] interfaces) => Predeclared(name,
        string.Concat(interfaces.Select(implemented => $"Implements {implemented}\r\n")) +
        "Public Label As String\r\n" +
        string.Concat(interfaces.Select(implemented => implemented == "IPrintable"
            ? "\r\nPrivate Sub IPrintable_PrintOut()\r\nEnd Sub\r\n"
            : "\r\nPrivate Function ISized_Size() As Long\r\nEnd Function\r\n")));

    private static readonly string Ticket = Implementing("Ticket", "IPrintable");
    private static readonly string Parcel = Implementing("Parcel", "IPrintable", "ISized");

    // IPrintable is written in a dead branch: ISized is the one interface the class implements.
    private static readonly string Badge = Predeclared("Badge",
        "#If False Then\r\nImplements IPrintable\r\n#End If\r\nImplements ISized\r\nPublic Label As String\r\n\r\nPrivate Function ISized_Size() As Long\r\nEnd Function\r\n");

    // Label's parameter would be LabelValue, which the class declares.
    private static readonly string Crowded = Predeclared("Crowded", "Public Label As String\r\nPublic labelValue As Long\r\n");

    // the factory's local would be result, which the class declares.
    private static readonly string Holder = Predeclared("Holder", "Public Label As String\r\nPrivate Result As Long\r\n");

    // a member named Create already.
    private static readonly string Factory = Predeclared("Factory", "Public Function Create() As Object\r\nEnd Function\r\n");

    // no default instance.
    private const string Plain = ClassHeader + "Attribute VB_Name = \"Plain\"\r\nOption Explicit\r\nPublic Label As String\r\n";

    // a standard module.
    private const string Helpers = "Attribute VB_Name = \"Helpers\"\r\nOption Explicit\r\nPublic Sub Help()\r\nEnd Sub\r\n";

    private const int Version = 4;

    private readonly IWorkspaceDocumentService _documents = Substitute.For<IWorkspaceDocumentService>();
    private readonly IParsingClientService _parsing = Substitute.For<IParsingClientService>();
    private readonly IOptions<SdkAppOptions> _options =
        Options.Create(new SdkAppOptions { Workspace = new SdkWorkspaceOptions { WorkspaceUri = Root, Language = "vba" } });
    private readonly RenameService _rename;
    private readonly FactoryMethodService _service;

    public FactoryMethodServiceTests()
    {
        _documents.WorkspaceRoot.Returns(Root);
        WorkspaceDocument[] documents =
        [
            new("Order.cls", Root, Order, version: Version), new("IPrintable.cls", Root, IPrintable, version: 1), new("ISized.cls", Root, ISized, version: 1),
            new("Ticket.cls", Root, Ticket, version: 1), new("Parcel.cls", Root, Parcel, version: 1), new("Factory.cls", Root, Factory, version: 1),
            new("Plain.cls", Root, Plain, version: 1), new("Helpers.bas", Root, Helpers, version: 1), new("Crowded.cls", Root, Crowded, version: 1),
            new("Holder.cls", Root, Holder, version: 1), new("Badge.cls", Root, Badge, version: 1),
        ];
        _documents.GetAllDocuments().Returns(documents);
        // the client has them open, so their edits name the version it has.
        _documents.IsOpen(Arg.Any<TextDocumentIdentifier>()).Returns(true);
        var liveBranches = new ModuleLiveBranches(_documents, _parsing);
        (ModuleParseResult Parse, IReadOnlyList<SourceLocation> Dead) badge = default;
        foreach (var document in documents)
        {
            var uri = document.Id.Uri.ToUri();
            var parse = new ModuleParser().Parse(uri, document.Text);
            if (document.Text == Badge)
            {
                // as the parsing service keeps it once the host has said which branch is dead.
                var dead = TestDeadBranches.HoldingLine(parse, document.Text, "Implements IPrintable");
                parse = parse.WithExcludedDirectives(dead);
                badge = (parse, dead);
            }

            _documents.TryGetDocument(uri, out Arg.Any<WorkspaceDocument>()).Returns(call => { call[1] = document; return true; });
            _parsing.ParseDocumentAsync(uri, Arg.Any<CancellationToken>()).Returns(Task.FromResult(parse));
            _parsing.TryGetCached(uri, document.Version, out Arg.Any<ModuleParseResult>()).Returns(call => { call[2] = parse; return true; });
        }

        _parsing.ParseFragmentAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(new ModuleParser().Parse(call.Arg<Uri>(), call.Arg<string>())));

        var libraries = Substitute.For<IReferencedLibraryService>();
        libraries.SymbolsUnder(Arg.Any<Uri>()).Returns(call => [.. new LibrarySymbolProvider(
            call.Arg<Uri>(), ReferencedLibraries.Load(new InMemoryLibrarySource(), [], [StandardLibrary.LibraryName]), true).ProvideSymbols()]);
        _rename = new RenameService(
            _documents, _parsing, OneProject.Composer(_documents, _parsing, libraries, _options), libraries, _options, NullLogger<RenameService>.Instance,
            OneProject.Registry(),
            liveBranches: liveBranches);
        // as the symbol sync records what the host said of the parse it defined.
        liveBranches.Record(badge.Parse!, badge.Dead!);
        _service = new FactoryMethodService(_rename, _parsing, _options);
    }

    private static Uri Document(string fileName) => DocumentUri.From(Path.Combine(Root, fileName)).ToUri();

    private static SourceRange At(int line, int character) => new(line, character, line, character);

    [TestMethod]
    [DataRow(4, DisplayName = "at the class's name")]
    [DataRow(5, DisplayName = "at its VB_PredeclaredId")]
    public async Task AClassWithADefaultInstance_GetsAFactory_ThatSetsEachPublicWritablePropertyOfANewObject(int line)
    {
        var answer = await _service.AddAsync(Document("Order.cls"), At(line, 3), CancellationToken.None);

        Assert.IsNull(answer.Refusal, answer.Refusal);
        Assert.AreEqual(Version, answer.Version);
        var added = DeclarationEdits.ApplyTo(Order, answer.Edits!);
        StringAssert.Contains(added, OrderFactory);
        Assert.IsTrue(added.IndexOf(OrderFactory, StringComparison.Ordinal) < added.IndexOf("Public Property Get Customer", StringComparison.Ordinal),
            "the factory is written before the class's first procedure");
        Assert.AreEqual(Order, added.Replace(OrderFactory, string.Empty).Replace("\r\n\r\n\r\n", "\r\n\r\n"), "the factory is all the edit writes");
    }

    // a name the module sees declared is never one the factory declares, which would hide it: the refusal names it, as it is declared.
    [TestMethod]
    [DataRow("Crowded", "'labelValue'", DisplayName = "a parameter's name")]
    [DataRow("Holder", "'Result'", DisplayName = "the local's name")]
    public async Task AFactoryThatWouldDeclareANameTheClassDeclares_IsRefused_NamingIt(string name, string named)
    {
        var offer = await _service.OfferAsync(Document(name + ".cls"), At(5, 0), CancellationToken.None);
        var answer = await _service.AddAsync(Document(name + ".cls"), At(5, 0), CancellationToken.None);

        Assert.IsNotNull(offer?.Refusal);
        StringAssert.Contains(offer.Refusal, named);
        Assert.IsNull(answer.Edits);
        Assert.AreEqual(offer.Refusal, answer.Refusal);
    }

    // the interface the class implements is what its factory returns; a class that implements several returns itself.
    [TestMethod]
    [DataRow("Ticket", "Public Function Create(ByVal LabelValue As String) As IPrintable", DisplayName = "one interface")]
    [DataRow("Parcel", "Public Function Create(ByVal LabelValue As String) As Parcel", DisplayName = "two interfaces")]
    [DataRow("Badge", "Public Function Create(ByVal LabelValue As String) As ISized", DisplayName = "one live and one dead")]
    public async Task TheFactory_ReturnsTheOneInterfaceTheClassImplements_OrTheClass(string name, string signature)
    {
        var source = name switch { "Ticket" => Ticket, "Badge" => Badge, _ => Parcel };

        var answer = await _service.AddAsync(Document(name + ".cls"), At(4, 0), CancellationToken.None);

        Assert.IsNull(answer.Refusal, answer.Refusal);
        StringAssert.Contains(DeclarationEdits.ApplyTo(source, answer.Edits!), signature + "\r\n");
    }

    [TestMethod]
    public async Task TheOffer_IsTitledForTheClass()
    {
        var offer = await _service.OfferAsync(Document("Order.cls"), At(5, 0), CancellationToken.None);

        Assert.AreEqual("Add a factory method to 'Order'", offer?.Title);
        Assert.IsNull(offer?.Refusal);
    }

    [TestMethod]
    [DataRow("Order.cls", 6, DisplayName = "a line that is not the class's name or its VB_PredeclaredId")]
    [DataRow("Plain.cls", 4, DisplayName = "a class without a default instance")]
    [DataRow("Helpers.bas", 0, DisplayName = "a standard module")]
    public async Task NoFactory_IsOffered_Where(string file, int line)
        => Assert.IsNull(await _service.OfferAsync(Document(file), At(line, 0), CancellationToken.None));

    [TestMethod]
    public async Task AClassThatDeclaresCreate_IsRefused_NamingTheMember()
    {
        var offer = await _service.OfferAsync(Document("Factory.cls"), At(4, 0), CancellationToken.None);
        var answer = await _service.AddAsync(Document("Factory.cls"), At(4, 0), CancellationToken.None);

        Assert.IsNotNull(offer?.Refusal);
        StringAssert.Contains(offer.Refusal, "'Create'");
        Assert.IsNull(answer.Edits);
        Assert.AreEqual(offer.Refusal, answer.Refusal);
    }

    // ---- the code action ----

    [TestMethod]
    public async Task TheCodeAction_HasTheEdit_OfTheVersionItWasMadeFrom()
    {
        var action = (await ActionsAsync(Handler(), Document("Order.cls"), new Range(4, 2, 4, 2))).Single();

        Assert.AreEqual(RefactoringKinds.AddFactoryMethod, action.Kind.ToString());
        Assert.AreEqual(Version, action.Edit!.DocumentChanges!.Single().TextDocumentEdit!.TextDocument.Version);
    }

    [TestMethod]
    public async Task TheCodeAction_IsResolvedToItsEdit_ForAClientThatResolvesIt()
    {
        var handler = Handler(resolvesEdits: true);
        var offered = (await ActionsAsync(handler, Document("Ticket.cls"), new Range(4, 0, 4, 0))).Single();

        var resolved = await handler.Handle(offered, CancellationToken.None);

        Assert.IsNull(offered.Edit);
        StringAssert.Contains(
            resolved.Edit!.DocumentChanges!.Single().TextDocumentEdit!.Edits.Single().NewText,
            "Public Function Create(ByVal LabelValue As String) As IPrintable");
    }

    [TestMethod]
    public async Task ARefusedFactory_IsOfferedDisabled_ToAClientThatShowsIt()
    {
        var shown = (await ActionsAsync(Handler(showsDisabled: true), Document("Factory.cls"), new Range(4, 0, 4, 0))).Single();
        var hidden = await ActionsAsync(Handler(), Document("Factory.cls"), new Range(4, 0, 4, 0));

        StringAssert.Contains(shown.Disabled?.Reason, "'Create'");
        Assert.IsEmpty(hidden);
    }

    private CodeActionHandler Handler(bool showsDisabled = false, bool resolvesEdits = false)
    {
        var handler = new CodeActionHandler(
            _rename, _documents, new System.IO.Abstractions.TestingHelpers.MockFileSystem(),
            new ExtractMethodService(_rename, _parsing, _options, NoEditorDiagnostics.Service()),
            new MoveMemberService(_rename, _parsing), Substitute.For<IPlatformClientCapabilitiesService>(),
            new OmniSharp.Extensions.LanguageServer.Protocol.Serialization.LspSerializer(), factoryMethod: _service);
        ((IRegistration<CodeActionRegistrationOptions, CodeActionCapability>)handler).GetRegistrationOptions(new(), new ClientCapabilities
        {
            TextDocument = new()
            {
                CodeAction = new CodeActionCapability
                {
                    DisabledSupport = showsDisabled,
                    DataSupport = resolvesEdits,
                    ResolveSupport = resolvesEdits ? new CodeActionCapabilityResolveSupportOptions { Properties = new Container<string>("edit") } : null,
                },
            },
            Workspace = new WorkspaceClientCapabilities { WorkspaceEdit = new WorkspaceEditCapability { DocumentChanges = true } },
        });
        return handler;
    }

    // the factory methods a client is offered for a range, among the code actions of the document.
    private static async Task<IReadOnlyList<CodeAction>> ActionsAsync(CodeActionHandler handler, Uri document, Range range)
    {
        var actions = await handler.Handle(new CodeActionParams
        {
            TextDocument = new TextDocumentIdentifier(DocumentUri.From(document)),
            Range = range,
            Context = new CodeActionContext
            {
                Diagnostics = new Container<Diagnostic>(),
                Only = new Container<CodeActionKind>(new CodeActionKind(RefactoringKinds.AddFactoryMethod)),
            },
        }, CancellationToken.None);
        return [.. actions!.Select(action => action.CodeAction!)];
    }

    // ---- the program, before and after ----

    // the factory sets the new object's properties, and nothing of the default instance it runs on.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task TheFactory_SetsTheNewObject_AndLeavesTheDefaultInstanceAsItWas()
    {
        var answer = await _service.AddAsync(Document("Order.cls"), At(4, 0), CancellationToken.None);
        const string program =
            "Attribute VB_Name = \"Program\"\r\n" +
            "Option Explicit\r\n" +
            "Public Sub Main()\r\n" +
            "    Dim shelf As New Collection\r\n" +
            "    shelf.Add 1\r\n" +
            "    Dim o As Order\r\n" +
            "    Set o = Order.Create(3, \"Ann\", shelf)\r\n" +
            "    Debug.Print o.Quantity; o.Customer; o.Shelf.Count; o.Total\r\n" +
            "    Debug.Print Order.Quantity; Len(Order.Customer); Order.Shelf Is Nothing\r\n" +
            "    Debug.Print o Is Order\r\n" +
            "End Sub\r\n";

        var output = await ModuleWorkspace.RunAsync([("Order", DeclarationEdits.ApplyTo(Order, answer.Edits!))], program);

        CollectionAssert.AreEqual(new[] { "3 Ann 1  6", "0  0 True", "False" }, output.Select(line => line.Trim()).ToArray(), string.Join(" | ", output));
    }

    // ---- the diagnostics, before and after ----

    [TestMethod]
    [DataRow("Order", DisplayName = "a plain class")]
    [DataRow("Ticket", DisplayName = "a class with one interface")]
    [TestCategory(TestCategories.Slow)]
    public async Task AcceptingTheFactory_LeavesNoNewDiagnostic(string module)
    {
        var sources = new Dictionary<string, string> { ["Order"] = Order, ["IPrintable"] = IPrintable, ["Ticket"] = Ticket };
        var answer = await _service.AddAsync(Document(module + ".cls"), At(4, 0), CancellationToken.None);
        Assert.IsNull(answer.Refusal, answer.Refusal);

        var before = await FindingsAsync(sources, module);
        sources[module] = DeclarationEdits.ApplyTo(sources[module], answer.Edits!);
        var after = await FindingsAsync(sources, module);

        // a finding is new when there are more of its code than there were.
        var added = after.Where(finding => after.Count(other => other.Code == finding.Code) > before.Count(other => other.Code == finding.Code)).ToArray();
        Assert.IsEmpty(added, string.Join("; ", added.Select(finding => $"{finding.Code} at line {finding.Range.Start.Line}: {finding.Message}")));
    }

    // every finding of every analyzer of the platform, with the default options, for one class module of a workspace as the host models it.
    private static async Task<AnalyzerFinding[]> FindingsAsync(IReadOnlyDictionary<string, string> classes, string module)
    {
        var payload = await ModuleWorkspace.SemanticsAsync(
            [.. classes.Select(each => (each.Key, each.Value))], "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\n");
        var semantics = payload.Modules.Single(each => each.Module.Fragment.TrimStart('#') == module);
        var uri = new Uri(Path.Combine(ModuleWorkspace.Root, module + ".cls"));
        var context = new ModuleAnalysisContext(uri, new ModuleParser().Parse(uri, classes[module]), semantics);
        return [.. ModuleAnalyzerHost.Run(Analyzers(), context, AnalysisPhase.All, NullLogger.Instance)];
    }

    private static IEnumerable<IModuleAnalyzer> Analyzers()
    {
        var options = Options.Create(new RDCore.Diagnostics.DiagnosticsOptions());
        return typeof(RDCore.Diagnostics.CoreDiagnosticsApp).Assembly.GetTypes()
            .Where(type => type is { IsClass: true, IsAbstract: false } && typeof(IModuleAnalyzer).IsAssignableFrom(type))
            .Select(type => (IModuleAnalyzer)(type.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Single().GetParameters() is not [var parameter] ? Activator.CreateInstance(type, nonPublic: true)!
                : Activator.CreateInstance(type, parameter.ParameterType.IsInstanceOfType(options) ? options : RDCore.Diagnostics.CoreAnnotations.Catalogue)!));
    }
}
