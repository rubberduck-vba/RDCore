using RDCore.Forms.Model;
using RDCore.Forms.Porting;
using RDCore.Forms.Xaml;
using RDCore.SDK.Client;
using RDCore.SDK.Workspace.Forms;
using RDCore.Symbols;
using static RDCore.Tests.Symbols.FormPortCodeTests;
using Companioned = (string File, string Source, System.ReadOnlyMemory<byte> Companion);
using P = RDCore.Forms.Model.Properties;

namespace RDCore.Tests.Symbols;

/// <summary>
/// What an RDForms form says another way than the form it is ported from: which button Enter and Esc click, which controls are docked, what a control has from its
/// container, and which control is on top. The code that says it is written again where it shows which control it means, and has a warning elsewhere; the form's
/// document allows for what the code does.
/// </summary>
[TestClass]
public sealed class FormPortNewNamesTests
{
    private static string Lines(params string[] lines) => string.Join("\r\n", lines) + "\r\n";

    // a control of a VB6 form, in twips.
    private static string Control(string type, string name, string more = "", string held = "")
        => $"Begin VB.{type} {name} | Height = 300 | Width = 600 | {more} | {held} | End";

    private static Companioned Form(string name, string controls, string code)
        => ($"{name}.frm", Lines(["VERSION 5.00", $"Begin VB.Form {name} ", "   ClientHeight    =   3000", "   ClientWidth     =   6000",
            .. controls.Split(" | ").Where(line => line.Trim().Length > 0).Select(line => "   " + line), "End", $"Attribute VB_Name = \"{name}\"", "Attribute VB_PredeclaredId = True",
            "Option Explicit", .. code.Split(" | ")]), default);

    private static readonly string Buttons = string.Join(" | ", Control("CommandButton", "cmdOK", "Default = -1  'True"), Control("CommandButton", "cmdCancel"),
        Control("CommandButton", "cmd", "Index = 0"), Control("CommandButton", "cmd", "Index = 1"), Control("TextBox", "Text1"));

    private const string Header = "Public Sub Run(ByVal o As Object, ByVal i As Integer, ByVal v As Variant)";

    private static Companioned Order(string statements, string more = "") => Form("Order", Buttons, $"{Header} | {statements} | End Sub{more}");

    private static async Task AssertInTheForm(string statements, string written, string warned = "", string more = "")
    {
        Assert.AreEqual($"{Header} | {written} | End Sub{more}", await CodeAfterPort("Order", "Order.rdform", [Order(statements, more)]));
        Assert.AreEqual(warned, await WarnedFor("Order", [Order(statements, more)]));
    }

    // every way the form's code names a button that the designer declares.
    [TestMethod]
    [DataRow("cmdOK.Default = True", "Me.DefaultButtonName = \"cmdOK\"")]
    [DataRow("cmdOK.Cancel = True", "Me.CancelButtonName = \"cmdOK\"")]
    [DataRow("CMDOK.default = -1", "Me.DefaultButtonName = \"cmdOK\"", DisplayName = "the name as the designer writes it, and True as a number")]
    [DataRow("Me.cmdOK.Default = True", "Me.DefaultButtonName = \"cmdOK\"")]
    [DataRow("Order.cmdOK.Default = True", "Order.DefaultButtonName = \"cmdOK\"", DisplayName = "the default instance, which may be another form")]
    [DataRow("Me!cmdOK.Default = True", "Me.DefaultButtonName = \"cmdOK\"")]
    [DataRow("Controls(\"cmdOK\").Default = True", "Me.DefaultButtonName = \"cmdOK\"")]
    [DataRow("With cmdOK | .Default = True | End With", "With cmdOK | Me.DefaultButtonName = \"cmdOK\" | End With")]
    [DataRow("With Me | .cmdOK.Default = True | End With", "With Me | .DefaultButtonName = \"cmdOK\" | End With")]
    [DataRow("With Order | With .cmdOK | .Default = True | End With | End With", "With Order | With .cmdOK | Order.DefaultButtonName = \"cmdOK\" | End With | End With")]
    [DataRow("cmd(1).Default = True", "Me.DefaultButtonName = \"cmd(1)\"")]
    [DataRow("cmd(i).Default = True", "Me.DefaultButtonName = \"cmd(\" & i & \")\"")]
    [DataRow("cmd(v).Default = True", "Me.DefaultButtonName = \"cmd(\" & CInt(v) & \")\"", DisplayName = "an index that may be a fraction")]
    public Task AButtonTheCodeNames_IsTheFormsButton(string statements, string written) => AssertInTheForm(statements, written);

