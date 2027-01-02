using System.Globalization;
using System.IO.Abstractions.TestingHelpers;
using System.Text.RegularExpressions;
using RDCore.Parsing;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.SDK.Client;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Symbols;
using RDCore.Tests.Cli;
using RDCore.Tests.External;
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

    // what the port reads of a UserForm whose ListBox List1 has the given SelectionMode, MSForms' MultiSelect: which map rows' NeverRaisedWhen hold for its controls.
    internal static Func<string, RDCore.Forms.Porting.EventSuppression, bool> SuppressionsOfAList1(RDCore.Forms.Model.SelectionMode selectionMode)
    {
        var root = new RDCore.Forms.Model.ComponentInstance(RDCore.Forms.Model.ComponentClasses.Form, "Dialog");
        new RDCore.Forms.Model.ComponentInstance(RDCore.Forms.Model.ComponentClasses.ListBox, "List1")
            .Set(RDCore.Forms.Model.Properties.SelectionMode, selectionMode).SetContainer(root);
        return FormPorter.SuppressionsOf(new RDCore.Forms.Model.FormDefinition(root));
    }

    private static string Lines(params string[] lines) => string.Join("\r\n", lines) + "\r\n";

    // the VB library a VB6 project sees, and the one a VBA project's UserForm reference gives it.
    private static readonly Lazy<IReadOnlyList<Symbol>> Libraries = new(() => LibrariesOf(new RDCoreReference { Name = "MSForms" }));

    // what a project of UserForms sees, which has no VB: a class named alone is MSForms'.
    internal static readonly Lazy<IReadOnlyList<Symbol>> UserFormLibraries = new(() => LibrariesOf(SupportedLanguages.RDVBA, new RDCoreReference { Name = "MSForms" }));

    private static IReadOnlyList<Symbol> LibrariesOf(params RDCoreReference[] references) => LibrariesOf(SupportedLanguages.VB6, references);

    internal static IReadOnlyList<Symbol> LibrariesOf(SupportedLanguage language, params RDCoreReference[] references) => [.. new LibrarySymbolProvider(Root,
        LibrarySymbolProvider.Load(ShippedLibrariesTests.Platform, references, language), true).ProvideSymbols()];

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

    internal static string Board(params string[] code) => Lines([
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

    internal static string UserForm(params string[] code) => Lines([
        "VERSION 5.00",
        "Begin {C62A69F0-16DC-11CE-9E98-00AA00574A4F} Dialog ",
        "   Caption         =   \"Dialog\"",
        "End",
        "Attribute VB_Name = \"Dialog\"",
        "Attribute VB_PredeclaredId = True",
        "Option Explicit",
        .. code]);

    // a form with a ProgressBar of a library, and VB's two scroll bars.
    private static string Meters(string library, params string[] code) => Lines([
        "VERSION 5.00",
        "Begin VB.Form Meters ",
        "   Caption         =   \"Meters\"",
        $"   Begin {library}.ProgressBar ProgressBar1 ",
        "      Height          =   330",
        "   End",
        "   Begin VB.HScrollBar HScroll1 ",
        "      Height          =   330",
        "   End",
        "   Begin VB.VScrollBar VScroll1 ",
        "      Height          =   330",
        "   End",
        "End",
        "Attribute VB_Name = \"Meters\"",
        "Attribute VB_PredeclaredId = True",
        "Option Explicit",
        .. code]);

    // what a project that references MSCOMCTL.OCX sees. COMCTL32.OCX has no description: nothing is known of its classes but their names.
    private static readonly Lazy<IReadOnlyList<Symbol>> CommonControls = new(() => LibrariesOf(new RDCoreReference { Name = "MSComctlLib" }));

    private static readonly string Widget = Lines("VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", "Attribute VB_Name = \"Widget\"", "Public Left As Long");

    internal static string[] Procedure(string statements)
        => ["Public Sub Run(ByVal ctl As Object, ByRef n As Long, ByVal s As String)", .. statements.Split(" | "), "End Sub"];

    private static FormPort Port(string form, params (string File, string Source)[] files) => Port(form, libraries: null, files);

    private static FormPort Port(string form, IReadOnlyList<Symbol>? libraries, params (string File, string Source)[] files)
    {
        var (composition, modules) = Compose(WithoutCompanions(files), libraries: libraries);
        var file = new Uri(Path.Combine(Path.GetTempPath(), "rdcore-form-porter", $"{form}.frm"));
        return FormPorter.Port(
            new FormPortRequest(ModuleOf(form), file, files.Single(each => each.File == $"{form}.frm").Source, false, _ => false, null, null,
                new(ProjectScreenUnit.Twips)),
            composition, modules);
    }

    private static readonly string Folder = Path.Combine(Path.GetTempPath(), "rdcore-form-porter");

    internal static IReadOnlyList<Companioned> WithoutCompanions(IEnumerable<(string File, string Source)> files)
        => [.. files.Select(file => (file.File, file.Source, ReadOnlyMemory<byte>.Empty))];

    // the port of a form that is not refused, and the files it leaves.
    // unit is what the project's Screen is in once it is ported, twips unless a test says otherwise.
    internal static async Task<(FormPort Port, MockFileSystem Files)> Ported(
        string form, IReadOnlyList<Companioned> files, IReadOnlyList<Symbol>? libraries = null, FormPortUnit? unit = null)
    {
        var (composition, modules) = Compose(files, libraries: libraries);
        var frm = files.Single(each => each.File == $"{form}.frm");
        var port = FormPorter.Port(new FormPortRequest(ModuleOf(form), new Uri(Path.Combine(Folder, frm.File)), frm.Source, false, _ => false,
            frm.Companion.IsEmpty ? null : frm.Companion.ToArray(), null, unit ?? new(ProjectScreenUnit.Twips)), composition, modules);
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

    // a warning that says first that it holds only for a control of a ported form.
    private static bool IsOfAPortedFormOnly(RefactorNotice finding)
        => finding.Message.StartsWith(FormPorter.Format("OfAPortedFormOnly", string.Empty), StringComparison.Ordinal);

    // the effect a warning about the code starts with, after that condition; none for any other finding.
    private static FormCodeEffect? EffectOf(RefactorNotice finding)
        => Enum.GetValues<FormCodeEffect>()
            .Where(effect => finding.Message[(IsOfAPortedFormOnly(finding) ? FormPorter.Format("OfAPortedFormOnly", string.Empty).Length : 0)..]
                .StartsWith(FormPorter.Format($"Effect{effect}", string.Empty), StringComparison.Ordinal))
            .Select(effect => (FormCodeEffect?)effect).SingleOrDefault();

    // each warning about the code, in order: what the line does, the reason, and the line the warning is at, as the port leaves it.
    internal static async Task<string> WarnedFor(
        string form, IReadOnlyList<Companioned> files, IReadOnlyList<Symbol>? libraries = null, FormPortUnit? unit = null)
    {
        var (port, ported) = await Ported(form, files, libraries, unit);
        return string.Join(", ", port.Findings.Where(finding => EffectOf(finding) is not null).Select(warning =>
        {
            var at = warning.Location!.Value;
            var reason = warning.Code.Split('.')[1];
            var line = ported.File.ReadAllLines(at.Uri.LocalPath)[at.Range.Start.Line].Trim();
            return $"{(IsOfAPortedFormOnly(warning) ? "OfAPortedFormOnly " : "")}{EffectOf(warning)} {char.ToUpperInvariant(reason[0])}{reason[1..]}: {line}";
        }));
    }

    private static Task<string> WarnedFor(string form, params (string File, string Source)[] files) => WarnedFor(form, WithoutCompanions(files));

    // the statements between the header of Run and its end, in the files the port leaves.
    private static Task<string> Rewritten(string form, string module, params (string File, string Source)[] files)
        => Rewritten(form, module, files, null, null);

    internal static async Task<string> Rewritten(
        string form, string module, (string File, string Source)[] files, IReadOnlyList<Symbol>? libraries, FormPortUnit? unit)
    {
        var (_, fileSystem) = await Ported(form, WithoutCompanions(files), libraries, unit);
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

    // VB's Screen and Printer have a Width and a Height in twips, which no port changes: only the form's own length is converted beside them. The name
    // Screen is RDForms' in the ported form, in pixels, so VB's is written there after its library; in the other modules it is VB's still.
    [TestMethod]
    [DataRow("Board.rdform", "n = Screen.Width", "n = VB.Screen.Width")]
    [DataRow("Board.rdform", "n = VB.Screen.Width", "n = VB.Screen.Width")]
    [DataRow("Board.rdform", "Dim seen As Screen | Set seen = screen", "Dim seen As VB.Screen | Set seen = VB.screen")]
    [DataRow("Board.rdform", "If TypeOf ctl Is Screen Then n = 1", "If TypeOf ctl Is VB.Screen Then n = 1")]
    [DataRow("Board.rdform", "Screen: | GoTo Screen", "Screen: | GoTo Screen", DisplayName = "a line label")]
    [DataRow("Board.rdform", "Dim Screen As Long | n = Screen", "Dim Screen As Long | n = Screen", DisplayName = "a variable of the name")]
    [DataRow("Board.rdform", "n = Clipboard.GetFormat(1)", "n = Clipboard.GetFormat(1)", DisplayName = "Clipboard, which is VB's in every module")]
    [DataRow("Board.rdform", "n = Printer.Height", "n = Printer.Height")]
    [DataRow("Board.rdform", "With Screen | n = .Width | End With", "With VB.Screen | n = .Width | End With")]
    [DataRow("Board.rdform", "Me.Left = (Screen.Width - Me.Width) / 2", "Me.Left = (VB.Screen.Width - CSng(Me.Width * 15)) / 30")]
    [DataRow("Board.rdform", "Me.Left = Screen.Width", "Me.Left = VB.Screen.Width / 15")]
    [DataRow("Board.rdform", "n = Me.Width / Screen.TwipsPerPixelX", "n = CSng(Me.Width * 15) / VB.Screen.TwipsPerPixelX")]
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

    [TestMethod]
    public async Task ALengthOfTheScreen_WhereSomethingHidesVB_HasAWarning()
    {
        (string, string) form = ("Board.frm", Board(Procedure("Dim VB As Long | n = Screen.Width")));

        Assert.AreEqual("AnotherResult ScreenInPixels: n = Screen.Width", await WarnedFor("Board", form));
        Assert.AreEqual("Dim VB As Long | n = Screen.Width", await Rewritten("Board", "Board.rdform", form));
    }

    // an RD-VBA project references VB only where it says so: with no VB, the ported form's Screen is RDForms', in pixels as the project is.
    [TestMethod]
    [DataRow(false, "n = Screen.Width", "n = CSng(Screen.Width * 15)")]
    [DataRow(true, "n = Screen.Width", "n = CSng(Screen.Width * 15)", DisplayName = "the project references RDForms")]
    [DataRow(false, "With Screen | n = .Width | End With", "With Screen | n = CSng(.Width * 15) | End With")]
    [DataRow(false, "n = Me.Width / Screen.TwipsPerPixelX", "n = Me.Width / Screen.TwipsPerPixelX")]
    [DataRow(false, "Me.Left = (Screen.Width - Me.Width) / 2", "Me.Left = (Screen.Width - Me.Width) / 2")]
    [DataRow(false, "Screen.MousePointer = 11", "Screen.MousePointer = 11", DisplayName = "the pointer has no unit")]
    public async Task ALengthOfTheScreen_InAProjectWithNoVB_IsConverted_WithNoWarning(bool referencesRDForms, string statement, string written)
    {
        RDCoreReference[] references = referencesRDForms ? [new() { Name = "RDForms" }] : [];
        IReadOnlyList<Symbol> libraries = [.. new LibrarySymbolProvider(
            Root, LibrarySymbolProvider.Load(ShippedLibrariesTests.Platform, references, SupportedLanguages.RDVBA), true).ProvideSymbols()];
        (string, string)[] files = [("Board.frm", Board(Procedure(statement)))];
        var pixels = new FormPortUnit(ProjectScreenUnit.Pixels);

        Assert.AreEqual(written, await Rewritten("Board", "Board.rdform", files, libraries, pixels));
        Assert.AreEqual(string.Empty, await WarnedFor("Board", WithoutCompanions(files), libraries, pixels));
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

    // Board with the Line inForm and the PictureBox Picture1, which holds the Line inPicture; and, where it is framed, a Frame that holds the Lines inFrame and
    // inOther.
    private static string BoardWithLines(bool isFramed, string scaleMode, params string[] code)
    {
        static string[] Line(string name) => [$"Begin VB.Line {name} ", "   X1              =   0", "   X2              =   900", "End"];
        string[] frame = isFramed ? ["Begin VB.Frame Frame1 ", "   Height          =   330", .. Line("inFrame"), .. Line("inOther"), "End"] : [];
        return Board(code).Replace("   Begin VB.CommandButton cmdOK ", Lines([$"   ScaleMode       =   {scaleMode}", .. Line("inForm"),
            "Begin VB.PictureBox Picture1 ", "   Height          =   330", .. Line("inPicture"), "End", .. frame]) + "   Begin VB.CommandButton cmdOK ");
    }

    // the ends of a Line are in the scale of what holds it, in VB6 and in RDForms: they stand, whatever the scale, with no warning, and so do those of an
    // object the port does not know where the form has no Line in a Frame, which has no scale: twips in VB6, and pixels in RDForms.
    [TestMethod]
    [DataRow(false, "inForm.X1 = 150 | n = inForm.Y2", "inForm.X1 = 150 | n = inForm.Y2", "")]
    [DataRow(false, "inPicture.X1 = 150", "inPicture.X1 = 150", "")]
    [DataRow(false, "ctl.X1 = 150", "ctl.X1 = 150", "")]
    [DataRow(false, "CallByName inForm, \"X1\", VbLet, 150", "CallByName inForm, \"X1\", VbLet, 150", "")]
    [DataRow(true, "inForm.X1 = 150 | inPicture.X1 = 150", "inForm.X1 = 150 | inPicture.X1 = 150", "")]
    [DataRow(true, "CallByName inForm, \"X1\", VbLet, 150", "CallByName inForm, \"X1\", VbLet, 150", "")]
    [DataRow(true, "inFrame.X1 = 150 | n = inFrame.Y2", "inFrame.X1 = 10 | n = CSng(inFrame.Y2 * 15)", "")]
    [DataRow(true, "With inFrame | .X2 = .X1 + n | End With", "With inFrame | .X2 = (CSng(.X1 * 15) + n) / 15 | End With", "")]
    [DataRow(true, "inFrame.X1 = inOther.X1", "inFrame.X1 = inOther.X1", "")]
    [DataRow(true, "inFrame.X1 = inForm.X1", "inFrame.X1 = inForm.X1 / 15", "")]
    [DataRow(true, "inForm.X1 = inFrame.X1", "inForm.X1 = CSng(inFrame.X1 * 15)", "")]
    [DataRow(true, "ctl.X1 = 150", "ctl.X1 = 150", "AnotherResult EndOfALine: ctl.X1 = 150")]
    [DataRow(true, "CallByName inFrame, \"X1\", VbLet, 150", "CallByName inFrame, \"X1\", VbLet, 150",
        "AnotherResult EndOfALine: CallByName inFrame, \"X1\", VbLet, 150")]
    public async Task TheEndsOfALine_AreConverted_InAFrameAlone(bool isFramed, string statements, string written, string warned)
    {
        foreach (var scaleMode in new[] { "1", "3" })
        {
            (string, string) form = ("Board.frm", BoardWithLines(isFramed, scaleMode, Procedure(statements)));

            Assert.AreEqual(written, await Rewritten("Board", "Board.rdform", form), scaleMode);
            Assert.AreEqual(warned, await WarnedFor("Board", form), scaleMode);
        }
    }

    // beside a control's length, which is in the form's scale, the end of a Line in a Frame is in twips.
    [TestMethod]
    [DataRow("1", "cmdOK.Left = inFrame.X1", "cmdOK.Left = inFrame.X1")]
    [DataRow("1", "inFrame.X1 = cmdOK.Left", "inFrame.X1 = cmdOK.Left")]
    [DataRow("4", "inFrame.X1 = 150", "inFrame.X1 = 10")]
    public async Task TheEndOfALineInAFrame_BesideAControlsLength(string scaleMode, string statement, string written)
        => Assert.AreEqual(written, await Rewritten("Board", "Board.rdform", ("Board.frm", BoardWithLines(true, scaleMode, Procedure(statement)))));

    // Scale with no points is ScaleMode = 1 in VB6, and pixels in RDForms.
    [TestMethod]
    [DataRow("Scale", "ScaleMode = 1", "")]
    [DataRow("Me.Scale ' twips", "Me.ScaleMode = 1 ' twips", "")]
    [DataRow("Picture1.Scale", "Picture1.ScaleMode = 1", "")]
    [DataRow("With Picture1 | .Scale | End With", "With Picture1 | .ScaleMode = 1 | End With", "")]
    [DataRow("If n > 0 Then Scale Else Beep", "If n > 0 Then ScaleMode = 1 Else Beep", "")]
    [DataRow("Scale (0, 0)-(100, 50)", "Scale (0, 0)-(100, 50)", "")]
    [DataRow("Printer.Scale", "Printer.Scale", "")]
    [DataRow("ctl.Scale", "ctl.Scale", "AnotherResult ScaleReset: ctl.Scale")]
    public async Task ScaleWithNoPoints_GoesBackToTwips(string statements, string written, string warned)
    {
        (string, string) form = ("Board.frm", BoardWithLines(false, "1", Procedure(statements)));

        Assert.AreEqual(written, await Rewritten("Board", "Board.rdform", form));
        Assert.AreEqual(warned, await WarnedFor("Board", form));
    }

    [TestMethod]
    public async Task ScaleWithNoPoints_InAnotherModule_GoesBackToTwips()
        => Assert.AreEqual("Board.ScaleMode = 1", await Rewritten("Board", "Helpers.bas", ("Board.frm", Board()),
            ("Helpers.bas", Lines(["Attribute VB_Name = \"Helpers\"", "Option Explicit", .. Procedure("Board.Scale")]))));

    // a PictureBox the code makes is in twips in VB6, and in pixels in RDForms.
    [TestMethod]
    [DataRow("Dim p As Object | Set p = Controls.Add(\"VB.PictureBox\", \"pic\")",
        "Dim p As Object | Set p = Controls.Add(\"RDForms.PictureBox\", \"pic\"): p.ScaleMode = 1", "")]
    [DataRow("Dim p As Object | If n > 0 Then Set p = Me.Controls.Add(\"VB.PictureBox\", s) Else Beep",
        "Dim p As Object | If n > 0 Then Set p = Me.Controls.Add(\"RDForms.PictureBox\", s): p.ScaleMode = 1 Else Beep", "")]
    [DataRow("Me.Controls.Add \"VB.PictureBox\", \"pic\"", "Me.Controls.Add \"RDForms.PictureBox\", \"pic\": Me.Controls(\"pic\").ScaleMode = 1", "")]
    [DataRow("Call Controls.Add(\"VB.PictureBox\", s)", "Call Controls.Add(\"RDForms.PictureBox\", s): Controls(s).ScaleMode = 1", "")]
    [DataRow("Const Named As String = \"pic\" | Controls.Add \"VB.PictureBox\", Named",
        "Const Named As String = \"pic\" | Controls.Add \"RDForms.PictureBox\", Named: Controls(Named).ScaleMode = 1", "", DisplayName = "a constant")]
    [DataRow("Controls.Add \"VB.PictureBox\", \"pic\" & n", "Controls.Add \"RDForms.PictureBox\", \"pic\" & n",
        "AnotherResult AddedScale: Controls.Add \"RDForms.PictureBox\", \"pic\" & n")]
    [DataRow("With Controls.Add(\"VB.PictureBox\", \"pic\") | .Visible = True | End With",
        "With Controls.Add(\"RDForms.PictureBox\", \"pic\") | .Visible = True | End With",
        "AnotherResult AddedScale: With Controls.Add(\"RDForms.PictureBox\", \"pic\")")]
    [DataRow("ctl.Controls.Add \"VB.PictureBox\", \"pic\"", "ctl.Controls.Add \"VB.PictureBox\", \"pic\"",
        "AnotherResult AddedScale: ctl.Controls.Add \"VB.PictureBox\", \"pic\"")]
    [DataRow("Controls.Add \"VB.Label\", \"pic\"", "Controls.Add \"RDForms.Label\", \"pic\"", "", DisplayName = "a Label, which has no scale")]
    public async Task APictureBoxTheCodeMakes_IsInTwips(string statements, string written, string warned)
    {
        (string, string) form = ("Board.frm", Board(Procedure(statements)));
        var order = $"AnotherResult OrderOfVisualBasic: {written.Split(" | ").First(line => line.Contains("Controls.Add", StringComparison.Ordinal))}";

        Assert.AreEqual(written, await Rewritten("Board", "Board.rdform", form));
        Assert.AreEqual(warned.Length == 0 ? order : $"{order}, {warned}", await WarnedFor("Board", form));
    }

    // the scale is set on the line of the call, with what it names written again: not where that runs code, which may give another form or another name.
    [TestMethod]
    [DataRow("Again.Controls.Add \"VB.PictureBox\", \"pic\"", "Again.Controls.Add \"RDForms.PictureBox\", \"pic\"")]
    [DataRow("Controls.Add \"VB.PictureBox\", NextName", "Controls.Add \"RDForms.PictureBox\", NextName")]
    [DataRow("Set Kept = Controls.Add(\"VB.PictureBox\", \"pic\")", "Set Kept = Controls.Add(\"RDForms.PictureBox\", \"pic\")")]
    public async Task APictureBoxTheCodeMakes_HasAWarning_WhereNamingItAgainRunsCode(string statement, string written)
    {
        (string, string) form = ("Board.frm", Board([.. Procedure(statement), "Private Function Again() As Board", "End Function", "Private Function NextName() As String", "End Function",
            "Private Property Get Kept() As Object", "End Property", "Private Property Set Kept(ByVal o As Object)", "End Property"]));

        Assert.AreEqual(written, await Rewritten("Board", "Board.rdform", form));
        StringAssert.Contains(await WarnedFor("Board", form), $"AnotherResult AddedScale: {written}");
    }

    // a member RDForms has under another name takes it wherever the code reaches it by the form or one of its controls, and what is around it stays as written.
    [TestMethod]
    [DataRow("Text1.Text = s", "Text1.Value = s")]
    [DataRow("s = Me.Text1.Text", "s = Me.Text1.Value")]
    [DataRow("With Text1 | .Text = s | End With", "With Text1 | .Value = s | End With")]
    [DataRow("With Me | .Text1.Text = .Combo1.Text | End With", "With Me | .Text1.Value = .Combo1.Value | End With")]
    [DataRow("Opt(0).Alignment = n", "Opt(0).CheckAlign = n", DisplayName = "an element of a control array")]
    [DataRow("Run ctl, List1.ListIndex, s", "Run ctl, List1.SelectedIndex, s", DisplayName = "a ByRef argument")]
    [DataRow("Dim t As VB.TextBox | Set t = Text1 | t.Text = s", "Dim t As RDForms.TextBox | Set t = Text1 | t.Value = s")]
    [DataRow("Dim c As Object | Set c = Text1 | c.Text = s", "Dim c As Object | Set c = Text1 | c.Value = s", DisplayName = "a control whose class nothing says")]
    [DataRow("Me.Controls(\"Text1\").Text = s", "Me.Controls(\"Text1\").Value = s", DisplayName = "a control of the form by its name in a string")]
    [DataRow("DrawWidth = n | Me.DrawWidth = n | Board.DrawWidth = n", "LineWidth = n | Me.LineWidth = n | Board.LineWidth = n", DisplayName = "the form's own")]
    [DataRow("text1.text   =  s  ' Text1.Text", "text1.Value   =  s  ' Text1.Text", DisplayName = "the layout and a comment")]
    [DataRow("s = \"Text1.Text\" & Text1.Text", "s = \"Text1.Text\" & Text1.Value", DisplayName = "a string")]
    [DataRow("s = Text1 _ |     .Text & _ |     Combo1.Text", "s = Text1 _ |     .Value & _ |     Combo1.Value", DisplayName = "continued lines")]
    [DataRow("cmdOK.Left = Text1.Text", "cmdOK.Left = Text1.Value / 15", DisplayName = "last in a length")]
    [DataRow("cmdOK.Left = DrawWidth + n", "cmdOK.Left = (LineWidth + n) / 15", DisplayName = "first in a length")]
    [DataRow("n = Cell(List1.ListIndex).Left", "n = CSng(Cell(List1.SelectedIndex).Left * 15)", DisplayName = "inside a length that is read")]
    public async Task AMemberRDFormsNamesOtherwise_TakesItsName(string statements, string written)
    {
        Assert.AreEqual(written, await RewrittenInBoard(statements));
        Assert.AreEqual(string.Empty, await WarnedFor("Board", ("Board.frm", Board(Procedure(statements)))));
    }

    // in the form's module, a parameter that is declared as a class of the library is RDForms', and takes no other library's object.
    [TestMethod]
    public async Task AParameterOfAClassOfTheLibrary_IsRDForms_AndSoIsItsMember()
    {
        var files = WithoutCompanions([("Board.frm", Board("Private Sub Clear(ByVal box As TextBox)", "    box.Text = \"\"", "End Sub"))]);

        Assert.AreEqual("Private Sub Clear(ByVal box As RDForms.TextBox) |     box.Value = \"\" | End Sub", await CodeAfterPort("Board", "Board.rdform", files));
        Assert.AreEqual(string.Empty, await WarnedFor("Board", files));
    }

    // what may be of another form or of another class, and a new name that the code already has: the line stays, with a warning.
    [TestMethod]
    [DataRow("ctl.Text = s", FormCodeEffect.Fails)]
    [DataRow("CallByName Text1, \"Text\", VbLet, s", FormCodeEffect.Fails)]
    [DataRow("Screen.ActiveForm.DrawWidth = n", FormCodeEffect.Fails)]
    [DataRow("Dim LineWidth As Long | DrawWidth = n", FormCodeEffect.DoesNotCompile)]
    public async Task AMemberThatCannotTakeItsName_StaysAsItIs_WithAWarning(string statements, object effect)
    {
        (string, string) form = ("Board.frm", Board(Procedure(statements)));

        Assert.AreEqual(statements.Replace("Screen.", "VB.Screen."), await Rewritten("Board", "Board.rdform", form));
        Assert.AreEqual(effect, Assert.ContainsSingle(Port("Board", form).Findings.Select(EffectOf).Where(each => each is not null)));
    }

    // Me.LineWidth would be the form's own variable, whichever module writes it.
    [TestMethod]
    [DataRow("Board.rdform", "Me.DrawWidth = n")]
    [DataRow("Helpers.bas", "Board.DrawWidth = n")]
    public async Task AMemberOfTheForm_WhoseNewNameTheFormDeclares_KeepsItsName(string module, string statement)
        => Assert.AreEqual(statement, await Rewritten("Board", module,
            ("Board.frm", Board(["Public LineWidth As Long", .. module == "Board.rdform" ? Procedure(statement) : []])),
            ("Helpers.bas", Lines(["Attribute VB_Name = \"Helpers\"", "Option Explicit", .. module == "Helpers.bas" ? Procedure(statement) : []]))));

    // a value given to a member whose values are others is written as RDForms', where the code says which it is.
    [TestMethod]
    [DataRow("Check1.Value = 1", "Check1.Value = True")]
    [DataRow("Me.Check1.Value = 0  ' off", "Me.Check1.Value = False  ' off")]
    [DataRow("Check1.Value = vbGrayed", "Check1.Value = Null")]
    [DataRow("Many(0).Value = VBRUN.vbChecked", "Many(0).Value = True")]
    [DataRow("With Check1 | .Value = 2 | End With", "With Check1 | .Value = Null | End With")]
    [DataRow("Image1.Stretch = True", "Image1.PictureSizeMode = 1")]
    [DataRow("Image1.Stretch = False", "Image1.PictureSizeMode = 0")]
    [DataRow("Check1 = 1", "Check1 = True")]
    [DataRow("Many(0) = 1", "Many(0) = True")]
    [DataRow("Me!Check1 = 1", "Me!Check1 = True")]
    [DataRow("Me.Controls(\"Check1\") = 1", "Me.Controls(\"Check1\") = True")]
    public async Task AValueRDFormsWritesOtherwise_IsWrittenAsItsOwn(string statements, string written)
    {
        Assert.AreEqual(written, await RewrittenInBoard(statements));
        Assert.AreEqual(string.Empty, await WarnedFor("Board", ("Board.frm", Board(Procedure(statements)))));
    }

    // a value that is read or computed, that VB6 refuses, or whose name the code declares. A control named alone is named for its value.
    [TestMethod]
    [DataRow("n = Check1.Value", "AnotherResult Values: n = Check1.Value")]
    [DataRow("Check1.Value = n", "AnotherResult Values: Check1.Value = n")]
    [DataRow("Check1.Value = 3", "AnotherResult Values: Check1.Value = 3")]
    [DataRow("Const vbChecked As Long = 2 | Check1.Value = vbChecked", "AnotherResult Values: Check1.Value = vbChecked")]
    [DataRow("Check1 = n", "AnotherResult Values: Check1 = n")]
    [DataRow("n = Me.Check1", "AnotherResult Values: n = Me.Check1")]
    [DataRow("n = Many(0)", "AnotherResult Values: n = Many(0)")]
    [DataRow("n = Me!Check1", "AnotherResult Values: n = Me!Check1")]
    [DataRow("n = Me.Controls(\"Check1\")", "AnotherResult Values: n = Me.Controls(\"Check1\")")]
    [DataRow("ctl.Value = 1", "AnotherResult OfAClass: ctl.Value = 1")]
    [DataRow("With ctl | !Check1 = 1 | End With", "AnotherResult OfAClass: !Check1 = 1")]
    [DataRow("s = CStr(Check1)", "AnotherResult Values: s = CStr(Check1)")]
    [DataRow("Run Check1, n, s", "")]
    [DataRow("Image1.Stretch = n", "Fails RenamedValues: Image1.Stretch = n")]
    [DataRow("If Check1.Value = 1 Then n = 1", "AnotherResult Values: If Check1.Value = 1 Then n = 1", DisplayName = "compared: Null is neither equal nor different")]
    public async Task AValueRDFormsWritesOtherwise_StaysAsItIs_WithAWarning(string statements, string warned)
    {
        Assert.AreEqual(warned, await WarnedFor("Board", ("Board.frm", Board(Procedure(statements)))));
        Assert.AreEqual(statements, await RewrittenInBoard(statements));
    }

    // the texts say what to write from the map's row: its values, its name in RDForms, and the class it is of where the object is not known.
    [TestMethod]
    [DataRow("n = Check1.Value", "Value|0 = False, 1 = True, 2 = Null")]
    [DataRow("n = Image1.Stretch", "Stretch|PictureSizeMode|False = 0, True = 1")]
    [DataRow("ctl.Stretch = True", " Image|Stretch|PictureSizeMode|False = 0, True = 1")]
    [DataRow("ctl.Style = 0", " ListBox|CheckBoxes| ComboBox|DropDownStyle| CommandButton/CheckBox/OptionButton|ButtonStyle")]
    public void AWarning_SaysWhatRDFormsHas(string statement, string said)
    {
        var warning = Port("Board", ("Board.frm", Board(Procedure(statement)))).Findings.Single(finding => EffectOf(finding) is not null);

        foreach (var text in said.Split('|'))
        {
            StringAssert.Contains(warning.Message, text);
        }
    }

    // a member that one class has under another name and another class has as it was: only the classes it changes for are named.
    [TestMethod]
    public void AWarningOfAMember_DoesNotNameAClassItIsTheSameFor()
    {
        var message = Port("Dialog", ("Dialog.frm", UserForm("Public Sub Run(ByVal x As Object)", "x.Value = 1", "End Sub"))).Findings
            .Single(finding => EffectOf(finding) is not null).Message;

        StringAssert.Contains(message, "ListBox");
        StringAssert.Contains(message, "SelectedValue");
        StringAssert.Contains(message, "MultiPage/TabStrip");
        StringAssert.Contains(message, "SelectedIndex");
        Assert.DoesNotContain("ComboBox", message);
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
    [DataRow("Public Sub Text1_DblClick()", "NeverRuns HandlerParameters: Public Sub Text1_DblClick()")]
    [DataRow("Sub Form_DblClick()", "NeverRuns HandlerParameters: Sub Form_DblClick()")]
    [DataRow("Private Sub Form_OLEDragDrop(Data As DataObject, Effect As Long, Button As Integer, Shift As Integer, X As Single, Y As Single)",
        "NeverRuns HandlerNoEvent: Private Sub Form_OLEDragDrop(Data As DataObject, Effect As Long, Button As Integer, Shift As Integer, X As Single, Y As Single)")]
    [DataRow("Private Sub Text1_OLEDragDrop(Data As DataObject, Effect As Long, Button As Integer, Shift As Integer, X As Single, Y As Single)",
        "NeverRuns HandlerNoEvent: Private Sub Text1_OLEDragDrop(Data As DataObject, Effect As Long, Button As Integer, Shift As Integer, X As Single, Y As Single)")]
    [DataRow("Private Sub Text1_DragDrop(Source As Control, X As Single, Y As Single)",
        "NeverRuns HandlerNoEvent: Private Sub Text1_DragDrop(Source As Control, X As Single, Y As Single)")]
    [DataRow("Private Sub Form_DragOver(Source As Control, X As Single, Y As Single, State As Integer)",
        "NeverRuns HandlerNoEvent: Private Sub Form_DragOver(Source As Control, X As Single, Y As Single, State As Integer)")]
    [DataRow("Private Sub Cell_OLEDragDrop(Index As Integer, Data As DataObject, Effect As Long, Button As Integer, Shift As Integer, X As Single, Y As Single)",
        "NeverRuns HandlerNoEvent: Private Sub Cell_OLEDragDrop(Index As Integer, Data As DataObject, Effect As Long, Button As Integer, Shift As Integer, X As Single, Y As Single)")]
    [DataRow("Private Sub List1_ItemCheck(Item As Integer)", "NeverRuns HandlerNoEvent: Private Sub List1_ItemCheck(Item As Integer)")]
    [DataRow("Private Sub Form_LinkOpen(Cancel As Integer)", "NeverRuns HandlerNoEvent: Private Sub Form_LinkOpen(Cancel As Integer)")]
    [DataRow("Private Sub Text1_Click()", "")]
    [DataRow("Private Sub List1_Click()", "")]
    [DataRow("Private Sub Form_Paint()", "")]
    [DataRow("Private Sub Check1_DblClick()", "")]
    [DataRow("Private Sub cmdOK_Click()", "")]
    [DataRow("Private Sub Form_Load()", "")]
    [DataRow("Private Sub Form_QueryUnload(Cancel As Integer, UnloadMode As Integer)", "")]
    [DataRow("Private Sub Nobody_MouseMove()", "")]
    [DataRow("Private Sub Text1_OLECompleteDrag(Effect As Long)", "NeverRuns HandlerNoEvent: Private Sub Text1_OLECompleteDrag(Effect As Long)")]
    public async Task AHandlerOfAnEventWithOtherParameters_StaysAsItIs_WithAWarning_AndAnyOtherHasNone(string header, string warned)
        => Assert.AreEqual(warned, await WarnedFor("Board", ("Board.frm", Board(header, "End Sub"))));

    // RDForms' DblClick gives a Cancel that VB6's does not: the port writes it. A Cancel of another object or of another handler is not in reach.
    [TestMethod]
    [DataRow("Private Sub Form_DblClick() | End Sub", "Private Sub Form_DblClick(Cancel As Boolean) | End Sub")]
    [DataRow("Private Sub Text1_DblClick() ' twice | End Sub", "Private Sub Text1_DblClick(Cancel As Boolean) ' twice | End Sub")]
    [DataRow("Private Sub Cell_DblClick(Index As Integer) | End Sub", "Private Sub Cell_DblClick(Index As Integer, Cancel As Boolean) | End Sub")]
    [DataRow("Private Sub Form_DblClick() |     cmdOK.Cancel = True | End Sub | Private Sub Form_Unload(Cancel As Integer) |     Cancel = 1 | End Sub",
        "Private Sub Form_DblClick(Cancel As Boolean) |     Me.CancelButtonName = \"cmdOK\" | End Sub | Private Sub Form_Unload(Cancel As Integer) |     Cancel = 1 | End Sub")]
    public async Task ADblClickHandler_TakesCancel(string code, string written)
    {
        Assert.AreEqual(written, await BoardAfterPort(code));
        Assert.AreEqual(string.Empty, await WarnedFor("Board", ("Board.frm", Board(code.Split(" | ")))));
    }

    [TestMethod]
    [DataRow("Private Sub Form_DblClick() |     Cancel = True | End Sub", FormCodeEffect.DoesNotCompile, DisplayName = "a Cancel of another module, or of none")]
    [DataRow("Private Sub Form_DblClick() |     Dim Cancel As Long | End Sub", FormCodeEffect.DoesNotCompile)]
    [DataRow("Private Sub Form_DblClick() |     Const Cancel As Long = 1 | End Sub", FormCodeEffect.DoesNotCompile)]
    [DataRow("Private Cancel As Long | Private Sub Form_DblClick() | End Sub", FormCodeEffect.NeverRuns)]
    [DataRow("Private Sub Form_DblClick() | End Sub | Private Sub Twice() |     Form_DblClick | End Sub", FormCodeEffect.NeverRuns, DisplayName = "called by its name")]
    [DataRow("Private Sub Form_DblClick() | End Sub | Private Sub Twice() |     Me.Form_DblClick | End Sub", FormCodeEffect.NeverRuns, DisplayName = "called through Me")]
    public async Task ADblClickHandler_ThatCannotTakeCancel_StaysAsItIs_WithAWarning(string code, object effect)
    {
        var header = code.Split(" | ").Single(line => line.Contains("Sub Form_DblClick", StringComparison.Ordinal));

        Assert.AreEqual(code, await BoardAfterPort(code));
        Assert.AreEqual($"{effect} HandlerParameters: {header}", await WarnedFor("Board", ("Board.frm", Board(code.Split(" | ")))));
    }

    // the header to write, the index of a control array's element first.
    [TestMethod]
    [DataRow("Public Sub Form_DblClick()", "Private Sub Form_DblClick(Cancel As Boolean)")]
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
    [DataRow("Board.Text1.Text = s", "Board.Text1.Value = s")]
    [DataRow("Board.Check1 = 1", "Board.Check1 = True")]
    [DataRow("Board.DrawWidth = n", "Board.LineWidth = n")]
    [DataRow("Dim b As Board | Set b = New Board | n = b.List1.ListIndex", "Dim b As Board | Set b = New Board | n = b.List1.SelectedIndex")]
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
    [DataRow("n = Board.Check1", "AnotherResult Values: n = Board.Check1")]
    [DataRow("Dim t As VB.TextBox | t.Text = s", "Fails ClassNotPorted: Dim t As VB.TextBox, Fails OfAClass: t.Text = s")]
    [DataRow("Other.Text2.Text = s", "")]
    [DataRow("Dim t As VB.TextBox", "Fails ClassNotPorted: Dim t As VB.TextBox")]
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
        "Fails ClassNotPorted: Dim t As VB.TextBox, AnotherResult LengthGiven: t.Left = 5")]
    [DataRow("Dim t As VB.CommandButton | Set t = Board.cmdOK | t.Left = 5",
        "Fails ClassNotPorted: Dim t As VB.CommandButton, AnotherResult LengthGiven: t.Left = 5")]
    public async Task CodeOfAnotherForm_StaysAsItIs_WithAWarning_WhereItMayHoldAControlOfTheForm(string statements, string warned)
        => Assert.AreEqual(warned, await WarnedFor("Board", ("Board.frm", Board()), ("Other.frm", Other(Procedure(statements)))));

    // a UserForm's own handlers are Form_'s in RDForms, under its names and with its parameters, which keep the names the code gives them; what calls one by
    // its name, or by Me's member of it, follows.
    [TestMethod]
    [DataRow("Private Sub UserForm_Initialize() | Beep | End Sub | Public Sub Reset() | UserForm_Initialize | Call Me.UserForm_Initialize | End Sub",
        "Private Sub Form_Initialize() | Beep | End Sub | Public Sub Reset() | Form_Initialize | Call Me.Form_Initialize | End Sub",
        DisplayName = "an event the map has no row for, and its calls")]
    [DataRow("Private Sub UserForm_MouseDown" + MouseParameters + " | If Button = 1 Then Me.Left = X | End Sub",
        "Private Sub Form_MouseDown" + RDFormsMouseParameters + " | If Button = 1 Then Me.Left = X * 0.75! / 0.75 | End Sub", DisplayName = "the mouse")]
    [DataRow("Private Sub UserForm_QueryClose(Cancel As Integer, CloseMode As Integer) | If CloseMode = vbFormControlMenu Then Cancel = True | End Sub",
        "Private Sub Form_QueryUnload(Cancel As Integer, CloseMode As Integer) | If CloseMode = vbFormControlMenu Then Cancel = True | End Sub",
        DisplayName = "an event of another name")]
    [DataRow("Private Sub UserForm_DblClick(ByVal Cancel As MSForms.ReturnBoolean) | Cancel = True | End Sub",
        "Private Sub Form_DblClick(Cancel As Boolean) | Cancel = True | End Sub", DisplayName = "the double click")]
    [DataRow("Private Sub UserForm_Terminate() | End Sub | Private Sub UserForm_Activate() | End Sub | Private Sub UserForm_Deactivate() | End Sub"
        + " | Private Sub UserForm_Resize() | End Sub | Private Sub UserForm_Click() | End Sub",
        "Private Sub Form_Terminate() | End Sub | Private Sub Form_Activate() | End Sub | Private Sub Form_Deactivate() | End Sub"
        + " | Private Sub Form_Resize() | End Sub | Private Sub Form_Click() | End Sub", DisplayName = "each event with no parameters")]
    [DataRow("Private Sub UserForm_KeyPress(ByVal KeyAscii As MSForms.ReturnInteger) | End Sub"
        + " | Private Sub UserForm_KeyUp(ByVal KeyCode As MSForms.ReturnInteger, ByVal Shift As Integer) | End Sub",
        "Private Sub Form_KeyPress(KeyAscii As Integer) | End Sub | Private Sub Form_KeyUp(KeyCode As Integer, Shift As Integer) | End Sub",
        DisplayName = "the other keys")]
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
        const string named = "CallByName Me, \"UserForm_Initialize\", VbMethod";
        string[] handler = ["Private Sub UserForm_Initialize()", "End Sub", "Public Sub Run()", named, "End Sub"];

        Assert.AreEqual($"Fails HandlerRenamed: {named}", await WarnedFor("Dialog", ("Dialog.frm", UserForm(handler)),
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
        + "ByVal RequestDy As Single, ByVal ActualDx As MSForms.ReturnSingle, ByVal ActualDy As MSForms.ReturnSingle)", "HandlerOfTheForm",
        "Private Sub Form_ViewScroll(ActionX As RDForms.fmScrollAction, ActionY As RDForms.fmScrollAction, RequestDx As Single, RequestDy As Single, "
        + "ActualDx As Single, ActualDy As Single).")]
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

    // the handler that the warning says to write gets X and Y in pixels, where the code expects points: the warning says that too, where the event has them,
    // and that the code which calls the handler gives it points.
    [TestMethod]
    [DataRow("UserForm_MouseDown" + MouseParameters, "X = 0", "NeverRuns HandlerOfTheForm", "Private Sub Form_MouseDown" + RDFormsMouseParameters + ".",
        "HandlerCoordinates")]
    [DataRow("UserForm_MouseMove" + MouseParameters, "Debug.Print X | End Sub | Public Sub Run() | UserForm_MouseMove 1, 0, 6, 6", "NeverRuns HandlerOfTheForm",
        "Private Sub Form_MouseMove" + RDFormsMouseParameters + ".", "HandlerCoordinatesCalled")]
    [DataRow("UserForm_Scroll(ByVal ActionX As MSForms.fmScrollAction, ByVal ActionY As MSForms.fmScrollAction, ByVal RequestDx As Single, "
        + "ByVal RequestDy As Single, ByVal ActualDx As MSForms.ReturnSingle, ByVal ActualDy As MSForms.ReturnSingle)",
        "Beep", "NeverRuns HandlerOfTheForm", "Private Sub Form_ViewScroll(", null)]
    [DataRow("TextBox1_KeyPress(ByVal KeyAscii As MSForms.ReturnInteger)", "With KeyAscii | .Value = 0 | End With", "DoesNotCompile HandlerParameters",
        "Private Sub TextBox1_KeyPress(KeyAscii As Integer).", null)]
    [DataRow("TextBox1_MouseMove" + MouseParameters, "Debug.Print X | End Sub | Public Sub Run() | TextBox1_MouseMove 1, 0, 6, 6",
        "DoesNotCompile HandlerParameters", "Private Sub TextBox1_MouseMove" + RDFormsMouseParameters + ".", "HandlerCoordinatesCalled")]
    [DataRow("TextBox1_MouseDown" + MouseParameters, "X = 0", "DoesNotCompile HandlerParameters", "Private Sub TextBox1_MouseDown" + RDFormsMouseParameters + ".",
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
            Assert.IsFalse(message.Contains("X * 0.75!", StringComparison.Ordinal), message);
        }
        else
        {
            StringAssert.Contains(message, "X * 0.75!");
            StringAssert.EndsWith(message, FormPorter.Format(said, "points", "0.75!", "0.75"));
        }
    }

    // a UserForm's lengths are in points, and its classes, ProgIDs and members are MSForms'. What names no control of the form stands.
    [TestMethod]
    [DataRow("Set x = New MSForms.DataObject", "Fails DataObjectMadeByNew: Set x = New RDForms.DataObject")]
    [DataRow("Dim d As MSForms.DataObject", "")]
    [DataRow("Dim t As TextBox", "")]
    [DataRow("Dim e As MSForms.fmBorderStyle", "")]
    [DataRow("Me.Caption = \"x\"", "")]
    [DataRow("Me.Width = 100", "")]
    [DataRow("x.Width = 100", "AnotherResult LengthGiven: x.Width = 100")]
    [DataRow("Me.Width = Me.Height", "")]
    [DataRow("x.InsideWidth = 5", "Fails OfAClass: x.InsideWidth = 5")]
    [DataRow("x.ControlTipText = \"x\"", "Fails Renamed: x.ControlTipText = \"x\"")]
    [DataRow("x.Value = 1", "Fails OfAClass: x.Value = 1")]
    [DataRow("x.Accelerator = \"O\"", "Fails OfAClass: x.Accelerator = \"O\"")]
    [DataRow("Dim l As MSForms.Label", "")]
    [DataRow("Dim f As New MSForms.NewFont", "Fails NotMadeByNew: Dim f As New RDForms.Font")]
    [DataRow("Set x = New MSForms.NewFont", "Fails NotMadeByNew: Set x = New RDForms.Font")]
    [DataRow("Dim b As MSForms.IReturnBoolean", "Fails NotOfRDForms: Dim b As MSForms.IReturnBoolean")]
    [DataRow("If TypeOf x Is MSForms.IReturnBoolean Then Beep", "Fails NotOfRDForms: If TypeOf x Is MSForms.IReturnBoolean Then Beep")]
    [DataRow("Debug.Print MSForms.fmPicPosition", "Fails NotOfRDForms: Debug.Print MSForms.fmPicPosition")]
    [DataRow("If TypeOf x Is MSForms.Label Then Beep", "")]
    [DataRow("Me.Controls.Add \"Forms.Label.1\", \"box\"", "AnotherResult AddedHidden: Me.Controls.Add \"RDForms.Label\", \"box\"")]
    [DataRow("Me.Controls.Add \"Forms.Label.1\", \"box\", True", "Fails AddedVisible: Me.Controls.Add \"RDForms.Label\", \"box\", True")]
    [DataRow("Me.Controls.Add \"Forms.Label.1\", Visible:=True, Name:=\"box\"",
        "Fails AddedVisible: Me.Controls.Add \"RDForms.Label\", Visible:=True, Name:=\"box\"")]
    [DataRow("Me.Controls.Add \"Forms.Label.1\"", "Fails AddedHidden: Me.Controls.Add \"RDForms.Label\"", DisplayName = "no name")]
    [DataRow("x.Controls.Add \"Forms.Label.1\"", "Fails Renamed: x.Controls.Add \"Forms.Label.1\"")]
    [DataRow("Const Id = \"Forms.Label.1\"", "Fails Renamed: Const Id = \"Forms.Label.1\"")]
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

    // a UserForm's lengths are in points, of which a pixel has 0.75, whichever way the code reaches the object. What sets a scale is not a UserForm's.
    [TestMethod]
    [DataRow("TextBox1.Left = 120", "TextBox1.Left = 160")]
    [DataRow("TextBox1.Left = 100", "TextBox1.Left = 100 / 0.75")]
    [DataRow("TextBox1.Left = OptionButton1.Left", "TextBox1.Left = OptionButton1.Left")]
    [DataRow("TextBox1.Left = OptionButton1.Left + 6", "TextBox1.Left = (CSng(OptionButton1.Left * 0.75) + 6) / 0.75")]
    [DataRow("TextBox1.Left = (Me.Width - TextBox1.Width) / 2", "TextBox1.Left = (CSng(Me.Width * 0.75) - CSng(TextBox1.Width * 0.75)) / 1.5")]
    [DataRow("TextBox1.Left = 600 / n", "TextBox1.Left = 600 / (n * 0.75)")]
    [DataRow("TextBox1.Move 6, 6, n", "TextBox1.Move 8, 8, n / 0.75")]
    [DataRow("With Me.TextBox1 | n = .Width | End With", "With Me.TextBox1 | n = CSng(.Width * 0.75) | End With")]
    [DataRow("Me.Controls(\"TextBox1\").Top = n", "Me.Controls(\"TextBox1\").Top = n / 0.75")]
    [DataRow("Me.ScrollTop = n", "Me.ScrollTop = n / 0.75")]
    [DataRow("Dim c As Object | For Each c In Me.Controls | c.Top = n | Next c", "Dim c As Object | For Each c In Me.Controls | c.Top = n / 0.75 | Next c")]
    [DataRow("x.Scale = 2 | TextBox1.Left = 120", "x.Scale = 2 | TextBox1.Left = 160")]
    [DataRow("Place TextBox1.Left | End Sub | Private Sub Place(edge As Single)",
        "Place CSng(TextBox1.Left * 0.75) | End Sub | Private Sub Place(edge As Single)", DisplayName = "given ByRef: VBA passes a property's value as a temporary")]
    public Task AUserFormsLength_IsConverted(string statements, string written) => AssertRewritten(statements, written);

    // the inside of a UserForm is an RDForms form's scale, in pixels, of 0.75 points: it is read only, and a Frame has none in RDForms.
    [TestMethod]
    [DataRow("n = Me.InsideWidth", "n = CSng(Me.ScaleWidth * 0.75)")]
    [DataRow("n = InsideHeight", "n = CSng(ScaleHeight * 0.75)")]
    [DataRow("TextBox1.Width = Me.InsideWidth", "TextBox1.Width = CSng(Me.ScaleWidth * 0.75) / 0.75")]
    [DataRow("TextBox1.Width = Me.InsideWidth - 12", "TextBox1.Width = (CSng(Me.ScaleWidth * 0.75) - 12) / 0.75")]
    [DataRow("With Me | .Height = .Height - .InsideHeight + n | End With",
        "With Me | .Height = (CSng(.Height * 0.75) - CSng(.ScaleHeight * 0.75) + n) / 0.75 | End With")]
    [DataRow("Dim f As MSForms.UserForm | Set f = Me | n = f.InsideWidth", "Dim f As RDForms.Form | Set f = Me | n = CSng(f.ScaleWidth * 0.75)")]
    [DataRow("Dim ScaleWidth As Long | n = InsideWidth", "Dim ScaleWidth As Long | n = InsideWidth", "DoesNotCompile Renamed: n = InsideWidth")]
    public Task TheInsideOfAUserForm_IsReadInPoints(string statements, string written, string warned = "") => AssertRewritten(statements, written, warned);

    // a class of MSForms is RDForms' where only the form's objects are of it: what a variable or a parameter is given, an object that is tested, and the control
    // that Controls.Add makes.
    [TestMethod]
    [DataRow("Dim t As MSForms.TextBox | Set t = TextBox1 | t.Text = \"x\" | Set t = Nothing",
        "Dim t As RDForms.TextBox | Set t = TextBox1 | t.Value = \"x\" | Set t = Nothing")]
    [DataRow("Dim t As MSForms.TextBox | Set t = TextBox1 | t.Left = 6", "Dim t As RDForms.TextBox | Set t = TextBox1 | t.Left = 8")]
    [DataRow("Dim f As MSForms.UserForm | Set f = Me | f.Width = 120", "Dim f As RDForms.Form | Set f = Me | f.Width = 160")]
    [DataRow("Dim l As MSForms.Label | Set l = Me.Controls.Add(\"Forms.Label.1\", \"box\") | l.Left = 6",
        "Dim l As RDForms.Label | Set l = Me.Controls.Add(\"RDForms.Label\", \"box\") | l.Left = 8",
        "AnotherResult OrderOfMSForms: Set l = Me.Controls.Add(\"RDForms.Label\", \"box\"), AnotherResult AddedHidden: Set l = Me.Controls.Add(\"RDForms.Label\", \"box\")")]
    [DataRow("Dim c As MSForms.Control | For Each c In Me.Controls | If TypeOf c Is MSForms.TextBox Then c.Top = n | Next",
        "Dim c As RDForms.Control | For Each c In Me.Controls | If TypeOf c Is RDForms.TextBox Then c.Top = n / 0.75 | Next")]
    [DataRow("Place TextBox1 | End Sub | Private Sub Place(ByVal t As MSForms.TextBox) | t.Left = 6",
        "Place TextBox1 | End Sub | Private Sub Place(ByVal t As RDForms.TextBox) | t.Left = 8")]
    public Task AClassOfMSForms_IsRDForms_WhereItsObjectsAreTheForms(string statements, string written, string warned = "")
        => AssertRewritten(statements, written, warned);

    // a variable of the form's module: the project has no MSForms once it is ported, so what the variable is given changes nothing.
    [TestMethod]
    [DataRow("Private box As MSForms.TextBox", "Set box = TextBox1")]
    [DataRow("Private box As MSForms.TextBox", "Set box = Sheet1.TextBox1")]
    [DataRow("Public box As MSForms.TextBox", "Set box = TextBox1")]
    [DataRow("Private WithEvents box As MSForms.TextBox", "Set box = TextBox1")]
    public async Task AVariableOfTheUserFormsModule_IsRDForms(string declaration, string given)
    {
        var form = ExampleView($"{declaration} | Public Sub Fill() | {given} | End Sub | Public Sub Run() | box.Left = 6 | End Sub");
        var written = $"{declaration.Replace("MSForms", "RDForms")} | box.Left = 8";

        Assert.AreEqual(string.Empty, await WarnedFor("ExampleView", [form, Sheet1]));
        Assert.AreEqual(written.Replace(" | ", $" | Public Sub Fill() | {given} | End Sub | Public Sub Run() | ") + " | End Sub",
            await CodeAfterPort("ExampleView", "ExampleView.rdform", [form, Sheet1]));
    }

    // the module of a worksheet with a control, as Rubberduck exports it: the project does not say that it is a document's.
    private static readonly Companioned Sheet1 = ("Sheet1.doccls", Lines("Option Explicit"), default);

    internal static Companioned Helpers(string code)
        => ("Helpers.bas", Lines(["Attribute VB_Name = \"Helpers\"", "Option Explicit", .. code.Split(" | ")]), default);

    // the code of a module that is not a form's, once the only form of the project that uses its library is ported: its classes are RDForms' there too, and so
    // are the members of what is declared as one.
    [TestMethod]
    [DataRow("Public Box As MSForms.TextBox | Public Sub Fill() | Box.Text = \"x\" | Box.Left = 120 | End Sub",
        "Public Box As RDForms.TextBox | Public Sub Fill() | Box.Value = \"x\" | Box.Left = 160 | End Sub", DisplayName = "a public variable")]
    [DataRow("Public Sub Place(ByVal t As MSForms.TextBox, c As MSForms.Control) | t.Left = 6 | With c | .Top = 6 | .ControlTipText = \"x\" | End With | End Sub",
        "Public Sub Place(ByVal t As RDForms.TextBox, c As RDForms.Control) | t.Left = 8 | With c | .Top = 8 | .ToolTipText = \"x\" | End With | End Sub",
        DisplayName = "parameters")]
    [DataRow("Public Function Made() As MSForms.TextBox | End Function | Public Sub Run() | Made.Left = 6 | End Sub",
        "Public Function Made() As RDForms.TextBox | End Function | Public Sub Run() | Made.Left = 8 | End Sub", DisplayName = "a function")]
    [DataRow("Private held(1 To 2) As MSForms.TextBox | Public Sub Run() | held(1).Left = 6 | End Sub",
        "Private held(1 To 2) As RDForms.TextBox | Public Sub Run() | held(1).Left = 8 | End Sub", DisplayName = "an array")]
    [DataRow("Private Type Pair | Box As MSForms.TextBox | End Type | Public Sub Run() | Dim p As Pair | p.Box.Left = 6 | End Sub",
        "Private Type Pair | Box As RDForms.TextBox | End Type | Public Sub Run() | Dim p As Pair | p.Box.Left = 8 | End Sub", DisplayName = "a field of a record")]
    [DataRow("Public Sub Fill(ByVal all As MSForms.Controls) | Dim c As MSForms.Control | For Each c In all | If TypeOf c Is MSForms.TextBox Then c.Text = \"\" | Next | End Sub",
        "Public Sub Fill(ByVal all As RDForms.Controls) | Dim c As RDForms.Control | For Each c In all | If TypeOf c Is RDForms.TextBox Then c.Value = \"\" | Next | End Sub",
        DisplayName = "the Controls of a form")]
    [DataRow("Public Sub Fill(ByVal f As MSForms.UserForm) | f.Width = 120 | Debug.Print f.InsideWidth | End Sub",
        "Public Sub Fill(ByVal f As RDForms.Form) | f.Width = 160 | Debug.Print CSng(f.ScaleWidth * 0.75) | End Sub", DisplayName = "a form")]
    [DataRow("Public Sub Fill(ByVal t As MSForms.TextBox) | t.TextAlign = fmTextAlignRight | End Sub",
        "Public Sub Fill(ByVal t As RDForms.TextBox) | t.Alignment = 1 | End Sub", DisplayName = "a value")]
    [DataRow("Public Sub Fill(ByVal l As MSForms.ListBox) | Debug.Print l; l.ListIndex | End Sub",
        "Public Sub Fill(ByVal l As RDForms.ListBox) | Debug.Print l.SelectedValue; l.SelectedIndex | End Sub", DisplayName = "a variable named for its value")]
    [DataRow("Public Sub Fill() | Dim d As MSForms.DataObject | Dim e As MSForms.fmBorderStyle | End Sub",
        "Public Sub Fill() | Dim d As RDForms.DataObject | Dim e As RDForms.fmBorderStyle | End Sub", DisplayName = "the clipboard's object and an enumeration")]
    [DataRow("Public Sub Fill(ByVal t As MSForms.TextBox) | t.TextAlign = MSForms.fmTextAlignRight | End Sub",
        "Public Sub Fill(ByVal t As RDForms.TextBox) | t.Alignment = 1 | End Sub", DisplayName = "a constant that is a value of RDForms'")]
    [DataRow("Public Sub Fill(n As Long) | n = MSForms.fmBorderStyleSingle + msforms.fmBorderStyle.fmBorderStyleNone | End Sub",
        "Public Sub Fill(n As Long) | n = RDForms.fmBorderStyleSingle + RDForms.fmBorderStyle.fmBorderStyleNone | End Sub", DisplayName = "constants")]
    [DataRow("Public Sub Fill(ByVal x As Object) | If TypeOf x Is MSForms.CheckBox Or TypeOf x Is TextBox Then Beep | End Sub",
        "Public Sub Fill(ByVal x As Object) | If TypeOf x Is RDForms.CheckBox Or TypeOf x Is RDForms.TextBox Then Beep | End Sub", DisplayName = "a test of an Object")]
    [DataRow("Public Sub Fill(ByVal t As TextBox) | t.Text = \"x\" | t.Left = 6 | End Sub",
        "Public Sub Fill(ByVal t As RDForms.TextBox) | t.Value = \"x\" | t.Left = 8 | End Sub", DisplayName = "a name alone")]
    public async Task AClassOfMSForms_IsRDForms_InEachModule_OnceNoFormOfItIsLeft(string code, string written)
    {
        IReadOnlyList<Companioned> files = [ExampleView("Public Sub Run() | End Sub"), Helpers(code)];

        Assert.AreEqual(written, await CodeAfterPort("ExampleView", "Helpers.bas", files, UserFormLibraries.Value));
        Assert.AreEqual(string.Empty, await WarnedFor("ExampleView", files, UserFormLibraries.Value));
    }

    // the project has no MSForms once its last form is ported: what the code shows of a worksheet's controls changes nothing.
    [TestMethod]
    [DataRow("Dim o As MSForms.TextBox | Set o = Sheet1.TextBox1")]
    [DataRow("Dim o As Object | For Each o In ws.OLEObjects | If TypeOf o.Object Is MSForms.CheckBox Then Beep | Next")]
    public async Task AClassOfMSForms_IsRDForms_WhateverObjectTheCodeGivesIt(string statements)
    {
        var helpers = $"Public Sub Run(ByVal ws As Excel.Worksheet) | {statements} | End Sub";
        IReadOnlyList<Companioned> files = [ExampleView("Public Sub Run() | End Sub"), Sheet1, Helpers(helpers)];
        var libraries = LibrariesOf(SupportedLanguages.RDVBA, new RDCoreReference { Name = "MSForms" }, new RDCoreReference { Name = "Excel" });

        Assert.AreEqual(helpers.Replace("MSForms.", "RDForms."), await CodeAfterPort("ExampleView", "Helpers.bas", files, libraries));
        Assert.AreEqual(string.Empty, await WarnedFor("ExampleView", files, libraries));
    }

    // a class of the program's own is not the library's, whatever its name.
    [TestMethod]
    public async Task AClassOfTheProject_StaysAsItIsNamed()
    {
        const string code = "Public Sub Run(ByVal x As Object) | Dim w As Label | Set w = New Label | If TypeOf x Is Label Then Beep | End Sub";

        Assert.AreEqual(code, await CodeAfterPort("ExampleView", "Helpers.bas", [ExampleView("Public Sub Run() | End Sub"), Helpers(code),
            ("Label.cls", Widget.Replace("Widget", "Label"), default)], UserFormLibraries.Value));
    }

    // the project needs no reference to MSForms when no form of it is left and no code names it.
    [TestMethod]
    [DataRow("Dim t As MSForms.TextBox, d As DataObject, n As Long | n = MSForms.fmBorderStyleSingle", false, "MSForms")]
    [DataRow("Dim b As MSForms.IReturnBoolean", false, null, DisplayName = "a class that RDForms does not have")]
    [DataRow("Dim b As ReturnBoolean", false, null, DisplayName = "one named alone")]
    [DataRow("Debug.Print MSForms.fmPicPosition", false, null, DisplayName = "an enumeration that RDForms does not have")]
    [DataRow("Beep", true, null, DisplayName = "another UserForm is left")]
    public void TheLibrary_IsUnused_OnceNothingNamesIt(string statements, bool isAnotherLeft, string? unused)
    {
        var helpers = Helpers($"Public Sub Run() | {statements} | End Sub");
        (string, string)[] files = [("Dialog.frm", UserForm()), (helpers.File, helpers.Source),
            .. isAnotherLeft ? new[] { ("Popup.frm", UserForm().Replace("Dialog", "Popup")) } : []];

        Assert.AreEqual(unused, Port("Dialog", UserFormLibraries.Value, files).UnusedLibrary);
    }

    // shlwapi's function connects events by the identifier of an interface of MSForms: the calls stay, and one warning says so for the project.
    [TestMethod]
    public async Task EventsConnectedByAnInterfacesIdentifier_HaveOneWarning()
    {
        const string connect = "Private Declare PtrSafe Function Connect Lib \"shlwapi\" Alias \"#168\" (ByVal o As LongPtr) As Long";

        Assert.AreEqual($"NeverRuns ConnectedEvents: {connect}", await WarnedFor("ExampleView",
            [ExampleView("Public Sub Run() | End Sub"), Helpers($"{connect} | {connect.Replace("Connect ", "Again ")}")], UserFormLibraries.Value));
    }

    // while a form of the library is left, what is declared in another module may hold a control of it. A class named alone would be RDForms' as soon as the
    // project has a ported form, which its library comes before MSForms for.
    [TestMethod]
    [DataRow("Public Sub Place(ByVal t As MSForms.TextBox)", "Public Sub Place(ByVal t As MSForms.TextBox)")]
    [DataRow("Public Sub Place(ByVal t As TextBox)", "Public Sub Place(ByVal t As MSForms.TextBox)", DisplayName = "a name alone")]
    public async Task AClassOfMSForms_StaysInAnotherModule_WhileAFormOfItIsLeft(string header, string written)
    {
        IReadOnlyList<Companioned> files = [ExampleView("Public Sub Run() | End Sub"), ("Dialog.frm", UserForm(), default),
            Helpers($"{header} | t.Left = 6 | End Sub")];

        Assert.AreEqual($"{written} | t.Left = 6 | End Sub", await CodeAfterPort("ExampleView", "Helpers.bas", files, UserFormLibraries.Value));
        Assert.AreEqual($"Fails ClassNotPorted: {written}, AnotherResult LengthGiven: t.Left = 6", await WarnedFor("ExampleView", files, UserFormLibraries.Value));
    }

    // the ported form's own file has RDForms' names at once, whatever objects the other forms' code may give it.
    [TestMethod]
    [DataRow("Public Box As MSForms.TextBox | Public Function Made(c As MSForms.Control) As MSForms.Label | Box.Left = 6 | c.Left = 6 | End Function",
        "Public Box As RDForms.TextBox | Public Function Made(c As RDForms.Control) As RDForms.Label | Box.Left = 8 | c.Left = 8 | End Function", "")]
    [DataRow("Public Sub Run(ByVal x As Object, n As Long) | If TypeOf x Is MSForms.CheckBox Then n = MSForms.fmBorderStyleSingle | End Sub",
        "Public Sub Run(ByVal x As Object, n As Long) | If TypeOf x Is RDForms.CheckBox Then n = RDForms.fmBorderStyleSingle | End Sub", "")]
    [DataRow("Private made As MSForms.IReturnBoolean", "Private made As MSForms.IReturnBoolean", "Fails NotOfRDForms: Private made As MSForms.IReturnBoolean")]
    public async Task EachNameOfMSForms_IsRDForms_InThePortedFormsFile_WhileAnotherFormIsLeft(string code, string written, string warned)
    {
        IReadOnlyList<Companioned> files = [ExampleView(code), ("Dialog.frm", UserForm(), default)];

        Assert.AreEqual(written, await CodeAfterPort("ExampleView", "ExampleView.rdform", files, UserFormLibraries.Value));
        Assert.AreEqual(warned, await WarnedFor("ExampleView", files, UserFormLibraries.Value));
    }

    // the controls a form that is not ported writes for itself are MSForms': their classes keep that meaning, and nothing is said of them.
    [TestMethod]
    [DataRow("Dim c As Control | Set c = TextBox1", "Dim c As MSForms.Control | Set c = TextBox1")]
    [DataRow("Dim c As MSForms.Control | Set c = TextBox1", "Dim c As MSForms.Control | Set c = TextBox1")]
    [DataRow("If TypeOf TextBox1 Is TextBox Then Beep", "If TypeOf TextBox1 Is MSForms.TextBox Then Beep", DisplayName = "a test")]
    [DataRow("Dim w As Label | Set w = New Label", "Dim w As Label | Set w = New Label", DisplayName = "a class of the project, which comes first")]
    public async Task AClassNamedAloneInAFormThatIsNotPorted_GoesOnMeaningMSForms(string statements, string written)
    {
        var form = ExampleView($"Public Sub Run() | {statements} | End Sub");
        IReadOnlyList<Companioned> files = statements.Contains("Label", StringComparison.Ordinal)
            ? [("Dialog.frm", UserForm(), default), form, ("Label.cls", Widget.Replace("Widget", "Label"), default)] : [("Dialog.frm", UserForm(), default), form];

        Assert.AreEqual($"Public Sub Run() | {written} | End Sub", await CodeAfterPort("Dialog", "ExampleView.frm", files, UserFormLibraries.Value));
        Assert.AreEqual(string.Empty, await WarnedFor("Dialog", files, UserFormLibraries.Value));
    }

    // a VB6 form's classes, whose name alone goes on meaning VB's. A variable of one has no form that says its scale: its lengths are in twips where every
    // ported form's are.
    [TestMethod]
    [DataRow("Public Sub Place(ByVal t As TextBox) | t.Text = \"x\" | t.Left = 150 | End Sub",
        "Public Sub Place(ByVal t As RDForms.TextBox) | t.Value = \"x\" | t.Left = 10 | End Sub", DisplayName = "a name alone")]
    [DataRow("Public Sub Tick(ByVal c As VB.CheckBox) | c = 1 | c.Value = vbChecked | End Sub",
        "Public Sub Tick(ByVal c As RDForms.CheckBox) | c = True | c.Value = True | End Sub", DisplayName = "a CheckBox named for its value")]
    public async Task AClassOfVB6sForms_IsRDForms_InEachModule_OnceNoFormOfItIsLeft(string code, string written)
    {
        IReadOnlyList<Companioned> files = [("Board.frm", Board(), default), Helpers(code)];

        Assert.AreEqual(written, await CodeAfterPort("Board", "Helpers.bas", files));
        Assert.AreEqual(string.Empty, await WarnedFor("Board", files));
    }

    // what the port of one form says of a line, the port of the last one settles: it writes the line again, or finds that it is right.
    [TestMethod]
    [DataRow("Public Sub Place(ByVal t As MSForms.TextBox) | t.Left = 6 | End Sub")]
    [DataRow("Public Sub Place(ByVal t As TextBox) | t.Text = \"x\" | End Sub")]
    [DataRow("Public WithEvents Box As MSForms.TextBox | Public Sub Fill() | Box.Move 6, 6 | End Sub")]
    public void AWarningOfAnEarlierPort_IsGone_OnceTheLastFormIsPorted(string code)
    {
        var (dialog, helpers) = (("Dialog.frm", UserForm()), (Helpers(code).File, Helpers(code).Source));
        var warnings = Port("Dialog", UserFormLibraries.Value, dialog, ("Popup.frm", UserForm().Replace("Dialog", "Popup")), helpers).Findings
            .Where(finding => EffectOf(finding) is not null).ToList();

        Assert.IsNotEmpty(warnings);
        Assert.IsEmpty(warnings.Select(Port("Dialog", UserFormLibraries.Value, dialog, helpers).After).OfType<RefactorNotice>());
    }

    // a warning says why the port cannot write the line: which object it does not know.
    [TestMethod]
    [DataRow("x.Left = 6", "The port cannot tell what x is. If it is the ported form or one of its controls: Left is in pixels")]
    [DataRow("With x | .ControlTipText = \"y\" | End With", "The port cannot tell what x is. If it is the ported form or one of its controls: ControlTipText is ToolTipText")]
    [DataRow("CStr(x).Left = 6", "The port cannot tell what this object is.")]
    [DataRow("Dim c As MSForms.Control | c.Value = 1", "The port cannot tell the class of c. For the class ")]
    public void AWarningOfAnObject_SaysThatThePortCannotTellWhatItIs(string statements, string said)
        => StringAssert.Contains(Port("Dialog", ("Dialog.frm", UserForm(["Public Sub Run(ByVal x As Object)", .. statements.Split(" | "), "End Sub"]))).Findings
            .Single(finding => EffectOf(finding) is not null).Message, said);

    // the statements of a procedure of ExampleView, which the port writes so, and warns about so.
    private static async Task AssertRewritten(string statements, string written, string warned = "")
    {
        const string header = "Public Sub Run(ByVal x As Object, ByVal n As Long)";
        var form = ExampleView($"{header} | {statements} | End Sub");

        Assert.AreEqual($"{header} | {written} | End Sub", await CodeAfterPort("ExampleView", "ExampleView.rdform", [form]));
        Assert.AreEqual(warned, await WarnedFor("ExampleView", [form]));
    }

    // a Controls.Add with no name and a third argument needs both said; one that has a name is not told to give one.
    [TestMethod]
    [DataRow("Me.Controls.Add \"Forms.Label.1\", , True", true)]
    [DataRow("Me.Controls.Add \"Forms.Label.1\", \"box\", True", false)]
    public void AWarningOfAnAddedControl_AsksForAName_WhereTheCallHasNone(string statement, bool asked)
    {
        var warning = Port("Dialog", ("Dialog.frm", UserForm("Public Sub Run()", statement, "End Sub"))).Findings.Single(finding => EffectOf(finding) is not null);

        Assert.AreEqual(asked, warning.Message.Contains(FormPorter.Format("AddedName"), StringComparison.Ordinal), warning.Message);
    }

    // a picture has lengths of its own, whichever control gives it, and RDForms' host answers the Controls of the form alone: nothing of these lines is rewritten.
    [TestMethod]
    [DataRow("Image", "n = Thing1.Picture.Width", "")]
    [DataRow("Frame", "n = Thing1.InsideWidth", "NotInRDForms")]
    [DataRow("Frame", "Thing1.Controls(0).Top = n", "LengthGiven")]
    [DataRow("Frame", "Dim c As Object | For Each c In Thing1.Controls | c.Top = n | Next c", "LengthGiven")]
    [DataRow("Frame", "Thing1.Controls.Add \"Forms.Label.1\", \"box\"", "Renamed")]
    public void WhatAControlOfAUserFormGives_IsNotRewritten(string control, string statements, string warned)
    {
        var designer = new FormDescriptor("Dialog", FormDesignerKind.MSForms, new FormControlClass("MSForms", "UserForm"), new Dictionary<string, string>(),
            [new FormControlDescriptor("Thing1", new FormControlClass("MSForms", control), null, null, [])]);
        var source = UserForm(["Public Sub Run(ByVal n As Single)", .. statements.Split(" | "), "End Sub"]);
        var (composition, modules) = Compose([("Dialog.frm", source, ReadOnlyMemory<byte>.Empty)], _ => designer);

        var uses = FormPortCode.UsesOf(RDCore.Forms.Porting.FormsPortMap.MSForms, ModuleOf("Dialog"), designer, source, FormScale.Twips, modules, composition);

        Assert.IsEmpty(uses.SelectMany(use => use.Edits));
        Assert.AreEqual(warned, string.Join(",", uses.Select(use => use.Warning!.Reason)));
    }

    // the text of a warning about a length is the code that converts it.
    [TestMethod]
    [DataRow("x.Width = 100", "(value) / 0.75")]
    [DataRow("Debug.Print x.Width", "x.Width * 0.75")]
    public void AWarningOfALengthOfAUserForm_HasTheCodeToWrite(string statement, string advice)
    {
        var warning = Port("Dialog", ("Dialog.frm", UserForm("Public Sub Run(ByVal x As Object)", statement, "End Sub"))).Findings
            .Single(finding => EffectOf(finding) is not null);

        StringAssert.Contains(warning.Message, advice.Replace("(value)", FormPorter.Format("AValue")));
    }

    [TestMethod]
    [DataRow("Dialog.Width = 120", "Dialog.Width = 160", "")]
    [DataRow("n = Dialog.InsideWidth", "n = CSng(Dialog.ScaleWidth * 0.75)", "")]
    [DataRow("n = Popup.InsideWidth", "n = Popup.InsideWidth", "", DisplayName = "the inside of a UserForm that is not ported")]
    [DataRow("Dialog.Controls.Add \"Forms.Label.1\", \"box\"", "Dialog.Controls.Add \"RDForms.Label\", \"box\"",
        "AnotherResult AddedHidden: Dialog.Controls.Add \"RDForms.Label\", \"box\"")]
    public async Task AUserFormsCodeInAnotherModule_IsRewritten(string statement, string written, string warned)
    {
        var files = ShownFrom("Helpers.bas", statement);

        Assert.AreEqual(written, await Rewritten("Dialog", "Helpers.bas", files));
        Assert.AreEqual(warned, await WarnedFor("Dialog", files));
    }

    // a member of a control the form names takes RDForms' name and value, as a VB6 form's does.
    [TestMethod]
    [DataRow("TextBox1.Text = \"x\"", "TextBox1.Value = \"x\"")]
    [DataRow("TextBox1.ControlTipText = \"x\"", "TextBox1.ToolTipText = \"x\"", DisplayName = "a member every control has")]
    [DataRow("TextBox1.TextAlign = 3", "TextBox1.Alignment = 1")]
    [DataRow("TextBox1.TextAlign = fmTextAlignRight", "TextBox1.Alignment = 1")]
    [DataRow("OptionButton1.Alignment = 0", "OptionButton1.CheckAlign = 1")]
    [DataRow("ComboBox1.ListWidth = 90", "ComboBox1.ListWidth = 120", DisplayName = "a length, in points")]
    [DataRow("Debug.Print ComboBox1.ListIndex; ComboBox1.Value", "Debug.Print ComboBox1.SelectedIndex; ComboBox1.Value")]
    public Task AMemberOfAUserFormsControl_TakesItsNameAndValue(string statement, string written) => AssertRewritten(statement, written);

    // a value the code compares a member with is RDForms', where each value the member may have is known: a comparison, a Select Case and a copy give what they
    // gave.
    [TestMethod]
    [DataRow("If TextBox1.TextAlign = fmTextAlignRight Then n = 1", "If TextBox1.Alignment = 1 Then n = 1")]
    [DataRow("If 1 <> TextBox1.TextAlign Then n = 1", "If 0 <> TextBox1.Alignment Then n = 1")]
    [DataRow("With TextBox1 | If .TextAlign = 2 Then .TextAlign = 3 | End With", "With TextBox1 | If .Alignment = 2 Then .Alignment = 1 | End With")]
    [DataRow("Select Case TextBox1.TextAlign | Case fmTextAlignLeft, 2 | n = 1 | Case Is = 3 | n = 3 | Case Else | n = 1 | End Select",
        "Select Case TextBox1.Alignment | Case 0, 2 | n = 1 | Case Is = 1 | n = 3 | Case Else | n = 1 | End Select")]
    [DataRow("TextBox1.TextAlign = InstructionsLabel.TextAlign", "TextBox1.Alignment = InstructionsLabel.Alignment")]
    [DataRow("If OptionButton1.Alignment = OptionButton2.Alignment Then n = 1", "If OptionButton1.CheckAlign = OptionButton2.CheckAlign Then n = 1")]
    [DataRow("If OptionButton1.SpecialEffect = fmButtonEffectSunken Then n = 1", "If OptionButton1.Appearance = 1 Then n = 1")]
    [DataRow("TextBox1.SpecialEffect = fmSpecialEffectFlat", "TextBox1.Appearance = 0")]
    [DataRow("TextBox1.SpecialEffect = fmSpecialEffectRaised", "TextBox1.Appearance = 2")]
    [DataRow("If TextBox1.SpecialEffect = fmSpecialEffectSunken Then n = 1", "If TextBox1.Appearance = 1 Then n = 1")]
    [DataRow("TextBox1.SpecialEffect = InstructionsLabel.SpecialEffect", "TextBox1.Appearance = InstructionsLabel.Appearance")]
    public Task AValueAUserFormReads_IsComparedWithRDFormsOwn(string statements, string written) => AssertRewritten(statements, written);

    [TestMethod]
    [DataRow("If List1.ListStyle = fmListStyleOption Then List1.ListStyle = 0", "If List1.CheckBoxes = True Then List1.CheckBoxes = False")]
    public void AUserFormsListStyle_IsWhetherTheListHasCheckBoxes(string statement, string written)
    {
        var form = PortedHandlersTests.UserForm1With("Public Sub Run()", statement, "End Sub");

        StringAssert.Contains(PortedHandlersTests.PortedUserForm(multiSelect: false, form), written);
    }

    // what a member is compared with, or what is done with it, is not known, or the two members have not the same values: an OptionButton's edge is flat or sunken
    // alone.
    [TestMethod]
    [DataRow("OptionButton1.SpecialEffect = TextBox1.SpecialEffect", 2, DisplayName = "the values of one of two members are all known")]
    [DataRow("TextBox1.SpecialEffect = OptionButton1.SpecialEffect", 2)]
    [DataRow("If OptionButton1.SpecialEffect = TextBox1.SpecialEffect Then n = 1", 2)]
    [DataRow("If TextBox1.SpecialEffect = OptionButton1.SpecialEffect Then n = 1", 2)]
    [DataRow("If TextBox1.TextAlign > 1 Then n = 1", 1)]
    [DataRow("If TextBox1.TextAlign = n Then n = 1", 1)]
    [DataRow("If TextBox1.TextAlign = OptionButton1.Alignment Then n = 1", 2, DisplayName = "two members of other values")]
    [DataRow("Select Case TextBox1.TextAlign | Case 1 | n = 1 | Case 2 To 3 | n = 2 | End Select", 1)]
    [DataRow("Select Case TextBox1.TextAlign | Case Is > 1 | n = 2 | End Select", 1)]
    [DataRow("n = TextBox1.TextAlign", 1)]
    [DataRow("Debug.Print CStr(TextBox1.TextAlign)", 1)]
    [DataRow("TextBox1.TextAlign = n", 1)]
    [DataRow("TextBox1.TextAlign = IIf(n = 1, 1, 3)", 1)]
    [DataRow("Const Centered As Long = 2 | TextBox1.TextAlign = Centered", 1)]
    public async Task AValueAUserFormReads_ThatIsNotKnown_StaysAsItIs_WithAWarning(string statements, int warnings)
    {
        var line = statements.Split(" | ").Single(statement => statement.Contains("TextBox1", StringComparison.Ordinal));

        await AssertRewritten(statements, statements, string.Join(", ", Enumerable.Repeat($"Fails RenamedValues: {line}", warnings)));
    }

    // a member of a control the form names: the library declares it, and RDForms' class has another, or none.
    [TestMethod]
    [DataRow("TextBox1.Value = \"x\"", "")]
    [DataRow("ComboBox1.Value = \"x\"", "")]
    [DataRow("Debug.Print TextBox1.Parent.Name", "", DisplayName = "MSForms' Parent is what holds the control too")]
    [DataRow("TextBox1.TextAlign = 4", "Fails RenamedValues: TextBox1.TextAlign = 4")]
    [DataRow("Place TextBox1 | End Sub | Public Sub Place(ByVal t As MSForms.TextBox) | t.Left = 6", "", DisplayName = "a parameter that other modules may give")]
    [DataRow("OptionButton1.Accelerator = \"O\"", "Fails Accelerator: OptionButton1.Accelerator = \"O\"")]
    [DataRow("OptionButton1.Value = True", "")]
    public async Task AMemberOfAUserFormsControl_StaysAsItIs_WithAWarning(string statement, string warned)
        => Assert.AreEqual(warned, await WarnedFor("ExampleView", [ExampleView($"Public Sub Run() | {statement} | End Sub"), Sheet1]));

    // a ProgressBar is a control of the form whichever of its two libraries it is of, and whether or not the project has a description of it.
    [TestMethod]
    [DataRow("MSComctlLib", "ProgressBar1.Orientation = 1", "ProgressBar1.Orientation = 0")]
    [DataRow("ComctlLib", "ProgressBar1.Orientation = 1", "ProgressBar1.Orientation = 0")]
    [DataRow("MSComctlLib", "Me.ProgressBar1.Orientation = ccOrientationHorizontal", "Me.ProgressBar1.Orientation = 1")]
    [DataRow("MSComctlLib", "Dim p As MSComctlLib.ProgressBar | Set p = ProgressBar1 | p.Orientation = 0",
        "Dim p As RDForms.ProgressBar | Set p = ProgressBar1 | p.Orientation = 1")]
    [DataRow("ComctlLib", "Dim p As ComctlLib.ProgressBar", "Dim p As RDForms.ProgressBar")]
    [DataRow("MSComctlLib", "Dim p As ProgressBar", "Dim p As RDForms.ProgressBar")]
    [DataRow("ComctlLib", "Dim p As ProgressBar", "Dim p As RDForms.ProgressBar")]
    public async Task AProgressBar_OfEitherLibrary_IsPorted(string library, string statements, string written)
    {
        var files = WithoutCompanions([("Meters.frm", Meters(library, Procedure(statements)))]);
        var libraries = library == "MSComctlLib" ? CommonControls.Value : null;

        Assert.AreEqual($"{Procedure(string.Empty)[0]} | {written} | End Sub", await CodeAfterPort("Meters", "Meters.rdform", files, libraries));
        Assert.AreEqual(string.Empty, await WarnedFor("Meters", files, libraries));
    }

    [TestMethod]
    [DataRow("MSComctlLib")]
    [DataRow("ComctlLib")]
    public async Task WhatRDFormsProgressBarDoesNotHave_StaysAsItIs_WithAWarning(string library)
    {
        var files = WithoutCompanions([("Meters.frm", Meters(library, "Private Sub ProgressBar1_Click()", "    ProgressBar1.Scrolling = 1", "End Sub",
            "Private Sub ProgressBar1_MouseDown(Button As Integer, Shift As Integer, x As Single, y As Single)", "End Sub"))]);

        Assert.AreEqual("NeverRuns HandlerNoEvent: Private Sub ProgressBar1_Click(), Fails NotInRDForms: ProgressBar1.Scrolling = 1",
            await WarnedFor("Meters", files, library == "MSComctlLib" ? CommonControls.Value : null));
    }

    [TestMethod]
    public async Task AClassOfTheProjectNamedLikeACommonControl_Stands()
    {
        const string Statements = "Dim p As ProgressBar | Set p = New ProgressBar | p.Orientation = 1";
        (string, string)[] files = [("Board.frm", Board(Procedure(Statements))),
            ("ProgressBar.cls", Widget.Replace("Widget", "ProgressBar").Replace("Public Left", "Public Orientation"))];

        Assert.AreEqual(Statements, await Rewritten("Board", "Board.rdform", files));
        Assert.AreEqual(string.Empty, await WarnedFor("Board", files));
    }

    // VB's two scroll bars are one class of RDForms: a variable of either is of that one, and what asks which of the two a control is has a warning.
    [TestMethod]
    [DataRow("Dim b As VScrollBar", "Dim b As RDForms.ScrollBar", "")]
    [DataRow("If TypeOf ctl Is HScrollBar Then n = 1", null, "AnotherResult ScrollBarClass: If TypeOf ctl Is HScrollBar Then n = 1")]
    [DataRow("If TypeOf ctl Is VB.VScrollBar Then n = 1", null, "AnotherResult ScrollBarClass: If TypeOf ctl Is VB.VScrollBar Then n = 1")]
    [DataRow("If TypeName(ctl) = \"VScrollBar\" Then n = 1", null, "AnotherResult ScrollBarName: If TypeName(ctl) = \"VScrollBar\" Then n = 1")]
    [DataRow("s = \"TextBox\"", null, "")]
    [DataRow("Me.Controls.Add \"VB.HScrollBar\", \"x\"", null, "AnotherResult OrderOfVisualBasic: Me.Controls.Add \"VB.HScrollBar\", \"x\"", DisplayName = "the ProgID says which way the bar goes")]
    public async Task CodeThatTellsTheTwoScrollBarsApart_HasAWarning(string statement, string? written, string warned)
    {
        (string, string) form = ("Meters.frm", Meters("MSComctlLib", Procedure(statement)));

        Assert.AreEqual(written ?? statement, await Rewritten("Meters", "Meters.rdform", form));
        Assert.AreEqual(warned, await WarnedFor("Meters", form));
    }

    [TestMethod]
    public async Task AStringNamedLikeAScrollBar_InAProjectWhoseFormHasNone_HasNoWarning()
        => Assert.AreEqual(string.Empty, await WarnedFor("Board", ("Board.frm", Board(Procedure("s = \"HScrollBar\"")))));

    [TestMethod]
    [DataRow("If TypeOf ctl Is HScrollBar Then n = 2", "1")]
    [DataRow("If TypeOf ctl Is VScrollBar Then n = 2", "0")]
    [DataRow("If TypeName(ctl) = \"HScrollBar\" Then n = 2", "1")]
    public void AWarningOfAScrollBar_HasTheOrientationToTestFor(string statement, string orientation)
        => StringAssert.Contains(Port("Meters", ("Meters.frm", Meters("MSComctlLib", Procedure(statement)))).Findings
            .Single(finding => EffectOf(finding) is not null).Message, $" {orientation} ");

    // a VB6 control's Parent is its form, whatever holds it, and RDForms' is what holds it directly: the code names the form.
    [TestMethod]
    [DataRow("Set ctl = Text1.Parent", "Set ctl = Me")]
    [DataRow("Me.Text1.Parent.Caption = s", "Me.Caption = s")]
    [DataRow("Cell(n).Parent.Caption = s", "Me.Caption = s", DisplayName = "an element of a control array")]
    [DataRow("With Text1 | .Parent.Caption = s | End With", "With Text1 | Me.Caption = s | End With")]
    [DataRow("n = Text1.Parent.Width", "n = CSng(Me.Width * 15)", DisplayName = "a length of the form")]
    [DataRow("Board.Text1.Parent.Left = n", "Board.Left = n / 15")]
    [DataRow("Text1.Parent.DrawWidth = n", "Me.LineWidth = n", DisplayName = "a member that is renamed")]
    public async Task TheParentOfAControl_IsTheForm(string statements, string written)
    {
        Assert.AreEqual(written, await RewrittenInBoard(statements));
        Assert.AreEqual(string.Empty, await WarnedFor("Board", ("Board.frm", Board(Procedure(statements)))));
    }

    [TestMethod]
    [DataRow("Board.Text1.Parent.Caption = s", "Board.Caption = s")]
    [DataRow("Dim b As Board | Set b = New Board | b.Text1.Parent.Caption = s", "Dim b As Board | Set b = New Board | b.Caption = s", DisplayName = "the instance the control is of")]
    public async Task TheParentOfAControl_IsTheFormTheOtherModuleNames(string statements, string written)
        => Assert.AreEqual(written, await Rewritten("Board", "Helpers.bas", ("Board.frm", Board()),
            ("Helpers.bas", Lines(["Attribute VB_Name = \"Helpers\"", "Option Explicit", .. Procedure(statements)]))));

    // what may be another object's Parent, what drops an index that is computed, and a With block whose object has no name of the form to write.
    [TestMethod]
    [DataRow("Board.rdform", "Set ctl = ctl.Parent", "AnotherResult Parent: Set ctl = ctl.Parent")]
    [DataRow("Board.rdform", "Dim t As VB.TextBox | Set t = Text1 | Set ctl = t.Parent", "AnotherResult Parent: Set ctl = t.Parent")]
    [DataRow("Board.rdform", "Cell(List1.ListIndex).Parent.Caption = s", "AnotherResult Parent: Cell(List1.SelectedIndex).Parent.Caption = s")]
    [DataRow("Helpers.bas", "With Board.Text1 | .Parent.Caption = s | End With", "AnotherResult Parent: .Parent.Caption = s")]
    [DataRow("Board.rdform", "Set ctl = Text1 _ | .Parent", "AnotherResult Parent: .Parent", DisplayName = "on two lines")]
    [DataRow("Board.rdform", "Dim w As Widget | Set ctl = w.Parent", "")]
    public async Task AParentThatIsNotShownToBeTheForm_StaysAsItIs_WithAWarning(string module, string statements, string warned)
        => Assert.AreEqual(warned, await WarnedFor("Board", ("Board.frm", Board(module == "Board.rdform" ? Procedure(statements) : [])), ("Widget.cls", Widget),
            ("Helpers.bas", Lines(["Attribute VB_Name = \"Helpers\"", "Option Explicit", .. module == "Helpers.bas" ? Procedure(statements) : []]))));

    // the port adds a procedure to the form, and takes its designer out of the file: a warning has the line its code is at then.
    [TestMethod]
    public async Task TheWarnings_AreAtTheLinesOfThePortedFiles()
    {
        var board = Board("Public Sub Above()", "    Debug.Print Check1.Value", "End Sub", "Private Sub Option1_Click()", "End Sub", "Public Sub Below()",
            "    Debug.Print Image1.Stretch", "End Sub");
        var helpers = Lines("Attribute VB_Name = \"Helpers\"", "Public Sub Run()", "    Debug.Print Board.Check1.Value", "End Sub");

        var (port, files) = await Ported("Board", WithoutCompanions([("Board.frm", board), ("Helpers.bas", helpers)]));

        var lines = files.File.ReadAllLines(Path.Combine(Folder, "Board.rdform"));
        Assert.Contains("Private Sub Option1_Changed()", lines);
        var warned = port.Findings.Where(finding => EffectOf(finding) is not null)
            .Select(warning => (Path.GetFileName(warning.Location!.Value.Uri.LocalPath), warning.Location.Value.Range.Start.Line)).ToArray();
        CollectionAssert.AreEqual(new[]
        {
            ("Board.rdform", Array.IndexOf(lines, "    Debug.Print Check1.Value")),
            ("Board.rdform", Array.IndexOf(lines, "    Debug.Print Image1.Stretch")),
            ("Helpers.bas", 2),
        }, warned);
    }

    // the code after Option Explicit in the module the port leaves, its lines joined with " | ".
    internal static async Task<string> CodeAfterPort(string form, string module, IReadOnlyList<Companioned> files, IReadOnlyList<Symbol>? libraries = null)
    {
        var (_, fileSystem) = await Ported(form, files, libraries);
        var lines = fileSystem.File.ReadAllText(Path.Combine(Folder, module)).Split("\r\n").ToList();
        return string.Join(" | ", lines.Skip(lines.IndexOf("Option Explicit") + 1).TakeWhile(line => line.Length > 0));
    }

    // a file the port leaves, whole, and what it reports.
    internal static async Task<string> TextAfterPort(string form, string file, IReadOnlyList<Companioned> files)
        => (await Ported(form, files)).Files.File.ReadAllText(Path.Combine(Folder, file));

    internal static async Task<IReadOnlyList<RefactorNotice>> FindingsOf(string form, params Companioned[] files) => (await Ported(form, files)).Port.Findings;

    private static Task<string> BoardAfterPort(string code, params (string File, string Source)[] others)
        => CodeAfterPort("Board", "Board.rdform", [("Board.frm", Board(code.Split(" | ")), default), .. others.Select(other => (other.File, other.Source, ReadOnlyMemory<byte>.Empty))]);

    // MVVM's ExampleView, a UserForm with TextBox1, ComboBox1 and OptionButton1 among its controls, and its .frx.
    internal static (string File, string Source, ReadOnlyMemory<byte> Companion) ExampleView(string code)
        => ("ExampleView.frm", UnattendedRunTests.ExampleView(string.Join("\r\n", code.Split(" | ")) + "\r\n").Source, UnattendedRunTests.Fixture("ExampleView.frx"));

    // a VB6 handler whose event RDForms raises under another name: one that every raise stands for is renamed; one that a condition tells apart is kept,
    // under a name no RDForms event reaches, and a handler of the RDForms event calls it where the condition holds, on the control the handler is of, or the
    // element of the array that raised it.
    [TestMethod]
    [DataRow("Private Sub Text1_Change() | Debug.Print 1 | End Sub", "Private Sub Text1_Changed() | Debug.Print 1 | End Sub", DisplayName = "a TextBox's Change")]
    [DataRow("Private Sub Check1_Click() | Debug.Print 1 | End Sub", "Private Sub Check1_Changed() | Debug.Print 1 | End Sub", DisplayName = "a CheckBox's Click")]
    [DataRow("Private Sub Text1_Change() | Debug.Print Text1.Text | End Sub", "Private Sub Text1_Changed() | Debug.Print Text1.Value | End Sub",
        DisplayName = "a handler that reads a member of its control")]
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
        "Private Sub Combo1_Click_Legacy() | Debug.Print 2 | End Sub | Private Sub Combo1_SelectionChanged() |     If Combo1.SelectedIndex <> -1 Then Combo1_Click_Legacy | End Sub"
        + " | Private Sub Combo1_Change_Legacy() | Debug.Print 1 | End Sub | Private Sub Combo1_Changed() |     If Combo1.SelectedIndex = -1 Then Combo1_Change_Legacy | End Sub",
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

    // what the program prints is its text, whatever it says.
    [TestMethod]
    public async Task ARenamedHandlersName_ThatIsPrinted_Stands()
        => Assert.AreEqual(string.Empty, await WarnedFor("Board", ("Board.frm", Board("Private Sub Check1_Click()", "Debug.Print \"Check1_Click\"; 1", "End Sub"))));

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
        + " | Private Sub ComboBox1_SelectionChanged() |     If ComboBox1.SelectedIndex <> -1 Then ComboBox1_Click_Legacy | End Sub", DisplayName = "a ComboBox's Click")]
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

    // X and Y are in points in a UserForm, and in pixels in RDForms, 0.75 points to a pixel: each read is converted, and stays a Single, and what is converted
    // is one value to an operator.
    [TestMethod]
    [DataRow("Beep", "Beep", DisplayName = "neither is read")]
    [DataRow("Debug.Print X; (Y)", "Debug.Print X * 0.75!; (Y * 0.75!)")]
    [DataRow("Me.Caption = X & \", \" & Y", "Me.Caption = (X * 0.75!) & \", \" & (Y * 0.75!)")]
    [DataRow("Select Case X | Case Is > Y | Beep | End Select", "Select Case X * 0.75! | Case Is > Y * 0.75! | Beep | End Select")]
    [DataRow("Debug.Print Round(X)", "Debug.Print Round(X * 0.75!)", DisplayName = "given to a function of VBA")]
    [DataRow("TextBox1.Left = X", "TextBox1.Left = X * 0.75! / 0.75", DisplayName = "given to a length")]
    [DataRow("TextBox1.Move X, Y", "TextBox1.Move X * 0.75! / 0.75, Y * 0.75! / 0.75", DisplayName = "given to Move")]
    [DataRow("Check X | End Sub | Private Sub Check(ByVal edge As Single)", "Check X * 0.75! | End Sub | Private Sub Check(ByVal edge As Single)",
        DisplayName = "given to a procedure's ByVal parameter")]
    public Task AUserFormsMouseHandler_ReadsXAndYInPoints(string statements, string written)
        => AssertPorted($"Private Sub TextBox1_MouseMove{MouseParameters} | {statements} | End Sub",
            $"Private Sub TextBox1_MouseMove{RDFormsMouseParameters} | {written} | End Sub");

    // a parameter with no ByVal gets the variable, or a copy of an expression: a procedure that never writes to it does the same with either.
    [TestMethod]
    [DataRow("Check X, Y | End Sub | Private Sub Check(a As Single, b As Single) | Debug.Print a; b",
        "Check X * 0.75!, Y * 0.75! | End Sub | Private Sub Check(a As Single, b As Single) | Debug.Print a; b")]
    [DataRow("Me.Check X | End Sub | Public Sub Check(ByRef a As Variant) | Debug.Print a",
        "Me.Check X * 0.75! | End Sub | Public Sub Check(ByRef a As Variant) | Debug.Print a", DisplayName = "a Variant")]
    [DataRow("Debug.Print Twice(X) | End Sub | Private Function Twice(a As Single) As Single | Twice = a + a | End Function | Private Sub Rest() | Beep",
        "Debug.Print Twice(X * 0.75!) | End Sub | Private Function Twice(a As Single) As Single | Twice = a + a | End Function | Private Sub Rest() | Beep",
        DisplayName = "a function")]
    [DataRow("Check X | End Sub | Private Sub Check(a As Single) | Deeper a | End Sub | Private Sub Deeper(b As Single) | Debug.Print b",
        "Check X * 0.75! | End Sub | Private Sub Check(a As Single) | Deeper a | End Sub | Private Sub Deeper(b As Single) | Debug.Print b",
        DisplayName = "passed on to a procedure that reads it")]
    public Task AUserFormsMouseHandler_GivesAProcedureThatOnlyReadsXPoints(string statements, string written)
        => AUserFormsMouseHandler_ReadsXAndYInPoints(statements, written);

    // the procedure of a standard module is the one that runs; one of a class may be another class's, which implements it, and what a Declare does is not known.
    [TestMethod]
    [DataRow("Helpers.Check X", "Debug.Print a", "Helpers.Check X * 0.75!", DisplayName = "read by a standard module's")]
    [DataRow("Check X", "Debug.Print a", "Check X * 0.75!", DisplayName = "read by a standard module's, called by its name alone")]
    [DataRow("Check X", "a = 0", null, DisplayName = "assigned by a standard module's")]
    [DataRow("Check X", "Take a", null, DisplayName = "passed on to a Declare")]
    [DataRow("Dim w As New Widget | w.Check X", "Debug.Print a", null, DisplayName = "read by a class's")]
    public async Task AUserFormsMouseHandler_GivesAnotherModulesProcedurePoints_WhereItIsKnownToOnlyReadX(string statements, string body, string? written)
    {
        string[] check = ["Public Sub Check(a As Single)", $"    {body}", "End Sub"];
        (string, string, ReadOnlyMemory<byte>)[] files =
        [
            ExampleView($"Private Sub TextBox1_MouseMove{MouseParameters} | {statements} | End Sub"),
            ("Helpers.bas", Lines(["Attribute VB_Name = \"Helpers\"", "Option Explicit",
                "Private Declare PtrSafe Sub Take Lib \"lib\" (a As Single)", .. check]), default),
            ("Widget.cls", Lines(["VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", "Attribute VB_Name = \"Widget\"", "Option Explicit",
                .. check]), default),
        ];
        var header = $"Private Sub TextBox1_MouseMove{(written is null ? MouseParameters : RDFormsMouseParameters)}";

        Assert.AreEqual($"{header} | {written ?? statements} | End Sub", await CodeAfterPort("ExampleView", "ExampleView.rdform", files));
        Assert.AreEqual(written is null ? $"DoesNotCompile HandlerParameters: {header}" : string.Empty, await WarnedFor("ExampleView", files));
    }

    // X as another handler gets it is in pixels until the last one reads it, and code that calls a handler which reads neither gives it nothing that counts.
    [TestMethod]
    [DataRow("Private Sub TextBox1_MouseMove" + MouseParameters + " | Debug.Print X | End Sub | Private Sub OptionButton1_MouseMove"
        + "(ByVal b As Integer, ByVal s As Integer, ByVal across As Single, ByVal down As Single) | TextBox1_MouseMove b, s, across, down | Debug.Print down | End Sub",
        "Private Sub TextBox1_MouseMove" + RDFormsMouseParameters + " | Debug.Print X * 0.75! | End Sub | Private Sub OptionButton1_MouseMove"
        + "(b As Integer, s As Integer, across As Single, down As Single) | TextBox1_MouseMove b, s, across, down * 0.75! | Debug.Print down * 0.75! | End Sub",
        DisplayName = "a handler, with names of its own, that calls another's")]
    [DataRow("Private Sub TextBox1_MouseMove" + MouseParameters + " | Beep | End Sub | Public Sub Run() | TextBox1_MouseMove 1, 0, 6, 6 | End Sub",
        "Private Sub TextBox1_MouseMove" + RDFormsMouseParameters + " | Beep | End Sub | Public Sub Run() | TextBox1_MouseMove 1, 0, 6, 6 | End Sub",
        DisplayName = "the code calls one that reads neither")]
    public Task AUserFormsMouseHandler_ThatTheCodeCalls_Moves_WhereItIsGivenPixels(string code, string ported) => AssertPorted(code, ported);

    // people drag a control by the place where the mouse was pressed, which a variable of the module holds: that place, the mouse and the control's are in points.
    [TestMethod]
    public Task AUserFormsDrag_IsInPoints()
        => AssertPorted($"Private startX As Single | Private Sub TextBox1_MouseDown{MouseParameters} | startX = X | End Sub"
                + $" | Private Sub TextBox1_MouseMove{MouseParameters} | If Button = 1 Then TextBox1.Left = TextBox1.Left + X - startX | End Sub",
            $"Private startX As Single | Private Sub TextBox1_MouseDown{RDFormsMouseParameters} | startX = X * 0.75! | End Sub"
                + $" | Private Sub TextBox1_MouseMove{RDFormsMouseParameters}"
                + " | If Button = 1 Then TextBox1.Left = (CSng(TextBox1.Left * 0.75) + (X * 0.75!) - startX) / 0.75 | End Sub");

    private static async Task AssertPorted(string code, string ported)
    {
        Assert.AreEqual(ported, await CodeAfterPort("ExampleView", "ExampleView.rdform", [ExampleView(code)]));
        Assert.AreEqual(string.Empty, await WarnedFor("ExampleView", [ExampleView(code)]));
    }

    // a VB6 control gives X and Y in twips, whatever the scale of what holds it, and RDForms in pixels. A form and a PictureBox give them in their own scale,
    // in VB6 and in RDForms: what their handlers read stands.
    private const string VB6MouseParameters = "(Button As Integer, Shift As Integer, X As Single, Y As Single)";

    private static string BoardWithAPictureBox(string handler, string scaleMode = "1")
        => Board(handler.Split(" | ")).Replace("   Begin VB.CommandButton cmdOK ", Lines($"   ScaleMode       =   {scaleMode}",
            "   Begin VB.PictureBox Picture1 ", "      Height          =   330", "   End") + "   Begin VB.CommandButton cmdOK ");

    [TestMethod]
    [DataRow("Text1_MouseMove" + VB6MouseParameters, "Debug.Print X; (Y)", "Debug.Print X * 15; (Y * 15)")]
    [DataRow("Text1_MouseDown" + VB6MouseParameters, "cmdOK.Move X, Y", "cmdOK.Move X * 15 / 15, Y * 15 / 15")]
    [DataRow("Text1_MouseUp" + VB6MouseParameters, "If X > 150 Then Beep", "If (X * 15) > 150 Then Beep")]
    [DataRow("Text1_MouseUp" + VB6MouseParameters, "PSet (X, Y)", "PSet (X * 15, Y * 15)", DisplayName = "a point drawn on the form")]
    [DataRow("Text1_MouseUp" + VB6MouseParameters, "Beep", "Beep", DisplayName = "neither is read")]
    [DataRow("Cell_MouseMove(at As Integer, b As Integer, s As Integer, across As Single, down As Single)", "Debug.Print at; across",
        "Debug.Print at; across * 15", DisplayName = "an element of a control array, and names of the program's own")]
    [DataRow("Form_MouseMove" + VB6MouseParameters, "Debug.Print X", "Debug.Print X", DisplayName = "the form")]
    [DataRow("Picture1_MouseMove" + VB6MouseParameters, "Debug.Print X", "Debug.Print X", DisplayName = "a PictureBox")]
    public async Task AVB6ControlsMouseHandler_ReadsXAndYInTwips_WhateverTheScale(string header, string statement, string written)
    {
        foreach (var scaleMode in new[] { "1", "3" })
        {
            // in pixels, a control's own lengths stand as they are.
            var expected = scaleMode == "3" ? written.Replace(" / 15", "") : written;
            var form = WithoutCompanions([("Board.frm", BoardWithAPictureBox($"Private Sub {header} | {statement} | End Sub", scaleMode))]);

            Assert.AreEqual($"Private Sub {header} | {expected} | End Sub", await CodeAfterPort("Board", "Board.rdform", form), scaleMode);
        }
    }

    // a control that a WithEvents variable of the form's module holds, as VB6's code does for one it makes, is ported as the designer's are.
    [TestMethod]
    [DataRow("Private WithEvents made As Label | Private Sub made_MouseMove" + VB6MouseParameters + " | Debug.Print X | End Sub",
        "Private WithEvents made As RDForms.Label | Private Sub made_MouseMove" + VB6MouseParameters + " | Debug.Print X * 15 | End Sub",
        DisplayName = "a Label's mouse")]
    [DataRow("Private WithEvents made As VB.PictureBox | Private Sub made_MouseMove" + VB6MouseParameters + " | Debug.Print X | End Sub",
        "Private WithEvents made As RDForms.PictureBox | Private Sub made_MouseMove" + VB6MouseParameters + " | Debug.Print X | End Sub",
        DisplayName = "a PictureBox's, which is in its own scale")]
    [DataRow("Public WithEvents made As VB.CheckBox | Private Sub made_Click() | Beep | End Sub",
        "Public WithEvents made As RDForms.CheckBox | Private Sub made_Changed() | Beep | End Sub", DisplayName = "a CheckBox's Click")]
    public async Task AVB6VariableWithEvents_HandlesItsControl_AsTheFormHandlesItsOwn(string code, string ported)
    {
        Assert.AreEqual(ported, await BoardAfterPort(code));
        Assert.AreEqual(string.Empty, await WarnedFor("Board", ("Board.frm", Board(code.Split(" | ")))));
    }

    // a UserForm's variable takes RDForms' class, and its handlers RDForms' parameters, where it holds the form's controls alone. Enter, Exit, BeforeUpdate and
    // AfterUpdate are the form's to handle, so a procedure named for one is no handler of a variable; and no variable says whether its ListBox raised a Click.
    [TestMethod]
    [DataRow("Private WithEvents box As MSForms.TextBox | Public Sub Fill() | Set box = TextBox1 | End Sub | Private Sub box_MouseMove" + MouseParameters
            + " | Debug.Print X | End Sub | Private Sub box_KeyDown(ByVal KeyCode As MSForms.ReturnInteger, ByVal Shift As Integer)"
            + " | Debug.Print KeyCode.Value | End Sub",
        "Private WithEvents box As RDForms.TextBox | Public Sub Fill() | Set box = TextBox1 | End Sub | Private Sub box_MouseMove" + RDFormsMouseParameters
            + " | Debug.Print X * 0.75! | End Sub | Private Sub box_KeyDown(KeyCode As Integer, Shift As Integer) | Debug.Print KeyCode | End Sub",
        "", DisplayName = "a control's mouse and keys")]
    [DataRow("Private WithEvents box As MSForms.TextBox | Private Sub box_AfterUpdate() | Beep | End Sub",
        "Private WithEvents box As RDForms.TextBox | Private Sub box_AfterUpdate() | Beep | End Sub", "", DisplayName = "an event of the form's alone")]
    [DataRow("Private WithEvents list As MSForms.ListBox | Private Sub list_Click() | Beep | End Sub",
        "Private WithEvents list As RDForms.ListBox | Private Sub list_Click() | Beep | End Sub",
        "AnotherResult HandlerNotMoved: Private Sub list_Click()", DisplayName = "a ListBox's Click")]
    public async Task AUserFormsVariableWithEvents_HandlesItsControl_AsTheFormHandlesItsOwn(string code, string ported, string warned)
    {
        Assert.AreEqual(ported, await CodeAfterPort("ExampleView", "ExampleView.rdform", [ExampleView(code), Sheet1]));
        Assert.AreEqual(warned, await WarnedFor("ExampleView", [ExampleView(code), Sheet1]));
    }

    internal static Companioned ClassModule(string name, string code) => ($"{name}.cls", Lines(
        ["VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", $"Attribute VB_Name = \"{name}\"", "Option Explicit", .. code.Split(" | ")]), default);

    private const string KeyPress = "_KeyPress(ByVal KeyAscii As MSForms.ReturnInteger)";
    private const string RDFormsKeyPress = "_KeyPress(KeyAscii As Integer)";

    // the handlers of a control that a class module's variable holds, once no form of its library is left: the variable is RDForms', and they are written as
    // the form's own are, in the module they are in.
    [TestMethod]
    [DataRow("Private Sub Box" + KeyPress + " | If Not Chr$(KeyAscii.Value) Like \"[0-9]\" Then KeyAscii.Value = 0 | End Sub",
        "Private Sub Box" + RDFormsKeyPress + " | If Not Chr$(KeyAscii) Like \"[0-9]\" Then KeyAscii = 0 | End Sub", DisplayName = "a filter of keys")]
    [DataRow("Private Sub Box_MouseUp" + MouseParameters + " | If Button = 1 Then Beep | End Sub",
        "Private Sub Box_MouseUp" + RDFormsMouseParameters + " | If Button = 1 Then Beep | End Sub", DisplayName = "a mouse handler that reads no position")]
    [DataRow("Public Event Moved(ByVal X As Single) | Private Sub Box_MouseMove" + MouseParameters + " | Debug.Print Y | RaiseEvent Moved(X) | End Sub",
        "Public Event Moved(ByVal X As Single) | Private Sub Box_MouseMove" + RDFormsMouseParameters + " | Debug.Print Y * 0.75! | RaiseEvent Moved(X * 0.75!) | End Sub",
        DisplayName = "a mouse handler that raises an event of the class")]
    [DataRow("Private Sub Box_Change() | Beep | End Sub | Public Sub Run() | Box_Change | Me.Box_Change | End Sub",
        "Private Sub Box_Changed() | Beep | End Sub | Public Sub Run() | Box_Changed | Me.Box_Changed | End Sub", DisplayName = "a Change, and its calls")]
    public async Task AClassModulesHandlers_ArePorted_OnceNoFormOfTheLibraryIsLeft(string code, string ported)
    {
        const string held = "Public WithEvents Box As MSForms.TextBox | ";
        IReadOnlyList<Companioned> files = [ExampleView("Public Sub Run() | End Sub"), ClassModule("Watcher", held + code),
            ClassModule("Other", "Public Sub Box_Change() | End Sub | Public Sub Run() | Box_Change | End Sub")];

        Assert.AreEqual(held.Replace("MSForms", "RDForms") + ported, await CodeAfterPort("ExampleView", "Watcher.cls", files, UserFormLibraries.Value));
        Assert.AreEqual(string.Empty, await WarnedFor("ExampleView", files, UserFormLibraries.Value));
        Assert.AreEqual("Public Sub Box_Change() | End Sub | Public Sub Run() | Box_Change | End Sub",
            await CodeAfterPort("ExampleView", "Other.cls", files, UserFormLibraries.Value));
    }

    // two events of a control that are one of RDForms': the class gets the handler that calls both.
    [TestMethod]
    public async Task AClassModulesTwoHandlersOfOneEvent_AreCalledFromAHandlerTheClassGets()
    {
        const string code = "Public WithEvents Check As MSForms.CheckBox | Private Sub Check_Click() | Beep | End Sub | Private Sub Check_Change() | Beep | End Sub";
        IReadOnlyList<Companioned> files = [ExampleView("Public Sub Run() | End Sub"), ClassModule("Watcher", code)];

        Assert.AreEqual("Public WithEvents Check As RDForms.CheckBox | Private Sub Check_Click_Legacy() | Beep | End Sub | Private Sub Check_Change_Legacy() | Beep"
            + " | End Sub | Private Sub Check_Changed() |     Check_Change_Legacy |     Check_Click_Legacy | End Sub",
            await CodeAfterPort("ExampleView", "Watcher.cls", files, UserFormLibraries.Value));
        Assert.AreEqual(string.Empty, await WarnedFor("ExampleView", files, UserFormLibraries.Value));
    }

    [TestMethod]
    public async Task AClassModulesHandlersOfAVB6Control_ArePorted_OnceNoVB6FormIsLeft()
    {
        IReadOnlyList<Companioned> files = [("Board.frm", Board(), default), ClassModule("Watcher", "Public WithEvents Box As VB.TextBox | Private Sub Box_MouseMove"
            + VB6MouseParameters + " | Debug.Print X | End Sub | Private Sub Box_Change() | Beep | End Sub | Private Sub Box_DblClick() | Beep | End Sub")];

        Assert.AreEqual("Public WithEvents Box As RDForms.TextBox | Private Sub Box_MouseMove" + VB6MouseParameters + " | Debug.Print X * 15 | End Sub"
            + " | Private Sub Box_Changed() | Beep | End Sub | Private Sub Box_DblClick(Cancel As Boolean) | Beep | End Sub",
            await CodeAfterPort("Board", "Watcher.cls", files));
        Assert.AreEqual(string.Empty, await WarnedFor("Board", files));
    }

    // no object of MSForms is left once the last form is ported, a worksheet's control included.
    [TestMethod]
    public async Task AClassModulesHandlers_ArePorted_WhereTheVariableIsGivenAWorksheetsControl()
    {
        const string code = "Public WithEvents Box As MSForms.TextBox | Public Sub Fill() | Set Box = Sheet1.TextBox1 | End Sub | Private Sub Box" + KeyPress
            + " | KeyAscii.Value = 0 | End Sub";
        IReadOnlyList<Companioned> files = [ExampleView("Public Sub Run() | End Sub"), Sheet1, ClassModule("Watcher", code)];

        Assert.AreEqual("Public WithEvents Box As RDForms.TextBox | Public Sub Fill() | Set Box = Sheet1.TextBox1 | End Sub | Private Sub Box" + RDFormsKeyPress
            + " | KeyAscii = 0 | End Sub", await CodeAfterPort("ExampleView", "Watcher.cls", files, UserFormLibraries.Value));
        Assert.AreEqual(string.Empty, await WarnedFor("ExampleView", files, UserFormLibraries.Value));
    }

    // a procedure of another module that a handler gives its KeyAscii to takes the value, by reference, as the handler does.
    [TestMethod]
    [DataRow("Digits KeyAscii", "Public Sub Digits(ByVal key As MSForms.ReturnInteger) | If key.Value < 48 Then key.Value = 0 | End Sub",
        "Public Sub Digits(key As Integer) | If key < 48 Then key = 0 | End Sub", DisplayName = "a filter")]
    [DataRow("Digits limit:=48, key:=KeyAscii", "Public Sub Digits(ByRef key As MSForms.ReturnInteger, ByVal limit As Long) | If key < limit Then key = 0 | End Sub",
        "Public Sub Digits(ByRef key As Integer, ByVal limit As Long) | If key < limit Then key = 0 | End Sub", DisplayName = "by name, and ByRef")]
    [DataRow("If Not IsDigit(KeyAscii) Then KeyAscii = 0", "Public Function IsDigit(ByVal key As MSForms.ReturnInteger) As Boolean | IsDigit = key.Value > 47 | End Function",
        "Public Function IsDigit(key As Integer) As Boolean | IsDigit = key > 47 | End Function", DisplayName = "a function, which gives its result")]
    [DataRow("Digits KeyAscii", "Public Sub Digits(ByVal key As MSForms.ReturnInteger) | Deeper key | End Sub"
        + " | Private Sub Deeper(ByVal key As MSForms.ReturnInteger) | key = 0 | End Sub",
        "Public Sub Digits(key As Integer) | Deeper key | End Sub | Private Sub Deeper(key As Integer) | key = 0 | End Sub", DisplayName = "one that passes it on")]
    public async Task AProcedureThatAHandlerGivesItsKeyTo_TakesTheValue(string call, string code, string ported)
    {
        var form = $"Private Sub TextBox1{KeyPress} | {call} | End Sub";
        // while another UserForm is left, the handler alone calls it.
        foreach (Companioned[] others in new Companioned[][] { [], [("Dialog.frm", UserForm(), default)] })
        {
            IReadOnlyList<Companioned> files = [ExampleView(form), Helpers(code), .. others];

            Assert.AreEqual(ported, await CodeAfterPort("ExampleView", "Helpers.bas", files, UserFormLibraries.Value));
            Assert.AreEqual(form.Replace(KeyPress, RDFormsKeyPress), await CodeAfterPort("ExampleView", "ExampleView.rdform", files, UserFormLibraries.Value));
            Assert.AreEqual(string.Empty, await WarnedFor("ExampleView", files, UserFormLibraries.Value));
        }
    }

    // while another UserForm is left, its handlers may call what nothing is seen to call, and its own procedures: the code may name one in a String.
    [TestMethod]
    [DataRow("Beep", "Helpers.bas", DisplayName = "a procedure that nothing is seen to call")]
    [DataRow("Dialog.Digits KeyAscii", "Dialog.frm", DisplayName = "one of that form's, which the ported form calls")]
    public async Task AProcedureThatAFormThatIsLeftMayCall_KeepsTheObject(string statement, string module)
    {
        const string digits = "Public Sub Digits(ByVal key As MSForms.ReturnInteger) | key.Value = 0 | End Sub";
        const string caller = "Private Sub CommandButton1" + KeyPress + " | CallByName Me, \"Digits\", VbMethod, KeyAscii | End Sub";
        var form = $"Private Sub TextBox1{KeyPress} | {statement} | End Sub";
        IReadOnlyList<Companioned> files = module == "Dialog.frm"
            ? [ExampleView(form), ("Dialog.frm", UserForm([.. caller.Split(" | "), .. digits.Split(" | ")]), default)]
            : [ExampleView(form), ("Dialog.frm", UserForm(), default), Helpers(digits)];

        StringAssert.EndsWith(await CodeAfterPort("ExampleView", module, files, UserFormLibraries.Value), digits);
    }

    // what uses the object itself, or is given anything but a handler's parameter, keeps the object, and the handler that gives it stays with it.
    [TestMethod]
    [DataRow("Public Sub Digits(ByVal key As MSForms.ReturnInteger) | Debug.Print TypeName(key) | End Sub", DisplayName = "it uses the object")]
    [DataRow("Public Sub Digits(ByVal key As MSForms.ReturnInteger) | key.Value = 0 | End Sub | Public Sub Run() | Digits Nothing | End Sub",
        DisplayName = "the code gives it no object")]
    [DataRow("Public Sub Digits(Optional ByVal key As MSForms.ReturnInteger) | key.Value = 0 | End Sub", DisplayName = "it can be left out")]
    public async Task AProcedureThatNeedsTheObject_Stays_WithTheHandlerThatGivesIt(string code)
    {
        const string form = "Private Sub TextBox1" + KeyPress + " | Digits KeyAscii | End Sub";
        IReadOnlyList<Companioned> files = [ExampleView(form), Helpers(code)];

        Assert.AreEqual(code, await CodeAfterPort("ExampleView", "Helpers.bas", files, UserFormLibraries.Value));
        Assert.AreEqual(form, await CodeAfterPort("ExampleView", "ExampleView.rdform", files, UserFormLibraries.Value));
        Assert.AreEqual($"DoesNotCompile HandlerParameters: Private Sub TextBox1{KeyPress}, Fails Renamed: {code.Split(" | ")[0]}",
            await WarnedFor("ExampleView", files, UserFormLibraries.Value));
    }

    // a member of an interface and what implements it are of one header, and so are an event and its handlers: all move, or none does.
    [TestMethod]
    [DataRow("key.Value = 0", "key = 0")]
    [DataRow("Debug.Print TypeName(key)", null, DisplayName = "one that uses the object")]
    public async Task AnInterfacesMember_AndAnEvent_MoveWithWhatImplementsAndHandlesThem(string statement, string? written)
    {
        const string taken = "(ByVal key As MSForms.ReturnInteger)";
        const string view = "Private filter As IFilter | Private Sub TextBox1" + KeyPress + " | filter.Check KeyAscii | End Sub";
        const string reader = "Implements IFilter | Public Event Pressed" + taken + " | Private Sub IFilter_Check" + taken + " | RaiseEvent Pressed(key) | End Sub";
        IReadOnlyList<Companioned> files = [ExampleView(view), ClassModule("IFilter", $"Public Sub Check{taken} | End Sub"),
            ClassModule("Silent", $"Implements IFilter | Private Sub IFilter_Check{taken} | key = 0 | End Sub"), ClassModule("Reader", reader),
            ClassModule("Listener", $"Private WithEvents source As Reader | Private Sub source_Pressed{taken} | {statement} | End Sub")];
        string Ported(string code) => written is null ? code : code.Replace(taken, "(key As Integer)").Replace(KeyPress, RDFormsKeyPress).Replace(statement, written);

        Assert.AreEqual(Ported(view), await CodeAfterPort("ExampleView", "ExampleView.rdform", files, UserFormLibraries.Value));
        foreach (var (file, source, _) in files.Skip(1))
        {
            Assert.AreEqual(Ported(string.Join(" | ", source.Split("\r\n").Skip(6).SkipLast(1))), await CodeAfterPort("ExampleView", file, files, UserFormLibraries.Value));
        }

        Assert.AreEqual(written is not null, (await WarnedFor("ExampleView", files, UserFormLibraries.Value)).Length == 0);
    }

    // a class module that holds a control may serve a form that is not ported too: its handlers stay, each with what the ported form's control needs.
    [TestMethod]
    public async Task AClassModulesVariableWithEvents_KeepsItsHandlers_WithAWarning()
    {
        const string code = "Public WithEvents Box As VB.TextBox | Private Sub Box_MouseMove" + VB6MouseParameters + " | Debug.Print X | End Sub"
            + " | Private Sub Box_Change() | Beep | End Sub | Private Sub Box_DblClick() | Beep | End Sub | Private Sub Box_LostFocus() | Beep | End Sub";
        var source = Lines(
            ["VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", "Attribute VB_Name = \"Watcher\"", "Option Explicit", .. code.Split(" | ")]);
        (string, string)[] files = [("Board.frm", Board()), ("Other.frm", Other()), ("Watcher.cls", source)];

        Assert.AreEqual("Fails ClassNotPorted: Public WithEvents Box As VB.TextBox, "
            + "OfAPortedFormOnly AnotherResult HandlerCoordinates: Private Sub Box_MouseMove" + VB6MouseParameters + ", "
            + "OfAPortedFormOnly NeverRuns HandlerNotMoved: Private Sub Box_Change(), "
            + "OfAPortedFormOnly NeverRuns HandlerParameters: Private Sub Box_DblClick()", await WarnedFor("Board", files));
        Assert.AreEqual(source, (await Ported("Board", WithoutCompanions(files))).Files.File.ReadAllText(Path.Combine(Folder, "Watcher.cls")));
    }

    // the class may be given a control of a worksheet alone: the condition comes first, before what the handler does.
    [TestMethod]
    [DataRow("en-US", "Only for a control of a ported form. For any other, such as one on a worksheet or on a form that is not ported, nothing changes. "
        + "Never runs: RDForms calls Box_Changed for this event. Write that handler, and call this one from it.")]
    [DataRow("fr-CA", "Seulement pour un contrôle d'un formulaire porté. Pour tout autre, comme celui d'une feuille de calcul ou d'un formulaire qui n'est pas "
        + "porté, rien ne change. Ne s'exécute jamais : RDForms appelle Box_Changed pour cet événement. Écrivez ce gestionnaire, et appelez celui-ci à partir "
        + "de lui.")]
    public void AClassModulesHandler_IsWarnedOf_ForAControlOfAPortedFormOnly(string culture, string said)
    {
        var watcher = Lines("VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", "Attribute VB_Name = \"Watcher\"", "Option Explicit",
            "Public WithEvents Box As VB.TextBox", "Private Sub Box_Change()", "    Beep", "End Sub");
        var shown = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);

            var warning = Port("Board", ("Board.frm", Board()), ("Other.frm", Other()), ("Watcher.cls", watcher)).Findings
                .Single(finding => finding.Code == "portForm.handlerNotMoved");

            Assert.AreEqual(said, warning.Message);
        }
        finally
        {
            CultureInfo.CurrentUICulture = shown;
        }
    }

    // the drag of a control, by the place in it where the mouse was pressed.
    [TestMethod]
    public async Task AVB6Drag_IsInTwips()
    {
        var form = WithoutCompanions([("Board.frm", Board("Private startX As Single",
            "Private Sub cmdOK_MouseDown" + VB6MouseParameters, "startX = X", "End Sub",
            "Private Sub cmdOK_MouseMove" + VB6MouseParameters, "If Button = 1 Then cmdOK.Left = cmdOK.Left + X - startX", "End Sub"))]);

        Assert.AreEqual("Private startX As Single | Private Sub cmdOK_MouseDown" + VB6MouseParameters + " | startX = X * 15 | End Sub"
            + " | Private Sub cmdOK_MouseMove" + VB6MouseParameters
            + " | If Button = 1 Then cmdOK.Left = (CSng(cmdOK.Left * 15) + (X * 15) - startX) / 15 | End Sub",
            await CodeAfterPort("Board", "Board.rdform", form));
        Assert.AreEqual(string.Empty, await WarnedFor("Board", form));
    }

    // the handler of a VB6 control compiles as it is and gets pixels: what it does with X or Y that the port cannot convert has a warning, with the factor.
    [TestMethod]
    [DataRow("X = 0", "HandlerCoordinates", DisplayName = "X assigned")]
    [DataRow("Check X | End Sub | Private Sub Check(edge As Single) | edge = 0", "HandlerCoordinates", DisplayName = "X given to a procedure that assigns it")]
    [DataRow("Debug.Print X | End Sub | Public Sub Run() | Text1_MouseDown 1, 0, 90, 90", "HandlerCoordinatesCalled",
        DisplayName = "the code calls the handler")]
    [DataRow("Debug.Print X | End Sub | Private Sub Form_MouseDown" + VB6MouseParameters + " | Text1_MouseDown Button, Shift, X, Y", "HandlerCoordinatesCalled",
        DisplayName = "the form's handler gives it its own X")]
    public async Task AVB6ControlsMouseHandler_WhoseXIsNotOnlyRead_StaysAsItIs_WithAWarning(string statements, string reason)
    {
        const string header = "Private Sub Text1_MouseDown" + VB6MouseParameters;
        var code = $"{header} | {statements} | End Sub";
        var form = WithoutCompanions([("Board.frm", Board(code.Split(" | ")))]);

        Assert.AreEqual($"AnotherResult {reason}: {header}", await WarnedFor("Board", form));
        Assert.AreEqual(code, await CodeAfterPort("Board", "Board.rdform", form));
        var message = (await Ported("Board", form)).Port.Findings.Single(finding => EffectOf(finding) is not null).Message;
        StringAssert.EndsWith(message, FormPorter.Format(reason, "twips", "15", "15"));
    }

    // RDForms gives the variable to the handlers that run after, and code that calls the handler gives points: the handler is the reader's to write.
    [TestMethod]
    [DataRow("If X < 0 Then X = 0", DisplayName = "X assigned")]
    [DataRow("Check X | End Sub | Private Sub Check(edge As Single) | edge = 0", DisplayName = "X given to a procedure that assigns it")]
    [DataRow("Check X, Y | End Sub | Private Sub Check(a As Single, b As Single) | Debug.Print a | b = 0",
        DisplayName = "Y given to a procedure that assigns it")]
    [DataRow("Check X | End Sub | Private Sub Check(a As Single) | Deeper a | End Sub | Private Sub Deeper(b As Single) | b = 0",
        DisplayName = "X given to a procedure that passes it on to one that assigns it")]
    [DataRow("Check X | End Sub | Private Sub Check(edge As Long) | Debug.Print edge", DisplayName = "X given to a ByRef Long, which does not compile")]
    [DataRow("Dim o As Object | Set o = TextBox1 | o.Place X", DisplayName = "X given to a parameter that is not known")]
    [DataRow("Debug.Print X | End Sub | Public Sub Run() | TextBox1_MouseDown 1, 0, 6, 6", DisplayName = "the code calls the handler")]
    public async Task AUserFormsMouseHandler_WhoseXIsNotOnlyRead_StaysAsItIs_WithAWarning(string statements)
    {
        const string header = "Private Sub TextBox1_MouseDown" + MouseParameters;
        var code = $"{header} | {statements} | End Sub";

        Assert.AreEqual($"DoesNotCompile HandlerParameters: {header}", await WarnedFor("ExampleView", [ExampleView(code)]));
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
        "DoesNotCompile HandlerParameters: Private Sub TextBox1_KeyPress(ByVal KeyAscii As MSForms.ReturnInteger)", DisplayName = "KeyAscii given ByRef")]
    [DataRow("Private Sub TextBox1_DblClick(ByVal Cancel As MSForms.ReturnBoolean) | If Cancel Is Nothing Then Beep | End Sub",
        "DoesNotCompile HandlerParameters: Private Sub TextBox1_DblClick(ByVal Cancel As MSForms.ReturnBoolean)", DisplayName = "Cancel compared as an object")]
    [DataRow("Private Sub TextBox1_DblClick(ByVal Cancel As MSForms.ReturnBoolean) | Beep | End Sub | Public Sub Run() | TextBox1_DblClick Nothing | End Sub",
        "DoesNotCompile HandlerParameters: Private Sub TextBox1_DblClick(ByVal Cancel As MSForms.ReturnBoolean)", DisplayName = "the code calls the handler with no object")]
    [DataRow("Private Sub TextBox1_KeyPress(ByVal KeyAscii As MSForms.ReturnInteger) | With KeyAscii | .Value = 0 | End With | End Sub"
        + " | Private Sub ComboBox1_KeyPress(ByVal KeyAscii As MSForms.ReturnInteger) | TextBox1_KeyPress KeyAscii | End Sub",
        "DoesNotCompile HandlerParameters: Private Sub TextBox1_KeyPress(ByVal KeyAscii As MSForms.ReturnInteger), "
        + "DoesNotCompile HandlerParameters: Private Sub ComboBox1_KeyPress(ByVal KeyAscii As MSForms.ReturnInteger)",
        DisplayName = "a handler that gives KeyAscii to one that stays")]
    [DataRow("Private Sub TextBox1_BeforeDragOver(ByVal Cancel As MSForms.ReturnBoolean, ByVal Data As MSForms.DataObject, ByVal X As Single, ByVal Y As Single, "
        + "ByVal DragState As MSForms.fmDragState, ByVal Effect As MSForms.ReturnEffect, ByVal Shift As Integer) | Debug.Print 1 | End Sub",
        "DoesNotCompile HandlerNoEvent: Private Sub TextBox1_BeforeDragOver(ByVal Cancel As MSForms.ReturnBoolean, ByVal Data As MSForms.DataObject, "
        + "ByVal X As Single, ByVal Y As Single, ByVal DragState As MSForms.fmDragState, ByVal Effect As MSForms.ReturnEffect, ByVal Shift As Integer)",
        DisplayName = "an event RDForms declares and never raises")]
    public async Task AUserFormsHandlerThePortCannotMove_StaysAsItIs_WithAWarning(string code, string warned)
    {
        Assert.AreEqual(warned, await WarnedFor("ExampleView", [ExampleView(code)]));
        Assert.AreEqual(code, await CodeAfterPort("ExampleView", "ExampleView.rdform", [ExampleView(code)]));
    }

    // the ported form is refused for a mouse handler with code, as the warning says, and compiles once the handler has the header the warning gives.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ThePortedForm_CompilesWithTheHeaderTheWarningGives_AndNotWithTheOneItHad()
    {
        const string header = "Private Sub TextBox1_MouseDown" + MouseParameters;
        var (port, files) = await Ported("ExampleView", [ExampleView($"{header} |     X = 0 | End Sub")]);
        var message = port.Findings.Single(finding => EffectOf(finding) == FormCodeEffect.DoesNotCompile).Message;
        var given = message[message.IndexOf("Private Sub ", StringComparison.Ordinal)..(message.IndexOf(')') + 1)];

        CollectionAssert.Contains(await ErrorsOfThePorted(files), VBCompileErrorId.InvalidEventHandler);
        Assert.IsEmpty(await ErrorsOfThePorted(files, code => code.Replace(header, given)));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("Private Sub UserForm_QueryClose(Cancel As Integer, CloseMode As Integer)", DisplayName = "the form's QueryClose")]
    [DataRow("Private Sub UserForm_DblClick(ByVal Cancel As MSForms.ReturnBoolean)", DisplayName = "the form's double click")]
    [DataRow("Private Sub TextBox1_KeyDown(ByVal KeyCode As MSForms.ReturnInteger, ByVal Shift As Integer)", DisplayName = "a control's key")]
    [DataRow("Private Sub TextBox1_MouseMove" + MouseParameters, DisplayName = "a control's mouse")]
    public async Task ThePortedForm_CompilesWithTheHeaderThePortWrites(string header)
    {
        var (_, files) = await Ported("ExampleView", [ExampleView($"{header} |     Debug.Print 1 | End Sub")]);

        Assert.IsEmpty(await ErrorsOfThePorted(files));
    }

    // the errors of the declarations of the ExampleView the port leaves, or of what its code is changed to.
    private static async Task<VBCompileErrorId[]> ErrorsOfThePorted(MockFileSystem files, Func<string, string>? changed = null)
    {
        var code = files.File.ReadAllText(Path.Combine(Folder, "ExampleView.rdform"));
        var designer = RDCore.Forms.Xaml.FormXamlDocumentReader.DescriptorOf(files.File.ReadAllText(Path.Combine(Folder, "ExampleView.xaml")));
        var payload = await ModuleWorkspace.SemanticsAsync([], "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\n", language: SupportedLanguages.VB6,
            libraries: new([], ShippedLibrariesTests.Platform), forms: [("ExampleView", changed?.Invoke(code) ?? code, designer)]);
        return [.. payload.Modules.SelectMany(module => module.DeclarationErrors).Select(error => error.Id)];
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
            SuppressionsOfAList1(multiSelect ? RDCore.Forms.Model.SelectionMode.Multiple : RDCore.Forms.Model.SelectionMode.Single));
    }

    // a procedure that handled nothing, named like an event the control has in RDForms alone, starts to run: it is a warning's, and its types are RDForms'.
    [TestMethod]
    [DataRow("Private Sub List1_SelectionChanged()", "AnotherResult HandlerOfANewEvent: Private Sub List1_SelectionChanged()")]
    [DataRow("Private Sub Text1_Validated()", "AnotherResult HandlerOfANewEvent: Private Sub Text1_Validated()")]
    [DataRow("Private Sub Text1_Validate(Cancel As Boolean)", "", DisplayName = "an event VB6's TextBox has")]
    [DataRow("Private Sub Text1_Refill()", "", DisplayName = "no event")]
    [DataRow("Private Sub Text1_BeforeDragOver()", "", DisplayName = "an event RDForms declares and never raises")]
    [DataRow("Private Sub Nobody_Validated()", "", DisplayName = "no control")]
    public async Task AProcedureNamedLikeAnEventTheControlGains_HasAWarning(string header, string warned)
        => Assert.AreEqual(warned, await WarnedFor("Board", ("Board.frm", Board(header, "End Sub"))));

    // MSForms' TextBox declares no Click, and RDForms' raises one.
    [TestMethod]
    [DataRow("Private Sub TextBox1_Validated()")]
    [DataRow("Private Sub TextBox1_Click()")]
    public async Task AUserFormsProcedureNamedLikeAnEventTheControlGains_HasAWarning(string header)
        => Assert.AreEqual($"AnotherResult HandlerOfANewEvent: {header}", await WarnedFor("ExampleView", [ExampleView($"{header} | End Sub")]));

    // MSForms declares these events, and RDForms' class raises none the port maps them to: the handler stays under its name, where the event would else port to
    // another.
    [TestMethod]
    [DataRow("ComboBox", "DropButtonClick")]
    [DataRow("TabStrip", "Click")]
    [DataRow("MultiPage", "Click")]
    [DataRow("MultiPage", "Layout")]
    [DataRow("MultiPage", "AddControl")]
    [DataRow("ComboBox", "MouseDown")]
    [DataRow("ScrollBar", "Error")]
    [DataRow("Frame", "Layout")]
    [DataRow("Frame", "AfterUpdate")]
    [DataRow("Image", "Enter")]
    public void AUserFormsHandlerOfAnEventRDFormsNeverRaises_StaysAsItIs_WithAWarning(string control, string raised)
    {
        var designer = new FormDescriptor("Dialog", FormDesignerKind.MSForms, new FormControlClass("MSForms", "UserForm"), new Dictionary<string, string>(),
            [new FormControlDescriptor("Thing1", new FormControlClass("MSForms", control), null, null, [])]);
        var source = UserForm($"Private Sub Thing1_{raised}()", "End Sub");
        var (composition, modules) = Compose([("Dialog.frm", source, ReadOnlyMemory<byte>.Empty)], _ => designer);

        var use = Assert.ContainsSingle(FormPortCode.UsesOf(RDCore.Forms.Porting.FormsPortMap.MSForms, ModuleOf("Dialog"), designer, source, FormScale.Twips,
            modules, composition));

        Assert.IsEmpty(use.Edits);
        Assert.AreEqual((FormCodeEffect.NeverRuns, "HandlerNoEvent"), (use.Warning!.Effect, use.Warning.Reason));
    }

    // the old handler takes objects and points, so RDForms' cannot call it: the warning has the header to write, as the one of a UserForm's own Scroll has.
    [TestMethod]
    public void AFramesScroll_StaysAsItIs_WithTheHeaderToWrite()
    {
        var designer = new FormDescriptor("Dialog", FormDesignerKind.MSForms, new FormControlClass("MSForms", "UserForm"), new Dictionary<string, string>(),
            [new FormControlDescriptor("Frame1", new FormControlClass("MSForms", "Frame"), null, null, [])]);
        var source = UserForm("Private Sub Frame1_Scroll(ByVal ActionX As MSForms.fmScrollAction, ByVal ActionY As MSForms.fmScrollAction, ByVal RequestDx As Single, "
            + "ByVal RequestDy As Single, ByVal ActualDx As MSForms.ReturnSingle, ByVal ActualDy As MSForms.ReturnSingle)", "Debug.Print RequestDy", "End Sub");
        var (composition, modules) = Compose([("Dialog.frm", source, ReadOnlyMemory<byte>.Empty)], _ => designer);

        var use = Assert.ContainsSingle(FormPortCode.UsesOf(RDCore.Forms.Porting.FormsPortMap.MSForms, ModuleOf("Dialog"), designer, source, FormScale.Twips,
            modules, composition));

        Assert.IsEmpty(use.Edits);
        Assert.AreEqual((FormCodeEffect.NeverRuns, "HandlerParameters"), (use.Warning!.Effect, use.Warning.Reason));
        StringAssert.Contains(use.Warning.Text, "Private Sub Frame1_ViewScroll(ActionX As RDForms.fmScrollAction, ActionY As RDForms.fmScrollAction, "
            + "RequestDx As Single, RequestDy As Single, ActualDx As Single, ActualDy As Single)");
    }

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
        "Public Sub Paste()", "End Sub", "Public Sub Scroll(ByVal x As Long, ByVal y As Long)", "End Sub"));

    // the form's members are found before the project's: a name of the project that the ported form has a member of is written after its module's.
    [TestMethod]
    [DataRow("Paste", "Module1.Paste")]
    [DataRow("Call Paste", "Call Module1.Paste")]
    [DataRow("Scroll n, 2", "Module1.Scroll n, 2")]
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

    // a form that is ported already may be in pixels: a variable that holds the controls of this form alone is in this form's scale, whether or not another
    // form is left to port.
    [TestMethod]
    [DataRow("Set t = Text1", false, "")]
    [DataRow("Set t = Text1", true, "")]
    [DataRow("Set t = ctl", false, "Scale")]
    [DataRow("Set t = ctl", true, "Scale")]
    public void AVariableOfThisFormsControls_IsInItsScale_WhateverThatOfAPortedForm(string given, bool isAnotherLeft, string warned)
    {
        var board = Board(Procedure($"Dim t As VB.TextBox | {given} | t.Left = 150"));
        var grid = new FormDescriptor("Grid", FormDesignerKind.RDForms, new FormControlClass("RDForms", "Form"), new Dictionary<string, string>(), []);
        IReadOnlyList<(string, string)> files = [("Board.frm", board), ("Grid.rdform", Lines("Attribute VB_Name = \"Grid\"")),
            .. isAnotherLeft ? new[] { ("Left.frm", Board().Replace("Board", "Left")) } : []];
        var (composition, modules) = Compose(WithoutCompanions(files), file => file == "Grid.rdform" ? grid : null);

        var use = FormPortCode.UsesOf(RDCore.Forms.Porting.FormsPortMap.VB6, ModuleOf("Board"), FormDesigner.Read(board)!, board, FormScale.Twips, modules, composition)
            .Single(use => use.Written == "Left" && use.Document.AbsolutePath.EndsWith("Board.frm", StringComparison.Ordinal));

        Assert.AreEqual(warned, use.Warning?.Reason ?? string.Empty);
        Assert.AreEqual(warned.Length == 0, use.Edits.Count > 0);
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
