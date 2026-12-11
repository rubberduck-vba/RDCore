using System.IO.Abstractions.TestingHelpers;
using System.Text;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Forms.Porting;
using RDCore.Forms.Xaml;
using RDCore.SDK.Client;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Symbols;
using RDCore.Tests.Cli;

namespace RDCore.Tests.Symbols;

/// <summary>
/// The designer half of a form's port to RDForms: the edit that turns a <c>.frm</c> and its <c>.frx</c> into a <c>.rdform</c> and a <c>.xaml</c>, applied
/// to files; each reason the port is refused, with an empty edit; the companion that is kept when it cannot be read in full; and the share of the file
/// that the <c>.rdform</c> keeps.
/// </summary>
[TestClass]
public sealed class FormPorterTests
{
    private static readonly string Folder = Path.Combine(Path.GetTempPath(), "rdcore-form-porter");
    private static readonly Uri Root = new("file://rdcore-test");
    private static readonly Encoding Windows1252 = CodePagesEncodingProvider.Instance.GetEncoding(1252)!;

    private static string PathOf(string file) => Path.Combine(Folder, file);

    private static Uri ModuleOf(string name) => new UriBuilder(Root) { Fragment = name }.Uri;

    // a workspace whose only module is a form with the designer the .frm declares, as the platform reads it.
    private static WorkspaceComposition Composition(string name, string text, byte[]? companion)
    {
        var composed = WorkspaceSymbolResolver.ComposeWithScopes(Root, [], new IntrinsicSymbolResolver(), true);
        var designers = new Dictionary<string, FormDescriptor> { [ModuleOf(name).AbsoluteUri] = FormDesigner.Read(text, companion ?? [])! };
        return composed with { Designers = designers };
    }

    private static MockFileSystem Files(params (string Name, byte[] Bytes)[] files)
        => new(files.ToDictionary(file => PathOf(file.Name), file => new MockFileData(file.Bytes)));

    private static FormPortRequest Request(MockFileSystem files, string name, bool unsaved = false)
    {
        var text = Windows1252.GetString(files.File.ReadAllBytes(PathOf(name + ".frm")));
        return new FormPortRequest(ModuleOf(name), new Uri(PathOf(name + ".frm")), text, unsaved,
            uri => files.File.Exists(uri.LocalPath), uri => files.File.Exists(uri.LocalPath) ? files.File.ReadAllBytes(uri.LocalPath) : null);
    }

