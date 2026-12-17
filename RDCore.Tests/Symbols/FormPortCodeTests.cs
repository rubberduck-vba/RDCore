using System.Text.RegularExpressions;
using RDCore.Parsing;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Symbols;
using RDCore.Tests.Runtime.Libraries;

namespace RDCore.Tests.Symbols;

/// <summary>
/// The code a port to RDForms would have to rewrite, which refuses the form (<see cref="FormPorter"/>): a member, a type, a ProgID or an event handler that the
/// port map has another name, value or unit for, however the code reaches it, in the form's module or in another that may use the form. The same names refuse
/// nothing when they are bound to something else.
/// </summary>
[TestClass]
public sealed class FormPortCodeTests
{
    private static readonly Uri Root = new("file://rdcore-test");

    internal static Uri ModuleOf(string name) => SymbolUri.Module(Root, name);

    private static string Lines(params string[] lines) => string.Join("\r\n", lines) + "\r\n";

    // the VB library a VB6 project sees, and the one a VBA project's UserForm reference gives it.
    private static readonly Lazy<IReadOnlyList<Symbol>> Libraries = new(() => [.. new LibrarySymbolProvider(Root,
        LibrarySymbolProvider.Load(ShippedLibrariesTests.Platform, [new RDCoreReference { Name = "MSForms" }], SupportedLanguages.VB6), true).ProvideSymbols()]);

    // the modules of a project, by their file names, and what their names are bound to.
    internal static (WorkspaceComposition Composition, IReadOnlyList<ParsedModule> Modules) Compose(params (string File, string Source)[] files)
        => Compose([.. files.Select(file => (file.File, file.Source, ReadOnlyMemory<byte>.Empty))]);

    internal static (WorkspaceComposition Composition, IReadOnlyList<ParsedModule> Modules) Compose(
        IReadOnlyList<(string File, string Source, ReadOnlyMemory<byte> Companion)> files)
    {
        var modules = files.SelectMany(file =>
        {
            var uri = new Uri(Path.Combine(Path.GetTempPath(), "rdcore-form-porter", file.File));
            var parse = new ModuleParser().Parse(uri, file.Source) with
            {
                Designer = FormDesigner.Read(file.File, file.Source, file.Companion, out _),
            };
            return parse.SyntaxTree is null
                ? []
                : ParsedModules.Of(Root, uri, parse, Path.GetFileNameWithoutExtension(file.File), ModuleKinds.Of(null, file.Source, file.File));
        }).ToArray();
        return (WorkspaceSymbolResolver.ComposeWithScopes(Root, modules.Select(module => (module.Uri, module.Kind, module.Parse)), new IntrinsicSymbolResolver(),
            true, libraries: Libraries.Value), modules);
    }

    private static string Board(params string[] code) => Lines([
        "VERSION 5.00",
        "Begin VB.Form Board ",
        "   Caption         =   \"Board\"",
        "   Begin VB.CommandButton cmdOK ",
        "      Height          =   330",
        "   End",
        "   Begin VB.Label Cell ",
        "      Index           =   0",
        "   End",
        "   Begin VB.CheckBox Check1 ",
        "      Height          =   330",
        "   End",
        "   Begin VB.CheckBox Many ",
        "      Index           =   0",
        "   End",
        "   Begin VB.OptionButton Option1 ",
        "      Height          =   330",
        "   End",
        "   Begin VB.Image Image1 ",
        "      Height          =   330",
        "   End",
        "   Begin VB.TextBox Text1 ",
        "      Height          =   330",
        "   End",
        "End",
        "Attribute VB_Name = \"Board\"",
        "Attribute VB_PredeclaredId = True",
        "Option Explicit",
        .. code]);

    private static string Other(params string[] code) => Lines([
        "VERSION 5.00",
        "Begin VB.Form Other ",
        "   Caption         =   \"Other\"",
        "   Begin VB.TextBox Text2 ",
        "      Height          =   330",
        "   End",
        "   Begin VB.TextBox Text3 ",
        "      Index           =   0",
        "   End",
        "End",
        "Attribute VB_Name = \"Other\"",
        "Attribute VB_PredeclaredId = True",
        "Option Explicit",
        .. code]);

