using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics;
using RDCore.Diagnostics.Analyzers;
using RDCore.Parsing;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.Diagnostics;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Tests.Cli;
using RDCore.Tests.Runtime.Libraries;
using MemberKind = RDCore.SDK.Runtime.Libraries.MemberKind;

namespace RDCore.Tests.Diagnostics;

/// <summary>
/// <c>On Error GoTo -1</c> (<c>RDC00211</c>), an <c>On Error Resume Next</c> that nothing follows (<c>RDC00212</c>), a constant that states no type
/// (<c>RDC00117</c>), and an underscore in a member of the interface of a class (<c>RDC00408</c>).
/// </summary>
[TestClass]
public sealed class ErrorConstNamingAnalyzerTests
{
    private static string Module(string source) => $"Attribute VB_Name = \"Program\"\r\n{source.ReplaceLineEndings("\r\n")}\r\n";

    private static readonly Uri Program = new(Path.Combine(ModuleWorkspace.Root, "Program.bas"));

    private static AnalyzerFinding[] Run(IModuleAnalyzer analyzer, string source, ModuleSemanticsDto? semantics = null, Uri? uri = null)
    {
        uri ??= Program;
        var parsed = new ModuleParser().Parse(uri, source);
        Assert.IsEmpty(parsed.SyntaxErrors, string.Join("; ", parsed.SyntaxErrors.Select(error => error.Verbose)));
        return [.. analyzer.Analyze(new ModuleAnalysisContext(uri, parsed, semantics)).OrderBy(finding => finding.Range.Start)];
    }

    private static int[] Lines(AnalyzerFinding[] findings) => [.. findings.Select(finding => finding.Range.Start.Line)];

    private static void AssertAre(AnalyzerFinding[] findings, RDCoreDiagnosticId id, DiagnosticSeverity severity)
        => Assert.IsTrue(findings.All(finding => finding.Severity == severity && finding.Id == id), string.Join("; ", findings.Select(finding => finding.Message)));

    private static string Text(string source, AnalyzerFinding finding)
    {
        var line = source.ReplaceLineEndings("\n").Split('\n')[finding.Range.Start.Line];
        return line[finding.Range.Start.Character..finding.Range.End.Character];
    }

    #region RDC00211 On Error GoTo -1

    [TestMethod]
    public void OnErrorGoToMinusOne_IsReported()
    {
        var source = Module("Public Sub DoSomething()\n    On Error GoTo Handler\n    Exit Sub\nHandler:\n    On Error GoTo -1\n    On Error GoTo 0\nEnd Sub");
        var findings = Run(new OnErrorGoToMinusOneAnalyzer(), source);

        CollectionAssert.AreEqual(new[] { 5 }, Lines(findings), "neither a label nor 0");
        AssertAre(findings, RDCoreDiagnosticId.OnErrorGoToMinusOne, DiagnosticSeverity.Hint);
        Assert.AreEqual("On Error GoTo -1", Text(source, findings[0]));
    }

    #endregion

    #region RDC00212 On Error Resume Next that no On Error GoTo follows

    [TestMethod]
    public void AResumeNextThatNothingFollows_IsReported()
    {
        var source = Module("Public Sub DoSomething()\n    On Error Resume Next\n    Debug.Print 1 / 0\nEnd Sub");
        var findings = Run(new UnrestoredOnErrorResumeNextAnalyzer(), source);

        CollectionAssert.AreEqual(new[] { 2 }, Lines(findings));
        AssertAre(findings, RDCoreDiagnosticId.UnrestoredOnErrorResumeNext, DiagnosticSeverity.Warning);
        Assert.AreEqual("On Error Resume Next", Text(source, findings[0]));
    }

