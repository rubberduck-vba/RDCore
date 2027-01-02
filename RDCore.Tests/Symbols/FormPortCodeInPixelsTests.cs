using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Symbols;
using static RDCore.Tests.Symbols.FormPortCodeTests;

namespace RDCore.Tests.Symbols;

/// <summary>
/// The code of a form ported in a project whose <c>VB.Screen</c> is in pixels (RD-VBAL §6.5), as an RD-VBA project's is: what is made of the lengths of the
/// form and of the screen alone stands as it is written, and every other length is converted, as in a project in twips.
/// </summary>
[TestClass]
public sealed class FormPortCodeInPixelsTests
{
    private static readonly FormPortUnit Pixels = new(ProjectScreenUnit.Pixels);
    private static readonly FormPortUnit NewlyPixels = new(ProjectScreenUnit.Pixels, IsNew: true);

    private static (string, string) Helpers(params string[] code) => ("Helpers.bas", string.Join("\r\n", ["Attribute VB_Name = \"Helpers\"", "Option Explicit", .. code, ""]));

    private static async Task AssertInBoardAsync(string statements, string written)
    {
        (string, string)[] files = [("Board.frm", Board(Procedure(statements)))];

        Assert.AreEqual(written, await Rewritten("Board", "Board.rdform", files, null, Pixels));
        Assert.AreEqual(string.Empty, await WarnedFor("Board", WithoutCompanions(files), null, Pixels));
    }

    [TestMethod]
    [DataRow("Me.Left = (Screen.Width - Me.Width) / 2")]
    [DataRow("Me.Move (Screen.Width - Me.Width) / 2, (Screen.Height - Me.Height) / 2")]
    [DataRow("Move Screen.Width / 4, Screen.Height / 4")]
    [DataRow("Me.Left = Screen.Width")]
    [DataRow("Me.Left = (VB.Screen.Width - Me.Width) / 2")]
    [DataRow("With Screen | Me.Left = (.Width - Me.Width) / 2 | End With")]
    [DataRow("cmdOK.Left = Me.Width - cmdOK.Width")]
    [DataRow("cmdOK.Width = Text1.Width * 3")]
    [DataRow("cmdOK.Width = Text1.Width / 3")]
    [DataRow("cmdOK.Width = -Text1.Width + Cell(0).Width")]
    [DataRow("If Me.Width > Screen.Width Then n = 1")]
    [DataRow("If Me.Width <= Screen.Width / 2 Then n = 1")]
    [DataRow("n = Me.Width / Screen.TwipsPerPixelX")]
    [DataRow("n = Screen.Width / Screen.TwipsPerPixelX")]
    [DataRow("n = Screen.Width \\ Screen.TwipsPerPixelX")]
    [DataRow("n = (Screen.Width - Me.Width) / Screen.TwipsPerPixelX + 1")]
    [DataRow("n = Me.Width / Me.Height * 100", DisplayName = "the ratio of two lengths is no length")]
    [DataRow("If Me.Left < 0 Then n = 1")]
    [DataRow("Me.Width = 300 * Screen.TwipsPerPixelX")]
    [DataRow("Me.Width = n * Screen.TwipsPerPixelX")]
    [DataRow("Screen.MousePointer = 11")]
    [DataRow("cmdOK.Left = 0")]
    public async Task AnExpressionOfLengthsAlone_StandsAsItIsWritten(string statements)
    {
        // a With's object is written with its library, and its members stand.
        await AssertInBoardAsync(statements, statements.Replace("With Screen", "With VB.Screen"));
    }

