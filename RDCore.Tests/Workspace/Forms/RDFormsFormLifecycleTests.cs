using RDCore.Forms.Xaml;
using RDCore.Runtime.Compiled;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Tests.Cli;

namespace RDCore.Tests.Workspace.Forms;

/// <summary>
/// A form ported to RDForms, whose code is a <c>.rdform</c> module and whose controls are in its <c>.xaml</c>, keeps a Visual Basic 6.0 form's lifecycle:
/// a member of its form loads it, its handlers are <c>Form_</c>'s, and <c>Show</c> shows it modeless. The forms are hosted by RDForms, headless.
/// </summary>
[TestClass]
public sealed class RDFormsFormLifecycleTests
{
    private const string Document =
        "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"Form2\" Caption=\"Ported\">\n" +
        "  <TextBox Name=\"Text1\" Left=\"8\" Top=\"8\" Width=\"81\" Height=\"19\" Text=\"Text1\" TabIndex=\"0\" />\n" +
        "</Form>\n";

    // the .rdform: the attributes and the code, with no VERSION header and no designer block.
    private static readonly string Code = string.Join("\r\n", [
        "Attribute VB_Name = \"Form2\"",
        "Attribute VB_GlobalNameSpace = False",
        "Attribute VB_Creatable = False",
        "Attribute VB_PredeclaredId = True",
        "Attribute VB_Exposed = False",
        "Option Explicit",
        "Private Sub Form_Initialize()", "    Debug.Print \"Initialize\"", "End Sub",
        "Private Sub Form_Load()", "    Debug.Print \"Load\"", "End Sub",
        "Private Sub Form_QueryUnload(Cancel As Integer, UnloadMode As Integer)", "    Debug.Print \"QueryUnload \" & UnloadMode", "End Sub",
        "Private Sub Form_Unload(Cancel As Integer)", "    Debug.Print \"Unload\"", "End Sub",
        string.Empty]);

    private static string Program(string[] body)
        => $"Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\n{string.Join("\r\n", body)}\r\nEnd Sub\r\n";

    private static ModuleWorkspace.WorkspaceLibraries Libraries
        => new ModuleWorkspace.WorkspaceLibraries([], VisualBasicFormLifecycleTests.Shipped) with { Outside = VisualBasicFormLifecycleTests.RDFormsWorld() };

    // the form alone: its own members are the form host's, whatever library describes its controls.
    private const string FormOnly =
        "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"Form2\" Caption=\"Ported\" />\n";

    private static Task<string[]> RunAsync(string document, params string[] body)
        => ModuleWorkspace.RunAsync([], Program(body), Libraries, [("Form2", Code, FormXamlDocumentReader.DescriptorOf(document))], SupportedLanguages.VB6);

    [TestMethod]
    public void APortedFormsModule_IsAClassModule_AndItsDocumentDeclaresAFormOfVisualBasic6sModel()
    {
        var designer = FormXamlDocumentReader.DescriptorOf(Document);

        Assert.AreEqual(SDK.Model.AST.Declarations.ModuleType.ClassModule, ModuleKinds.Of(null, Code, "Forms/Form2.rdform"));
        Assert.AreEqual(FormDesignerKind.RDForms, designer.Kind);
        Assert.IsTrue(designer.HasVisualBasic6FormModel);
    }

    [TestMethod]
    public void APortedForm_IsRecordedAsAFormOfVisualBasic6sModel_AndAUserFormIsNot()
    {
        var forms = RDCore.Runtime.Execution.External.Forms.SessionForms.Of(NSubstitute.Substitute.For<RDCore.SDK.Runtime.Abstract.Execution.IRuntimeSession>());
        var userForm = new FormDescriptor("UserForm1", FormDesignerKind.MSForms, new FormControlClass("MSForms", "UserForm"), new Dictionary<string, string>(), []);

        var root = new Uri("file:///c:/ws/");
        var ported = new SDK.Model.Symbols.VBClassModuleSymbol(root, new Uri(root, "Forms/Form2.rdform"), "Form2");
        var designed = new SDK.Model.Symbols.VBClassModuleSymbol(root, new Uri(root, "UserForm1.frm"), "UserForm1");
        forms.Declare(new Dictionary<string, FormDescriptor>
        {
            [ported.Uri.AbsoluteUri] = FormXamlDocumentReader.DescriptorOf(Document), [designed.Uri.AbsoluteUri] = userForm,
        });

        Assert.IsTrue(forms.IsVisualBasic6(ported));
        Assert.IsFalse(forms.IsVisualBasic6(designed));
    }

