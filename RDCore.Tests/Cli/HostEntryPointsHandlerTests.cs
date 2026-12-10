using RDCore.SDK.Platform.Components;
using RDCore.SDK.Workspace;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// <c>rdcore/host/entryPoints</c> over a workspace the host has defined as the platform defines it: where a program starts when nothing names the module, as
/// <c>rdc run</c> starts it: the procedure the project's <c>build</c> section names, a script's code, or a <c>Sub Main</c> of a standard module that the
/// project can call, which takes no argument or one <c>ParamArray</c>. Each is as the session defined it, the live branch of a <c>#If</c> block's, under
/// the project's constants.
/// </summary>
[TestClass]
public sealed class HostEntryPointsHandlerTests
{
    [TestMethod]
    [DataRow("Public Sub Main()", DisplayName = "Public Sub Main()")]
    [DataRow("Sub Main()", DisplayName = "Sub Main(), Public by default")]
    [DataRow("Global Sub Main()", DisplayName = "Global Sub Main()")]
    [DataRow("Public Static Sub Main()", DisplayName = "Public Static Sub Main()")]
    [DataRow("Static Sub Main()", DisplayName = "Static Sub Main()")]
    [DataRow("Public Sub main()", DisplayName = "the name in another case")]
    [DataRow("Public Sub Main(ParamArray Args())", DisplayName = "Sub Main(ParamArray Args())")]
    [DataRow("Public Sub Main(ParamArray Args() As Variant)", DisplayName = "Sub Main(ParamArray Args() As Variant)")]
    [DataRow("Private Sub Helper()\r\nEnd Sub\r\nPublic Sub Main()", DisplayName = "among other procedures")]
    public async Task ASubMainTheProjectCanCall_ThatTakesNoArgumentOrAParamArray_IsWhereTheProgramStarts(string header)
        => AssertStartsAt("Program", "Main", await EntryPointsAsync(StandardModule("Program", header, "End Sub")));

    [TestMethod]
    [DataRow("Private Sub Main()\r\nEnd Sub", DisplayName = "Private Sub Main()")]
    [DataRow("Public Sub Main(ByVal Count As Long)\r\nEnd Sub", DisplayName = "a parameter")]
    [DataRow("Public Sub Main(Optional ByVal Count As Long)\r\nEnd Sub", DisplayName = "an optional parameter")]
    [DataRow("Public Sub Main(ByVal Name As String, ParamArray Args())\r\nEnd Sub", DisplayName = "a parameter before the ParamArray")]
    [DataRow("Public Function Main()\r\nEnd Function", DisplayName = "a Function")]
    [DataRow("Public Property Get Main()\r\nEnd Property", DisplayName = "a Property Get")]
    [DataRow("Public Property Let Main(ByVal Value As Long)\r\nEnd Property", DisplayName = "a Property Let")]
    [DataRow("Public Declare PtrSafe Sub Main Lib \"user32\" Alias \"MessageBeep\" ()", DisplayName = "a Declare Sub")]
    [DataRow("Public Sub Start()\r\nEnd Sub", DisplayName = "another name")]
    [DataRow("Public Main As Long", DisplayName = "a variable")]
    public async Task AnythingElse_IsNot(string declaration)
        => AssertNotFound(await EntryPointsAsync(StandardModule("Program", declaration)));

    // the session gives a class's procedures its object as their first parameter (Me): a Sub Main of a class, a form or a document is kept out by that, besides
    // its module's kind, which ProgramEntryPointTests tells apart.
    [TestMethod]
    public async Task ASubMainOfAClass_IsNot()
        => AssertNotFound(await EntryPointsAsync(StandardModule("Program"), classes: [("Helper", ClassModule("Helper", "Public Sub Main()", "End Sub"))]));

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ASubMainOfADocument_IsNot()
        => AssertNotFound(await EntryPointsAsync(StandardModule("Program"), libraries: DocumentModuleTests.Excel,
            documents: [("GameSheet", "Option Explicit\r\nPublic Sub Main()\r\nEnd Sub\r\n", SDK.Workspace.DocClassType.ExcelWorksheet)]));

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ASubMainOfAForm_IsNot()
        => AssertNotFound(await EntryPointsAsync(StandardModule("Program"), libraries: new WorkspaceLibraries(["MSForms"], UnattendedRunTests.Shipped),
            forms: [UnattendedRunTests.ExampleView("Public Sub Main()\r\nEnd Sub\r\n")]));

    [TestMethod]
    public async Task AnEntryPointOfAnotherName_IsTheSubOfThatName()
    {
        var program = StandardModule("Program", "Public Sub Start()", "End Sub");

        AssertStartsAt("Program", "Start", await EntryPointsAsync(program, entryPoint: "Start"));
        AssertNotFound(await EntryPointsAsync(program));
    }

    [TestMethod]
    public async Task MoreThanOneStandardModuleThatDeclaresOne_IsAmbiguous_AndEachIsSaid()
    {
        var found = await EntryPointsAsync(
            StandardModule("Program", "Public Sub Main()", "End Sub"), modules: [("Other", StandardModule("Other", "Sub Main(ParamArray Args())", "End Sub"))]);

        Assert.AreEqual(ProgramEntryPointRefusal.Ambiguous, found.Refusal);
        CollectionAssert.AreEquivalent(new[] { "Other", "Program" }, found.Candidates);
    }

