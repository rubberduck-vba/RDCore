using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Workspace;
using System.IO.Abstractions;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A document module - the code of an Excel worksheet, as legacy Rubberduck exported it to a <c>.doccls</c> - is what the project says it is (<c>Super</c>): a
/// class module whose code names the members of its host's class, analyzed and never run. RD-VBA hosts no document: nothing makes one of its objects, and no
/// name stands for the document in another module.
/// </summary>
[TestCategory(TestCategories.Wide)]
[TestClass]
[TestCategory("RD-VBAL §2.2.3.3 RDCoreModule")]
public sealed class DocumentModuleTests
{
    internal static WorkspaceLibraries Excel
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "RDCore.slnx")))
            {
                directory = directory.Parent;
            }

            return new(["Excel"], new DirectoryLibrarySource(new FileSystem(), Path.Combine(directory!.FullName, "Symbols")));
        }
    }

    // what legacy Rubberduck exported of a worksheet's module: the text its code pane shows, no header and no attribute.
    private static readonly string GameSheet = string.Join("\r\n",
        "'@Folder(\"NavalBattle.View\")",
        "Option Explicit",
        "Private Sub Worksheet_Change(ByVal Target As Range)",
        "    If Target.Row = 1 Then Exit Sub",
        "End Sub",
        "Public Sub Reset()",
        "    Me.Range(\"A1\").Value = 1",
        "    Range(\"A2\").Value = Name",
        "    Cells(1, 2).Value = Me.Name",
        "End Sub",
        "");

    private const string Program = "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\nPublic Sub Main()\r\n    Debug.Print 1\r\nEnd Sub\r\n";

    private static string ProgramThat(params string[] body)
        => "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\nPublic Sub Main()\r\n" + string.Join("\r\n", body) + "\r\nEnd Sub\r\n";

    // a sheet named with an accent - Feuillé, in a French workbook - is the same module: its name is read from its address as its code was written.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("GameSheet", DisplayName = "an ASCII name")]
    [DataRow("Feuillé", DisplayName = "a name with an accented letter")]
    public async Task AWorksheetsCode_NamesTheMembersOfItsWorksheet_ThroughMeAndUnqualified_AndLoads(string name)
    {
        var errors = await LoadDocumentsAsync([(name, GameSheet, DocClassType.ExcelWorksheet)], Program, Excel);

        Assert.IsEmpty(errors, string.Join("\n", errors));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("GameSheet", DisplayName = "an ASCII name")]
    [DataRow("Feuillé", DisplayName = "a name with an accented letter")]
    public void InTheLanguageServersComposition_AWorksheetsCode_NamesItsWorksheetsMembers_AfterItsOwn_AndNotAsItsOwn(string name)
    {
        var root = new Uri(Path.Combine(Root, "doc") + Path.DirectorySeparatorChar);
        var moduleUri = SDK.Model.Symbols.SymbolUri.Module(root, name);
        // a member the worksheet has too, which the module declares itself.
        var source = GameSheet + "Public Function Visible() As Boolean\r\nEnd Function\r\n";
        var parse = new RDCore.Parsing.ModuleParser().Parse(new Uri(Path.Combine(Root, "doc", name + ".doccls")), source);
        var excel = Excel;
        var libraries = new LibrarySymbolProvider(root, LibrarySymbolProvider.Load(excel.Source, [new RDCoreReference { Name = "Excel" }]), true)
            .ProvideSymbols().ToList();

        var resolver = RDCore.Symbols.WorkspaceSymbolResolver.Compose(root, [(moduleUri, SDK.Model.AST.Declarations.ModuleType.DocumentModule, parse)],
            new RDCore.Symbols.IntrinsicSymbolResolver(), true, "NavalBattle", libraries: libraries,
            documentHosts: new Dictionary<string, DocClassType> { [name] = DocClassType.ExcelWorksheet });
        var reset = resolver.ResolveValue("Reset", SDK.Model.Symbols.Abstract.ScopeKind.Global, moduleUri).Symbol!;

        var range = resolver.ResolveValue("Range", SDK.Model.Symbols.Abstract.ScopeKind.Local, reset.Uri).Symbol;
        var visible = resolver.ResolveValue("Visible", SDK.Model.Symbols.Abstract.ScopeKind.Local, reset.Uri).Symbol;
        var module = (SDK.Model.Symbols.VBClassModuleSymbol)resolver.ResolveType(name, SDK.Model.Symbols.Abstract.ScopeKind.Global, moduleUri).Symbol!;

        Assert.IsNotNull(range);
        StringAssert.EndsWith(range.ParentUri.Fragment, "Worksheet", "a member of the library's class, not one declared again as the module's");
        Assert.AreEqual(moduleUri.AbsoluteUri, visible!.ParentUri.AbsoluteUri, "the module's own member comes first");
        Assert.IsTrue(module.IsDocument);
        Assert.AreEqual(new DocumentHostClass("Excel", "Worksheet"), module.HostClass);
        Assert.IsFalse(module.Members.Any(member => member.Name == "Range"), "nothing of the worksheet is the module's");
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AWorkbooksCode_NamesTheMembersOfItsWorkbook()
    {
        var thisWorkbook = "Option Explicit\r\nPrivate Sub Workbook_BeforeClose(Cancel As Boolean)\r\n    Debug.Print Name, Worksheets.Count\r\nEnd Sub\r\n";

        var errors = await LoadDocumentsAsync([("ThisWorkbook", thisWorkbook, DocClassType.ExcelWorkbook)], Program, Excel);

        Assert.IsEmpty(errors, string.Join("\n", errors));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AWorkspaceWithDocumentModules_RunsItsProgram()
        => CollectionAssert.AreEqual(new[] { "1" }, (await RunWithDocumentsAsync([("GameSheet", GameSheet, DocClassType.ExcelWorksheet)], Program, Excel)).Select(line => line.Trim()).ToArray());

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ADocclsTheProjectSaysNothingOf_IsTheStandardModuleItsTextMakesIt_WhereMeIsNoName()
    {
        // no name, no extension and no handler makes a module a document module: only the project does.
        var errors = await LoadDocumentsAsync([("GameSheet", GameSheet, null)], Program, Excel);

        Assert.IsTrue(errors.Any(error => error.StartsWith("Invalid use of Me keyword", StringComparison.Ordinal)), string.Join("\n", errors));
    }

    [TestMethod]
    public async Task TheCodeOfAWorksheet_ThatTheProjectGivesNoExcel_NamesNothingOfAWorksheet()
    {
        var errors = await LoadDocumentsAsync([("GameSheet", GameSheet, DocClassType.ExcelWorksheet)], Program, libraries: null);

        Assert.IsNotEmpty(errors, "Range and Cells are names of nothing here, under Option Explicit");
        Assert.IsFalse(errors.Any(error => error.Contains("Invalid use of Me", StringComparison.OrdinalIgnoreCase)), "the module is a class module all the same: " + string.Join("\n", errors));
    }

    // MS-VBA (Excel, Debug > Compile VBAProject): Me is early-bound in a document module as in a class (MS-VBAL §5.6.11). A member neither the module nor its
    // host's class declares is "Method or data member not found", at `.Stack`; one the host's class declares (`Me.Name`) compiles.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("Sheet1", DocClassType.ExcelWorksheet, DisplayName = "a worksheet's module")]
    [DataRow("ThisWorkbook", DocClassType.ExcelWorkbook, DisplayName = "a workbook's module")]
    public async Task AMemberOfMeThatNeitherTheModuleNorItsHostDeclares_IsMethodOrDataMemberNotFound(string name, DocClassType super)
    {
        var errors = await LoadDocumentsAsync([(name, ProcedureOf("    Me.Stack 3"), super)], Program, Excel);

        var notFound = RDCore.Runtime.LanguageCore.Exceptions.VBCompileError_MethodOrDataMemberNotFound;
        Assert.IsTrue(errors.Any(error => error.Contains(notFound, StringComparison.Ordinal) && error.Contains("Stack", StringComparison.Ordinal)),
            string.Join("\n", errors));
        Assert.IsEmpty(await LoadDocumentsAsync([(name, ProcedureOf("    Debug.Print Me.Name"), super)], Program, Excel), "the host's class declares Name");
    }

    // without the host's library, what the host's class declares is not known: no member of Me is refused, the host's or not.
    [TestMethod]
    [DataRow("    Debug.Print Me.Name", DisplayName = "a member of the host's class")]
    [DataRow("    Me.Stack 3", DisplayName = "a member of no class")]
    public async Task AMemberOfMe_InTheCodeOfAWorksheet_ThatTheProjectGivesNoExcel_IsNotRefused(string body)
    {
        var errors = await LoadDocumentsAsync([("Sheet1", ProcedureOf(body), DocClassType.ExcelWorksheet)], Program, libraries: null);

        Assert.IsEmpty(errors, string.Join("\n", errors));
    }

    // MS-VBA (Excel): `Sheet1.Stack 42` in Module1 is "Method or data member not found" at `.Stack`: the document's type is early-bound in another module
    // too. RD-VBA hosts no document, so there `Sheet1` names nothing (TheNameOfADocumentModule_StandsForNoDocument_InAnotherModule); a variable declared as
    // the module's class is early-bound the same way.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AMemberOfAVariableOfADocumentModulesClass_ThatNeitherTheModuleNorItsHostDeclares_IsMethodOrDataMemberNotFound()
    {
        var errors = await LoadDocumentsAsync([("Sheet1", ProcedureOf("    Debug.Print 1"), DocClassType.ExcelWorksheet)],
            ProgramThat("    Dim s As Sheet1", "    s.Stack 42"), Excel);

        var notFound = RDCore.Runtime.LanguageCore.Exceptions.VBCompileError_MethodOrDataMemberNotFound;
        Assert.IsTrue(errors.Any(error => error.Contains(notFound, StringComparison.Ordinal) && error.Contains("Stack", StringComparison.Ordinal)),
            string.Join("\n", errors));
        Assert.IsEmpty(await LoadDocumentsAsync([("Sheet1", ProcedureOf("    Debug.Print 1"), DocClassType.ExcelWorksheet)],
            ProgramThat("    Dim s As Sheet1", "    Debug.Print s.Name"), Excel), "the host's class declares Name");
    }

    // the code of a document module: one procedure, under Option Explicit.
    private static string ProcedureOf(string body) => string.Join("\r\n", "Option Explicit", "Public Sub Fill()", body, "End Sub", "");

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("    Dim sheet As New GameSheet")]
    [DataRow("    Dim sheet As Object\r\n    Set sheet = New GameSheet")]
    public async Task ADocumentModule_IsNoClassThatAProgramCreates_InItsOwnProjectEither(string creates)
    {
        // MS-VBA: Invalid use of New keyword, of a worksheet's module.
        var errors = await LoadDocumentsAsync([("GameSheet", GameSheet, DocClassType.ExcelWorksheet)], ProgramThat(creates), Excel);

        Assert.IsTrue(errors.Any(error => error.Contains("GameSheet", StringComparison.Ordinal) && error.Contains("host", StringComparison.Ordinal)),
            string.Join("\n", errors) + "|");
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task TheNameOfADocumentModule_StandsForNoDocument_InAnotherModule()
    {
        // MS-VBA's host makes the document the module's default instance; RD-VBA hosts none.
        var errors = await LoadDocumentsAsync([("GameSheet", GameSheet, DocClassType.ExcelWorksheet)], ProgramThat("    GameSheet.Reset"), Excel);

        Assert.IsTrue(errors.Any(error => error == "Variable not defined: GameSheet"), string.Join("\n", errors));
    }
}
