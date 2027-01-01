using Avalonia.Headless;
using Avalonia.Input;
using RDCore.External.Automation;
using RDCore.External.Forms.RDForms;
using RDCore.Forms.Model;
using RDCore.SDK.Workspace.Forms;
using System.Globalization;
using FormDefinition = RDCore.External.Forms.FormDefinition;

namespace RDCore.Tests.External;

/// <summary>
/// The layout of an RDForms form of format 2026.1, through the RDForms host's automation server as a program reaches it: margins, anchors, docks, the cells of a
/// grid, the controls of a panel, and the buttons that Enter and Escape click.
/// </summary>
[TestClass]
[TestCategory("External host")]
public sealed class RDFormsLayoutTests
{
    private const int VisualBasicError = unchecked((int)0x800A0000);
    private const int TypeMismatch = unchecked((int)0x80020005);

    // cmdOK is 20 pixels from the right and bottom sides of a form 480 by 320.
    private const string Controls =
        """
          <CommandButton Name="cmdOK" Width="96" Height="32" Anchor="Right, Bottom" Margin="0, 0, 20, 20" />
          <StackPanel Name="StackPanel1" Left="0" Top="0" Width="200" Height="100"><CommandButton Name="cmdA" /><CommandButton Name="cmdB" /></StackPanel>
          <TextBox Name="Text1" Left="220" Top="0" />
          <MultiPage Name="MultiPage1" Left="0" Top="100" Width="200" Height="100"><Page Name="Page1" /><Page Name="Page2" /></MultiPage>
        """;

    private static void On(string attributes, string controls, Action<RDFormsFormHost, object> test)
    {
        var host = new RDFormsFormHost(new RDFormsAutomationServer(RDFormsPlatform.Headless, ProgramCoercion.Of));
        var form = host.Create(new FormDefinition("Form1", ReadOnlyMemory<byte>.Empty)
        {
            Kind = FormDesignerKind.RDForms,
            Caption = "Form1",
            DesignerText = $"<Form {attributes} Name=\"Form1\" Width=\"480\" Height=\"320\">\n{controls}\n</Form>\n",
        });
        try
        {
            test(host, form);
        }
        finally
        {
            host.Destroy(form);
        }
    }

    private static void On(Action<RDFormsFormHost, object> test) => On("xmlns=\"https://rubberduckvba.ca/schemas/2026.1/rdforms\"", Controls, test);

    private static object? Invoke(RDFormsFormHost host, object target, string member, AutomationInvocation invocation, params object?[] arguments)
        => host.Server.Invoke(target, member, invocation, arguments, new bool[arguments.Length], CultureInfo.InvariantCulture);

    private static object? Get(RDFormsFormHost host, object target, string member, params object?[] arguments)
        => Invoke(host, target, member, AutomationInvocation.Get, arguments);

    private static object? Call(RDFormsFormHost host, object target, string member, params object?[] arguments)
        => Invoke(host, target, member, AutomationInvocation.Method, arguments);

    private static void Let(RDFormsFormHost host, object target, string member, object? value) => Invoke(host, target, member, AutomationInvocation.Let, value);

    private static void AssertRefused(int number, Action call, string message)
        => Assert.AreEqual(VisualBasicError | number, Assert.ThrowsExactly<AutomationException>(call).HResult, message);

    // ---- margins ----

    [TestMethod]
    public void AMarginThatTheProgramKeeps_ReadsAndMovesTheControl_AsItIsThen() => On((host, form) =>
    {
        var button = Get(host, form, "cmdOK")!;
        var margin = Get(host, button, "Margin")!;

        Let(host, margin, "Right", 30);
        Assert.AreEqual(480d - 96 - 30, Get(host, button, "Left"));

        Let(host, button, "Left", 100);
        Assert.AreEqual(480d - 96 - 100, Get(host, margin, "Right"), "the distance the control has now");
        Assert.AreSame(margin, Get(host, button, "Margin"));
        Assert.AreNotSame(margin, Get(host, Get(host, form, "MultiPage1")!, "Margin"));
    });

    [TestMethod]
    public void AWholeMargin_IsOneNumberOrATextOfFour_AndReadsAsItsText() => On((host, form) =>
    {
        var button = Get(host, form, "cmdOK")!;
        var margin = Get(host, button, "Margin")!;

        Let(host, button, "Margin", "0, 0, 12, 20");
        Assert.AreEqual(480d - 96 - 12, Get(host, button, "Left"));
        Let(host, button, "Margin", (short)8);
        Assert.AreEqual(480d - 96 - 8, Get(host, button, "Left"));
        Assert.AreEqual(Get(host, margin, "Text"), Get(host, margin, "[DISPID=0]"));

        var panel = Get(host, form, "StackPanel1")!;
        Let(host, panel, "Padding", "1, 2, 3, 4");
        Assert.AreEqual(new ControlMargin(1, 2, 3, 4), RDFormsAutomationServer.HandleOf(panel).Component.Get(Properties.Padding));
        Assert.AreEqual(3d, Get(host, Get(host, panel, "Padding")!, "Right"));

        foreach (var text in new[] { "wide", "1, 2", "" })
        {
            AssertRefused(380, () => Let(host, button, "Margin", text), text);
        }

        Assert.AreEqual(TypeMismatch, Assert.ThrowsExactly<AutomationException>(() => Let(host, margin, "Left", "wide")).HResult);
    });

    // ---- anchors ----

