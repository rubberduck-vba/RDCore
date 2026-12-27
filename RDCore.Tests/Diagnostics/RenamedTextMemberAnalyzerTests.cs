using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics;
using RDCore.Diagnostics.Analyzers;
using RDCore.Forms.Xaml;
using RDCore.Parsing;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Semantics;
using RDCore.SDK.Server.ProtocolExtensions;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Tests.Cli;
using RDCore.Tests.Runtime.Libraries;
using RDCore.Tests.Workspace.Forms;
using MemberKind = RDCore.SDK.Runtime.Libraries.MemberKind;

namespace RDCore.Tests.Diagnostics;

/// <summary>
/// <c>RDC00426</c>: <c>.Text</c> on a TextBox, ComboBox or ListBox of RDForms, whose text is its <c>Value</c>, over the descriptions RDForms ships.
/// </summary>
[TestClass]
[TestCategory(TestCategories.Slow)]
public sealed class RenamedTextMemberAnalyzerTests
{
    private const string Document =
        "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"Form2\">\n" +
        "  <TextBox Name=\"Text1\" TabIndex=\"0\" />\n" +
        "  <ComboBox Name=\"Combo1\" TabIndex=\"1\" />\n" +
        "  <ListBox Name=\"List1\" TabIndex=\"2\" />\n" +
        "  <TextBox Name=\"Text2\" Index=\"0\" TabIndex=\"3\" />\n" +
        "  <TextBox Name=\"Text2\" Index=\"1\" TabIndex=\"4\" />\n" +
        "  <Label Name=\"Label1\" TabIndex=\"5\" />\n" +
        "  <CheckBox Name=\"Check1\" TabIndex=\"6\" />\n" +
        "</Form>\n";

    private const string FormHeader =
        "Attribute VB_Name = \"Form2\"\r\n" +
        "Attribute VB_GlobalNameSpace = False\r\n" +
        "Attribute VB_Creatable = False\r\n" +
        "Attribute VB_PredeclaredId = True\r\n" +
        "Attribute VB_Exposed = False\r\n" +
        "Option Explicit\r\n";

    private const string ProgramHeader = "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\n";

    private sealed record Analyzed(Uri Uri, string Source, ModuleSemanticsDto Model)
    {
        public ModuleAnalysisContext Context => new(Uri, new ModuleParser().Parse(Uri, Source), Model);

        public AnalyzerFinding[] Findings => [.. new RenamedTextMemberAnalyzer().Analyze(Context)];
    }

    // the lines of the code, separated by '|', are a module's procedures: the form's, or the Program module's.
    private static string SourceOf(string header, string code) => $"{header}{string.Join("\r\n", code.Split('|'))}\r\n";

    private static Analyzed Module(SemanticsPayload payload, string name, string file, string source)
    {
        var model = payload.Modules.Single(module => SymbolUri.ModuleNameOf(module.Module) == name);

        // the premise: the code compiles, so that no finding is the analyzer's answer, not the answer of code that was not bound.
        Assert.IsEmpty(model.Procedures.SelectMany(procedure => procedure.CompileErrors));
        return new(new Uri(Path.Combine(ModuleWorkspace.Root, file)), source, model);
    }

    private static async Task<Analyzed> OnAnRDFormsFormAsync(string module, string code)
    {
        var form = SourceOf(FormHeader, module == "Form2" ? code : "Public Sub Work()|End Sub");
        var program = SourceOf(ProgramHeader, module == "Program" ? code : "Public Sub Main()|End Sub");
        var libraries = new ModuleWorkspace.WorkspaceLibraries([], ShippedLibrariesTests.Platform) with
        {
            Outside = VisualBasicFormLifecycleTests.RDFormsWorld(),
        };
        var payload = await ModuleWorkspace.SemanticsAsync(
            [], program, language: SupportedLanguages.VB6, libraries: libraries,
            forms: [("Form2", form, FormXamlDocumentReader.DescriptorOf(Document))]);
        return module == "Form2" ? Module(payload, module, "Form2.rdform", form) : Module(payload, module, "Program.bas", program);
    }