    [TestMethod]
    [DataRow("On Error GoTo 0", DisplayName = "GoTo 0")]
    [DataRow("On Error GoTo Handler", DisplayName = "GoTo a label")]
    public void AnOnErrorGoToAfterIt_SetsAnotherPolicy(string after)
        => Assert.IsEmpty(Run(new UnrestoredOnErrorResumeNextAnalyzer(),
            Module($"Public Sub DoSomething()\n    On Error Resume Next\n    Debug.Print 1 / 0\n    {after}\n    Exit Sub\nHandler:\nEnd Sub")));

    [TestMethod]
    public void OnErrorGoToMinusOne_KeepsResumeNext()
        => CollectionAssert.AreEqual(new[] { 2 }, Lines(Run(new UnrestoredOnErrorResumeNextAnalyzer(),
            Module("Public Sub DoSomething()\n    On Error Resume Next\n    Debug.Print 1 / 0\n    On Error GoTo -1\n    Debug.Print 1 / 0\nEnd Sub"))),
            "-1 ends the error being handled and keeps the policy");

    [TestMethod]
    public void EachProcedure_IsReadByItself()
    {
        var findings = Run(new UnrestoredOnErrorResumeNextAnalyzer(), Module(
            "Public Sub First()\n    On Error GoTo 0\n    If True Then\n        On Error Resume Next\n    End If\nEnd Sub\nPublic Sub Second()\n    On Error Resume Next\n    On Error GoTo 0\nEnd Sub"));

        CollectionAssert.AreEqual(new[] { 4 }, Lines(findings), "a statement in a block counts, and the second procedure restores its own");
    }

    #endregion

    #region RDC00117 a constant that states no type

    [TestMethod]
    public void AConstantWithNoType_IsReported()
    {
        var source = Module("Private Const myInteger = 12345\nPrivate Const myLong As Long = 12345\nPrivate Const myShort% = 12345\nPublic Sub DoSomething()\n    Const local = \"a\"\nEnd Sub");
        var findings = Run(new ImplicitConstantTypeAnalyzer(), source);

        CollectionAssert.AreEqual(new[] { 1, 5 }, Lines(findings), "neither As nor a type character, of the module and of a procedure");
        AssertAre(findings, RDCoreDiagnosticId.ImplicitConstantType, DiagnosticSeverity.Information);
        Assert.AreEqual("myInteger", Text(source, findings[0]));
        StringAssert.Contains(findings[1].Message, "'local'");
    }

    // Rubberduck's implicitly typed Const inspection reads constants only, and an Enum's members are none.
    [TestMethod]
    public void TheMembersOfAnEnum_AreNotReported()
        => Assert.IsEmpty(Run(new ImplicitConstantTypeAnalyzer(), Module("Public Enum Colour\n    Red\n    Green = 2\nEnd Enum\nPrivate Enum Size\n    Small = 1\nEnd Enum")));

    #endregion

    #region RDC00408 an underscore in a member of the interface of a class