    private static string UserForm(params string[] code) => Lines([
        "VERSION 5.00",
        "Begin {C62A69F0-16DC-11CE-9E98-00AA00574A4F} Dialog ",
        "   Caption         =   \"Dialog\"",
        "End",
        "Attribute VB_Name = \"Dialog\"",
        "Attribute VB_PredeclaredId = True",
        "Option Explicit",
        .. code]);

    private static readonly string Widget = Lines("VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", "Attribute VB_Name = \"Widget\"", "Public Left As Long");

    private static string[] Procedure(string statements)
        => ["Public Sub Run(ByVal ctl As Object, ByRef n As Long, ByVal s As String)", .. statements.Split(" | "), "End Sub"];

    // what the refusal says is written at each place, in order; empty when the form is ported.
    private static string RefusedFor(string form, params (string File, string Source)[] files)
    {
        var port = Port(form, files);
        if (port.Refusal is null)
        {
            return string.Empty;
        }

        Assert.AreEqual("portForm.codeNotPorted", port.Refusal.Code, port.Refusal.Message);
        Assert.IsTrue(port.Edit.DocumentChanges is null || !port.Edit.DocumentChanges.Any(), "a refusal edits nothing");
        return string.Join(", ", Regex.Matches(port.Refusal.Message, @"\d+ \(([^)]*)\)").Select(match => match.Groups[1].Value));
    }

    private static FormPort Port(string form, params (string File, string Source)[] files)
    {
        var (composition, modules) = Compose(files);
        var file = new Uri(Path.Combine(Path.GetTempPath(), "rdcore-form-porter", $"{form}.frm"));
        return FormPorter.Port(
            new FormPortRequest(ModuleOf(form), file, files.Single(each => each.File == $"{form}.frm").Source, false, _ => false, null), composition, modules);
    }

    // a position or a size is in twips for a VB6 form's code and in pixels for an RDForms form's, whichever way the code reaches the control.
    [TestMethod]
    [DataRow("cmdOK.Left = 5", "Left")]
    [DataRow("n = Me.cmdOK.Top", "Top")]
    [DataRow("Cell(0).Width = 5", "Width")]
    [DataRow("cmdOK.Move 1, 2", "Move")]
    [DataRow("Left = 5", "Left")]
    [DataRow("Me.Height = Me.Width", "Height, Width")]
    [DataRow("With Cell(0) | .Left = 5 | End With", "Left")]
    [DataRow("With Me | With .cmdOK | .Left = 5 | End With | End With", "Left")]
    [DataRow("ctl.Left = 5", "Left")]
    [DataRow("With ctl | .Left = 5 | End With", "Left")]
    [DataRow("Me.Controls(0).Left = 5", "Left")]
    [DataRow("Me!cmdOK.Left = 5", "Left")]
    [DataRow("CallByName cmdOK, \"Left\", VbLet, 5", "CallByName")]
    [DataRow("CallByName cmdOK, s, VbLet, 5", "CallByName")]
    public void APositionOrASize_RefusesTheForm(string statements, string written)
        => Assert.AreEqual(written, RefusedFor("Board", ("Board.frm", Board(Procedure(statements)))));

    // a value RDForms writes otherwise: a CheckBox's is True, False or Null, and is the control's own when the code names the control for it.
    [TestMethod]
    [DataRow("Check1.Value = 1", "Value")]
    [DataRow("Check1 = 1", "Check1")]
    [DataRow("n = Me.Check1", "Check1")]
    [DataRow("Many(0) = 1", "Many")]
    [DataRow("Me!Check1 = 1", "Check1")]
    [DataRow("Me.Controls(\"Check1\") = 1", "Check1")]
    [DataRow("Image1.Stretch = True", "Stretch")]
    [DataRow("Text1.Appearance = 0", "Appearance")]
    public void AValueRDFormsWritesOtherwise_RefusesTheForm(string statements, string written)
        => Assert.AreEqual(written, RefusedFor("Board", ("Board.frm", Board(Procedure(statements)))));