    private static void AssertReportsTheName(Analyzed analyzed, AnalyzerFinding finding, string className)
    {
        Assert.AreEqual(RDCoreDiagnosticId.RenamedTextMember.ToCode(), finding.Code);
        Assert.AreEqual(DiagnosticSeverity.Warning, finding.Severity);
        Assert.AreEqual(finding.Range.Start.Line, finding.Range.End.Line);
        var line = analyzed.Source.Split("\r\n")[finding.Range.Start.Line];
        Assert.AreEqual("Text", line[finding.Range.Start.Character..finding.Range.End.Character], ignoreCase: true);
        StringAssert.Contains(finding.Message, className);
        StringAssert.Contains(finding.Message, "'Text'");
        StringAssert.Contains(finding.Message, "'Value'");
    }

    [TestMethod]
    [DataRow("Form2", "Public Sub Work()|Text1.Text = \"Oak\"|End Sub", "TextBox", 1, DisplayName = "assigned")]
    [DataRow("Form2", "Public Sub Work()|Debug.Print Me.Text1.Text|End Sub", "TextBox", 1, DisplayName = "through Me")]
    [DataRow("Form2", "Public Sub Work()|Debug.Print Text2(0).Text|End Sub", "TextBox", 1, DisplayName = "of a control array")]
    [DataRow("Program", "Public Sub Main()|Debug.Print Form2.Combo1.Text|End Sub", "ComboBox", 1, DisplayName = "from another module")]
    [DataRow("Form2", "Public Sub Work()|With List1|Debug.Print .Text|End With|End Sub", "ListBox", 1, DisplayName = "in a With block")]
    [DataRow("Form2", "Public Sub Work()|With Me|With .List1|Debug.Print .Text|End With|End With|End Sub", "ListBox", 1, DisplayName = "in the inner of two With blocks")]
    [DataRow("Program", "Public Sub Main(ByVal t As RDForms.TextBox)|Debug.Print t.Text|End Sub", "TextBox", 1, DisplayName = "of a parameter")]
    [DataRow("Program", "Private Function Box() As RDForms.TextBox|End Function|Public Sub Main()|Debug.Print Box.Text|End Sub", "TextBox", 1,
        DisplayName = "of a function's result")]
    [DataRow("Form2", "Public Sub Work()|text1.TEXT = \"Oak\"|End Sub", "TextBox", 1, DisplayName = "in another case")]
    [DataRow("Form2", "Public Sub Work()|Exit Sub|Text1.Text = \"Oak\"|End Sub", "TextBox", 1, DisplayName = "no run reaches")]
    [DataRow("Form2", "Public Sub Work()|Text1.Text = Text2(1).Text|End Sub", "TextBox", 2, DisplayName = "twice on a line")]
    public async Task TheTextOfAnRDFormsClass_IsReported(string module, string code, string className, int expected)
    {
        var analyzed = await OnAnRDFormsFormAsync(module, code);
        var findings = analyzed.Findings;

        Assert.HasCount(expected, findings);
        foreach (var finding in findings)
        {
            AssertReportsTheName(analyzed, finding, className);
        }
    }

