using RDCore.SDK.Client;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Tests.Cli;
using static RDCore.Tests.External.PortedHandlersTests;

namespace RDCore.Tests.External;

/// <summary>
/// The code of a form that says which button Enter clicks, or docks a control, prints once the form is ported what it prints in the VB6 form, where the members
/// have VB6's own names.
/// </summary>
[TestClass]
[TestCategory("External host")]
[TestCategory(TestCategories.Slow)]
public sealed class PortedNewNamesTests
{
    private static string Form1(string statements) => Lines("VERSION 5.00", "Begin VB.Form Form1 ", "   ClientHeight    =   3000", "   ClientWidth     =   6000",
        "   Begin VB.CommandButton cmdOK ", "      Default         =   -1  'True", "      Height          =   330", "      Width           =   900", "   End",
        "   Begin VB.CommandButton cmd ", "      Index           =   1", "      Height          =   330", "      Width           =   900", "   End",
        "   Begin VB.PictureBox Picture1 ", "      Align           =   2  'Align Bottom", "      Height          =   330", "   End",
        "End", "Attribute VB_Name = \"Form1\"", "Attribute VB_PredeclaredId = True", "Option Explicit", "Private made As New Collection",
        "Public Sub Run()", "    Dim b As VB.CommandButton, i As Integer, v As Variant, n As Long", "    i = 1", "    Set b = cmdOK", $"    {statements}",
        "    For n = made.Count To 1 Step -1: Unload made(n): Next", "End Sub",
        "Private Function Other() As Form1", "    Dim f As Form1", "    Set f = New Form1", "    made.Add f", "    Set Other = f", "End Function");

    [TestMethod]
    [DataRow("Debug.Print cmdOK.Default & cmd(1).Default", "TrueFalse", DisplayName = "the designer's")]
    [DataRow("cmd(i).Default = True: Debug.Print cmd(1).Default", "True", DisplayName = "an element of an array")]
    [DataRow("cmd(1).Default = False: Debug.Print cmdOK.Default & cmd(1).Default", "TrueFalse", DisplayName = "False, given to another button")]
    [DataRow("cmdOK.Default = False: Debug.Print cmdOK.Default & cmd(1).Default", "FalseFalse")]
    [DataRow("cmdOK.Default = i > 5: If cmdOK.Default Then Debug.Print \"yes\" Else Debug.Print \"no\"", "no")]
    [DataRow("v = \"1\": cmd(1).Default = v: Debug.Print cmd(1).Default", "True", DisplayName = "a String that is a number")]
    [DataRow("v = Null: On Error Resume Next: cmdOK.Default = v: Debug.Print Err.Number", "94", DisplayName = "Null")]
    [DataRow("b.Cancel = True: With b: Debug.Print .Cancel & cmd(1).Cancel: End With", "TrueFalse", DisplayName = "a variable")]
    [DataRow("Debug.Print Picture1.Align: Picture1.Align = vbAlignTop: Debug.Print Picture1.Align", "2| 1")]
    [DataRow("With Other: .cmdOK.Default = False: Debug.Print .cmdOK.Default & made.Count: End With", "False1", DisplayName = "the form of a block that a function gives")]
    [DataRow("Other.cmdOK.Default = False: Debug.Print made.Count", "1", DisplayName = "a form that a function gives, asked for once")]
    [DataRow("With Other.cmd(1): .Default = True: Debug.Print made.Count: End With", "1", DisplayName = "a button of a form that a function gives")]
    [DataRow("With Other: With .cmd(1): .Default = True: Debug.Print made.Count: End With: End With", "1", DisplayName = "a form that a function gives, from a block in its own")]
    [DataRow("Dim c As Object, s As String: For Each c In Controls: s = s & c.Name & \"/\": Next: Debug.Print s & Controls(0).Name", "cmdOK/cmd/Picture1/cmdOK", DisplayName = "the order of Controls")]
    public async Task TheCodeOfTheForm_PrintsTheSame_BeforeAndAfterTheFormIsPorted(string statements, string expected)
    {
        var form = Form1(statements);
        var program = Lines("Attribute VB_Name = \"Program\"", "Option Explicit", "Public Sub Main()", "    Load Form1", "    Form1.Run", "    Unload Form1", "End Sub");

        var before = await ModuleWorkspace.RunAsync([], program, Libraries, [("Form1", form, FormDesigner.Read(form)!)], SupportedLanguages.VB6);
        var (code, designer) = await PortedAsync(form);
        var after = await ModuleWorkspace.RunAsync([], program, Libraries, [("Form1", code, designer)], SupportedLanguages.VB6);

        Assert.AreEqual(expected.Replace(" ", ""), string.Join("|", before.Select(line => line.Trim())), "the .frm");
        Assert.AreEqual(expected.Replace(" ", ""), string.Join("|", after.Select(line => line.Trim())), $"the port: {code}");
    }

    // the class of a VB6 form that is not ported has the property, whichever way the code is bound.
    [TestMethod]
    public async Task AnUnportedFormsAlign_IsReadAndWritten_LateBoundToo()
    {
        var form = Form1("Dim o As Object: Set o = Picture1: o.Align = 3: Debug.Print o.Align & Picture1.Align & CallByName(Picture1, \"Align\", VbGet)");
        var program = Lines("Attribute VB_Name = \"Program\"", "Option Explicit", "Public Sub Main()", "    Load Form1", "    Form1.Run", "    Unload Form1", "End Sub");

        var printed = await ModuleWorkspace.RunAsync([], program, Libraries, [("Form1", form, FormDesigner.Read(form)!)], SupportedLanguages.VB6);

        CollectionAssert.AreEqual(new[] { "333" }, printed, string.Join(" | ", printed));
    }
}
