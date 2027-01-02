using System.IO.Abstractions.TestingHelpers;
using System.Text;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Forms.Import.MSForms;
using RDCore.Forms.Import.VB6;
using RDCore.Forms.Model;
using RDCore.Forms.Xaml;
using RDCore.SDK.Client;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Symbols;
using RDCore.Tests.Cli;
using P = RDCore.Forms.Model.Properties;

namespace RDCore.Tests.Symbols;

/// <summary>
/// The designer half of a form's port to RDForms: the edit that turns a <c>.frm</c> and its <c>.frx</c> into a <c>.rdform</c> and a <c>.xaml</c>, applied
/// to files; each reason the port is refused, with an empty edit; the companion that is kept when the <c>.xaml</c> does not hold all of its data, or when
/// another form may use it; and the share of the file that the <c>.rdform</c> keeps.
/// </summary>
[TestClass]
public sealed class FormPorterTests
{
    private static readonly string Folder = Path.Combine(Path.GetTempPath(), "rdcore-form-porter");
    private static readonly Encoding Windows1252 = CodePagesEncodingProvider.Instance.GetEncoding(1252)!;

    private static string PathOf(string file) => Path.Combine(Folder, file);

    // MVVM's ExampleView with code a port keeps as it is written: the fixture's own names a handler UserForm_QueryClose, and is in a project of its own.
    private static readonly byte[] UserForm = Windows1252.GetBytes(UnattendedRunTests.ExampleView(
        string.Concat(Enumerable.Range(1, 20).Select(index => $"Public Function Answer{index}() As Long\r\n    Answer{index} = {index}\r\nEnd Function\r\n"))).Source);

    private static MockFileSystem Files(params (string Name, byte[] Bytes)[] files)
        => new(files.ToDictionary(file => PathOf(file.Name), file => new MockFileData(file.Bytes)));

    private static FormPortRequest Request(MockFileSystem files, string name, bool unsaved = false)
    {
        var text = Windows1252.GetString(files.File.ReadAllBytes(PathOf(name + ".frm")));
        var frx = PathOf(name + ".frx");
        return new FormPortRequest(FormPortCodeTests.ModuleOf(name), new Uri(PathOf(name + ".frm")), text, unsaved,
            uri => files.File.Exists(uri.LocalPath), files.File.Exists(frx) ? files.File.ReadAllBytes(frx) : null, null, new(ProjectScreenUnit.Twips));
    }

    // the port of the form on the files, as they are.
    private static FormPort Port(MockFileSystem files, string name, bool unsaved = false)
    {
        var (composition, modules) = FormPortCodeTests.Compose([.. files.AllFiles.Where(path => Path.GetExtension(path) == ".frm").Select(path =>
            (Path.GetFileName(path), Windows1252.GetString(files.File.ReadAllBytes(path)),
                (ReadOnlyMemory<byte>)(files.File.Exists(Path.ChangeExtension(path, ".frx")) ? files.File.ReadAllBytes(Path.ChangeExtension(path, ".frx")) : [])))]);
        return FormPorter.Port(Request(files, name, unsaved), composition, modules);
    }

    private static async Task ApplyAsync(MockFileSystem files, FormPort port)
    {
        var result = await new WorkspaceEditFiles(files, ModuleFileText.DefaultAnsiCodePage).ApplyAsync(port.Edit, _ => null, CancellationToken.None);
        Assert.IsTrue(result.Applied, result.FailureReason);
    }

    private static byte[] FromLine(byte[] frm, string firstLine)
    {
        var at = frm.AsSpan().IndexOf(Encoding.ASCII.GetBytes(firstLine));
        Assert.IsGreaterThan(0, at, "the fixture has the line");
        return frm[at..];
    }

