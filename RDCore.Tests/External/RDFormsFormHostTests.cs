using Avalonia.VisualTree;
using RDCore.External.Automation;
using RDCore.External.Forms;
using RDCore.External.Forms.RDForms;
using RDCore.External.Hosting;
using RDCore.External.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Workspace.Forms;
using System.Globalization;
using System.Reflection;

namespace RDCore.Tests.External;

/// <summary>
/// The RDForms form host and its automation server: a Visual Basic 6.0 form read from its designer's text, in a headless RDForms window, its controls reached by
/// name, their properties read and written, their events raised to the sink a program advises; and how an external host routes forms and objects between RDForms
/// and its platform's own servers.
/// </summary>
[TestClass]
[TestCategory("External host")]
public sealed class RDFormsFormHostTests
{
    private const string Designer =
        "VERSION 5.00\r\n" +
        "Begin VB.Form Form1 \r\n" +
        "   Caption         =   \"Designed\"\r\n" +
        "   ClientHeight    =   3195\r\n" +
        "   ClientWidth     =   4680\r\n" +
        "   Begin VB.TextBox Text1 \r\n" +
        "      Height          =   285\r\n" +
        "      Left            =   120\r\n" +
        "      TabIndex        =   0\r\n" +
        "      Text            =   \"Text1\"\r\n" +
        "      Top             =   120\r\n" +
        "      Width           =   1215\r\n" +
        "   End\r\n" +
        "End\r\n" +
        "Attribute VB_Name = \"Form1\"\r\n";

    private sealed class Recorder : IAutomationEventSink
    {
        public List<(string Name, bool IsSynchronous)> Raised { get; } = [];

        public Action<AutomationEvent>? Handler { get; init; }

        public void OnEvent(AutomationEvent raised)
        {
            lock (Raised)
            {
                Raised.Add((raised.Name, raised.IsSynchronous));
            }

            Handler?.Invoke(raised);
        }

        // the events heard, in order, each synchronous (raised while the UI thread made a call) or posted: what a failed assertion names.
        public override string ToString()
        {
            lock (Raised)
            {
                return string.Join(", ", Raised.Select(@event => $"{@event.Name} ({(@event.IsSynchronous ? "synchronous" : "posted")})"));
            }
        }
    }

    private static RDFormsFormHost Host() => new(new RDFormsAutomationServer(RDFormsPlatform.Headless, ProgramCoercion.Of));

    private static FormDefinition VisualBasicForm(string? designer = Designer)
        => new("Form1", ReadOnlyMemory<byte>.Empty) { Kind = FormDesignerKind.VisualBasic6, Caption = "Form1", DesignerText = designer };

    private static object? Get(RDFormsFormHost host, object target, string member)
        => host.Server.Invoke(target, member, AutomationInvocation.Get, [], [], CultureInfo.InvariantCulture);

    private static void Let(RDFormsFormHost host, object target, string member, object? value)
        => host.Server.Invoke(target, member, AutomationInvocation.Let, [value], [false], CultureInfo.InvariantCulture);

    [TestMethod]
    public void AVisualBasicForm_IsReadFromItsDesignerText_AndItsControlsAreReachedByName()
    {
        var host = Host();
        var form = host.Create(VisualBasicForm());
        try
        {
            var text = Get(host, form, "Text1")!;

            Assert.AreEqual("Designed", host.GetCaption(form));
            Assert.AreEqual("Text1", Get(host, text, "Text"));
            Assert.AreEqual("VB.TextBox", host.Server.ClassNameOf(text));
            Assert.AreEqual("VB.Form", host.Server.ClassNameOf(form));
            Assert.IsTrue(host.Server.IsInstanceOf(text, "VB", "TextBox"));
            Assert.AreSame(text, Get(host, form, "Text1"), "a control asked for twice is one object");
        }
        finally
        {
            host.Destroy(form);
        }
    }

    [TestMethod]
    public void AVisualBasicForm_WithNoDesignerText_IsAnEmptyForm_WithTheCaptionItIsGiven()
    {
        var host = Host();
        var form = host.Create(VisualBasicForm(designer: null));
        try
        {
            Assert.AreEqual("Form1", host.GetCaption(form));
            Assert.AreEqual(1, Convert.ToInt32(Get(host, form, "ScaleMode"), CultureInfo.InvariantCulture), "twips");
            var failure = Assert.ThrowsExactly<AutomationException>(() => Get(host, form, "Text1"));
            Assert.AreEqual(unchecked((int)0x80020006), failure.HResult, "DISP_E_UNKNOWNNAME: error 438");
        }
        finally
        {
            host.Destroy(form);
        }
    }

    // a Visual Basic 6.0 form whose texts are in its .frx, in a code page: a long text, a short one, and a list of two items, each where its citation says.
    private static FormDefinition FormWithTextsInItsFrx(string written, int codePage)
    {
        var text = CodePageEncoding.Of(codePage).GetBytes(written);
        byte[] longText = [(byte)text.Length, 0, 0, 0, .. text];
        byte[] shortText = [(byte)text.Length, .. text];
        byte[] list = [2, 0, 0, 0, (byte)text.Length, 0, .. text, 1, 0, (byte)'Z'];
        var designer = string.Join("\r\n",
            "VERSION 5.00",
            "Begin VB.Form Form1 ",
            "   Begin VB.TextBox Text1 ",
            "      MultiLine       =   -1  'True",
            "      Text            =   $\"Form1.frx\":0000",
            $"      ToolTipText     =   \"Form1.frx\":{longText.Length:X4}",
            "   End",
            "   Begin VB.ListBox List1 ",
            $"      List            =   \"Form1.frx\":{longText.Length + shortText.Length:X4}",
            "   End",
            "End",
            string.Empty);
        return new("Form1", (byte[])[.. longText, .. shortText, .. list]) { Kind = FormDesignerKind.VisualBasic6, DesignerText = designer };
    }

    private static void AssertTextsOfTheFrx(string written, FormDefinition definition)
    {
        var host = Host();
        var form = host.Create(definition);
        try
        {
            var text = Get(host, form, "Text1")!;
            var list = Get(host, form, "List1")!;
            object? Item(int index) => host.Server.Invoke(list, "List", AutomationInvocation.Get, [index], [false], CultureInfo.InvariantCulture);

            Assert.AreEqual(written, Get(host, text, "Text"), "a long text");
            Assert.AreEqual(written, Get(host, text, "ToolTipText"), "a short text");
            Assert.AreEqual(written, Item(0), "a list's first item");
            Assert.AreEqual("Z", Item(1), "the item after it");
        }
        finally
        {
            host.Destroy(form);
        }
    }

    [TestMethod]
    [DataRow(1251, "Привет")]
    [DataRow(1250, "Zażółć")]
    [DataRow(932, "日本語ソ")]
    [DataRow(1252, "Café")]
    public void AVisualBasicForm_ReadsTheTextsOfItsFrx_InItsCodePage(int codePage, string written)
        => AssertTextsOfTheFrx(written, FormWithTextsInItsFrx(written, codePage) with { AnsiCodePage = codePage });

    [TestMethod]
    public void AVisualBasicForm_ThatSaysNoCodePage_IsReadInWindows1252()
        => AssertTextsOfTheFrx("Café", FormWithTextsInItsFrx("Café", 1252));

    private const string Document =
        "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"Form1\" Caption=\"Ported\">\n" +
        "  <TextBox Name=\"Text1\" Left=\"8\" Top=\"8\" Width=\"81\" Height=\"19\" Text=\"Text1\" TabIndex=\"0\" />\n" +
        "</Form>\n";

    // a form ported to RDForms: its code is a .rdform module, and its document the .xaml beside it.
    private static FormDefinition PortedForm(string document = Document)
        => new("Form1", ReadOnlyMemory<byte>.Empty) { Kind = FormDesignerKind.RDForms, Caption = "Form1", DesignerText = document };

    [TestMethod]
    public void AnRDFormsForm_IsReadFromItsDocument_AndItsComponentsAreOfRDFormsClasses()
    {
        var host = Host();
        var ported = host.Create(PortedForm());
        var unported = host.Create(VisualBasicForm());
        try
        {
            var text = Get(host, ported, "Text1")!;
            var legacy = Get(host, unported, "Text1")!;

            Assert.AreEqual("Ported", host.GetCaption(ported));
            Assert.AreEqual("Text1", Get(host, text, "Value"));
            Assert.AreEqual("RDForms.TextBox", host.Server.ClassNameOf(text));
            Assert.AreEqual("RDForms.Form", host.Server.ClassNameOf(ported));
            Assert.IsTrue(host.Server.IsInstanceOf(text, "RDForms", "TextBox"));
            Assert.IsFalse(host.Server.IsInstanceOf(text, "RDForms", "Label"));
            Assert.IsNull(host.Server.IsInstanceOf(text, "VB", "TextBox"), "a ported form's control is no VB class's");
            Assert.AreEqual("VB.TextBox", host.Server.ClassNameOf(legacy), "a VB6 form of the same program keeps VB's");
            Assert.IsNull(host.Server.IsInstanceOf(legacy, "RDForms", "TextBox"));

            var controls = Get(host, ported, "Controls")!;
            Assert.AreEqual("RDForms.Controls", host.Server.ClassNameOf(controls));
            Assert.IsTrue(host.Server.IsInstanceOf(controls, "RDForms", "Controls"));
            Assert.IsFalse(host.Server.IsInstanceOf(controls, "RDForms", "TextBox"));
            Assert.IsNull(host.Server.IsInstanceOf(controls, "MSForms", "Controls"));
            Assert.IsNull(host.Server.ClassNameOf(Get(host, unported, "Controls")!), "a VB6 form's is of no library's class");
        }
        finally
        {
            host.Destroy(ported);
            host.Destroy(unported);
        }
    }

    [TestMethod]
    public void AnRDFormsControlsPositionAndSize_AreInPixels_AsItsDocumentHoldsThem()
    {
        var host = Host();
        var form = host.Create(PortedForm());
        try
        {
            var text = Get(host, form, "Text1")!;

            Assert.AreEqual(8d, Get(host, text, "Left"));
            Assert.AreEqual(81d, Get(host, text, "Width"));
            Let(host, text, "Left", 24);
            Assert.AreEqual(24d, Get(host, text, "Left"));
        }
        finally
        {
            host.Destroy(form);
        }
    }