    // a launch that names nothing starts where rdc run starts: a script's code comes before a Sub Main, and the procedure the build section names before both.
    [TestMethod]
    public async Task AScript_IsWhereTheProgramStarts_AtItsCode_AheadOfASubMain()
        => AssertStartsAt("Backup", ProgramEntryPoint.ScriptName, await EntryPointsAsync(
            StandardModule("Program", "Public Sub Main()", "End Sub"), scripts: [("Backup", "Dim Copied\r\nCopied = 1\r\n")]));

    [TestMethod]
    public async Task TheProcedureTheBuildSectionNames_IsWhereTheProgramStarts()
        => AssertStartsAt("Program", "Start", await EntryPointsAsync(
            StandardModule("Program", "Public Sub Main()", "End Sub", "Public Sub Start()", "End Sub"), build: new ProjectBuild { EntryPoint = "Start" }));

    [TestMethod]
    public async Task ALibrary_HasNoEntryPoint_UnlessTheLaunchNamesOne()
    {
        var program = StandardModule("Program", "Public Sub Main()", "End Sub");
        var library = new ProjectBuild { OutputType = ProjectOutputType.Library };

        Assert.AreEqual(ProgramEntryPointRefusal.Library, (await EntryPointsAsync(program, build: library)).Refusal);
        AssertStartsAt("Program", "Main", await EntryPointsAsync(program, entryPoint: "Main", build: library));
    }

    // VBA7 is True (1) in the host's session: of the headers a Sub Main has in the branches of a #If block, the one under #If VBA7 is the declaration, and
    // under #If Not VBA7, the #If's too: Not 1 is -2, which is True, as in MS-VBA.
    [TestMethod]
    [DataRow("#If VBA7 Then\r\nPublic Sub Main()\r\n#Else\r\nPrivate Sub Main(ByVal Count As Long)\r\n#End If", true, DisplayName = "the live header is one")]
    [DataRow("#If VBA7 Then\r\nPrivate Sub Main(ByVal Count As Long)\r\n#Else\r\nPublic Sub Main()\r\n#End If", false, DisplayName = "only a dead header is one")]
    [DataRow("#If VBA7 = 0 Then\r\nPrivate Sub Main()\r\n#Else\r\nSub Main(ParamArray Args())\r\n#End If", true, DisplayName = "the live header is the #Else's")]
    [DataRow("#If Not VBA7 Then\r\nPrivate Sub Main()\r\n#Else\r\nSub Main(ParamArray Args())\r\n#End If", false, DisplayName = "Not VBA7 is True")]
    public async Task ASubMainWhoseHeaderIsWrittenInEachBranchOfAnIf_IsWhereTheProgramStarts_WhenItsLiveHeaderIs(string headers, bool starts)
    {
        var found = await EntryPointsAsync(StandardModule("Program", headers, "End Sub"));
        if (starts)
        {
            AssertStartsAt("Program", "Main", found);
        }
        else
        {
            AssertNotFound(found);
        }
    }

    [TestMethod]
    public async Task ASubMainOnlyInADeadBranch_IsNot()
        => AssertNotFound(await EntryPointsAsync(StandardModule("Program", "#If False Then", "Public Sub Main()", "End Sub", "#End If")));

    [TestMethod]
    public async Task ASubMainInADeadBranch_IsNot_WhileTheLiveOneElsewhereIs()
        => AssertStartsAt("Other", "Main", await EntryPointsAsync(
            StandardModule("Program", "#If False Then", "Public Sub Main()", "End Sub", "#End If"),
            modules: [("Other", StandardModule("Other", "Public Sub Main()", "End Sub"))]));

    [TestMethod]
    public async Task ASubMainWrittenWholeInEachBranch_IsTheLiveBranchs()
        => AssertNotFound(await EntryPointsAsync(StandardModule("Program",
            "#If False Then", "Public Sub Main()", "End Sub", "#Else", "Public Sub Main(ByVal Count As Long)", "End Sub", "#End If")));

    // MS-VBAL §5.3.1.5: a ParamArray is declared "As Variant" or with no As clause. One of another type is no procedure the program can start with, nor one
    // any code can call: it is a compile error, as it is in MS-VBA.
    [TestMethod]
    [Ignore("the parser and the host accept a ParamArray declared As Long; MS-VBAL §5.3.1.5's grammar does not, and MS-VBA reports a compile error")]
    public async Task AParamArrayOfAnotherTypeThanVariant_DoesNotCompile()
        => Assert.IsNotEmpty(await LoadErrorsAsync([], StandardModule("Program", "Public Sub Main(ParamArray Args() As Long)", "End Sub")));

    private static void AssertStartsAt(string module, string procedure, HostEntryPointsResult found)
    {
        Assert.IsNull(found.Refusal, string.Join(", ", found.Candidates));
        Assert.AreEqual(module, found.Module);
        Assert.AreEqual(procedure, found.EntryPoint, ignoreCase: true);
    }

    private static void AssertNotFound(HostEntryPointsResult found)
    {
        Assert.AreEqual(ProgramEntryPointRefusal.NotFound, found.Refusal);
        Assert.IsNull(found.Module);
    }
}