    // False takes the button's own name away, and no other's. What the code computes is converted once, as the property did, and a Null is still an error.
    [TestMethod]
    [DataRow("cmdOK.Default = False", "Me.DefaultButtonName = IIf(Me.DefaultButtonName = \"cmdOK\", \"\", Me.DefaultButtonName)")]
    [DataRow("If i Then cmdOK.Default = 0", "If i Then Me.DefaultButtonName = IIf(Me.DefaultButtonName = \"cmdOK\", \"\", Me.DefaultButtonName)")]
    [DataRow("cmdOK.Default = i > 1", "Me.DefaultButtonName = IIf(i > 1, \"cmdOK\", IIf(Me.DefaultButtonName = \"cmdOK\", \"\", Me.DefaultButtonName))")]
    [DataRow("cmdOK.Default = v", "Me.DefaultButtonName = IIf(CBool(v), \"cmdOK\", IIf(Me.DefaultButtonName = \"cmdOK\", \"\", Me.DefaultButtonName))")]
    [DataRow("cmdOK.Default = cmdCancel.Default",
        "Me.DefaultButtonName = IIf((Me.DefaultButtonName = \"cmdCancel\"), \"cmdOK\", IIf(Me.DefaultButtonName = \"cmdOK\", \"\", Me.DefaultButtonName))")]
    [DataRow("Dim IIf As Long | cmdOK.Default = False",
        "Dim IIf As Long | Me.DefaultButtonName = VBA.IIf(Me.DefaultButtonName = \"cmdOK\", \"\", Me.DefaultButtonName)", DisplayName = "a variable named IIf")]
    public Task AValueThatIsNotTrue_LeavesTheFormsOtherButton(string statements, string written) => AssertInTheForm(statements, written);

    [TestMethod]
    [DataRow("If cmdOK.Default Then Beep", "If Me.DefaultButtonName = \"cmdOK\" Then Beep")]
    [DataRow("If i = 1 Then | ElseIf Me.cmdOK.Default Then | End If", "If i = 1 Then | ElseIf Me.DefaultButtonName = \"cmdOK\" Then | End If")]
    [DataRow("If Not cmdOK.Default Then Beep", "If Not (Me.DefaultButtonName = \"cmdOK\") Then Beep")]
    [DataRow("Debug.Print Me.cmdOK.Cancel", "Debug.Print (Me.CancelButtonName = \"cmdOK\")")]
    [DataRow("With cmd(1) | v = .Default | End With", "With cmd(1) | v = (Me.DefaultButtonName = \"cmd(1)\") | End With")]
    public Task ARead_ComparesTheFormsButton(string statements, string written) => AssertInTheForm(statements, written);

    // a variable that is only ever given buttons of the form the code runs in has the name of the one it holds.
    [TestMethod]
    [DataRow("Dim b As VB.CommandButton | Set b = cmdOK | b.Default = True", "Dim b As RDForms.CommandButton | Set b = cmdOK | Me.DefaultButtonName = b.Name")]
    [DataRow("Dim b As Object | Set b = Me.cmdOK | With b | .Default = True | End With", "Dim b As Object | Set b = Me.cmdOK | With b | Me.DefaultButtonName = .Name | End With")]
    [DataRow("Dim b As Object | Set b = Controls.Add(\"VB.CommandButton\", \"made\") | b.Cancel = True",
        "Dim b As Object | Set b = Controls.Add(\"RDForms.CommandButton\", \"made\") | Me.CancelButtonName = b.Name",
        "AnotherResult OrderOfVisualBasic: Set b = Controls.Add(\"RDForms.CommandButton\", \"made\")", DisplayName = "a button the code adds")]
    public Task AVariableOfTheFormsButtons_GivesItsName(string statements, string written, string warned = "") => AssertInTheForm(statements, written, warned);