    // the program's regional settings decide, whatever the culture of the call.
    [TestMethod]
    public void AValue_IsReadAndWritten_ByTheRegionalSettingsTheHostWasTold()
    {
        var host = Host();
        host.RegionalSettings = new RDCore.SDK.Runtime.RegionalSettings(",", ".", "$", 2049);
        var form = host.Create(VisualBasicForm());
        try
        {
            var text = Get(host, form, "Text1")!;

            Let(host, text, "Text", 1.5);
            Assert.AreEqual("1,5", Get(host, text, "Text"));
            Let(host, text, "Left", "1,5");
            Assert.AreEqual(1.5f, Get(host, text, "Left"));
        }
        finally
        {
            host.Destroy(form);
        }
    }

    [TestMethod]
    public void AnRDFormsDocumentThatHoldsNoForm_IsNotCreated_AndTheFailureNamesTheForm()
    {
        var failure = Assert.ThrowsExactly<AutomationException>(() => Host().Create(PortedForm("<Form")));

        Assert.AreEqual(unchecked((int)0x80004005), failure.HResult, "E_FAIL");
        StringAssert.StartsWith(failure.Message, "Form1: its document cannot be read.");
    }

    [TestMethod]
    public void AnExternalHost_HostsRDFormsFormsWithRDForms()
    {
        var (_, forms) = RDFormsHosting.Compose(UnavailableAutomationServer.Instance, UnavailableFormHost.Instance, ProgramCoercion.Of, new FormsOptions { Headless = true });

        var form = forms.Create(PortedForm());
        try
        {
            Assert.AreEqual("Ported", forms.GetCaption(form));
        }
        finally
        {
            forms.Destroy(form);
        }
    }

    // the routing server answers what a picture of the form's holds only if it asks RDForms' server: the interface's own answer is none.
    [TestMethod]
    public void AnExternalHostsServer_SaysWhatAPictureOfAFormsFilePictures()
    {
        var file = RDCore.Tests.Runtime.Pictures.TestPictureFiles.Gif(7, 5);
        var (automation, forms) = RDFormsHosting.Compose(UnavailableAutomationServer.Instance, UnavailableFormHost.Instance, ProgramCoercion.Of, new FormsOptions { Headless = true });
        var form = forms.Create(PortedForm(
            "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"Form1\">\n" +
            $"  <Image Name=\"Image1\" Picture=\"{Convert.ToBase64String(file)}\" />\n" +
            "</Form>\n"));
        try
        {
            var image = automation.Invoke(form, "Image1", AutomationInvocation.Get, [], [], CultureInfo.InvariantCulture)!;
            var picture = automation.Invoke(image, "Picture", AutomationInvocation.Get, [], [], CultureInfo.InvariantCulture)!;

            CollectionAssert.AreEqual(file, automation.PictureOf(picture)?.Bytes);
        }
        finally
        {
            forms.Destroy(form);
        }
    }

    [TestMethod]
    public void AVisualBasicControlsPositionAndSize_AreInTwips_AsItsDesignerWritesThem()
    {
        var host = Host();
        var form = host.Create(VisualBasicForm());
        try
        {
            var text = Get(host, form, "Text1")!;

            Assert.AreEqual(120f, Get(host, text, "Left"));
            Assert.AreEqual(120f, Get(host, text, "Top"));
            Assert.AreEqual(1215f, Get(host, text, "Width"));
            Assert.AreEqual(285f, Get(host, text, "Height"));

            Let(host, text, "Left", 360);
            Let(host, text, "Width", 2400);
            Assert.AreEqual(360f, Get(host, text, "Left"));
            Assert.AreEqual(2400f, Get(host, text, "Width"));
        }
        finally
        {
            host.Destroy(form);
        }
    }

    [TestMethod]
    public void AVisualBasicControlsPositionAndSize_AreInItsContainersScale()
    {
        var host = Host();
        var form = host.Create(VisualBasicForm());
        try
        {
            var text = Get(host, form, "Text1")!;
            Let(host, form, "ScaleMode", 3);

            // ScaleMode 3 is pixels, at 15 twips to the pixel.
            Assert.AreEqual(8f, Get(host, text, "Left"));
            Assert.AreEqual(81f, Get(host, text, "Width"));

            Let(host, text, "Left", 16);
            Let(host, form, "ScaleMode", 1);
            Assert.AreEqual(240f, Get(host, text, "Left"));
        }
        finally
        {
            host.Destroy(form);
        }
    }

    // a headless window has no frame: its size is its client area's.
    [TestMethod]
    public void AVisualBasicFormsOwnSize_IsItsWindows_InTwips_WhateverItsScale()
    {
        var host = Host();
        var form = host.Create(VisualBasicForm());
        try
        {
            Let(host, form, "ScaleMode", 3);

            Assert.AreEqual(4680f, Get(host, form, "Width"));
            Assert.AreEqual(3195f, Get(host, form, "Height"));
        }
        finally
        {
            host.Destroy(form);
        }
    }

    // a headless window has no frame, but its menu bar is in the window's height, and not in the inside's.
    [TestMethod]
    public void AVisualBasicFormsHeight_HasItsMenuBar_AndItsScaleHeightHasNot()
    {
        var host = Host();
        var form = host.Create(FormWithMenuBar());
        try
        {
            var around = Convert.ToDouble(Get(host, form, "Height"), CultureInfo.InvariantCulture)
                - Convert.ToDouble(Get(host, form, "ScaleHeight"), CultureInfo.InvariantCulture);
            var hosted = ((RDFormsObject)form).Form;
            var bar = RDFormsUI.Run(hosted.Program, () => hosted.Window.MenuBar.DesiredSize.Height) * 15;

            Assert.IsGreaterThan(0d, around);
            Assert.AreEqual(bar, around, 0.01, "twips");
        }
        finally
        {
            host.Destroy(form);
        }
    }

    // what a program assigns is the whole window's, its menu bar included, which here is all a headless window has around its inside.
    [TestMethod]
    public void AVisualBasicFormsTopAndHeight_AssignedByAProgram_AreItsWindows()
    {
        var host = Host();
        var form = host.Create(FormWithMenuBar());
        try
        {
            Let(host, form, "Top", 900);
            Let(host, form, "Height", 4500);

            var hosted = ((RDFormsObject)form).Form;
            var bar = RDFormsUI.Run(hosted.Program, () => hosted.Window.MenuBar.DesiredSize.Height) * 15;
            Assert.IsGreaterThan(0d, bar);
            Assert.AreEqual("0 60", PlaceOf(form));
            Assert.AreEqual(900d, Convert.ToDouble(Get(host, form, "Top"), CultureInfo.InvariantCulture), 0.01);
            Assert.AreEqual(4500d, Convert.ToDouble(Get(host, form, "Height"), CultureInfo.InvariantCulture), 0.01);
            Assert.AreEqual(4500d - bar, Convert.ToDouble(Get(host, form, "ScaleHeight"), CultureInfo.InvariantCulture), 0.01);
        }
        finally
        {
            host.Destroy(form);
        }
    }

    private static FormDefinition FormWithMenuBar()
    {
        const string End = "   End\r\nEnd\r\n";
        return VisualBasicForm(Designer.Replace(End,
            $"   End\r\n   Begin VB.Menu mnuFile \r\n      Caption         =   \"&File\"\r\n{End}", StringComparison.Ordinal));
    }

    // where the form's window is on the screen, in pixels.
    private static string PlaceOf(object form)
    {
        var hosted = ((RDFormsObject)form).Form;
        return RDFormsUI.Run(hosted.Program, () => $"{hosted.Window.Position.X} {hosted.Window.Position.Y}");
    }

    [TestMethod]
    [DataRow(true, "40 60", DisplayName = "a VB6 form, in twips")]
    [DataRow(false, "600 900", DisplayName = "an RDForms form, in pixels")]
    public void AFormsLeftAndTop_MoveItsWindow(bool visualBasic, string place)
    {
        var host = Host();
        var form = host.Create(visualBasic ? VisualBasicForm() : PortedForm());
        try
        {
            Let(host, form, "Left", 600);
            Let(host, form, "Top", 900);

            Assert.AreEqual(place, PlaceOf(form));
            Assert.AreEqual(600f, Convert.ToSingle(Get(host, form, "Left"), CultureInfo.InvariantCulture));
            Assert.AreEqual(900f, Convert.ToSingle(Get(host, form, "Top"), CultureInfo.InvariantCulture));
        }
        finally
        {
            host.Destroy(form);
        }
    }

    // a VB6 form whose StartUpPosition is Manual opens at the ClientLeft and ClientTop of its file, 15 twips to a pixel.
    [TestMethod]
    [DataRow(0, "4 23", DisplayName = "Manual")]
    [DataRow(3, "0 0", DisplayName = "Windows Default: the window system places it")]
    public void AVisualBasicForm_OpensWhereItsFileSays_WhenItIsManual(int startUpPosition, string place)
    {
        const string Height = "   ClientHeight    =   3195\r\n";
        var host = Host();
        var form = host.Create(VisualBasicForm(Designer.Replace(Height,
            $"   ClientLeft      =   60\r\n   ClientTop       =   345\r\n{Height}   StartUpPosition =   {startUpPosition}\r\n", StringComparison.Ordinal)));
        try
        {
            Assert.AreEqual(place, PlaceOf(form));
            host.Show(form, modal: false);
            Assert.AreEqual(place, PlaceOf(form));
        }
        finally
        {
            host.Destroy(form);
        }
    }

    // a headless window is at 0, 0 until it is placed, which is also where a file with neither would place it: each row's file has one of the two.
    [TestMethod]
    [DataRow("ClientTop       =   345", DisplayName = "no ClientLeft")]
    [DataRow("ClientLeft      =   60", DisplayName = "no ClientTop")]
    public void AManualVisualBasicForm_WhoseFileLacksHalfItsPlace_IsNotPlaced(string written)
    {
        const string Height = "   ClientHeight    =   3195\r\n";
        var host = Host();
        var form = host.Create(VisualBasicForm(Designer.Replace(Height, $"{Height}   {written}\r\n   StartUpPosition =   0\r\n", StringComparison.Ordinal)));
        try
        {
            Assert.AreEqual("0 0", PlaceOf(form));
        }
        finally
        {
            host.Destroy(form);
        }
    }

    [TestMethod]
    public void AnRDFormsForm_IsNotPlacedByItsDocument()
    {
        var host = Host();
        var form = host.Create(PortedForm(Document.Replace("Caption=\"Ported\"", "Caption=\"Ported\" Left=\"100\" Top=\"50\"", StringComparison.Ordinal)));
        try
        {
            host.Show(form, modal: false);

            Assert.AreEqual("0 0", PlaceOf(form));
        }
        finally
        {
            host.Destroy(form);
        }
    }

