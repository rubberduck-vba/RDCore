using RDCore.Forms.Xaml;
using RDCore.SDK.Workspace;
using RDCore.Tests.Cli;

namespace RDCore.Tests.Workspace.Forms;

/// <summary>
/// A program gives an RDForms DataGrid its rows from an array of two dimensions (<c>Grid1.ItemsSource = rows</c>), on a form hosted by RDForms, headless.
/// </summary>
[TestClass]
[TestCategory(TestCategories.Slow)]
public sealed class RDFormsGridTests
{
    private const string Document =
        "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"Form2\" Caption=\"Grid\">\n" +
        "  <DataGrid Name=\"Grid1\" Left=\"8\" Top=\"8\" Width=\"200\" Height=\"100\" TabIndex=\"0\" />\n" +
        "</Form>\n";

    private static readonly string Code = string.Join("\r\n", [
        "Attribute VB_Name = \"Form2\"",
        "Attribute VB_GlobalNameSpace = False",
        "Attribute VB_Creatable = False",
        "Attribute VB_PredeclaredId = True",
        "Attribute VB_Exposed = False",
        "Option Explicit",
        "Private Sub Grid1_Changed()", "    Dim v As Variant", "    v = Grid1.ItemsSource", "    Debug.Print \"Changed \" & Grid1.SelectedIndex & \" \" & v(1, 1)", "End Sub",
        string.Empty]);

    private static Task<string[]> RunAsync(params string[] body)
        => ModuleWorkspace.RunAsync([], $"Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\n{string.Join("\r\n", body)}\r\nEnd Sub\r\n",
            new ModuleWorkspace.WorkspaceLibraries([], VisualBasicFormLifecycleTests.Shipped) with { Outside = VisualBasicFormLifecycleTests.RDFormsWorld() },
            [("Form2", Code, FormXamlDocumentReader.DescriptorOf(Document))], SupportedLanguages.VB6);

    [TestMethod]
    public async Task TheGridHasACopyOfTheRows_AndItsChangedRunsWhenCodeSelectsOne()
        => CollectionAssert.AreEqual(new[] { "2", "Pine", "Changed 1 Oak", "Changed -1 Ash" }, await RunAsync(
            "Dim rows(1 To 2, 1 To 2) As Variant",
            "rows(1, 1) = \"Oak\": rows(1, 2) = 12.5",
            "rows(2, 1) = \"Pine\": rows(2, 2) = 7",
            "Form2.Grid1.ItemsSource = rows",
            "rows(2, 1) = \"Elm\"",
            "Debug.Print Form2.Grid1.ItemCount",
            "Dim v As Variant",
            "v = Form2.Grid1.ItemsSource",
            "Debug.Print v(2, 1)",
            "Form2.Grid1.SelectedIndex = 1",
            "rows(1, 1) = \"Ash\"",
            "Form2.Grid1.ItemsSource = rows",
            "Unload Form2"));

    [TestMethod]
    public async Task TheRowsAreTakenLateBound_AreClearedByNothing_AndWhatIsNoTableIs380()
        => CollectionAssert.AreEqual(new[] { "1", "Oak", "0", "True", "380", "380", "380", "1" }, await RunAsync(
            "Dim rows(0 To 0, 0 To 0) As Variant",
            "rows(0, 0) = \"Oak\"",
            "Dim o As Object, v As Variant",
            "Set o = Form2.Grid1",
            "o.ItemsSource = rows",
            "Debug.Print o.ItemCount",
            "CallByName o, \"itemssource\", VbLet, rows",
            "v = CallByName(o, \"ItemsSource\", VbGet)",
            "Debug.Print v(0, 0)",
            "Set Form2.Grid1.ItemsSource = Nothing",
            "Debug.Print Form2.Grid1.ItemCount",
            "Debug.Print IsEmpty(Form2.Grid1.ItemsSource)",
            "Form2.Grid1.ItemsSource = rows",
            "Dim one(1 To 2) As Variant",
            "Dim objects(1 To 1, 1 To 1) As Variant",
            "Set objects(1, 1) = New Collection",
            "On Error Resume Next",
            "Form2.Grid1.ItemsSource = one",
            "Debug.Print Err.Number",
            "Err.Clear",
            "Form2.Grid1.ItemsSource = \"Oak\"",
            "Debug.Print Err.Number",
            "Err.Clear",
            "Form2.Grid1.ItemsSource = objects",
            "Debug.Print Err.Number",
            "Debug.Print Form2.Grid1.ItemCount",
            "Unload Form2"));
}