    // the project's .rdproj lists no reference to RDForms: a project with an RDForms form references it implicitly.
    [TestMethod]
    [DataRow(new[] { "Debug.Print Form2.Caption", "Unload Form2" }, new[] { "Initialize", "Load", "Ported", "QueryUnload 1", "Unload" },
        DisplayName = "a member of its form loads it, and Unload asks it")]
    [DataRow(new[] { "Form2.Show", "Debug.Print Form2.Visible", "Unload Form2" }, new[] { "Initialize", "Load", "True", "QueryUnload 1", "Unload" },
        DisplayName = "Show shows it modeless")]
    [TestCategory(TestCategories.Slow)]
    public async Task APortedForm_KeepsAVisualBasic6FormsLifecycle(string[] body, string[] printed)
        => CollectionAssert.AreEqual(printed, await RunAsync(FormOnly, body));

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task APortedFormsControl_LoadsItsForm()
        => CollectionAssert.AreEqual(new[] { "Initialize", "Load", "Text1", "QueryUnload 1", "Unload" },
            await RunAsync(Document, "Debug.Print Form2.Text1.Value", "Unload Form2"));

    // a form never shown has had the focus on no control.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task APortedFormWithNoActiveControl_HasNothing(VBExecutionEngine engine)
    {
        using var running = CompiledExecution.Running(engine);

        CollectionAssert.AreEqual(new[] { "Initialize", "Load", "True", "QueryUnload 1", "Unload" },
            await RunAsync(Document, "Debug.Print Form2.ActiveControl Is Nothing", "Unload Form2"));
    }

    // late bound, the control alone is its default member, which only a VB6 form's host names Text.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task APortedFormsTextBox_Alone_IsItsValue()
        => CollectionAssert.AreEqual(new[] { "Initialize", "Load", "Text1", "QueryUnload 1", "Unload" },
            await RunAsync(Document, "Dim c As Object", "Set c = Form2.Text1", "Debug.Print c", "Unload Form2"));

    // an RDForms CheckBox's Value is a Variant, which an early-bound assignment gives the object to: the form reads it, as late bound.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task APortedFormsControl_GivenToAnothersProperty_GivesItsValue()
    {
        var document = Document.Replace("</Form>",
            "  <CheckBox Name=\"Check1\" TabIndex=\"1\" />\n  <CheckBox Name=\"Check2\" TabIndex=\"2\" />\n</Form>", StringComparison.Ordinal);

        CollectionAssert.AreEqual(new[] { "Initialize", "Load", "True", "Text1", "QueryUnload 1", "Unload" },
            await RunAsync(document, "Form2.Check2.Value = True", "Form2.Check1.Value = Form2.Check2", "Debug.Print Form2.Check1.Value",
                "Dim o As Object", "Set o = Form2.Check1", "o.Tag = Form2.Text1", "Debug.Print o.Tag", "Unload Form2"));
    }

    // RDForms' library has a Screen of its own, in pixels, which the standard module of an RD-VBA project with an RDForms form finds, and VB's is in pixels too
    // there. A VB6 project's finds VB's, in twips.
    [TestMethod]
    [DataRow(true, "VB", "15", "1", DisplayName = "VB6")]
    [DataRow(false, "RDForms", "1", "1", DisplayName = "RD-VBA")]
    [TestCategory(TestCategories.Slow)]
    public async Task ABareScreen_InAModuleOfAProjectWithAnRDFormsForm_IsTheFirstReferencedLibrarys(
        bool isVB6, string library, string twipsPerPixel, string twipsPerUnit)
    {
        var printed = await ModuleWorkspace.RunAsync([], Program([$"Dim s As {library}.Screen", "Set s = Screen", "Debug.Print TypeName(Screen)",
            "Debug.Print CStr(Screen.TwipsPerPixelX)", "Debug.Print CStr(VB.Screen.Width / Screen.Width)", "Screen.MousePointer = 11",
            "Debug.Print CStr(s.MousePointer)", "Debug.Print s Is Screen"]),
            Libraries, [("Form2", Code, FormXamlDocumentReader.DescriptorOf(FormOnly))], isVB6 ? SupportedLanguages.VB6 : SupportedLanguages.RDVBA);

        CollectionAssert.AreEqual(new[] { "Screen", twipsPerPixel, twipsPerUnit, "11", "True" }, printed, string.Join(" | ", printed));
    }

