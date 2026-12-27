using RDCore.Forms.Xaml;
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
            await RunAsync(Document, "Debug.Print Form2.Text1.Text", "Unload Form2"));

    // a property writable in either library is writable on an RDForms form: an RDForms TextBox's MultiLine, which MSForms lets a program set, takes an
    // early-bound assignment that runs, where a VB6 form's is a compile error and, late bound, 382.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task APortedFormsTextBox_TakesAMultiLineAssignmentThatRuns()
        => CollectionAssert.AreEqual(new[] { "Initialize", "Load", "True", "QueryUnload 1", "Unload" },
            await RunAsync(Document, "Form2.Text1.MultiLine = True", "Debug.Print Form2.Text1.MultiLine", "Unload Form2"));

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