    // a whole number beside a length is a length in twips, which is written in pixels.
    [TestMethod]
    [DataRow("cmdOK.Left = Me.Width - cmdOK.Width - 120", "cmdOK.Left = Me.Width - cmdOK.Width - 8")]
    [DataRow("cmdOK.Left = Text1.Left + Text1.Width + 120", "cmdOK.Left = Text1.Left + Text1.Width + 8")]
    [DataRow("cmdOK.Left = Text1.Left + Text1.Width + 60", "cmdOK.Left = Text1.Left + Text1.Width + 4")]
    [DataRow("cmdOK.Left = 120 + Text1.Left", "cmdOK.Left = 8 + Text1.Left")]
    [DataRow("Me.Left = (Screen.Width - Me.Width - 300) / 2", "Me.Left = (Screen.Width - Me.Width - 20) / 2")]
    [DataRow("If Me.Width > 3000 Then n = 1", "If Me.Width > 200 Then n = 1")]
    [DataRow("If Screen.Width < 12000 Then n = 1", "If Screen.Width < 800 Then n = 1")]
    [DataRow("cmdOK.Left = 120", "cmdOK.Left = 8")]
    [DataRow("cmdOK.Width = Text1.Width * 2 + 30", "cmdOK.Width = Text1.Width * 2 + 2", DisplayName = "the number that multiplies is no length")]
    public async Task ANumberBesideALength_IsWrittenInPixels(string statements, string written) => await AssertInBoardAsync(statements, written);

    // a variable, a call, a number with no short form in pixels: it holds twips, so each length beside it is given in twips.
    [TestMethod]
    [DataRow("n = Screen.Width", "n = CSng(Screen.Width * 15)")]
    [DataRow("n = VB.Screen.Height", "n = CSng(VB.Screen.Height * 15)")]
    [DataRow("With Screen | n = .Width | End With", "With VB.Screen | n = CSng(.Width * 15) | End With")]
    [DataRow("n = Screen.TwipsPerPixelX", "n = CSng(Screen.TwipsPerPixelX * 15)")]
    [DataRow("n = cmdOK.Width", "n = CSng(cmdOK.Width * 15)")]
    [DataRow("cmdOK.Left = n", "cmdOK.Left = n / 15")]
    [DataRow("Me.Left = (Screen.Width - n) / 2", "Me.Left = (CSng(Screen.Width * 15) - n) / 30")]
    [DataRow("If Me.Width > n Then Beep", "If CSng(Me.Width * 15) > n Then Beep")]
    [DataRow("n = Me.Width \\ Screen.TwipsPerPixelX", "n = CSng(Me.Width * 15) \\ CSng(Screen.TwipsPerPixelX * 15)")]
    [DataRow("cmdOK.Left = Me.ScaleWidth - cmdOK.Width - 120", "cmdOK.Left = (Me.ScaleWidth - CSng(cmdOK.Width * 15) - 120) / 15",
        DisplayName = "the inside of a form, which stays in its scale")]
    [DataRow("n = Me.Width * Me.Height", "n = CSng(Me.Width * 15) * CSng(Me.Height * 15)", DisplayName = "an area")]
    [DataRow("n = Abs(Screen.Width - Me.Width)", "n = Abs(CSng(Screen.Width * 15) - CSng(Me.Width * 15))")]
    [DataRow("If Me.Width > 100 Then Beep", "If CSng(Me.Width * 15) > 100 Then Beep", DisplayName = "a number that is not a multiple of 3")]
    public async Task ALengthBesideWhatHoldsTwips_IsConverted(string statements, string written) => await AssertInBoardAsync(statements, written);

    // X is in pixels in an RDForms control's handler, as the control's Left is.
    [TestMethod]
    public async Task ThePointerOfAControl_IsALengthToo()
    {
        const string header = "Private Sub cmdOK_MouseMove(Button As Integer, Shift As Integer, X As Single, Y As Single)";
        (string, string)[] files = [("Board.frm", Board("Private startX As Single", "Public Sub Run()", "End Sub", header, "    startX = X",
            "    cmdOK.Left = cmdOK.Left + X", "    cmdOK.Left = cmdOK.Left + X - startX", "End Sub"))];

        var (_, ported) = await Ported("Board", WithoutCompanions(files), null, Pixels);

        var code = ported.File.ReadAllText(ported.AllFiles.Single(file => file.EndsWith(".rdform", StringComparison.Ordinal)));
        StringAssert.Contains(code, string.Join("\r\n", "    startX = X * 15", "    cmdOK.Left = cmdOK.Left + X",
            "    cmdOK.Left = (CSng(cmdOK.Left * 15) + (X * 15) - startX) / 15", "End Sub"));
    }

