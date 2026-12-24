using System.IO.Abstractions.TestingHelpers;
using RDCore.Forms.Porting;
using RDCore.Forms.Xaml;
using RDCore.SDK.Client;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Symbols;
using RDCore.Tests.Cli;
using RDCore.Tests.Symbols;
using RDCore.Tests.Workspace.Forms;

namespace RDCore.Tests.External;

/// <summary>
/// A VB6 form's Change and Click handlers run where they ran before the form was ported to RDForms: the same program prints the same lines with the
/// <c>.frm</c>, which hears VB6's events, and with the <c>.rdform</c> and <c>.xaml</c> the port makes, which hear RDForms' Changed and SelectionChanged. Both are
/// hosted by RDForms, headless. The port reads the form alone: the program's own code is not the subject. A UserForm's ListBox Click handler runs as often
/// as Excel raises it, after the port.
/// </summary>
[TestClass]
[TestCategory("External host")]
[TestCategory(TestCategories.Slow)]
public sealed class PortedHandlersTests
{
    private static string Lines(params string[] lines) => string.Join("\r\n", lines) + "\r\n";

    // Form1: a TextBox, a CheckBox, two OptionButtons and an array of two, a ComboBox of style 0 and a ListBox, with a handler of each that prints what it is.
    private static readonly string Form1 = Lines(
        "VERSION 5.00",
        "Begin VB.Form Form1 ",
        "   Caption         =   \"Form1\"",
        "   ClientHeight    =   3195",
        "   ClientWidth     =   4680",
        "   Begin VB.TextBox Text1 ",
        "      Height          =   285",
        "      Left            =   480",
        "      TabIndex        =   0",
        "   End",
        "   Begin VB.CheckBox Check1 ",
        "      Height          =   285",
        "      TabIndex        =   1",
        "   End",
        "   Begin VB.OptionButton Option1 ",
        "      Height          =   285",
        "      TabIndex        =   2",
        "   End",
        "   Begin VB.OptionButton Option2 ",
        "      Height          =   285",
        "      TabIndex        =   3",
        "   End",
        "   Begin VB.OptionButton Opt ",
        "      Height          =   285",
        "      Index           =   0",
        "      TabIndex        =   4",
        "   End",
        "   Begin VB.OptionButton Opt ",
        "      Height          =   285",
        "      Index           =   1",
        "      TabIndex        =   5",
        "   End",
        "   Begin VB.ComboBox Combo1 ",
        "      Height          =   315",
        "      Style           =   0  'Dropdown Combo",
        "      TabIndex        =   6",
        "   End",
        "   Begin VB.ListBox List1 ",
        "      Height          =   645",
        "      TabIndex        =   7",
        "   End",
        "End",
        "Attribute VB_Name = \"Form1\"",
        "Attribute VB_GlobalNameSpace = False",
        "Attribute VB_Creatable = False",
        "Attribute VB_PredeclaredId = True",
        "Attribute VB_Exposed = False",
        "Option Explicit",
        "Private Sub Form_Load()",
        "    Debug.Print \"Load\"",
        "    Combo1.AddItem \"one\"",
        "    Combo1.AddItem \"two\"",
        "    List1.AddItem \"a\"",
        "    List1.AddItem \"b\"",
        "End Sub",
        "Private Sub Text1_Change()",
        "    Debug.Print \"T1 Change \"; Text1.Text",
        "End Sub",
        "Private Sub Check1_Click()",
        "    Debug.Print \"K1 Click\"",
        "End Sub",
        "Private Sub Option1_Click()",
        "    Debug.Print \"O1 Click\"",
        "End Sub",
        "Private Sub Option2_Click()",
        "    Debug.Print \"O2 Click\"",
        "End Sub",
        "Private Sub Opt_Click(Index As Integer)",
        "    Debug.Print \"Opt Click \"; Index",
        "End Sub",
        "Private Sub Combo1_Change()",
        "    Debug.Print \"C1 Change \"; Combo1.Text; Combo1.ListIndex",
        "End Sub",
        "Private Sub Combo1_Click()",
        "    Debug.Print \"C1 Click \"; Combo1.ListIndex",
        "End Sub",
        "Private Sub List1_Click()",
        "    Debug.Print \"L1 Click \"; List1.ListIndex",
        "End Sub",
        "Public Sub Poke()",
        "    Check1_Click",
        "End Sub",
        "Public Sub Place(ByVal x As Object)",
        "    x.Left = Text1.Left + 120",
        "End Sub");

    // a class of the project with a member of the name of a control's.
    private static readonly string Marker = Lines("Attribute VB_Name = \"Marker\"", "Option Explicit", "Public Left As Long");

    private static string Program(string main)
        => Lines("Attribute VB_Name = \"Program\"", "Option Explicit", "Public Sub Main()", "    Load Form1", $"    {main}", "    Unload Form1", "End Sub");

    private static ModuleWorkspace.WorkspaceLibraries Libraries
        => new ModuleWorkspace.WorkspaceLibraries([], VisualBasicFormLifecycleTests.Shipped) with { Outside = VisualBasicFormLifecycleTests.RDFormsWorld() };

