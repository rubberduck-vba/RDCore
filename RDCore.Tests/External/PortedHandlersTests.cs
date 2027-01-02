using System.IO.Abstractions.TestingHelpers;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using RDCore.External.Forms.RDForms;
using RDCore.Forms.Avalonia.Rendering;
using RDCore.Forms.Porting;
using RDCore.Forms.Xaml;
using RDCore.SDK.Client;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Symbols;
using RDCore.Tests.Cli;
using RDCore.Tests.Symbols;
using RDCore.Tests.Workspace.Forms;
using TextEdit = OmniSharp.Extensions.LanguageServer.Protocol.Models.TextEdit;
using Window = Avalonia.Controls.Window;

namespace RDCore.Tests.External;

/// <summary>
/// A VB6 form's Change and Click handlers run where they ran before the form was ported to RDForms: the same program prints the same lines with the
/// <c>.frm</c>, which hears VB6's events, and with the <c>.rdform</c> and <c>.xaml</c> the port makes, which hear RDForms' Changed and SelectionChanged. Both are
/// hosted by RDForms, headless. The port reads the form alone: the program's own code is not the subject. After the port of a UserForm, its ListBox Click handler
/// runs as often as Excel raises it, the handlers of its own events run, its code gives and reads lengths in points and the values RDForms
/// has otherwise, what the mouse drags follows it, and the mouse and the keyboard run its handlers. A VB6 form's mouse handlers print the same places before
/// and after its port.
/// </summary>
[TestClass]
[TestCategory("External host")]
[TestCategory(TestCategories.Slow)]
public sealed class PortedHandlersTests
{
    internal static string Lines(params string[] lines) => string.Join("\r\n", lines) + "\r\n";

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

    internal static ModuleWorkspace.WorkspaceLibraries Libraries
        => new ModuleWorkspace.WorkspaceLibraries([], VisualBasicFormLifecycleTests.Shipped) with { Outside = VisualBasicFormLifecycleTests.RDFormsWorld() };