    [TestMethod]
    public async Task AParameterThatEachCallGivesAButton_GivesItsName()
    {
        const string called = " | Private Sub Choose1(ByVal b As Object) | b.Default = True | End Sub";

        StringAssert.EndsWith(await CodeAfterPort("Order", "Order.rdform", [Order("Choose1 cmdOK | Choose1 cmdCancel", called)]),
            called.Replace("b.Default = True", "Me.DefaultButtonName = b.Name"));
        Assert.AreEqual("AnotherResult ButtonOfTheForm: b.Default = True", await WarnedFor("Order", [Order("Choose1 cmdOK | Choose1 cmd(1)", called)]));
    }

    // which button it is, or of which form, is not shown: an element's Name does not say its index, and Order may be another instance.
    [TestMethod]
    [DataRow("Dim b As Object | Set b = cmd(1) | b.Default = True", "AnotherResult ButtonOfTheForm: b.Default = True", DisplayName = "an element of an array")]
    [DataRow("Dim b As Object | Set b = Order.cmdOK | b.Default = True", "AnotherResult ButtonOfTheForm: b.Default = True", DisplayName = "another instance's")]
    [DataRow("o.Default = True", "AnotherResult ButtonOfTheForm: o.Default = True", DisplayName = "an Object that others give")]
    [DataRow("Controls(i).Default = True", "AnotherResult ButtonOfTheForm: Controls(i).Default = True")]
    [DataRow("cmd(i + 1).Default = True", "AnotherResult ButtonOfTheForm: cmd(i + 1).Default = True", DisplayName = "an index that the code computes")]
    [DataRow("With cmd(i) | .Default = True | End With", "AnotherResult ButtonOfTheForm: .Default = True", DisplayName = "an index that may change in the block")]
    [DataRow("CallByName cmdOK, \"Default\", VbLet, True", "AnotherResult ButtonOfTheForm: CallByName cmdOK, \"Default\", VbLet, True")]
    [DataRow("Dim f As Order | With f.cmdOK | Set f = New Order | .Default = True | End With", "AnotherResult ButtonOfTheForm: .Default = True",
        DisplayName = "a variable that is given another form in the block")]
    public Task AButtonThatTheCodeDoesNotShow_Stays_WithAWarning(string statements, string warned) => AssertInTheForm(statements, statements, warned);

    // the names stand where they are not a button's.
    [TestMethod]
    [DataRow("Text1.Visible = o Is Nothing | o.Cancel", DisplayName = "a method of an object")]
    [DataRow("Dim Cancel As Boolean | Cancel = True", DisplayName = "a variable")]
    [DataRow("Dim t As Ticket | Set t = New Ticket | t.Default = True", DisplayName = "a class of the project")]
    [DataRow("Ticket.Default = True", DisplayName = "the default instance of a class of the project")]
    public async Task ANameThatIsNoButtonsProperty_Stands(string statements)
    {
        Companioned[] files = [Order(statements), ("Ticket.cls", Lines("VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END",
            "Attribute VB_Name = \"Ticket\"", "Attribute VB_PredeclaredId = True", "Option Explicit", "Public Default As Boolean"), default)];

        Assert.AreEqual($"{Header} | {statements} | End Sub", await CodeAfterPort("Order", "Order.rdform", files));
        Assert.AreEqual(string.Empty, await WarnedFor("Order", files));
    }