    // a UserForm's code is in points, which the project's unit has no part in.
    [TestMethod]
    public async Task AUserForm_IsPortedAsInTwips()
    {
        const string header = "Private Sub UserForm_MouseMove(ByVal Button As Integer, ByVal Shift As Integer, ByVal X As Single, ByVal Y As Single)";
        var files = WithoutCompanions([("Dialog.frm", UserForm(header, "    If X > 150 Then Me.Left = X", "End Sub"))]);
        async Task<string> CodeIn(ProjectScreenUnit unit)
        {
            var (_, ported) = await Ported("Dialog", files, null, new(unit));
            return ported.File.ReadAllText(ported.AllFiles.Single(file => file.EndsWith(".rdform", StringComparison.Ordinal)));
        }

        var code = await CodeIn(ProjectScreenUnit.Pixels);

        StringAssert.Contains(code, " * 0.75!) > 150 Then");
        Assert.AreEqual(await CodeIn(ProjectScreenUnit.Twips), code);
    }

    // the objects themselves are VB's still: what the code gives one to is written for VB.Screen.
    [TestMethod]
    [DataRow("Dim seen As Screen | Set seen = Screen | n = seen.Width", "Dim seen As VB.Screen | Set seen = VB.Screen | n = CSng(seen.Width * 15)")]
    public async Task TheScreenItself_StaysVBs(string statements, string written) => await AssertInBoardAsync(statements, written);

    // the other modules read the screen in twips until the port that changes the project's unit; in a project in pixels already they read pixels.
    [TestMethod]
    [DataRow(true, "n = Screen.Width", "n = CSng(Screen.Width * 15)")]
    [DataRow(true, "Board.Left = (Screen.Width - Board.Width) / 2", "Board.Left = (Screen.Width - Board.Width) / 2")]
    [DataRow(false, "n = Screen.Width", "n = Screen.Width")]
    [DataRow(false, "n = Board.Width", "n = CSng(Board.Width * 15)")]
    public async Task AnotherModule_IsConvertedWhereThePortChangesTheUnit(bool isNew, string statements, string written)
    {
        (string, string)[] files = [("Board.frm", Board()), Helpers(Procedure(statements))];

        Assert.AreEqual(written, await Rewritten("Board", "Helpers.bas", files, null, isNew ? NewlyPixels : Pixels));
    }

    // another VB6 form is not ported yet: its own port converts its code, which would be converted twice. Until then, each of its statements that reads the
    // screen in twips has one warning, in the port that changes the unit.
    [TestMethod]
    [DataRow("n = Screen.Width", true)]
    [DataRow("n = Screen.TwipsPerPixelX", true)]
    [DataRow("Me.Left = (Screen.Width - Me.Width) / 2", true)]
    [DataRow("Me.Move (Screen.Width - Me.Width) / 2, (Screen.Height - Me.Height) / 2", true)]
    [DataRow("With Screen | Me.Left = .Width | End With", true)]
    [DataRow("If Screen.Width < 12000 Then Beep", true)]
    [DataRow("n = Screen.Width / 15", true)]
    [DataRow("n = Me.Width / Screen.TwipsPerPixelX", true)]
    [DataRow("n = Screen.Width / Screen.TwipsPerPixelX", false, DisplayName = "a number of pixels in either unit")]
    [DataRow("n = Screen.Width \\ Screen.TwipsPerPixelX", false, DisplayName = "the same, in whole pixels")]
    [DataRow("n = (Screen.Width - Screen.Height * 2) \\ Screen.TwipsPerPixelX", false)]
    [DataRow("n = Screen.Width / 7 \\ Screen.TwipsPerPixelX", true, DisplayName = "rounded to a whole number before it is divided")]
    [DataRow("n = Screen.Width \\ 15", true)]
    [DataRow("n = Me.Width \\ Screen.TwipsPerPixelX", true)]
    [DataRow("If Screen.Width > Screen.Height Then Beep", false)]
    [DataRow("Screen.MousePointer = 11", false)]
    public async Task AVB6FormThatIsNotPorted_KeepsItsCode_WithAWarningWhereItReadsTheScreenInTwips(string statements, bool isWarned)
    {
        (string, string)[] files = [("Board.frm", Board()), ("Other.frm", Board(Procedure(statements)).Replace("Board", "Other"))];

        Assert.AreEqual(statements, await Rewritten("Board", "Other.frm", files, null, NewlyPixels));
        Assert.AreEqual(isWarned ? 1 : 0, CountOf("ScreenOfAFormNotPorted", await WarnedFor("Board", WithoutCompanions(files), null, NewlyPixels)));
        Assert.AreEqual(string.Empty, await WarnedFor("Board", WithoutCompanions(files), null, Pixels), "the unit is the one it had");
    }