    [TestMethod]
    [DataRow("Form2", "Public Sub Work()|Text1 = \"Oak\"|End Sub", DisplayName = "the default member")]
    [DataRow("Form2", "Public Sub Work()|Text1.Value = \"Oak\"|End Sub", DisplayName = "the Value")]
    [DataRow("Form2", "Public Sub Work()|Debug.Print Text1.SelText|End Sub", DisplayName = "another member")]
    [DataRow("Form2", "Public Sub Work()|Debug.Print List1.SelectedItem.Text|End Sub", DisplayName = "a selected item's Text")]
    [DataRow("Form2", "Public Sub Work()|With List1|With .SelectedItem|Debug.Print .Text|End With|End With|End Sub",
        DisplayName = "a selected item's Text, in a With block inside the list's")]
    [DataRow("Form2", "Public Sub Work()|Debug.Print List1.Items(0).Text|End Sub", DisplayName = "an item's Text")]
    [DataRow("Form2", "Public Sub Work()|Debug.Print Label1.Text|End Sub", DisplayName = "a Label")]
    [DataRow("Form2", "Public Sub Work()|Debug.Print Check1.Text|End Sub", DisplayName = "a CheckBox")]
    [DataRow("Form2", "Public Sub Work()|Dim c As Object|Set c = Text1|Debug.Print c.Text|End Sub", DisplayName = "an Object")]
    [DataRow("Form2", "Public Sub Work()|Dim c As Variant|Set c = Text1|Debug.Print c.Text|End Sub", DisplayName = "a Variant")]
    [DataRow("Form2", "Public Sub Work()|Dim c As Control|Set c = Text1|Debug.Print c.Text|End Sub", DisplayName = "a Control")]
    [DataRow("Program", "Public Sub Main(ByVal t As VB.TextBox)|Debug.Print t.Text|End Sub", DisplayName = "VB's TextBox")]
    [DataRow("Form2", "Public Sub Work()|Debug.Print CallByName(Text1, \"Text\", VbGet)|End Sub", DisplayName = "a name in a string")]
    public async Task AnyOtherAccess_IsNotReported(string module, string code)
        => Assert.IsEmpty((await OnAnRDFormsFormAsync(module, code)).Findings);

    [TestMethod]
    public async Task TheFix_WritesValue_WhichTheClassDeclares()
    {
        var analyzed = await OnAnRDFormsFormAsync("Form2", "Public Sub Work()|Text1.Text = \"Oak\"|End Sub");

        var fix = analyzed.Findings.Single().Fixes!.Edits.Single();
        StringAssert.Contains(fix.Title, "'Value'");
        var made = fix.Edits.ApplyTo(analyzed.Source);
        StringAssert.Contains(made, "\r\nText1.Value = \"Oak\"\r\n");

        var again = await OnAnRDFormsFormAsync("Form2", made[FormHeader.Length..].TrimEnd().Replace("\r\n", "|", StringComparison.Ordinal));
        Assert.IsEmpty(again.Findings);
        var access = again.Context.ParseResult.SyntaxTree!.Descendants().OfType<MemberAccessExpressionNode>().Single();
        Assert.IsNotNull(again.Model.Procedures.SelectMany(procedure => procedure.Expressions).First(fact => fact.Node == access.Identity).Binding);
    }

    [TestMethod]
    public async Task AVariableOfAnRDFormsClass_IsReportedOnce()
    {
        var analyzed = await OnAnRDFormsFormAsync("Program", "Public Sub Main()|Dim t As RDForms.TextBox|Debug.Print t.Text|End Sub");

        AssertReportsTheName(analyzed, Assert.ContainsSingle(analyzed.Findings), "TextBox");
        Assert.IsEmpty(new MemberNotOnDeclaredInterfaceAnalyzer().Analyze(analyzed.Context).ToArray());
    }

    private static async Task<Analyzed> InAProgramAsync(ModuleWorkspace.WorkspaceLibraries libraries, string code)
    {
        var program = SourceOf(ProgramHeader, code);
        var payload = await ModuleWorkspace.SemanticsAsync([], program, libraries: libraries);
        return Module(payload, "Program", "Program.bas", program);
    }

    [TestMethod]
    public async Task AnotherLibrarysListBox_IsNotReported()
    {
        var analyzed = await InAProgramAsync(
            new(["Excel"], ShippedLibrariesTests.Platform), "Public Sub Main()|Dim l As Excel.ListBox|Debug.Print l.Text|End Sub");

        Assert.IsEmpty(analyzed.Findings);
        Assert.ContainsSingle(new MemberNotOnDeclaredInterfaceAnalyzer().Analyze(analyzed.Context).ToArray());
    }

