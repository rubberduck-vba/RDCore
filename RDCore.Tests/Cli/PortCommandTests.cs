using System.IO.Abstractions.TestingHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RDCore.CLI.App.Bench;
using RDCore.CLI.App.Commands;
using RDCore.CLI.ConsoleIO;
using RDCore.CLI.ConsoleIO.Model;
using RDCore.Runtime.Composer;
using RDCore.Runtime.Semantics;
using RDCore.SDK.Runtime;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Symbols;
using RDCore.Tests.Runtime.Libraries;
using RDCore.Tests.Workspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// <c>rdc port</c> ports the forms of a project on disk: each one whole, its files and its entry in the project files that list it, or not at all.
/// </summary>
[TestClass]
public sealed class PortCommandTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-cli-port");

    // the command loads the project again for each form, and the second load reads the first one's .rdform: `rdc` registers the reader at start.
    [ClassInitialize]
    public static void RegisterTheFormReader(TestContext _) => FormDesigner.Register(RDCore.Forms.Xaml.FormXamlDocumentReader.Instance);

    private static string Form(string name, string statement = "Caption = \"x\"") => string.Join("\r\n",
    [
        "VERSION 5.00",
        $"Begin VB.Form {name} ",
        $"   Caption         =   \"{name}\"",
        "   Begin VB.CommandButton cmdOK ",
        "      Caption         =   \"OK\"",
        "   End",
        "End",
        $"Attribute VB_Name = \"{name}\"",
        "Attribute VB_PredeclaredId = True",
        "Private Sub cmdOK_Click()",
        $"    {statement}",
        "End Sub",
        string.Empty,
    ]);

    private static string Project(string modules, string otherFiles = "") => $$"""
        { "Version": "1.3", "ProjectInfo": { "Name": "Boats", "Modules": [ {{modules}} ], "References": [ "VB" ], "OtherFiles": [ {{otherFiles}} ] } }
        """;

    private static MockFileSystem Files(params (string Path, string Text)[] files) => AddTo(new MockFileSystem(), files);

    private static T AddTo<T>(T fileSystem, params (string Path, string Text)[] files) where T : MockFileSystem
    {
        foreach (var (path, text) in files)
        {
            fileSystem.AddFile(Path.Combine(Root, path), new MockFileData(text));
        }

        return fileSystem;
    }

    private static async Task<(int ExitCode, string[] Errors)> PortAsync(
        MockFileSystem fileSystem, string path, IProjectFileWriter? projectWriter = null, string? unit = null)
    {
        var (exitCode, written) = await WrittenByPortAsync(fileSystem, path, projectWriter, unit: unit);
        return (exitCode, Of(written, MessageKind.Error));
    }

    private static string[] Of(IEnumerable<(MessageKind Kind, string Text)> written, MessageKind kind)
        => [.. written.Where(message => message.Kind == kind).Select(message => message.Text)];

    private static async Task<(int ExitCode, (MessageKind Kind, string Text)[] Written)> WrittenByPortAsync(
        MockFileSystem fileSystem, string path, IProjectFileWriter? projectWriter = null, RuntimeEnvironmentProfile? environment = null, string? unit = null)
    {
        var written = new List<(MessageKind, string)>();
        var writer = Substitute.For<IConsoleMessageWriter>();
        writer.When(each => each.WriteMessage(Arg.Any<ConsoleMessageBuilder>())).Do(call =>
        {
            var message = call.Arg<ConsoleMessageBuilder>();
            written.Add((message.Kind, string.Concat(message.Parts.OfType<ConsoleMessageBodyPart>().Select(part => part.Body))));
        });
        var runner = new BenchRunner(environment ?? RuntimeEnvironmentProfile.Default, fileSystem, Substitute.For<IErrorDetailsRecorder>(),
            NullLoggerFactory.Instance, ShippedLibrariesTests.Platform);
        var sut = new PortCommand(writer, fileSystem, TestProjectFileLoader.Of(fileSystem), projectWriter ?? new ProjectFileWriter(fileSystem), runner);
        string[] chosen = unit is null ? [] : ["--unit", unit];
        return (await sut.ExecuteAsync([Path.Combine(Root, path), .. chosen], CancellationToken.None), [.. written]);
    }

    // how the command says where a warning is: the file, and the line of it that has the text.
    private static string At(MockFileSystem fileSystem, string file, string text)
        => FormPorter.Format("AtLine", Path.GetFileName(file),
            $"{Array.FindIndex(fileSystem.File.ReadAllLines(Path.Combine(Root, file)), line => line.Contains(text, StringComparison.Ordinal)) + 1}", string.Empty);

    // what the port says of ExampleView's designer: the border of its Frame, which RDForms has no property for.
    private const int ExampleViewWarnings = 1;

    private static string Done(int ported, int forms, int warnings) => string.Format(CLI.Resources.Port_Done, ported, forms, warnings);

    private static string[] FilesOf(MockFileSystem fileSystem)
        => [.. fileSystem.AllFiles.Select(file => Path.GetRelativePath(Root, file).Replace('\\', '/')).Order(StringComparer.Ordinal)];

    private static async Task<string[]> ModulesAsync(MockFileSystem fileSystem, string folder = "")
        => [.. (await TestProjectFileLoader.Of(fileSystem).LoadAsync(Path.Combine(Root, folder))).ProjectInfo.Modules.Select(module => module.RelativeUri)];

    [TestMethod]
    public async Task AForm_InAFolderOfAProject_IsPorted_AndTheProjectListsItWhereItWas()
    {
        var fileSystem = Files((".rdproj", Project("\"Forms/Intrinsics.frm\", \"Main.bas\"", "\"Forms/Intrinsics.frx\", \"README.md\"")),
            ("Main.bas", "Attribute VB_Name = \"Main\"\r\n"));
        fileSystem.AddFile(Path.Combine(Root, "Forms/Intrinsics.frm"), new MockFileData(UnattendedRunTests.Fixture("Intrinsics.frm")));
        fileSystem.AddFile(Path.Combine(Root, "Forms/Intrinsics.frx"), new MockFileData(UnattendedRunTests.Fixture("Intrinsics.frx")));

        var (exitCode, errors) = await PortAsync(fileSystem, "Forms/Intrinsics.frm");

        Assert.AreEqual(0, exitCode, string.Join("; ", errors));
        CollectionAssert.AreEqual(new[] { ".rdproj", "Forms/Intrinsics.rdform", "Forms/Intrinsics.xaml", "Main.bas" }, FilesOf(fileSystem));
        CollectionAssert.AreEqual(new[] { "Forms/Intrinsics.rdform", "Main.bas" }, await ModulesAsync(fileSystem));
        var project = (await TestProjectFileLoader.Of(fileSystem).LoadAsync(Root)).ProjectInfo;
        CollectionAssert.AreEqual(new[] { "README.md" }, project.OtherFiles.Select(file => file.RelativeUri).ToArray());
        var loaded = await ProgramWorkspace.LoadAsync(fileSystem, TestProjectFileLoader.Of(fileSystem), Root);
        CollectionAssert.AreEqual(new[] { "Intrinsics", "Main" }, loaded.Modules.Select(module => module.Name).ToArray());
    }

    [TestMethod]
    public async Task AFrxThatHoldsDataOfAPropertyRDFormsDoesNotHave_StaysOnDisk_AndTheCommandSaysSo()
    {
        var frm = Form("Board").Replace("\"Board\"\r\n   Begin", "\"Board.frx\":0000\r\n   Begin", StringComparison.Ordinal)
            .Replace("   End\r\nEnd\r\n", "   End\r\n   Begin VB.Label lblNotes \r\n      Palette         =   \"Board.frx\":0006\r\n   End\r\nEnd\r\n",
                StringComparison.Ordinal);
        byte[] frx = [5, .. "Board"u8, 1, 2, 3, 4];
        var fileSystem = Files((".rdproj", Project("\"Board.frm\"", "\"Board.frx\"")), ("Board.frm", frm));
        fileSystem.AddFile(Path.Combine(Root, "Board.frx"), new MockFileData(frx));

        var (exitCode, written) = await WrittenByPortAsync(fileSystem, "Board.frm");

        Assert.AreEqual(0, exitCode, string.Join("; ", written));
        CollectionAssert.AreEqual(new[] { ".rdproj", "Board.frx", "Board.rdform", "Board.xaml" }, FilesOf(fileSystem));
        CollectionAssert.AreEqual(frx, fileSystem.File.ReadAllBytes(Path.Combine(Root, "Board.frx")));
        var project = (await TestProjectFileLoader.Of(fileSystem).LoadAsync(Root)).ProjectInfo;
        CollectionAssert.AreEqual(new[] { "Board.frx" }, project.OtherFiles.Select(file => file.RelativeUri).ToArray(), "the project still lists it");
        Assert.IsTrue(
            written.Any(message => message.Text.Contains("Board.frx", StringComparison.Ordinal) && message.Text.Contains("lblNotes", StringComparison.Ordinal)),
            string.Join(" || ", written));
    }

    // the form compiles first: its code names a control of a container, both named with accents, one named with a symbol, and the control after them.
    [TestMethod]
    public async Task AFormAndItsControlsNamedWithAccents_Compile_AndArePorted_WithEachControl()
    {
        var frm = string.Join("\r\n",
        [
            "VERSION 5.00", "Begin VB.Form Étang ", "   Caption         =   \"Étang\"", "   Begin VB.Frame fraDonnées ", "      Caption         =   \"Données\"",
            "      Begin VB.CommandButton cmdÉtat ", "         Caption         =   \"État\"", "      End", "   End",
            "   Begin VB.Label lblN° ", "      Caption         =   \"No\"", "   End", "   Begin VB.Label lblNote ",
            "      Caption         =   \"Note\"", "   End", "End", "Attribute VB_Name = \"Étang\"", "Attribute VB_PredeclaredId = True", "Option Explicit",
            "Private Sub cmdÉtat_Click()", "    CMDéTAT.Caption = \"y\"", "    lblN°.Caption = \"12\"", "    lblNote.Caption = fraDonnées.Caption", "End Sub", string.Empty,
        ]);
        var fileSystem = Files((".rdproj", Project("\"Étang.frm\"")), ("Étang.frm", frm));
        var runner = new BenchRunner(RuntimeEnvironmentProfile.Default, fileSystem, Substitute.For<IErrorDetailsRecorder>(), NullLoggerFactory.Instance,
            ShippedLibrariesTests.Platform);

        var (_, problems) = await runner.CompileAsync(await ProgramWorkspace.LoadAsync(fileSystem, TestProjectFileLoader.Of(fileSystem), Root));
        var (exitCode, errors) = await PortAsync(fileSystem, "Étang.frm");

        Assert.IsEmpty(problems, string.Join("; ", problems));
        Assert.AreEqual(0, exitCode, string.Join("; ", errors));
        CollectionAssert.AreEqual(new[] { ".rdproj", "Étang.rdform", "Étang.xaml" }, FilesOf(fileSystem));
        var ported = FormDesigner.Read(Path.Combine(Root, "Étang.rdform"), fileSystem.File.ReadAllText(Path.Combine(Root, "Étang.rdform")),
            fileSystem.File.ReadAllBytes(Path.Combine(Root, "Étang.xaml")))!;
        CollectionAssert.AreEquivalent(new[] { "fraDonnées", "cmdÉtat", "lblN°", "lblNote" }, ported.AllControls().Select(control => control.Name).ToArray());
    }

    // the .frx holds the items of a list: how many there are, a word that is not read, then each item after its 2-byte length.
    [TestMethod]
    public async Task TheTextsOfAFrx_AreReadInTheEnvironmentsCodePage()
    {
        var frm = Form("Board").Replace("   End\r\nEnd\r\n",
            "   End\r\n   Begin VB.ListBox lstBoats \r\n      List            =   \"Board.frx\":0000\r\n   End\r\nEnd\r\n", StringComparison.Ordinal);
        var item = CodePageEncoding.Of(1251).GetBytes("Привет");
        var fileSystem = Files((".rdproj", Project("\"Board.frm\"")), ("Board.frm", frm));
        byte[] frx = [1, 0, 0, 0, (byte)item.Length, 0, .. item];
        fileSystem.AddFile(Path.Combine(Root, "Board.frx"), new MockFileData(frx));

        var (exitCode, written) = await WrittenByPortAsync(fileSystem, "Board.frm", environment: RuntimeEnvironmentProfile.Default with { AnsiCodePage = 1251 });

        Assert.AreEqual(0, exitCode, string.Join("; ", written));
        StringAssert.Contains(fileSystem.File.ReadAllText(Path.Combine(Root, "Board.xaml")), "Привет");
    }

    [TestMethod]
    public async Task AFoldersForms_ArePorted_ExceptTheOneThatIsRefused_AndThoseOutsideIt()
    {
        var fileSystem = Files((".rdproj", Project("\"Forms/Board.frm\", \"Forms/Moved.frm\", \"Forms/Options.frm\", \"Outside.frm\"")),
            ("Forms/Board.frm", Form("Board")), ("Forms/Moved.frm", Form("Moved")), ("Forms/Moved.xaml", "theirs"), ("Forms/Options.frm", Form("Options")),
            ("Outside.frm", Form("Outside")));

        var (exitCode, written) = await WrittenByPortAsync(fileSystem, "Forms");

        Assert.AreEqual(1, exitCode);
        var errors = Of(written, MessageKind.Error);
        Assert.HasCount(1, errors, string.Join(" || ", errors));
        StringAssert.Contains(errors[0], "Moved.xaml");
        Assert.AreEqual(Done(ported: 2, forms: 3, warnings: 0), written[^1].Text);
        CollectionAssert.AreEqual(new[] { "Forms/Board.rdform", "Forms/Moved.frm", "Forms/Options.rdform", "Outside.frm" }, await ModulesAsync(fileSystem));
        CollectionAssert.AreEqual(
            new[] { ".rdproj", "Forms/Board.rdform", "Forms/Board.xaml", "Forms/Moved.frm", "Forms/Moved.xaml", "Forms/Options.rdform", "Forms/Options.xaml",
                "Outside.frm" },
            FilesOf(fileSystem));
    }

    [TestMethod]
    public async Task AFormWithAControlRDFormsCannotShow_StaysAsItIs_AndTheFoldersOthersArePorted()
    {
        var charted = Form("Board").Replace("\"Board\"\r\n   Begin", "\"Board.frx\":0000\r\n   Begin", StringComparison.Ordinal)
            .Replace("   End\r\nEnd\r\n", "   End\r\n   Begin MSChart20Lib.MSChart Chart1 \r\n      Height          =   1335\r\n   End\r\nEnd\r\n", StringComparison.Ordinal);
        byte[] frx = [5, .. "Board"u8];
        var fileSystem = Files((".rdproj", Project("\"Board.frm\", \"Options.frm\"")), ("Board.frm", charted), ("Options.frm", Form("Options")));
        fileSystem.AddFile(Path.Combine(Root, "Board.frx"), new MockFileData(frx));
        var before = fileSystem.File.ReadAllBytes(Path.Combine(Root, "Board.frm"));

        var (exitCode, errors) = await PortAsync(fileSystem, string.Empty);

        Assert.AreEqual(1, exitCode);
        StringAssert.Contains(Assert.ContainsSingle(errors), "Chart1 (MSChart20Lib.MSChart)");
        CollectionAssert.AreEqual(before, fileSystem.File.ReadAllBytes(Path.Combine(Root, "Board.frm")));
        CollectionAssert.AreEqual(frx, fileSystem.File.ReadAllBytes(Path.Combine(Root, "Board.frx")));
        CollectionAssert.AreEqual(new[] { ".rdproj", "Board.frm", "Board.frx", "Options.rdform", "Options.xaml" }, FilesOf(fileSystem));
        CollectionAssert.AreEqual(new[] { "Board.frm", "Options.rdform" }, await ModulesAsync(fileSystem));
    }

    private const string Placing = "Public Sub Place(ByVal ctl As Object)\r\n    ctl.Left = 5\r\nEnd Sub\r\n";

    // the port of each form reads the code of the others, and of the modules: a line that both leave has one warning, on its line once both are ported.
    [TestMethod]
    public async Task TheWarningsOfARun_AreWrittenOnce_WithTheLinesOfThePortedFiles_AndCounted()
    {
        var fileSystem = Files((".rdproj", Project("\"Board.frm\", \"Options.frm\", \"Main.bas\"")), ("Board.frm", Form("Board")),
            ("Options.frm", Form("Options") + Placing), ("Main.bas", "Attribute VB_Name = \"Main\"\r\n" + Placing));

        var (exitCode, written) = await WrittenByPortAsync(fileSystem, string.Empty);

        Assert.AreEqual(0, exitCode, string.Join("; ", Of(written, MessageKind.Error)));
        var warnings = Of(written, MessageKind.Warning);
        Assert.HasCount(2, warnings, string.Join(" || ", warnings));
        Assert.ContainsSingle(warning => warning.StartsWith(At(fileSystem, "Options.rdform", "ctl.Left = 5"), StringComparison.Ordinal), warnings);
        Assert.ContainsSingle(warning => warning.StartsWith(At(fileSystem, "Main.bas", "ctl.Left = 5"), StringComparison.Ordinal), warnings);
        Assert.AreEqual((MessageKind.Information, Done(ported: 2, forms: 2, warnings: 2)), written[^1]);
    }

    // two UserForms and a module that takes the controls of either: while one is left, a class of MSForms means MSForms' in the code that is not ported, a name
    // alone too, which the reference to RDForms would give another meaning. The ported form's own file has RDForms' names at once, and the port of the last form
    // makes the others RDForms'.
    [TestMethod]
    public async Task AClassOfMSForms_ChangesMeaning_WhenTheLastUserFormIsPorted()
    {
        const string declared = "Public Sub Place(ByVal c As Control, ByVal t As MSForms.TextBox)";
        var frm = UnattendedRunTests.ExampleView("Public Sub Bare()\r\n    Dim c As Control\r\n    Set c = TextBox1\r\nEnd Sub\r\n").Source;
        var fileSystem = Files((".rdproj", Project("\"ExampleView.frm\", \"Second.frm\", \"Main.bas\"").Replace("\"VB\"", "\"MSForms\"")),
            ("ExampleView.frm", frm), ("Second.frm", frm.Replace("ExampleView", "Second", StringComparison.Ordinal)),
            ("Main.bas", $"Attribute VB_Name = \"Main\"\r\n{declared}\r\n    t.Left = 6\r\nEnd Sub\r\n"));
        fileSystem.AddFile(Path.Combine(Root, "ExampleView.frx"), new MockFileData(UnattendedRunTests.Fixture("ExampleView.frx")));
        fileSystem.AddFile(Path.Combine(Root, "Second.frx"), new MockFileData(UnattendedRunTests.Fixture("ExampleView.frx")));
        string Text(string file) => fileSystem.File.ReadAllText(Path.Combine(Root, file));

        var (_, first) = await WrittenByPortAsync(fileSystem, "ExampleView.frm");

        StringAssert.Contains(Text("ExampleView.rdform"), "Dim c As RDForms.Control\r\n");
        StringAssert.Contains(Text("Second.frm"), "Dim c As MSForms.Control\r\n");
        StringAssert.Contains(Text("Main.bas"), declared.Replace("As Control", "As MSForms.Control") + "\r\n    t.Left = 6\r\n");
        Assert.AreEqual(Done(ported: 1, forms: 1, warnings: 3 + ExampleViewWarnings), first[^1].Text, string.Join(" || ", first));
        StringAssert.Contains(Text(".rdproj"), "MSForms", "a UserForm is left");

        var (_, last) = await WrittenByPortAsync(fileSystem, "Second.frm");

        StringAssert.Contains(Text("Second.rdform"), "Dim c As RDForms.Control\r\n");
        Assert.DoesNotContain("MSForms", Text(".rdproj"), "the project has no use of the library any more");
        StringAssert.Contains(Text("Main.bas"), "Public Sub Place(ByVal c As RDForms.Control, ByVal t As RDForms.TextBox)\r\n    t.Left = 8\r\n");
        Assert.AreEqual(Done(ported: 1, forms: 1, warnings: ExampleViewWarnings), last[^1].Text, string.Join(" || ", last));
    }

    // a class named alone in a UserForm's own module is RDForms' once the form is ported: what is declared as one is written again with it, whichever of the
    // forms is ported first.
    [TestMethod]
    [DataRow("ExampleView.frm", "Second.frm")]
    [DataRow("Second.frm", "ExampleView.frm")]
    [DataRow("", null, DisplayName = "in one run")]
    public async Task WhatAUserFormDeclares_IsWrittenAgain_InWhicheverOrderTheFormsArePorted(string first, string? last)
    {
        var frm = UnattendedRunTests.ExampleView("Public Sub Q(ByVal t As TextBox, z As Control)\r\n    t.Left = 6: z.Left = 6\r\nEnd Sub\r\n"
            + "Public Function Made(ByVal l As ListBox, ByVal q As MSForms.TextBox) As TextBox\r\n    Made.Left = 6: q.Left = 6\r\n    Debug.Print l\r\nEnd Function\r\n").Source;
        var fileSystem = Files((".rdproj", Project("\"ExampleView.frm\", \"Second.frm\"").Replace("\"VB\"", "\"MSForms\"")),
            ("ExampleView.frm", frm), ("Second.frm", frm.Replace("ExampleView", "Second", StringComparison.Ordinal)));
        fileSystem.AddFile(Path.Combine(Root, "ExampleView.frx"), new MockFileData(UnattendedRunTests.Fixture("ExampleView.frx")));
        fileSystem.AddFile(Path.Combine(Root, "Second.frx"), new MockFileData(UnattendedRunTests.Fixture("ExampleView.frx")));

        await WrittenByPortAsync(fileSystem, first);
        if (last is not null)
        {
            await WrittenByPortAsync(fileSystem, last);
        }

        foreach (var form in new[] { "ExampleView.rdform", "Second.rdform" })
        {
            var code = fileSystem.File.ReadAllText(Path.Combine(Root, form)).Replace("RDForms.", "", StringComparison.Ordinal);
            StringAssert.Contains(code, "Public Sub Q(ByVal t As TextBox, z As Control)\r\n    t.Left = 8: z.Left = 8\r\n", form);
            StringAssert.Contains(code, "Public Function Made(ByVal l As ListBox, ByVal q As TextBox) As TextBox\r\n    Made.Left = 8: q.Left = 8\r\n"
                + "    Debug.Print l.SelectedValue\r\n", form);
        }
    }

    // the same two forms in one run: what the first port said of the module is settled by the second.
    [TestMethod]
    public async Task TheWarningsOfTheFirstForm_AreGone_WhereTheLastOneSettlesThem()
    {
        var frm = UnattendedRunTests.ExampleView().Source;
        var fileSystem = Files((".rdproj", Project("\"ExampleView.frm\", \"Second.frm\", \"Main.bas\"").Replace("\"VB\"", "\"MSForms\"")),
            ("ExampleView.frm", frm), ("Second.frm", frm.Replace("ExampleView", "Second", StringComparison.Ordinal)),
            ("Main.bas", "Attribute VB_Name = \"Main\"\r\nPublic Sub Place(ByVal t As TextBox)\r\n    t.Left = 6\r\nEnd Sub\r\n"));
        fileSystem.AddFile(Path.Combine(Root, "ExampleView.frx"), new MockFileData(UnattendedRunTests.Fixture("ExampleView.frx")));
        fileSystem.AddFile(Path.Combine(Root, "Second.frx"), new MockFileData(UnattendedRunTests.Fixture("ExampleView.frx")));

        var (_, written) = await WrittenByPortAsync(fileSystem, string.Empty);

        StringAssert.Contains(fileSystem.File.ReadAllText(Path.Combine(Root, "Main.bas")), "ByVal t As RDForms.TextBox)\r\n    t.Left = 8\r\n");
        Assert.AreEqual(Done(ported: 2, forms: 2, warnings: 2 * ExampleViewWarnings), written[^1].Text, string.Join(" || ", written));
    }

    // two UserForms whose handlers give their key to one procedure: the port of the first leaves its handler with the procedure, which the second one calls too.
    [TestMethod]
    public async Task AProcedureThatTwoFormsGiveTheirKeyTo_AndTheirHandlers_ArePorted_WithTheLastForm()
    {
        var frm = UnattendedRunTests.ExampleView("Private Sub TextBox1_KeyPress(ByVal KeyAscii As MSForms.ReturnInteger)\r\n    Digits KeyAscii\r\nEnd Sub\r\n").Source;
        var fileSystem = Files((".rdproj", Project("\"ExampleView.frm\", \"Second.frm\", \"Main.bas\"").Replace("\"VB\"", "\"MSForms\"")),
            ("ExampleView.frm", frm), ("Second.frm", frm.Replace("ExampleView", "Second", StringComparison.Ordinal)),
            ("Main.bas", "Attribute VB_Name = \"Main\"\r\nPublic Sub Digits(ByVal key As MSForms.ReturnInteger)\r\n    key.Value = 0\r\nEnd Sub\r\n"));
        fileSystem.AddFile(Path.Combine(Root, "ExampleView.frx"), new MockFileData(UnattendedRunTests.Fixture("ExampleView.frx")));
        fileSystem.AddFile(Path.Combine(Root, "Second.frx"), new MockFileData(UnattendedRunTests.Fixture("ExampleView.frx")));

        var (_, written) = await WrittenByPortAsync(fileSystem, string.Empty);

        StringAssert.Contains(fileSystem.File.ReadAllText(Path.Combine(Root, "Main.bas")), "Digits(key As Integer)\r\n    key = 0\r\n");
        foreach (var form in new[] { "ExampleView.rdform", "Second.rdform" })
        {
            StringAssert.Contains(fileSystem.File.ReadAllText(Path.Combine(Root, form)), "Private Sub TextBox1_KeyPress(KeyAscii As Integer)\r\n    Digits KeyAscii\r\n");
        }

        Assert.AreEqual(Done(ported: 2, forms: 2, warnings: 2 * ExampleViewWarnings), written[^1].Text, string.Join(" || ", written));
    }

    // the ports of the other forms have nothing to add to what a form's own port says of a handler it leaves.
    [TestMethod]
    [DataRow("ExampleView", DisplayName = "the first form's")]
    [DataRow("Second", DisplayName = "the second form's, which the first port reads as a UserForm")]
    public async Task AHandlerThatItsFormsPortLeaves_HasOneWarning_WhateverElseIsPorted(string form)
    {
        var plain = UnattendedRunTests.ExampleView().Source;
        var frm = UnattendedRunTests.ExampleView(
            "Private Sub TextBox1_KeyPress(ByVal KeyAscii As MSForms.ReturnInteger)\r\n    Debug.Print TypeName(KeyAscii)\r\nEnd Sub\r\n").Source;
        var fileSystem = Files((".rdproj", Project("\"ExampleView.frm\", \"Second.frm\", \"Third.frm\"").Replace("\"VB\"", "\"MSForms\"")),
            ("ExampleView.frm", form == "ExampleView" ? frm : plain),
            ("Second.frm", (form == "Second" ? frm : plain).Replace("ExampleView", "Second", StringComparison.Ordinal)),
            ("Third.frm", plain.Replace("ExampleView", "Third", StringComparison.Ordinal)));
        foreach (var companion in new[] { "ExampleView.frx", "Second.frx", "Third.frx" })
        {
            fileSystem.AddFile(Path.Combine(Root, companion), new MockFileData(UnattendedRunTests.Fixture("ExampleView.frx")));
        }

        var (_, written) = await WrittenByPortAsync(fileSystem, string.Empty);

        Assert.AreEqual(Done(ported: 3, forms: 3, warnings: 1 + (3 * ExampleViewWarnings)), written[^1].Text, string.Join(" || ", written));
    }

    [TestMethod]
    public async Task AHandlerThatAClassGets_EndsItsLines_AsTheClassesFileDoes()
    {
        const string watcher = "Attribute VB_Name = \"Watcher\"\nPublic WithEvents Check As MSForms.CheckBox\nPrivate Sub Check_Click()\nEnd Sub\n"
            + "Private Sub Check_Change()\nEnd Sub\n";
        var fileSystem = Files((".rdproj", Project("\"ExampleView.frm\", \"Watcher.cls\"").Replace("\"VB\"", "\"MSForms\"")),
            ("ExampleView.frm", UnattendedRunTests.ExampleView().Source), ("Watcher.cls", watcher));
        fileSystem.AddFile(Path.Combine(Root, "ExampleView.frx"), new MockFileData(UnattendedRunTests.Fixture("ExampleView.frx")));

        await WrittenByPortAsync(fileSystem, "ExampleView.frm");

        StringAssert.EndsWith(fileSystem.File.ReadAllText(Path.Combine(Root, "Watcher.cls")),
            "End Sub\nPrivate Sub Check_Changed()\n    Check_Change_Legacy\n    Check_Click_Legacy\nEnd Sub\n");
    }

    // a UserForm's controls are in its .frx: without it the form is ported with none, and one warning says so, which does as it says.
    [TestMethod]
    [DataRow(true, false, DisplayName = "one form")]
    [DataRow(false, false, DisplayName = "no .rdproj before the port")]
    [DataRow(true, true, DisplayName = "another form ported in the same run")]
    public async Task AUserFormWithoutItsFrx_IsPorted_WithOneWarning_AndIsPortedAgainAsTheWarningSays(bool hasProject, bool hasAnother)
    {
        var frm = UnattendedRunTests.ExampleView().Source;
        var fileSystem = Files(("ExampleView.frm", frm));
        if (hasAnother)
        {
            AddTo(fileSystem, (".rdproj", Project("\"ExampleView.frm\", \"Board.frm\"").Replace("\"VB\"", "\"VB\", \"MSForms\"")), ("Board.frm", Form("Board")));
        }
        else if (hasProject)
        {
            AddTo(fileSystem, (".rdproj", Project("\"ExampleView.frm\"").Replace("\"VB\"", "\"MSForms\"")));
        }

        var forms = hasAnother ? 2 : 1;

        var (exitCode, written) = await WrittenByPortAsync(fileSystem, string.Empty);

        Assert.AreEqual(0, exitCode, string.Join("; ", Of(written, MessageKind.Error)));
        StringAssert.Contains(Assert.ContainsSingle(Of(written, MessageKind.Warning)), "ExampleView.frx");
        Assert.AreEqual((MessageKind.Information, Done(ported: forms, forms: forms, warnings: 1)), written[^1]);

        fileSystem.File.Delete(Path.Combine(Root, "ExampleView.rdform"));
        fileSystem.File.Delete(Path.Combine(Root, "ExampleView.xaml"));
        var listed = Path.Combine(Root, ".rdproj");
        fileSystem.File.WriteAllText(listed, fileSystem.File.ReadAllText(listed).Replace("ExampleView.rdform", "ExampleView.frm", StringComparison.Ordinal));
        fileSystem.File.WriteAllText(Path.Combine(Root, "ExampleView.frm"), frm);
        fileSystem.File.WriteAllBytes(Path.Combine(Root, "ExampleView.frx"), UnattendedRunTests.Fixture("ExampleView.frx"));

        Assert.AreEqual(0, (await PortAsync(fileSystem, string.Empty)).ExitCode);
        StringAssert.Contains(fileSystem.File.ReadAllText(Path.Combine(Root, "ExampleView.xaml")), "Name=\"TextBox1\"");
    }

    // the .frx is cited in a folder that is a link to another machine: whoever reads it refuses it, and the port does not ask for it after.
    [TestMethod]
    public async Task AFrxCitedThroughALinkToAnotherMachine_IsNeverAskedFor_AndTheWarningSaysItCannotBeRead()
    {
        var frm = UnattendedRunTests.ExampleView().Source.Replace("\"ExampleView.frx\"", "\"sub/ExampleView.frx\"", StringComparison.Ordinal);
        StringAssert.Contains(frm, "sub/ExampleView.frx");
        var fileSystem = AddTo(new GuardedFileSystem((Path.Combine(Root, "sub"), @"\\host.example\share\Linked")),
            (".rdproj", Project("\"ExampleView.frm\"").Replace("\"VB\"", "\"MSForms\"")), ("ExampleView.frm", frm));
        fileSystem.StartNoting();

        var (exitCode, written) = await WrittenByPortAsync(fileSystem, string.Empty);

        Assert.AreEqual(0, exitCode, string.Join("; ", Of(written, MessageKind.Error)));
        Assert.AreEqual(FormPorter.Format("UnreadableCompanion", "ExampleView.frx", "ExampleView.frm", "ExampleView.rdform", "ExampleView.xaml"),
            Assert.ContainsSingle(Of(written, MessageKind.Warning)));
        fileSystem.AssertNothingLeft();
    }

    // Board's port does not know what a variable of Options' module is, and Options' own port does: it writes the class and the length again, and neither
    // line has a warning left. What Options does to Board stays, with its warning.
    [TestMethod]
    public async Task AWarningAboutTheCodeOfAForm_IsNotWritten_WhenItsOwnPortWritesTheLineAgain()
    {
        var fileSystem = Files((".rdproj", Project("\"Board.frm\", \"Options.frm\"")),
            ("Board.frm", Form("Board").Replace("VB.CommandButton cmdOK ", "VB.CheckBox cmdOK ")),
            ("Options.frm", Form("Options") + "Private Function Found() As Object\r\n    Set Found = cmdOK\r\nEnd Function\r\n"
                + "Private Sub Place()\r\n    Dim button As VB.CommandButton\r\n    Set button = Found\r\n    button.Left = 30\r\n"
                + "    Debug.Print Board.cmdOK.Value\r\nEnd Sub\r\n"));

        var (exitCode, written) = await WrittenByPortAsync(fileSystem, string.Empty);

        Assert.AreEqual(0, exitCode, string.Join("; ", Of(written, MessageKind.Error)));
        var options = fileSystem.File.ReadAllText(Path.Combine(Root, "Options.rdform"));
        StringAssert.Contains(options, "    Dim button As RDForms.CommandButton\r\n");
        StringAssert.Contains(options, "    button.Left = 2\r\n");
        var warning = Assert.ContainsSingle(Of(written, MessageKind.Warning));
        StringAssert.StartsWith(warning, At(fileSystem, "Options.rdform", "Board.cmdOK.Value"));
    }

    // only Board's port knows Board's Check1: what it says of the code of Options stands whichever form is ported first. A control of Options' own, named by
    // Me, is for the port of Options alone.
    [TestMethod]
    [DataRow("f.Check1 = 1", "cmdOK", true)]
    [DataRow("f.Check1 = 1", "cmdOK", false)]
    [DataRow("f!Check1 = 1", "cmdOK", true)]
    [DataRow("f!Check1 = 1", "cmdOK", false)]
    [DataRow("f.Controls(\"Check1\") = 1", "cmdOK", true)]
    [DataRow("f.Controls(\"Check1\") = 1", "cmdOK", false)]
    [DataRow("With f | !Check1 = 1 | End With", "cmdOK", true)]
    [DataRow("With f | !Check1 = 1 | End With", "cmdOK", false)]
    [DataRow("Debug.Print Me!Check1", "Check1", true)]
    [DataRow("Debug.Print Me!Check1", "Check1", false)]
    public async Task AWarningAboutAControlOfAnotherForm_IsWrittenOnce_InEitherOrder(string statements, string checkBoxOfOptions, bool boardFirst)
    {
        var lines = statements.Split(" | ");
        static string WithACheckBox(string form, string name) => form.Replace("VB.CommandButton cmdOK ", $"VB.CheckBox {name} ");
        var fileSystem = Files((".rdproj", Project(boardFirst ? "\"Board.frm\", \"Options.frm\"" : "\"Options.frm\", \"Board.frm\"")),
            ("Board.frm", WithACheckBox(Form("Board"), "Check1")),
            ("Options.frm", WithACheckBox(Form("Options"), checkBoxOfOptions)
                + $"Public Sub Tick(ByVal f As Object)\r\n{string.Join("\r\n", lines)}\r\nEnd Sub\r\n"));

        var (exitCode, written) = await WrittenByPortAsync(fileSystem, string.Empty);

        Assert.AreEqual(0, exitCode, string.Join("; ", Of(written, MessageKind.Error)));
        var warning = Assert.ContainsSingle(Of(written, MessageKind.Warning));
        StringAssert.StartsWith(warning, At(fileSystem, "Options.rdform", lines.Single(line => line.Contains("Check1", StringComparison.Ordinal))));
        Assert.AreEqual((MessageKind.Information, Done(ported: 2, forms: 2, warnings: 1)), written[^1]);
        StringAssert.Contains(Of(written, MessageKind.Success)[0], boardFirst ? "Board.frm" : "Options.frm", "the form that is ported first");
    }

    [TestMethod]
    public async Task AFormWhoseFilesCannotBeWritten_IsLeftAsItWas_WithItsProject()
    {
        var fileSystem = Files((".rdproj", Project("\"Board.frm\"")), ("Board.frm", Form("Board")));
        var before = fileSystem.AllFiles.ToDictionary(file => file, fileSystem.File.ReadAllText);
        // another program writes a Board.xaml after the port looked for one.
        var writer = Substitute.For<IProjectFileWriter>();
        writer.SaveAsync(Arg.Any<ProjectFile>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            await new ProjectFileWriter(fileSystem).SaveAsync(call.Arg<ProjectFile>());
            fileSystem.AddFile(Path.Combine(Root, "Board.xaml"), new MockFileData("theirs"));
        });

        var (exitCode, errors) = await PortAsync(fileSystem, "Board.frm", writer);

        Assert.AreEqual(1, exitCode);
        Assert.HasCount(1, errors);
        foreach (var (file, text) in before)
        {
            Assert.AreEqual(text, fileSystem.File.ReadAllText(file), file);
        }

        CollectionAssert.AreEqual(new[] { ".rdproj", "Board.frm", "Board.xaml" }, FilesOf(fileSystem));
        Assert.AreEqual("theirs", fileSystem.File.ReadAllText(Path.Combine(Root, "Board.xaml")));
    }

    // a form's port rewrites the code of another that places its controls, and then that one is ported, from the code as it was rewritten.
    [TestMethod]
    public async Task AFormThatPlacesAnothersControls_IsPortedAfterIt_FromItsRewrittenCode()
    {
        var fileSystem = Files((".rdproj", Project("\"Board.frm\", \"Options.frm\"")), ("Board.frm", Form("Board")),
            ("Options.frm", Form("Options", "Board.cmdOK.Left = cmdOK.Width")));

        var (exitCode, errors) = await PortAsync(fileSystem, string.Empty);

        Assert.AreEqual(0, exitCode, string.Join("; ", errors));
        StringAssert.Contains(fileSystem.File.ReadAllText(Path.Combine(Root, "Options.rdform")), "    Board.cmdOK.Left = CSng(cmdOK.Width * 15) / 15\r\n");
    }

    // the .vbp lists the .frm, so the project is written to a .rdproj, as its first change in an editor writes it.
    [TestMethod]
    [DataRow("Forms/Board.frm", DisplayName = "the form")]
    [DataRow("Boats.vbp", DisplayName = "the project file")]
    public async Task AFormOfAVisualBasic6Project_IsPorted_AndTheProjectHasAProjectFile(string path)
    {
        const string vbp = "Type=Exe\r\nForm=Forms\\Board.frm\r\nName=\"Boats\"\r\n";
        var fileSystem = Files(("Boats.vbp", vbp), ("Forms/Board.frm", Form("Board")));

        var (exitCode, errors) = await PortAsync(fileSystem, path);

        Assert.AreEqual(0, exitCode, string.Join("; ", errors));
        CollectionAssert.AreEqual(new[] { "Forms/Board.rdform" }, await ModulesAsync(fileSystem));
        Assert.AreEqual(SupportedLanguages.VB6, SupportedLanguages.OfProject((await TestProjectFileLoader.Of(fileSystem).LoadAsync(Root)).ProjectInfo));
        Assert.AreEqual(vbp, fileSystem.File.ReadAllText(Path.Combine(Root, "Boats.vbp")));
    }

    private const string Centre = "Me.Left = (Screen.Width - Me.Width) / 2";

    // a VB6 project of two forms and a module, each of which reads the screen.
    private static MockFileSystem Boats(string more = "") => Files((".rdproj", $$"""
        { "Version": "1.5", "ProjectInfo": { "Name": "Boats", "SourceProject": "Boats.vbp"{{more}}, "Modules": [ "Main.bas", "Board.frm", "Options.frm" ] } }
        """), ("Board.frm", Form("Board", Centre)), ("Options.frm", Form("Options", Centre)),
        ("Main.bas", "Attribute VB_Name = \"Main\"\r\nPublic Function Wide() As Long\r\n    Wide = Screen.Width\r\nEnd Function\r\n"));

    private static async Task<ProjectScreenUnit?> UnitAsync(MockFileSystem fileSystem, string folder = "")
        => (await TestProjectFileLoader.Of(fileSystem).LoadAsync(Path.Combine(Root, folder))).ProjectInfo.ScreenUnit;

    // the unit is chosen once for the project, whose other code is converted once, by the port of its first form.
    [TestMethod]
    [DataRow("", "pixels", ProjectScreenUnit.Pixels, DisplayName = "asked for")]
    [DataRow("", "Pixels", ProjectScreenUnit.Pixels, DisplayName = "in any case")]
    [DataRow(", \"ScreenUnit\": \"Pixels\"", null, ProjectScreenUnit.Pixels, DisplayName = "the project file's")]
    [DataRow("", null, null, DisplayName = "none")]
    [DataRow("", "twips", null, DisplayName = "twips, which is what no unit says")]
    [DataRow(", \"ScreenUnit\": \"Pixels\"", "twips", null, DisplayName = "twips, in place of the project file's")]
    public async Task AVisualBasic6Project_IsPortedInItsUnit_AndItsFileSaysIt(string more, string? unit, ProjectScreenUnit? saved)
    {
        var fileSystem = Boats(more);

        var (exitCode, errors) = await PortAsync(fileSystem, string.Empty, unit: unit);

        Assert.AreEqual(0, exitCode, string.Join("; ", errors));
        Assert.AreEqual(saved, await UnitAsync(fileSystem));
        var inPixels = saved == ProjectScreenUnit.Pixels;
        foreach (var form in new[] { "Board.rdform", "Options.rdform" })
        {
            StringAssert.Contains(fileSystem.File.ReadAllText(Path.Combine(Root, form)),
                inPixels ? $"    {Centre}\r\n" : "    Me.Left = (VB.Screen.Width - CSng(Me.Width * 15)) / 30\r\n", form);
        }

        StringAssert.Contains(fileSystem.File.ReadAllText(Path.Combine(Root, "Main.bas")), $"    Wide = {(inPixels ? "CSng(Screen.Width * 15)" : "Screen.Width")}\r\n");
    }

    [TestMethod]
    public async Task AnRDVBAProject_IsPortedInPixels()
    {
        var fileSystem = Files((".rdproj", Project("\"Board.frm\"")), ("Board.frm", Form("Board", Centre)));

        var (exitCode, errors) = await PortAsync(fileSystem, "Board.frm");

        Assert.AreEqual(0, exitCode, string.Join("; ", errors));
        Assert.IsNull(await UnitAsync(fileSystem), "the project has no choice to write");
        StringAssert.Contains(fileSystem.File.ReadAllText(Path.Combine(Root, "Board.rdform")), $"    {Centre}\r\n");
    }

    [TestMethod]
    [DataRow("inches", "", nameof(CLI.Resources.Port_UnknownUnit), "inches", DisplayName = "no unit")]
    [DataRow("1", "", nameof(CLI.Resources.Port_UnknownUnit), "1", DisplayName = "a number")]
    [DataRow("twips", "RD-VBA", nameof(CLI.Resources.Port_UnitIsPixels), "Boats", DisplayName = "twips, in an RD-VBA project")]
    [DataRow("pixels", "ported", nameof(CLI.Resources.Port_UnitIsTwips), "Boats", DisplayName = "pixels, in a project with a form ported in twips")]
    public async Task AUnitTheProjectCannotHave_IsRefused_AndNothingChanges(string unit, string project, string message, string named)
    {
        var fileSystem = project == "RD-VBA" ? Files((".rdproj", Project("\"Options.frm\"")), ("Options.frm", Form("Options", Centre))) : Boats();
        if (project == "ported")
        {
            Assert.AreEqual(0, (await PortAsync(fileSystem, "Board.frm")).ExitCode);
        }

        var before = fileSystem.AllFiles.ToDictionary(file => file, fileSystem.File.ReadAllText);

        var (exitCode, errors) = await PortAsync(fileSystem, "Options.frm", unit: unit);

        Assert.AreEqual(1, exitCode);
        Assert.AreEqual(string.Format(CLI.Resources.ResourceManager.GetString(message, CLI.Resources.Culture)!, named), errors.Single());
        CollectionAssert.AreEquivalent(before.ToArray(), fileSystem.AllFiles.ToDictionary(file => file, fileSystem.File.ReadAllText).ToArray());
    }

    // the one code of the form cannot be right in a project in twips and in one in pixels.
    [TestMethod]
    [DataRow(null, DisplayName = "the other project's file says another")]
    [DataRow("pixels", DisplayName = "asked for, in both")]
    public async Task AFormThatAnotherProjectLists_IsPorted_OnlyWhereBothHaveOneUnit(string? unit)
    {
        static string Of(string name, string form, string more)
            => $$"""{ "Version": "1.5", "ProjectInfo": { "Name": "{{name}}", "SourceProject": "{{name}}.vbp"{{more}}, "Modules": [ "{{form}}" ] } }""";
        var fileSystem = Files((".rdworkspace", """{ "Folders": [ "One", "Two" ] }"""), ("One/.rdproj", Of("One", "Board.frm", "")),
            ("One/Board.frm", Form("Board", Centre)), ("Two/.rdproj", Of("Two", "../One/Board.frm", ", \"ScreenUnit\": \"Pixels\"")));
        var before = FilesOf(fileSystem);

        var (exitCode, errors) = await PortAsync(fileSystem, "One/Board.frm", unit: unit);

        if (unit is null)
        {
            Assert.AreEqual(1, exitCode);
            Assert.AreEqual(FormPorter.Format("UnitOfAnotherProject", "Two"), errors.Single());
            CollectionAssert.AreEqual(before, FilesOf(fileSystem));
            return;
        }

        Assert.AreEqual(0, exitCode, string.Join("; ", errors));
        Assert.AreEqual(ProjectScreenUnit.Pixels, await UnitAsync(fileSystem, "One"));
        Assert.AreEqual(ProjectScreenUnit.Pixels, await UnitAsync(fileSystem, "Two"));
    }

    // what is still in twips once the run is over has a warning; the form whose port follows in the run has none.
    [TestMethod]
    [DataRow("Board.frm", null, "Options.frm", DisplayName = "one form of two")]
    [DataRow("", "Options", "Options.frm", DisplayName = "both, the second refused")]
    [DataRow("", "Board", "Board.frm", DisplayName = "both, the first refused")]
    [DataRow("", null, null, DisplayName = "both")]
    public async Task AFormLeftInTwips_HasAWarning_WhereItReadsTheScreenOfAProjectNowInPixels(string path, string? refused, string? left)
    {
        var fileSystem = Boats();
        if (refused is not null)
        {
            AddTo(fileSystem, ($"{refused}.rdform", "theirs"));
        }

        var (_, written) = await WrittenByPortAsync(fileSystem, path, unit: "pixels");

        Assert.AreEqual(ProjectScreenUnit.Pixels, await UnitAsync(fileSystem));
        var warnings = Of(written, MessageKind.Warning);
        if (left is null)
        {
            Assert.IsEmpty(warnings, string.Join(" || ", warnings));
            return;
        }

        StringAssert.Contains(fileSystem.File.ReadAllText(Path.Combine(Root, left)), $"    {Centre}\r\n");
        StringAssert.StartsWith(Assert.ContainsSingle(warnings), At(fileSystem, left, Centre));
    }

    private const string CentreAny = "f.Left = (Screen.Width - f.Width) / 2";

    private static string VB6Project(string name, string modules, string more = "")
        => $$"""{ "Version": "1.5", "ProjectInfo": { "Name": "{{name}}", "SourceProject": "{{name}}.vbp"{{more}}, "Modules": [ {{modules}} ] } }""";

    private static MockFileSystem OneAndTwo(string one, string two, string module) => Files((".rdworkspace", """{ "Folders": [ "One", "Two" ] }"""),
        ("One/.rdproj", one), ("Two/.rdproj", two), ("Shared.bas", $"Attribute VB_Name = \"Shared\"\r\n{module}\r\n"),
        ("One/Board.frm", Form("Board", Centre)), ("One/Options.frm", Form("Options", Centre)), ("Two/Other.frm", Form("Other", Centre)),
        ("Two/Own.bas", "Attribute VB_Name = \"Own\"\r\nPublic Function Wide() As Long\r\n    Wide = Screen.Width\r\nEnd Function\r\n"));

    // a module that centres any form is right as it is written where every form of each project that lists it is in the unit of its Screen.
    [TestMethod]
    [DataRow("One", "\"Other.frm\"", "", null, DisplayName = "both forms of its one project ported")]
    [DataRow("One/Board.frm", "\"Other.frm\"", "", "Options.frm", DisplayName = "one form of two")]
    [DataRow("One", "\"../Shared.bas\", \"Other.frm\"", "", null, DisplayName = "another project lists it, all in twips")]
    [DataRow("One", "\"../Shared.bas\", \"Other.frm\", \"Ported.rdform\"", "", "Two", DisplayName = "another project, in twips with a form in pixels")]
    [DataRow("One", "\"../Shared.bas\", \"Other.frm\", \"Ported.rdform\"", ", \"ScreenUnit\": \"Pixels\"", "Two",
        DisplayName = "another project, in pixels with a form in twips")]
    public async Task AModuleThatCentresAnyForm_Stands_WithAWarningWhereTheUnitsMix(string path, string two, string more, string? by)
    {
        var centring = $"Public Sub CenterForm(f As Form)\r\n    {CentreAny}\r\nEnd Sub";
        var fileSystem = OneAndTwo(VB6Project("One", "\"../Shared.bas\", \"Board.frm\", \"Options.frm\""), VB6Project("Two", two, more), centring);

        var (exitCode, written) = await WrittenByPortAsync(fileSystem, path, unit: "pixels");

        Assert.AreEqual(0, exitCode, string.Join("; ", Of(written, MessageKind.Error)));
        StringAssert.Contains(fileSystem.File.ReadAllText(Path.Combine(Root, "Shared.bas")), $"    {CentreAny}\r\n");
        var at = At(fileSystem, "Shared.bas", CentreAny);
        string[] expected = by is null ? []
            : [at + new FormCodeWarning(FormCodeEffect.AnotherResult, FormCodeWarning.MixedWithTheScreen, "Screen.Width", "f.Left", by).Message];
        CollectionAssert.AreEqual(expected, Of(written, MessageKind.Warning).Where(warning => warning.StartsWith(at, StringComparison.Ordinal)).ToArray());
    }

    // each form of the folder is ported in its turn: the first port converts the lines of the screen, and the last one makes f, c and t RDForms'. A length is
    // converted by one of them.
    [TestMethod]
    public async Task AModuleThatPlacesAnyForm_HasEachLengthConvertedOnce_OnceBothFormsArePorted()
    {
        (string Code, string Ported)[] lines =
        [
            (CentreAny, CentreAny),
            ("f.Width = Screen.Width * 0.5", "f.Width = Screen.Width * 0.5"),
            ("n = f.Width / Screen.Width", "n = f.Width / Screen.Width"),
            ("n = f.Width / Screen.TwipsPerPixelX", "n = f.Width / Screen.TwipsPerPixelX"),
            ("f.Left = Screen.Width - Board.Width", "f.Left = Screen.Width - Board.Width"),
            ("Board.Left = Screen.Width - f.Width", "Board.Left = Screen.Width - f.Width"),
            ("c.Left = (Screen.Width - c.Width) / 2", "c.Left = (CSng(Screen.Width * 15) - CSng(c.Width * 15)) / 30"),
            ("t.Left = (Screen.Width - t.Width) / 2", "t.Left = (Screen.Width - t.Width) / 2"),
            ("f.Left = Board.Left + 120", "f.Left = (CSng(Board.Left * 15) + 120) / 15"),
            ("f.Left = Screen.Width - f.Width - 120", "f.Left = (CSng(Screen.Width * 15) - CSng(f.Width * 15) - 120) / 15"),
            ("n = Screen.Width", "n = CSng(Screen.Width * 15)"),
        ];
        string Module(string library, Func<(string Code, string Ported), string> line)
            => string.Join("\r\n", [$"Public Sub Place(f As {library}Form, c As {library}Control, t As {library}TextBox, n As Double)", .. lines.Select(each => "    " + line(each)), "End Sub"]);
        var fileSystem = OneAndTwo(VB6Project("One", "\"../Shared.bas\", \"Board.frm\", \"Options.frm\""), VB6Project("Two", "\"Other.frm\""),
            Module("", line => line.Code));

        var (exitCode, written) = await WrittenByPortAsync(fileSystem, "One", unit: "pixels");

        Assert.AreEqual(0, exitCode, string.Join("; ", Of(written, MessageKind.Error)));
        Assert.AreEqual($"Attribute VB_Name = \"Shared\"\r\n{Module("RDForms.", line => line.Ported)}\r\n",
            fileSystem.File.ReadAllText(Path.Combine(Root, "Shared.bas")));
        Assert.AreEqual("", string.Join(" || ", Of(written, MessageKind.Warning)));
    }

    // the module has one text, which the port writes for forms of RDForms. Another project's own forms are VB6's still.
    [TestMethod]
    [DataRow("f.Left = 120", "One/Board.frm", "\"Other.frm\"", "twips", true, DisplayName = "any form, in twips")]
    [DataRow("f.Left = 120", "One", "\"Other.frm\"", "pixels", true, DisplayName = "any form, in pixels, by the port of the last one")]
    [DataRow("Board.Left = 120: Options.Left = 120", "One", "\"Other.frm\"", "twips", true, DisplayName = "written again by each port")]
    [DataRow("f.Left = 120", "One/Board.frm", "\"Other.frm\", \"../One/Board.frm\"", "twips", true, DisplayName = "any form, and both list the ported one")]
    [DataRow("Board.Left = 120", "One", "\"Other.frm\", \"../One/Board.frm\"", "twips", false, DisplayName = "the ported form, which both list")]
    [DataRow("n = Screen.Width", "One/Board.frm", "\"Other.frm\", \"../One/Board.frm\"", "pixels", false, DisplayName = "the screen, in pixels in both")]
    [DataRow("f.Left = 120", "One/Board.frm", "\"Ported.rdform\"", "twips", false, DisplayName = "its forms are ported")]
    [DataRow("f.Left = 120", "One/Board.frm", "\"User.frm\"", "twips", false, DisplayName = "its form is a UserForm, which was never a Form")]
    [DataRow("n = 120", "One/Board.frm", "\"Other.frm\"", "twips", false, DisplayName = "not written again")]
    public async Task AModuleWrittenAgain_HasOneWarning_ThatNamesTheProjectWhoseFormsAreNotPorted(
        string line, string path, string two, string unit, bool isWarned)
    {
        var (isOfAnyForm, isOfOptions) = (line.Contains("f."), path == "One");
        var fileSystem = OneAndTwo(VB6Project("One", $"\"../Shared.bas\", \"Board.frm\"{(isOfOptions ? ", \"Options.frm\"" : "")}"),
            VB6Project("Two", $"\"../Shared.bas\", {two}"),
            $"Public Sub Place({(isOfAnyForm ? "f As Form, " : "")}n As Double)\r\n    {line}\r\nEnd Sub");
        AddTo(fileSystem, ("Two/User.frm", "VERSION 5.00\r\nBegin {C62A69F0-16DC-11CE-9E98-00AA00574A4F} User \r\n   Caption         =   \"User\"\r\nEnd\r\n"
            + "Attribute VB_Name = \"User\"\r\n"));

        var (exitCode, written) = await WrittenByPortAsync(fileSystem, path, unit: unit);

        Assert.AreEqual(0, exitCode, string.Join("; ", Of(written, MessageKind.Error)));
        var message = FormPorter.Format("RewrittenInAnotherProject", "Shared.bas", "Two");
        Assert.AreEqual(isWarned ? 1 : 0, Of(written, MessageKind.Warning).Count(warning => warning.EndsWith(message, StringComparison.Ordinal)),
            string.Join(" || ", Of(written, MessageKind.Warning)));
    }

    // the unit is that of the project that is run: what reads VB's Screen in the ported one is in twips when App is. Screen alone in the code of a ported form is
    // RDForms', in pixels in every project.
    [TestMethod]
    [DataRow("n = Screen.Width", "One", "", "App", "Shared.bas", DisplayName = "a module, and App references the project")]
    [DataRow("f.Left = (Screen.Width - f.Width) / 2", "One", "", "App", "Shared.bas", DisplayName = "a line that stands")]
    [DataRow("n = Screen.Width", "Two", "", "Two, App", "Shared.bas", DisplayName = "App references a project that references it")]
    [DataRow("n = Screen.Width", "One", ", \"ScreenUnit\": \"Pixels\"", null, null, DisplayName = "App is in pixels")]
    [DataRow("n = Screen.Width", "None", "", null, null, DisplayName = "App references another")]
    [DataRow("n = Screen.Width \\ Screen.TwipsPerPixelX", "One", "", null, null, DisplayName = "a number of pixels in either unit")]
    [DataRow("", "One", "", null, null, DisplayName = "the forms alone read the screen")]
    public async Task AProjectPortedInPixels_HasOneWarning_WhereAProjectInTwipsRunsItsLinesOfTheScreen(
        string line, string referenced, string more, string? running, string? reading)
    {
        static string References(string name) => $", \"References\": [ {{ \"Name\": \"{name}\", \"IsProject\": true }} ]";
        var fileSystem = OneAndTwo(VB6Project("One", "\"../Shared.bas\", \"Board.frm\", \"Options.frm\""),
            VB6Project("Two", "\"Other.frm\"", referenced == "Two" ? References("One") : ""),
            $"Public Sub Place(f As Form, n As Double)\r\n    {line}\r\nEnd Sub");
        AddTo(fileSystem, (".rdworkspace", """{ "Folders": [ "One", "Two", "App" ] }"""), ("App/.rdproj", VB6Project("App", "\"Ported.rdform\"", more + References(referenced))));

        var (exitCode, written) = await WrittenByPortAsync(fileSystem, "One", unit: "pixels");

        Assert.AreEqual(0, exitCode, string.Join("; ", Of(written, MessageKind.Error)));
        var warnings = string.Join(" || ", Of(written, MessageKind.Warning));
        Assert.AreEqual(running is null ? "" : At(fileSystem, "Shared.bas", line.Contains('f') ? line : "n = CSng(Screen.Width * 15)")
            + FormPorter.Format("ScreenOfTheRun", running, $"One ({reading})"), warnings);
    }

    // the same warning from the other end: Two references One, and its port leaves or puts the two in different units.
    [TestMethod]
    [DataRow("n = Screen.Width", "", "", "pixels", "Shared.bas", DisplayName = "a module")]
    [DataRow("n = Screen.Width", ", \"Board.frm\"", "", "pixels", "Shared.bas, Board.frm", DisplayName = "a module and a form")]
    [DataRow("n = Screen.Width \\ Screen.TwipsPerPixelX: Screen.MousePointer = 11 ' Screen.Width", "", "", "pixels", null, DisplayName = "the same in either unit")]
    [DataRow("n = Screen.Width", "", "", "twips", null, DisplayName = "both in twips")]
    [DataRow("n = Screen.Width", ", \"Ported.rdform\"", ", \"ScreenUnit\": \"Pixels\"", "pixels", null, DisplayName = "both in pixels")]
    [DataRow("n = Screen.Width", ", \"Ported.rdform\"", ", \"ScreenUnit\": \"Pixels\"", "twips", "Shared.bas", DisplayName = "the program stays in twips")]
    [DataRow("n = Screen.Width", ", \"Ported.rdform\", \"Board.frm\"", ", \"ScreenUnit\": \"Pixels\"", "pixels", "Board.frm",
        DisplayName = "both in pixels, and a form not ported")]
    public async Task AProgramPorted_HasOneWarning_ThatNamesTheProjectItRunsInAnotherUnit(string line, string forms, string more, string unit, string? reading)
    {
        var fileSystem = OneAndTwo(VB6Project("One", $"\"../Shared.bas\"{forms}", more),
            VB6Project("Two", "\"Other.frm\", \"Second.frm\"", ", \"References\": [ { \"Name\": \"One\", \"IsProject\": true } ]"),
            $"Public Sub Place(n As Double)\r\n    {line}\r\nEnd Sub");
        AddTo(fileSystem, ("Two/Second.frm", Form("Second", Centre)), ("One/Ported.rdform", $"Attribute VB_Name = \"Ported\"\r\nPublic Sub Place()\r\n    {Centre}\r\nEnd Sub\r\n"),
            ("One/Ported.xaml", "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"Ported\" />\n"));

        var (exitCode, written) = await WrittenByPortAsync(fileSystem, "Two", unit: unit);

        Assert.AreEqual(0, exitCode, string.Join("; ", Of(written, MessageKind.Error)));
        var at = reading == "Board.frm" ? At(fileSystem, "One/Board.frm", Centre) : At(fileSystem, "Shared.bas", line);
        Assert.AreEqual(reading is null ? "" : at + FormPorter.Format("ScreenOfTheRun", "Two", $"One ({reading})"), string.Join(" || ", Of(written, MessageKind.Warning)));
    }

    // Two has no RDForms form yet, and so not the library of the types that One's port wrote.
    [TestMethod]
    [DataRow("One", "Two", "twips")]
    [DataRow("Two", "One", "twips")]
    [DataRow("One", "Two", "pixels")]
    [DataRow("Two", "One", "pixels")]
    public async Task AModuleThatThePortOfAnotherProjectWrote_StandsWithNoWarning(string first, string second, string unit)
    {
        var fileSystem = OneAndTwo(VB6Project("One", "\"../Shared.bas\", \"Board.frm\", \"Options.frm\""), VB6Project("Two", "\"../Shared.bas\", \"Other.frm\", \"Second.frm\""), """
            Public Sub Place(f As Form, n As Double)
                f.Left = (Screen.Width - f.Width) / 2
                n = f.Width + 150
                f.Caption = f.Width / Screen.Width
            End Sub
            """.ReplaceLineEndings("\r\n"));
        AddTo(fileSystem, ("Two/Second.frm", Form("Second", Centre)));
        var (exitCode, _) = await WrittenByPortAsync(fileSystem, first, unit: unit);
        Assert.AreEqual(0, exitCode);
        var shared = fileSystem.File.ReadAllText(Path.Combine(Root, "Shared.bas"));
        StringAssert.Contains(shared, "f As RDForms.Form");

        var (again, written) = await WrittenByPortAsync(fileSystem, second, unit: unit);

        Assert.AreEqual(0, again, string.Join("; ", Of(written, MessageKind.Error)));
        Assert.AreEqual("", string.Join(" || ", Of(written, MessageKind.Warning)));
        Assert.AreEqual(shared, fileSystem.File.ReadAllText(Path.Combine(Root, "Shared.bas")));
    }

    // what the port wrote again is told as the code has it, a number too.
    [TestMethod]
    public async Task ANumberWrittenInPixels_IsToldAsItWasWritten()
    {
        var fileSystem = OneAndTwo(VB6Project("One", "\"Board.frm\""), VB6Project("Two", "\"Other.frm\""), string.Empty);
        fileSystem.File.WriteAllText(Path.Combine(Root, "One/Board.frm"), Form("Board", "Me.Left = Screen.Width - Me.Width - 120"));

        var (_, written) = await WrittenByPortAsync(fileSystem, "One", unit: "pixels");

        StringAssert.EndsWith(Of(written, MessageKind.Information).First(), " (120)");
    }

    // the module has one text, written again for the project whose unit changes.
    [TestMethod]
    [DataRow("\"../Shared.bas\"", "", false, DisplayName = "the other project stays in twips")]
    [DataRow("\"../Shared.bas\", \"../One/Board.frm\", \"Ported.rdform\"", ", \"ScreenUnit\": \"Pixels\"", false, DisplayName = "it was in pixels already")]
    [DataRow("\"../Shared.bas\", \"../One/Board.frm\"", "", true, DisplayName = "it goes to pixels too")]
    [DataRow("\"Other.frm\"", "", true, DisplayName = "it does not list the module")]
    public async Task AModuleThatAnotherProjectLists_IsRewritten_OnlyWhereTheUnitOfBothChanges(string two, string more, bool isPorted)
    {
        const string Wide = "Public Function Wide() As Long\r\n    Wide = Screen.Width\r\nEnd Function";
        var fileSystem = OneAndTwo(VB6Project("One", "\"../Shared.bas\", \"Board.frm\""), VB6Project("Two", two, more), Wide);
        var before = fileSystem.AllFiles.ToDictionary(file => file, fileSystem.File.ReadAllText);

        var (exitCode, errors) = await PortAsync(fileSystem, "One/Board.frm", unit: "pixels");

        if (isPorted)
        {
            Assert.AreEqual(0, exitCode, string.Join("; ", errors));
            StringAssert.Contains(fileSystem.File.ReadAllText(Path.Combine(Root, "Shared.bas")), "    Wide = CSng(Screen.Width * 15)\r\n");
            return;
        }

        Assert.AreEqual(1, exitCode);
        Assert.AreEqual(FormPorter.Format("UnitOfASharedModule", "Shared.bas", "Two"), errors.Single());
        CollectionAssert.AreEquivalent(before.ToArray(), fileSystem.AllFiles.ToDictionary(file => file, fileSystem.File.ReadAllText).ToArray());
    }

    // the other project goes to pixels with the form they share, and the port reads the code of its own modules for their Screen alone.
    [TestMethod]
    public async Task AProjectThatGoesToPixelsWithAFormOfAnother_HasAWarningThatNamesItsOwnModules()
    {
        var fileSystem = OneAndTwo(VB6Project("One", "\"../Shared.bas\", \"Board.frm\""),
            VB6Project("Two", "\"../Shared.bas\", \"../One/Board.frm\", \"Own.bas\""), "Public Lives As Long");

        var (exitCode, written) = await WrittenByPortAsync(fileSystem, "One/Board.frm", unit: "pixels");

        Assert.AreEqual(0, exitCode, string.Join("; ", Of(written, MessageKind.Error)));
        Assert.AreEqual(FormPorter.Format("ScreenOfAnotherProject", "Two", "Own.bas"), Of(written, MessageKind.Warning).Single());
    }

    [TestMethod]
    public async Task AFormThatAnotherProjectOfTheWorkspaceLists_IsPortedInBoth()
    {
        var fileSystem = Files((".rdworkspace", """{ "Folders": [ "One", "Two" ] }"""), ("One/.rdproj", Project("\"Board.frm\"")),
            ("One/Board.frm", Form("Board")), ("Two/.rdproj", Project("\"../One/Board.frm\"")));

        var (exitCode, errors) = await PortAsync(fileSystem, "One/Board.frm");

        Assert.AreEqual(0, exitCode, string.Join("; ", errors));
        CollectionAssert.AreEqual(new[] { "Board.rdform" }, await ModulesAsync(fileSystem, "One"));
        CollectionAssert.AreEqual(new[] { "../One/Board.rdform" }, await ModulesAsync(fileSystem, "Two"));
    }

    // the code of the other project, which the port does not read, may name the library.
    [TestMethod]
    public async Task TheLibraryOfAPortedForm_StaysInAnotherProjectThatListsTheForm()
    {
        var fileSystem = Files((".rdworkspace", """{ "Folders": [ "One", "Two" ] }"""),
            ("One/.rdproj", Project("\"ExampleView.frm\"").Replace("\"VB\"", "\"MSForms\"")), ("One/ExampleView.frm", UnattendedRunTests.ExampleView().Source),
            ("Two/.rdproj", Project("\"../One/ExampleView.frm\", \"Main.bas\"").Replace("\"VB\"", "\"MSForms\"")),
            ("Two/Main.bas", "Attribute VB_Name = \"Main\"\r\nPublic Box As MSForms.TextBox\r\n"));
        fileSystem.AddFile(Path.Combine(Root, "One", "ExampleView.frx"), new MockFileData(UnattendedRunTests.Fixture("ExampleView.frx")));

        var (exitCode, errors) = await PortAsync(fileSystem, "One/ExampleView.frm");

        Assert.AreEqual(0, exitCode, string.Join("; ", errors));
        Assert.DoesNotContain("MSForms", fileSystem.File.ReadAllText(Path.Combine(Root, "One", ".rdproj")));
        Assert.Contains("MSForms", fileSystem.File.ReadAllText(Path.Combine(Root, "Two", ".rdproj")));
    }

    [TestMethod]
    [DataRow("Nothing.frm", DisplayName = "no such file")]
    [DataRow("Code", DisplayName = "a folder with no form")]
    [DataRow("Loose.frm", DisplayName = "a form the project does not list")]
    [DataRow("Code/Main.bas", DisplayName = "a module that is no form")]
    public async Task WhatIsNoFormOfTheProject_IsRefused_AndNothingChanges(string path)
    {
        var fileSystem = Files((".rdproj", Project("\"Board.frm\", \"Code/Main.bas\"")), ("Board.frm", Form("Board")), ("Loose.frm", Form("Loose")),
            ("Code/Main.bas", "Attribute VB_Name = \"Main\"\r\n"));
        var before = FilesOf(fileSystem);

        var (exitCode, errors) = await PortAsync(fileSystem, path);

        Assert.AreEqual(1, exitCode);
        Assert.HasCount(1, errors);
        CollectionAssert.AreEqual(before, FilesOf(fileSystem));
    }

    // the form or the project the user names, and the two files the port of a form writes.
    [TestMethod]
    [DataRow("Board.frm", "Board.frm")]
    [DataRow("Boats.vbp", "Boats.vbp")]
    [DataRow("Board.rdform", "Board.frm", DisplayName = "the form it writes")]
    [DataRow("Board.xaml", "Board.frm", DisplayName = "the document it writes")]
    public async Task AFileThatIsALinkToAnotherMachine_IsNotFollowed_AndNothingIsPorted(string link, string given)
    {
        var fileSystem = AddTo(new GuardedFileSystem((Path.Combine(Root, link), @"\\host.example\share\Linked")),
            ("Boats.vbp", "Name=\"Boats\"\r\nForm=Board.frm\r\n"), ("Board.frm", Form("Board")));
        var before = FilesOf(fileSystem);
        fileSystem.StartNoting();

        var (exitCode, errors) = await PortAsync(fileSystem, given);

        Assert.AreEqual(1, exitCode);
        StringAssert.Contains(errors.Single(), link);
        CollectionAssert.AreEqual(before, FilesOf(fileSystem));
        fileSystem.AssertNothingLeft();
    }

    // two modules of one name are none (MS-VBAL §4.2): what uses the form cannot be told.
    [TestMethod]
    public async Task AProjectWithAModuleThatIsRefused_PortsNothing_AndSaysWhy()
    {
        var fileSystem = Files((".rdproj", Project("\"Board.frm\", \"A.bas\", \"B.bas\"")), ("Board.frm", Form("Board")),
            ("A.bas", "Attribute VB_Name = \"Main\"\r\n"), ("B.bas", "Attribute VB_Name = \"Main\"\r\n"));
        var before = FilesOf(fileSystem);

        var (exitCode, errors) = await PortAsync(fileSystem, "Board.frm");

        Assert.AreEqual(1, exitCode);
        Assert.IsNotEmpty(errors);
        StringAssert.StartsWith(errors[0], "Main:");
        CollectionAssert.AreEqual(before, FilesOf(fileSystem));
    }
}