    [TestMethod]
    [DataRow("Order.cmdOK.Default = True", "Order.DefaultButtonName = \"cmdOK\"", "")]
    [DataRow("f.cmdCancel.Cancel = False", "f.CancelButtonName = IIf(f.CancelButtonName = \"cmdCancel\", \"\", f.CancelButtonName)", "")]
    [DataRow("With f.cmdOK | If .Default Then Beep | End With", "With f.cmdOK | If f.DefaultButtonName = \"cmdOK\" Then Beep | End With", "")]
    [DataRow("Made().cmdOK.Default = True", "Made().DefaultButtonName = \"cmdOK\"", "", DisplayName = "a form that a function gives, asked for once")]
    [DataRow("Made().cmdOK.Default = False", "Made().cmdOK.Default = False", "AnotherResult ButtonOfTheForm: Made().cmdOK.Default = False",
        DisplayName = "a form that a function gives, and that would be asked for twice")]
    [DataRow("Made.cmdOK.Default = True", "Made.DefaultButtonName = \"cmdOK\"", "", DisplayName = "a function with no parentheses, asked once")]
    [DataRow("Made.cmdOK.Default = False", "Made.cmdOK.Default = False", "AnotherResult ButtonOfTheForm: Made.cmdOK.Default = False",
        DisplayName = "a function with no parentheses, which would be asked three times")]
    [DataRow("With Made.cmdCancel | .Default = True | End With", "With Made.cmdCancel | .Default = True | End With", "AnotherResult ButtonOfTheForm: .Default = True",
        DisplayName = "a button of a form that a function gives a block")]
    [DataRow("With Made | With .cmdCancel | .Default = True | End With | End With", "With Made | With .cmdCancel | .Default = True | End With | End With",
        "AnotherResult ButtonOfTheForm: .Default = True", DisplayName = "a form that a function gives a block, from a block in it")]
    [DataRow("With Made | .cmdOK.Default = False | End With",
        "With Made | .DefaultButtonName = IIf(.DefaultButtonName = \"cmdOK\", \"\", .DefaultButtonName) | End With", "", DisplayName = "the form the block keeps")]
    [DataRow("Order.cmdOK.Default = False", "Order.DefaultButtonName = IIf(Order.DefaultButtonName = \"cmdOK\", \"\", Order.DefaultButtonName)", "",
        DisplayName = "the default instance")]
    [DataRow("held.cmdOK.Default = False", "held.DefaultButtonName = IIf(held.DefaultButtonName = \"cmdOK\", \"\", held.DefaultButtonName)", "",
        DisplayName = "a variable of the module")]
    public async Task AButtonOfTheFormInAnotherModule_IsTheFormsButton(string statements, string written, string warned)
    {
        string Helper(string line) => $"Private held As Order | Public Function Made() As Order | Set Made = New Order | End Function | Public Sub Show1(ByVal f As Order) | {line} | End Sub";
        Companioned[] files = [Order("Beep"), Helpers(Helper(statements))];

        Assert.AreEqual(Helper(written), await CodeAfterPort("Order", "Helpers.bas", files));
        Assert.AreEqual(warned, await WarnedFor("Order", files));
    }

    // in its own code, the name of a function is the variable of its result; in that of a Property Set, it calls the Property Get.
    [TestMethod]
    [DataRow("Public Function Made() As Order | {0} | End Function", "Made.DefaultButtonName = IIf(Made.DefaultButtonName = \"cmdOK\", \"\", Made.DefaultButtonName)", "")]
    [DataRow("Public Property Get Made() As Order | End Property | Public Property Set Made(ByVal f As Order) | {0} | End Property", "Made.cmdOK.Default = False",
        "AnotherResult ButtonOfTheForm: Made.cmdOK.Default = False")]
    public async Task TheNameOfAProcedureInItsOwnCode_IsWrittenAgain_WhereItIsItsResult(string code, string written, string warned)
    {
        Companioned[] files = [Order("Beep"), Helpers(string.Format(code, "Made.cmdOK.Default = False"))];

        Assert.AreEqual(string.Format(code, written), await CodeAfterPort("Order", "Helpers.bas", files));
        Assert.AreEqual(warned, await WarnedFor("Order", files));
    }