    // the form's own code, in a VB6 project, finds RDForms' Screen, and its class, where the project's module finds VB's.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ABareScreen_InTheCodeOfAnRDFormsForm_IsInPixels()
    {
        var code = Code + string.Join("\r\n", "Public Sub Look()", "    Dim s As Screen", "    Set s = Screen",
            "    Debug.Print CStr(VB.Screen.Width / s.Width)", "End Sub", string.Empty);

        var printed = await ModuleWorkspace.RunAsync([], Program(["Form2.Look", "Debug.Print CStr(VB.Screen.Width / Screen.Width)"]), Libraries,
            [("Form2", code, FormXamlDocumentReader.DescriptorOf(FormOnly))], SupportedLanguages.VB6);

        CollectionAssert.IsSubsetOf(new[] { "15", "1" }, printed, string.Join(" | ", printed));
    }

    // a VB6 project's Clipboard is VB's, whose library its language references before RDForms, and an RD-VBA project's is RDForms'. The headless clipboard is in
    // memory, and one for the process: the test runs alone.
    [TestMethod]
    [DataRow(true, "Clipboard", DisplayName = "VB6")]
    [DataRow(false, "DataObject", DisplayName = "RD-VBA")]
    [TestCategory(TestCategories.Slow)]
    [DoNotParallelize]
    public async Task ABareClipboard_InAProjectWithAnRDFormsForm_CopiesAndPastes(bool isVB6, string className)
    {
        var printed = await ModuleWorkspace.RunAsync([], Program(["Clipboard.SetText \"copied\"",
            "Debug.Print TypeName(Clipboard) & \" \" & Clipboard.GetText & \" \" & Clipboard.GetFormat(1)", "Clipboard.Clear", "Debug.Print Clipboard.GetFormat(1)"]),
            Libraries, [("Form2", Code, FormXamlDocumentReader.DescriptorOf(FormOnly))], isVB6 ? SupportedLanguages.VB6 : SupportedLanguages.RDVBA);

        CollectionAssert.AreEqual(new[] { $"{className} copied True", "False" }, printed, string.Join(" | ", printed));
    }

    // a property writable in either library is writable on an RDForms form: an RDForms TextBox's MultiLine, which MSForms lets a program set, takes an
    // early-bound assignment that runs, where a VB6 form's is a compile error and, late bound, 382.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task APortedFormsTextBox_TakesAMultiLineAssignmentThatRuns()
        => CollectionAssert.AreEqual(new[] { "Initialize", "Load", "True", "QueryUnload 1", "Unload" },
            await RunAsync(Document, "Form2.Text1.MultiLine = True", "Debug.Print Form2.Text1.MultiLine", "Unload Form2"));

    // a project with an RDForms form has VB's library too, whose classes its controls are not of: a variable of VB's TextBox takes no RDForms TextBox, and one
    // of HScrollBar, a name RDForms has no class of, no ScrollBar.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("VB.TextBox", "Text1")]
    [DataRow("HScrollBar", "ScrollBar1")]
    public async Task AVariableOfAClassOfVBs_TakesNoControlOfAPortedForm_13(string type, string control)
    {
        var document = Document.Replace("</Form>",
            "  <ScrollBar Name=\"ScrollBar1\" Left=\"8\" Top=\"40\" Width=\"81\" Height=\"17\" Orientation=\"Horizontal\" TabIndex=\"1\" />\n</Form>",
            StringComparison.Ordinal);

        var printed = await RunAsync(document, $"Dim c As {type}", "On Error Resume Next", $"Set c = Form2.{control}", "Debug.Print Err.Number",
            "Unload Form2");

        CollectionAssert.AreEqual(new[] { "Initialize", "Load", "13", "QueryUnload 1", "Unload" }, printed.Select(line => line.Trim()).ToArray(),
            string.Join(" | ", printed));
    }

    private const string ControlsOfEveryKind =
        "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"Form2\" Caption=\"Ported\">\n" +
        "  <TextBox Name=\"Text1\" Text=\"Text1\" TabIndex=\"0\" />\n" +
        "  <Frame Name=\"Frame1\" TabIndex=\"1\"><TextBox Name=\"Text2\" Text=\"Text2\" TabIndex=\"2\" /></Frame>\n" +
        "  <MultiPage Name=\"Multi1\" TabIndex=\"3\"><Page Name=\"Page1\" Caption=\"P\" /></MultiPage>\n" +
        "  <Menu Name=\"mnuFile\" Caption=\"File\" />\n" +
        "</Form>\n";