    // the port of Form1, or of another form of its name, in a project of the other modules: its .rdform's code and the .xaml's form.
    internal static async Task<(string Code, FormDescriptor Designer)> PortedAsync(string? form = null, params (string File, string Source)[] others)
    {
        var source = form ?? Form1;
        var folder = Path.Combine(Path.GetTempPath(), "rdcore-form-porter");
        var (composition, modules) = FormPortCodeTests.Compose([("Form1.frm", source), .. others]);
        var port = FormPorter.Port(new FormPortRequest(FormPortCodeTests.ModuleOf("Form1"), new Uri(Path.Combine(folder, "Form1.frm")), source,
            false, _ => false, null, null, new(ProjectScreenUnit.Twips)),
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
    [DataRow("Dim m As New Marker: Form1.Place m: Debug.Print m.Left", new[] { "600" }, DisplayName = "a length given to an object that is not the form's")]
    public async Task TheProgram_PrintsTheSame_BeforeAndAfterTheFormIsPorted(string main, string[] expected)
    {
        var before = await ModuleWorkspace.RunAsync(
            [("Marker", Marker)], Program(main), Libraries, [("Form1", Form1, FormDesigner.Read(Form1)!)], SupportedLanguages.VB6);
        var (code, designer) = await PortedAsync();
        var after = await ModuleWorkspace.RunAsync(
            [("Marker", Marker)], Program(Renamed(main)), Libraries, [("Form1", code, designer)], SupportedLanguages.VB6);

        CollectionAssert.AreEqual(new[] { "Load" }.Concat(expected).ToArray(), before, "the .frm: " + string.Join(" | ", before));
        CollectionAssert.AreEqual(new[] { "Load" }.Concat(expected).ToArray(), after, "the port: " + string.Join(" | ", after));
    }

    // the port of the form alone gives its code RDForms' names: the program's, which it does not read, is written with them by hand.
    private static string Renamed(string code)
        => code.Replace(".ListIndex", ".SelectedIndex").Replace("Text1.Text", "Text1.Value").Replace("Combo1.Text", "Combo1.Value");

    // VB6 raises nothing for a selected item that RemoveItem or Clear takes away; the Click before each is the selection's.
    [TestMethod]
    [DataRow("List1", "L1", DisplayName = "a ListBox")]
    [DataRow("Combo1", "C1", DisplayName = "a ComboBox")]
    public async Task AnUnportedFormsList_RunsNoHandler_AsItsSelectedItemIsTakenAway(string list, string handler)
    {
        var main = $"Form1.{list}.ListIndex = 1: Form1.{list}.RemoveItem 1: Form1.{list}.ListIndex = 0: Form1.{list}.Clear";

        var printed = await ModuleWorkspace.RunAsync([("Marker", Marker)], Program(main), Libraries, [("Form1", Form1, FormDesigner.Read(Form1)!)], SupportedLanguages.VB6);

        CollectionAssert.AreEqual(new[] { "Load", $"{handler} Click  1", $"{handler} Click  0" }, printed, string.Join(" | ", printed));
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

    // UserForm1: a ListBox, with a Click handler that prints what it is, a procedure that places it, and one that adds a Label, as the port's warning asks: with
    // a name, no Visible argument, and Visible set to True. Its designer is the one its .frx gives, without the .frx.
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
        "End Sub",
        "Public Sub Place()",
        "    List1.Left = 6",
        "    List1.Width = List1.Left + 54",
        "    Debug.Print List1.Left & \",\" & List1.Width",
        "End Sub",
        "Public Sub AddBox()",
        "    Dim box As MSForms.Label",
        "    Set box = Me.Controls.Add(\"Forms.Label.1\", \"box\")",
        "    box.Visible = True",
        "    box.Left = 6",
        "    Debug.Print TypeName(box) & \",\" & box.Visible & \",\" & box.Left",
        "End Sub");

    // UserForm1 with other code, after its Option Explicit.
    internal static string UserForm1With(params string[] code)
        => UserForm1[..(UserForm1.IndexOf("Option Explicit", StringComparison.Ordinal) + "Option Explicit\r\n".Length)] + Lines(code);

    // the port of the code of UserForm1, or of another form of its name, whose List1 selects one item or more than one, as an .rdform: the code the port writes,
    // from the module's first line.
    internal static string PortedUserForm(bool multiSelect, string? form = null) => PortedProject(multiSelect, form)["UserForm1.frm"];

    // the same port, in a project of the other modules: the code of each file.
    internal static Dictionary<string, string> PortedProject(bool multiSelect, string? form = null, params (string File, string Source)[] others)
    {
        var source = form ?? UserForm1;
        var designer = new FormDescriptor("UserForm1", FormDesignerKind.MSForms, new FormControlClass("MSForms", "UserForm"), new Dictionary<string, string>(),
            [new FormControlDescriptor("List1", new FormControlClass("MSForms", "ListBox"), null, null, []),
                new FormControlDescriptor("Combo1", new FormControlClass("MSForms", "ComboBox"), null, null, []),
                new FormControlDescriptor("Pages1", new FormControlClass("MSForms", "MultiPage"), null, null, [])]);
        var (composition, modules) = FormPortCodeTests.Compose(
            [("UserForm1.frm", source, ReadOnlyMemory<byte>.Empty), .. others.Select(other => (other.File, other.Source, ReadOnlyMemory<byte>.Empty))],
            module => module == "UserForm1.frm" ? designer : null, libraries: others.Length > 0 ? FormPortCodeTests.UserFormLibraries.Value : null);
        var uses = FormPortCode.UsesOf(FormsPortMap.MSForms, FormPortCodeTests.ModuleOf("UserForm1"), designer, source, FormScale.Twips, modules, composition,
            FormPortCodeTests.SuppressionsOfAList1(multiSelect ? RDCore.Forms.Model.SelectionMode.Multiple : RDCore.Forms.Model.SelectionMode.Single));

        var edits = FormCodeEdits.Of(uses.SelectMany(use => use.Edits)).ToDictionary(file => Path.GetFileName(new Uri(file.Key).LocalPath), file => file.Value);
        return others.Prepend((File: "UserForm1.frm", Source: source)).ToDictionary(each => each.File, each => Edited(each.Source, edits.GetValueOrDefault(each.File) ?? []));
    }

    internal static string Edited(string source, IEnumerable<TextEdit> written)
    {
        var lines = source.Split("\r\n").ToList();
        var edits = written.OrderByDescending(edit => edit.Range.Start.Line).ThenByDescending(edit => edit.Range.Start.Character);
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

    internal static FormDescriptor RDFormsUserForm1(bool multiSelect) => FormXamlDocumentReader.DescriptorOf(
        "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"2\" Name=\"UserForm1\" Caption=\"UserForm1\">\n" +
        $"  <ListBox Name=\"List1\" Left=\"8\" Top=\"8\" Width=\"81\" Height=\"60\" TabIndex=\"0\"{(multiSelect ? " SelectionMode=\"Multiple\"" : "")} />\n" +
        "</Form>\n");

    // Excel raises a ListBox's Click once for each item selected, from code too, and never where MultiSelect is not 0; RDForms' ListBox raises Click as well
    // as SelectionChanged, which the port's handler hears.
    [TestMethod]
    [DataRow(false, "UserForm1.List1.SelectedIndex = 1", new[] { "L1 Click  1" }, DisplayName = "an item selected")]
    [DataRow(false, "UserForm1.List1.SelectedIndex = 0: UserForm1.List1.SelectedIndex = 1", new[] { "L1 Click  0", "L1 Click  1" }, DisplayName = "an item, then another")]
    [DataRow(true, "UserForm1.List1.SelectedIndex = 1", new string[0], DisplayName = "a multi-select list's current item set")]
    [DataRow(true, "UserForm1.List1.Selected(1) = True", new string[0], DisplayName = "a multi-select list's item selected")]
    public async Task AUserFormsListBoxClick_RunsAsOftenAsExcelRaisesIt_AfterThePort(bool multiSelect, string main, string[] expected)
        => await AssertPrinted(expected, main, multiSelect);

    // the form's code has 6 and 60 points, and RDForms 8 and 80 pixels.
    [TestMethod]
    public async Task AUserFormsCode_PlacesAControlInPoints_AfterThePort()
        => await AssertPrinted(["6,60", "8,80"], "UserForm1.Place: Debug.Print UserForm1.List1.Left & \",\" & UserForm1.List1.Width", multiSelect: false);

    // the inside is what the window's frame leaves of its width: in another unit, it is wider than the window or a few points wide.
    [TestMethod]
    public async Task AUserFormsCode_ReadsItsInsideInPoints_AfterThePort()
        => await AssertPrinted(["True"], "UserForm1.Look", multiSelect: false, UserForm1With(
            "Public Sub Look()", "    Debug.Print (Me.InsideWidth > Me.Width - 40 And Me.InsideWidth <= Me.Width)", "End Sub"));

    [TestMethod]
    public async Task AUserFormsCode_GivesAndReadsAValueRDFormsHasOtherwise_AfterThePort()
        => await AssertPrinted(["option", "True"], "UserForm1.Look: Debug.Print UserForm1.List1.CheckBoxes", multiSelect: false, UserForm1With(
            "Public Sub Look()", "    List1.ListStyle = fmListStyleOption",
            "    Select Case List1.ListStyle",
            "        Case fmListStylePlain", "            Debug.Print \"plain\"",
            "        Case fmListStyleOption", "            Debug.Print \"option\"",
            "    End Select", "End Sub"));

    [TestMethod]
    public async Task AUserFormsCode_AddsAControl_ToAVariableOfItsClass_AfterThePort()
        => await AssertPrinted(["Label,True,6", "8"], "UserForm1.AddBox: Debug.Print CStr(UserForm1.Controls(\"box\").Left)", multiSelect: false);

    // as Excel runs it: Initialize as the form loads and where the code calls it, each adding an item beside the program's two, and QueryClose as the program
    // unloads the form, with vbFormCode.
    [TestMethod]
    public async Task AUserFormsOwnHandlers_Run_AfterThePort()
        => await AssertPrinted(["Initialize 1", "Initialize 4", "QueryClose 1"], "UserForm1.Reset", multiSelect: false, UserForm1With(
            "Private Sub UserForm_Initialize()", "    List1.AddItem \"x\"", "    Debug.Print \"Initialize \" & List1.ListCount", "End Sub",
            "Private Sub UserForm_QueryClose(Cancel As Integer, CloseMode As Integer)", "    Debug.Print \"QueryClose \" & CloseMode", "End Sub",
            "Public Sub Reset()", "    UserForm_Initialize", "End Sub"));

    [TestMethod]
    public async Task AUserFormsTerminate_RunsAsNothingRefersToTheFormAnyMore_AfterThePort()
    {
        var code = PortedUserForm(multiSelect: false, UserForm1With("Private Sub UserForm_Terminate()", "    Debug.Print \"Terminate\"", "End Sub"));
        var program = Lines("Attribute VB_Name = \"Program\"", "Option Explicit", "Public Sub Main()", "    Dim f As UserForm1", "    Set f = New UserForm1",
            "    Load f", "    Unload f", "    Debug.Print \"unloaded\"", "    Set f = Nothing", "    Debug.Print \"released\"", "End Sub");

        var printed = await ModuleWorkspace.RunAsync(
            [], program, Libraries, [("UserForm1", code, RDFormsUserForm1(multiSelect: false))], SupportedLanguages.VB6);

        CollectionAssert.AreEqual(new[] { "unloaded", "Terminate", "released" }, printed, string.Join(" | ", printed));
    }

    // the mouse is pressed at a point of the form's window and moves 8 pixels right, which are 6 points: X, and the place of what is dragged, change by 6.
    [TestMethod]
    [DataRow("UserForm", "Me", 200, "150,156,6", DisplayName = "the form, by a point beside its list")]
    [DataRow("List1", "List1", 28, "15,21,6", DisplayName = "the list, which is 8 pixels from the form's left")]
    public async Task WhatTheMouseDrags_MovesAsFarAsTheMouse_AfterThePort(string source, string dragged, int pressed, string expected)
    {
        const string parameters = "(ByVal Button As Integer, ByVal Shift As Integer, ByVal X As Single, ByVal Y As Single)";
        var code = PortedUserForm(multiSelect: false, UserForm1With(
            "Private startX As Single",
            $"Private Sub {source}_MouseDown{parameters}", "    startX = X", "End Sub",
            $"Private Sub {source}_MouseMove{parameters}",
            "    Dim edge As Single",
            "    If Button <> 1 Then Exit Sub",
            $"    edge = {dragged}.Left",
            $"    {dragged}.Left = {dragged}.Left + X - startX",
            $"    Debug.Print startX & \",\" & X & \",\" & ({dragged}.Left - edge)",
            "End Sub"));
        var printed = await PrintedAsTheUserActsAsync(code, $"Drag {source}", window => Drag(window, new Point(pressed, 28)));

        CollectionAssert.AreEqual(new[] { expected, "closed" }, printed, string.Join(" | ", printed));
    }

    // the mouse is pressed as above, and released 8 pixels further right. A click of the form is its own; the key goes to the list, which the user clicks
    // first. The keyboard's focus is the UI thread's, which every RDForms window of the process shares: another test's form shown between the click and the
    // key would take the key. The test runs alone.
    [TestMethod]
    [DoNotParallelize]
    [DataRow("UserForm", 200, new[] { "down 150", "move 156", "up 156", "click", "key 46", "closed" }, DisplayName = "the form")]
    [DataRow("List1", 28, new[] { "down 15", "move 21", "up 21", "key 46", "closed" }, DisplayName = "a control")]
    public async Task WhatTheUserDoes_RunsTheHandlers_AfterThePort(string source, int pressed, string[] expected)
    {
        const string parameters = "(ByVal Button As Integer, ByVal Shift As Integer, ByVal X As Single, ByVal Y As Single)";
        var code = PortedUserForm(multiSelect: false, UserForm1With(
            $"Private Sub {source}_MouseDown{parameters}", "    Debug.Print \"down \" & X", "End Sub",
            $"Private Sub {source}_MouseMove{parameters}", "    If Button = 1 Then Debug.Print \"move \" & X", "End Sub",
            $"Private Sub {source}_MouseUp{parameters}", "    Debug.Print \"up \" & X", "End Sub",
            "Private Sub UserForm_Click()", "    Debug.Print \"click\"", "End Sub",
            "Private Sub List1_KeyDown(ByVal KeyCode As MSForms.ReturnInteger, ByVal Shift As Integer)",
            "    Debug.Print \"key \" & KeyCode.Value", "End Sub"));

        var printed = await PrintedAsTheUserActsAsync(code, $"The user and {source}", window =>
        {
            Drag(window, new Point(pressed, 28));
            if (source == "UserForm")
            {
                window.MouseDown(new Point(28, 28), MouseButton.Left);
                window.MouseUp(new Point(28, 28), MouseButton.Left);
            }

            window.KeyPress(Key.Delete, RawInputModifiers.None, PhysicalKey.Delete, null);
        });

        CollectionAssert.AreEqual(expected, printed, string.Join(" | ", printed));
    }

    // a class that holds the list of the form gets its key, gives it to a procedure that sets it, and reads it again. The test runs alone, as the one above.
    [TestMethod]
    [DoNotParallelize]
    public async Task AClassThatHoldsAControl_GetsItsKeys_AfterThePort()
    {
        var ported = PortedProject(multiSelect: false, UserForm1With("Private held As Watcher", "Private Sub UserForm_Initialize()",
            "    Set held = New Watcher", "    Set held.Box = List1", "End Sub"),
            ("Watcher.cls", Lines("Attribute VB_Name = \"Watcher\"", "Option Explicit", "Public WithEvents Box As MSForms.ListBox",
                "Private Sub Box_KeyDown(ByVal KeyCode As MSForms.ReturnInteger, ByVal Shift As Integer)", "    Drop KeyCode",
                "    Debug.Print \"left \" & KeyCode.Value", "End Sub",
                "Private Sub Drop(ByVal key As MSForms.ReturnInteger)", "    Debug.Print \"key \" & key.Value", "    key.Value = 0", "End Sub")));

        var printed = await PrintedAsTheUserActsAsync(ported["UserForm1.frm"], "The user and a class", window =>
        {
            Drag(window, new Point(28, 28));
            window.KeyPress(Key.Delete, RawInputModifiers.None, PhysicalKey.Delete, null);
        }, ("Watcher", ported["Watcher.cls"]));

        CollectionAssert.AreEqual(new[] { "key 46", "left 0", "closed" }, printed, string.Join(" | ", printed));
    }

    private static void Drag(Window window, Point from)
    {
        window.MouseDown(from, MouseButton.Left);
        window.MouseMove(from + new Point(8, 0), RawInputModifiers.LeftMouseButton);
        window.MouseUp(from + new Point(8, 0), MouseButton.Left);
    }

    // Form1, whose own scale is given: the ListBox List1 and the PictureBox Picture1, with no border, at 8 pixels from the top, and a handler of the mouse for
    // each and for the form.
    private static string FormOfTheMouse(string caption, string scaleMode)
    {
        const string parameters = "(Button As Integer, Shift As Integer, X As Single, Y As Single)";
        static string[] Placed(string control, string name, string left, params string[] more)
            => [$"   Begin {control} {name} ", "      Height          =   900", $"      Left            =   {left}", "      Top             =   120",
                "      Width           =   1215", .. more, "   End"];
        return Lines([
            "VERSION 5.00",
            "Begin VB.Form Form1 ",
            $"   Caption         =   \"{caption}\"",
            "   ClientHeight    =   3600",
            "   ClientWidth     =   4800",
            $"   ScaleMode       =   {scaleMode}",
            .. Placed("VB.ListBox", "List1", "120"),
            .. Placed("VB.PictureBox", "Picture1", "2400", "      BorderStyle     =   0  'None"),
            "End",
            "Attribute VB_Name = \"Form1\"",
            "Attribute VB_GlobalNameSpace = False",
            "Attribute VB_Creatable = False",
            "Attribute VB_PredeclaredId = True",
            "Attribute VB_Exposed = False",
            "Option Explicit",
            .. new[] { "Form", "List1", "Picture1" }.SelectMany(source => new[]
                { $"Private Sub {source}_MouseDown{parameters}", $"    Debug.Print \"{source} \" & X & \",\" & Y", "End Sub" }),
            "Public Sub Look()",
            "    Dim made As Object",
            "    Debug.Print Screen.Width > 10000",
            "    Scale (0, 0)-(10, 10)",
            "    Scale",
            "    Debug.Print ScaleMode",
            "    Set made = Controls.Add(\"VB.PictureBox\", \"pic\")",
            "    Debug.Print made.ScaleMode",
            "End Sub"]);
    }

    // a pixel is 15 twips. The mouse is pressed 20 pixels into the ListBox and into the PictureBox, and at 120, 100 of the form. VB6 gives a ListBox's X in
    // twips on a form in pixels too, a form's in its own scale, and the PictureBox's in its own, which is twips here.
    [TestMethod]
    [DataRow("1", new[] { "List1 300,300", "Picture1 300,300", "Form 1800,1500", "closed" }, DisplayName = "a form in twips")]
    [DataRow("3", new[] { "List1 300,300", "Picture1 300,300", "Form 120,100", "closed" }, DisplayName = "a form in pixels")]
    public async Task WhereTheMouseIs_IsTheSame_BeforeAndAfterAVB6FormIsPorted(string scaleMode, string[] expected)
    {
        var form = FormOfTheMouse($"The mouse in VB6 {scaleMode}", scaleMode);
        var (code, designer) = await PortedAsync(form);
        static void Press(Window window)
        {
            foreach (var at in new[] { new Point(28, 28), new Point(180, 28), new Point(120, 100) })
            {
                window.MouseDown(at, MouseButton.Left);
                window.MouseUp(at, MouseButton.Left);
            }
        }

        var before = await PrintedAsTheUserActsAsync("Form1", form, FormDesigner.Read(form)!, $"The mouse in VB6 {scaleMode}", Press);
        var after = await PrintedAsTheUserActsAsync("Form1", code, designer, $"The mouse in VB6 {scaleMode}", Press);

        CollectionAssert.AreEqual(expected, before, "the .frm: " + string.Join(" | ", before));
        CollectionAssert.AreEqual(expected, after, "the port: " + string.Join(" | ", after));
    }

    // Screen, a Scale with no points and a PictureBox that the code makes are in twips.
    [TestMethod]
    public async Task WhatTheCodeOfAVB6FormReadsInTwips_IsTheSame_BeforeAndAfterThePort()
    {
        var form = FormOfTheMouse("Twips", "1");
        var (code, designer) = await PortedAsync(form);

        var before = await ModuleWorkspace.RunAsync([], Program("Form1.Look"), Libraries, [("Form1", form, FormDesigner.Read(form)!)], SupportedLanguages.VB6);
        var after = await ModuleWorkspace.RunAsync([], Program("Form1.Look"), Libraries, [("Form1", code, designer)], SupportedLanguages.VB6);

        CollectionAssert.AreEqual(new[] { "True", "1", "1" }, before.Select(line => line.Trim()).ToArray(), "the .frm: " + string.Join(" | ", before));
        CollectionAssert.AreEqual(new[] { "True", "1", "1" }, after.Select(line => line.Trim()).ToArray(), "the port: " + string.Join(" | ", after));
    }

    // a Label that the code makes, held WithEvents: pressed 20 pixels in and moved 8 pixels right, it moves 120 twips.
    [TestMethod]
    public async Task ALabelTheCodeMakes_FollowsTheMouse_BeforeAndAfterThePort()
    {
        const string caption = "A label made by code";
        const string parameters = "(Button As Integer, Shift As Integer, X As Single, Y As Single)";
        var form = Lines(
            "VERSION 5.00",
            "Begin VB.Form Form1 ",
            $"   Caption         =   \"{caption}\"",
            "   ClientHeight    =   3600",
            "   ClientWidth     =   4800",
            "End",
            "Attribute VB_Name = \"Form1\"",
            "Attribute VB_PredeclaredId = True",
            "Option Explicit",
            "Private WithEvents made As Label",
            "Private startX As Single",
            "Private Sub Form_Load()",
            "    Set made = Controls.Add(\"VB.Label\", \"lblMade\")",
            "    made.Move 120, 120, 1200, 600",
            "    made.Visible = True",
            "End Sub",
            $"Private Sub made_MouseDown{parameters}", "    startX = X", "End Sub",
            $"Private Sub made_MouseMove{parameters}",
            "    Dim edge As Single",
            "    If Button <> 1 Then Exit Sub",
            "    edge = made.Left",
            "    made.Left = made.Left + X - startX",
            "    Debug.Print startX & \",\" & X & \",\" & (made.Left - edge)",
            "End Sub");
        var (code, designer) = await PortedAsync(form);
        static void Press(Window window) => Drag(window, new Point(28, 28));

        var before = await PrintedAsTheUserActsAsync("Form1", form, FormDesigner.Read(form)!, caption, Press);
        var after = await PrintedAsTheUserActsAsync("Form1", code, designer, caption, Press);

        CollectionAssert.AreEqual(new[] { "300,420,120", "closed" }, before, "the .frm: " + string.Join(" | ", before));
        CollectionAssert.AreEqual(new[] { "300,420,120", "closed" }, after, "the port: " + string.Join(" | ", after));
    }

    private static Task<string[]> PrintedAsTheUserActsAsync(
        string code, string caption, Action<Window> act, params (string Name, string Source)[] classes)
        => PrintedAsTheUserActsAsync("UserForm1", code, FormXamlDocumentReader.DescriptorOf(
            "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"2\" Name=\"UserForm1\" "
            + $"Caption=\"{caption}\" Width=\"320\" Height=\"240\">\n"
            + "  <ListBox Name=\"List1\" Left=\"8\" Top=\"8\" Width=\"81\" Height=\"60\" TabIndex=\"0\" />\n"
            + "</Form>\n"), caption, act, classes);

    // what a program that shows a form modal prints. The user acts once the form is shown, then closes it, whatever the handlers did: the program does not wait
    // for ever.
    private static async Task<string[]> PrintedAsTheUserActsAsync(
        string form, string code, FormDescriptor designer, string caption, Action<Window> act, params (string Name, string Source)[] classes)
    {
        var program = Lines("Attribute VB_Name = \"Program\"", "Option Explicit", "Public Sub Main()", $"    {form}.Show vbModal",
            "    Debug.Print \"closed\"", "End Sub");

        RDFormsUI.Start(RDFormsPlatform.Headless, string.Empty);
        var user = new RDFormsProgram();
        var acting = RDFormsUI.Run(user, () => Window.WindowOpenedEvent.AddClassHandler<Window>((window, _) =>
        {
            if (window.Title == caption)
            {
                Dispatcher.UIThread.Post(() => ActThenClose(window), DispatcherPriority.Background);
            }
        }));
        try
        {
            return await ModuleWorkspace.RunAsync(classes, program, Libraries, [(form, code, designer)], SupportedLanguages.VB6)
                .WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            RDFormsUI.Run(user, acting.Dispose);
        }

        void ActThenClose(Window window)
        {
            try
            {
                act(window);
            }
            finally
            {
                // as a user closes it: Window.Close raises nothing and leaves the modal Show waiting.
                ((RDFormsFormWindow)window).UnloadRequestHandler!(0);
            }
        }
    }

    private static async Task AssertPrinted(string[] expected, string main, bool multiSelect, string? form = null)
    {
        var program = Lines("Attribute VB_Name = \"Program\"", "Option Explicit", "Public Sub Main()", "    Load UserForm1",
            "    UserForm1.List1.AddItem \"a\"", "    UserForm1.List1.AddItem \"b\"", $"    {main}", "    Unload UserForm1", "End Sub");

        var after = await ModuleWorkspace.RunAsync([], program, Libraries, [("UserForm1", PortedUserForm(multiSelect, form), RDFormsUserForm1(multiSelect))], SupportedLanguages.VB6);

        CollectionAssert.AreEqual(expected, after, "the port: " + string.Join(" | ", after));
    }
}
