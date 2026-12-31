using Microsoft.Extensions.Options;
using RDCore.Diagnostics;
using RDCore.Diagnostics.Analyzers;
using RDCore.Forms.Xaml;
using RDCore.Parsing;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Workspace.Forms;

namespace RDCore.Tests.Diagnostics;

/// <summary>
/// The names of a form's controls, which <c>RDC01001</c> and <c>RDC01002</c> judge where the form declares them: in the document of an RDForms form, and in
/// the text of a Visual Basic 6.0 one.
/// </summary>
[TestClass]
public sealed class FormControlNameTests
{
    private const string Board = """
        <Form xmlns="https://rubberduckvba.ca/schemas/rdforms" FormatVersion="1" Name="Form1" Caption="Board">
          <TextBox ContextMenu="Menu1" Name="txtName" />
          <Frame Name="Buttons">
            <CommandButton Name="Command1" Index="0" />
            <CommandButton Name="Command1" Index="1" />
          </Frame>
          <Label Caption="Label1" />
          <Menu Name="Menu1"><Menu Name="cmdOpen" /></Menu>
        </Form>
        """;

    private const string VisualBasicForm = """
        VERSION 5.00
        Begin VB.Form Form1
           Caption         =   "Command1"
           Begin VB.CommandButton Command1
              Caption         =   "Command1"
           End
           Begin VB.TextBox txtName
              Text            =   "Command1"
           End
        End
        Attribute VB_Name = "Board"
        Option Explicit
        """;

    private static readonly Uri Folder = new("file:///c:/ws/");

    private static IOptions<DiagnosticsOptions> Options(ControlNamesConvention controls = ControlNamesConvention.Allowed, params string[] prefixes)
        => Microsoft.Extensions.Options.Options.Create(new DiagnosticsOptions
        {
            HungarianNotation = new HungarianNotationOptions { ControlNames = controls, AllowedPrefixes = prefixes },
        });

    // each finding as the text it underlines, and where that begins.
    private static string[] Underlined(IModuleAnalyzer analyzer, string document, ModuleParseResult parse, string text)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        return [.. analyzer.Analyze(new ModuleAnalysisContext(new Uri(Folder, document), parse, null))
            .Select(finding => finding.Range)
            .Select(range => $"{range.Start.Line}: {lines[range.Start.Line][range.Start.Character..range.End.Character]}")];
    }

    private static string[] InDocument(IModuleAnalyzer analyzer, string document = "Board.xaml")
    {
        return Underlined(analyzer, document, new ModuleParseResult { Designer = FormXamlDocumentReader.DescriptorOf(Board) }, Board);
    }

    private static string[] InVisualBasicForm(IModuleAnalyzer analyzer)
        => Underlined(analyzer, "Form1.frm", ParseOfVisualBasicForm(), VisualBasicForm);

    private static ModuleParseResult ParseOfVisualBasicForm()
    {
        var parse = new ModuleParser().Parse(new Uri(Folder, "Form1.frm"), VisualBasicForm) with { Designer = FormDesigner.Read(VisualBasicForm) };
        Assert.IsTrue(parse.IsSuccess);
        return parse;
    }

    // a menu that a control shows is underlined where it is declared, a control array once, a control with no name nowhere, and the form in its module.
    [TestMethod]
    public void AMeaninglessControlName_IsReported_WhereTheFormsDocumentDeclaresIt()
        => Assert.AreEqual("3: Command1, 7: Menu1", string.Join(", ", InDocument(new UseMeaningfulIdentifierNamesAnalyzer(Options()))));

    [TestMethod]
    public void AMeaninglessControlName_IsReported_WhereAVisualBasicFormDeclaresIt()
        => Assert.AreEqual("3: Command1", string.Join(", ", InVisualBasicForm(new UseMeaningfulIdentifierNamesAnalyzer(Options()))));

    // the form's module has the form too, and the names are not in its text.
    [TestMethod]
    public void TheModuleOfTheForm_ReportsNoControl()
        => Assert.IsEmpty(InDocument(new UseMeaningfulIdentifierNamesAnalyzer(Options()), "Board.rdform"));

    [TestMethod]
    public void AControlsPrefix_IsAllowed_UnlessTheSettingReportsIt()
    {
        Assert.IsEmpty(InDocument(new HungarianNotationAnalyzer(Options())));
        Assert.IsEmpty(InVisualBasicForm(new HungarianNotationAnalyzer(Options())));

        var reported = new HungarianNotationAnalyzer(Options(ControlNamesConvention.Reported));
        Assert.AreEqual("1: txtName, 7: cmdOpen", string.Join(", ", InDocument(reported)));
        Assert.AreEqual("6: txtName", string.Join(", ", InVisualBasicForm(reported)));
    }

    [TestMethod]
    public void AnAllowedPrefix_IsAllowedOnAControlToo()
        => Assert.AreEqual("7: cmdOpen", string.Join(", ", InDocument(new HungarianNotationAnalyzer(Options(ControlNamesConvention.Reported, "txt")))));

    // it is renamed in the designer, and a name can be allowed.
    [TestMethod]
    public void TheFinding_OffersToAllowTheName_AndNoRename()
    {
        var form = FormDesigner.Read(VisualBasicForm);
        var finding = new UseMeaningfulIdentifierNamesAnalyzer(Options())
            .Analyze(new ModuleAnalysisContext(new Uri(Folder, "Form1.frm"), new ModuleParseResult { Designer = form }, null)).Single();

        Assert.AreEqual("Command1", finding.Fixes!.Setting!.Value);
        Assert.IsNull(finding.Fixes.Rename);
    }
}