    // a block keeps the form it was given: what it calls, or a Set of Module.name, may give a module's variable another one. A local and a parameter that the block does
    // not name are written again.
    [TestMethod]
    [DataRow("With f.cmdCancel | NextOne | .Default = True | End With", "With f.cmdCancel | NextOne | .Default = True | End With",
        "AnotherResult ButtonOfTheForm: .Default = True", DisplayName = "a variable of the module, which a procedure of the block may give another form")]
    [DataRow("With f.cmdCancel | Set Helpers.f = New Order | .Default = True | End With",
        "With f.cmdCancel | Set Helpers.f = New Order | .Default = True | End With", "AnotherResult ButtonOfTheForm: .Default = True",
        DisplayName = "a variable of the module, set by its qualified name in the block")]
    [DataRow("Dim g As Order | With g.cmdCancel | NextOne | .Default = True | End With",
        "Dim g As Order | With g.cmdCancel | NextOne | g.DefaultButtonName = \"cmdCancel\" | End With", "", DisplayName = "a local variable")]
    [DataRow("With p.cmdCancel | NextOne | .Default = True | End With", "With p.cmdCancel | NextOne | p.DefaultButtonName = \"cmdCancel\" | End With", "",
        DisplayName = "a parameter")]
    public async Task AVariableOfABlocksButton_IsWrittenAgain_WhereOnlyTheBlockCanChangeIt(string statements, string written, string warned)
    {
        string Helper(string lines) => $"Private f As Order | Private Sub NextOne() | Set f = New Order | End Sub | Public Sub Go(ByVal p As Order) | {lines} | End Sub";
        Companioned[] files = [Order("Beep"), Helpers(Helper(statements))];

        Assert.AreEqual(Helper(written), await CodeAfterPort("Order", "Helpers.bas", files));
        Assert.AreEqual(warned, await WarnedFor("Order", files));
    }

    // another form's button, that the port is not of.
    [TestMethod]
    public async Task AButtonOfAFormThatIsNotPorted_Stays()
    {
        const string code = "Public Sub Run() | cmdOK.Default = True | End Sub";
        Companioned[] files = [Order("Beep"), Form("Other", Buttons, code)];

        Assert.AreEqual(code, await CodeAfterPort("Order", "Other.frm", files));
        Assert.AreEqual(string.Empty, await WarnedFor("Order", files));
    }

    // Microsoft Forms declares Default and Cancel on every control: CommandButton1 is one of the form's buttons.
    [TestMethod]
    [DataRow("OkButton.Default = True", "Me.DefaultButtonName = \"OkButton\"")]
    [DataRow("If OkButton.Cancel Then Beep", "If Me.CancelButtonName = \"OkButton\" Then Beep")]
    public async Task AUserFormsButton_IsTheFormsButton(string statement, string written)
    {
        Companioned[] files = [ExampleView($"Public Sub Run() | {statement} | End Sub")];

        Assert.AreEqual($"Public Sub Run() | {written} | End Sub", await CodeAfterPort("ExampleView", "ExampleView.rdform", files, UserFormLibraries.Value));
        Assert.AreEqual(string.Empty, await WarnedFor("ExampleView", files, UserFormLibraries.Value));
    }

    private static readonly string Boxes = string.Join(" | ", Control("PictureBox", "picTop"), Control("PictureBox", "pics", "Index = 0"),
        Control("Frame", "fra", held: Control("PictureBox", "picIn")), Control("Label", "lbl"), Control("CommandButton", "cmdOK"),
        Control("Label", "lblCell", "Index = 0"), "Begin VB.Timer tmr | Index = 0 | End");

    private static Companioned Docked(string statements, string controls) => Form("Docked", controls, $"{Header} | {statements} | End Sub");

    // Align, with its values, is Dock on a control that is on the form itself.
    [TestMethod]
    [DataRow("picTop.Align = vbAlignTop", "picTop.Dock = vbAlignTop", "")]
    [DataRow("If Me.pics(0).Align = 0 Then Beep", "If Me.pics(0).Dock = 0 Then Beep", "")]
    [DataRow("Debug.Print picIn.Align", "Debug.Print picIn.Dock", "")]
    [DataRow("picIn.Align = 1", "picIn.Align = 1", "", DisplayName = "in a Frame, where it moves nothing")]
    [DataRow("CallByName picIn, \"Align\", VbLet, 1", "CallByName picIn, \"Align\", VbLet, 1", "")]
    [DataRow("CallByName picTop, \"Align\", VbLet, 1", "CallByName picTop, \"Align\", VbLet, 1", "AnotherResult Renamed: CallByName picTop, \"Align\", VbLet, 1")]
    [DataRow("Dim p As VB.PictureBox | Set p = picTop | p.Align = 1", "Dim p As RDForms.PictureBox | Set p = picTop | p.Align = 1", "AnotherResult AlignMayBeInAContainer: p.Align = 1",
        DisplayName = "a variable, in a form with a PictureBox in a Frame")]
    public async Task AnAlignTheCodeSets_IsDock_WhereTheFormHoldsTheControl(string statements, string written, string warned)
    {
        Assert.AreEqual($"{Header} | {written} | End Sub", await CodeAfterPort("Docked", "Docked.rdform", [Docked(statements, Boxes)]));
        Assert.AreEqual(warned, await WarnedFor("Docked", [Docked(statements, Boxes)]));
    }