    // a variable declared As Control holds any control of the form, and not the form or its Controls; a variable of a control's class holds that class only.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AVariableAsControl_TakesEveryControlOfAnRDFormsForm_AndNothingElse(VBExecutionEngine engine)
    {
        using var running = CompiledExecution.Running(engine);
        var program = string.Join("\r\n", "Attribute VB_Name = \"Program\"",
            "Private Sub Take(c As Control)", "Debug.Print \"taken \" & c.Name", "End Sub",
            "Private Sub Hold(ByVal c As Control)", "Debug.Print \"held \" & c.Name", "End Sub",
            "Private Sub Own(ByVal t As TextBox)", "Debug.Print \"own \" & t.Name", "End Sub",
            "Public Sub Main()", "On Error Resume Next", "Load Form2", "Dim c As Control, o As Object, t As TextBox",
            // the first the program has of Text1 is what Controls(0) hands out, late-bound.
            "Set c = Form2.Controls(0)", "Debug.Print Err.Number & \" \" & TypeName(c) & \" \" & c.Name", "Err.Clear",
            "Set t = Form2.Controls(0)", "Debug.Print Err.Number & \" \" & t.Name", "Err.Clear",
            "Set c = Form2.Text2", "Debug.Print Err.Number & \" \" & c.Name & \" \" & (c Is Form2.Text2) & (TypeOf c Is Control) & (TypeOf c Is TextBox) & (TypeOf c Is Frame)",
            "Err.Clear",
            "Set c = Form2.Page1", "Debug.Print Err.Number & \" \" & c.Name", "Err.Clear",
            "Set c = Form2.mnuFile", "Debug.Print Err.Number & \" \" & c.Name", "Err.Clear",
            "Set c = Form2", "Debug.Print Err.Number & \" \" & (TypeOf Form2 Is Control)", "Err.Clear",
            "Set c = Form2.Controls", "Debug.Print Err.Number", "Err.Clear",
            "Set t = Form2.Frame1", "Debug.Print Err.Number", "Err.Clear",
            "Take Form2.Frame1", "Set c = Form2.Text1", "Take c", "Hold c", "Own c", "Debug.Print Err.Number", "Err.Clear",
            "Own Form2.Frame1", "Debug.Print Err.Number", "Err.Clear",
            "Dim n As Long", "For Each c In Form2.Controls", "n = n + 1", "Next", "Debug.Print Err.Number & \" \" & (n = Form2.Controls.Count) & \" \" & n",
            "Unload Form2", "End Sub", string.Empty);

        var printed = await ModuleWorkspace.RunAsync([], program, Libraries,
            [("Form2", Code, FormXamlDocumentReader.DescriptorOf(ControlsOfEveryKind))], SupportedLanguages.RDVBA);

        CollectionAssert.AreEqual(
            new[]
            {
                "Initialize", "Load", "0 TextBox Text1", "0 Text1", "0 Text2 TrueTrueTrueFalse", "0 Page1", "0 mnuFile", "13 False", "13", "13",
                "taken Frame1", "taken Text1", "held Text1", "own Text1", "0", "13", "0 True 6", "QueryUnload 1", "Unload",
            },
            printed.Select(line => line.Trim()).ToArray(), string.Join(" | ", printed));
    }

    // MSForms' Name Let, as Microsoft Forms 2.0 runs it: an early-bound assignment of the Name of a control of the form's file compiles and is 382, and
    // the control keeps its name; a control the program added takes the name, and the form finds it by it.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task APortedFormsControlOfItsFile_KeepsItsName_382()
        => CollectionAssert.AreEqual(
            new[] { "Initialize", "Load", "382 Could not set the Name property. Can not set property at runtime.", "Text1", "QueryUnload 1", "Unload" },
            await RunAsync(Document, "On Error Resume Next", "Form2.Text1.Name = \"Other\"", "Debug.Print Err.Number & \" \" & Err.Description",
                "Debug.Print Form2.Text1.Name", "Unload Form2"));

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task APortedFormsControlAProgramAdded_TakesAName()
        => CollectionAssert.AreEqual(new[] { "Initialize", "Load", "Renamed", "QueryUnload 1", "Unload" },
            await RunAsync(Document, "Dim c As Object", "Set c = Form2.Controls.Add(\"RDForms.TextBox\", \"Added\")", "c.Name = \"Renamed\"",
                "Debug.Print Form2.Controls(\"Renamed\").Name", "Unload Form2"));

    // the Controls of a form is an RDForms.Controls, which a variable of the class takes and goes through.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AFormsControls_IsAnRDFormsControls()
        => CollectionAssert.AreEqual(new[] { "Initialize", "Load", "True", "1", "Text1", "Text1", "Text1", "QueryUnload 1", "Unload" },
            await RunAsync(Document, "Dim all As RDForms.Controls, c As RDForms.Control", "Set all = Form2.Controls",
                "Debug.Print TypeOf Form2.Controls Is RDForms.Controls", "Debug.Print all.Count", "For Each c In all: Debug.Print c.Name: Next",
                "Debug.Print all(0).Name", "Debug.Print all.Item(\"Text1\").Name", "Unload Form2"));