    // what the warning says to write makes the line what it was: 15 twips a pixel, whatever the unit. Each length of the screen in the line is named.
    [TestMethod]
    [DataRow("n = Me.Width / Screen.Width * 100", "Screen.Width", "n = Me.Width / (Screen.Width / Screen.TwipsPerPixelX * 15) * 100")]
    [DataRow("n = (Screen.Width - Me.Width) / Screen.TwipsPerPixelX", "Screen.Width Screen.TwipsPerPixelX",
        "n = ((Screen.Width / Screen.TwipsPerPixelX * 15) - Me.Width) / 15")]
    [DataRow("Me.Move (Screen.Width - Me.Width) / 2, (Screen.Height - Me.Height) / 2", "Screen.Width Screen.Height",
        "Me.Move ((Screen.Width / Screen.TwipsPerPixelX * 15) - Me.Width) / 2, ((Screen.Height / Screen.TwipsPerPixelX * 15) - Me.Height) / 2")]
    [DataRow("n = Me.Width / Screen.TwipsPerPixelX", "Screen.TwipsPerPixelX", "n = Me.Width / 15")]
    public async Task WhatTheWarningOfAFormThatIsNotPortedSaysToWrite_IsInTwipsInEitherUnit(string statement, string lengths, string advised)
    {
        (string, string)[] FilesWith(string written) => [("Board.frm", Board()), ("Other.frm", Board(Procedure(written)).Replace("Board", "Other"))];
        static string Advised(string length) => length.Contains("Twips") ? "15" : $"({length} / Screen.TwipsPerPixelX * 15)";

        var (port, _) = await Ported("Board", WithoutCompanions(FilesWith(statement)), null, NewlyPixels);

        var read = lengths.Split(' ');
        StringAssert.Contains(port.Findings.Single().Message,
            FormPorter.Format("ScreenOfAFormNotPorted", read[0], string.Join(", ", read.Select(length => FormPorter.Format("InPlaceOf", Advised(length), length)))));
        // the divisor of what is written for another length is none of the line's own.
        var rewritten = read.Aggregate(statement, (line, length) => line.Replace(length, $"<{length}>"));
        Assert.AreEqual(advised, read.Aggregate(rewritten, (line, length) => line.Replace($"<{length}>", Advised(length))));
        Assert.AreEqual(string.Empty, await WarnedFor("Board", WithoutCompanions(FilesWith(advised)), null, NewlyPixels));
    }