    // the port of Form1, or of another form of its name, in a project of the other modules: its .rdform's code and the .xaml's form.
    private static async Task<(string Code, FormDescriptor Designer)> PortedAsync(string? form = null, params (string File, string Source)[] others)
    {
        var source = form ?? Form1;
        var folder = Path.Combine(Path.GetTempPath(), "rdcore-form-porter");
        var (composition, modules) = FormPortCodeTests.Compose([("Form1.frm", source), .. others]);
        var port = FormPorter.Port(new FormPortRequest(FormPortCodeTests.ModuleOf("Form1"), new Uri(Path.Combine(folder, "Form1.frm")), source, false, _ => false, null),
            composition, modules);
        Assert.IsFalse(port.IsRefused, port.Refusal?.Message);
        var files = new MockFileSystem(new Dictionary<string, MockFileData> { [Path.Combine(folder, "Form1.frm")] = new(source) });
        var applied = await new WorkspaceEditFiles(files, ModuleFileText.DefaultAnsiCodePage).ApplyAsync(port.Edit, _ => null, CancellationToken.None);
        Assert.IsTrue(applied.Applied, applied.FailureReason);
        return (files.File.ReadAllText(Path.Combine(folder, "Form1.rdform")), FormXamlDocumentReader.DescriptorOf(files.File.ReadAllText(Path.Combine(folder, "Form1.xaml"))));
    }

    [TestMethod]
    [DataRow("Form1.Text1.Text = \"x\"", new[] { "T1 Change x" }, DisplayName = "a TextBox's text set")]
    [DataRow("Form1.Text1.Text = Form1.Text1.Text", new string[0], DisplayName = "a TextBox's text set to what it is")]
    [DataRow("Form1.Check1.Value = 1: Form1.Check1.Value = 0", new[] { "K1 Click", "K1 Click" }, DisplayName = "a CheckBox checked and cleared")]
    [DataRow("Form1.Option1.Value = True: Form1.Option2.Value = True", new[] { "O1 Click", "O2 Click" }, DisplayName = "an OptionButton selected, then another")]
    // Debug.Print writes a number that is not negative after a space.
    [DataRow("Form1.Opt(1).Value = True", new[] { "Opt Click  1" }, DisplayName = "an element of an OptionButton array selected")]
    [DataRow("Form1.Combo1.ListIndex = 1", new[] { "C1 Click  1" }, DisplayName = "a ComboBox's pick")]
    [DataRow("Form1.Combo1.Text = \"typed\"", new[] { "C1 Change typed-1" }, DisplayName = "a ComboBox's text set")]
    [DataRow("Form1.Combo1.ListIndex = 1: Form1.Combo1.Text = \"typed\"", new[] { "C1 Click  1", "C1 Change typed-1" }, DisplayName = "a pick, then text set")]
    [DataRow("Form1.List1.ListIndex = 0: Form1.List1.ListIndex = -1", new[] { "L1 Click  0", "L1 Click -1" }, DisplayName = "a ListBox's item selected, then none")]
    [DataRow("Form1.Poke", new[] { "K1 Click" }, DisplayName = "a handler called by name")]
    [DataRow("Dim m As New Marker: Form1.Place m: Debug.Print m.Left", new[] { " 600" }, DisplayName = "a length given to an object that is not the form's")]
    public async Task TheProgram_PrintsTheSame_BeforeAndAfterTheFormIsPorted(string main, string[] expected)
    {
        var before = await ModuleWorkspace.RunAsync(
            [("Marker", Marker)], Program(main), Libraries, [("Form1", Form1, FormDesigner.Read(Form1)!)], SupportedLanguages.VB6);
        var (code, designer) = await PortedAsync();
        var after = await ModuleWorkspace.RunAsync([("Marker", Marker)], Program(main), Libraries, [("Form1", code, designer)], SupportedLanguages.VB6);

        CollectionAssert.AreEqual(new[] { "Load" }.Concat(expected).ToArray(), before, "the .frm: " + string.Join(" | ", before));
        CollectionAssert.AreEqual(new[] { "Load" }.Concat(expected).ToArray(), after, "the port: " + string.Join(" | ", after));
    }

    // Paste is a member of an RDForms form and not of a VB6 form: the form's code still calls the program's.
    [TestMethod]
    public async Task TheProgramsProcedure_NamedLikeAMemberTheFormGains_IsCalled_BeforeAndAfterTheFormIsPorted()
    {
        var form = Form1.Replace("    Debug.Print \"Load\"", "    Paste");
        var program = Program("Debug.Print \"loaded\"") + Lines("Public Sub Paste()", "    Debug.Print \"pasted\"", "End Sub");

        var before = await ModuleWorkspace.RunAsync([], program, Libraries, [("Form1", form, FormDesigner.Read(form)!)], SupportedLanguages.VB6);
        var (code, designer) = await PortedAsync(form, ("Program.bas", program));
        var after = await ModuleWorkspace.RunAsync([], program, Libraries, [("Form1", code, designer)], SupportedLanguages.VB6);

        CollectionAssert.AreEqual(new[] { "pasted", "loaded" }, before, "the .frm: " + string.Join(" | ", before));
        CollectionAssert.AreEqual(new[] { "pasted", "loaded" }, after, "the port: " + string.Join(" | ", after));
    }