    // one font object serves as VB's Font, a stdole.StdFont, and as MSForms', an RDForms.Font, as a UserForm control's is a StdFont and an MSForms Font
    // in Excel: TypeOf says both, a variable of either takes it, and it is the same object.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task APortedFormsControlsFont_IsAnRDFormsFont_AndAStdFont()
        => CollectionAssert.AreEqual(new[] { "Initialize", "Load", "True", "True", "True", "QueryUnload 1", "Unload" },
            await RunAsync(Document, "Dim f As RDForms.Font", "Set f = Form2.Text1.Font", "Debug.Print TypeOf Form2.Text1.Font Is RDForms.Font",
                "Debug.Print TypeOf f Is stdole.StdFont", "Dim s As stdole.StdFont", "Set s = f", "Debug.Print s Is Form2.Text1.Font", "Unload Form2"));

    // the font's TypeName is Font, through a variable of any type, as VB6 and the hosts give a StdFont; MSForms' "IFont" for a UserForm control's is
    // not followed.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task APortedFormsControlsFont_IsNamedFont()
        => CollectionAssert.AreEqual(new[] { "Initialize", "Load", "Font", "Font", "Font", "Font", "QueryUnload 1", "Unload" },
            await RunAsync(Document, "Debug.Print TypeName(Form2.Text1.Font)", "Dim f As RDForms.Font", "Set f = Form2.Text1.Font", "Debug.Print TypeName(f)",
                "Dim s As stdole.StdFont", "Set s = f", "Debug.Print TypeName(s)", "Dim o As Object", "Set o = f", "Debug.Print TypeName(o)", "Unload Form2"));

    private const string TextAndList =
        "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"Form2\" Caption=\"Ported\">\n" +
        "  <TextBox Name=\"Text1\" Left=\"8\" Top=\"8\" Width=\"81\" Height=\"19\" Text=\"Text1\" TabIndex=\"0\" />\n" +
        "  <ListBox Name=\"List1\" Left=\"8\" Top=\"40\" Width=\"81\" Height=\"60\" TabIndex=\"1\" />\n" +
        "</Form>\n";

    // an early-bound call gives every parameter its class declares, and RDForms' classes declare some that a form's window has none for: the Layout of a
    // control's Move, and the column of a list's List. Left out, they change nothing.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("Form2.Text1.Move 16", "16 8 81 19", DisplayName = "a control's Move, Left alone")]
    [DataRow("Form2.Text1.Move 16, 24", "16 24 81 19", DisplayName = "a control's Move, Left and Top")]
    [DataRow("Form2.Text1.Move 16, 24, 120, 32", "16 24 120 32", DisplayName = "a control's Move, its place and its size")]
    [DataRow("Dim o As Object: Set o = Form2.Text1: o.Move 16, 24, 120, 32", "16 24 120 32", DisplayName = "a late-bound Move")]
    public async Task APortedFormsControl_MovesToWhatItIsGiven(string move, string place)
        => CollectionAssert.AreEqual(new[] { "Initialize", "Load", place, "QueryUnload 1", "Unload" },
            await RunAsync(TextAndList, move, Where("Form2.Text1"), "Unload Form2"));

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("Form2.Move 160", "160 80 400 300", DisplayName = "Left alone")]
    [DataRow("Form2.Move 160, 120", "160 120 400 300", DisplayName = "Left and Top")]
    [DataRow("Form2.Move 160, 120, 480, 360", "160 120 480 360", DisplayName = "its place and its size")]
    public async Task APortedForm_MovesToWhatItIsGiven(string move, string place)
        => CollectionAssert.AreEqual(new[] { "Initialize", "Load", place, "QueryUnload 1", "Unload" },
            await RunAsync(FormOnly, "Form2.Move 80, 80, 400, 300", move, Where("Form2"), "Unload Form2"));

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task APortedFormsListItem_IsReadAndSet_WithNoColumn()
        => CollectionAssert.AreEqual(new[] { "Initialize", "Load", "first", "changed", "QueryUnload 1", "Unload" },
            await RunAsync(TextAndList, "Form2.List1.AddItem \"first\"", "Debug.Print Form2.List1.List(0)", "Form2.List1.List(0) = \"changed\"",
                "Debug.Print Form2.List1.List(0)", "Unload Form2"));

    private static string Where(string target) => $"Debug.Print {target}.Left & \" \" & {target}.Top & \" \" & {target}.Width & \" \" & {target}.Height";
}