    [TestMethod]
    [DataRow("Dim x As VB.Label", "VB.Label")]
    [DataRow("Dim x As TextBox", "TextBox")]
    [DataRow("If TypeOf ctl Is CheckBox Then n = 1", "CheckBox")]
    [DataRow("If TypeOf ctl Is VB.CheckBox Then n = 1", "VB.CheckBox")]
    [DataRow("Me.Controls.Add \"VB.Label\", \"x\"", "\"VB.Label\"")]
    [DataRow("Me.Controls.Add s, \"x\"", "Controls.Add")]
    public void AClassOfTheLibrary_RefusesTheForm(string statements, string written)
        => Assert.AreEqual(written, RefusedFor("Board", ("Board.frm", Board(Procedure(statements)))));

    [TestMethod]
    [DataRow("Private Sub cmdOK_MouseMove(Button As Integer, Shift As Integer, X As Single, Y As Single)", "cmdOK_MouseMove")]
    [DataRow("Private Sub Form_MouseDown(Button As Integer, Shift As Integer, X As Single, Y As Single)", "Form_MouseDown")]
    [DataRow("Private Sub Text1_DblClick()", "Text1_DblClick")]
    [DataRow("Private Sub cmdOK_Click()", "")]
    [DataRow("Private Sub Form_Load()", "")]
    [DataRow("Private Sub Form_QueryUnload(Cancel As Integer, UnloadMode As Integer)", "")]
    [DataRow("Private Sub Nobody_MouseMove()", "")]
    public void AHandlerOfAnEventThatPortsToAnother_RefusesTheForm_AndAnyOtherDoesNot(string header, string written)
        => Assert.AreEqual(written, RefusedFor("Board", ("Board.frm", Board(header, "End Sub"))));

    [TestMethod]
    [DataRow("s = Left(s, 2) & Left$(s, 1)")]
    [DataRow("cmdOK.Caption = s")]
    [DataRow("n = Me.ScaleWidth")]
    [DataRow("Option1.Value = True")]
    [DataRow("Dim Width As Long | Width = 5")]
    [DataRow("Dim w As Widget | Set w = New Widget | w.Left = 5")]
    [DataRow("Dim r As Rect | r.Left = 5")]
    [DataRow("Set ctl = Check1 | Check1.Caption = s")]
    [DataRow("With Check1 | .Caption = s | End With")]
    [DataRow("CallByName cmdOK, \"Caption\", VbLet, s")]
    [DataRow("Dim Check1 As Long | Check1 = 1")]
    [DataRow("Option1 = True")]
    [DataRow("Many(0).Caption = s")]
    [DataRow("Me.Controls(\"Check1\").Caption = s")]
    [DataRow("Dim c As New Collection | c.Add s")]
    [DataRow("Dim x As MSForms.Label | Set x = ctl | x.Left = 5")]
    [DataRow("Dim x As MSForms.CheckBox | Set x = ctl | x.Value = 1")]
    [DataRow("Dim x As MSForms.Label")]
    [DataRow("Dim x As Shape")]
    public void CodeThatMeansTheSameWithRDForms_RefusesNothing(string statements)
        => Assert.AreEqual(string.Empty, RefusedFor("Board",
            ("Board.frm", Board(["Private Type Rect", "    Left As Long", "End Type", .. Procedure(statements)])), ("Widget.cls", Widget), ("Shape.cls", Widget.Replace("Widget", "Shape"))));