    // the line the documentation has for a unit changed by hand is in twips in either unit: the port that changes it leaves it.
    [TestMethod]
    [DataRow("n = VB.Screen.Width / VB.Screen.TwipsPerPixelX * 15")]
    public async Task TwipsOfEitherUnit_Stand(string statements)
    {
        (string, string)[] files = [("Board.frm", Board()), Helpers(Procedure(statements))];

        Assert.AreEqual(statements, await Rewritten("Board", "Helpers.bas", files, null, NewlyPixels));
        Assert.AreEqual(string.Empty, await WarnedFor("Board", WithoutCompanions(files), null, NewlyPixels));
    }

    private static (string, string) Other => ("Other.frm", Board().Replace("Board", "Other"));

    private static int CountOf(string reason, string warned) => warned.Split($"AnotherResult {reason}:").Length - 1;

    // f may be any form: the line is right as it is written once each of them is ported, and no other text is right for the one that is and the one that is not.
    [TestMethod]
    [DataRow("f.Left = (Screen.Width - f.Width) / 2")]
    [DataRow("f.Left = (VB.Screen.Width - f.Width) / 2")]
    [DataRow("f.Move (Screen.Width - f.Width) / 2, (Screen.Height - f.Height) / 2")]
    [DataRow("f.Move 0, Screen.Height - f.Height")]
    [DataRow("f.Move Top:=Screen.Height - f.Height, Left:=0")]
    [DataRow("With f | .Left = (Screen.Width - .Width) / 2 | End With")]
    [DataRow("With Screen | f.Left = (.Width - f.Width) / 2 | End With")]
    [DataRow("If f.Width > Screen.Width Then Beep")]
    [DataRow("n = Screen.Width / f.Width")]
    public async Task TheScreenBesideAFormTheCodeDoesNotName_StandsAsItIsWritten_WithOneWarningUntilEveryFormIsPorted(string statements)
    {
        foreach (var unit in new[] { NewlyPixels, Pixels })
        {
            (string, string)[] all = [("Board.frm", Board()), Helpers(Procedure($"Dim f As Form | {statements}"))];
            (string, string)[] some = [.. all, Other];

            // the port of the last form makes f a form of RDForms, and its lengths are in pixels then: the line stands in that port too.
            Assert.AreEqual($"Dim f As RDForms.Form | {statements}", await Rewritten("Board", "Helpers.bas", all, null, unit));
            Assert.AreEqual($"Dim f As Form | {statements}", await Rewritten("Board", "Helpers.bas", some, null, unit));

            var ofAll = await WarnedFor("Board", WithoutCompanions(all), null, unit);
            var ofSome = await WarnedFor("Board", WithoutCompanions(some), null, unit);
            Assert.AreEqual(0, CountOf("MixedWithTheScreen", ofAll), ofAll);
            Assert.AreEqual(1, CountOf("MixedWithTheScreen", ofSome), ofSome);
            Assert.DoesNotContain("Length", ofAll + ofSome, "the lengths of f have no warning of their own");
        }
    }

    // what else is in the line holds twips: it is converted, and so is each length of f where f is known to be ported, or else it has its warning.
    [TestMethod]
    [DataRow(true, "f.Left = (Screen.Width - n) / 2", "f.Left = (CSng(Screen.Width * 15) - n) / 2", 1, "f.Left = (CSng(Screen.Width * 15) - n) / 30")]
    [DataRow(true, "f.Left = Screen.Width - f.Width - 120", "f.Left = CSng(Screen.Width * 15) - f.Width - 120", 2,
        "f.Left = Screen.Width - f.Width - 8")]
    [DataRow(true, "f.Move (Screen.Width - f.Width) / 2, 300", "f.Move (CSng(Screen.Width * 15) - f.Width) / 2, 300", 2,
        "f.Move (Screen.Width - f.Width) / 2, 20")]
    [DataRow(false, "f.Left = (Screen.Width * 15 - f.Width) / 2", "f.Left = (Screen.Width * 15 - f.Width) / 2", 2,
        "f.Left = (Screen.Width * 15 - CSng(f.Width * 15)) / 30", DisplayName = "converted by hand")]
    [DataRow(true, "ctl.Left = (Screen.Width - ctl.Width) / 2", "ctl.Left = (CSng(Screen.Width * 15) - ctl.Width) / 2", 2,
        "ctl.Left = (CSng(Screen.Width * 15) - ctl.Width) / 2", DisplayName = "of any object")]
    public async Task TheScreenBesideTwips_IsConverted_WithAWarningForEachLengthOfAFormTheCodeDoesNotName(
        bool isNew, string statements, string written, int warnings, string writtenLast)
    {
        (string, string)[] all = [("Board.frm", Board()), Helpers(Procedure($"Dim f As Form | {statements}"))];
        (string, string)[] files = [.. all, Other];
        var unit = isNew ? NewlyPixels : Pixels;

        Assert.AreEqual($"Dim f As Form | {written}", await Rewritten("Board", "Helpers.bas", files, null, unit));
        var warned = await WarnedFor("Board", WithoutCompanions(files), null, unit);
        Assert.AreEqual(warnings, CountOf("LengthGiven", warned) + CountOf("LengthRead", warned), warned);
        Assert.AreEqual(0, CountOf("MixedWithTheScreen", warned), warned);
        Assert.AreEqual($"Dim f As RDForms.Form | {writtenLast}", await Rewritten("Board", "Helpers.bas", all, null, unit));
    }