    // the port of the form on the files, in a workspace composed when its designer read as the fixture's, or as the text says (composed), whatever the files
    // hold now.
    private static FormPort Port(MockFileSystem files, string name, bool unsaved = false, string? composed = null)
    {
        var request = Request(files, name, unsaved);
        var frx = name is "ExampleView" or "Intrinsics" ? UnattendedRunTests.Fixture(name + ".frx") : null;
        return FormPorter.Port(request, Composition(name, composed ?? request.Text, frx));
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

    private const string UnmodelledControl =
        "VERSION 5.00\r\nBegin VB.Form Grid\r\n   Caption         =   \"Grid\"\r\n" +
        "   Begin Vendor.Chart Chart1\r\n      Height          =   100\r\n   End\r\nEnd\r\n" +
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
        var frm = UnattendedRunTests.Fixture("ExampleView.frm");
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

    [TestMethod]
    public void TheEdit_RenamesFirst_ThenDeletesTheDesigner_ThenCreatesTheXamlAndWritesIt_ThenDeletesTheFrx()
    {
        var files = Files(
            ("ExampleView.frm", UnattendedRunTests.Fixture("ExampleView.frm")), ("ExampleView.frx", UnattendedRunTests.Fixture("ExampleView.frx")));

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
    public void AModuleThatIsNoFormOfTheComposition_IsRefused()
    {
        var files = Files(("ExampleView.frm", UnattendedRunTests.Fixture("ExampleView.frm")));
        var request = Request(files, "ExampleView");

        // a module of the same name, with no designer in the composition.
        var port = FormPorter.Port(request, WorkspaceSymbolResolver.ComposeWithScopes(Root, [], new IntrinsicSymbolResolver(), true));

        AssertRefused(port, "portForm.notAForm");
    }

    [TestMethod]
    public void AFormWithUnsavedChanges_IsRefused()
    {
        var files = Files(("ExampleView.frm", UnattendedRunTests.Fixture("ExampleView.frm")));

        AssertRefused(Port(files, "ExampleView", unsaved: true), "portForm.unsaved");
    }

    [TestMethod]
    [DataRow("ExampleView.rdform")]
    [DataRow("ExampleView.xaml")]
    public void AFormWhoseTargetExists_IsRefused(string existing)
    {
        var files = Files(("ExampleView.frm", UnattendedRunTests.Fixture("ExampleView.frm")), (existing, []));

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
        // the workspace was composed from a form, and the file is now a designer that is not terminated.
        var files = Files(("Grid.frm", Windows1252.GetBytes("VERSION 5.00\r\nBegin VB.Form Grid\r\n   Caption = \"x\"\r\n")));

        AssertRefused(Port(files, "Grid", composed: UnmodelledControl), "portForm.unreadable");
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
        Assert.IsTrue(port.Findings.Any(finding => finding.Notice.Code == "portForm.companionKept"));
        Assert.IsTrue(port.Findings.Any(finding => finding.Notice.Code == "portForm.missingRecord"), "and the read says which records");
    }

    [TestMethod]
    public async Task AUserFormFrxThatCannotBeReadInFull_IsKept_WithANotice()
    {
        var frm = UnattendedRunTests.Fixture("ExampleView.frm");
        var files = Files(("ExampleView.frm", frm), ("ExampleView.frx", UnattendedRunTests.Fixture("ExampleView.frx")[..30]));

        var port = Port(files, "ExampleView");
        await ApplyAsync(files, port);

        Assert.IsFalse(port.IsRefused);
        Assert.IsTrue(files.File.Exists(PathOf("ExampleView.frx")));
        Assert.IsTrue(port.Findings.Any(finding => finding.Notice.Code == "portForm.companionKept"));
    }

    [TestMethod]
    public void AFormThatCitesNoFrx_DeletesNone()
    {
        var files = Files(("Grid.frm", Windows1252.GetBytes(UnmodelledControl)));

        var changes = Port(files, "Grid").Edit.DocumentChanges!.ToArray();

        Assert.HasCount(4, changes);
        Assert.IsFalse(changes.Any(change => change.IsDeleteFile));
    }

    [TestMethod]
    public void AFinding_IsANote_WithTheSeverityTheFormsLibraryGives_AtTheLineItIsAbout()
    {
        var files = Files(("Grid.frm", Windows1252.GetBytes(UnmodelledControl)));

        var findings = Port(files, "Grid").Findings;
        var finding = findings.Single(each => each.Notice.Code == "portForm.unmodelledClass");

        Assert.IsTrue(findings.All(each => each.Notice.Kind == RefactorNoticeKind.Note), string.Join(", ", findings.Select(each => each.Notice.Code)));
        Assert.AreEqual(PortDiagnosticSeverity.Information, finding.Severity);
        Assert.AreEqual(3, finding.Notice.Location!.Value.Range.Start.Line, "the Begin line, 0-based");
        Assert.AreEqual(new Uri(PathOf("Grid.frm")), finding.Notice.Location!.Value.Uri);
    }

    [TestMethod]
    public void TheRetainedShare_IsTheCodeHalfsShareOfTheFile()
    {
        var frm = UnattendedRunTests.Fixture("ExampleView.frm");
        var files = Files(("ExampleView.frm", frm));

        var port = Port(files, "ExampleView");

        Assert.AreEqual((double)FromLine(frm, "Attribute VB_Name").Length / frm.Length, port.Retained, 1e-9);
        Assert.IsFalse(port.Findings.Any(finding => finding.Notice.Code == "portForm.historyWeak"), "a file that keeps most of its text has no warning");
    }

    [TestMethod]
    public void AFileThatKeepsLessThanTheThreshold_SaysSo_WithTheRecipe_AndRunsNoGit()
    {
        var files = Files(("Intrinsics.frm", UnattendedRunTests.Fixture("Intrinsics.frm")), ("Intrinsics.frx", UnattendedRunTests.Fixture("Intrinsics.frx")));

        var port = Port(files, "Intrinsics");

        Assert.IsLessThan(FormPorter.HistoryThreshold, port.Retained);
        var weak = port.Findings.Single(finding => finding.Notice.Code == "portForm.historyWeak").Notice;
        Assert.AreEqual(RefactorNoticeKind.Note, weak.Kind);
        StringAssert.Contains(weak.Message, "git add -A");
        StringAssert.Contains(weak.Message, "git log --follow");
    }
}
