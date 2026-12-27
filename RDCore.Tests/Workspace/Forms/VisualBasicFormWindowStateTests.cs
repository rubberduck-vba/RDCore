using RDCore.Forms.Xaml;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Tests.Cli;

namespace RDCore.Tests.Workspace.Forms;

/// <summary>
/// A form's <c>WindowState</c>, as a program reads and sets it. The forms are hosted by RDForms, headless.
/// </summary>
// the active form is the UI thread's, which every RDForms window shares: a row that shows a form runs alone.
[TestClass]
[DoNotParallelize]
public sealed class VisualBasicFormWindowStateTests
{
    private const string Document =
        "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"Form2\" Caption=\"Ported\" />\n";

    private static string Module(params string[] code)
        => string.Join("\r\n", [
            "Attribute VB_Name = \"Form2\"",
            "Attribute VB_GlobalNameSpace = False",
            "Attribute VB_Creatable = False",
            "Attribute VB_PredeclaredId = True",
            "Attribute VB_Exposed = False",
            .. code,
            string.Empty]);

    private static (string, string, FormDescriptor) VB6Form(string designer, params string[] code)
    {
        var source = string.Join("\r\n", [
            "VERSION 5.00",
            "Begin VB.Form Form2 ",
            "   Caption         =   \"Form2\"",
            "   ClientHeight    =   3195",
            .. designer.Length == 0 ? Array.Empty<string>() : [designer],
            "End",
            Module(code)]);
        return ("Form2", source, FormDesigner.Read(source)!);
    }

    private static (string, string, FormDescriptor) RDFormsForm() => ("Form2", Module(), FormXamlDocumentReader.DescriptorOf(Document));

    private static ModuleWorkspace.WorkspaceLibraries Libraries
        => new ModuleWorkspace.WorkspaceLibraries([], VisualBasicFormLifecycleTests.Shipped) with { Outside = VisualBasicFormLifecycleTests.RDFormsWorld() };

    private static Task<string[]> RunAsync((string, string, FormDescriptor) form, SupportedLanguage? language, string[] body, string declarations = "")
        => ModuleWorkspace.RunAsync([],
            $"Attribute VB_Name = \"Program\"\r\n{declarations}\r\nPublic Sub Main()\r\n{string.Join("\r\n", body)}\r\nEnd Sub\r\n",
            Libraries, [form], language);

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AFormsWindowState_IsSetWithVB6sConstants()
    {
        var printed = await RunAsync(VB6Form(string.Empty, "Private Sub Form_Resize()", "    Debug.Print \"Resize \" & WindowState", "End Sub"),
            SupportedLanguages.VB6,
            [
                "Form2.Show", "DoEvents", "Debug.Print TypeName(Form2.WindowState) & \" \" & Form2.WindowState",
                "Form2.WindowState = vbMaximized", "Debug.Print \"set\"",
                "Form2.WindowState = vbMinimized", "Debug.Print \"set\"",
                "Form2.WindowState = vbNormal", "Debug.Print \"set\"",
                "Unload Form2",
            ]);

        var all = string.Join(" | ", printed);
        var shown = Array.IndexOf(printed, "Integer 0");
        Assert.IsGreaterThanOrEqualTo(0, shown, all);
        CollectionAssert.AreEqual(new[] { "Resize 2", "set", "Resize 1", "set", "Resize 0", "set" }, printed[(shown + 1)..], all);
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("   WindowState     =   2  'Maximized", "", DisplayName = "set by the form's file")]
    [DataRow("", "    WindowState = vbMaximized", DisplayName = "set in Form_Load")]
    public async Task AStateAskedForBeforeTheFormShows_ReadsZero_UntilItDoes(string designer, string inLoad)
    {
        var printed = await RunAsync(VB6Form(designer, "Private Sub Form_Load()", inLoad, "    Debug.Print \"state \" & WindowState", "End Sub"),
            SupportedLanguages.VB6,
            ["Load Form2", "Debug.Print \"state \" & Form2.WindowState", "Form2.Show", "DoEvents", "Debug.Print \"state \" & Form2.WindowState", "Unload Form2"]);

        CollectionAssert.AreEqual(new[] { "state 0", "state 0", "state 2" }, printed, string.Join(" | ", printed));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow(true, DisplayName = "a VB6 form")]
    [DataRow(false, DisplayName = "an RDForms form")]
    public async Task MovingOrSizingAMaximisedForm_IsError384_WhichTheProgramTraps(bool isVB6)
    {
        var printed = await RunAsync(isVB6 ? VB6Form(string.Empty) : RDFormsForm(), isVB6 ? SupportedLanguages.VB6 : null,
            [
                "Form2.Show", "DoEvents", "Form2.WindowState = vbMaximized", "On Error Resume Next",
                "Form2.Move 600", "Debug.Print Err.Number", "Err.Clear",
                "Form2.Width = 4800", "Debug.Print Err.Number",
                "Unload Form2",
            ]);

        CollectionAssert.AreEqual(new[] { "384", "384" }, printed, string.Join(" | ", printed));
    }

    // VBRUN, whose constants they are, is not a reference of an RD-VBA project: a form of RDForms brings it.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AnRDFormsForm_InAnRDVBAProject_HasTheThreeConstants()
    {
        var printed = await RunAsync(RDFormsForm(), language: null,
            [
                "Form2.Show", "DoEvents",
                "Form2.WindowState = vbMinimized", "Debug.Print Form2.WindowState",
                "Form2.WindowState = vbMaximized", "Debug.Print Form2.WindowState",
                "Form2.WindowState = vbNormal", "Debug.Print Form2.WindowState",
                "Unload Form2",
            ]);

        CollectionAssert.AreEqual(new[] { "1", "2", "0" }, printed, string.Join(" | ", printed));
    }

    // inside a form, the name is the form's own member, as VB6 has it.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AModulesWindowState_DoesNotComeBeforeTheForms()
    {
        var printed = await RunAsync(VB6Form(string.Empty, "Public Sub Report()", "    Debug.Print WindowState", "End Sub"), SupportedLanguages.VB6,
            ["WindowState = 7", "Form2.Report", "Debug.Print WindowState", "Unload Form2"], "Public WindowState As Integer");

        CollectionAssert.AreEqual(new[] { "0", "7" }, printed, string.Join(" | ", printed));
    }
}