    private static string[] Names(FormDescriptor designer)
        => [.. designer.AllControls().Select(control => control.Name).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    private static string[] Names(FormXamlRead read)
        => [.. read.Form!.Components.Skip(1).Select(component => component.Name).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    private const string MdiForm = "VERSION 5.00\r\nBegin VB.MDIForm Shell\r\n   Caption         =   \"Shell\"\r\nEnd\r\nAttribute VB_Name = \"Shell\"\r\n";

    // the Index is not one, which the read reports, with its line.
    private const string InvalidIndex =
        "VERSION 5.00\r\nBegin VB.Form Grid\r\n   Caption         =   \"Grid\"\r\n" +
        "   Begin VB.Label Label1\r\n      Index           =   -1\r\n   End\r\nEnd\r\n" +
        "Attribute VB_Name = \"Grid\"\r\nOption Explicit\r\nPrivate Sub Form_Load()\r\n    Caption = \"loaded\"\r\nEnd Sub\r\n" +
        "Private Sub Form_Click()\r\nEnd Sub\r\n";

    private static void AssertRefused(FormPort port, string code)
    {
        Assert.IsTrue(port.IsRefused);
        Assert.AreEqual(RefactorNoticeKind.Refusal, port.Refusal!.Kind);
        Assert.AreEqual(code, port.Refusal.Code);
        Assert.IsTrue(port.Edit.DocumentChanges is null || !port.Edit.DocumentChanges.Any(), "a refusal edits nothing");
        Assert.IsEmpty(port.Findings);
    }

    [TestMethod]
    public async Task AUserForm_BecomesARdformAndAXaml_AndItsFrxIsDeleted()
    {
        var frm = UserForm;
        var frx = UnattendedRunTests.Fixture("ExampleView.frx");
        var files = Files(("ExampleView.frm", frm), ("ExampleView.frx", frx));

        var port = Port(files, "ExampleView");
        await ApplyAsync(files, port);

        Assert.IsFalse(port.IsRefused);
        CollectionAssert.AreEquivalent(new[] { "ExampleView.rdform", "ExampleView.xaml" }, files.AllFiles.Select(Path.GetFileName).ToArray());
        CollectionAssert.AreEqual(FromLine(frm, "Attribute VB_Name"), files.File.ReadAllBytes(PathOf("ExampleView.rdform")), "the code half, as written");
        var read = FormXaml.Read(files.File.ReadAllText(PathOf("ExampleView.xaml")));
        Assert.AreEqual("ExampleView", read.Form!.Name);
        CollectionAssert.AreEqual(Names(FormDesigner.Read(Windows1252.GetString(frm), frx)!), Names(read));
    }

    [TestMethod]
    public async Task AVisualBasic6Form_BecomesARdformAndAXaml_AndItsFrxIsDeleted()
    {
        var frm = UnattendedRunTests.Fixture("Intrinsics.frm");
        var frx = UnattendedRunTests.Fixture("Intrinsics.frx");
        var files = Files(("Intrinsics.frm", frm), ("Intrinsics.frx", frx));

        var port = Port(files, "Intrinsics");
        await ApplyAsync(files, port);

        CollectionAssert.AreEquivalent(new[] { "Intrinsics.rdform", "Intrinsics.xaml" }, files.AllFiles.Select(Path.GetFileName).ToArray());
        CollectionAssert.AreEqual(FromLine(frm, "Attribute VB_Name"), files.File.ReadAllBytes(PathOf("Intrinsics.rdform")));
        var read = FormXaml.Read(files.File.ReadAllText(PathOf("Intrinsics.xaml")));
        Assert.AreEqual("Intrinsics", read.Form!.Name);
        CollectionAssert.AreEqual(Names(FormDesigner.Read(Windows1252.GetString(frm), frx)!), Names(read));
    }

    // VB6 cites a long text in a .frx as $"Board.frx":0000, and writes its length in 4 bytes before it.
    [TestMethod]
    public async Task AVisualBasic6FormWhoseFrxHoldsOnlyALongText_HasTheTextInItsXaml()
    {
        const string text = "First line\r\nSecond line";
        var files = Files(
            ("Board.frm", Windows1252.GetBytes(
                "VERSION 5.00\r\nBegin VB.Form Board\r\n   Caption         =   \"Board\"\r\n" +
                "   Begin VB.TextBox Notes\r\n      MultiLine       =   -1  'True\r\n      Text            =   $\"Board.frx\":0000\r\n   End\r\nEnd\r\n" +
                "Attribute VB_Name = \"Board\"\r\nOption Explicit\r\n")),
            ("Board.frx", [.. BitConverter.GetBytes(text.Length), .. Windows1252.GetBytes(text)]));

        var port = Port(files, "Board");
        await ApplyAsync(files, port);

        Assert.IsFalse(port.IsRefused, port.Refusal?.Message);
        var notes = FormXaml.Read(files.File.ReadAllText(PathOf("Board.xaml"))).Form!.Components.Single(component => component.Name == "Notes");
        Assert.AreEqual(text.ReplaceLineEndings("\n"), notes.Get(RDCore.Forms.Model.Properties.TextValue).ReplaceLineEndings("\n"));
        CollectionAssert.AreEquivalent(new[] { "Board.rdform", "Board.xaml" }, files.AllFiles.Select(Path.GetFileName).ToArray(), "all the .frx held is carried over");
    }

    [TestMethod]
    public void TheEdit_RenamesFirst_ThenDeletesTheDesigner_ThenCreatesTheXamlAndWritesIt_ThenDeletesTheFrx()
    {
        var files = Files(
            ("ExampleView.frm", UserForm), ("ExampleView.frx", UnattendedRunTests.Fixture("ExampleView.frx")));

        var changes = Port(files, "ExampleView").Edit.DocumentChanges!.ToArray();

        Assert.HasCount(5, changes);
        Assert.AreEqual(DocumentUri.FromFileSystemPath(PathOf("ExampleView.frm")), changes[0].RenameFile!.OldUri);
        Assert.AreEqual(DocumentUri.FromFileSystemPath(PathOf("ExampleView.rdform")), changes[0].RenameFile!.NewUri);
        Assert.AreEqual(DocumentUri.FromFileSystemPath(PathOf("ExampleView.rdform")), changes[1].TextDocumentEdit!.TextDocument.Uri);
        Assert.AreEqual(DocumentUri.FromFileSystemPath(PathOf("ExampleView.xaml")), changes[2].CreateFile!.Uri);
        Assert.AreEqual(DocumentUri.FromFileSystemPath(PathOf("ExampleView.xaml")), changes[3].TextDocumentEdit!.TextDocument.Uri);
        Assert.AreEqual(DocumentUri.FromFileSystemPath(PathOf("ExampleView.frx")), changes[4].DeleteFile!.Uri);
    }

    [TestMethod]
    public void AFileWithNoDesignerBlock_IsRefused_AsNoForm()
    {
        var files = Files(("Plain.frm", Windows1252.GetBytes("Attribute VB_Name = \"Plain\"\r\nOption Explicit\r\n")));

        AssertRefused(Port(files, "Plain"), "portForm.notAForm");
    }

    [TestMethod]
    public void AFormWithUnsavedChanges_IsRefused()
    {
        var files = Files(("ExampleView.frm", UserForm));

        AssertRefused(Port(files, "ExampleView", unsaved: true), "portForm.unsaved");
    }

    [TestMethod]
    [DataRow("ExampleView.rdform")]
    [DataRow("ExampleView.xaml")]
    public void AFormWhoseTargetExists_IsRefused(string existing)
    {
        var files = Files(("ExampleView.frm", UserForm), (existing, []));

        AssertRefused(Port(files, "ExampleView"), "portForm.targetExists");
    }

    [TestMethod]
    public void AnMdiForm_IsRefused()
    {
        var files = Files(("Shell.frm", Windows1252.GetBytes(MdiForm)));

        AssertRefused(Port(files, "Shell"), "portForm.rootNotForm");
    }

    [TestMethod]
    public void AFileWithNoFormInIt_IsRefused()
    {
        // a designer that is not terminated: refused for that, not for being no form.
        var files = Files(("Grid.frm", Windows1252.GetBytes("VERSION 5.00\r\nBegin VB.Form Grid\r\n   Caption = \"x\"\r\n")));

        AssertRefused(Port(files, "Grid"), "portForm.unreadable");
    }

    [TestMethod]
    public async Task AVisualBasic6FrxThatCannotBeReadInFull_IsKept_WithANotice()
    {
        var frm = UnattendedRunTests.Fixture("Intrinsics.frm");
        var files = Files(("Intrinsics.frm", frm), ("Intrinsics.frx", UnattendedRunTests.Fixture("Intrinsics.frx")[..20]));

        var port = Port(files, "Intrinsics");
        await ApplyAsync(files, port);

        Assert.IsFalse(port.IsRefused, "the port is not refused for it");
        Assert.IsTrue(files.File.Exists(PathOf("Intrinsics.frx")));
        Assert.IsTrue(port.Findings.Any(finding => finding.Code == "portForm.companionKept"));
        Assert.IsTrue(port.Findings.Any(finding => finding.Code == "portForm.missingRecord"), "and the read says which records");
    }

    [TestMethod]
    public async Task AUserFormWhoseFrxIsTruncated_IsPorted_AndItsFrxIsKept_WithANotice()
    {
        var files = Files(
            ("ExampleView.frm", UserForm), ("ExampleView.frx", UnattendedRunTests.Fixture("ExampleView.frx")[..30]));

        var port = Port(files, "ExampleView");
        await ApplyAsync(files, port);

        Assert.IsFalse(port.IsRefused);
        Assert.IsTrue(files.File.Exists(PathOf("ExampleView.frx")));
        Assert.IsTrue(files.File.Exists(PathOf("ExampleView.xaml")));
        Assert.IsTrue(port.Findings.Any(finding => finding.Code == "portForm.companionKept"));
    }

    // the text of the form's caption is a record of the .frx, which the port reads, and so is a property RDForms does not have, which it does not: the
    // .xaml only cites that one.
    private static byte[] BoardWith(string control, string property) => Windows1252.GetBytes(
        "VERSION 5.00\r\nBegin VB.Form Board\r\n   Caption         =   \"Board.frx\":0000\r\n" +
        $"   Begin {control}\r\n      {property}\r\n   End\r\nEnd\r\n" +
        "Attribute VB_Name = \"Board\"\r\nOption Explicit\r\n");

    // "Board" at 0, after its 1-byte length; "Notes" at 6, after its 4-byte length.
    private static readonly byte[] BoardFrx = [5, .. "Board"u8, 5, 0, 0, 0, .. "Notes"u8];

    private static async Task AssertKeepsTheFrxAsync(MockFileSystem files, byte[] frx, string control)
    {
        var port = Port(files, "Board");
        await ApplyAsync(files, port);

        Assert.IsFalse(port.IsRefused, port.Refusal?.Message);
        Assert.IsTrue(files.File.Exists(PathOf("Board.xaml")), "the form is ported");
        Assert.IsTrue(files.File.Exists(PathOf("Board.frx")), "the .frx still holds what the port did not carry over");
        CollectionAssert.AreEqual(frx, files.File.ReadAllBytes(PathOf("Board.frx")));
        var kept = port.Findings.Single(finding => finding.Code == "portForm.companionKept");
        StringAssert.Contains(kept.Message, control);
        StringAssert.Contains(kept.Message, "Board.frx");
    }

    // one in a Frame, one on the form and a UserControl of the project, for which the port's read has no class.
    [TestMethod]
    public void AVisualBasic6FormWithControlsRDFormsCannotShow_IsRefused_NamingEach()
    {
        var files = Files(("Board.frm", Windows1252.GetBytes(
            "VERSION 5.00\r\nBegin VB.Form Board\r\n" +
            "   Begin VB.Frame Frame1\r\n      Begin MSChart20Lib.MSChart Chart1\r\n         OleObjectBlob   =   \"Board.frx\":0006\r\n      End\r\n   End\r\n" +
            "   Begin RichTextLib.RichTextBox Notes1\r\n      TextRTF         =   $\"Board.frx\":0006\r\n   End\r\n" +
            "   Begin Project1.Gauge Gauge1\r\n   End\r\nEnd\r\n" +
            "Attribute VB_Name = \"Board\"\r\nOption Explicit\r\n")), ("Board.frx", BoardFrx));

        var port = Port(files, "Board");

        AssertRefused(port, "portForm.controlsNotShown");
        StringAssert.Contains(port.Refusal!.Message, "Board.frm");
        foreach (var control in new[] { "Chart1 (MSChart20Lib.MSChart)", "Notes1 (RichTextLib.RichTextBox)", "Gauge1 (Project1.Gauge)" })
        {
            StringAssert.Contains(port.Refusal.Message, control);
        }
    }

    // a UserForm's .frx names an ActiveX control's class by its id alone.
    [TestMethod]
    public void AUserFormWithAControlRDFormsCannotShow_IsRefused_NamingIt()
    {
        var frx = UserFormCompanion.OfAnActiveXControl("Chart1", new Guid("0F5A3B52-6E1D-4C8E-9C55-2B7D31A0E4F7"), [1, 2, 3, 4]);

        var port = Port(Files(("Board.frm", BoardUserForm), ("Board.frx", frx)), "Board");

        AssertRefused(port, "portForm.controlsNotShown");
        StringAssert.Contains(port.Refusal!.Message, "Chart1 ({0F5A3B52-6E1D-4C8E-9C55-2B7D31A0E4F7})");
    }

    // RDForms' fixture: a control of each Microsoft Forms class, some in Frames, one inside the other, and on the pages of a MultiPage.
    [TestMethod]
    public async Task AUserFormWithEveryMicrosoftFormsControl_IsPorted_WithEachOne()
    {
        var files = Files(("Board.frm", BoardUserForm), ("Board.frx", UserFormCompanion.OfStorage(UnattendedRunTests.Fixture("AllControls.storage"))));

        var port = Port(files, "Board");
        Assert.IsFalse(port.IsRefused, port.Refusal?.Message);
        await ApplyAsync(files, port);

        CollectionAssert.IsSubsetOf(new[]
        {
            "Caption1", "Entry", "Choices", "Items", "Toggle1", "Option1", "Switch", "Outer", "OuterEntry", "Inner", "InnerCheck", "Go", "Tabs", "Pages",
            "Page1", "FirstPageEntry", "Page2", "SecondPageGo", "Scroller", "Spinner", "Picture1",
        }, Names(FormXaml.Read(files.File.ReadAllText(PathOf("Board.xaml")))));
    }

    // the port rounds what it writes to whole pixels; the reader keeps the fraction, which a form that is not ported is drawn with.
    [TestMethod]
    public async Task APortedForm_IsWrittenInWholePixels()
    {
        const string sized = "VERSION 5.00\r\nBegin VB.Form Sized\r\n   ClientHeight    =   3100\r\n   ClientWidth     =   4690\r\n" +
            "   Begin VB.Frame Frame1\r\n      Begin VB.CommandButton Command1\r\n         Height          =   375\r\n" +
            "         Left            =   100\r\n         Top             =   200\r\n         Width           =   1210\r\n" +
            "      End\r\n   End\r\nEnd\r\nAttribute VB_Name = \"Sized\"\r\n";
        var files = Files(("Sized.frm", Windows1252.GetBytes(sized)));

        await ApplyAsync(files, Port(files, "Sized"));

        var read = FormXaml.Read(files.File.ReadAllText(PathOf("Sized.xaml"))).Form!;
        var button = read.Components.Single(component => component.Name == "Command1");
        CollectionAssert.AreEqual(new[] { 313d, 207d }, new[] { read.Root.Get(P.Width), read.Root.Get(P.Height) });
        CollectionAssert.AreEqual(new[] { 7d, 13d, 81d, 25d },
            new[] { button.Get(P.Left), button.Get(P.Top), button.Get(P.Width), button.Get(P.Height) });
    }

    [TestMethod]
    public async Task APortedUserForm_IsWrittenInWholePixels()
    {
        var frx = UserFormCompanion.OfStorage(UnattendedRunTests.Fixture("AllControls.storage"));
        var files = Files(("Board.frm", BoardUserForm), ("Board.frx", frx));
        static IEnumerable<double> LengthsOf(FormDefinition form) => form.Components.SelectMany(component =>
            new[] { P.Left, P.Top, P.Width, P.Height }.Where(component.IsSet).Select(component.Get));
        Assert.IsTrue(LengthsOf(MSFormsFormReader.Read(Windows1252.GetString(BoardUserForm), frx).Form!).Any(length => !double.IsInteger(length)),
            "the fixture has a length between two pixels");

        await ApplyAsync(files, Port(files, "Board"));

        var written = LengthsOf(FormXaml.Read(files.File.ReadAllText(PathOf("Board.xaml"))).Form!).ToList();
        Assert.IsGreaterThan(20, written.Count);
        Assert.IsTrue(written.All(double.IsInteger), string.Join(", ", written.Where(length => !double.IsInteger(length))));
    }

    [TestMethod]
    [DataRow("LinkMode        =   1", DisplayName = "a property the class does not have")]
    [DataRow("BorderStyle     =   3", DisplayName = "a value the class does not have")]
    public void AFormWithOnlyAPropertyRDFormsDoesNotHave_IsPorted(string property)
    {
        var port = Port(Files(("Board.frm", BoardWith("VB.TextBox Text1", property)), ("Board.frx", BoardFrx)), "Board");

        Assert.IsFalse(port.IsRefused, port.Refusal?.Message);
    }

    [TestMethod]
    [DataRow("Palette         =   \"Board.frx\":0006", DisplayName = "a property the class does not have")]
    [DataRow("BeginProperty Extra\r\n         Picture         =   \"Board.frx\":0006\r\n      EndProperty", DisplayName = "a bag the class does not have")]
    public Task AFrxThatHoldsDataThePortDropsOfAControlItKnows_IsKept(string properties)
        => AssertKeepsTheFrxAsync(Files(("Board.frm", BoardWith("VB.Label Notes1", properties)), ("Board.frx", BoardFrx)), BoardFrx, "Notes1");

    // the port has the bytes of one file, and reads the citation of the other from them.
    [TestMethod]
    public Task AFrxOfAFormThatCitesAnotherFileToo_IsKept()
        => AssertKeepsTheFrxAsync(Files(("Board.frm", BoardWith("VB.Label Notes1", "Caption         =   $\"Other.frx\":0006")), ("Board.frx", BoardFrx)),
            BoardFrx, "Board");

    [TestMethod]
    [DataRow("VB.Label Notes1", "Caption         =   $\"Board.frx\":0006")]
    [DataRow("VB.Label Notes1", "Caption         =   $\"Board.frx\":0006\r\n      Index           =   0\r\n   End\r\n   Begin VB.Label Notes1\r\n" +
        "      Caption         =   \"Board.frx\":0000\r\n      Index           =   1", DisplayName = "a control array")]
    public async Task AFrxWhoseDataIsAllCarriedOver_IsDeleted(string control, string property)
    {
        var files = Files(("Board.frm", BoardWith(control, property)), ("Board.frx", BoardFrx));

        var port = Port(files, "Board");
        await ApplyAsync(files, port);

        CollectionAssert.AreEquivalent(new[] { "Board.rdform", "Board.xaml" }, files.AllFiles.Select(Path.GetFileName).ToArray());
        Assert.IsFalse(port.Findings.Any(finding => finding.Code == "portForm.companionKept"));
    }

    // Options is a copy of Board, made by hand, and cites its .frx.
    [TestMethod]
    [DataRow("Board", "Options")]
    [DataRow("Options", "Options.frm")]
    public async Task AFrxTwoFormsCite_IsKept_WhicheverIsPorted(string ported, string named)
    {
        var board = BoardWith("VB.Label Notes1", "Caption         =   $\"Board.frx\":0006");
        var options = Windows1252.GetBytes(Windows1252.GetString(board).Replace("VB.Form Board", "VB.Form Options", StringComparison.Ordinal)
            .Replace("VB_Name = \"Board\"", "VB_Name = \"Options\"", StringComparison.Ordinal));
        // the helper hands a form the bytes of the .frx of its own name
        var files = Files(("Board.frm", board), ("Options.frm", options), ("Board.frx", BoardFrx), ("Options.frx", BoardFrx));

        var port = Port(files, ported);
        await ApplyAsync(files, port);

        Assert.IsTrue(files.File.Exists(PathOf(ported + ".xaml")), "the form is ported");
        Assert.IsTrue(files.File.Exists(PathOf("Board.frx")), "the other form still needs it");
        StringAssert.Contains(port.Findings.Single(finding => finding.Code == "portForm.companionKept").Message, named);
    }

    private static readonly byte[] BoardUserForm = Windows1252.GetBytes(
        "VERSION 5.00\r\nBegin {C62A69F0-16DC-11CE-9E98-00AA00574A4F} Board\r\n   Caption         =   \"Board\"\r\n" +
        "   OleObjectBlob   =   \"Board.frx\":0000\r\nEnd\r\nAttribute VB_Name = \"Board\"\r\nOption Explicit\r\n");

    // an RDForms CheckBox shows no picture, so the port writes only what it was: its format and its length.
    [TestMethod]
    public Task AUserFormsFrxThatHoldsAPictureThePortDrops_IsKept()
    {
        var frx = UserFormCompanion.OfACheckBox("Check1", [(byte)'B', (byte)'M', 1, 2]);

        return AssertKeepsTheFrxAsync(Files(("Board.frm", BoardUserForm), ("Board.frx", frx)), frx, "Check1");
    }

    // RDForms has no ColumnWidths, and the port writes only how many there were.
    [TestMethod]
    public Task AUserFormsFrxThatHoldsColumnWidths_IsKept()
    {
        var frx = UserFormCompanion.OfAListBox("Boats", 2117, 4233);

        return AssertKeepsTheFrxAsync(Files(("Board.frm", BoardUserForm), ("Board.frx", frx)), frx, "Boats");
    }

    [TestMethod]
    public async Task AUserFormWhoseFrxIsMissing_IsPorted_WithAFindingAndNothingToDelete()
    {
        var files = Files(("ExampleView.frm", UserForm));

        var port = Port(files, "ExampleView");
        await ApplyAsync(files, port);

        Assert.IsFalse(port.IsRefused);
        Assert.IsTrue(files.File.Exists(PathOf("ExampleView.xaml")));
        var warning = Assert.ContainsSingle(port.Findings);
        Assert.AreEqual("portForm.missingCompanion", warning.Code);
        Assert.AreEqual(WithoutControls("MissingCompanion"), warning.Message);
        foreach (var file in new[] { "ExampleView.frx", "ExampleView.frm", "ExampleView.rdform", "ExampleView.xaml" })
        {
            StringAssert.Contains(warning.Message, file);
        }

        Assert.IsFalse(port.Edit.DocumentChanges!.Any(change => change.IsDeleteFile));
    }

    // what the port says of ExampleView when no control of it came over.
    private static string WithoutControls(string why)
        => FormPorter.Format(why, "ExampleView.frx", "ExampleView.frm", "ExampleView.rdform", "ExampleView.xaml");

    [TestMethod]
    [DataRow(0, "portForm.missingCompanion", DisplayName = "empty")]
    [DataRow(100, "portForm.missingCompanion", DisplayName = "cut short")]
    [DataRow(-1, "portForm.unreadableDesignerData", DisplayName = "not a compound file")]
    public async Task AUserFormWhoseFrxCannotBeRead_IsPorted_SaysSo_AndKeepsTheFrx(int length, string code)
    {
        var frx = UnattendedRunTests.Fixture("ExampleView.frx");
        // a negative length keeps the header that says where the data is, and clears the data.
        byte[] damaged = length >= 0 ? frx[..length] : [.. frx[..24], .. new byte[frx.Length - 24]];
        var files = Files(("ExampleView.frm", UserForm), ("ExampleView.frx", damaged));

        var port = Port(files, "ExampleView");
        await ApplyAsync(files, port);

        Assert.IsFalse(port.IsRefused, port.Refusal?.Message);
        // a damaged file that was opened keeps what the reader says of it, which has why.
        var expected = code == "portForm.unreadableDesignerData"
            ? FormPorter.Format("UnreadableDesignerData", "ExampleView.frx", "ExampleView.frm", "ExampleView.rdform", "ExampleView.xaml",
                MSFormsFormReader.Read(Windows1252.GetString(UserForm), damaged).Diagnostics
                    .Single(each => each.Kind == MSFormsImportDiagnosticKind.UnreadableDesignerData).Message)
            : WithoutControls("UnreadableCompanion");
        Assert.AreEqual(expected, port.Findings.Single(finding => finding.Code == code).Message);
        CollectionAssert.AreEqual(damaged, files.File.ReadAllBytes(PathOf("ExampleView.frx")));
    }

    // a locked .frx, or one that links to another machine: the request holds why it was not read, and the file is not asked for.
    [TestMethod]
    public void AUserFormWhoseFrxWasNotRead_SaysItCannotBeRead()
    {
        var files = Files(("ExampleView.frm", UserForm), ("ExampleView.frx", UnattendedRunTests.Fixture("ExampleView.frx")));
        var (composition, modules) = FormPortCodeTests.Compose(("ExampleView.frm", Windows1252.GetString(UserForm)));

        var request = Request(files, "ExampleView") with { Companion = null, CompanionProblem = new IOException("locked") };

        var port = FormPorter.Port(request, composition, modules);

        Assert.AreEqual(WithoutControls("UnreadableCompanion"), Assert.ContainsSingle(port.Findings).Message);
        Assert.IsFalse(port.Edit.DocumentChanges!.Any(change => change.IsDeleteFile));
    }

    // the advice about controls is a UserForm's: a VB6 form has its controls in its text.
    [TestMethod]
    public void AVisualBasic6FormWhoseFrxIsMissing_KeepsWhatItsReaderSays()
    {
        var frm = BoardWith("VB.Label Notes1", "Caption         =   $\"Board.frx\":0006");
        // the form's Caption cites the file too: the reader says one thing of each property.
        var said = VB6FormReader.Read(Windows1252.GetString(frm), null).Diagnostics
            .Where(each => each.Kind == VB6ImportDiagnosticKind.MissingCompanion).Select(each => each.Message).ToArray();
        Assert.IsNotEmpty(said);

        var port = Port(Files(("Board.frm", frm)), "Board");

        var warnings = port.Findings.Where(finding => finding.Code == "portForm.missingCompanion").ToArray();
        CollectionAssert.AreEqual(said, warnings.Select(warning => warning.Message).ToArray());
        Assert.IsTrue(warnings.All(warning => warning.Location!.Value.Range.Start.Line > 0), "the line that cites the file");
    }

    [TestMethod]
    public void AUserFormThatNamesNoFrx_SaysSo()
    {
        var text = Windows1252.GetString(UserForm);
        var unnamed = string.Join("\r\n", text.Split("\r\n").Where(line => !line.Contains("OleObjectBlob", StringComparison.Ordinal)));
        Assert.AreNotEqual(text, unnamed, "the fixture names its .frx");
        var files = Files(("ExampleView.frm", Windows1252.GetBytes(unnamed)));

        var port = Port(files, "ExampleView");

        var warning = Assert.ContainsSingle(port.Findings);
        Assert.AreEqual("portForm.missingCompanion", warning.Code);
        Assert.AreEqual(FormPorter.Format("NoCompanionNamed", string.Empty, "ExampleView.frm", "ExampleView.rdform", "ExampleView.xaml"), warning.Message);
    }

    [TestMethod]
    public async Task AUserFormPortedWithoutItsFrx_IsNotPortedAgain_WhileItsRdformIsThere()
    {
        var files = Files(("ExampleView.frm", UserForm));
        await ApplyAsync(files, Port(files, "ExampleView"));
        files.AddFile(PathOf("ExampleView.frm"), new MockFileData(UserForm));
        files.AddFile(PathOf("ExampleView.frx"), new MockFileData(UnattendedRunTests.Fixture("ExampleView.frx")));

        var port = Port(files, "ExampleView");

        AssertRefused(port, "portForm.targetExists");
        StringAssert.Contains(port.Refusal!.Message, "ExampleView.rdform");
    }

    // without the .frx the names of the controls are not known, and neither is whose event a procedure handles: what is said of the file stands for them. The
    // form's own handler is known, and moves.
    [TestMethod]
    public void AUserFormWhoseFrxIsMissing_WarnsOfNoHandlerOfAControl()
    {
        var files = Files(("ExampleView.frm", Windows1252.GetBytes(UnattendedRunTests.ExampleView(
            "Private Sub AmountBox_Exit(ByVal Cancel As MSForms.ReturnBoolean)\r\nEnd Sub\r\nPrivate Sub UserForm_Initialize()\r\nEnd Sub\r\n").Source)));

        var port = Port(files, "ExampleView");

        Assert.IsFalse(port.IsRefused, port.Refusal?.Message);
        CollectionAssert.AreEqual(new[] { "portForm.missingCompanion" }, port.Findings.Select(finding => finding.Code).ToArray());
    }

    [TestMethod]
    public void AFormThatCitesNoFrx_DeletesNone()
    {
        var files = Files(("Grid.frm", Windows1252.GetBytes(InvalidIndex)));

        var changes = Port(files, "Grid").Edit.DocumentChanges!.ToArray();

        Assert.HasCount(4, changes);
        Assert.IsFalse(changes.Any(change => change.IsDeleteFile));
    }

    [TestMethod]
    public void AFrxCitedByARootedName_IsNeverDeleted()
    {
        var text = "VERSION 5.00\r\nBegin VB.Form Grid\r\n   Caption         =   \"" + Path.Combine(Path.GetTempPath(), "elsewhere", "Grid.frx")
            + "\":0000\r\nEnd\r\nAttribute VB_Name = \"Grid\"\r\nOption Explicit\r\n";
        // the helper hands the bytes of the Grid.frx beside the .frm, against FormPortRequest's contract: defence in depth
        var files = Files(("Grid.frm", Windows1252.GetBytes(text)), ("Grid.frx", [3, (byte)'G', (byte)'r', (byte)'d']));

        var port = Port(files, "Grid");
        var changes = port.Edit.DocumentChanges!.ToArray();

        Assert.IsFalse(port.IsRefused);
        Assert.IsFalse(port.Findings.Any(finding => finding.Code == "portForm.missingRecord"), "the record reads, so nothing is lost");
        Assert.IsFalse(changes.Any(change => change.IsDeleteFile), "the file a rooted name points at is not the form's to delete");
    }

    [TestMethod]
    public void AFinding_IsANote_AtTheLineItIsAbout()
    {
        var files = Files(("Grid.frm", Windows1252.GetBytes(InvalidIndex)));

        var findings = Port(files, "Grid").Findings;
        var finding = findings.Single(each => each.Code == "portForm.invalidValue");

        Assert.IsTrue(findings.All(each => each.Kind == RefactorNoticeKind.Note), string.Join(", ", findings.Select(each => each.Code)));
        Assert.AreEqual(4, finding.Location!.Value.Range.Start.Line, "the Index line, 0-based");
        Assert.AreEqual(new Uri(PathOf("Grid.frm")), finding.Location!.Value.Uri);
    }

    // LinkMode is for DDE, which RDForms does not have. LinkTopic is not reported: VB6 writes one in every form.
    [TestMethod]
    public void APropertyRDFormsDoesNotHave_IsKeptAsText_AndReportedAtItsLine()
    {
        var files = Files(("Grid.frm", Windows1252.GetBytes(InvalidIndex.Replace("Begin VB.Form Grid\r\n",
            "Begin VB.Form Grid\r\n   LinkMode        =   1  'Source\r\n   LinkTopic       =   \"Form1\"\r\n", StringComparison.Ordinal))));

        var port = Port(files, "Grid");
        var finding = port.Findings.Single(each => each.Code == "portForm.unmodelledProperty");

        StringAssert.Contains(finding.Message, "LinkMode");
        Assert.AreEqual(2, finding.Location!.Value.Range.Start.Line, "the property's line, 0-based");
        Assert.AreEqual(new Uri(PathOf("Grid.frm")), finding.Location!.Value.Uri);
        Assert.IsTrue(port.Edit.DocumentChanges!.Where(change => change.IsTextDocumentEdit).SelectMany(change => change.TextDocumentEdit!.Edits)
            .Any(edit => edit.NewText.Contains("LinkMode", StringComparison.Ordinal)), "the .xaml keeps it");
    }

    [TestMethod]
    public void AFileThatKeepsMostOfItsText_HasNoHistoryNotice()
    {
        var frm = UserForm;
        var files = Files(("ExampleView.frm", frm), ("ExampleView.frx", UnattendedRunTests.Fixture("ExampleView.frx")));

        var port = Port(files, "ExampleView");

        var share = (double)FromLine(frm, "Attribute VB_Name").Length / frm.Length;
        Assert.IsGreaterThan(FormPorter.HistoryThreshold, share, "the fixture keeps most of its text");
        Assert.IsFalse(port.Notes.Any(note => note.Code == "portForm.historyWeak"));
    }

    [TestMethod]
    public void AFileThatKeepsLessThanTheThreshold_SaysSo_WithTheRecipe_AndRunsNoGit()
    {
        var frm = UnattendedRunTests.Fixture("Intrinsics.frm");
        var files = Files(("Intrinsics.frm", frm), ("Intrinsics.frx", UnattendedRunTests.Fixture("Intrinsics.frx")));

        var port = Port(files, "Intrinsics");

        Assert.IsLessThan(FormPorter.HistoryThreshold, (double)FromLine(frm, "Attribute VB_Name").Length / frm.Length, "the fixture keeps little of its text");
        var weak = port.Notes.Single(note => note.Code == "portForm.historyWeak");
        Assert.AreEqual(RefactorNoticeKind.Note, weak.Kind);
        StringAssert.Contains(weak.Message, "git add -A");
        StringAssert.Contains(weak.Message, "git follows a rename");
    }

    [TestMethod]
    public async Task AVB6FormsWindowState_IsCarriedOver()
    {
        var maximized = Windows1252.GetBytes("VERSION 5.00\r\nBegin VB.Form Board\r\n   WindowState     =   2  'Maximized\r\nEnd\r\n" +
            "Attribute VB_Name = \"Board\"\r\n");
        var files = Files(("Board.frm", maximized), ("ExampleView.frm", UserForm), ("ExampleView.frx", UnattendedRunTests.Fixture("ExampleView.frx")));

        await ApplyAsync(files, Port(files, "Board"));
        await ApplyAsync(files, Port(files, "ExampleView"));

        StringAssert.Contains(files.File.ReadAllText(PathOf("Board.xaml")), "WindowState=\"Maximized\"");
        Assert.DoesNotContain("WindowState", files.File.ReadAllText(PathOf("ExampleView.xaml")), "a UserForm has none");
    }

    // a map row's NeverRaisedWhen holds for the form's control the handler's name gives, whatever its case; for no control the form does not have, and
    // for no row whose event every control raises. Which controls it holds for is the Forms map's (EventSuppression.Holds).
    [TestMethod]
    public void ARowsSuppression_HoldsForTheFormsControlOfTheHandlersName()
    {
        var root = new RDCore.Forms.Model.ComponentInstance(RDCore.Forms.Model.ComponentClasses.Form, "Dialog");
        foreach (var (name, mode) in new[] { ("Simple", RDCore.Forms.Model.SelectionMode.Multiple), ("Extended", RDCore.Forms.Model.SelectionMode.Extended),
            ("Single", RDCore.Forms.Model.SelectionMode.Single) })
        {
            new RDCore.Forms.Model.ComponentInstance(RDCore.Forms.Model.ComponentClasses.ListBox, name)
                .Set(RDCore.Forms.Model.Properties.SelectionMode, mode).SetContainer(root);
        }

        new RDCore.Forms.Model.ComponentInstance(RDCore.Forms.Model.ComponentClasses.ComboBox, "Combo").SetContainer(root);

        var suppresses = FormPorter.SuppressionsOf(new RDCore.Forms.Model.FormDefinition(root));
        string[] names = ["simple", "EXTENDED", "Single", "Combo", "Missing"];

        CollectionAssert.AreEqual(new[] { "simple", "EXTENDED" }, names.Where(name => suppresses(name, RDCore.Forms.Porting.EventSuppression.MultiSelect)).ToArray());
        Assert.IsFalse(names.Any(name => suppresses(name, RDCore.Forms.Porting.EventSuppression.None)));
    }
}
