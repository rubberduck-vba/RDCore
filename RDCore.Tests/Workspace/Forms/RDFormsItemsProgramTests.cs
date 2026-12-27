using RDCore.Forms.Xaml;
using RDCore.Runtime.Compiled;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Workspace;
using RDCore.Tests.Cli;

namespace RDCore.Tests.Workspace.Forms;

/// <summary>
/// A program's use of the items of an RDForms form's controls, early bound and through an <c>Object</c>, in both engines. The form is hosted by RDForms, headless.
/// </summary>
[TestClass]
[TestCategory(TestCategories.Slow)]
public sealed class RDFormsItemsProgramTests
{
    private const string Document =
        "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"Form2\">\n" +
        "  <ListBox Name=\"List1\" />\n  <TreeView Name=\"Tree1\" />\n  <StatusBar Name=\"Status1\" />\n" +
        "</Form>\n";

    private const string Code =
        "Attribute VB_Name = \"Form2\"\r\nAttribute VB_GlobalNameSpace = False\r\nAttribute VB_Creatable = False\r\n" +
        "Attribute VB_PredeclaredId = True\r\nAttribute VB_Exposed = False\r\nOption Explicit\r\n";

    private static async Task<string[]> RunAsync(VBExecutionEngine engine, bool allowAutomation, params string[] body)
    {
        using var running = CompiledExecution.Running(engine);
        var libraries = new ModuleWorkspace.WorkspaceLibraries([], VisualBasicFormLifecycleTests.Shipped, AllowAutomation: allowAutomation)
        {
            Outside = VisualBasicFormLifecycleTests.RDFormsWorld(),
        };
        return await ModuleWorkspace.RunAsync(
            [], ModuleWorkspace.StandardModule("Program", ["Option Explicit", "Public Sub Main()", .. body, "Unload Form2", "End Sub"]), libraries,
            [("Form2", Code, FormXamlDocumentReader.DescriptorOf(Document))], SupportedLanguages.VB6);
    }

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AProgram_ReachesAControlsItems(VBExecutionEngine engine)
    {
        var printed = await RunAsync(engine, true,
            "Dim item As RDForms.StatusBarItem, held As RDForms.StatusBarItem, o As Object, c As Object, v As Variant",
            "Set item = Form2.Status1.Items.Add(\"line\", \"Line 1\")",
            "Form2.Status1.Items.Add Caption:=\"Col 1\", Name:=\"col\"",
            "item.Caption = \"changed\"",
            "Debug.Print Form2.Status1.Items(0).Caption & \" \" & Form2.Status1.Items(\"COL\").Caption & \" \" & Form2.Status1.Items.Count",
            "Debug.Print TypeName(Form2.Status1.Items) & \" \" & TypeName(item) & \" \" & (TypeOf item Is RDForms.StatusBarItem)",
            "Debug.Print item Is Form2.Status1.Items(0)",
            "For Each item In Form2.Status1.Items",
            "    Debug.Print item.Index & \" \" & item.Name",
            "Next",
            "Set o = Form2.Status1",
            "o.Items(1).Caption = \"late\"",
            "Set c = o.Items",
            "Debug.Print c(1).Caption & \" \" & c.Item(\"col\").Index",
            "For Each v In c",
            "    Debug.Print v.Name",
            "Next",
            "Set held = Form2.Status1.Items(1)",
            "Form2.Status1.Items.Remove \"col\"",
            "Debug.Print held.Index & \" \" & held.Caption",
            "On Error Resume Next",
            "held.Caption = \"x\"",
            "Debug.Print CStr(Err.Number)");

        CollectionAssert.AreEqual(new[]
        {
            "changed Col 1 2", "StatusBarItems StatusBarItem True", "True", "0 line", "1 col", "late 1", "line", "col", "-1 late", "381",
        }, printed, string.Join(" | ", printed));
    }

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AProgram_ReachesTheItemsUnderAnItem_AndSelectsOne(VBExecutionEngine engine)
    {
        var printed = await RunAsync(engine, true,
            "Dim node As RDForms.TreeItem",
            "Set node = Form2.Tree1.Items.Add(\"root\", \"Root\")",
            "node.Items.Add \"leaf\", \"Leaf\"",
            "Set Form2.Tree1.SelectedItem = Form2.Tree1.FindItem(\"leaf\")",
            "Debug.Print Form2.Tree1.SelectedItem.Text & \" \" & (node.Items(0).Parent Is node) & \" \" & (node.Parent Is Nothing)");

        CollectionAssert.AreEqual(new[] { "Leaf True True" }, printed, string.Join(" | ", printed));
    }

    // the items are the form's own, as its controls are: an environment that refuses automation refuses neither.
    [TestMethod]
    [DataRow("RDForms.ListItem", DisplayName = "early bound")]
    [DataRow("Object", DisplayName = "late bound")]
    public async Task AFormsItems_AreReachedWhereAutomationIsRefused(string declared)
    {
        var printed = await RunAsync(VBExecutionEngine.Interpreter, false,
            $"Dim item As {declared}",
            "Form2.List1.AddItem \"Oak\"",
            "On Error Resume Next",
            "Set item = Form2.List1.Items(0)",
            "item.Tag = \"tree\"",
            "Debug.Print CStr(Err.Number)",
            "Debug.Print Form2.List1.Items(0).Text & \" \" & Form2.List1.Items(0).Tag");

        CollectionAssert.AreEqual(new[] { "0", "Oak tree" }, printed, string.Join(" | ", printed));
    }
}