    // UserForm1: a ListBox, with a Click handler that prints what it is. Its designer is the one its .frx gives, without the .frx.
    private static readonly string UserForm1 = Lines(
        "VERSION 5.00",
        "Begin {C62A69F0-16DC-11CE-9E98-00AA00574A4F} UserForm1 ",
        "   Caption         =   \"UserForm1\"",
        "End",
        "Attribute VB_Name = \"UserForm1\"",
        "Attribute VB_GlobalNameSpace = False",
        "Attribute VB_Creatable = False",
        "Attribute VB_PredeclaredId = True",
        "Attribute VB_Exposed = False",
        "Option Explicit",
        "Private Sub List1_Click()",
        "    Debug.Print \"L1 Click \"; List1.ListIndex",
        "End Sub");

    // the port of UserForm1's code, whose List1 selects one item or more than one, as an .rdform: the code the port writes, from the module's first line.
    private static string PortedUserForm(bool multiSelect)
    {
        var designer = new FormDescriptor("UserForm1", FormDesignerKind.MSForms, new FormControlClass("MSForms", "UserForm"), new Dictionary<string, string>(),
            [new FormControlDescriptor("List1", new FormControlClass("MSForms", "ListBox"), null, null, [])]);
        var (composition, modules) = FormPortCodeTests.Compose([("UserForm1.frm", UserForm1, ReadOnlyMemory<byte>.Empty)], _ => designer);
        var uses = FormPortCode.UsesOf(FormsPortMap.MSForms, FormPortCodeTests.ModuleOf("UserForm1"), designer, UserForm1, FormScale.Twips, modules, composition,
            FormPortCodeTests.SuppressionsOfAList1(multiSelect ? RDCore.Forms.Model.ListBoxMultiSelect.Simple : RDCore.Forms.Model.ListBoxMultiSelect.None));

        var lines = UserForm1.Split("\r\n").ToList();
        var edits = FormCodeEdits.Of(uses.SelectMany(use => use.Edits)).Values.SelectMany(each => each)
            .OrderByDescending(edit => edit.Range.Start.Line).ThenByDescending(edit => edit.Range.Start.Character);
        foreach (var edit in edits)
        {
            var text = string.Join("\r\n", lines);
            var start = Offset(lines, edit.Range.Start.Line, edit.Range.Start.Character);
            var end = Offset(lines, edit.Range.End.Line, edit.Range.End.Character);
            lines = (text[..start] + edit.NewText + text[end..]).Split("\r\n").ToList();
        }

        return string.Join("\r\n", lines.SkipWhile(line => !line.StartsWith("Attribute VB_Name", StringComparison.Ordinal)));
    }

    private static int Offset(List<string> lines, int line, int character) => lines.Take(line).Sum(each => each.Length + 2) + character;

    private static FormDescriptor RDFormsUserForm1(bool multiSelect) => FormXamlDocumentReader.DescriptorOf(
        "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"UserForm1\" Caption=\"UserForm1\">\n" +
        $"  <ListBox Name=\"List1\" Left=\"8\" Top=\"8\" Width=\"81\" Height=\"60\" TabIndex=\"0\"{(multiSelect ? " MultiSelect=\"Simple\"" : "")} />\n" +
        "</Form>\n");

    // Excel raises a ListBox's Click once for each item selected, from code too, and never where MultiSelect is not 0; RDForms' ListBox raises Click as well
    // as SelectionChanged, which the port's handler hears.
    [TestMethod]
    [DataRow(false, "UserForm1.List1.ListIndex = 1", new[] { "L1 Click  1" }, DisplayName = "an item selected")]
    [DataRow(false, "UserForm1.List1.ListIndex = 0: UserForm1.List1.ListIndex = 1", new[] { "L1 Click  0", "L1 Click  1" }, DisplayName = "an item, then another")]
    [DataRow(true, "UserForm1.List1.ListIndex = 1", new string[0], DisplayName = "a multi-select list's current item set")]
    [DataRow(true, "UserForm1.List1.Selected(1) = True", new string[0], DisplayName = "a multi-select list's item selected")]
    public async Task AUserFormsListBoxClick_RunsAsOftenAsExcelRaisesIt_AfterThePort(bool multiSelect, string main, string[] expected)
    {
        var program = Lines("Attribute VB_Name = \"Program\"", "Option Explicit", "Public Sub Main()", "    Load UserForm1",
            "    UserForm1.List1.AddItem \"a\"", "    UserForm1.List1.AddItem \"b\"", $"    {main}", "    Unload UserForm1", "End Sub");

        var after = await ModuleWorkspace.RunAsync([], program, Libraries, [("UserForm1", PortedUserForm(multiSelect), RDFormsUserForm1(multiSelect))], SupportedLanguages.VB6);

        CollectionAssert.AreEqual(expected, after, "the port: " + string.Join(" | ", after));
    }
}
