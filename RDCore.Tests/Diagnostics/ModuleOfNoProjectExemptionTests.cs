using Microsoft.Extensions.Logging.Abstractions;
using RDCore.Diagnostics;
using RDCore.Diagnostics.Analyzers;
using RDCore.Parsing;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Platform.Protocol;
using RDCore.Tests.Cli;
using RDCore.Tests.Platform;

namespace RDCore.Tests.Diagnostics;

/// <summary>
/// What is not said of a module of no project (<see cref="DiagnoseDocumentPayload.BelongsToNoProject"/>): the program a client runs and edits, or a program of
/// the BASIC (RD-VBAL §2.2.3). The findings about the module's own name and its folder are what only a project's author can act on. What else the analyzers
/// find of it is still said.
/// </summary>
[TestClass]
public sealed class ModuleOfNoProjectExemptionTests
{
    // a module of the workspace's root named as MS-VBA refuses to, with a type that has a member named as it refuses, and the analyzers that are asked.
    private const string ReservedName = "Shared";

    private static readonly IModuleAnalyzer[] OwnNameAndMembers = [new DeclarationNameDivergenceAnalyzer()];

    // the analyzers as the extension runs them, over a payload as the language server sends it: through the host, which hands the mark to their context.
    private static RDCoreDiagnosticId[] Reported(
        IModuleAnalyzer[] analyzers, Uri document, string source, ModuleSemanticsDto? semantics, bool belongsToNoProject)
        => [.. FindingsOf(analyzers, document, source, semantics, belongsToNoProject, moduleName: null)
            .Select(finding => finding.Id).OfType<RDCoreDiagnosticId>().Order()];

    // the module's name is the one the language server says when it says one, as it does of every module it sends.
    private static IReadOnlyList<AnalyzerFinding> FindingsOf(
        IModuleAnalyzer[] analyzers, Uri document, string source, ModuleSemanticsDto? semantics, bool belongsToNoProject, string? moduleName)
    {
        var parsed = new ModuleParser().Parse(document, source);
        Assert.IsEmpty(parsed.SyntaxErrors, string.Join("; ", parsed.SyntaxErrors.Select(error => error.Verbose)));
        var payload = new DiagnoseDocumentPayload(document, 1, parsed, semantics, AnalysisPhase.All)
        {
            BelongsToNoProject = belongsToNoProject,
            ModuleName = moduleName,
        };
        payload = PlatformJson.Deserialize<DiagnoseDocumentPayload>(PlatformJson.Serialize(payload));

        return ModuleAnalyzerHost.Run(analyzers, payload, NullLogger.Instance);
    }

    // the address a module the client supplies is analyzed under: the root of the workspace the shell is in, with the module's name as its fragment. The root
    // is a folder (the shell's scratch workspace is one named for its process), so the name is not the address's file.
    [TestMethod]
    public void TheNameOfAModuleTheClientSupplied_IsTheOneTheLanguageServerSays_NotTheOneItsAddressHas()
    {
        var address = SymbolUri.Module(SymbolUri.Root(Path.Combine(ModuleWorkspace.Root, "4242")), ReservedName);

        var found = FindingsOf(OwnNameAndMembers, address, "Option Explicit\r\n", semantics: null, belongsToNoProject: false, moduleName: ReservedName);

        var finding = Assert.ContainsSingle(found);
        Assert.AreEqual(RDCoreDiagnosticId.ModuleNamedWithAReservedIdentifier, finding.Id);
        StringAssert.Contains(finding.Message, ReservedName);
    }

    // the document as the client names it: a file URI, as the language server receives it (a path is no address on Linux).
    private static Uri Document(string name) => Wire.FileUri(Path.Combine(ModuleWorkspace.Root, name));

    // a module named as the file is named, with a member of a user-defined type named as MS-VBA refuses.
    private static readonly string NamedByItsFile = "Private Type T\r\n    Me As Long\r\nEnd Type\r\n";

    [TestMethod]
    public void TheNameOfAModuleOfNoProject_IsNotReported_ButItsMembersAre()
    {
        var found = Reported(OwnNameAndMembers, Document($"{ReservedName}.rdc"), NamedByItsFile, semantics: null, belongsToNoProject: true);

        CollectionAssert.AreEqual(new[] { RDCoreDiagnosticId.NameRefusedByMSVBA }, found, "the member named Me, and not the module named Shared");
    }

    [TestMethod]
    public void TheNameOfAModuleOfAProject_IsReported_AsTheMembersAre()
    {
        var found = Reported(OwnNameAndMembers, Document($"{ReservedName}.bas"), NamedByItsFile, semantics: null, belongsToNoProject: false);

        CollectionAssert.AreEqual(
            new[] { RDCoreDiagnosticId.NameRefusedByMSVBA, RDCoreDiagnosticId.ModuleNamedWithAReservedIdentifier }.Order().ToArray(), found);
    }

    // a module of a folder of the project, whose annotation names another.
    private static readonly string FolderWrong = "Attribute VB_Name = \"Program\"\r\n'@Folder(\"Other\")\r\nOption Explicit\r\n";

    private static ModuleSemanticsDto Described()
        => new(SymbolUri.Module(SymbolUri.Root(ModuleWorkspace.Root), "Program"), true, [], [], []);

    [TestMethod]
    public void TheFolderOfAModuleOfNoProject_IsNotReported()
    {
        var document = Document(Path.Combine("Sub", "Program.bas"));

        Assert.IsEmpty(Reported([new FolderAnnotationAnalyzer()], document, FolderWrong, Described(), belongsToNoProject: true));
    }

    [TestMethod]
    public void TheFolderOfAModuleOfAProject_IsReported()
    {
        var document = Document(Path.Combine("Sub", "Program.bas"));

        CollectionAssert.AreEqual(
            new[] { RDCoreDiagnosticId.FolderAnnotationNotTheFilesFolder },
            Reported([new FolderAnnotationAnalyzer()], document, FolderWrong, Described(), belongsToNoProject: false));
    }

    // what a module of no project has that is worth saying is said: a procedure nothing uses, a member with no modifier, and a module that declares nothing.
    [TestMethod]
    public async Task WhatElseIsFoundOfAModuleOfNoProject_IsStillReported()
    {
        var program = ModuleWorkspace.StandardModule(
            "Program", "Option Explicit", "Public Sub Main()", "End Sub", "Private Sub Lonely()", "End Sub", "Sub Implicit()", "End Sub");
        var model = (await ModuleWorkspace.SemanticsAsync([], program)).Modules.Single(each => each.Module.Fragment.TrimStart('#') == "Program");
        IModuleAnalyzer[] analyzers = [new ProcedureNotUsedAnalyzer(), new ImplicitPublicMemberAnalyzer()];

        var found = Reported(analyzers, Document("Program.bas"), program, model, belongsToNoProject: true);

        CollectionAssert.Contains(found, RDCoreDiagnosticId.ProcedureNotUsed);
        CollectionAssert.Contains(found, RDCoreDiagnosticId.ImplicitPublicMember);
        var document = Document("Program.bas");
        var optionsOnly = ModuleWorkspace.StandardModule("Program", "Option Explicit");
        var empty = Reported([new EmptyModuleAnalyzer()], document, optionsOnly, Described(), belongsToNoProject: true);
        CollectionAssert.AreEqual(new[] { RDCoreDiagnosticId.EmptyModule }, empty);
    }
}
