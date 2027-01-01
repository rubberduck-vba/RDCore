using RDCore.Forms.Xaml;
using RDCore.SDK.Workspace;
using RDCore.Tests.Cli;
using static RDCore.Tests.External.PortedHandlersTests;

namespace RDCore.Tests.External;

/// <summary>
/// A UserForm whose <c>UserForm_Initialize</c> gives its lists their rows from arrays runs once it is ported, and its rows are read back.
/// A list filled again keeps its selected row.
/// </summary>
[TestClass]
[TestCategory("External host")]
[TestCategory(TestCategories.Slow)]
public sealed class PortedListRowsTests
{
    private static readonly string Form = UserForm1With(
        "Private Sub UserForm_Initialize()",
        "    Combo1.List = Array(\"Oak\", \"Pine\")",
        "    Debug.Print CStr(Combo1.ListCount) & Combo1.List(1)",
        "    Dim rows(1 To 2, 1 To 2) As Variant, v As Variant",
        "    rows(1, 1) = \"Ash\": rows(1, 2) = 4.5: rows(2, 1) = \"Elm\": rows(2, 2) = CCur(7)",
        "    With Combo1",
        "        .List = rows",
        "        v = .List",
        "    End With",
        "    Debug.Print LBound(v, 1) & UBound(v, 1) & LBound(v, 2) & UBound(v, 2)",
        "    Debug.Print v(0, 0) & v(0, 1) & v(1, 0) & TypeName(v(1, 1))",
        "    Dim names() As String",
        "    names = Split(\"a b c\")",
        "    List1.List = names",
        "    Debug.Print CStr(List1.ListCount) & List1.List(2)",
        "    List1.List = Combo1.List",
        "    Debug.Print CStr(List1.ListCount) & List1.List(0)",
        "    List1.ListIndex = 1",
        "    List1.List = Combo1.List",
        "    Debug.Print CStr(List1.ListIndex)",
        "End Sub");

    [TestMethod]
    public async Task TheListsOfAUserForm_HaveTheRowsOfTheirArrays_AfterThePort()
    {
        var program = Lines("Attribute VB_Name = \"Program\"", "Option Explicit", "Public Sub Main()", "    Load UserForm1",
            "    Dim o As Object: Set o = UserForm1.Combo1: o.ItemsSource = Array(1, 2, 3): Debug.Print CStr(o.ItemCount)", "    Unload UserForm1", "End Sub");
        var code = PortedUserForm(multiSelect: false, Form);
        var designer = FormXamlDocumentReader.DescriptorOf(
            "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"2\" Name=\"UserForm1\" Caption=\"UserForm1\">\n" +
            "  <ListBox Name=\"List1\" Width=\"81\" Height=\"60\" TabIndex=\"0\" />\n" +
            "  <ComboBox Name=\"Combo1\" Top=\"80\" Width=\"81\" TabIndex=\"1\" />\n" +
            "</Form>\n");

        var printed = await ModuleWorkspace.RunAsync([], program, Libraries, [("UserForm1", code, designer)], SupportedLanguages.VB6);

        CollectionAssert.AreEqual(new[] { "2Pine", "0101", "Ash4.5ElmCurrency", "3c", "2Ash", "1", "3" }, printed, $"{string.Join(" | ", printed)}\n{code}");
    }
}