    // a .frm and a UserForm, whose classes declare Text, are not RDForms'.
    [TestMethod]
    [DataRow("VB.Form", "VB.TextBox", DisplayName = "a .frm")]
    [DataRow("{C62A69F0-16DC-11CE-9E98-00AA00574A4F}", "MSForms.TextBox", DisplayName = "a UserForm")]
    public async Task TheTextOfALegacyFormsTextBox_IsNotReported(string designerClass, string controlClass)
    {
        var visualBasic = designerClass == "VB.Form";
        var form = "VERSION 5.00\r\n" +
                   $"Begin {designerClass} Form1 \r\n" +
                   "   Caption         =   \"Form1\"\r\n" +
                   (visualBasic ? "   Begin VB.TextBox Text1 \r\n      TabIndex        =   0\r\n   End\r\n" : "   OleObjectBlob   =   \"Form1.frx\":0000\r\n") +
                   "End\r\n" +
                   "Attribute VB_Name = \"Form1\"\r\n" +
                   "Attribute VB_GlobalNameSpace = False\r\n" +
                   "Attribute VB_Creatable = False\r\n" +
                   "Attribute VB_PredeclaredId = True\r\n" +
                   "Attribute VB_Exposed = False\r\n" +
                   "Option Explicit\r\n" +
                   "Public Sub Work()\r\n    Text1.Text = \"Oak\"\r\nEnd Sub\r\n";
        var designer = visualBasic
            ? FormDesigner.Read(form)!
            : new FormDescriptor(
                "Form1", FormDesignerKind.MSForms, new FormControlClass("MSForms", "UserForm", FormDesigner.MSFormsClassId),
                new Dictionary<string, string> { ["Caption"] = "Form1" },
                [new FormControlDescriptor("Text1", new FormControlClass("MSForms", "TextBox"), TabIndex: null, Index: null, [])]);
        var payload = await ModuleWorkspace.SemanticsAsync(
            [], SourceOf(ProgramHeader, "Public Sub Main()|End Sub"), language: visualBasic ? SupportedLanguages.VB6 : null,
            libraries: new(visualBasic ? [] : ["MSForms"], ShippedLibrariesTests.Platform), forms: [("Form1", form, designer)]);
        var analyzed = Module(payload, "Form1", "Form1.frm", form);

        // the premise: the access is bound to the control's class, the one named here.
        Assert.IsTrue(analyzed.Model.Procedures.SelectMany(procedure => procedure.Expressions)
            .Any(fact => fact.DeclaredType == controlClass[(controlClass.IndexOf('.') + 1)..] && fact.DefaultMember is not null));
        Assert.IsEmpty(analyzed.Findings);
    }

    // a class that no library the platform ships has: each row is one thing that tells the access the analyzer reports from another.
    [TestMethod]
    [DataRow("ListBox", false, "Value", 1, DisplayName = "no Text, and written as Value: reported")]
    [DataRow("TextBox", true, "Value", 0, DisplayName = "a Text it declares")]
    [DataRow("ComboBox", false, "Caption", 0, DisplayName = "written as another member")]
    [DataRow("Slider", false, "Value", 0, DisplayName = "another class")]
    public async Task OnlyAMissingTextOfAClassWrittenAsValue_IsReported(string className, bool declaresText, string writtenAs, int expected)
    {
        List<MemberDescription> members =
        [
            new()
            {
                Name = "_Default", Kind = MemberKind.PropertyGet, Type = "String", DispId = 0, IsHidden = true,
                WrittenAs = new DefaultMemberNames(null, writtenAs),
            },
            new() { Name = writtenAs, Kind = MemberKind.PropertyGet, Type = "String" },
        ];
        if (declaresText)
        {
            members.Add(new() { Name = "Text", Kind = MemberKind.PropertyGet, Type = "String" });
        }

        var library = new LibraryDescription { Name = "Other", Classes = [new ClassDescription { Name = className, Members = [.. members] }] };

        var analyzed = await InAProgramAsync(
            new(["Other"], new InMemoryLibrarySource(library)), $"Public Sub Main()|Dim c As Other.{className}|Debug.Print c.Text|End Sub");

        Assert.HasCount(expected, analyzed.Findings);
    }
}
