using RDCore.Forms.Xaml;
using RDCore.SDK.Client;
using RDCore.SDK.Workspace;
using RDCore.Tests.Cli;
using static RDCore.Tests.External.PortedHandlersTests;

namespace RDCore.Tests.External;

/// <summary>
/// The code of a module that uses a control of a ported UserForm as an object, and for its value, runs after the port: each program prints what it prints in
/// Excel before the form is ported. The list has the items a and b, and b is selected; the second page of the MultiPage is.
/// </summary>
[TestClass]
[TestCategory("External host")]
[TestCategory(TestCategories.Slow)]
public sealed class PortedObjectUseTests
{
    private static readonly (string File, string Source) Holder = ("Holder.cls", Lines("Attribute VB_Name = \"Holder\"", "Option Explicit",
        "Public Sub Attach(ByVal b As Variant)", "    Debug.Print \"attached \" & TypeName(b)", "End Sub"));

    private static readonly (string File, string Source) Keyed = ("Keyed.cls", Lines("VERSION 1.0 CLASS", "Attribute VB_Name = \"Keyed\"", "Option Explicit",
        "Public Property Get Item(ByVal key As String) As Variant", "Attribute Item.VB_UserMemId = 0", "End Property",
        "Public Property Let Item(ByVal key As String, ByVal v As Variant)", "    Debug.Print \"item \" & TypeName(v)", "End Property"));

    private static readonly (string File, string Source) Picker = ("Picker.cls", Lines("Attribute VB_Name = \"Picker\"", "Option Explicit",
        "Public Event Picked(ByVal b As MSForms.ListBox)", "Private held As New Collection",
        "Public Sub Pick(ByVal b As MSForms.ListBox)", "    held.Add b", "    RaiseEvent Picked(b)",
        "    Debug.Print \"picked \" & held.Count & TypeName(held(1))", "End Sub"));

    [TestMethod]
    [DataRow("If lb Is Nothing Then Debug.Print \"none\" Else Debug.Print \"some\"", "some")]
    [DataRow("Dim none As MSForms.ListBox: Debug.Print none Is Nothing", "True", DisplayName = "a variable that holds no control")]
    [DataRow("Dim all As New Collection: all.Add lb, \"k\": Debug.Print TypeName(all(\"k\"))", "ListBox")]
    [DataRow("Debug.Print TypeName(lb)", "ListBox")]
    [DataRow("Dim a As Variant: a = Array(1, lb): Debug.Print TypeName(a(1))", "ListBox")]
    [DataRow("If TypeOf lb Is MSForms.ListBox Then Debug.Print \"is\" Else Debug.Print \"is not\"", "is")]
    [DataRow("Dim h As New Holder: h.Attach lb", "attached ListBox")]
    [DataRow("Dim h As Object: Set h = New Holder: h.Attach lb", "attached ListBox", DisplayName = "a call that is bound as the code runs")]
    [DataRow("Dim s As String: s = lb: Debug.Print s & lb", "bb")]
    [DataRow("Show1 b:=lb", "2")]
    [DataRow("Show1 lb", "2")]
    [DataRow("Dim p As New Picker: p.Pick lb", "picked 1ListBox")]
    [DataRow("Dim all As New Collection: all.Add mp: Debug.Print TypeName(all(1))", "MultiPage")]
    [DataRow("Dim h As New Keyed: h(\"k\") = lb", "item ListBox", DisplayName = "the default property of a class, given an index")]
    [DataRow("lb.ListIndex = -1: Debug.Print IsNull(lb)", "True", DisplayName = "a list with nothing picked")]
    [DataRow("lb.ListIndex = -1: Debug.Print IsNull(UserForm1.List1)", "True", DisplayName = "the same list, named on its form")]
    [DataRow("lb.ListIndex = -1: Debug.Print IsNull(UserForm1.Controls(\"List1\"))", "True", DisplayName = "the same list, found by its name")]
    [DataRow("UserForm1.List1 = \"a\": Debug.Print CStr(lb.ListIndex)", "0", DisplayName = "a list given the value of an item")]
    public Task AControlUsedAsAnObject_AndForItsValue_IsWhatItWas_AfterThePort(string statements, string expected) => AssertPrintsAfterThePort(statements, expected);

    [TestMethod]
    [DataRow("Debug.Print mp(1).Caption & mp(\"Page1\").Caption", "21", DisplayName = "the pages of a MultiPage named alone")]
    [DataRow("Debug.Print UserForm1.Pages1(1).Caption & UserForm1.Controls(\"Pages1\")(0).Caption", "21", DisplayName = "the same MultiPage, named on its form")]
    [DataRow("Debug.Print mp!Page2.Caption", "2", DisplayName = "a page after an exclamation mark")]
    public Task APageOfAMultiPageNamedAlone_IsWhatItWas_AfterThePort(string statements, string expected) => AssertPrintsAfterThePort(statements, expected);

    private static async Task AssertPrintsAfterThePort(string statements, string expected)
    {
        var program = Lines("Attribute VB_Name = \"Program\"", "Option Explicit", "Public Sub Show1(ByVal b As MSForms.ListBox)", "    Debug.Print CStr(b.ListCount)", "End Sub",
            "Public Sub Main()", "    Dim lb As MSForms.ListBox, mp As MSForms.MultiPage", "    Load UserForm1", "    Set lb = UserForm1.List1", "    Set mp = UserForm1.Pages1",
            "    lb.AddItem \"a\"", "    lb.AddItem \"b\"", "    lb.ListIndex = 1", "    mp.Value = 1", $"    {statements}", "    Unload UserForm1", "End Sub");
        var ported = PortedProject(multiSelect: false, UserForm1With(), ("Program.bas", program), Holder, Keyed, Picker);
        var form = FormXamlDocumentReader.DescriptorOf(
            "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"2\" Name=\"UserForm1\" Caption=\"UserForm1\">\n" +
            "  <ListBox Name=\"List1\" Left=\"8\" Top=\"8\" Width=\"81\" Height=\"60\" TabIndex=\"0\" />\n" +
            "  <MultiPage Name=\"Pages1\" TabIndex=\"1\"><Page Name=\"Page1\" Caption=\"1\" /><Page Name=\"Page2\" Caption=\"2\" /></MultiPage>\n" +
            "</Form>\n");

        var printed = await ModuleWorkspace.RunAsync([("Holder", ported["Holder.cls"]), ("Keyed", ported["Keyed.cls"]), ("Picker", ported["Picker.cls"])], ported["Program.bas"], Libraries,
            [("UserForm1", ported["UserForm1.frm"], form)], SupportedLanguages.VB6);

        CollectionAssert.AreEqual(new[] { expected }, printed, $"{string.Join(" | ", printed)}\n{ported["Program.bas"]}");
    }
}