    [TestMethod]
    public void AFormsCaption_IsItsOwnCaptionProperty()
    {
        var host = Host();
        var form = host.Create(VisualBasicForm());
        try
        {
            host.SetCaption(form, "Set by the host");
            Assert.AreEqual("Set by the host", Get(host, form, "Caption"));

            Let(host, form, "Caption", "Set by the program");
            Assert.AreEqual("Set by the program", host.GetCaption(form));
        }
        finally
        {
            host.Destroy(form);
        }
    }

    // the program's active form is the UI thread's, which every RDForms window shares: another test's form activated meanwhile would deactivate this one, and
    // Text1 would raise its LostFocus to the sink. The test runs alone.
    [TestMethod]
    [DoNotParallelize]
    public void AssigningAControlsProperty_RaisesItsEvent_InsideTheCall()
    {
        var host = Host();
        var form = host.Create(VisualBasicForm());
        try
        {
            // the window system activates a form shown modeless after Show returns, on the UI thread, and Text1 takes the focus there: its GotFocus is heard
            // before the call is made, so that the sink then hears only what the call raises.
            using var focused = new ManualResetEventSlim();
            var text = Get(host, form, "Text1")!;
            var sink = new Recorder { Handler = raised => { if (raised.Name == "GotFocus") { focused.Set(); } } };
            host.Server.Advise(text, sink);
            host.Show(form, modal: false);
            Assert.IsTrue(focused.Wait(TimeSpan.FromMinutes(1)), $"Text1 did not take the focus; heard: {sink}");
            lock (sink.Raised)
            {
                sink.Raised.Clear();
            }

            Let(host, text, "Text", "typed");

            // what the UI thread has left to do is done too, so that an event the call did not raise reaches the sink before it is read.
            host.DoEvents();
            Assert.AreEqual("typed", Get(host, text, "Text"));
            Assert.AreEqual(("Change", true), Assert.ContainsSingle(sink.Raised, $"heard: {sink}"), "raised by the program's own call, the event is its answer");
        }
        finally
        {
            host.Destroy(form);
        }
    }

    // a Visual Basic 6.0 form with one control of a class of the VB library, named as VB6 names the first: Check1, Combo1.
    private static string OneControlDesigner(string vbClass, string name) =>
        "VERSION 5.00\r\n" +
        "Begin VB.Form Form1 \r\n" +
        "   ClientHeight    =   3195\r\n" +
        "   ClientWidth     =   4680\r\n" +
        $"   Begin VB.{vbClass} {name} \r\n" +
        "      Height          =   315\r\n" +
        "      Left            =   120\r\n" +
        "      TabIndex        =   0\r\n" +
        "      Top             =   120\r\n" +
        "      Width           =   1215\r\n" +
        "   End\r\n" +
        "End\r\n" +
        "Attribute VB_Name = \"Form1\"\r\n";

    private const string CheckBoxDocument =
        "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"Form1\" Caption=\"Ported\">\n" +
        "  <CheckBox Name=\"Check1\" Left=\"8\" Top=\"8\" Width=\"81\" Height=\"19\" Caption=\"Check1\" TabIndex=\"0\" />\n" +
        "  <TextBox Name=\"Text1\" Left=\"8\" Top=\"40\" Width=\"81\" Height=\"19\" Text=\"Text1\" TabIndex=\"1\" />\n" +
        "</Form>\n";

    // the value events a form's program hears when it sets a control's value, and nothing else: a ported form's is Changed alone, where a Visual Basic 6.0 form that is
    // not ported hears VB6's events from the same controls, Change for a TextBox and Click for a CheckBox. A list's items are added before the program listens.
    private static List<string> ValueEventsHeard(RDFormsFormHost host, object form, string control, string member, object value, params string[] items)
    {
        var target = Get(host, form, control)!;
        foreach (var item in items)
        {
            _ = host.Server.Invoke(target, "AddItem", AutomationInvocation.Method, [item], [false], CultureInfo.InvariantCulture);
        }

        var sink = new Recorder();
        host.Server.Advise(target, sink);
        host.Show(form, modal: false);
        host.DoEvents();
        Let(host, target, member, value);
        host.DoEvents();
        lock (sink.Raised)
        {
            return [.. sink.Raised.Select(raised => raised.Name).Where(name => !name.EndsWith("Focus", StringComparison.Ordinal) && name != "Validate" && !name.StartsWith("Mouse", StringComparison.Ordinal))];
        }
    }

    // the focus a SetFocus moves is told to the program at its next DoEvents, in order, and not in the middle of the Unload of another form.
    [TestMethod]
    [DoNotParallelize]
    public void TheFocusEventsOfAnOpenForm_WaitForDoEvents_WhenAnotherFormIsUnloaded()
    {
        var host = Host();
        var form = host.Create(PortedForm(CheckBoxDocument));
        var heard = new List<string>();
        Recorder Of(string control) => new()
        {
            Handler = raised =>
            {
                if (raised.Name.EndsWith("Focus", StringComparison.Ordinal))
                {
                    heard.Add($"{control} {raised.Name}");
                }
            }
        };
        void Focus(object control) => host.Server.Invoke(control, "SetFocus", AutomationInvocation.Method, [], [], CultureInfo.InvariantCulture);

        try
        {
            host.Show(form, modal: false);
            host.DoEvents();
            var (check, text) = (Get(host, form, "Check1")!, Get(host, form, "Text1")!);
            Focus(check);
            host.DoEvents();
            host.Server.Advise(check, Of("Check1"));
            host.Server.Advise(text, Of("Text1"));
            host.Hold(true);

            Focus(text);
            host.Destroy(host.Create(PortedForm(CheckBoxDocument)));
            Focus(check);
            host.Destroy(host.Create(PortedForm(CheckBoxDocument)));
            Assert.AreEqual("", string.Join(", ", heard), "raised inside Unload");

            host.DoEvents();
            Assert.AreEqual("Check1 LostFocus, Text1 GotFocus, Text1 LostFocus, Check1 GotFocus", string.Join(", ", heard));
        }
        finally
        {
            host.Hold(false);
            host.Destroy(form);
        }
    }

    [TestMethod]
    [DoNotParallelize]
    public void AnRDFormsFormsTextBox_RaisesChanged_ToItsProgram()
    {
        var host = Host();
        var form = host.Create(PortedForm(CheckBoxDocument));
        try
        {
            CollectionAssert.AreEqual(new[] { "Changed" }, ValueEventsHeard(host, form, "Text1", "Value", "typed"));
        }
        finally
        {
            host.Destroy(form);
        }
    }

    [TestMethod]
    [DoNotParallelize]
    public void AnRDFormsFormsCheckBox_RaisesChangedAlone_NotTheClickAVisualBasicFormGets()
    {
        var host = Host();
        var form = host.Create(PortedForm(CheckBoxDocument));
        try
        {
            CollectionAssert.AreEqual(new[] { "Changed" }, ValueEventsHeard(host, form, "Check1", "Value", true));
        }
        finally
        {
            host.Destroy(form);
        }
    }

    // a list's item chosen by an RDForms form's program: its value and its selection changed, and there is no Click.
    [TestMethod]
    [DoNotParallelize]
    // a ListBox raises Click after SelectionChanged and Changed, as a VB6 form's ListBox raises Click for a ListIndex set.
    public void AnRDFormsFormsListBox_RaisesChangedThenSelectionChangedThenClick()
    {
        var host = Host();
        var form = host.Create(PortedForm(
            "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"Form1\" Caption=\"Ported\">\n" +
            "  <ListBox Name=\"List1\" Left=\"8\" Top=\"8\" Width=\"81\" Height=\"60\" TabIndex=\"0\" />\n" +
            "</Form>\n"));
        try
        {
            CollectionAssert.AreEqual(new[] { "Changed", "SelectionChanged", "Click" }, ValueEventsHeard(host, form, "List1", "SelectedIndex", (short)1, "First", "Second"));
        }
        finally
        {
            host.Destroy(form);
        }
    }

    [TestMethod]
    [DoNotParallelize]
    public void AVisualBasicFormsCheckBox_RaisesClickAlone_AsVisualBasicDoes()
    {
        var host = Host();
        var form = host.Create(VisualBasicForm(OneControlDesigner("CheckBox", "Check1")));
        try
        {
            CollectionAssert.AreEqual(new[] { "Click" }, ValueEventsHeard(host, form, "Check1", "Value", (short)1));
        }
        finally
        {
            host.Destroy(form);
        }
    }

    // a value set by a Visual Basic 6.0 form's program raises the events VB6 raises, and nothing else: a choice is a Click alone, a CheckBox, an OptionButton and a
    // ListBox have no Change, and a combo's Change is for its text (docs/controls/lists.md, buttons.md; VB6.OLB declares Change on TextBox and ComboBox only of these).
    [TestMethod]
    [DoNotParallelize]
    [DataRow("OptionButton", "Option1", "Value", true, "Click", DisplayName = "an option selected")]
    [DataRow("ListBox", "List1", "ListIndex", (short)1, "Click", DisplayName = "a list's item chosen")]
    [DataRow("ComboBox", "Combo1", "ListIndex", (short)1, "Click", DisplayName = "a combo's item chosen")]
    [DataRow("ComboBox", "Combo1", "Text", "typed", "Change", DisplayName = "a combo's text")]
    [DataRow("TextBox", "Text1", "Text", "typed", "Change", DisplayName = "a TextBox's text")]
    [DataRow("Label", "Label1", "Caption", "new", "Change", DisplayName = "a Label's caption")]
    public void AVisualBasicForm_HearsTheValueEventVisualBasicRaises(string vbClass, string name, string member, object value, string heard)
    {
        var host = Host();
        var form = host.Create(VisualBasicForm(OneControlDesigner(vbClass, name)));
        try
        {
            string[] items = vbClass is "ListBox" or "ComboBox" ? ["First", "Second"] : [];
            CollectionAssert.AreEqual(new[] { heard }, ValueEventsHeard(host, form, name, member, value, items), vbClass);
        }
        finally
        {
            host.Destroy(form);
        }
    }

    // an option cleared by its program is a change of its Value, which VB6 reports by no event: an OptionButton has no Change, and its Click is for one selected.
    [TestMethod]
    [DoNotParallelize]
    public void AVisualBasicFormsOptionButton_ClearedFromCode_RaisesNothing()
    {
        var host = Host();
        var form = host.Create(VisualBasicForm(OneControlDesigner("OptionButton", "Option1")));
        try
        {
            Let(host, Get(host, form, "Option1")!, "Value", true);
            Assert.IsEmpty(ValueEventsHeard(host, form, "Option1", "Value", false));
            Assert.AreEqual(false, Get(host, Get(host, form, "Option1")!, "Value"), "the Value changed, which the control reports as Changed");
        }
        finally
        {
            host.Destroy(form);
        }
    }