    private static async Task<AnalyzerFinding[]> ClassAsync(string name, params string[] lines)
    {
        var button = ModuleWorkspace.ClassModule("Button", "Public Event Click()", "Public Sub Press()", "    RaiseEvent Click", "End Sub");
        var shape = ModuleWorkspace.ClassModule("IShape", "Public Sub Draw()", "End Sub");
        var source = ModuleWorkspace.ClassModule(name, lines);
        var payload = await ModuleWorkspace.SemanticsAsync([("Button", button), ("IShape", shape), (name, source)], "Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\nEnd Sub\r\n");
        var model = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == name);
        return Run(new UnderscoreInPublicClassMemberAnalyzer(), source, model, new Uri(Path.Combine(ModuleWorkspace.Root, $"{name}.cls")));
    }

    [TestMethod]
    public async Task APublicMemberWithAnUnderscore_MakesTheClassImpossibleToImplement()
    {
        var findings = await ClassAsync("Widget",
            "Public Max_Size As Long",
            "Public Sub Do_Something()", "End Sub",
            "Function Get_Value() As Long", "End Function",
            "Public Sub DoSomething()", "End Sub");

        Assert.HasCount(3, findings, "a Public variable, and a Public and an implicitly public procedure");
        AssertAre(findings, RDCoreDiagnosticId.UnderscoreInPublicClassMember, DiagnosticSeverity.Warning);
        StringAssert.Contains(findings[1].Message, "'Do_Something'");
    }

    [TestMethod]
    public async Task APrivateMember_AnImplementation_AndAHandler_AreNotInTheInterface()
        => Assert.IsEmpty(await ClassAsync("Square",
            "Implements IShape", "Private WithEvents Source As Button", "Private Max_Size As Long", "Dim Min_Size As Long",
            "Private Sub Do_Something()", "    Dim local_value As Long", "End Sub",
            "Public Sub IShape_Draw()", "End Sub",
            "Public Sub Source_Click()", "End Sub"));

    // Microsoft Forms' UserForm, as `rdc export-library` describes FM20.DLL: hidden members whose names start with an underscore.
    private static readonly ModuleWorkspace.WorkspaceLibraries MSForms = new(["MSForms"], new InMemoryLibrarySource(new LibraryDescription
    {
        Name = "MSForms",
        Classes =
        [
            new ClassDescription
            {
                Name = "UserForm",
                Members =
                [
                    new MemberDescription { Name = "Caption", Kind = MemberKind.PropertyGet, Type = "String" },
                    new MemberDescription { Name = "_GetInsideWidth", Kind = MemberKind.Method, Type = "Single" },
                    new MemberDescription { Name = "_Font_Reserved", Kind = MemberKind.PropertyGet, Type = "Long" },
                ],
            },
        ],
    }));

    [TestMethod]
    public async Task AUserFormsCode_IsInItsInterface_AndTheMembersItsDesignerDeclaresAreNotReported()
    {
        var form = "VERSION 5.00\r\n" +
                   "Begin {C62A69F0-16DC-11CE-9E98-00AA00574A4F} Form1 \r\n" +
                   "   Caption         =   \"Form1\"\r\n" +
                   "   OleObjectBlob   =   \"Form1.frx\":0000\r\n" +
                   "End\r\n" +
                   "Attribute VB_Name = \"Form1\"\r\n" +
                   "Attribute VB_GlobalNameSpace = False\r\n" +
                   "Attribute VB_Creatable = False\r\n" +
                   "Attribute VB_PredeclaredId = True\r\n" +
                   "Attribute VB_Exposed = False\r\n" +
                   "Option Explicit\r\n" +
                   "Public Sub Do_Something()\r\n" +
                   "End Sub\r\n";
        var designer = new FormDescriptor(
            "Form1", FormDesignerKind.MSForms, new FormControlClass("MSForms", "UserForm", FormDesigner.MSFormsClassId),
            new Dictionary<string, string> { ["Caption"] = "Form1" }, []);
        var payload = await ModuleWorkspace.SemanticsAsync(
            [], "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\n", libraries: MSForms, forms: [("Form1", form, designer)]);
        var model = payload.Modules.Single(module => SymbolUri.ModuleNameOf(module.Module) == "Form1");
        Assert.IsTrue(model.Declarations.Any(declaration => declaration.Name == "_GetInsideWidth"), "the designer declares Microsoft Forms' members on the form's class");

        var findings = Run(new UnderscoreInPublicClassMemberAnalyzer(), form, model, new Uri(Path.Combine(ModuleWorkspace.Root, "Form1.frm")));

        Assert.HasCount(1, findings, string.Join("; ", findings.Select(finding => finding.Message)));
        StringAssert.Contains(findings[0].Message, "'Do_Something'");
    }

    // a Visual Basic 6.0 form, as VB6 saves it: its designer's block, the attributes of the module, and its code.
    private static string VisualBasicForm(params string[] code) => string.Join("\r\n", [
        "VERSION 5.00",
        "Begin VB.Form Form1 ",
        "   Caption         =   \"Form1\"",
        "   ClientHeight    =   3195",
        "   Begin VB.CommandButton Command1 ",
        "      Caption         =   \"Command1\"",
        "      TabIndex        =   0",
        "   End",
        "End",
        "Attribute VB_Name = \"Form1\"",
        "Attribute VB_GlobalNameSpace = False",
        "Attribute VB_Creatable = False",
        "Attribute VB_PredeclaredId = True",
        "Attribute VB_Exposed = False",
        "Option Explicit",
        .. code,
        string.Empty]);

    // the form diagnosed as the language server has the Diagnostics extension diagnose it: its parse has what its designer declares, and it reaches the
    // extension through the wire, with the host's model of its module; and the analyzer run on it directly. Both report the same findings, with the same
    // messages. The code diagnosed is the form's own, or code given in its place; either way, the host's model of the form is the model of that code.
    private static async Task<string[]> VisualBasicFormAsync(string form, string? code = null)
    {
        var designer = FormDesigner.Read(form)!;
        var payload = await ModuleWorkspace.SemanticsAsync(
            [], "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\n", language: SupportedLanguages.VB6,
            libraries: new ModuleWorkspace.WorkspaceLibraries([], ShippedLibrariesTests.Platform),
            forms: [("Form1", form, designer)]);
        var model = payload.Modules.Single(module => SymbolUri.ModuleNameOf(module.Module) == "Form1");
        Assert.IsTrue(model.Declarations.Any(declaration => declaration.Name == "_Default"), "the designer declares the VB Form's members on the form's class");

        var uri = Platform.Wire.FileUri(Path.Combine(ModuleWorkspace.Root, "Form1.frm"));
        code ??= form;
        var found = Run(new UnderscoreInPublicClassMemberAnalyzer(), code, model, uri).Select(finding => finding.Message).ToArray();
        var parse = new ModuleParser().Parse(uri, code) with { Designer = designer };
        var response = await new RDCore.Diagnostics.Handlers.DiagnoseDocumentHandler(
                new DiagnosticFactory(), [new UnderscoreInPublicClassMemberAnalyzer()], Microsoft.Extensions.Logging.Abstractions.NullLogger<RDCore.Diagnostics.Handlers.DiagnoseDocumentHandler>.Instance)
            .Handle(new DiagnoseDocumentParams { Json = PlatformJson.Serialize(new DiagnoseDocumentPayload(uri, 1, parse, model)) }, CancellationToken.None);
        var reported = response.Diagnostics.Where(diagnostic => diagnostic.Code?.String == "RDC00408").Select(diagnostic => diagnostic.Message).ToArray();

        CollectionAssert.AreEqual(found, reported, $"found: {string.Join("; ", found)}; reported: {string.Join("; ", reported)}");
        return found;
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AVisualBasicFormsDesigner_DeclaresNothingReported()
    {
        var reported = await VisualBasicFormAsync(VisualBasicForm());

        Assert.IsEmpty(reported, string.Join("; ", reported));
    }

    // the form's code as its code window holds it, with no designer block and no attributes: its first procedure starts at the start, where the host places
    // the members the designer declares, which no code holds; it declares none of them.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AVisualBasicFormsCode_FromItsFirstLine_IsNoDeclarationOfItsDesigner()
    {
        var reported = await VisualBasicFormAsync(VisualBasicForm("Private Sub Form_Load()", "End Sub"), "Private Sub Form_Load()\r\nEnd Sub\r\n");

        Assert.IsEmpty(reported, string.Join("; ", reported));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AVisualBasicFormsCode_IsInItsInterface()
    {
        var reported = await VisualBasicFormAsync(VisualBasicForm("Public Sub Do_Something()", "End Sub"));

        Assert.HasCount(1, reported, string.Join("; ", reported));
        StringAssert.Contains(reported[0], "'Do_Something'");
    }

    [TestMethod]
    public void AStandardModule_HasNoInterface()
        => Assert.IsEmpty(Run(new UnderscoreInPublicClassMemberAnalyzer(), Module("Public Sub Do_Something()\nEnd Sub"), new ModuleSemanticsDto(Program, true, [], [], [])));

    #endregion
}
