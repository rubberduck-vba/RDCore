using System.IO.Abstractions.TestingHelpers;
using RDCore.Parsing;
using RDCore.SDK.Client;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Symbols;
using RDCore.Tests.Cli;
using RDCore.Tests.Runtime.Libraries;
using Companioned = (string File, string Source, System.ReadOnlyMemory<byte> Companion);

namespace RDCore.Tests.Symbols;

/// <summary>
/// The code that has another meaning once a form is ported to RDForms (<see cref="FormPorter"/>): a member, a type, a ProgID or an event handler that the port
/// map has another name, value or unit for, however the code reaches it, in the form's module or in another that may use the form. It is rewritten where what it
/// is of is shown to be the form's, and stays with a warning elsewhere. The same names stand when they are bound to something else.
/// </summary>
[TestClass]
public sealed class FormPortCodeTests
{
    private static readonly Uri Root = new("file://rdcore-test");

    internal static Uri ModuleOf(string name) => SymbolUri.Module(Root, name);

    // what the port reads of a UserForm whose ListBox List1 has the given MultiSelect: which map rows' NeverRaisedWhen hold for its controls.
    internal static Func<string, RDCore.Forms.Porting.EventSuppression, bool> SuppressionsOfAList1(RDCore.Forms.Model.ListBoxMultiSelect multiSelect)
    {
        var root = new RDCore.Forms.Model.ComponentInstance(RDCore.Forms.Model.ComponentClasses.Form, "Dialog");
        new RDCore.Forms.Model.ComponentInstance(RDCore.Forms.Model.ComponentClasses.ListBox, "List1").Set(RDCore.Forms.Model.Properties.MultiSelect, multiSelect).SetContainer(root);
        return FormPorter.SuppressionsOf(new RDCore.Forms.Model.FormDefinition(root));
    }

    private static string Lines(params string[] lines) => string.Join("\r\n", lines) + "\r\n";

    // the VB library a VB6 project sees, and the one a VBA project's UserForm reference gives it.
    private static readonly Lazy<IReadOnlyList<Symbol>> Libraries = new(() => LibrariesOf(new RDCoreReference { Name = "MSForms" }));

    private static IReadOnlyList<Symbol> LibrariesOf(params RDCoreReference[] references) => [.. new LibrarySymbolProvider(Root,
        LibrarySymbolProvider.Load(ShippedLibrariesTests.Platform, references, SupportedLanguages.VB6), true).ProvideSymbols()];

    // the modules of a project, by their file names, and what their names are bound to.
    internal static (WorkspaceComposition Composition, IReadOnlyList<ParsedModule> Modules) Compose(params (string File, string Source)[] files)
        => Compose([.. files.Select(file => (file.File, file.Source, ReadOnlyMemory<byte>.Empty))]);