    private static RDCoreProject Project(bool isVB6, ProjectScreenUnit? unit, bool hasAnRDFormsForm = false) => new()
    {
        SourceProject = isVB6 ? "Boats.vbp" : null,
        ScreenUnit = unit,
        Modules = [new RDCoreModule { RelativeUri = hasAnRDFormsForm ? "Board.rdform" : "Board.frm" }],
    };

    [TestMethod]
    [DataRow(false, null, false, ProjectScreenUnit.Pixels, false)]
    [DataRow(false, ProjectScreenUnit.Twips, false, ProjectScreenUnit.Pixels, false)]
    [DataRow(true, null, false, ProjectScreenUnit.Twips, false)]
    [DataRow(true, ProjectScreenUnit.Pixels, false, ProjectScreenUnit.Pixels, true)]
    [DataRow(true, ProjectScreenUnit.Pixels, true, ProjectScreenUnit.Pixels, false)]
    public void TheUnitOfAPort_IsTheProjectsOnceItHasTheForm(bool isVB6, ProjectScreenUnit? said, bool hasAnRDFormsForm, ProjectScreenUnit unit, bool isNew)
        => Assert.AreEqual(new FormPortUnit(unit, isNew), FormPortUnit.Of(Project(isVB6, said, hasAnRDFormsForm), SupportedLanguages.RDVBA));

    // refused where the project has no choice, or has made it.
    [TestMethod]
    [DataRow(true, null, false, ProjectScreenUnit.Pixels, true)]
    [DataRow(true, ProjectScreenUnit.Pixels, false, ProjectScreenUnit.Twips, true)]
    [DataRow(true, null, true, ProjectScreenUnit.Pixels, false)]
    [DataRow(true, ProjectScreenUnit.Pixels, true, ProjectScreenUnit.Twips, false)]
    [DataRow(true, null, true, ProjectScreenUnit.Twips, true)]
    [DataRow(false, null, false, ProjectScreenUnit.Twips, false)]
    [DataRow(false, null, false, ProjectScreenUnit.Pixels, true)]
    public void TheUnitAskedFor_IsTheProjects_WhereItHasTheChoice(
        bool isVB6, ProjectScreenUnit? said, bool hasAnRDFormsForm, ProjectScreenUnit asked, bool isTaken)
    {
        var chosen = FormPortUnit.Choose(Project(isVB6, said, hasAnRDFormsForm), SupportedLanguages.RDVBA, asked);

        ProjectScreenUnit? unit = chosen is null ? null : FormPortUnit.Of(chosen, SupportedLanguages.RDVBA).Unit;
        ProjectScreenUnit? expected = isTaken ? asked : null;
        Assert.AreEqual(expected, unit);
    }
}