    // two programs in one process, whose forms share the process's one UI thread: an event of the second program's form, raised while the thread makes a
    // call of the first, is no answer to a call of the second, which is waiting on none; the first program's form's event is the answer to the first's
    // call. It runs alone: a window another test shows meanwhile can take the activation, and the focus events of the second form's Text1 are no part of this.
    [TestMethod]
    [DoNotParallelize]
    public void AnEventRaisedDuringACallOfAnotherProgram_IsNotTheAnswerToACall()
    {
        var first = Host();
        var second = Host();
        var mine = first.Create(VisualBasicForm());
        var theirs = second.Create(VisualBasicForm());
        try
        {
            first.Show(mine, modal: false);
            second.Show(theirs, modal: false);
            first.DoEvents();
            second.DoEvents();
            var myText = Get(first, mine, "Text1")!;
            var theirText = Get(second, theirs, "Text1")!;
            var myEvents = new Recorder();
            var theirEvents = new Recorder();
            first.Server.Advise(myText, myEvents);
            second.Server.Advise(theirText, theirEvents);

            RDFormsUI.Run(first.Server.Program, () =>
            {
                RDFormsAutomationServer.HandleOf(theirText).Component.Set(RDCore.Forms.Model.Properties.TextValue, "theirs");
                RDFormsAutomationServer.HandleOf(myText).Component.Set(RDCore.Forms.Model.Properties.TextValue, "mine");
            });

            first.DoEvents();
            second.DoEvents();
            Assert.AreEqual(("Change", true), Assert.ContainsSingle(myEvents.Raised, $"heard: {myEvents}"),
                "raised during its own program's call, the event is its answer");
            Assert.AreEqual(("Change", false), Assert.ContainsSingle(theirEvents.Raised, $"heard: {theirEvents}"),
                "raised during another program's call, the event is no answer");
        }
        finally
        {
            first.Destroy(mine);
            second.Destroy(theirs);
        }
    }

    // two programs in one process, whose forms share its one UI thread: as in VB6, each program has its own active form, and the second program's form taking
    // the activation and the focus raises nothing on the first's (no Deactivate, no LostFocus). It runs alone: another test's window shown meanwhile is of no
    // program of this test, and would take the activation from both.
    [TestMethod]
    [DoNotParallelize]
    public void AnotherProgramsFormTakingTheActivation_RaisesNothingOnThisProgramsForm()
    {
        var first = Host();
        var second = Host();
        var mine = first.Create(VisualBasicForm());
        var theirs = second.Create(VisualBasicForm());
        try
        {
            using var myFocus = new ManualResetEventSlim();
            using var theirFocus = new ManualResetEventSlim();
            var myText = Get(first, mine, "Text1")!;
            var theirText = Get(second, theirs, "Text1")!;
            var myForm = new Recorder();
            var myTextEvents = new Recorder { Handler = raised => { if (raised.Name == "GotFocus") { myFocus.Set(); } } };
            var theirTextEvents = new Recorder { Handler = raised => { if (raised.Name == "GotFocus") { theirFocus.Set(); } } };
            first.Server.Advise(mine, myForm);
            first.Server.Advise(myText, myTextEvents);
            second.Server.Advise(theirText, theirTextEvents);
            first.Show(mine, modal: false);
            Assert.IsTrue(myFocus.Wait(TimeSpan.FromMinutes(1)), $"my Text1 did not take the focus; heard: {myTextEvents}");
            first.DoEvents();
            lock (myForm.Raised)
            {
                myForm.Raised.Clear();
            }

            lock (myTextEvents.Raised)
            {
                myTextEvents.Raised.Clear();
            }

            second.Show(theirs, modal: false);
            Assert.IsTrue(theirFocus.Wait(TimeSpan.FromMinutes(1)), $"their Text1 did not take the focus; heard: {theirTextEvents}");
            first.DoEvents();
            second.DoEvents();

            Assert.IsEmpty(myForm.Raised, $"my form heard: {myForm}");
            Assert.IsEmpty(myTextEvents.Raised, $"my Text1 heard: {myTextEvents}");
        }
        finally
        {
            first.Destroy(mine);
            second.Destroy(theirs);
        }
    }