    [TestMethod]
    public async Task AVariablesAlign_IsDock_WhereTheFormHoldsEachControlThatHasOne()
        => Assert.AreEqual($"{Header} | Dim p As RDForms.PictureBox | Set p = picTop | p.Dock = 1 | End Sub", await CodeAfterPort("Docked", "Docked.rdform",
            [Docked("Dim p As VB.PictureBox | Set p = picTop | p.Align = 1", Control("PictureBox", "picTop"))]));

    // ZOrder reaches a control of another layer: the library never let it over, or under, that one.
    [TestMethod]
    [DataRow("lbl.ZOrder", "AnotherResult OrderOfVisualBasic: lbl.ZOrder")]
    [DataRow("lbl.ZOrder i", "AnotherResult OrderOfVisualBasic: lbl.ZOrder i")]
    [DataRow("lbl.ZOrder vbSendToBack", "", DisplayName = "a Label to the back: it is under all but its like")]
    [DataRow("cmdOK.ZOrder 0", "", DisplayName = "a button to the front")]
    [DataRow("cmdOK.ZOrder 1", "AnotherResult OrderOfVisualBasic: cmdOK.ZOrder 1")]
    [DataRow("cmdOK.ZOrder i", "AnotherResult OrderOfVisualBasic: cmdOK.ZOrder i")]
    [DataRow("picIn.ZOrder 1", "", DisplayName = "alone in its Frame")]
    public async Task AZOrderOfAVisualBasicForm_HasAWarning_WhereItReachesAnotherLayer(string statement, string warned)
        => Assert.AreEqual(warned, await WarnedFor("Docked", [Docked(statement, Boxes)]));

    // a control that code adds is over the others: in Visual Basic a Label or an Image it adds is under the others.
    [TestMethod]
    [DataRow("Load lblCell(1)", "AnotherResult OrderOfVisualBasic: Load lblCell(1)")]
    [DataRow("Load Me.lblCell(i)", "AnotherResult OrderOfVisualBasic: Load Me.lblCell(i)")]
    [DataRow("Load tmr(1)", "", DisplayName = "a Timer, which nobody sees")]
    [DataRow("Load Docked", "", DisplayName = "a form")]
    [DataRow("Set o = Controls.Add(\"VB.Label\", \"made\")", "AnotherResult OrderOfVisualBasic: Set o = Controls.Add(\"RDForms.Label\", \"made\")")]
    [DataRow("Controls.Add v, \"made\"", "AnotherResult OrderOfVisualBasic: Controls.Add v, \"made\"", DisplayName = "a ProgID that the code computes")]
    [DataRow("o.Controls.Add v, \"made\"", "AnotherResult OrderOfVisualBasic: o.Controls.Add v, \"made\"", DisplayName = "an object that may be the form")]
    [DataRow("Controls.Add \"VB.Timer\", \"made\"", "")]
    [DataRow("Dim all As New Collection | all.Add lbl", "", DisplayName = "a collection")]
    public async Task AControlThatCodeAdds_HasAWarning(string statements, string warned)
        => Assert.AreEqual(warned, await WarnedFor("Docked", [Docked(statements, Boxes)]));