    [TestMethod]
    [DataRow("Board.Left = 5", "Left")]
    [DataRow("Board.cmdOK.Left = 5", "Left")]
    [DataRow("With Board.cmdOK | .Left = 5 | End With", "Left")]
    [DataRow("Dim b As Board | Set b = New Board | b.Left = 5", "Left")]
    [DataRow("ctl.Left = 5", "Left")]
    [DataRow("Board.Check1 = 1", "Check1")]
    [DataRow("Other.Left = 5", "")]
    [DataRow("Other.Text2.Left = 5", "")]
    [DataRow("Other.Text3(0).Left = 5", "")]
    [DataRow("With Other | With ctl.Item(.Left) | End With | End With", "")]
    [DataRow("With Other | .Left = 5 | .Text2.Top = 5 | End With", "")]
    [DataRow("Dim o As Other | Set o = New Other | o.Left = 5", "")]
    [DataRow("Board.Show", "")]
    public void CodeOfAnotherModule_RefusesTheForm_UnlessItIsOfAnotherForm(string statements, string written)
        => Assert.AreEqual(written, RefusedFor("Board", ("Board.frm", Board()), ("Other.frm", Other()),
            ("Helpers.bas", Lines(["Attribute VB_Name = \"Helpers\"", "Option Explicit", .. Procedure(statements)]))));

    [TestMethod]
    [DataRow("Left = 5 | Me.Top = 5 | Text2.Left = 5 | Me.Text2.Width = 5", "")]
    [DataRow("Board.Left = 5", "Left")]
    public void CodeOfAnotherForm_RefusesNothingForItself(string statements, string written)
        => Assert.AreEqual(written, RefusedFor("Board", ("Board.frm", Board()), ("Other.frm", Other(Procedure(statements)))));

    [TestMethod]
    [DataRow("Private Sub UserForm_Initialize() | End Sub", "UserForm_Initialize")]
    [DataRow("Public Sub Run(ByVal x As Object) | Set x = New MSForms.DataObject | End Sub", "MSForms.DataObject")]
    [DataRow("Public Sub Run() | Me.Width = 100 | End Sub", "Width")]
    [DataRow("Public Sub Run() | Dim x As MSForms.Label | End Sub", "MSForms.Label")]
    [DataRow("Public Sub Run() | Me.Controls.Add \"Forms.Label.1\" | End Sub", "\"Forms.Label.1\"")]
    [DataRow("Public Function Class() As String | Class = \"ThunderDFrame\" | End Function", "\"ThunderDFrame\"")]
    [DataRow("Public Sub Run() | Me.Caption = \"x\" | End Sub", "")]
    public void AUserFormsCode_IsReadByItsOwnLibrarysMap(string code, string written)
        => Assert.AreEqual(written, RefusedFor("Dialog", ("Dialog.frm", UserForm(code.Split(" | ")))));

    [TestMethod]
    public void TheRefusal_NamesEachFileAndLine_CountedFromOne()
    {
        var board = Board(Procedure("cmdOK.Left = 5 | cmdOK.Top = 5"));
        var helpers = Lines("Attribute VB_Name = \"Helpers\"", "Public Sub Run()", "    Board.Left = 5", "End Sub");

        var refusal = Port("Board", ("Board.frm", board), ("Helpers.bas", helpers)).Refusal!;

        var first = Array.IndexOf(board.Split("\r\n"), "cmdOK.Left = 5") + 1;
        StringAssert.EndsWith(refusal.Message, $"Board.frm {first} (Left), {first + 1} (Top); Helpers.bas 3 (Left)");
    }

    // an expression nested too deeply to be analyzed holds names that are bound to nothing.
    [TestMethod]
    public void AnExpressionThatIsNotAnalyzed_RefusesTheForm()
    {
        var deep = $"n = {new string('(', 2600)}cmdOK.Left{new string(')', 2600)}";

        Assert.IsTrue(Port("Board", ("Board.frm", Board(Procedure(deep)))).IsRefused);
    }

    [TestMethod]
    public void AModuleWithASyntaxError_RefusesTheForm_WhoseUsesAreNotAllKnown()
    {
        var port = Port("Board", ("Board.frm", Board()), ("Helpers.bas", Lines("Attribute VB_Name = \"Helpers\"", "Public Sub Run(", "End Sub")));

        Assert.AreEqual("portForm.notChecked", port.Refusal?.Code);
        StringAssert.Contains(port.Refusal!.Message, "Helpers");
    }
}