    // designers gives a file the designer its parse has, in place of the one its text and companion declare; project is the project's name, and libraries what
    // it sees in place of Libraries.
    internal static (WorkspaceComposition Composition, IReadOnlyList<ParsedModule> Modules) Compose(
        IReadOnlyList<(string File, string Source, ReadOnlyMemory<byte> Companion)> files, Func<string, FormDescriptor?>? designers = null, string? project = null,
        IReadOnlyList<Symbol>? libraries = null)
    {
        var modules = files.SelectMany(file =>
        {
            var uri = new Uri(Path.Combine(Path.GetTempPath(), "rdcore-form-porter", file.File));
            var parse = new ModuleParser().Parse(uri, file.Source) with
            {
                Designer = designers?.Invoke(file.File) ?? FormDesigner.Read(file.File, file.Source, file.Companion, out _),
            };
            return parse.SyntaxTree is null
                ? []
                : ParsedModules.Of(Root, uri, parse, Path.GetFileNameWithoutExtension(file.File), ModuleKinds.Of(null, file.Source, file.File));
        }).ToArray();
        return (WorkspaceSymbolResolver.ComposeWithScopes(Root, modules.Select(module => (module.Uri, module.Kind, module.Parse)), new IntrinsicSymbolResolver(),
            true, project, libraries: libraries ?? Libraries.Value), modules);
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
        "   Begin VB.ComboBox Combo1 ",
        "      Height          =   330",
        "   End",
        "   Begin VB.ListBox List1 ",
        "      Height          =   330",
        "   End",
        "   Begin VB.OptionButton Opt ",
        "      Index           =   0",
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

    private static FormPort Port(string form, params (string File, string Source)[] files)
    {
        var (composition, modules) = Compose(files);
        var file = new Uri(Path.Combine(Path.GetTempPath(), "rdcore-form-porter", $"{form}.frm"));
        return FormPorter.Port(
            new FormPortRequest(ModuleOf(form), file, files.Single(each => each.File == $"{form}.frm").Source, false, _ => false, null), composition, modules);
    }

    private static readonly string Folder = Path.Combine(Path.GetTempPath(), "rdcore-form-porter");

    private static IReadOnlyList<Companioned> WithoutCompanions(IEnumerable<(string File, string Source)> files)
        => [.. files.Select(file => (file.File, file.Source, ReadOnlyMemory<byte>.Empty))];

    // the port of a form that is not refused, and the files it leaves.
    private static async Task<(FormPort Port, MockFileSystem Files)> Ported(string form, IReadOnlyList<Companioned> files)
    {
        var (composition, modules) = Compose(files);
        var frm = files.Single(each => each.File == $"{form}.frm");
        var port = FormPorter.Port(new FormPortRequest(ModuleOf(form), new Uri(Path.Combine(Folder, frm.File)), frm.Source, false, _ => false,
            frm.Companion.IsEmpty ? null : frm.Companion.ToArray()), composition, modules);
        Assert.IsFalse(port.IsRefused, port.Refusal?.Message);
        var fileSystem = new MockFileSystem(files.ToDictionary(file => Path.Combine(Folder, file.File), file => new MockFileData(file.Source)));
        foreach (var companion in files.Where(file => !file.Companion.IsEmpty))
        {
            fileSystem.AddFile(Path.Combine(Folder, Path.ChangeExtension(companion.File, ".frx")), new MockFileData(companion.Companion.ToArray()));
        }

        var applied = await new WorkspaceEditFiles(fileSystem, ModuleFileText.DefaultAnsiCodePage).ApplyAsync(port.Edit, _ => null, CancellationToken.None);
        Assert.IsTrue(applied.Applied, applied.FailureReason);
        return (port, fileSystem);
    }

    // the effect a warning about the code starts with; none for any other finding.
    private static FormCodeEffect? EffectOf(RefactorNotice finding)
        => Enum.GetValues<FormCodeEffect>()
            .Where(effect => finding.Message.StartsWith(FormPorter.Format($"Effect{effect}", string.Empty), StringComparison.Ordinal))
            .Select(effect => (FormCodeEffect?)effect).SingleOrDefault();

    // each warning about the code, in order: what the line does, the reason, and the line the warning is at, as the port leaves it.
    private static async Task<string> WarnedFor(string form, IReadOnlyList<Companioned> files)
    {
        var (port, ported) = await Ported(form, files);
        return string.Join(", ", port.Findings.Where(finding => EffectOf(finding) is not null).Select(warning =>
        {
            var at = warning.Location!.Value;
            var reason = warning.Code.Split('.')[1];
            var line = ported.File.ReadAllLines(at.Uri.LocalPath)[at.Range.Start.Line].Trim();
            return $"{EffectOf(warning)} {char.ToUpperInvariant(reason[0])}{reason[1..]}: {line}";
        }));
    }

    private static Task<string> WarnedFor(string form, params (string File, string Source)[] files) => WarnedFor(form, WithoutCompanions(files));

    // the statements between the header of Run and its end, in the files the port leaves.
    private static async Task<string> Rewritten(string form, string module, params (string File, string Source)[] files)
    {
        var (_, fileSystem) = await Ported(form, WithoutCompanions(files));
        var lines = fileSystem.File.ReadAllText(Path.Combine(Folder, module)).Split("\r\n").ToList();
        var start = lines.FindIndex(line => line.StartsWith("Public Sub Run(", StringComparison.Ordinal)) + 1;
        return string.Join(" | ", lines.Skip(start).TakeWhile(line => line != "End Sub"));
    }

    private static Task<string> RewrittenInBoard(string statements, params string[] more)
        => Rewritten("Board", "Board.rdform", ("Board.frm", Board([.. Procedure(statements), .. more])));

    // a position or a size is in twips for a VB6 form's code and in pixels for an RDForms form's, whichever way the code reaches the control.
    [TestMethod]
    [DataRow("cmdOK.Left = n", "cmdOK.Left = n / 15")]
    [DataRow("n = Me.cmdOK.Top", "n = CSng(Me.cmdOK.Top * 15)")]
    [DataRow("Cell(0).Width = n", "Cell(0).Width = n / 15")]
    [DataRow("Left = n", "Left = n / 15")]
    [DataRow("n = Width", "n = CSng(Width * 15)")]
    [DataRow("Me!cmdOK.Left = n", "Me!cmdOK.Left = n / 15")]
    [DataRow("Me.Controls(0).Left = n", "Me.Controls(0).Left = n / 15")]
    [DataRow("With Cell(0) | .Left = .Top + n | End With", "With Cell(0) | .Left = (CSng(.Top * 15) + n) / 15 | End With")]
    [DataRow("With Me | With .cmdOK | .Left = n | End With | End With", "With Me | With .cmdOK | .Left = n / 15 | End With | End With")]
    [DataRow("Dim c As VB.Label | Set c = Cell(0) | c.Left = n", "Dim c As RDForms.Label | Set c = Cell(0) | c.Left = n / 15")]
    [DataRow("Dim c As Object | Set c = cmdOK | c.Left = n", "Dim c As Object | Set c = cmdOK | c.Left = n / 15")]
    [DataRow("Dim c As Object | For Each c In Me.Controls | c.Left = n | Next", "Dim c As Object | For Each c In Me.Controls | c.Left = n / 15 | Next")]
    public async Task APositionOrASize_IsConverted(string statements, string written) => Assert.AreEqual(written, await RewrittenInBoard(statements));

    // how the conversion is written: a literal gives a literal, a division takes the factor, a copy stands, and what an operation needs is in parentheses.
    [TestMethod]
    [DataRow("120", "8")]
    [DataRow("36", "2.4")]
    [DataRow("100", "100 / 15")]
    [DataRow("-n", "(-n) / 15")]
    [DataRow("n + 1", "(n + 1) / 15")]
    [DataRow("(n + 1)", "((n + 1)) / 15")]
    [DataRow("n * 20", "n * 20 / 15")]
    [DataRow("(n - 1) / 2", "(n - 1) / 30")]
    [DataRow("1200 / n", "1200 / (n * 15#)")]
    [DataRow("1200 / (n + 1)", "1200 / (((n + 1)) * 15#)")]
    [DataRow("n \\ 2", "(n \\ 2) / 15")]
    [DataRow("Cell(0).Left", "Cell(0).Left")]
    [DataRow("cmdOK.Left", "cmdOK.Left")]
    [DataRow("cmdOK.Left + Cell(n).Left", "(CSng(cmdOK.Left * 15) + CSng(Cell(n).Left * 15)) / 15")]
    [DataRow("(ScaleWidth - cmdOK.Width) / 2", "(ScaleWidth - CSng(cmdOK.Width * 15)) / 30")]
    public async Task ALengthGiven_IsWritten(string value, string written)
        => Assert.AreEqual($"cmdOK.Left = {written}", await RewrittenInBoard($"cmdOK.Left = {value}"));

    [TestMethod]
    [DataRow("cmdOK.Move 150", "cmdOK.Move 10")]
    [DataRow("cmdOK.Move n, , n * 2", "cmdOK.Move n / 15, , n * 2 / 15")]
    [DataRow("cmdOK.Move Height:=n, Left:=150", "cmdOK.Move Height:=n / 15, Left:=10")]
    [DataRow("Call cmdOK.Move(n, Cell(0).Top)", "Call cmdOK.Move(n / 15, Cell(0).Top)")]
    [DataRow("Me.Move 150, 150", "Me.Move 10, 10")]
    public async Task MovesArguments_AreConverted(string statement, string written) => Assert.AreEqual(written, await RewrittenInBoard(statement));

    // an Object parameter is given only the form's own controls when the procedure is private and each call of it passes one.
    [TestMethod]
    [DataRow("Place cmdOK, 5", "Private Sub Place(ByVal target As Object, ByVal edge As Long)", "")]
    [DataRow("Through cmdOK, 5", "Private Sub Place(ByVal target As Object, ByVal edge As Long)", "")]
    [DataRow("Place ctl, 5", "Private Sub Place(ByVal target As Object, ByVal edge As Long)", "AnotherResult LengthGiven: target.Left = edge")]
    [DataRow("Place cmdOK, 5", "Public Sub Place(ByVal target As Object, ByVal edge As Long)", "AnotherResult LengthGiven: target.Left = edge")]
    [DataRow("Place cmdOK, 5", "Private Sub Place(ByRef target As Object, ByVal edge As Long)", "AnotherResult LengthGiven: target.Left = edge")]
    [DataRow("Debug.Print 1", "Private Sub Place(ByVal target As Object, ByVal edge As Long)", "AnotherResult LengthGiven: target.Left = edge",
        DisplayName = "never called")]
    public async Task AParameterOfAPrivateProcedure_IsTheForms_WhenEachCallGivesItOne(string call, string header, string warned)
    {
        string[] code = [.. Procedure(call), header, "    target.Left = edge", "End Sub", .. call.StartsWith("Through", StringComparison.Ordinal)
            ? new[] { "Private Sub Through(ByVal target As Object, ByVal edge As Long)", "    Place target, edge", "End Sub" } : []];

        Assert.AreEqual(warned, await WarnedFor("Board", ("Board.frm", Board(code))));
    }

    // a call's arguments are matched to the parameters the procedure writes: a class module's implicit Me is not one of them.
    [TestMethod]
    [DataRow("A cmdOK, 5", "Private Sub A(ByVal t As Object, ByVal e As Long) | B t, e | End Sub | Private Sub B(ByVal t As Object, ByVal e As Long) | C t, e | End Sub"
        + " | Private Sub C(ByVal t As Object, ByVal e As Long) | t.Left = e | End Sub", "", DisplayName = "three procedures")]
    [DataRow("A 5, cmdOK", "Private Sub A(ByVal e As Long, ByVal t As Object) | B e, t | End Sub | Private Sub B(ByVal e As Long, ByVal t As Object) | t.Left = e | End Sub",
        "", DisplayName = "the object in second place")]
    [DataRow("A cmdOK", "Private Sub A(ByVal t As Object) | t.Left = 5 | B 5, t | End Sub | Private Sub B(ByVal e As Long, ByRef t As Object) | Debug.Print e | End Sub",
        "AnotherResult LengthGiven: t.Left = 5", DisplayName = "a ByRef parameter after a ByVal one")]
    [DataRow("A cmdOK", "Private Sub A(ByVal t As Object) | t.Left = 5 | B t, 5 | End Sub | Private Sub B(ByRef t As Object, ByVal e As Long) | Debug.Print e | End Sub",
        "AnotherResult LengthGiven: t.Left = 5", DisplayName = "a ByRef parameter before a ByVal one")]
    [DataRow("A cmdOK", "Private Sub A(ByVal t As Object) | t.Left = 5 | B t:=t | End Sub | Private Sub B(ByVal t As Object) | Debug.Print 1 | End Sub",
        "AnotherResult LengthGiven: t.Left = 5", DisplayName = "an object given by name")]
    [DataRow("A cmdOK", "Private Sub A(ByVal t As Object) | Dim result As VB.Label | Set result = Cell(0) | B result, 5 | End Sub"
        + " | Private Sub B(ByVal t As Object, ByVal e As Long) | t.Left = e | End Sub", "", DisplayName = "a local of a class of the library")]
    public async Task AnObjectPassedOn_IsTheForms_WhenEachProcedureTakesItByValue(string call, string procedures, string warned)
        => Assert.AreEqual(warned, await WarnedFor("Board", ("Board.frm", Board([.. Procedure(call), .. procedures.Split(" | ")]))));

    // a procedure of a standard module has no implicit Me: its first parameter is the first argument.
    [TestMethod]
    [DataRow("ByVal", "")]
    [DataRow("ByRef", "AnotherResult LengthGiven: t.Left = 5")]
    public async Task AnObjectPassedToAStandardModule_IsTheForms_OnlyWhenItIsGivenByValue(string passing, string warned)
        => Assert.AreEqual(warned, await WarnedFor("Board", ("Board.frm", Board(Procedure("A cmdOK").Concat(
                ["Private Sub A(ByVal t As Object)", "    t.Left = 5", "    Helpers.Keep t", "End Sub"]).ToArray())),
            ("Helpers.bas", Lines("Attribute VB_Name = \"Helpers\"", "Option Explicit", $"Public Sub Keep({passing} t As Object)", "    Debug.Print 1", "End Sub"))));

    [TestMethod]
    [DataRow("ctl.Left = 5", "AnotherResult LengthGiven: ctl.Left = 5")]
    [DataRow("n = ctl.Left", "AnotherResult LengthRead: n = ctl.Left")]
    [DataRow("ctl.Move 5, 6", "AnotherResult LengthGiven: ctl.Move 5, 6")]
    [DataRow("With ctl | .Left = 5 | End With", "AnotherResult LengthGiven: .Left = 5")]
    [DataRow("With ctl | !cmdOK.Left = 5 | End With", "AnotherResult LengthGiven: !cmdOK.Left = 5")]
    [DataRow("Dim c As Object | Set c = cmdOK | Set c = ctl | c.Left = 5", "AnotherResult LengthGiven: c.Left = 5")]
    public async Task APositionOfWhatMayNotBeTheForms_StaysAsItIs_WithAWarning(string statements, string warned)
        => Assert.AreEqual(warned, await WarnedFor("Board", ("Board.frm", Board(Procedure(statements)))));

    // each access is converted alone: every number of the code stays in twips, so a wrong one passes only through the access that has the warning, whose text
    // is the code that puts it right.
    [TestMethod]
    [DataRow("ctl.Left = cmdOK.Left + 120", "ctl.Left = CSng(cmdOK.Left * 15) + 120", "(value) / 15")]
    [DataRow("cmdOK.Left = ctl.Left", "cmdOK.Left = ctl.Left / 15", "ctl.Left * 15")]
    [DataRow("With ctl | cmdOK.Left = .Left | End With", "With ctl | cmdOK.Left = .Left / 15 | End With", " .Left * 15")]
    [DataRow("n = cmdOK.Left | ctl.Width = n", "n = CSng(cmdOK.Left * 15) | ctl.Width = n", "(value) / 15")]
    public async Task ALengthOfAnUnknownObject_StaysAlone(string statements, string written, string advice)
    {
        (string, string) form = ("Board.frm", Board(Procedure(statements)));

        Assert.AreEqual(written, await Rewritten("Board", "Board.rdform", form));
        var warning = Port("Board", form).Findings.Single(finding => EffectOf(finding) is not null);
        StringAssert.Contains(warning.Message, advice.Replace("(value)", FormPorter.Format("AValue")));
    }

    // VB's Screen and Printer have a Width and a Height in twips, which no port changes: only the form's own length is converted beside them.
    [TestMethod]
    [DataRow("Board.rdform", "n = Screen.Width", "n = Screen.Width")]
    [DataRow("Board.rdform", "n = Printer.Height", "n = Printer.Height")]
    [DataRow("Board.rdform", "With Screen | n = .Width | End With", "With Screen | n = .Width | End With")]
    [DataRow("Board.rdform", "Me.Left = (Screen.Width - Me.Width) / 2", "Me.Left = (Screen.Width - CSng(Me.Width * 15)) / 30")]
    [DataRow("Board.rdform", "Me.Left = Screen.Width", "Me.Left = Screen.Width / 15")]
    [DataRow("Helpers.bas", "n = Screen.Width", "n = Screen.Width")]
    [DataRow("Helpers.bas", "n = Printer.Width", "n = Printer.Width")]
    [DataRow("Helpers.bas", "Board.Left = (Screen.Width - Board.Width) / 2", "Board.Left = (Screen.Width - CSng(Board.Width * 15)) / 30")]
    public async Task ALengthOfTheScreen_StaysInTwips_WithNoWarning(string module, string statements, string written)
    {
        (string, string)[] files =
        [
            ("Board.frm", Board(module == "Board.rdform" ? Procedure(statements) : [])),
            ("Helpers.bas", Lines(["Attribute VB_Name = \"Helpers\"", "Option Explicit", .. module == "Helpers.bas" ? Procedure(statements) : []])),
        ];

        Assert.AreEqual(written, await Rewritten("Board", module, files));
        Assert.AreEqual(string.Empty, await WarnedFor("Board", files));
    }

    // a string names a member as the code does, and has the member's own warning; a computed one may name any.
    [TestMethod]
    [DataRow("CallByName cmdOK, \"Left\", VbLet, 5", "AnotherResult LengthGiven: CallByName cmdOK, \"Left\", VbLet, 5")]
    [DataRow("n = CallByName(ctl, \"Left\", VbGet)", "AnotherResult LengthRead: n = CallByName(ctl, \"Left\", VbGet)")]
    [DataRow("CallByName Check1, \"Value\", VbLet, 1", "AnotherResult Values: CallByName Check1, \"Value\", VbLet, 1")]
    [DataRow("CallByName ctl, \"Value\", VbLet, 1", "AnotherResult OfAClass: CallByName ctl, \"Value\", VbLet, 1")]
    [DataRow("CallByName Option1, \"Value\", VbLet, True", "")]
    [DataRow("CallByName cmdOK, s, VbLet, 5", "AnotherResult ComputedName: CallByName cmdOK, s, VbLet, 5")]
    [DataRow("Dim w As Widget | CallByName w, s, VbLet, 5", "")]
    public async Task AMemberCalledByName_HasAWarning_WhereRDFormsDoesItDifferently(string statements, string warned)
        => Assert.AreEqual(warned, await WarnedFor("Board", ("Board.frm", Board(Procedure(statements))), ("Widget.cls", Widget)));

    // a control's length is in its container's scale: where the code gives one another, the factor is not known. The form's own are in twips in every scale.
    [TestMethod]
    [DataRow("ScaleMode = vbPixels | cmdOK.Left = 5", "AnotherResult Scale: cmdOK.Left = 5")]
    [DataRow("Scale (0, 0)-(10, 10) | cmdOK.Left = 5", "AnotherResult Scale: cmdOK.Left = 5")]
    [DataRow("ScaleMode = vbPixels | cmdOK.Left = Cell(0).Left", "")]
    [DataRow("ScaleMode = vbPixels | ctl.Left = 5", "AnotherResult LengthInAScale: ctl.Left = 5")]
    [DataRow("ScaleMode = vbPixels | Me.Left = 5", "")]
    [DataRow("ScaleMode = vbPixels", "")]
    public async Task AChangeOfScale_LeavesTheLengthsOfTheControls_WithAWarning(string statements, string warned)
        => Assert.AreEqual(warned, await WarnedFor("Board", ("Board.frm", Board(Procedure(statements)))));

    // RDForms' lengths are in pixels: a control's stand where the form's scale is. A Frame has no scale of its own, and holds its controls in twips.
    [TestMethod]
    [DataRow("3", false, "cmdOK.Left = 5", "cmdOK.Left = 5", "")]
    [DataRow("3", false, "Me.Left = 30", "Me.Left = 2", "")]
    [DataRow("3", false, "cmdOK.Width = Me.Width", "cmdOK.Width = CSng(Me.Width * 15)", "")]
    [DataRow("3", false, "Me.Width = cmdOK.Width", "Me.Width = cmdOK.Width / 15", "")]
    [DataRow("3", true, "cmdOK.Left = 5", "cmdOK.Left = 5", "AnotherResult Scale: cmdOK.Left = 5")]
    [DataRow("4", false, "cmdOK.Left = 5", "cmdOK.Left = 5", "AnotherResult Scale: cmdOK.Left = 5")]
    [DataRow("4", false, "Me.Left = 30", "Me.Left = 2", "")]
    public async Task AFormDesignedInAnotherScale_KeepsTheLengthsOfItsControls(string scaleMode, bool framed, string statements, string written, string warned)
    {
        const string Before = "   Begin VB.TextBox Text1 ";
        var form = Board(Procedure(statements)).Replace("   Caption         =   \"Board\"", $"   ScaleMode       =   {scaleMode}");
        form = framed ? form.Replace(Before, Lines("   Begin VB.Frame Frame1 ", "      Height          =   330", "      Begin VB.Label Inside ",
            "         Height          =   330", "      End", "   End") + Before) : form;

        Assert.AreEqual(written, await Rewritten("Board", "Board.rdform", ("Board.frm", form)));
        Assert.AreEqual(warned, await WarnedFor("Board", ("Board.frm", form)));
    }

    // a value RDForms writes otherwise: a CheckBox's is True, False or Null, and is the control's own when the code names the control for it.
    [TestMethod]
    [DataRow("Check1.Value = 1", "AnotherResult Values: Check1.Value = 1")]
    [DataRow("Check1 = 1", "AnotherResult Values: Check1 = 1")]
    [DataRow("n = Me.Check1", "AnotherResult Values: n = Me.Check1")]
    [DataRow("Many(0) = 1", "AnotherResult Values: Many(0) = 1")]
    [DataRow("Me!Check1 = 1", "AnotherResult Values: Me!Check1 = 1")]
    [DataRow("Me.Controls(\"Check1\") = 1", "AnotherResult Values: Me.Controls(\"Check1\") = 1")]
    [DataRow("ctl.Value = 1", "AnotherResult OfAClass: ctl.Value = 1")]
    [DataRow("With ctl | !Check1 = 1 | End With", "AnotherResult OfAClass: !Check1 = 1")]
    [DataRow("s = CStr(Check1)", "AnotherResult Values: s = CStr(Check1)")]
    [DataRow("Run Check1, n, s", "")]
    [DataRow("Image1.Stretch = True", "Fails RenamedValues: Image1.Stretch = True")]
    public async Task AValueRDFormsWritesOtherwise_StaysAsItIs_WithAWarning(string statements, string warned)
        => Assert.AreEqual(warned, await WarnedFor("Board", ("Board.frm", Board(Procedure(statements)))));

    // the texts say what to write from the map's row: its values, its name in RDForms, and the class it is of where the object is not known.
    [TestMethod]
    [DataRow("Check1.Value = 1", "Value|0 = False, 1 = True, 2 = Null")]
    [DataRow("Image1.Stretch = True", "Stretch|PictureSizeMode|False = 0, True = 1")]
    [DataRow("ctl.Stretch = True", " Image|Stretch|PictureSizeMode|False = 0, True = 1")]
    public void AWarning_SaysWhatRDFormsHas(string statement, string said)
    {
        var warning = Port("Board", ("Board.frm", Board(Procedure(statement)))).Findings.Single(finding => EffectOf(finding) is not null);

        foreach (var text in said.Split('|'))
        {
            StringAssert.Contains(warning.Message, text);
        }
    }

    [TestMethod]
    [DataRow("Dim x As VB.Label", "Dim x As RDForms.Label")]
    [DataRow("Dim x As TextBox, y As Long", "Dim x As RDForms.TextBox, y As Long")]
    [DataRow("If TypeOf ctl Is CheckBox Then n = 1", "If TypeOf ctl Is RDForms.CheckBox Then n = 1")]
    [DataRow("If TypeOf ctl Is VB.CheckBox Then n = 1", "If TypeOf ctl Is RDForms.CheckBox Then n = 1")]
    [DataRow("Me.Controls.Add \"VB.Label\", \"x\"", "Me.Controls.Add \"RDForms.Label\", \"x\"")]
    [DataRow("Me.Controls.Add s, \"x\"", "Me.Controls.Add s, \"x\"")]
    [DataRow("s = \"VB.Label\"", "s = \"VB.Label\"")]
    public async Task AClassOfTheLibrary_IsRDForms(string statements, string written) => Assert.AreEqual(written, await RewrittenInBoard(statements));

    [TestMethod]
    [DataRow("Private Sub cmdOK_MouseMove(Button As Integer, Shift As Integer, X As Single, Y As Single)", "")]
    [DataRow("Private Sub Form_MouseDown(Button As Integer, Shift As Integer, X As Single, Y As Single)", "")]
    [DataRow("Public Sub Text1_DblClick()", "Fails HandlerParameters: Public Sub Text1_DblClick()")]
    [DataRow("Private Sub Form_DblClick()", "")]
    [DataRow("Private Sub Check1_DblClick()", "")]
    [DataRow("Private Sub cmdOK_Click()", "")]
    [DataRow("Private Sub Form_Load()", "")]
    [DataRow("Private Sub Form_QueryUnload(Cancel As Integer, UnloadMode As Integer)", "")]
    [DataRow("Private Sub Nobody_MouseMove()", "")]
    [DataRow("Private Sub Text1_OLECompleteDrag(Effect As Long)", "")]
    public async Task AHandlerOfAnEventWithOtherParameters_StaysAsItIs_WithAWarning_AndAnyOtherHasNone(string header, string warned)
        => Assert.AreEqual(warned, await WarnedFor("Board", ("Board.frm", Board(header, "End Sub"))));

    // RDForms' controls give DblClick a Cancel that VB6's do not: the port writes it. A Cancel of another object or of another handler is not in reach.
    [TestMethod]
    [DataRow("Private Sub Text1_DblClick() ' twice | End Sub", "Private Sub Text1_DblClick(Cancel As Boolean) ' twice | End Sub")]
    [DataRow("Private Sub Cell_DblClick(Index As Integer) | End Sub", "Private Sub Cell_DblClick(Index As Integer, Cancel As Boolean) | End Sub")]
    [DataRow("Private Sub Text1_DblClick() |     cmdOK.Cancel = True | End Sub | Private Sub Form_Unload(Cancel As Integer) |     Cancel = 1 | End Sub",
        "Private Sub Text1_DblClick(Cancel As Boolean) |     cmdOK.Cancel = True | End Sub | Private Sub Form_Unload(Cancel As Integer) |     Cancel = 1 | End Sub")]
    public async Task ADblClickHandler_TakesCancel(string code, string written)
    {
        Assert.AreEqual(written, await BoardAfterPort(code));
        Assert.AreEqual(string.Empty, await WarnedFor("Board", ("Board.frm", Board(code.Split(" | ")))));
    }

    [TestMethod]
    [DataRow("Private Sub Text1_DblClick() |     Cancel = True | End Sub", DisplayName = "a Cancel of another module, or of none")]
    [DataRow("Private Sub Text1_DblClick() |     Dim Cancel As Long | End Sub")]
    [DataRow("Private Sub Text1_DblClick() |     Const Cancel As Long = 1 | End Sub")]
    [DataRow("Private Cancel As Long | Private Sub Text1_DblClick() | End Sub")]
    [DataRow("Private Sub Text1_DblClick() | End Sub | Private Sub Twice() |     Text1_DblClick | End Sub", DisplayName = "called by its name")]
    [DataRow("Private Sub Text1_DblClick() | End Sub | Private Sub Twice() |     Me.Text1_DblClick | End Sub", DisplayName = "called through Me")]
    public async Task ADblClickHandler_ThatCannotTakeCancel_StaysAsItIs_WithAWarning(string code)
    {
        var header = code.Split(" | ").Single(line => line.Contains("Sub Text1_DblClick", StringComparison.Ordinal));

        Assert.AreEqual(code, await BoardAfterPort(code));
        Assert.AreEqual($"Fails HandlerParameters: {header}", await WarnedFor("Board", ("Board.frm", Board(code.Split(" | ")))));
    }

    // the header to write, the index of a control array's element first.
    [TestMethod]
    [DataRow("Public Sub Text1_DblClick()", "Private Sub Text1_DblClick(Cancel As Boolean)")]
    [DataRow("Public Sub Cell_DblClick(Index As Integer)", "Private Sub Cell_DblClick(Index As Integer, Cancel As Boolean)")]
    public void AWarningOfAHandlersParameters_HasTheHeaderToWrite(string header, string written)
        => StringAssert.Contains(
            Port("Board", ("Board.frm", Board(header, "End Sub"))).Findings.Single(finding => EffectOf(finding) is not null).Message, $" {written}.");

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
    [DataRow("Me.Show | Show | Board.Show", DisplayName = "a VB6 form is shown modeless too")]
    public async Task CodeThatMeansTheSameWithRDForms_RefusesNothing(string statements)
        => Assert.AreEqual(statements, await Rewritten("Board", "Board.rdform",
            ("Board.frm", Board(["Private Type Rect", "    Left As Long", "End Type", .. Procedure(statements)])), ("Widget.cls", Widget), ("Shape.cls", Widget.Replace("Widget", "Shape"))));

    [TestMethod]
    [DataRow("Board.Left = n", "Board.Left = n / 15")]
    [DataRow("n = Board.cmdOK.Left", "n = CSng(Board.cmdOK.Left * 15)")]
    [DataRow("With Board.cmdOK | .Left = n | End With", "With Board.cmdOK | .Left = n / 15 | End With")]
    [DataRow("Dim b As Board | Set b = New Board | n = CLng(b.Cell(0).Left)", "Dim b As Board | Set b = New Board | n = CLng(CSng(b.Cell(0).Left * 15))")]
    public async Task CodeOfAnotherModule_IsRewritten_WhereItIsOfTheForm(string statements, string written)
        => Assert.AreEqual(written, await Rewritten("Board", "Helpers.bas", ("Board.frm", Board()),
            ("Helpers.bas", Lines(["Attribute VB_Name = \"Helpers\"", "Option Explicit", .. Procedure(statements)]))));

    [TestMethod]
    [DataRow("ctl.Left = 5", "AnotherResult LengthGiven: ctl.Left = 5")]
    [DataRow("Other.Left = ctl.Left", "AnotherResult LengthRead: Other.Left = ctl.Left")]
    public async Task ALengthInAnotherModule_StaysAsItIs_WithAWarning_WhereItMayBeOfTheForm(string statements, string warned)
        => Assert.AreEqual(warned, await WarnedFor("Board", ("Board.frm", Board()), ("Other.frm", Other()),
            ("Helpers.bas", Lines(["Attribute VB_Name = \"Helpers\"", "Option Explicit", .. Procedure(statements)]))));

    [TestMethod]
    [DataRow("Board.Check1 = 1", "AnotherResult Values: Board.Check1 = 1")]
    [DataRow("Dim t As VB.TextBox", "Fails ClassOfAControl: Dim t As VB.TextBox")]
    [DataRow("Dim f As VB.Form", "Fails ClassOfTheForm: Dim f As VB.Form")]
    [DataRow("If TypeOf ctl Is VB.TextBox Then n = 1", "AnotherResult ClassOfAControl: If TypeOf ctl Is VB.TextBox Then n = 1")]
    [DataRow("Other.Left = 5", "")]
    [DataRow("Other.Text2.Left = 5", "")]
    [DataRow("Other.Text3(0).Left = 5", "")]
    [DataRow("With Other | With ctl.Item(.Left) | End With | End With", "")]
    [DataRow("With Other | .Left = 5 | .Text2.Top = 5 | End With", "")]
    [DataRow("Dim o As Other | Set o = New Other | o.Left = 5", "")]
    [DataRow("Board.Show", "")]
    [DataRow("ctl.Show", "")]
    public async Task CodeOfAnotherModule_StaysAsItIs_WithAWarning_WhereItMayBeOfTheForm(string statements, string warned)
        => Assert.AreEqual(warned, await WarnedFor("Board", ("Board.frm", Board()), ("Other.frm", Other()),
            ("Helpers.bas", Lines(["Attribute VB_Name = \"Helpers\"", "Option Explicit", .. Procedure(statements)]))));

    [TestMethod]
    [DataRow("Left = 5 | Me.Top = 5 | Text2.Left = 5 | Me.Text2.Width = 5")]
    [DataRow("Dim t As VB.TextBox | Set t = Text2 | t.Left = 5")]
    [DataRow("Dim o As Object | Set o = Me.Controls(0) | o.Left = 5")]
    [DataRow("With Me.Controls.Add(\"VB.Label\", \"x\") | .Left = 5 | End With")]
    [DataRow("Place Text2")]
    [DataRow("Dim t As VB.TextBox | Set t = Text2 | Place t")]
    public async Task CodeOfAnotherForm_StandsForItself(string statements)
        => Assert.AreEqual(statements, await Rewritten("Board", "Other.frm", ("Board.frm", Board()), ("Other.frm", Other([.. Procedure(statements),
            .. statements.Contains("Place ", StringComparison.Ordinal) ? new[] { "Private Sub Place(ByVal target As Object)", "    target.Left = 5", "End Sub" } : []]))));

    [TestMethod]
    [DataRow("Dim t As VB.TextBox | Set t = ctl | t.Left = 5",
        "Fails ClassOfAControl: Dim t As VB.TextBox, AnotherResult LengthGiven: t.Left = 5")]
    [DataRow("Dim t As VB.CommandButton | Set t = Board.cmdOK | t.Left = 5",
        "Fails ClassOfAControl: Dim t As VB.CommandButton, AnotherResult LengthGiven: t.Left = 5")]
    public async Task CodeOfAnotherForm_StaysAsItIs_WithAWarning_WhereItMayHoldAControlOfTheForm(string statements, string warned)
        => Assert.AreEqual(warned, await WarnedFor("Board", ("Board.frm", Board()), ("Other.frm", Other(Procedure(statements)))));

    // a UserForm's own handlers are Form_'s in RDForms, under its names and with its parameters, which keep the names the code gives them; what calls one by
    // its name, or by Me's member of it, follows.
    [TestMethod]
    [DataRow("Private Sub UserForm_Initialize() | Beep | End Sub | Public Sub Reset() | UserForm_Initialize | Call Me.UserForm_Initialize | End Sub",
        "Private Sub Form_Initialize() | Beep | End Sub | Public Sub Reset() | Form_Initialize | Call Me.Form_Initialize | End Sub",
        DisplayName = "an event the map has no row for, and its calls")]
    [DataRow("Private Sub UserForm_MouseDown" + MouseParameters + " | If Button = 1 Then Debug.Print X | End Sub",
        "Private Sub Form_MouseDown" + RDFormsMouseParameters + " | If Button = 1 Then Debug.Print X / 20 | End Sub", DisplayName = "the mouse")]
    [DataRow("Private Sub UserForm_QueryClose(Cancel As Integer, CloseMode As Integer) | If CloseMode = vbFormControlMenu Then Cancel = True | End Sub",
        "Private Sub Form_QueryUnload(Cancel As Integer, CloseMode As Integer) | If CloseMode = vbFormControlMenu Then Cancel = True | End Sub",
        DisplayName = "an event of another name")]
    [DataRow("Private Sub UserForm_DblClick(ByVal Cancel As MSForms.ReturnBoolean) | Beep | End Sub",
        "Private Sub Form_DblClick() | Beep | End Sub", DisplayName = "the double click, which gives nothing")]
    [DataRow("Private Sub UserForm_Terminate() | End Sub | Private Sub UserForm_Activate() | End Sub | Private Sub UserForm_Deactivate() | End Sub"
        + " | Private Sub UserForm_Resize() | End Sub | Private Sub UserForm_Click() | End Sub",
        "Private Sub Form_Terminate() | End Sub | Private Sub Form_Activate() | End Sub | Private Sub Form_Deactivate() | End Sub"
        + " | Private Sub Form_Resize() | End Sub | Private Sub Form_Click() | End Sub", DisplayName = "each event with no parameters")]
    [DataRow("Private Sub UserForm_KeyPress(ByVal KeyAscii As MSForms.ReturnInteger) | End Sub | Private Sub UserForm_KeyUp(ByVal KeyCode As MSForms.ReturnInteger, "
        + "ByVal Shift As Integer) | End Sub", "Private Sub Form_KeyPress(KeyAscii As Integer) | End Sub | Private Sub Form_KeyUp(KeyCode As Integer, "
        + "Shift As Integer) | End Sub", DisplayName = "the other keys")]
    [DataRow("Private Sub UserForm_KeyDown(ByVal key As MSForms.ReturnInteger, _ |     ByVal Shift As Integer) | If key.Value = 27 And Shift = 0 Then key = 0 | End Sub",
        "Private Sub Form_KeyDown(key As Integer, _ |     Shift As Integer) | If key = 27 And Shift = 0 Then key = 0 | End Sub",
        DisplayName = "a key, in a header of two lines")]
    public async Task AUserFormsOwnHandler_BecomesTheRDFormsFormsHandler(string code, string ported)
    {
        Assert.AreEqual(ported, await CodeAfterPort("ExampleView", "ExampleView.rdform", [ExampleView(code)]));
        Assert.AreEqual(string.Empty, await WarnedFor("ExampleView", [ExampleView(code)]));
    }

    // a call from another module follows the handler. One that gives an object where RDForms' handler takes a value keeps the handler as it is.
    [TestMethod]
    [DataRow("Public Sub UserForm_Initialize()", "Dialog.UserForm_Initialize", "Dialog.Form_Initialize")]
    [DataRow("Public Sub UserForm_DblClick(ByVal Cancel As MSForms.ReturnBoolean)", "Dialog.UserForm_DblClick Nothing", "Dialog.UserForm_DblClick Nothing")]
    public async Task AUserFormsOwnHandler_CalledFromAnotherModule_IsCalledByItsNewName_WhereItMoves(string header, string statements, string written)
        => Assert.AreEqual(written, await Rewritten("Dialog", "Helpers.bas", ("Dialog.frm", UserForm(header, "End Sub")),
            ("Helpers.bas", Lines(["Attribute VB_Name = \"Helpers\"", "Option Explicit", .. Procedure(statements)]))));

    // the string names the other module's own procedure: only the one in the form's module has a warning.
    [TestMethod]
    public async Task AUserFormsOwnHandler_NamedByAString_HasNoWarning_InAModuleWithOneOfThatName()
    {
        const string logged = "Debug.Print \"UserForm_Initialize\"";
        string[] handler = ["Private Sub UserForm_Initialize()", logged, "End Sub"];

        Assert.AreEqual($"Fails HandlerRenamed: {logged}", await WarnedFor("Dialog", ("Dialog.frm", UserForm(handler)),
            ("Second.frm", UserForm(handler).Replace("Dialog", "Second"))));
    }

    [TestMethod]
    [DataRow("Private Sub UserForm_Activate() | Beep | End Sub | Private Sub Form_Activate() | End Sub",
        "NeverRuns HandlerNameTaken: Private Sub UserForm_Activate(), AnotherResult HandlerOfANewEvent: Private Sub Form_Activate()",
        DisplayName = "the new name is taken")]
    [DataRow("#If VBA7 Then | Private Sub UserForm_Activate() | Beep | End Sub | #Else | Private Sub UserForm_Activate() | End Sub | #End If",
        "NeverRuns HandlerOfTheForm: Private Sub UserForm_Activate(), NeverRuns HandlerOfTheForm: Private Sub UserForm_Activate()",
        DisplayName = "one in each branch of an #If")]
    [DataRow("Private Sub UserForm_DblClick(ByVal Cancel As MSForms.ReturnBoolean) | With Cancel | .Value = True | End With | End Sub",
        "NeverRuns HandlerOfTheForm: Private Sub UserForm_DblClick(ByVal Cancel As MSForms.ReturnBoolean)", DisplayName = "Cancel in a With block")]
    [DataRow("Private Sub UserForm_DblClick(ByVal Cancel As MSForms.ReturnBoolean) | Cancel = True | End Sub",
        "NeverRuns HandlerOfTheForm: Private Sub UserForm_DblClick(ByVal Cancel As MSForms.ReturnBoolean)", DisplayName = "Cancel assigned, which RDForms does not give")]
    [DataRow("Private Sub UserForm_MouseDown" + MouseParameters + " | If X < 0 Then X = 0 | End Sub",
        "NeverRuns HandlerOfTheForm: Private Sub UserForm_MouseDown" + MouseParameters, DisplayName = "X assigned")]
    public async Task AUserFormsOwnHandlerThePortCannotMove_StaysAsItIs_WithAWarning(string code, string warned)
    {
        Assert.AreEqual(warned, await WarnedFor("ExampleView", [ExampleView(code)]));
        Assert.AreEqual(code, await CodeAfterPort("ExampleView", "ExampleView.rdform", [ExampleView(code)]));
    }

    // an RDForms form's handlers are Form_'s: the warning has the header to write, or says that RDForms has no such event. A procedure that is no handler in a
    // UserForm has none.
    [TestMethod]
    [DataRow("UserForm_Scroll(ByVal ActionX As MSForms.fmScrollAction, ByVal ActionY As MSForms.fmScrollAction, ByVal RequestDx As Single, "
        + "ByVal RequestDy As Single, ByVal ActualDx As MSForms.ReturnSingle, ByVal ActualDy As MSForms.ReturnSingle)", "HandlerNoEvent", "UserForm_Scroll.")]
    [DataRow("UserForm_Zoom(Percent As Integer)", "HandlerNoEvent", "UserForm_Zoom.")]
    [DataRow("UserForm_Error(ByVal Number As Integer)", "HandlerNoEvent", "UserForm_Error.")]
    [DataRow("UserForm_AddControl(ByVal Control As MSForms.Control)", "HandlerNoEvent", "UserForm_AddControl.")]
    [DataRow("UserForm_BeforeDragOver(ByVal Cancel As MSForms.ReturnBoolean)", "HandlerNoEvent", "UserForm_BeforeDragOver.")]
    [DataRow("UserForm_Layout()", "HandlerNoEvent", "UserForm_Layout.")]
    [DataRow("UserForm_Refill()", null, "")]
    [DataRow("Anyone_KeyPress()", null, "")]
    public async Task AUserFormsOwnHandler_NeverRuns(string header, string? reason, string said)
    {
        (string, string)[] files = [("Dialog.frm", UserForm($"Private Sub {header}", "End Sub"))];

        Assert.AreEqual(reason is null ? string.Empty : $"NeverRuns {reason}: Private Sub {header}", await WarnedFor("Dialog", files));
        if (reason is not null)
        {
            StringAssert.EndsWith(Port("Dialog", files).Findings.Single(finding => EffectOf(finding) is not null).Message, said);
        }
    }

    // the handler that the warning says to write gets X and Y in twips, where the code expects points: the warning says that too, where the event has them, and
    // that the code which calls the handler gives it points.
    [TestMethod]
    [DataRow("UserForm_MouseDown" + MouseParameters, "X = 0", "NeverRuns HandlerOfTheForm", "Private Sub Form_MouseDown" + RDFormsMouseParameters + ".",
        "HandlerCoordinates")]
    [DataRow("UserForm_MouseMove" + MouseParameters, "Debug.Print X | End Sub | Public Sub Run() | UserForm_MouseMove 1, 0, 6, 6", "NeverRuns HandlerOfTheForm",
        "Private Sub Form_MouseMove" + RDFormsMouseParameters + ".", "HandlerCoordinatesCalled")]
    [DataRow("TextBox1_KeyPress(ByVal KeyAscii As MSForms.ReturnInteger)", "With KeyAscii | .Value = 0 | End With", "Fails HandlerParameters",
        "Private Sub TextBox1_KeyPress(KeyAscii As Integer).", null)]
    [DataRow("TextBox1_MouseMove" + MouseParameters, "Debug.Print X | End Sub | Public Sub Run() | TextBox1_MouseMove 1, 0, 6, 6",
        "AnotherResult HandlerCoordinatesCalled", "", "HandlerCoordinatesCalled")]
    [DataRow("TextBox1_MouseDown" + MouseParameters, "X = 0", "AnotherResult HandlerCoordinates", "",
        "HandlerCoordinates")]
    public async Task AWarningOfAHandlerToWrite_SaysThatXAndYChangeUnit_WhereItHasThem(string header, string statements, string warned, string written, string? said)
    {
        var form = ExampleView($"Private Sub {header} | {statements} | End Sub");
        var (port, _) = await Ported("ExampleView", [form]);

        Assert.AreEqual($"{warned}: Private Sub {header}", await WarnedFor("ExampleView", [form]));
        var message = port.Findings.Single(finding => EffectOf(finding) is not null).Message;
        StringAssert.Contains(message, written);
        if (said is null)
        {
            Assert.IsFalse(message.Contains("X / 20", StringComparison.Ordinal), message);
        }
        else
        {
            StringAssert.EndsWith(message, FormPorter.Format(said));
        }
    }

    // a UserForm's lengths are in points, and its classes, ProgIDs and members are MSForms'. What names no control of the form stands.
    [TestMethod]
    [DataRow("Set x = New MSForms.DataObject", "")]
    [DataRow("Dim d As MSForms.DataObject", "")]
    [DataRow("Dim t As TextBox", "")]
    [DataRow("Dim e As MSForms.fmBorderStyle", "")]
    [DataRow("Me.Caption = \"x\"", "")]
    [DataRow("Me.Width = 100", "AnotherResult LengthGiven: Me.Width = 100")]
    [DataRow("Me.Width = Me.Height", "")]
    [DataRow("Debug.Print Me.InsideWidth", "DoesNotCompile Renamed: Debug.Print Me.InsideWidth")]
    [DataRow("x.InsideWidth = 5", "Fails OfAClass: x.InsideWidth = 5")]
    [DataRow("x.ControlTipText = \"x\"", "Fails RenamedIf: x.ControlTipText = \"x\"")]
    [DataRow("x.Value = 1", "Fails OfAClass: x.Value = 1")]
    [DataRow("x.Accelerator = \"O\"", "Fails OfAClass: x.Accelerator = \"O\"")]
    [DataRow("Dim l As MSForms.Label", "Fails ClassOfAControl: Dim l As MSForms.Label")]
    [DataRow("Me.Controls.Add \"Forms.Label.1\"", "Fails Renamed: Me.Controls.Add \"Forms.Label.1\"")]
    [DataRow("Me.Controls.Add CStr(x)", "Fails ComputedName: Me.Controls.Add CStr(x)")]
    [DataRow("Debug.Print \"ThunderDFrame\"", "AnotherResult WindowClass: Debug.Print \"ThunderDFrame\"")]
    public async Task AUserFormsCode_IsReadByItsOwnLibrarysMap(string statement, string warned)
        => Assert.AreEqual(warned, await WarnedFor("Dialog", ("Dialog.frm", UserForm("Public Sub Run(ByVal x As Object)", statement, "End Sub"))));

    // Show waits for a UserForm, and not for an RDForms form: a call that gives no style gets one, in the form's module and in the others.
    [TestMethod]
    [DataRow("Dialog.rdform", "Me.Show", "Me.Show vbModal")]
    [DataRow("Dialog.rdform", "Show", "Show vbModal")]
    [DataRow("Helpers.bas", "Dialog.Show", "Dialog.Show vbModal")]
    [DataRow("Helpers.bas", "Call Dialog.Show", "Call Dialog.Show(vbModal)")]
    [DataRow("Helpers.bas", "Call Dialog.Show()", "Call Dialog.Show(vbModal)")]
    [DataRow("Helpers.bas", "If n = 1 Then Dialog.Show Else n = 2", "If n = 1 Then Dialog.Show vbModal Else n = 2")]
    [DataRow("Helpers.bas", "Dim d As Dialog | Set d = New Dialog | d.Show", "Dim d As Dialog | Set d = New Dialog | d.Show vbModal")]
    [DataRow("Helpers.bas", "With Dialog | .Show | End With", "With Dialog | .Show vbModal | End With")]
    [DataRow("Helpers.bas", "With New Dialog | .Show | End With", "With New Dialog | .Show vbModal | End With")]
    [DataRow("Helpers.bas", "Dialog.Show vbModeless", "Dialog.Show vbModeless")]
    [DataRow("Helpers.bas", "Dialog.Show 1", "Dialog.Show 1")]
    [DataRow("Helpers.bas", "Popup.Show", "Popup.Show", DisplayName = "a UserForm that is not ported")]
    [DataRow("Helpers.bas", "Dim vbModal As Long | Dialog.Show", "Dim vbModal As Long | Dialog.Show VBA.vbModal")]
    [DataRow("Helpers.bas", "Dim vbModal As Long, VBA As Long | Dialog.Show", "Dim vbModal As Long, VBA As Long | Dialog.Show 1")]
    public async Task AShowOfAUserForm_IsWrittenModal(string module, string statements, string written)
    {
        var files = ShownFrom(module, statements);

        Assert.AreEqual(written, await Rewritten("Dialog", module, files));
        Assert.AreEqual(string.Empty, await WarnedFor("Dialog", files));
    }

    [TestMethod]
    [DataRow("Dialog.Show")]
    [DataRow("ctl.Show")]
    public async Task AShowOfAUserFormWhoseShowModalIsFalse_Stands(string statement)
    {
        var files = ShownFrom("Helpers.bas", statement, "Dialog");

        Assert.AreEqual(statement, await Rewritten("Dialog", "Helpers.bas", files));
        Assert.AreEqual(string.Empty, await WarnedFor("Dialog", files));
    }

    [TestMethod]
    [DataRow("ctl.Show", "AnotherResult ModalShow: ctl.Show")]
    [DataRow("Dim d As Object | Set d = Dialog | d.Show", "AnotherResult ModalShow: d.Show")]
    [DataRow("ctl.Show 0", "")]
    [DataRow("Dim w As Widget | w.Show", "")]
    public async Task AShowOfAnUnknownObject_StaysAsItIs_WithAWarning(string statements, string warned)
    {
        var files = ShownFrom("Helpers.bas", statements);

        Assert.AreEqual(statements, await Rewritten("Dialog", "Helpers.bas", files));
        Assert.AreEqual(warned, await WarnedFor("Dialog", files));
    }

    [TestMethod]
    public async Task AShowThatTheUserFormsCodeDeclares_Stands()
        => Assert.AreEqual("Dialog.Show", await Rewritten("Dialog", "Helpers.bas", ("Dialog.frm", UserForm("Public Sub Show()", "End Sub")),
            ("Helpers.bas", Lines(["Attribute VB_Name = \"Helpers\"", "Option Explicit", .. Procedure("Dialog.Show")]))));

    // the port of a form that is not modal does not look for Show: the warning of the modal form's port, about a line of its code, is kept.
    [TestMethod]
    public void AWarningOfAShow_IsKept_WhenTheFormItIsInIsPorted()
    {
        var files = ShownFrom("Popup.frm", "ctl.Show", "Popup");
        var warning = Port("Dialog", files).Findings.Single(finding => EffectOf(finding) is not null);

        Assert.IsNotNull(Port("Popup", files).After(warning));
    }

    // Dialog, Popup, a class and a module; the statements are in the module that is named, and the ShowModal of the form that is named is False.
    private static (string File, string Source)[] ShownFrom(string module, string statements, string? modeless = null)
    {
        string[] CodeOf(string name) => Path.GetFileNameWithoutExtension(module) == name ? Procedure(statements) : [];
        (string, string) Form(string name)
        {
            var form = UserForm(CodeOf(name));
            form = name == modeless ? form.Replace("   Caption ", "   ShowModal       =   0   'False\r\n   Caption ") : form;
            return ($"{name}.frm", name == "Dialog" ? form : form.Replace("Dialog", name));
        }

        return [Form("Dialog"), Form("Popup"), ("Widget.cls", Widget + "Public Sub Show()\r\nEnd Sub\r\n"),
            ("Helpers.bas", Lines(["Attribute VB_Name = \"Helpers\"", "Option Explicit", .. CodeOf("Helpers")]))];
    }

    // a member of a control the form names: the library declares it, and RDForms' class has another, or none.
    [TestMethod]
    [DataRow("TextBox1.Value = \"x\"", "Fails Renamed: TextBox1.Value = \"x\"")]
    [DataRow("TextBox1.ControlTipText = \"x\"", "Fails Renamed: TextBox1.ControlTipText = \"x\"")]
    [DataRow("TextBox1.TextAlign = 2", "Fails RenamedValues: TextBox1.TextAlign = 2")]
    [DataRow("OptionButton1.Alignment = 0", "Fails NotInRDForms: OptionButton1.Alignment = 0")]
    [DataRow("OptionButton1.Accelerator = \"O\"", "Fails Accelerator: OptionButton1.Accelerator = \"O\"")]
    [DataRow("OptionButton1.Value = True", "")]
    [DataRow("TextBox1.Left = OptionButton1.Left", "")]
    [DataRow("TextBox1.Left = OptionButton1.Left + 6", "AnotherResult LengthGiven: TextBox1.Left = OptionButton1.Left + 6, "
        + "AnotherResult LengthRead: TextBox1.Left = OptionButton1.Left + 6")]
    public async Task AMemberOfAUserFormsControl_StaysAsItIs_WithAWarning(string statement, string warned)
        => Assert.AreEqual(warned, await WarnedFor("ExampleView", [ExampleView($"Public Sub Run() | {statement} | End Sub")]));

    // the port adds a procedure to the form, and takes its designer out of the file: a warning has the line its code is at then.
    [TestMethod]
    public async Task TheWarnings_AreAtTheLinesOfThePortedFiles()
    {
        var board = Board("Public Sub Above()", "    Check1.Value = 1", "End Sub", "Private Sub Option1_Click()", "End Sub", "Public Sub Below()",
            "    Image1.Stretch = True", "End Sub");
        var helpers = Lines("Attribute VB_Name = \"Helpers\"", "Public Sub Run()", "    Board.Check1.Value = 1", "End Sub");

        var (port, files) = await Ported("Board", WithoutCompanions([("Board.frm", board), ("Helpers.bas", helpers)]));

        var lines = files.File.ReadAllLines(Path.Combine(Folder, "Board.rdform"));
        Assert.Contains("Private Sub Option1_Changed()", lines);
        var warned = port.Findings.Where(finding => EffectOf(finding) is not null)
            .Select(warning => (Path.GetFileName(warning.Location!.Value.Uri.LocalPath), warning.Location.Value.Range.Start.Line)).ToArray();
        CollectionAssert.AreEqual(new[]
        {
            ("Board.rdform", Array.IndexOf(lines, "    Check1.Value = 1")),
            ("Board.rdform", Array.IndexOf(lines, "    Image1.Stretch = True")),
            ("Helpers.bas", 2),
        }, warned);
    }

    // the code after Option Explicit in the module the port leaves, its lines joined with " | ".
    private static async Task<string> CodeAfterPort(string form, string module, IReadOnlyList<Companioned> files)
    {
        var (_, fileSystem) = await Ported(form, files);
        var lines = fileSystem.File.ReadAllText(Path.Combine(Folder, module)).Split("\r\n").ToList();
        return string.Join(" | ", lines.Skip(lines.IndexOf("Option Explicit") + 1).TakeWhile(line => line.Length > 0));
    }

    private static Task<string> BoardAfterPort(string code, params (string File, string Source)[] others)
        => CodeAfterPort("Board", "Board.rdform", [("Board.frm", Board(code.Split(" | ")), default), .. others.Select(other => (other.File, other.Source, ReadOnlyMemory<byte>.Empty))]);

    // MVVM's ExampleView, a UserForm with TextBox1, ComboBox1 and OptionButton1 among its controls, and its .frx.
    private static (string File, string Source, ReadOnlyMemory<byte> Companion) ExampleView(string code)
        => ("ExampleView.frm", UnattendedRunTests.ExampleView(string.Join("\r\n", code.Split(" | ")) + "\r\n").Source, UnattendedRunTests.Fixture("ExampleView.frx"));

    // a VB6 handler whose event RDForms raises under another name: one that every raise stands for is renamed; one that a condition tells apart is kept,
    // under a name no RDForms event reaches, and a handler of the RDForms event calls it where the condition holds, on the control the handler is of, or the
    // element of the array that raised it.
    [TestMethod]
    [DataRow("Private Sub Text1_Change() | Debug.Print 1 | End Sub", "Private Sub Text1_Changed() | Debug.Print 1 | End Sub", DisplayName = "a TextBox's Change")]
    [DataRow("Private Sub Check1_Click() | Debug.Print 1 | End Sub", "Private Sub Check1_Changed() | Debug.Print 1 | End Sub", DisplayName = "a CheckBox's Click")]
    [DataRow("Private Sub List1_Click() | Debug.Print 1 | End Sub", "Private Sub List1_Click() | Debug.Print 1 | End Sub", DisplayName = "a ListBox's Click, which RDForms raises: as it is")]
    [DataRow("Private Sub Many_Click(Index As Integer) | Debug.Print Index | End Sub", "Private Sub Many_Changed(Index As Integer) | Debug.Print Index | End Sub",
        DisplayName = "a CheckBox array's Click, with its index")]
    [DataRow("Private Sub Option1_Click() | Debug.Print 1 | End Sub",
        "Private Sub Option1_Click_Legacy() | Debug.Print 1 | End Sub | Private Sub Option1_Changed() |     If Option1.Value Then Option1_Click_Legacy | End Sub",
        DisplayName = "an OptionButton's Click, where its Value is True")]
    [DataRow("Private Sub Opt_Click(Index As Integer) | Debug.Print Index | End Sub",
        "Private Sub Opt_Click_Legacy(Index As Integer) | Debug.Print Index | End Sub | Private Sub Opt_Changed(Index As Integer) |     If Opt(Index).Value Then Opt_Click_Legacy Index | End Sub",
        DisplayName = "an OptionButton array's Click: the element that raised it, and its index passed on")]
    [DataRow("Private Sub Combo1_Click() | Debug.Print 2 | End Sub | Private Sub Combo1_Change() | Debug.Print 1 | End Sub",
        "Private Sub Combo1_Click_Legacy() | Debug.Print 2 | End Sub | Private Sub Combo1_SelectionChanged() |     If Combo1.ListIndex <> -1 Then Combo1_Click_Legacy | End Sub"
        + " | Private Sub Combo1_Change_Legacy() | Debug.Print 1 | End Sub | Private Sub Combo1_Changed() |     If Combo1.ListIndex = -1 Then Combo1_Change_Legacy | End Sub",
        DisplayName = "a ComboBox's Click and Change: a pick, and typed text")]
    [DataRow("Private Sub Option1_Click() | Debug.Print 1 | End Sub | Public Sub Poke() | Option1_Click | Call Me.Option1_Click | End Sub",
        "Private Sub Option1_Click_Legacy() | Debug.Print 1 | End Sub | Private Sub Option1_Changed() |     If Option1.Value Then Option1_Click_Legacy | End Sub"
        + " | Public Sub Poke() | Option1_Click_Legacy | Call Me.Option1_Click_Legacy | End Sub",
        DisplayName = "a kept handler called by name in its module")]
    [DataRow("Private Sub Check1_Click() | Debug.Print 1 | End Sub | Public Sub Poke() | Check1_Click | Me.Check1_Click | Call Check1_Click | End Sub",
        "Private Sub Check1_Changed() | Debug.Print 1 | End Sub | Public Sub Poke() | Check1_Changed | Me.Check1_Changed | Call Check1_Changed | End Sub",
        DisplayName = "a renamed handler called by name in its module")]
    [DataRow("Private Sub Check1_Change() | Debug.Print 1 | End Sub | Private Sub Form_Click() | Debug.Print 2 | End Sub",
        "Private Sub Check1_Change() | Debug.Print 1 | End Sub | Private Sub Form_Click() | Debug.Print 2 | End Sub",
        DisplayName = "an event VB6 raises on no CheckBox, and the form's Click, as they are")]
    public async Task AVisualBasic6Handler_IsRenamed_OrCalledFromTheRDFormsEventsHandler(string code, string ported)
        => Assert.AreEqual(ported, await BoardAfterPort(code));

    [TestMethod]
    [DataRow("Board.Check1_Click", "Board.Check1_Changed")]
    [DataRow("Call Board.Check1_Click", "Call Board.Check1_Changed")]
    [DataRow("With Board | .Check1_Click | End With", "With Board | .Check1_Changed | End With")]
    [DataRow("Dim b As Board | Set b = New Board | b.Check1_Click", "Dim b As Board | Set b = New Board | b.Check1_Changed")]
    [DataRow("Dim w As Widget | w.Check1_Click", "Dim w As Widget | w.Check1_Click")]
    public async Task ARenamedHandler_CalledFromAnotherModule_IsCalledByItsNewName_WhereItIsBoundToIt(string statements, string written)
        => Assert.AreEqual(written, await Rewritten("Board", "Helpers.bas", ("Board.frm", Board("Public Sub Check1_Click()", "End Sub")),
            ("Helpers.bas", Lines(["Attribute VB_Name = \"Helpers\"", "Option Explicit", .. Procedure(statements)])),
            ("Widget.cls", Widget + "Public Sub Check1_Click()\r\nEnd Sub\r\n")));

    // where the name of the RDForms event's handler, or the one the port keeps a handler under, is taken, the whole module stays as it is written.
    [TestMethod]
    [DataRow("Private Sub Text1_Change() | End Sub | Private Sub Text1_Changed() | End Sub",
        "NeverRuns HandlerNameTaken: Private Sub Text1_Change(), AnotherResult HandlerOfANewEvent: Private Sub Text1_Changed()",
        DisplayName = "a procedure has the new name")]
    [DataRow("Private Text1_Changed As Long | Private Sub Text1_Change() | End Sub",
        "NeverRuns HandlerNameTaken: Private Sub Text1_Change()", DisplayName = "a variable has the new name")]
    [DataRow("Private Sub Option1_Click() | End Sub | Public Sub Run() | Option1_Changed 1 | End Sub",
        "NeverRuns HandlerNameTaken: Private Sub Option1_Click()", DisplayName = "the new name is written for something else")]
    [DataRow("Private Sub Option1_Click() | End Sub | Private Sub Option1_Click_Legacy() | End Sub",
        "NeverRuns HandlerNotMoved: Private Sub Option1_Click()", DisplayName = "a procedure has the kept name")]
    public async Task AHandlerThePortCannotMove_StaysAsItIs_WithAWarning(string code, string warned)
    {
        Assert.AreEqual(warned, await WarnedFor("Board", ("Board.frm", Board(code.Split(" | ")))));
        Assert.AreEqual(code, await BoardAfterPort(code));
    }

    // the handler moves whatever names it: what the port cannot tell the target of stays, with the new name in its warning.
    [TestMethod]
    [DataRow("Check1_Click", "Check1_Changed")]
    [DataRow("Option1_Click", "Option1_Click_Legacy")]
    public async Task ARenamedHandler_NamedByAString_IsRenamed_AndTheStringHasAWarning(string handler, string renamed)
    {
        var call = $"CallByName Me, \"{handler}\", VbMethod";
        var code = $"Private Sub {handler}() | End Sub | Public Sub Run() | {call} | End Sub";

        Assert.AreEqual($"Fails HandlerRenamed: {call}", await WarnedFor("Board", ("Board.frm", Board(code.Split(" | ")))));
        StringAssert.StartsWith(await BoardAfterPort(code), $"Private Sub {renamed}() | End Sub | ");
        var warning = Port("Board", ("Board.frm", Board(code.Split(" | ")))).Findings.Single(finding => EffectOf(finding) is not null);
        StringAssert.EndsWith(warning.Message, $" {renamed}.");
    }

    [TestMethod]
    [DataRow("Dim f As Object | Set f = Board | f.Check1_Click", "Fails HandlerRenamed: f.Check1_Click")]
    [DataRow("Dim w As Widget | w.Check1_Click", "")]
    public async Task ARenamedHandler_CalledLateBoundFromAnotherModule_HasAWarning(string statements, string warned)
        => Assert.AreEqual(warned, await WarnedFor("Board", ("Board.frm", Board("Public Sub Check1_Click()", "End Sub")), ("Widget.cls", Widget),
            ("Helpers.bas", Lines(["Attribute VB_Name = \"Helpers\"", "Option Explicit", .. Procedure(statements)]))));

    // the RDForms event's handler takes Index first, and the guard reads the array by its name: an array named Index would be the parameter there.
    [TestMethod]
    public async Task AControlArrayNamedLikeAParameterOfTheNewHandler_KeepsItsHandlerAsItIs()
    {
        var form = Lines("VERSION 5.00", "Begin VB.Form Pad ", "   Begin VB.OptionButton Index ", "      Index           =   0", "   End", "End",
            "Attribute VB_Name = \"Pad\"", "Option Explicit", "Private Sub Index_Click(Index As Integer)", "End Sub");

        Assert.AreEqual("NeverRuns HandlerNotMoved: Private Sub Index_Click(Index As Integer)", await WarnedFor("Pad", ("Pad.frm", form)));
    }

    // a UserForm's handlers of Change, Click, BeforeUpdate, AfterUpdate, Exit and Enter: a ReturnBoolean Cancel is a Boolean, ByRef; BeforeUpdate is called
    // before Exit, and Exit not once Cancel is True; Change before Click, whatever order the module writes them in.
    [TestMethod]
    [DataRow("Private Sub TextBox1_Change() | End Sub", "Private Sub TextBox1_Changed() | End Sub", DisplayName = "Change")]
    [DataRow("Private Sub TextBox1_Enter() | End Sub", "Private Sub TextBox1_GotFocus() | End Sub", DisplayName = "Enter")]
    [DataRow("Private Sub TextBox1_AfterUpdate() | End Sub", "Private Sub TextBox1_Validated() | End Sub", DisplayName = "a TextBox's AfterUpdate")]
    [DataRow("Private Sub OptionButton1_AfterUpdate() | End Sub", "Private Sub OptionButton1_Changed() | End Sub", DisplayName = "an OptionButton's AfterUpdate")]
    [DataRow("Private Sub TextBox1_Exit(ByVal Cancel As MSForms.ReturnBoolean) | Cancel = True | End Sub",
        "Private Sub TextBox1_Validate(Cancel As Boolean) | Cancel = True | End Sub", DisplayName = "Exit")]
    [DataRow("Private Sub TextBox1_Exit(ByVal Cancel As MSForms.ReturnBoolean) | Cancel.Value = Not Cancel.Value | End Sub",
        "Private Sub TextBox1_Validate(Cancel As Boolean) | Cancel = Not Cancel | End Sub", DisplayName = "Cancel's Value")]
    [DataRow("Private Sub TextBox1_Exit(ByVal Cancel As MSForms.ReturnBoolean) | Check Cancel.Value | End Sub | Private Sub Check(c As Variant) | End Sub",
        "Private Sub TextBox1_Validate(Cancel As Boolean) | Check (Cancel) | End Sub | Private Sub Check(c As Variant) | End Sub",
        DisplayName = "Cancel's Value given to a procedure, which does not get the variable")]
    [DataRow("Private Sub TextBox1_Exit(ByVal Cancel As MSForms.ReturnBoolean) | End Sub | Private Sub TextBox1_BeforeUpdate(ByVal Cancel As MSForms.ReturnBoolean) | Cancel = True | End Sub",
        "Private Sub TextBox1_Exit_Legacy(Cancel As Boolean) | End Sub | Private Sub TextBox1_BeforeUpdate_Legacy(Cancel As Boolean) | Cancel = True | End Sub"
        + " | Private Sub TextBox1_Validate(Cancel As Boolean) |     If TextBox1.Modified Then TextBox1_BeforeUpdate_Legacy Cancel |     If Not Cancel Then TextBox1_Exit_Legacy Cancel | End Sub",
        DisplayName = "BeforeUpdate with Exit")]
    [DataRow("Private Sub OptionButton1_Click() | End Sub | Private Sub OptionButton1_Change() | End Sub",
        "Private Sub OptionButton1_Click_Legacy() | End Sub | Private Sub OptionButton1_Change_Legacy() | End Sub"
        + " | Private Sub OptionButton1_Changed() |     OptionButton1_Change_Legacy |     If OptionButton1.Value Then OptionButton1_Click_Legacy | End Sub",
        DisplayName = "two handlers on one event")]
    [DataRow("Private Sub ComboBox1_Click() | End Sub", "Private Sub ComboBox1_Click_Legacy() | End Sub"
        + " | Private Sub ComboBox1_SelectionChanged() |     If ComboBox1.ListIndex <> -1 Then ComboBox1_Click_Legacy | End Sub", DisplayName = "a ComboBox's Click")]
    public async Task AUserFormsHandler_IsRenamed_OrCalledFromTheRDFormsEventsHandler(string code, string ported)
        => Assert.AreEqual(ported, await CodeAfterPort("ExampleView", "ExampleView.rdform", [ExampleView(code)]));

    // a UserForm's key and double-click handlers of a control keep their names, and get RDForms' parameters: what held the value in an object is the value.
    [TestMethod]
    [DataRow("Private Sub TextBox1_KeyDown(ByVal KeyCode As MSForms.ReturnInteger, ByVal Shift As Integer) | If KeyCode.Value = vbKeyReturn Then KeyCode.Value = 0 | End Sub",
        "Private Sub TextBox1_KeyDown(KeyCode As Integer, Shift As Integer) | If KeyCode = vbKeyReturn Then KeyCode = 0 | End Sub", DisplayName = "KeyCode's Value")]
    [DataRow("Private Sub TextBox1_KeyPress(ByVal KeyAscii As MSForms.ReturnInteger) | Select Case KeyAscii | Case 48 To 57 | Case Else | KeyAscii = 0 | End Select | End Sub",
        "Private Sub TextBox1_KeyPress(KeyAscii As Integer) | Select Case KeyAscii | Case 48 To 57 | Case Else | KeyAscii = 0 | End Select | End Sub",
        DisplayName = "KeyAscii in a Select Case, and assigned")]
    [DataRow("Private Sub TextBox1_KeyPress(ByVal KeyAscii As MSForms.ReturnInteger) | Debug.Print Chr(KeyAscii); Chr(KeyAscii.Value) | End Sub",
        "Private Sub TextBox1_KeyPress(KeyAscii As Integer) | Debug.Print Chr(KeyAscii); Chr(KeyAscii) | End Sub", DisplayName = "KeyAscii given to a function of VBA")]
    [DataRow("Private Sub TextBox1_DblClick(ByVal Cancel As MSForms.ReturnBoolean) | Check Cancel | End Sub | Private Sub Check(ByVal c As Boolean) | End Sub",
        "Private Sub TextBox1_DblClick(Cancel As Boolean) | Check Cancel | End Sub | Private Sub Check(ByVal c As Boolean) | End Sub",
        DisplayName = "Cancel given to a procedure's ByVal Boolean")]
    [DataRow("Private Sub TextBox1_KeyPress(ByVal KeyAscii As MSForms.ReturnInteger) | KeyAscii = 0 | End Sub"
        + " | Private Sub ComboBox1_KeyPress(ByVal key As MSForms.ReturnInteger) | TextBox1_KeyPress key | End Sub",
        "Private Sub TextBox1_KeyPress(KeyAscii As Integer) | KeyAscii = 0 | End Sub | Private Sub ComboBox1_KeyPress(key As Integer) | TextBox1_KeyPress key | End Sub",
        DisplayName = "a handler that calls another's")]
    public async Task AUserFormsKeyOrDoubleClickHandler_GetsRDFormsParameters(string code, string ported)
    {
        Assert.AreEqual(ported, await CodeAfterPort("ExampleView", "ExampleView.rdform", [ExampleView(code)]));
        Assert.AreEqual(string.Empty, await WarnedFor("ExampleView", [ExampleView(code)]));
    }

    // the parameters of a mouse handler in a UserForm, and in RDForms.
    private const string MouseParameters = "(ByVal Button As Integer, ByVal Shift As Integer, ByVal X As Single, ByVal Y As Single)";
    private const string RDFormsMouseParameters = "(Button As Integer, Shift As Integer, X As Single, Y As Single)";

    // X and Y are in points in a UserForm, and in twips in RDForms, 20 to a point: each read is converted, and what is converted is one value to an operator.
    [TestMethod]
    [DataRow("Beep", "Beep", DisplayName = "neither is read")]
    [DataRow("Debug.Print X; (Y)", "Debug.Print X / 20; (Y / 20)")]
    [DataRow("Me.Caption = X & \", \" & Y", "Me.Caption = (X / 20) & \", \" & (Y / 20)")]
    [DataRow("Select Case X | Case Is > Y | Beep | End Select", "Select Case X / 20 | Case Is > Y / 20 | Beep | End Select")]
    [DataRow("Debug.Print Round(X)", "Debug.Print Round(X / 20)", DisplayName = "given to a function of VBA")]
    [DataRow("Check X | End Sub | Private Sub Check(ByVal edge As Single)", "Check X / 20 | End Sub | Private Sub Check(ByVal edge As Single)",
        DisplayName = "given to a procedure's ByVal parameter")]
    public Task AUserFormsMouseHandler_ReadsXAndYInPoints(string statements, string written)
        => AssertPorted($"Private Sub TextBox1_MouseMove{MouseParameters} | {statements} | End Sub",
            $"Private Sub TextBox1_MouseMove{RDFormsMouseParameters} | {written} | End Sub");

    // X as another handler gets it is in twips until the last one reads it, and code that calls a handler which reads neither gives it nothing that counts.
    [TestMethod]
    [DataRow("Private Sub TextBox1_MouseMove" + MouseParameters + " | Debug.Print X | End Sub | Private Sub OptionButton1_MouseMove"
        + "(ByVal b As Integer, ByVal s As Integer, ByVal across As Single, ByVal down As Single) | TextBox1_MouseMove b, s, across, down | Debug.Print down | End Sub",
        "Private Sub TextBox1_MouseMove" + RDFormsMouseParameters + " | Debug.Print X / 20 | End Sub | Private Sub OptionButton1_MouseMove"
        + "(b As Integer, s As Integer, across As Single, down As Single) | TextBox1_MouseMove b, s, across, down / 20 | Debug.Print down / 20 | End Sub",
        DisplayName = "a handler, with names of its own, that calls another's")]
    [DataRow("Private Sub TextBox1_MouseMove" + MouseParameters + " | Beep | End Sub | Public Sub Run() | TextBox1_MouseMove 1, 0, 6, 6 | End Sub",
        "Private Sub TextBox1_MouseMove" + RDFormsMouseParameters + " | Beep | End Sub | Public Sub Run() | TextBox1_MouseMove 1, 0, 6, 6 | End Sub",
        DisplayName = "the code calls one that reads neither")]
    public Task AUserFormsMouseHandler_ThatTheCodeCalls_Moves_WhereItIsGivenTwips(string code, string ported) => AssertPorted(code, ported);

    // people drag a control by the place where the mouse was pressed: that place and the mouse are in points, as the code that moves the control expects. What the
    // control's own lengths need is said of their lines.
    [TestMethod]
    public async Task AUserFormsDrag_ReadsTheMouseInPoints()
    {
        var code = $"Private startX As Single | Private Sub TextBox1_MouseDown{MouseParameters} | startX = X | End Sub"
            + $" | Private Sub TextBox1_MouseMove{MouseParameters} | TextBox1.Left = TextBox1.Left + X - startX | TextBox1.Move X, Y | End Sub";

        Assert.AreEqual($"Private startX As Single | Private Sub TextBox1_MouseDown{RDFormsMouseParameters} | startX = X / 20 | End Sub"
                + $" | Private Sub TextBox1_MouseMove{RDFormsMouseParameters} | TextBox1.Left = TextBox1.Left + (X / 20) - startX | TextBox1.Move X / 20, Y / 20 | End Sub",
            await CodeAfterPort("ExampleView", "ExampleView.rdform", [ExampleView(code)]));
        var warned = await WarnedFor("ExampleView", [ExampleView(code)]);
        StringAssert.Contains(warned, "LengthGiven: TextBox1.Left = TextBox1.Left + (X / 20) - startX");
        Assert.IsFalse(warned.Contains("Handler", StringComparison.Ordinal), warned);
    }

    private static async Task AssertPorted(string code, string ported)
    {
        Assert.AreEqual(ported, await CodeAfterPort("ExampleView", "ExampleView.rdform", [ExampleView(code)]));
        Assert.AreEqual(string.Empty, await WarnedFor("ExampleView", [ExampleView(code)]));
    }

    // RDForms gives the variable to the handlers that run after, and code that calls the handler gives points: the handler is the reader's to write.
    [TestMethod]
    [DataRow("If X < 0 Then X = 0", DisplayName = "X assigned")]
    [DataRow("Check X | End Sub | Private Sub Check(edge As Single)", DisplayName = "X given ByRef")]
    [DataRow("Dim o As Object | Set o = TextBox1 | o.Place X", DisplayName = "X given to a parameter that is not known")]
    [DataRow("Debug.Print X | End Sub | Public Sub Run() | TextBox1_MouseDown 1, 0, 6, 6", "HandlerCoordinatesCalled", DisplayName = "the code calls the handler")]
    public async Task AUserFormsMouseHandler_WhoseXIsNotOnlyRead_StaysAsItIs_WithAWarning(string statements, string reason = "HandlerCoordinates")
    {
        const string header = "Private Sub TextBox1_MouseDown" + MouseParameters;
        var code = $"{header} | {statements} | End Sub";

        Assert.AreEqual($"AnotherResult {reason}: {header}", await WarnedFor("ExampleView", [ExampleView(code)]));
        Assert.AreEqual(code, await CodeAfterPort("ExampleView", "ExampleView.rdform", [ExampleView(code)]));
    }

    [TestMethod]
    [DataRow("Private Sub TextBox1_Exit(ByVal Cancel As MSForms.ReturnBoolean) | Check Cancel | End Sub | Private Sub Check(ByVal c As Variant) | End Sub",
        "NeverRuns HandlerNotMoved: Private Sub TextBox1_Exit(ByVal Cancel As MSForms.ReturnBoolean)", DisplayName = "Cancel given to a procedure's Variant")]
    [DataRow("Private Sub TextBox1_Exit(ByVal Cancel As MSForms.ReturnBoolean) | With Cancel | .Value = True | End With | End Sub",
        "NeverRuns HandlerNotMoved: Private Sub TextBox1_Exit(ByVal Cancel As MSForms.ReturnBoolean)", DisplayName = "Cancel in a With block")]
    [DataRow("Private Sub TextBox1_Change() | End Sub | Private Sub TextBox1_Changed() | End Sub",
        "NeverRuns HandlerNameTaken: Private Sub TextBox1_Change(), AnotherResult HandlerOfANewEvent: Private Sub TextBox1_Changed()",
        DisplayName = "the new name is taken")]
    [DataRow("Private Sub TextBox1_KeyPress(ByVal KeyAscii As MSForms.ReturnInteger) | Check KeyAscii | End Sub | Private Sub Check(k As Integer) | End Sub",
        "Fails HandlerParameters: Private Sub TextBox1_KeyPress(ByVal KeyAscii As MSForms.ReturnInteger)", DisplayName = "KeyAscii given ByRef")]
    [DataRow("Private Sub TextBox1_DblClick(ByVal Cancel As MSForms.ReturnBoolean) | If Cancel Is Nothing Then Beep | End Sub",
        "Fails HandlerParameters: Private Sub TextBox1_DblClick(ByVal Cancel As MSForms.ReturnBoolean)", DisplayName = "Cancel compared as an object")]
    [DataRow("Private Sub TextBox1_DblClick(ByVal Cancel As MSForms.ReturnBoolean) | Beep | End Sub | Public Sub Run() | TextBox1_DblClick Nothing | End Sub",
        "Fails HandlerParameters: Private Sub TextBox1_DblClick(ByVal Cancel As MSForms.ReturnBoolean)", DisplayName = "the code calls the handler with no object")]
    [DataRow("Private Sub TextBox1_KeyPress(ByVal KeyAscii As MSForms.ReturnInteger) | With KeyAscii | .Value = 0 | End With | End Sub"
        + " | Private Sub ComboBox1_KeyPress(ByVal KeyAscii As MSForms.ReturnInteger) | TextBox1_KeyPress KeyAscii | End Sub",
        "Fails HandlerParameters: Private Sub TextBox1_KeyPress(ByVal KeyAscii As MSForms.ReturnInteger), "
        + "Fails HandlerParameters: Private Sub ComboBox1_KeyPress(ByVal KeyAscii As MSForms.ReturnInteger)",
        DisplayName = "a handler that gives KeyAscii to one that stays")]
    [DataRow("Private Sub TextBox1_BeforeDragOver(ByVal Cancel As MSForms.ReturnBoolean, ByVal Data As MSForms.DataObject, ByVal X As Single, ByVal Y As Single, "
        + "ByVal DragState As MSForms.fmDragState, ByVal Effect As MSForms.ReturnEffect, ByVal Shift As Integer) | Debug.Print 1 | End Sub",
        "NeverRuns HandlerNoEvent: Private Sub TextBox1_BeforeDragOver(ByVal Cancel As MSForms.ReturnBoolean, ByVal Data As MSForms.DataObject, "
        + "ByVal X As Single, ByVal Y As Single, ByVal DragState As MSForms.fmDragState, ByVal Effect As MSForms.ReturnEffect, ByVal Shift As Integer)",
        DisplayName = "an event RDForms declares and never raises")]
    public async Task AUserFormsHandlerThePortCannotMove_StaysAsItIs_WithAWarning(string code, string warned)
    {
        Assert.AreEqual(warned, await WarnedFor("ExampleView", [ExampleView(code)]));
        Assert.AreEqual(code, await CodeAfterPort("ExampleView", "ExampleView.rdform", [ExampleView(code)]));
    }

    // MSForms declares these events, and RDForms' class raises none the port maps them to: the handler stays under its name, where the event would else port to
    // another.
    [TestMethod]
    [DataRow("ComboBox", "DropButtonClick")]
    [DataRow("MultiPage", "Layout")]
    [DataRow("MultiPage", "AddControl")]
    [DataRow("MultiPage", "Click")]
    [DataRow("TabStrip", "Click")]
    [DataRow("ComboBox", "MouseDown")]
    [DataRow("ScrollBar", "Error")]
    [DataRow("Frame", "Layout")]
    [DataRow("Frame", "AfterUpdate")]
    [DataRow("Image", "Enter")]
    public void AUserFormsHandlerOfAnEventRDFormsNeverRaises_StaysAsItIs_WithAWarning(string control, string raised)
        => Assert.AreEqual((FormCodeEffect.NeverRuns, "HandlerNoEvent"), WarningOfAHandlerThatStays(control, $"{raised}()"));

    // RDForms raises a Frame's Scroll with types of its own.
    [TestMethod]
    public void AFramesScrollHandler_StaysAsItIs_WithAWarning()
        => Assert.AreEqual((FormCodeEffect.Fails, "HandlerParameters"), WarningOfAHandlerThatStays("Frame", "Scroll(ByVal ActionX As MSForms.fmScrollAction, "
            + "ByVal ActionY As MSForms.fmScrollAction, ByVal RequestDx As Single, ByVal RequestDy As Single, ByVal ActualDx As MSForms.ReturnSingle, "
            + "ByVal ActualDy As MSForms.ReturnSingle)"));

    private static (FormCodeEffect Effect, string Reason) WarningOfAHandlerThatStays(string control, string raised)
    {
        var designer = new FormDescriptor("Dialog", FormDesignerKind.MSForms, new FormControlClass("MSForms", "UserForm"), new Dictionary<string, string>(),
            [new FormControlDescriptor("Thing1", new FormControlClass("MSForms", control), null, null, [])]);
        var source = UserForm($"Private Sub Thing1_{raised}", "End Sub");
        var (composition, modules) = Compose([("Dialog.frm", source, ReadOnlyMemory<byte>.Empty)], _ => designer);

        var use = Assert.ContainsSingle(FormPortCode.UsesOf(RDCore.Forms.Porting.FormsPortMap.MSForms, ModuleOf("Dialog"), designer, source, FormScale.Twips,
            modules, composition));

        Assert.IsEmpty(use.Edits);
        return (use.Warning!.Effect, use.Warning.Reason);
    }

    // Excel raises no Click for a ListBox whose MultiSelect is not 0: its handler never ran, and the port keeps it under a name RDForms' Click does not reach,
    // called by nothing.
    [TestMethod]
    [DataRow(true, "List1_Click_Legacy", DisplayName = "multi-select: kept, called by nothing")]
    [DataRow(false, "List1_Click_Legacy, Private Sub List1_SelectionChanged()", DisplayName = "single-select: kept, called on SelectionChanged")]
    public void AUserFormListBoxsClick_IsKeptUnderANameRDFormsClickDoesNotReach(bool multiSelect, string moved)
        => Assert.AreEqual(moved, string.Join(", ", UsesOfAList1sClick(multiSelect).SelectMany(use => use.Edits)
            .Select(edit => edit.Instead ?? edit.After.Trim().Split('\n')[0].Trim())));

    // where that name is taken the handler stays, and RDForms' ListBox raises a Click: it runs, at other times than before.
    [TestMethod]
    [DataRow(true, "HandlerNeverRan")]
    [DataRow(false, "HandlerNotMoved")]
    public void AUserFormListBoxsClick_RunsAtOtherTimes_WhereItCannotMove(bool multiSelect, string reason)
    {
        var use = Assert.ContainsSingle(UsesOfAList1sClick(multiSelect, "Private Sub List1_Click_Legacy()", "End Sub"));

        Assert.IsEmpty(use.Edits);
        Assert.AreEqual((FormCodeEffect.AnotherResult, reason), (use.Warning!.Effect, use.Warning.Reason));
    }

    private static IReadOnlyList<FormCodeUse> UsesOfAList1sClick(bool multiSelect, params string[] more)
    {
        var designer = new FormDescriptor("Dialog", FormDesignerKind.MSForms, new FormControlClass("MSForms", "UserForm"), new Dictionary<string, string>(),
            [new FormControlDescriptor("List1", new FormControlClass("MSForms", "ListBox"), null, null, [])]);
        var source = UserForm(["Private Sub List1_Click()", "End Sub", .. more]);
        var (composition, modules) = Compose([("Dialog.frm", source, ReadOnlyMemory<byte>.Empty)], _ => designer);

        return FormPortCode.UsesOf(RDCore.Forms.Porting.FormsPortMap.MSForms, ModuleOf("Dialog"), designer, source, FormScale.Twips, modules, composition,
            SuppressionsOfAList1(multiSelect ? RDCore.Forms.Model.ListBoxMultiSelect.Simple : RDCore.Forms.Model.ListBoxMultiSelect.None));
    }

    // a procedure that handled nothing, named like an event the control has in RDForms alone, starts to run: it is a warning's, and its types are RDForms'.
    [TestMethod]
    [DataRow("Private Sub List1_SelectionChanged()", "AnotherResult HandlerOfANewEvent: Private Sub List1_SelectionChanged()")]
    [DataRow("Private Sub Text1_Validated()", "AnotherResult HandlerOfANewEvent: Private Sub Text1_Validated()")]
    [DataRow("Private Sub Text1_Validate(Cancel As Boolean)", "", DisplayName = "an event VB6's TextBox has")]
    [DataRow("Private Sub Text1_Refill()", "", DisplayName = "no event")]
    [DataRow("Private Sub Nobody_Validated()", "", DisplayName = "no control")]
    public async Task AProcedureNamedLikeAnEventTheControlGains_HasAWarning(string header, string warned)
        => Assert.AreEqual(warned, await WarnedFor("Board", ("Board.frm", Board(header, "End Sub"))));

    [TestMethod]
    public async Task AUserFormsProcedureNamedLikeAnEventTheControlGains_HasAWarning()
        => Assert.AreEqual("AnotherResult HandlerOfANewEvent: Private Sub TextBox1_Validated()",
            await WarnedFor("ExampleView", [ExampleView("Private Sub TextBox1_Validated() | End Sub")]));

    [TestMethod]
    [DataRow("Private Sub Form_Load()", "AnotherResult HandlerOfANewEvent: Private Sub Form_Load()")]
    [DataRow("Private Sub Form_Refill()", "", DisplayName = "no event")]
    public async Task AUserFormsProcedureNamedLikeAnRDFormsFormsHandler_HasAWarning(string header, string warned)
        => Assert.AreEqual(warned, await WarnedFor("Dialog", ("Dialog.frm", UserForm(header, "End Sub"))));

    [TestMethod]
    public async Task AProcedureNamedLikeAnEventTheControlGains_HasTheTypesOfRDForms()
        => Assert.AreEqual("Private Sub List1_SelectionChanged(ByVal t As RDForms.TextBox) | End Sub",
            await BoardAfterPort("Private Sub List1_SelectionChanged(ByVal t As VB.TextBox) | End Sub"));

    // a module whose names are members of an RDForms form, and not of a VB6 form.
    private static readonly (string File, string Source) Module1 = ("Module1.bas", Lines("Attribute VB_Name = \"Module1\"", "Option Explicit",
        "Public Zoom As Long", "Public Copy() As Long", "Public Const CanUndo As Long = 3", "Public Enum Action", "    Cut", "End Enum",
        "Public Sub Paste()", "End Sub", "Public Sub Scroll(ByVal x As Long, ByVal y As Long)", "End Sub",
        "Public Function Repaint(ByVal x As Long) As Long", "End Function"));

    // the form's members are found before the project's: a name of the project that the ported form has a member of is written after its module's.
    [TestMethod]
    [DataRow("Paste", "Module1.Paste")]
    [DataRow("Call Paste", "Call Module1.Paste")]
    [DataRow("Scroll n, 2", "Module1.Scroll n, 2")]
    [DataRow("n = Repaint(n)", "n = Module1.Repaint(n)")]
    [DataRow("Zoom = n", "Module1.Zoom = n")]
    [DataRow("n = Zoom", "n = Module1.Zoom")]
    [DataRow("Const c As Long = CanUndo + 1", "Const c As Long = Module1.CanUndo + 1")]
    [DataRow("n = Cut", "n = Module1.Cut", DisplayName = "an enumeration's member")]
    [DataRow("ReDim Copy(5)", "ReDim Module1.Copy(5)")]
    [DataRow("Run ctl, AddressOf Paste, s", "Run ctl, AddressOf Module1.Paste, s")]
    [DataRow("cmdOK.Left = Zoom + 1", "cmdOK.Left = (Module1.Zoom + 1) / 15", DisplayName = "in a length")]
    public async Task AProjectsName_TheFormGains_IsQualified(string statement, string written)
        => Assert.AreEqual(written, await Rewritten("Board", "Board.rdform", ("Board.frm", Board(Procedure(statement))), Module1));

    [TestMethod]
    [DataRow("Refresh", "Module1.Refresh")]
    [DataRow("n = Count", "n = Module1.Count")]
    public async Task AProjectsName_AUserFormGains_IsQualified(string statement, string written)
        => Assert.AreEqual(written, await Rewritten("Dialog", "Dialog.rdform", ("Dialog.frm", UserForm(Procedure(statement))),
            ("Module1.bas", Lines("Attribute VB_Name = \"Module1\"", "Public Count As Long", "Public Sub Refresh()", "End Sub"))));

    // the names are the ones the two libraries tell apart, and not a list of the port's.
    [TestMethod]
    public async Task EveryNameTheFormGains_IsQualified()
    {
        static IEnumerable<string> MembersOfTheForm(string library)
            => RDCore.Forms.Libraries.RDFormsLibraries.Instance.TryGet(library, out var description)
                ? description.Classes.Single(declared => declared.Name == "Form").Members.Select(member => member.Name)
                : [];
        var gained = MembersOfTheForm(RDCore.Forms.Libraries.RDFormsLibraries.RDForms)
            .Except(MembersOfTheForm(RDCore.Forms.Libraries.RDFormsLibraries.VB), StringComparer.OrdinalIgnoreCase)
            .Where(name => !name.StartsWith('_')).ToArray();
        Assert.Contains("Zoom", gained);

        var written = await Rewritten("Board", "Board.rdform", ("Board.frm", Board(Procedure(string.Join(" | ", gained.Select(name => $"n = {name}"))))),
            ("Module1.bas", Lines(["Attribute VB_Name = \"Module1\"", .. gained.Select(name => $"Public Const {name} As Long = 1")])));

        Assert.AreEqual(string.Join(" | ", gained.Select(name => $"n = Module1.{name}")), written);
    }

    // each name of Board's code the port changes or warns about, in a project of the name, or of none that is known.
    private static string NamesOf(string board, string? project, params (string File, string Source)[] others)
    {
        var designer = FormDesigner.Read(board)!;
        var (composition, modules) = Compose(WithoutCompanions([("Board.frm", board), .. others]), project: project);
        return string.Join(", ", FormPortCode.UsesOf(RDCore.Forms.Porting.FormsPortMap.VB6, ModuleOf("Board"), designer, board, FormScale.Twips, modules, composition)
            .Select(use => use.Warning is { } warning
                ? $"{warning.Effect} {warning.Reason}: {use.Written}"
                : string.Concat(use.Edits.Select(edit => edit.Before)) + use.Written));
    }

    private static (string File, string Source) ModuleNamed(string name)
        => ($"{name}.bas", Lines($"Attribute VB_Name = \"{name}\"", "Public Sub Start()", "End Sub", "Public Sub Paste()", "End Sub"));

    // where the module's name means something else in the form, the project's name comes first; where the project's is not known, the name has a warning.
    [TestMethod]
    [DataRow("", "n = Zoom", "Module1.Zoom", "Module1.Zoom", DisplayName = "nothing hides it")]
    [DataRow("", "Dim Module1 As Long | n = Zoom", "Project1.Module1.Zoom", "Fails NameOfTheForm: Zoom", DisplayName = "a local")]
    [DataRow("Private Module1 As Long", "n = Zoom", "Project1.Module1.Zoom", "Fails NameOfTheForm: Zoom", DisplayName = "a variable of the form")]
    public void AQualifierThatIsHidden_TakesTheProjects(string declared, string statements, string written, string withoutAProject)
    {
        var board = Board([declared, .. Procedure(statements)]);

        Assert.AreEqual(written, NamesOf(board, "Project1", Module1));
        Assert.AreEqual(withoutAProject, NamesOf(board, null, Module1));
    }

    [TestMethod]
    public void AQualifierThatAControlHides_TakesTheProjects()
        => Assert.AreEqual("Project1.Module1.Zoom", NamesOf(Board(Procedure("n = Zoom")).Replace("Text1", "Module1"), "Project1", Module1));

    [TestMethod]
    [DataRow("Zoom.Start", "Project1.Zoom", "DoesNotCompile NameOfTheForm: Zoom")]
    [DataRow("Paste", "Project1.Zoom.Paste", "Fails NameOfTheForm: Paste")]
    public void AModuleNamedLikeAMemberTheFormGains_TakesTheProjects(string statement, string written, string withoutAProject)
    {
        var board = Board(Procedure(statement));

        Assert.AreEqual(written, NamesOf(board, "Project1", ModuleNamed("Zoom")));
        Assert.AreEqual(withoutAProject, NamesOf(board, null, ModuleNamed("Zoom")));
    }

    [TestMethod]
    public void AFormNamedLikeAMemberTheFormGains_TakesTheProjects()
        => Assert.AreEqual("Project1.Zoom", NamesOf(Board(Procedure("Zoom.Show")), "Project1", ("Zoom.frm", Other().Replace("Other", "Zoom"))));

    // the members of an enumeration of the form's module are not found before the form's: the enumeration's name tells them apart.
    [TestMethod]
    [DataRow("n = Copy", "Action.Copy")]
    [DataRow("Dim Action As Long | n = Copy", "DoesNotCompile NameOfTheForm: Copy")]
    public void AnEnumerationMemberOfTheForm_IsQualifiedByItsEnumeration(string statements, string written)
        => Assert.AreEqual(written, NamesOf(Board(["Private Enum Action", "    Copy", "    Paste", "End Enum", .. Procedure(statements)]), "Project1"));

    // what the form's module declares is found before its members, and a type, a label, an event and a member after a dot are looked up apart.
    [TestMethod]
    [DataRow("Dim Zoom As Long | Zoom = 5", "", DisplayName = "a local")]
    [DataRow("Zoom = 5", "Private Zoom As Long", DisplayName = "a variable of the form")]
    [DataRow("Paste", "Private Sub Paste() | End Sub", DisplayName = "a procedure of the form")]
    [DataRow("n = Len(Caption)", "", DisplayName = "a member the old form has")]
    [DataRow("ctl.Zoom = 5", "", DisplayName = "a member of an object")]
    [DataRow("Set ctl = New Cut", "", DisplayName = "a class after New")]
    [DataRow("If TypeOf ctl Is Cut Then n = 1", "", DisplayName = "a class after Is")]
    [DataRow("RaiseEvent Paste", "Public Event Paste()", DisplayName = "an event")]
    [DataRow("GoTo Paste | Paste: | n = 1", "", DisplayName = "a line label")]
    public async Task ANameTheFormGains_ThatIsNotLookedUpInTheForm_Stands(string statements, string declared)
    {
        // a procedure is written after the module's declarations.
        string[] code = declared.StartsWith("Private Sub", StringComparison.Ordinal)
            ? [.. Procedure(statements), .. declared.Split(" | ")]
            : [declared, .. Procedure(statements)];
        (string, string)[] files = [("Board.frm", Board(code)), Module1, ("Cut.cls", Widget.Replace("Widget", "Cut"))];

        Assert.AreEqual(statements, await Rewritten("Board", "Board.rdform", files));
        Assert.AreEqual(string.Empty, await WarnedFor("Board", files));
    }

    [TestMethod]
    public void AControlNamedLikeAMemberTheFormGains_Stands()
        => Assert.AreEqual(string.Empty, NamesOf(Board(Procedure("Zoom.Caption = s")).Replace("cmdOK", "Zoom"), "Project1", Module1));

    [TestMethod]
    public async Task ANameTheFormGains_InAnotherModule_Stands()
        => Assert.AreEqual("Zoom = 5", await Rewritten("Board", "Helpers.bas", ("Board.frm", Board()), Module1,
            ("Helpers.bas", Lines(["Attribute VB_Name = \"Helpers\"", "Option Explicit", .. Procedure("Zoom = 5")]))));

    // without Option Explicit a procedure declares the variable where it first names it: one warning says so.
    [TestMethod]
    public async Task AVariableNotDeclared_ThatTheFormGainsAMemberOf_HasOneWarning()
        => Assert.AreEqual("Fails NotDeclared: Zoom = 5",
            await WarnedFor("Board", ("Board.frm", Board(Procedure("Zoom = 5 | Zoom = 6")).Replace("Option Explicit\r\n", ""))));

    // ScrollTop is a member that RD-VBA adds to VB.Form: VB6's form does not have it, so VB6's code names a variable.
    [TestMethod]
    public async Task AVariableNotDeclared_ThatVisualBasic6sFormHasOnlyAsAnAddition_HasOneWarning()
        => Assert.AreEqual("AnotherResult NotDeclared: ScrollTop = 5",
            await WarnedFor("Board", ("Board.frm", Board(Procedure("ScrollTop = 5 | ScrollTop = 6")).Replace("Option Explicit\r\n", ""))));

    // a member of the old form's class is a variable to nobody, whether or not the project references the library the class is of.
    [TestMethod]
    public async Task AFormsOwnMember_WithoutOptionExplicit_HasNoWarning()
        => Assert.AreEqual(string.Empty,
            await WarnedFor("Board", ("Board.frm", Board(Procedure("Caption = \"x\"")).Replace("Option Explicit\r\n", ""))));

    [TestMethod]
    [DataRow(true, DisplayName = "the project references MSForms")]
    [DataRow(false, DisplayName = "it does not")]
    public void AUserFormsOwnMember_WithoutOptionExplicit_HasNoWarning(bool isReferenced)
    {
        var source = UserForm(Procedure("Caption = \"x\"")).Replace("Option Explicit\r\n", "");
        var (composition, modules) = Compose(WithoutCompanions([("Dialog.frm", source)]), libraries: isReferenced ? null : LibrariesOf());

        Assert.IsEmpty(FormPortCode.UsesOf(RDCore.Forms.Porting.FormsPortMap.MSForms, ModuleOf("Dialog"), modules.Single().Parse.Designer, source, FormScale.Twips,
            modules, composition));
    }

    [TestMethod]
    public void AModuleWithASyntaxError_RefusesTheForm_WhoseUsesAreNotAllKnown()
    {
        var port = Port("Board", ("Board.frm", Board()), ("Helpers.bas", Lines("Attribute VB_Name = \"Helpers\"", "Public Sub Run(", "End Sub")));

        Assert.AreEqual("portForm.notChecked", port.Refusal?.Code);
        StringAssert.Contains(port.Refusal!.Message, "Helpers");
    }
}