    // one warning for the form, at the first control that is shown to be the form's, names each of them once, in the order of the code.
    [TestMethod]
    public async Task WhatChangesTheOrder_HasOneWarning_ThatNamesEachControl()
    {
        Companioned[] files = [Docked("o.ZOrder | lbl.ZOrder | Load lblCell(1) | lblCell(1).ZOrder | Load lblCell(2) | Controls.Add v, \"made\"", Boxes),
            Helpers("Public Sub Show1() | Docked.cmdOK.ZOrder 1 | End Sub")];

        var warning = (await FindingsOf("Docked", files)).Single(finding => finding.Code.StartsWith("portForm.orderOfVisualBasic", StringComparison.Ordinal));

        Assert.AreEqual("portForm.orderOfVisualBasic", warning.Code);
        StringAssert.EndsWith(warning.Message, ": o.ZOrder, lbl.ZOrder, Load lblCell, lblCell.ZOrder, Controls.Add, cmdOK.ZOrder.");
        Assert.AreEqual("AnotherResult OrderOfVisualBasic: lbl.ZOrder", await WarnedFor("Docked", files));
    }

    // where nothing shows whose the objects are, the warning is where the port of no other form judges them again.
    [TestMethod]
    public async Task TheOrderOfUnknownObjects_IsWarnedOf_OutsideOfAnotherForm()
    {
        const string code = "Public Sub Run(ByVal o As Object) | o.ZOrder | End Sub";

        var findings = await FindingsOf("Docked", Docked("Beep", Boxes), Form("Other", Buttons, code), Helpers(code));

        Assert.AreEqual("Helpers.bas", Path.GetFileName(findings.Single(finding => finding.Code == "portForm.orderOfVisualBasic.unknownObject").Location!.Value.Uri.LocalPath));
    }

    // a ListBox is over a Frame, and a Frame over any other control of its container.
    [TestMethod]
    [DataRow("Label1.ZOrder", true)]
    [DataRow("Label1.ZOrder fmZOrderBack", false, DisplayName = "a Label to the back")]
    [DataRow("Frame1.ZOrder 0", true)]
    [DataRow("Frame1.ZOrder 1", true)]
    [DataRow("List1.ZOrder 0", false, DisplayName = "a ListBox to the front")]
    [DataRow("List1.ZOrder 1", true)]
    [DataRow("Label2.ZOrder", false, DisplayName = "in the Frame, with no control of another layer")]
    [DataRow("Me.Controls.Add \"Forms.Label.1\", \"made\"", true, DisplayName = "a Label that the code adds, which the ListBox stays over")]
    [DataRow("Me.Controls.Add \"Forms.ListBox.1\", \"made\"", false, DisplayName = "a ListBox that the code adds")]
    public void AZOrderOfAUserForm_HasAWarning_WhereItReachesAnotherLayer(string statement, bool isWarned)
    {
        static FormControlDescriptor Of(string type, string name, params FormControlDescriptor[] held) => new(name, new FormControlClass("MSForms", type), null, null, held);
        var source = Lines("VERSION 5.00", "Begin {C62A69F0-16DC-11CE-9E98-00AA00574A4F} Stacked ", "   Caption         =   \"Stacked\"", "End",
            "Attribute VB_Name = \"Stacked\"", "Option Explicit", "Public Sub Run()", $"    {statement}", "End Sub");
        var designer = new FormDescriptor("Stacked", FormDesignerKind.MSForms, new FormControlClass("MSForms", "UserForm"), new Dictionary<string, string>(),
            [Of("Label", "Label1"), Of("ListBox", "List1"), Of("Frame", "Frame1", Of("Label", "Label2"), Of("TextBox", "Text2"))]);
        var (composition, modules) = Compose([("Stacked.frm", source, default)], _ => designer, libraries: UserFormLibraries.Value);

        var uses = FormPortCode.UsesOf(FormsPortMap.MSForms, ModuleOf("Stacked"), designer, source, FormScale.Twips, modules, composition);

        Assert.AreEqual(isWarned ? "OrderOfMSForms" : string.Empty, string.Join(", ", uses.Select(use => use.Warning?.Reason).Where(reason => reason?.StartsWith("Order", StringComparison.Ordinal) == true)));
    }