    [TestMethod]
    public void AnAnchor_IsASumOfItsConstants_AndNoOtherNumber() => On((host, form) =>
    {
        var button = Get(host, form, "cmdOK")!;
        foreach (var sum in new[] { 0, 1, 4 + 8, 1 + 2 + 4, 15 })
        {
            Let(host, button, "Anchor", sum);
            Assert.AreEqual(sum, Get(host, button, "Anchor"));
        }

        AssertRefused(380, () => Let(host, button, "Anchor", 16), "no side has this number");
        AssertRefused(380, () => Let(host, button, "Anchor", -1), "nor this one");
        AssertRefused(380, () => Let(host, button, "Dock", 5), "a dock is one of its constants");
        Assert.AreEqual(15, Get(host, button, "Anchor"), "a refused number changes nothing");
    });

    // ---- the controls of a container ----

    [TestMethod]
    public void TheControlsOfAPanel_AreAddedAndRemovedThere() => On((host, form) =>
    {
        var panel = Get(host, form, "StackPanel1")!;
        var controls = Get(host, panel, "Controls")!;

        var added = Call(host, controls, "Add", "RDForms.Label", "lblNew")!;
        var shown = Call(host, controls, "Add", "RDForms.Label", System.Reflection.Missing.Value, true)!;

        Assert.AreSame(panel, Get(host, added, "Container"));
        Assert.AreEqual(false, Get(host, added, "Visible"), "added hidden, as by the form's own Controls.Add");
        Assert.AreEqual(true, Get(host, shown, "Visible"));
        Assert.AreEqual(4, Get(host, controls, "Count"));
        Assert.AreSame(added, Get(host, controls, "Item", 2));
        Assert.AreSame(added, Get(host, panel, "Controls", "LBLNEW"), "late bound, in one call");

        var enumerator = Get(host, controls, "_NewEnum")!;
        _ = Call(host, controls, "Remove", "lblNew");
        var enumerated = 0;
        while (host.Server.MoveNext(enumerator, out _))
        {
            enumerated++;
        }

        Assert.AreEqual(4, enumerated, "the controls there were when the enumeration started");
        _ = Call(host, controls, "Remove", 2);
        Assert.AreEqual(2, Get(host, controls, "Count"));
        AssertRefused(720, () => Call(host, controls, "Add", "RDForms.Menu", "mnu"), "a menu is no control of a panel");
        AssertRefused(727, () => Call(host, controls, "Add", "RDForms.Label", "cmdOK"), "a name of the form's");
        AssertRefused(729, () => Call(host, controls, "Remove", "cmdA"), "a control of the form's file");
        AssertRefused(730, () => Get(host, controls, "Item", "cmdOK"), "a control that is elsewhere on the form");
    });

    // ---- what the layout decides ----

    [TestMethod]
    public void WhatThePanelDecides_IsRefusedToTheProgram() => On((host, form) =>
    {
        var button = Get(host, form, "cmdA")!;
        AssertRefused(387, () => Let(host, button, "Left", 5), "the panel places its controls");
        Let(host, button, "Width", 50);
        Assert.AreEqual(50d, Get(host, button, "Width"), "a horizontal size is the control's own");

        var docked = Get(host, form, "cmdOK")!;
        Let(host, docked, "Dock", 1);
        AssertRefused(387, () => Let(host, docked, "Width", 50), "a control docked at the top is as wide as the form");
    });

    [TestMethod]
    public void AFormOfTheFormerFormat_TakesNoPanel()
        => On("xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\"", string.Empty, (host, form)
            => AssertRefused(720, () => Call(host, Get(host, form, "Controls")!, "Add", "RDForms.StackPanel", "pnl"), "a panel needs format 2026.1"));

    // ---- Enter and Escape ----

    private sealed class Sink(Action<string> heard) : IAutomationEventSink
    {
        public void OnEvent(AutomationEvent raised) => heard(raised.Name);
    }

    // the keyboard's focus is the UI thread's, which every RDForms window of the process shares: another test's form shown before the key would take it. The test
    // runs alone.
    [TestMethod]
    [DoNotParallelize]
    public void EnterAndEscape_ClickTheButtonsThatTheProgramNames_AndFollowTheirNewNames() => On((host, form) =>
    {
        var added = Call(host, Get(host, Get(host, form, "StackPanel1")!, "Controls")!, "Add", "RDForms.CommandButton", "cmdAdded", true)!;
        var clicked = new System.Collections.Concurrent.ConcurrentQueue<string>();
        foreach (var (button, named) in new[] { (Get(host, form, "cmdA")!, "cmdA"), (Get(host, form, "cmdB")!, "cmdB"), (added, "added") })
        {
            host.Server.Advise(button, new Sink(name =>
            {
                if (name == "Click")
                {
                    clicked.Enqueue(named);
                }
            }));
        }

        Let(host, form, "DefaultButtonName", "cmdAdded");
        Let(host, form, "CancelButtonName", "cmdB");
        Let(host, added, "Name", "cmdRenamed");
        AssertRefused(380, () => Let(host, form, "DefaultButtonName", "nobody"), "no button has the name");
        AssertRefused(380, () => Let(host, form, "CancelButtonName", "MultiPage1"), "no button");
        Assert.AreEqual("cmdRenamed cmdB", $"{Get(host, form, "DefaultButtonName")} {Get(host, form, "CancelButtonName")}", "a refused name changes nothing");

        host.Show(form, modal: false);
        // the focus is on a control that is not a button: a button that has it is the one that Enter clicks.
        _ = Call(host, Get(host, form, "Text1")!, "SetFocus");
        var window = ((RDFormsObject)form).Form.Window;
        RDFormsUI.Run(host.Server.Program, () =>
        {
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        });
        host.DoEvents();

        Assert.AreEqual("added cmdB", string.Join(" ", clicked));
    });
}