    [TestMethod]
    public void AValueAPropertyCannotTake_IsError380_AndOneOfTheWrongType_Error13()
    {
        var host = Host();
        var form = host.Create(VisualBasicForm());
        try
        {
            var text = Get(host, form, "Text1")!;

            var invalid = Assert.ThrowsExactly<AutomationException>(() => Let(host, text, "Alignment", 7));
            var mismatch = Assert.ThrowsExactly<AutomationException>(() => Let(host, text, "Width", "wide"));

            Assert.AreEqual(unchecked((int)0x800A017C), invalid.HResult, "error 380");
            Assert.AreEqual(unchecked((int)0x80020005), mismatch.HResult, "DISP_E_TYPEMISMATCH: error 13");
        }
        finally
        {
            host.Destroy(form);
        }
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AFormShownModal_WaitsUntilItIsHidden()
    {
        var host = Host();
        var form = host.Create(VisualBasicForm());
        try
        {
            // the window raises Resize inside its first Show, before the wait begins: the hide asked for once it has is made while the form waits.
            using var shown = new ManualResetEventSlim();
            host.Server.Advise(form, new Recorder { Handler = raised => { if (raised.Name == "Resize") { shown.Set(); } } });

            var showing = Task.Run(() => host.Show(form, modal: true));
            shown.Wait();
            Assert.IsTrue(host.IsShown(form), "asked while the form waits");
            host.Hide(form);
            await showing;

            Assert.IsFalse(host.IsShown(form));
        }
        finally
        {
            host.Destroy(form);
        }
    }

    [TestMethod]
    public void AFormHiddenByAHandlerOfItsFirstResize_IsNotWaitedFor()
    {
        var host = Host();
        var form = host.Create(VisualBasicForm());
        try
        {
            host.Server.Advise(form, new Recorder { Handler = raised => { if (raised.Name == "Resize") { host.Hide(form); } } });

            host.Show(form, modal: true);

            Assert.IsFalse(host.IsShown(form));
        }
        finally
        {
            host.Destroy(form);
        }
    }

    // shows the form modal and runs the action on the UI thread's frame of that wait, then hides the form, unless the action unloaded it. The action asserts
    // nothing: it notes what it sees, for the test to assert afterwards, because a failure on that frame would not reach the test.
    private static void WhileModal(RDFormsFormHost host, object form, Action asked) => RDFormsUI.Run(host.Server.Program, () =>
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            try
            {
                asked();
            }
            finally
            {
                if (!RDFormsAutomationServer.HandleOf(form).Form.IsDestroyed)
                {
                    host.Hide(form);
                }
            }
        });
        host.Show(form, modal: true);
    });

    // which of the forms' windows take input, one digit each (1 takes input, 0 does not), in the order given.
    private static string TakingInput(RDFormsFormHost host, params object[] forms) => RDFormsUI.Run(host.Server.Program,
        () => string.Concat(forms.Select(form => RDFormsAutomationServer.HandleOf(form).Form.Window.IsEnabled ? '1' : '0')));

    [TestMethod]
    public void AFormLoadedBeforeAModalForm_TakesInput_WhileItIsModalInTurn()
    {
        var host = Host();
        var first = host.Create(VisualBasicForm());
        var second = host.Create(VisualBasicForm());
        var third = host.Create(VisualBasicForm());
        try
        {
            var seen = new List<string>();
            void See() => seen.Add(TakingInput(host, first, second, third));

            WhileModal(host, first, () =>
            {
                See();
                WhileModal(host, second, () =>
                {
                    See();
                    WhileModal(host, third, See);
                    See();
                });
                See();
                WhileModal(host, second, See);
                See();
            });
            See();

            CollectionAssert.AreEqual(new[] { "100", "010", "001", "010", "100", "010", "100", "111" }, seen);
        }
        finally
        {
            host.Destroy(third);
            host.Destroy(second);
            host.Destroy(first);
        }
    }

    [TestMethod]
    [DataRow(false, DisplayName = "the inner form is unloaded")]
    [DataRow(true, DisplayName = "the outer form is unloaded while the inner one is up")]
    public void AModalFormUnloadedWithAnotherInIt_LeavesTheOthersTakingInput(bool outer)
    {
        var host = Host();
        var first = host.Create(VisualBasicForm());
        var second = host.Create(VisualBasicForm());
        var third = host.Create(VisualBasicForm());
        try
        {
            var seen = new List<string>();
            // the form that stays, of the two shown modal, and the one that was never shown.
            void SeeTheRest() => seen.Add(TakingInput(host, outer ? second : first, third));

            WhileModal(host, first, () =>
            {
                WhileModal(host, second, () =>
                {
                    seen.Add(TakingInput(host, first, second, third));
                    host.Destroy(outer ? first : second);
                    if (outer)
                    {
                        SeeTheRest();
                    }
                });
                if (!outer)
                {
                    SeeTheRest();
                }
            });
            SeeTheRest();

            CollectionAssert.AreEqual(new[] { "010", "10", "11" }, seen);
        }
        finally
        {
            host.Destroy(third);
            host.Destroy(second);
            host.Destroy(first);
        }
    }

    [TestMethod]
    public void AModalFormWhoseFirstEventFails_IsKeptFromInputAgain()
    {
        var host = Host();
        var first = host.Create(VisualBasicForm());
        var second = host.Create(VisualBasicForm());
        try
        {
            host.Server.Advise(second, new Recorder { Handler = raised => { if (raised.Name == "Resize") { throw new InvalidOperationException(); } } });
            var seen = new List<string>();

            WhileModal(host, first, () =>
            {
                try
                {
                    host.Show(second, modal: true);
                }
                catch (AutomationException)
                {
                    seen.Add("failed");
                }

                seen.Add(TakingInput(host, first, second));
            });
            seen.Add(TakingInput(host, first, second));

            CollectionAssert.AreEqual(new[] { "failed", "10", "11" }, seen);
        }
        finally
        {
            host.Destroy(second);
            host.Destroy(first);
        }
    }

    // the Enabled the program sets applies to the form's client area and menu bar. The window's IsEnabled, which a modal form changes, is separate from it.
    [TestMethod]
    public void AFormTheProgramDisabled_StaysDisabled_WhileItIsModal()
    {
        var host = Host();
        var first = host.Create(VisualBasicForm());
        var second = host.Create(VisualBasicForm());
        try
        {
            Let(host, second, "Enabled", false);
            var window = RDFormsAutomationServer.HandleOf(second).Form.Window;
            (bool Window, bool Form)? seen = null;

            WhileModal(host, first, () => WhileModal(host, second, () => seen = (window.IsEnabled, window.View.IsEffectivelyEnabled)));

            Assert.AreEqual((true, false), seen);
        }
        finally
        {
            host.Destroy(second);
            host.Destroy(first);
        }
    }

    // the keyboard's focus is the UI thread's, which every RDForms window shares: a row that types runs alone, with no other test's window activated meanwhile.
    [TestMethod]
    [DoNotParallelize]
    [DataRow((short)'a', "a", DisplayName = "the character as it was typed is typed")]
    [DataRow((short)'B', "B", DisplayName = "another character is typed instead")]
    [DataRow((short)0, "", DisplayName = "0 types nothing")]
    public void WhatTheSinkLeavesInKeyAscii_IsWhatTheTextBoxTypes(short left, string typed)
    {
        var host = Host();
        var form = host.Create(VisualBasicForm());
        try
        {
            // the argument the sink writes to is the one the control reads back, as a KeyPress handler's ByRef KeyAscii.
            var text = Get(host, form, "Text1")!;
            Let(host, text, "Text", string.Empty);
            host.Server.Advise(text, new Recorder { Handler = raised => { if (raised.Name == "KeyPress") { raised.Arguments[0] = left; } } });
            host.Show(form, modal: false);

            // the key goes to the control that has the focus: the TextBox's own control in the window, focused once the window's activation has given the form its
            // focus, as the user's click would after it.
            var control = RDFormsAutomationServer.HandleOf(text);
            var window = control.Form.Window;
            var focused = RDFormsUI.Run(host.Server.Program, () =>
            {
                window.Activate();
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                var box = window.View.ControlOf(control.Component)!;
                box.Focus();
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                if (!box.IsFocused)
                {
                    return false;
                }

                Avalonia.Headless.HeadlessWindowExtensions.KeyTextInput(window, "a");
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                return true;
            });

            Assert.IsTrue(focused, "the TextBox has the focus the key goes to");
            Assert.AreEqual(typed, Get(host, text, "Text"));
        }
        finally
        {
            host.Destroy(form);
        }
    }

    [TestMethod]
    [DataRow(true, false, true, DisplayName = "an owner form that is shown owns it")]
    [DataRow(false, false, false, DisplayName = "an owner form that is not shown does not")]
    [DataRow(true, true, false, DisplayName = "a form shown already keeps the owner it was shown with")]
    public void TheOwnerFormOfAShow_OwnsTheFormsWindow(bool ownerShown, bool shownAlready, bool owned)
    {
        var host = Host();
        var owner = host.Create(VisualBasicForm());
        var form = host.Create(VisualBasicForm());
        try
        {
            if (ownerShown)
            {
                host.Show(owner, modal: false);
            }

            if (shownAlready)
            {
                host.Show(form, modal: false);
            }

            host.Show(form, modal: false, owner);

            var ownerWindow = RDFormsAutomationServer.HandleOf(owner).Form.Window;
            var actual = RDFormsUI.Run(host.Server.Program, () => RDFormsAutomationServer.HandleOf(form).Form.Window.Owner);
            Assert.AreEqual(owned, ReferenceEquals(ownerWindow, actual));
            Assert.IsTrue(owned || actual is null, "a form not owned has no owner");
        }
        finally
        {
            host.Destroy(form);
            host.Destroy(owner);
        }
    }

    [TestMethod]
    public void ADestroyedForm_IsNoLongerAnObject()
    {
        var host = Host();
        var form = host.Create(VisualBasicForm());
        var text = Get(host, form, "Text1")!;

        host.Destroy(form);
        host.Destroy(form);

        Assert.ThrowsExactly<AutomationException>(() => Get(host, text, "Text"));
        Assert.ThrowsExactly<AutomationException>(() => host.Show(form, modal: false));
    }

    [TestMethod]
    public void AFormLetGoOfByItsServer_IsDestroyed_AsAnExternalHostsRemoteFormHostDestroysIt()
    {
        var host = Host();
        var form = host.Create(VisualBasicForm());
        host.Show(form, modal: false);

        host.Server.Release(form);

        Assert.ThrowsExactly<AutomationException>(() => host.IsShown(form));
    }

    // a form that keeps a hidden top-level menu to pop up: mnuEdit holds Cut and Copy.
    private const string MenuDesigner =
        "VERSION 5.00\r\n" +
        "Begin VB.Form Form1 \r\n" +
        "   Caption         =   \"Menus\"\r\n" +
        "   ClientHeight    =   3195\r\n" +
        "   ClientWidth     =   4680\r\n" +
        "   Begin VB.Menu mnuEdit \r\n" +
        "      Caption         =   \"&Edit\"\r\n" +
        "      Visible         =   0   'False\r\n" +
        "      Begin VB.Menu mnuCut \r\n" +
        "         Caption         =   \"Cu&t\"\r\n" +
        "      End\r\n" +
        "      Begin VB.Menu mnuCopy \r\n" +
        "         Caption         =   \"&Copy\"\r\n" +
        "      End\r\n" +
        "   End\r\n" +
        "End\r\n" +
        "Attribute VB_Name = \"Form1\"\r\n";

    // a form whose hidden menu mnuFile holds the menu array mnuRecent, of indexes 0 and 2.
    private const string MenuArrayDesigner =
        "VERSION 5.00\r\n" +
        "Begin VB.Form Form1 \r\n" +
        "   Caption         =   \"Menus\"\r\n" +
        "   ClientHeight    =   3195\r\n" +
        "   ClientWidth     =   4680\r\n" +
        "   Begin VB.Menu mnuFile \r\n" +
        "      Caption         =   \"&File\"\r\n" +
        "      Visible         =   0   'False\r\n" +
        "      Begin VB.Menu mnuRecent \r\n" +
        "         Caption         =   \"First\"\r\n" +
        "         Index           =   0\r\n" +
        "      End\r\n" +
        "      Begin VB.Menu mnuRecent \r\n" +
        "         Caption         =   \"Third\"\r\n" +
        "         Index           =   2\r\n" +
        "      End\r\n" +
        "   End\r\n" +
        "End\r\n" +
        "Attribute VB_Name = \"Form1\"\r\n";

    // an index is not an assigned value, whose Null is error 94: Form1.Controls(Null) is 13 in VB6.
    [TestMethod]
    [DataRow("Controls", "Item")]
    [DataRow("Controls", "Remove")]
    [DataRow("mnuRecent", "Item")]
    [DataRow("mnuRecent", FormControlArrayMembers.Load)]
    [DataRow("mnuRecent", FormControlArrayMembers.Unload)]
    public void AnIndexOfNull_IsATypeMismatch(string indexed, string member)
    {
        var host = Host();
        var form = host.Create(VisualBasicForm(MenuArrayDesigner));
        try
        {
            var target = Get(host, form, indexed)!;

            Assert.AreEqual(unchecked((int)0x80020005), Assert.ThrowsExactly<AutomationException>(() => Call(host, target, member, DBNull.Value)).HResult);
        }
        finally
        {
            host.Destroy(form);
        }
    }

    [TestMethod]
    [DoNotParallelize]
    public void AnElementOfAMenuArray_RaisesItsClick_ToTheArray_WithItsIndexFirst()
    {
        var host = Host();
        var form = host.Create(VisualBasicForm(MenuArrayDesigner));
        try
        {
            var file = Get(host, form, "mnuFile")!;
            var raised = new List<string>();
            host.Server.Advise(Get(host, form, "mnuRecent")!, new Recorder { Handler = clicked => raised.Add($"mnuRecent {clicked.Name} {string.Join(",", clicked.Arguments)}") });
            host.Server.Advise(file, new Recorder
            {
                Handler = _ => OnceItPopsUp(RDFormsAutomationServer.HandleOf(form), popup =>
                {
                    Avalonia.LogicalTree.LogicalExtensions.GetLogicalDescendants(popup).OfType<Avalonia.Controls.MenuItem>()
                        .Single(item => RDCore.Forms.Avalonia.Controls.RDFormsControl.GetInstance(item) is { Name: "mnuRecent", Index: 2 })
                        .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.MenuItem.ClickEvent));
                    popup.Close();
                }),
            });
            host.Show(form, modal: false);

            PopupMenu(host, form, file);

            CollectionAssert.AreEqual(new[] { "mnuRecent Click 2" }, raised, string.Join(" | ", raised));
        }
        finally
        {
            host.Destroy(form);
        }
    }

    // what a user does with the menu PopupMenu pops up, once it is open: run on the UI thread, after the menu's own Click, while the PopupMenu call waits. The
    // popup opens on a job of its own, so the action waits behind the jobs before it until it is there.
    private static void OnceItPopsUp(RDFormsObject form, Action<Avalonia.Controls.ContextMenu> act, int jobsLeft = 20)
        => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (form.Form.Window.PoppedUpMenu is { IsOpen: true } popup)
            {
                act(popup);
            }
            else if (jobsLeft > 0)
            {
                OnceItPopsUp(form, act, jobsLeft - 1);
            }
            else
            {
                // nothing popped up: hiding the form ends the call, and the row fails on what was raised.
                form.Form.Hide();
            }
        }, Avalonia.Threading.DispatcherPriority.Background);

    private static Avalonia.Controls.MenuItem ItemOf(Avalonia.Controls.ContextMenu popup, string name)
        => Avalonia.LogicalTree.LogicalExtensions.GetLogicalDescendants(popup).OfType<Avalonia.Controls.MenuItem>()
            .Single(item => RDCore.Forms.Avalonia.Controls.RDFormsControl.GetInstance(item)?.Name == name);

    private static void PopupMenu(RDFormsFormHost host, object form, params object?[] arguments)
        => host.Server.Invoke(form, "PopupMenu", AutomationInvocation.Method, arguments, new bool[arguments.Length], CultureInfo.InvariantCulture);

    [TestMethod]
    [DoNotParallelize]
    public void PopupMenu_RaisesTheMenusClickAsItOpens_AndReturnsOnceItCloses()
    {
        var host = Host();
        var form = host.Create(VisualBasicForm(MenuDesigner));
        try
        {
            var edit = Get(host, form, "mnuEdit")!;
            var raised = new List<string>();
            host.Server.Advise(edit, new Recorder
            {
                Handler = clicked =>
                {
                    raised.Add($"mnuEdit {clicked.Name}");
                    OnceItPopsUp(RDFormsAutomationServer.HandleOf(form), popup =>
                    {
                        raised.Add("popped up");
                        popup.Close();
                    });
                },
            });
            host.Show(form, modal: false);

            PopupMenu(host, form, edit);
            raised.Add("returned");

            CollectionAssert.AreEqual(new[] { "mnuEdit Click", "popped up", "returned" }, raised, string.Join(" | ", raised));
        }
        finally
        {
            host.Destroy(form);
        }
    }

    [TestMethod]
    [DoNotParallelize]
    public void AnItemChosenFromThePopup_RaisesItsClick_BeforePopupMenuReturns()
    {
        var host = Host();
        var form = host.Create(VisualBasicForm(MenuDesigner));
        try
        {
            var edit = Get(host, form, "mnuEdit")!;
            var raised = new List<string>();
            host.Server.Advise(Get(host, form, "mnuCopy")!, new Recorder { Handler = clicked => raised.Add($"mnuCopy {clicked.Name}") });
            host.Server.Advise(edit, new Recorder
            {
                Handler = clicked =>
                {
                    raised.Add($"mnuEdit {clicked.Name}");
                    OnceItPopsUp(RDFormsAutomationServer.HandleOf(form), popup =>
                    {
                        // a click on the item raises its Click, then the menu closes.
                        ItemOf(popup, "mnuCopy").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.MenuItem.ClickEvent));
                        popup.Close();
                    });
                },
            });
            host.Show(form, modal: false);

            PopupMenu(host, form, edit, 0, Missing.Value, Missing.Value, Get(host, form, "mnuCopy"));
            raised.Add("returned");

            CollectionAssert.AreEqual(new[] { "mnuEdit Click", "mnuCopy Click", "returned" }, raised, string.Join(" | ", raised));
        }
        finally
        {
            host.Destroy(form);
        }
    }

    [TestMethod]
    public void PopupMenu_IsAFormsMethod_AndNotAControls()
    {
        var host = Host();
        var form = host.Create(VisualBasicForm(MenuDesigner));
        try
        {
            var edit = Get(host, form, "mnuEdit")!;

            Assert.ThrowsExactly<AutomationException>(() => PopupMenu(host, edit, edit));
        }
        finally
        {
            host.Destroy(form);
        }
    }

    [TestMethod]
    public void AUserForm_IsNotRDFormsToHost()
    {
        var failure = Assert.ThrowsExactly<AutomationException>(() => Host().Create(new FormDefinition("UserForm1", ReadOnlyMemory<byte>.Empty)));

        Assert.AreEqual(unchecked((int)0x80040154), failure.HResult, "REGDB_E_CLASSNOTREG: error 429");
    }

    [TestMethod]
    public void AnExternalHost_HostsVisualBasicFormsWithRDForms_AndUserFormsWithItsPlatform()
    {
        var (automation, forms) = RDFormsHosting.Compose(UnavailableAutomationServer.Instance, UnavailableFormHost.Instance, ProgramCoercion.Of, new FormsOptions { Headless = true });

        var form = forms.Create(VisualBasicForm());
        try
        {
            Assert.AreEqual("Text1", automation.Invoke(
                automation.Invoke(form, "Text1", AutomationInvocation.Get, [], [], CultureInfo.InvariantCulture)!, "Text", AutomationInvocation.Get, [], [],
                CultureInfo.InvariantCulture));
            Assert.AreEqual("Designed", forms.GetCaption(form));
            Assert.IsTrue(automation.IsAvailable, "RDForms' objects are there to reach, with no automation server on the platform");

            var userForm = Assert.ThrowsExactly<AutomationException>(() => forms.Create(new FormDefinition("UserForm1", ReadOnlyMemory<byte>.Empty)));
            var created = Assert.ThrowsExactly<AutomationException>(() => automation.CreateObject("Scripting.Dictionary"));
            Assert.AreEqual(unchecked((int)0x80040154), userForm.HResult);
            Assert.AreEqual(unchecked((int)0x80040154), created.HResult);
        }
        finally
        {
            forms.Destroy(form);
        }
    }

    [TestMethod]
    public void AnExternalHost_GivesACallThatNamesItsArguments_ToTheObjectsServer()
    {
        var platform = NSubstitute.Substitute.For<IAutomationServer>();
        var dictionary = new object();
        NSubstitute.SubstituteExtensions.Returns(platform.Invoke(dictionary, "Add", AutomationInvocation.Method, NSubstitute.Arg.Any<object?[]>(),
            NSubstitute.Arg.Any<bool[]>(), NSubstitute.Arg.Any<IReadOnlyList<string>>(), CultureInfo.InvariantCulture), "added");
        var (automation, _) = RDFormsHosting.Compose(platform, UnavailableFormHost.Instance, ProgramCoercion.Of, new FormsOptions { Headless = true });

        var result = automation.Invoke(dictionary, "Add", AutomationInvocation.Method, ["a", 1], [false, false], ["Key", "Item"], CultureInfo.InvariantCulture);

        Assert.AreEqual("added", result);
    }

    [TestMethod]
    public void AnExternalHost_WithRDFormsTurnedOff_HostsNoVisualBasicForm()
    {
        var (_, forms) = RDFormsHosting.Compose(UnavailableAutomationServer.Instance, UnavailableFormHost.Instance, ProgramCoercion.Of, new FormsOptions { VB = VisualBasicFormsHost.Off });

        var failure = Assert.ThrowsExactly<AutomationException>(() => forms.Create(VisualBasicForm()));

        Assert.AreEqual(unchecked((int)0x80040154), failure.HResult);
    }

    // whether the window of a form of the host follows the application's theme, as the window says on the UI thread.
    private static bool KeepsSystemTheme(object form)
    {
        var hosted = ((RDFormsObject)form).Form;
        return RDFormsUI.Run(hosted.Program, () => hosted.Window.KeepSystemTheme);
    }

    // the value said before the host makes its first form is that form's window's before anything shows it, and one said after is every window's.
    [TestMethod]
    public void KeepSystemTheme_SaidBeforeAFormIsMade_IsItsWindows_AndSaidAfter_IsEveryWindows()
    {
        var host = Host();
        host.KeepSystemTheme = true;
        var first = host.Create(VisualBasicForm());
        var second = host.Create(VisualBasicForm());
        try
        {
            Assert.IsTrue(KeepsSystemTheme(first));
            Assert.IsTrue(KeepsSystemTheme(second));

            host.KeepSystemTheme = false;

            Assert.IsFalse(host.KeepSystemTheme);
            Assert.IsFalse(KeepsSystemTheme(first));
            Assert.IsFalse(KeepsSystemTheme(second));
        }
        finally
        {
            host.Destroy(first);
            host.Destroy(second);
        }
    }

    // an external host's forms: RDForms' follow the value, and a UserForm's host, whose forms have no theme, is never told it.
    [TestMethod]
    public void AnExternalHost_GivesKeepSystemTheme_ToTheRDFormsWindows_AndNotToTheUserFormsHost()
    {
        var userForms = NSubstitute.Substitute.For<IFormHost>();
        var (_, forms) = RDFormsHosting.Compose(UnavailableAutomationServer.Instance, userForms, ProgramCoercion.Of, new FormsOptions { Headless = true });

        forms.KeepSystemTheme = true;
        var form = forms.Create(VisualBasicForm());
        try
        {
            Assert.IsTrue(forms.KeepSystemTheme);
            Assert.IsTrue(KeepsSystemTheme(form));
            Assert.IsFalse(NSubstitute.SubstituteExtensions.ReceivedCalls(userForms)
                .Any(call => call.GetMethodInfo().Name.EndsWith(nameof(IFormHost.KeepSystemTheme), StringComparison.Ordinal)));
        }
        finally
        {
            forms.Destroy(form);
        }
    }

    // with RDForms turned off, an external host hosts no form that has a theme: the value is not kept, and nothing fails.
    [TestMethod]
    public void AnExternalHost_WithRDFormsTurnedOff_KeepsNoTheme()
    {
        var (_, forms) = RDFormsHosting.Compose(
            UnavailableAutomationServer.Instance, UnavailableFormHost.Instance, ProgramCoercion.Of, new FormsOptions { VB = VisualBasicFormsHost.Off });

        forms.KeepSystemTheme = true;

        Assert.IsFalse(forms.KeepSystemTheme);
    }

    // what the environment host asks over the wire is what the external host's forms are given.
    [TestMethod]
    [DataRow(true, DisplayName = "follow the application's theme")]
    [DataRow(false, DisplayName = "stay light")]
    public void AnExternalHost_AskedToKeepTheSystemTheme_GivesItToItsForms(bool keep)
    {
        var forms = NSubstitute.Substitute.For<IFormHost>();

        var answered = new ExternalAutomationService(UnavailableAutomationServer.Instance, forms)
            .KeepSystemTheme(new FormKeepSystemThemeParams { KeepSystemTheme = keep });

        Assert.IsNotNull(answered);
        Assert.AreEqual(keep, forms.KeepSystemTheme);
    }

    // the environment host's client of an external host keeps the value, and an external host that is not running is not started to be told it.
    [TestMethod]
    public void TheClientOfAnExternalHost_KeepsKeepSystemTheme_WithoutStartingIt()
    {
        using var host = ExternalHosts.New(canStart: () => false);
        IFormHost forms = new RDCore.External.Client.RemoteAutomationServer(host);

        forms.KeepSystemTheme = true;

        Assert.IsTrue(forms.KeepSystemTheme);
        Assert.IsNull(host.Running);
    }

    // the name of the application of the windows, as the UI thread says it.
    private static string ApplicationNameOf(object form)
    {
        var hosted = ((RDFormsObject)form).Form;
        return RDFormsUI.Run(hosted.Program, () => RDFormsUI.ApplicationName);
    }

    // the name said before the host makes its first form names the application of its windows, as the first start of the UI thread does or a rename
    // does once it is started; one said after renames it, and a blank one gives it RDForms' own. The application is the process's, so no other test runs
    // meanwhile, and the test leaves it with RDForms' own name.
    [TestMethod]
    [DoNotParallelize]
    public void ApplicationName_SaidBeforeAFormIsMade_NamesItsApplication_AndSaidAfter_RenamesIt()
    {
        var host = Host();
        host.ApplicationName = "Payroll";
        var form = host.Create(VisualBasicForm());
        try
        {
            Assert.AreEqual("Payroll", ApplicationNameOf(form));

            host.ApplicationName = "Ledger";

            Assert.AreEqual("Ledger", host.ApplicationName);
            Assert.AreEqual("Ledger", ApplicationNameOf(form));

            host.ApplicationName = string.Empty;

            Assert.AreEqual(RDCore.Forms.Avalonia.RDFormsApplication.DefaultName, ApplicationNameOf(form));
        }
        finally
        {
            host.ApplicationName = string.Empty;
            host.Destroy(form);
        }
    }

    // an external host's forms: RDForms' windows are named, and a UserForm's host, whose windows are Microsoft Forms' own, is never told the name.
    [TestMethod]
    [DoNotParallelize]
    public void AnExternalHost_GivesTheApplicationName_ToTheRDFormsWindows_AndNotToTheUserFormsHost()
    {
        var userForms = NSubstitute.Substitute.For<IFormHost>();
        var (_, forms) = RDFormsHosting.Compose(UnavailableAutomationServer.Instance, userForms, ProgramCoercion.Of, new FormsOptions { Headless = true });

        forms.ApplicationName = "Payroll";
        var form = forms.Create(VisualBasicForm());
        try
        {
            Assert.AreEqual("Payroll", forms.ApplicationName);
            Assert.AreEqual("Payroll", ApplicationNameOf(form));
            Assert.IsFalse(NSubstitute.SubstituteExtensions.ReceivedCalls(userForms)
                .Any(call => call.GetMethodInfo().Name.EndsWith(nameof(IFormHost.ApplicationName), StringComparison.Ordinal)));
        }
        finally
        {
            forms.ApplicationName = string.Empty;
            forms.Destroy(form);
        }
    }

    // what the environment host says over the wire is the name the external host's forms are given.
    [TestMethod]
    public void AnExternalHost_ToldTheApplicationName_GivesItToItsForms()
    {
        var forms = NSubstitute.Substitute.For<IFormHost>();

        var answered = new ExternalAutomationService(UnavailableAutomationServer.Instance, forms)
            .ApplicationName(new FormApplicationNameParams { Name = "Payroll" });

        Assert.IsNotNull(answered);
        Assert.AreEqual("Payroll", forms.ApplicationName);
    }

    // the environment host's client of an external host keeps the name, and an external host that is not running is not started to be told it.
    [TestMethod]
    public void TheClientOfAnExternalHost_KeepsTheApplicationName_WithoutStartingIt()
    {
        using var host = ExternalHosts.New(canStart: () => false);
        IFormHost forms = new RDCore.External.Client.RemoteAutomationServer(host);

        forms.ApplicationName = "Payroll";

        Assert.AreEqual("Payroll", forms.ApplicationName);
        Assert.IsNull(host.Running);
    }

    // an external host's screen is RDForms' to read, whatever hosts its forms: Avalonia's headless screen is 1920 x 1280.
    [TestMethod]
    public void AnExternalHost_ReadsTheScreensSize_WithRDForms()
    {
        var userForms = NSubstitute.Substitute.For<IFormHost>();
        var (_, forms) = RDFormsHosting.Compose(UnavailableAutomationServer.Instance, userForms, ProgramCoercion.Of, new FormsOptions { Headless = true });

        Assert.AreEqual(new ScreenSize(1920, 1280), forms.GetScreenSize(unattended: false));
    }

    [TestMethod]
    public void AnExternalHost_WithRDFormsTurnedOff_CannotReadTheScreensSize()
    {
        var (_, forms) = RDFormsHosting.Compose(
            UnavailableAutomationServer.Instance, NSubstitute.Substitute.For<IFormHost>(), ProgramCoercion.Of, new FormsOptions { VB = VisualBasicFormsHost.Off });

        var refused = Assert.ThrowsExactly<AutomationException>(() => forms.GetScreenSize(unattended: false));

        Assert.AreEqual(unchecked((int)0x80040154), refused.HResult);
    }

    // an external host's clipboard is RDForms' to read and write, whatever hosts its forms. The headless one is in memory, and one for the process: a test that
    // uses it runs alone.
    [TestMethod]
    [DoNotParallelize]
    public void AnExternalHost_ReadsAndWritesTheClipboardsText_WithRDForms()
    {
        var (_, forms) = RDFormsHosting.Compose(
            UnavailableAutomationServer.Instance, NSubstitute.Substitute.For<IFormHost>(), ProgramCoercion.Of, new FormsOptions { Headless = true });

        forms.SetClipboardText("\u00E9", unattended: true);
        Assert.IsTrue(forms.ClipboardHasText(unattended: true));
        Assert.AreEqual("\u00E9", forms.GetClipboardText(unattended: false));

        forms.SetClipboardText(null, unattended: true);
        Assert.IsFalse(forms.ClipboardHasText(unattended: true));
        Assert.IsNull(forms.GetClipboardText(unattended: true));
    }

    [TestMethod]
    public void AnExternalHost_WithRDFormsTurnedOff_HasNoClipboard()
    {
        var (_, forms) = RDFormsHosting.Compose(
            UnavailableAutomationServer.Instance, NSubstitute.Substitute.For<IFormHost>(), ProgramCoercion.Of, new FormsOptions { VB = VisualBasicFormsHost.Off });

        Assert.AreEqual(unchecked((int)0x80040154), Assert.ThrowsExactly<AutomationException>(() => forms.ClipboardHasText(unattended: false)).HResult);
        Assert.AreEqual(unchecked((int)0x80040154), Assert.ThrowsExactly<AutomationException>(() => forms.GetClipboardText(unattended: false)).HResult);
        Assert.AreEqual(unchecked((int)0x80040154), Assert.ThrowsExactly<AutomationException>(() => forms.SetClipboardText("x", unattended: false)).HResult);
    }

    // what the user does while a statement of the program's waits for the clipboard is raised after it, in its order; what another program's call raises
    // meanwhile is that call's, and is raised at once.
    [TestMethod]
    [DoNotParallelize]
    public void WhatAFormRaises_WhileACallWaitsForTheClipboard_IsRaisedAfterIt()
    {
        var first = Host();
        var second = Host();
        var mine = first.Create(VisualBasicForm());
        var theirs = second.Create(VisualBasicForm());
        try
        {
            var myText = Get(first, mine, "Text1")!;
            var theirText = Get(second, theirs, "Text1")!;
            var myEvents = new Recorder();
            var theirEvents = new Recorder();
            first.Server.Advise(myText, myEvents);
            first.Server.Advise(mine, myEvents);
            second.Server.Advise(theirText, theirEvents);

            var (mineMeanwhile, theirsMeanwhile) = RDFormsUI.Run(first.Server.Program, () => RDFormsUI.KeepEvents(() =>
            {
                RDFormsAutomationServer.HandleOf(myText).Component.Set(RDCore.Forms.Model.Properties.TextValue, "mine");
                RDFormsAutomationServer.HandleOf(mine).Form.Window.UnloadRequestHandler!(0);
                RDFormsUI.Run(second.Server.Program,
                    () => RDFormsAutomationServer.HandleOf(theirText).Component.Set(RDCore.Forms.Model.Properties.TextValue, "theirs"));
                return (myEvents.Raised.Count, theirEvents.Raised.Count);
            }));
            first.DoEvents();

            Assert.AreEqual(0, mineMeanwhile, $"heard: {myEvents}");
            Assert.AreEqual(1, theirsMeanwhile, $"heard: {theirEvents}");
            CollectionAssert.AreEqual(new[] { "Change", FormWindowEvents.Close }, myEvents.Raised.Select(raised => raised.Name).ToArray(), $"heard: {myEvents}");
        }
        finally
        {
            first.Destroy(mine);
            second.Destroy(theirs);
        }
    }

    // the failure of a host that cannot read the screen crosses the wire with its text.
    [TestMethod]
    public void AnExternalHost_AskedForTheScreensSize_AnswersItsFailure()
    {
        var answered = new ExternalAutomationService(UnavailableAutomationServer.Instance, UnavailableFormHost.Instance)
            .ScreenSize(new FormUnattendedParams());

        Assert.AreEqual(unchecked((int)0x80040154), answered.Failure!.HResult);
        Assert.IsFalse(string.IsNullOrEmpty(answered.Failure.Message));
    }

    // what an external host tells its environment host, which raises 429 at the New of a Visual Basic 6.0 form's class where nothing hosts its form.
    [TestMethod]
    [DataRow(VisualBasicFormsHost.RDForms, true, DisplayName = "RDForms hosts them")]
    [DataRow(VisualBasicFormsHost.Off, false, DisplayName = "RDForms turned off")]
    public void AnExternalHost_SaysWhetherItHostsVisualBasicForms(VisualBasicFormsHost host, bool hosts)
    {
        var (automation, forms) = RDFormsHosting.Compose(UnavailableAutomationServer.Instance, UnavailableFormHost.Instance, ProgramCoercion.Of,
            new FormsOptions { VB = host, Headless = true });

        var status = new ExternalAutomationService(automation, forms).Status(new AutomationStatusParams());

        Assert.AreEqual(hosts, forms.HostsVisualBasic6Forms);
        Assert.AreEqual(hosts, status.HostsVisualBasic6Forms);
    }

    // a process's windows are the first platform it starts them on, headless here: a host of desktop windows in the same process makes no form, and says
    // what to do, in the language of the user.
    [TestMethod]
    [DataRow("en-US", "The forms of this session are loaded with no screen to show them, as those of a program run unattended are, and a form cannot be shown on "
        + "the desktop as well. Run the program in a new session.", DisplayName = "en-US")]
    [DataRow("fr-CA", "Les formulaires de cette session sont chargés sans écran pour les afficher, comme ceux d'un programme exécuté sans surveillance, et un "
        + "formulaire ne peut pas aussi être affiché sur le bureau. Exécutez le programme dans une nouvelle session.", DisplayName = "fr-CA")]
    public void AFormOfADesktopHost_InAProcessWhoseWindowsAreHeadless_FailsWithWhatToDo(string culture, string expected)
    {
        var (_, headless) = RDFormsHosting.Compose(UnavailableAutomationServer.Instance, UnavailableFormHost.Instance, ProgramCoercion.Of, new FormsOptions { Headless = true });
        headless.Destroy(headless.Create(VisualBasicForm()));
        var (_, desktop) = RDFormsHosting.Compose(UnavailableAutomationServer.Instance, UnavailableFormHost.Instance, ProgramCoercion.Of, new FormsOptions { Headless = false });

        var language = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = new CultureInfo(culture);
        try
        {
            var failure = Assert.ThrowsExactly<AutomationException>(() => desktop.Create(VisualBasicForm()));

            Assert.AreEqual(unchecked((int)0x80004005), failure.HResult);
            Assert.AreEqual(expected, failure.Message);
        }
        finally
        {
            CultureInfo.CurrentUICulture = language;
        }
    }

    // the small members a program has on an RDForms form and its controls. None of these controls reads the machine's files.
    private const string MembersDocument =
        "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"Form1\">\n" +
        "  <TextBox Name=\"Text1\" Left=\"8\" Top=\"8\" Width=\"81\" Height=\"19\" TabIndex=\"0\" />\n" +
        "  <TextBox Name=\"Text2\" Left=\"8\" Top=\"8\" Width=\"81\" Height=\"19\" TabIndex=\"1\" />\n" +
        "  <ListBox Name=\"List1\" Left=\"8\" Top=\"40\" Width=\"81\" Height=\"60\" TabIndex=\"2\" />\n" +
        "  <Frame Name=\"Frame1\" Left=\"100\" Top=\"40\" Width=\"100\" Height=\"60\" TabIndex=\"3\">\n" +
        "    <CheckBox Name=\"Check1\" Left=\"8\" Top=\"16\" Width=\"60\" Height=\"19\" TabIndex=\"4\" />\n" +
        "  </Frame>\n" +
        "  <StatusBar Name=\"Status1\" />\n" +
        "  <ProgressBar Name=\"Bar1\" Left=\"8\" Top=\"120\" Width=\"200\" Height=\"20\" />\n" +
        "  <CommonDialog Name=\"Dialog1\" />\n" +
        "</Form>\n";

    private static void OnMembersForm(Action<RDFormsFormHost, object> test)
    {
        var host = Host();
        var form = host.Create(PortedForm(MembersDocument));
        try
        {
            test(host, form);
        }
        finally
        {
            host.Destroy(form);
        }
    }

    private static object? Call(RDFormsFormHost host, object target, string member, params object?[] arguments)
        => host.Server.Invoke(target, member, AutomationInvocation.Method, arguments, new bool[arguments.Length], CultureInfo.InvariantCulture);

    [TestMethod]
    public void AControlsParent_IsWhatHoldsIt() => OnMembersForm((host, form) =>
    {
        var frame = Get(host, form, "Frame1")!;

        Assert.AreSame(frame, Get(host, Get(host, form, "Check1")!, "Parent"));
        Assert.AreSame(form, Get(host, frame, "Parent"));
    });

    [TestMethod]
    public void AFormsCount_IsItsControls_ThoseInAContainerIncluded()
        => OnMembersForm((host, form) => Assert.AreEqual(8, Convert.ToInt32(Get(host, form, "Count"), CultureInfo.InvariantCulture)));

    [TestMethod]
    public void ZOrder_BringsAControlToTheFront_AndSendsItToTheBack() => OnMembersForm((host, form) =>
    {
        var first = Get(host, form, "Text1")!;
        var second = Get(host, form, "Text2")!;
        int FirstOverSecond() => RDFormsUI.Run(host.Server.Program, () =>
        {
            var view = RDFormsAutomationServer.HandleOf(form).Form.Window.View;
            int PlaceOf(object control) => view.GetVisualDescendants().OfType<Avalonia.Controls.Control>()
                .First(shown => ReferenceEquals(RDCore.Forms.Avalonia.Controls.RDFormsControl.GetInstance(shown), RDFormsAutomationServer.HandleOf(control).Component))
                .ZIndex;
            return PlaceOf(first).CompareTo(PlaceOf(second));
        });

        _ = Call(host, first, "ZOrder", (short)0);
        Assert.AreEqual(1, FirstOverSecond());
        _ = Call(host, first, "ZOrder", (short)1);
        Assert.AreEqual(-1, FirstOverSecond());
    });

    // RDForms' class declares a control's Move with MSForms' five parameters, and a call of it gives each one it leaves out as missing.
    [TestMethod]
    public void AControlsMove_TakesTheArgumentsItsClassDeclares_LeftOut() => OnMembersForm((host, form) =>
    {
        var text = Get(host, form, "Text1")!;
        string Place() => string.Join(" ", new[] { "Left", "Top", "Width", "Height" }
            .Select(name => Convert.ToString(Get(host, text, name), CultureInfo.InvariantCulture)));

        _ = Call(host, text, "Move", 10d, 20d, 90d, 30d, Type.Missing);
        Assert.AreEqual("10 20 90 30", Place());
        _ = Call(host, text, "Move", 12d, Type.Missing, Type.Missing, Type.Missing, Type.Missing);
        Assert.AreEqual("12 20 90 30", Place());

        var failure = Assert.ThrowsExactly<AutomationException>(
            () => Call(host, text, "Move", Type.Missing, Type.Missing, Type.Missing, Type.Missing, Type.Missing));
        Assert.AreEqual(unchecked((int)0x800A0000) | 449, failure.HResult, "Argument not optional");
    });

    // the active control is the one the focus went to, which the window system gives after Show returns: the test runs alone, as the focus is shared.
    [TestMethod]
    [DoNotParallelize]
    public void ValidateControls_RaisesTheActiveControlsValidate_InsideTheCall() => OnMembersForm((host, form) =>
    {
        using var focused = new ManualResetEventSlim();
        var text = Get(host, form, "Text1")!;
        var sink = new Recorder { Handler = raised => { if (raised.Name == "GotFocus") { focused.Set(); } } };
        host.Server.Advise(text, sink);
        host.Show(form, modal: false);
        Assert.IsTrue(focused.Wait(TimeSpan.FromMinutes(1)), $"Text1 did not take the focus; heard: {sink}");
        lock (sink.Raised)
        {
            sink.Raised.Clear();
        }

        _ = Call(host, form, "ValidateControls");

        CollectionAssert.Contains(sink.Raised, ("Validate", true), $"heard: {sink}");
    });

    [TestMethod]
    public void AFormsTextWidth_IsThatOfTheTextItIsGiven() => OnMembersForm((host, form) =>
    {
        float WidthOf(string text) => Convert.ToSingle(Call(host, form, "TextWidth", text), CultureInfo.InvariantCulture);

        Assert.AreEqual(0f, WidthOf(string.Empty));
        Assert.IsTrue(WidthOf("W") > 0 && WidthOf("WWWW") > WidthOf("W"), $"{WidthOf("W")} {WidthOf("WWWW")}");
    });

    // 15 twips to the pixel.
    [TestMethod]
    public void AFormsScaleX_ConvertsAWidthFromOneScaleToAnother()
        => OnMembersForm((host, form) => Assert.AreEqual(2f, Convert.ToSingle(Call(host, form, "ScaleX", 30f, (short)1, (short)3), CultureInfo.InvariantCulture)));

    [TestMethod]
    public void AListsSelectedValue_IsTheSelectedItemsValue_AndAssigningOneSelectsItsItem() => OnMembersForm((host, form) =>
    {
        var list = Get(host, form, "List1")!;
        foreach (var (name, value) in new[] { ("Oak", "o"), ("Elm", "e") })
        {
            _ = Call(host, list, "AddItem", name);
            var items = Get(host, list, "Items")!;
            var last = Convert.ToInt32(Get(host, items, "Count"), CultureInfo.InvariantCulture) - 1;
            Let(host, Call(host, items, "Item", last)!, "Value", value);
        }

        Let(host, list, "SelectedIndex", (short)1);
        Assert.AreEqual("e", Get(host, list, "SelectedValue"));
        Let(host, list, "SelectedValue", "o");
        Assert.AreEqual(0, Convert.ToInt32(Get(host, list, "SelectedIndex"), CultureInfo.InvariantCulture));
    });

    [TestMethod]
    public void ATreeViewAddedByItsProgID_SeparatesItsItemsPathsByItsPathSeparator() => OnMembersForm((host, form) =>
    {
        var tree = Call(host, Get(host, form, "Controls")!, "Add", "RDForms.TreeView", "Tree1")!;
        Let(host, tree, "PathSeparator", "/");
        var root = Call(host, Get(host, tree, "Items")!, "Add", "root", "Root")!;

        var leaf = Call(host, Get(host, root, "Items")!, "Add", "leaf", "Leaf")!;

        Assert.AreEqual("Root/Leaf", Get(host, leaf, "FullPath"));
    });

    [TestMethod]
    [DataRow("Status1", "Caption", "Ready", DisplayName = "a StatusBar's Caption")]
    [DataRow("Dialog1", "Filter", "Text|*.txt", DisplayName = "a CommonDialog's Filter")]
    public void ATextPropertyOfANewControl_IsAssignedAndReadBack(string control, string member, string value) => OnMembersForm((host, form) =>
    {
        var target = Get(host, form, control)!;

        Let(host, target, member, value);

        Assert.AreEqual(value, Get(host, target, member));
    });

    [TestMethod]
    public void AProgressBarsValue_IsAssignedAndReadBack() => OnMembersForm((host, form) =>
    {
        var bar = Get(host, form, "Bar1")!;

        Let(host, bar, "Value", (short)5);

        Assert.AreEqual(5d, Convert.ToDouble(Get(host, bar, "Value"), CultureInfo.InvariantCulture));
    });

    // the drive and folder lists read the machine's drives and folders, which nothing stands in for: an integration test.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public void TheDriveAndFolderListsPathAndDrive_AreReadAndAssigned_OnTheRealFileSystem()
    {
        var host = Host();
        var form = host.Create(PortedForm(
            "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"Form1\">\n" +
            "  <DriveListBox Name=\"Drive1\" Left=\"8\" Top=\"8\" Width=\"81\" Height=\"19\" />\n" +
            "  <DirListBox Name=\"Dir1\" Left=\"8\" Top=\"40\" Width=\"81\" Height=\"60\" />\n" +
            "  <FileListBox Name=\"File1\" Left=\"100\" Top=\"40\" Width=\"81\" Height=\"60\" />\n" +
            "</Form>\n"));
        try
        {
            var folder = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
            foreach (var name in new[] { "Dir1", "File1" })
            {
                var list = Get(host, form, name)!;

                Let(host, list, "Path", folder);

                Assert.AreEqual(folder, Path.TrimEndingDirectorySeparator((string)Get(host, list, "Path")!), ignoreCase: true);
            }

            Assert.IsFalse(string.IsNullOrEmpty((string?)Get(host, Get(host, form, "Drive1")!, "Drive")));
        }
        finally
        {
            host.Destroy(form);
        }
    }
}