    private static async Task<FormDefinition> DocumentOf(string form, params Companioned[] files)
        => FormXaml.Read(await TextAfterPort(form, $"{form}.xaml", files)).Form!;

    // the code changes the container alone in the old form: each control that would follow it has the value of its own.
    [TestMethod]
    [DataRow("Me.BackColor = vbRed", true)]
    [DataRow("BackColor = vbRed", true)]
    [DataRow("Dim f As Object | Set f = Me | f.BackColor = vbRed", true)]
    [DataRow("CallByName Me, \"BackColor\", VbLet, vbRed", true)]
    [DataRow("v = Me.BackColor", false, DisplayName = "a read")]
    [DataRow("lbl.BackColor = vbRed", false, DisplayName = "another control's own")]
    public async Task AColourTheCodeGivesTheForm_LeavesItsLabelWithItsOwn(string statements, bool isItsOwn)
        => Assert.AreEqual(isItsOwn, (await DocumentOf("Docked", Docked(statements, Boxes))).Find("lbl")!.IsSet(P.BackColor));

    [TestMethod]
    [DataRow("Me.Font.Bold = True", true)]
    [DataRow("Me.FontBold = True", true)]
    [DataRow("With Me.Font | .Size = 12 | End With", true)]
    [DataRow("v = Me.Font.Size", false, DisplayName = "a read of a part")]
    [DataRow("Set lbl.Font = Me.Font", false, DisplayName = "the form's font given to a control")]
    public async Task AFontTheCodeGivesTheForm_LeavesItsLabelWithItsOwn(string statements, bool isItsOwn)
        => Assert.AreEqual(isItsOwn, (await DocumentOf("Docked", Docked(statements, Boxes))).Find("lbl")!.IsSet(P.Font));

    // a box that the file docks nowhere, and that the code docks, is written between those at the top and the bottom and those at the sides.
    [TestMethod]
    [DataRow("picLater.Align = 1", "picTop picLater picSide")]
    [DataRow("picLater.Visible = True", "picLater picTop picSide")]
    public async Task AControlTheCodeAligns_IsWrittenInTheOrderItDocksIn(string statement, string expected)
    {
        var controls = string.Join(" | ", Control("PictureBox", "picTop", "Align = 1"), Control("PictureBox", "picSide", "Align = 3"), Control("PictureBox", "picLater", "Top = 2400 | Left = 3000"));

        Assert.AreEqual(expected, string.Join(" ", (await DocumentOf("Docked", Docked(statement, controls))).Root.Contents.Select(control => control.Name)));
    }

    // no Align docks what a Frame holds: the code that sets one there changes nothing in the document.
    [TestMethod]
    public async Task ABoxInAFrameThatTheCodeAligns_IsWrittenWhereItWas()
    {
        var held = string.Join(" | ", Control("PictureBox", "picSide", "Align = 3"), Control("TextBox", "text"), Control("PictureBox", "picIn"));
        Task<string> Written(string statement) => TextAfterPort("Docked", "Docked.xaml", [Docked(statement, Control("Frame", "fra", held: held))]);

        Assert.AreEqual(await Written("Beep"), await Written("picIn.Align = 1"));
    }

    // the box at the top docks first and is under the one at the side: what is over the one and under the other cannot be.
    [TestMethod]
    [DataRow("picTop text picSide", "portForm.overADockedControl", DisplayName = "under the top one and over the side one")]
    [DataRow("picTop picSide text", "", DisplayName = "under both")]
    [DataRow("text picTop picSide", "", DisplayName = "over both")]
    public async Task AControlBetweenTwoDockedOnes_HasAWarning(string order, string code)
    {
        string Made(string name) => name switch
        {
            "picTop" => Control("PictureBox", name, "Align = 1"),
            "picSide" => Control("PictureBox", name, "Align = 3"),
            _ => Control("TextBox", name, "Top = 150 | Left = 150"),
        };
        var findings = await FindingsOf("Docked", Docked("Beep", string.Join(" | ", order.Split(' ').Select(Made))));

        Assert.AreEqual(code, string.Join(", ", findings.Select(finding => finding.Code)), string.Join(" | ", findings.Select(finding => finding.Message)));
    }
}
