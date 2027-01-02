using NSubstitute;
using RDCore.External.Automation;
using RDCore.External.Forms;
using RDCore.External.Forms.RDForms;
using RDCore.SDK.Runtime.Stdole;
using RDCore.SDK.Workspace.Forms;
using RDCore.Tests.Runtime.Pictures;
using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace RDCore.Tests.External;

/// <summary>
/// The pictures of a form's file as a program has them: an object of the form host's, the same on every read, which outlives its form and is given from one
/// control to another; on a VB6 form, a picture property that holds none reads an empty picture, and on an RDForms form <c>Nothing</c>.
/// </summary>
[TestClass]
[TestCategory("External host")]
public sealed class RDFormsPictureTests
{
    private const int VisualBasicError = unchecked((int)0x800A0000);
    private const int InvalidProperty = VisualBasicError | 380;
    private const int InvalidPicture = VisualBasicError | 481;

    // the colour of the PictureBox the pictures are painted on.
    private const int Grey = 0x808080;

    private static readonly byte[] Gif = TestPictureFiles.Gif(7, 5);
    private static readonly byte[] Icon = TestPictureFiles.Icon(1, 16);
    private static readonly byte[] Bitmap = TestPictureFiles.Bitmap(8, 8);
    private static readonly byte[] NoPicture = Encoding.ASCII.GetBytes("no picture");

    // Image1 has a picture and two icons, Image2 a picture of the same bytes, Image3 none, Image4 a bitmap and Image5 bytes that are not a picture; the form has
    // an icon and no picture.
    private static FormDefinition Definition(FormDesignerKind kind) => kind == FormDesignerKind.VisualBasic6 ? Designed() : Document();

    private static FormDefinition Document()
    {
        var (gif, icon) = (Convert.ToBase64String(Gif), Convert.ToBase64String(Icon));
        var document =
            $"<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"Form1\" Icon=\"{icon}\">\n" +
            $"  <Image Name=\"Image1\" Picture=\"{gif}\" MouseIcon=\"{icon}\" DragIcon=\"{icon}\" />\n" +
            $"  <Image Name=\"Image2\" Picture=\"{gif}\" />\n" +
            "  <Image Name=\"Image3\" />\n" +
            "  <PictureBox Name=\"Picture1\" />\n" +
            "  <TextBox Name=\"Text1\" />\n" +
            "  <ListBox Name=\"List1\" />\n" +
            "</Form>\n";
        return new FormDefinition("Form1", ReadOnlyMemory<byte>.Empty) { Kind = FormDesignerKind.RDForms, Caption = "Form1", DesignerText = document };
    }

    private static FormDefinition Designed()
    {
        var companion = new MemoryStream();
        var (icon, mouseIcon, dragIcon) = (Picture(companion, Icon), Picture(companion, Icon), Picture(companion, Icon));
        var (first, second) = (Picture(companion, Gif), Picture(companion, Gif));
        var (bitmap, refused, listed) = (Picture(companion, Bitmap), Picture(companion, NoPicture), ListImage(companion, Gif));
        var designer =
            "VERSION 5.00\r\n" +
            "Object = \"{831FDD16-0C5C-11D2-A9FC-0000F8754DA1}#2.0#0\"; \"MSCOMCTL.OCX\"\r\n" +
            "Begin VB.Form Form1 \r\n" +
            "   Caption         =   \"Form1\"\r\n" +
            "   ClientHeight    =   3195\r\n" +
            "   ClientWidth     =   4680\r\n" +
            $"   Icon            =   {icon}\r\n" +
            "   Begin VB.Image Image1 \r\n" +
            $"      DragIcon        =   {dragIcon}\r\n" +
            $"      MouseIcon       =   {mouseIcon}\r\n" +
            $"      Picture         =   {first}\r\n" +
            "   End\r\n" +
            "   Begin VB.Image Image2 \r\n" +
            $"      Picture         =   {second}\r\n" +
            "   End\r\n" +
            "   Begin VB.Image Image3 \r\n" +
            "   End\r\n" +
            "   Begin VB.Image Image4 \r\n" +
            $"      Picture         =   {bitmap}\r\n" +
            "   End\r\n" +
            "   Begin VB.Image Image5 \r\n" +
            $"      Picture         =   {refused}\r\n" +
            "   End\r\n" +
            "   Begin VB.PictureBox Picture1 \r\n" +
            "      AutoRedraw      =   -1  'True\r\n" +
            "      BackColor       =   &H00808080&\r\n" +
            "      BorderStyle     =   0  'None\r\n" +
            "      Height          =   1500\r\n" +
            "      ScaleMode       =   3  'Pixel\r\n" +
            "      TabIndex        =   0\r\n" +
            "      Width           =   1500\r\n" +
            "   End\r\n" +
            "   Begin VB.TextBox Text1 \r\n" +
            "      TabIndex        =   1\r\n" +
            "   End\r\n" +
            "   Begin VB.ListBox List1 \r\n" +
            "      TabIndex        =   2\r\n" +
            "   End\r\n" +
            "   Begin MSComctlLib.ImageList ImageList1 \r\n" +
            "      BeginProperty Images {2C247F25-8591-11D1-B16A-00C0F0283628} \r\n" +
            "         NumListImages   =   1\r\n" +
            "         BeginProperty ListImage1 {2C247F27-8591-11D1-B16A-00C0F0283628} \r\n" +
            $"            Picture         =   {listed}\r\n" +
            "            Key             =   \"open\"\r\n" +
            "         EndProperty\r\n" +
            "      EndProperty\r\n" +
            "   End\r\n" +
            "End\r\n" +
            "Attribute VB_Name = \"Form1\"\r\n";
        return new FormDefinition("Form1", companion.ToArray()) { Kind = FormDesignerKind.VisualBasic6, Caption = "Form1", DesignerText = designer };
    }

    // adds a picture property's record to a .frx, and answers how a designer cites it.
    private static string Picture(MemoryStream companion, byte[] file)
    {
        var at = companion.Length;
        companion.Write(TestPictureFiles.FrxRecord(file));
        return $"\"Form1.frx\":{at:X4}";
    }

    // the record of a picture an ActiveX control saved, an ImageList's: as a property's, with the class of a StdPicture before the signature.
    private static string ListImage(MemoryStream companion, byte[] file)
    {
        var at = companion.Length;
        Write(companion, file.Length + 24);
        companion.Write(new Guid("0BE35204-8F91-11CE-9DE3-00AA004BB851").ToByteArray());
        Write(companion, 0x0000746C);
        Write(companion, file.Length);
        companion.Write(file);
        return $"\"Form1.frx\":{at:X4}";
    }

    private static void Write(MemoryStream companion, int value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        companion.Write(bytes);
    }

    private static void OnForm(FormDesignerKind kind, Action<RDFormsFormHost, object> test)
    {
        var host = new RDFormsFormHost(new RDFormsAutomationServer(RDFormsPlatform.Headless, ProgramCoercion.Of));
        var form = host.Create(Definition(kind));
        try
        {
            test(host, form);
        }
        finally
        {
            host.Destroy(form);
        }
    }

    private static object? Invoke(RDFormsFormHost host, object target, string member, AutomationInvocation invocation, params object?[] arguments)
        => host.Server.Invoke(target, member, invocation, arguments, new bool[arguments.Length], CultureInfo.InvariantCulture);

    private static object? Get(RDFormsFormHost host, object target, string member, params object?[] arguments)
        => Invoke(host, target, member, AutomationInvocation.Get, arguments);

    private static void Set(RDFormsFormHost host, object target, string member, object? value) => Invoke(host, target, member, AutomationInvocation.Set, value);

    // a control of the form by its name, or the form itself by none.
    private static object Control(RDFormsFormHost host, object form, string name) => name.Length == 0 ? form : Get(host, form, name)!;

    private static object PictureOf(RDFormsFormHost host, object form, string control, string property = "Picture")
        => Get(host, Control(host, form, control), property)!;

    private static string? TextOf(object? value) => Convert.ToString(value, CultureInfo.InvariantCulture);

    private static int ErrorOf(Action call) => Assert.ThrowsExactly<AutomationException>(call).HResult;

    // CA1416: reading a wrapper's object asks nothing of COM, whatever the platform.
#pragma warning disable CA1416
    private static bool IsNothing(object? value) => value is DispatchWrapper { WrappedObject: null };
#pragma warning restore CA1416

    private static SessionObjectReference ProgramsPicture(byte[] bytes, string name = "picture", ISessionObjectHost? session = null)
        => new(name, session ?? Substitute.For<ISessionObjectHost>()) { Picture = new SessionPicture(bytes, 0, 0, IsNew: false) };

    [TestMethod]
    [DataRow(FormDesignerKind.VisualBasic6, "Image1", "Picture", false, DisplayName = "VB6: an Image's Picture")]
    [DataRow(FormDesignerKind.VisualBasic6, "", "Icon", true, DisplayName = "VB6: the form's Icon")]
    [DataRow(FormDesignerKind.VisualBasic6, "Image1", "MouseIcon", true, DisplayName = "VB6: a MouseIcon")]
    [DataRow(FormDesignerKind.VisualBasic6, "Image1", "DragIcon", true, DisplayName = "VB6: a DragIcon")]
    [DataRow(FormDesignerKind.RDForms, "Image1", "Picture", false, DisplayName = "RDForms: an Image's Picture")]
    [DataRow(FormDesignerKind.RDForms, "", "Icon", true, DisplayName = "RDForms: the form's Icon")]
    [DataRow(FormDesignerKind.RDForms, "Image1", "MouseIcon", true, DisplayName = "RDForms: a MouseIcon")]
    [DataRow(FormDesignerKind.RDForms, "Image1", "DragIcon", true, DisplayName = "RDForms: a DragIcon")]
    public void APictureOfTheFormsFile_IsReadAsAPicture(FormDesignerKind kind, string control, string property, bool isIcon) => OnForm(kind, (host, form) =>
    {
        _ = StdPictureObject.TryLoad(isIcon ? Icon : Gif, 0, 0, () => 1, out var file);

        var picture = PictureOf(host, form, control, property);

        Assert.AreEqual(TextOf(file!.Type), TextOf(Get(host, picture, "Type")));
        Assert.AreEqual(TextOf(file.Width), TextOf(Get(host, picture, "Width")));
        Assert.AreEqual(TextOf(file.Height), TextOf(Get(host, picture, "Height")));
        Assert.AreNotEqual("0", TextOf(Get(host, picture, "Handle")));
    });

    // a form whose picture is not there is made all the same, and the property reads as one that was not set.
    [TestMethod]
    public void APictureNamedByItsPath_IsTheOneTheDefinitionGives_AndOneItDoesNotGiveIsNothing()
    {
        var document =
            "<Form xmlns=\"https://rubberduckvba.ca/schemas/2026.1/rdforms\" Name=\"Form1\" Width=\"200\" Height=\"200\" Icon=\"assets/none.ico\">\n" +
            "  <Image Name=\"Image1\" Picture=\"assets/logo.gif\" />\n" +
            "  <Image Name=\"Image2\" Picture=\"assets/none.gif\" />\n" +
            "</Form>\n";
        var host = new RDFormsFormHost(new RDFormsAutomationServer(RDFormsPlatform.Headless, ProgramCoercion.Of));
        var form = host.Create(new FormDefinition("Form1", ReadOnlyMemory<byte>.Empty)
        {
            Kind = FormDesignerKind.RDForms,
            DesignerText = document,
            Pictures = [new FormPicture("assets/logo.gif", Gif)],
        });
        try
        {
            _ = StdPictureObject.TryLoad(Gif, 0, 0, () => 1, out var file);

            Assert.AreEqual(TextOf(file!.Width), TextOf(Get(host, PictureOf(host, form, "Image1"), "Width")));
            Assert.IsTrue(IsNothing(PictureOf(host, form, "Image2")));
            Assert.IsTrue(IsNothing(PictureOf(host, form, "", "Icon")));
        }
        finally
        {
            host.Destroy(form);
        }
    }

    [TestMethod]
    [DataRow(FormDesignerKind.VisualBasic6)]
    [DataRow(FormDesignerKind.RDForms)]
    public void APictureOfTheFormsFile_IsOneObject_AndEachControlHasItsOwn(FormDesignerKind kind) => OnForm(kind, (host, form) =>
    {
        var (first, second) = (PictureOf(host, form, "Image1"), PictureOf(host, form, "Image2"));

        Assert.AreSame(first, PictureOf(host, form, "Image1"));
        Assert.AreNotSame(first, second);
        Assert.AreNotEqual(TextOf(Get(host, first, "Handle")), TextOf(Get(host, second, "Handle")));

        // the session's own pictures count their handles from 1: the form host's start far from them.
        Assert.IsGreaterThanOrEqualTo(0x40000000L, Convert.ToInt64(Get(host, first, "Handle"), CultureInfo.InvariantCulture));
    });

    [TestMethod]
    [DataRow(FormDesignerKind.VisualBasic6, AutomationInvocation.Set)]
    [DataRow(FormDesignerKind.VisualBasic6, AutomationInvocation.Let)]
    [DataRow(FormDesignerKind.RDForms, AutomationInvocation.Set)]
    [DataRow(FormDesignerKind.RDForms, AutomationInvocation.Let)]
    public void APictureOfTheFormsFile_GivenToAnotherControl_IsTheSameObjectThere(FormDesignerKind kind, AutomationInvocation invocation)
        => OnForm(kind, (host, form) =>
        {
            var picture = PictureOf(host, form, "Image1");

            _ = Invoke(host, Control(host, form, "Image3"), "Picture", invocation, picture);

            Assert.AreSame(picture, PictureOf(host, form, "Image3"));
            Assert.AreSame(picture, PictureOf(host, form, "Image1"));

            // another picture on the first control leaves the second's.
            Set(host, Control(host, form, "Image1"), "Picture", PictureOf(host, form, "Image2"));
            Assert.AreSame(picture, PictureOf(host, form, "Image3"));
        });

    [TestMethod]
    [DataRow(FormDesignerKind.VisualBasic6)]
    [DataRow(FormDesignerKind.RDForms)]
    public void APicture_OutlivesNothing_AndItsForm(FormDesignerKind kind) => OnForm(kind, (host, form) =>
    {
        var picture = PictureOf(host, form, "Image1");
        var width = TextOf(Get(host, picture, "Width"));

        Set(host, Control(host, form, "Image1"), "Picture", NothingGiven);
        Assert.AreEqual(width, TextOf(Get(host, picture, "Width")));

        host.Destroy(form);
        Assert.AreEqual(width, TextOf(Get(host, picture, "Width")));
    });

    // what a program's Set x = Nothing gives a server.
#pragma warning disable CA1416
    private static object NothingGiven => new DispatchWrapper(null);
#pragma warning restore CA1416

    [TestMethod]
    [DataRow("Picture1", "Picture", false, DisplayName = "a PictureBox, never set")]
    [DataRow("Picture1", "Picture", true, DisplayName = "a PictureBox, set to Nothing")]
    [DataRow("", "Picture", false, DisplayName = "the form, never set")]
    [DataRow("", "Picture", true, DisplayName = "the form, set to Nothing")]
    [DataRow("Image3", "MouseIcon", false, DisplayName = "a MouseIcon, never set")]
    [DataRow("Image3", "MouseIcon", true, DisplayName = "a MouseIcon, set to Nothing")]
    public void AVisualBasicPropertyWithNoPicture_IsAnEmptyPicture(string control, string property, bool setToNothing)
        => OnForm(FormDesignerKind.VisualBasic6, (host, form) =>
        {
            var target = Control(host, form, control);
            if (setToNothing)
            {
                Set(host, target, property, PictureOf(host, form, "Image1", property));
                Set(host, target, property, NothingGiven);
            }

            var picture = Get(host, target, property)!;

            Assert.IsFalse(IsNothing(picture));
            Assert.AreEqual("0", TextOf(Get(host, picture, "Type")));
            Assert.AreEqual("0", TextOf(Get(host, picture, "Handle")));
            Assert.AreSame(picture, Get(host, target, property));
        });

    [TestMethod]
    [DataRow("Image3", "Picture")]
    [DataRow("Image3", "MouseIcon")]
    [DataRow("Picture1", "Picture")]
    [DataRow("", "Picture")]
    public void AnRDFormsPropertyWithNoPicture_IsNothing(string control, string property) => OnForm(FormDesignerKind.RDForms, (host, form) =>
        Assert.IsTrue(IsNothing(Get(host, Control(host, form, control), property))));

    [TestMethod]
    [DataRow(FormDesignerKind.VisualBasic6, false, DisplayName = "VB6: over the program's own icon")]
    [DataRow(FormDesignerKind.VisualBasic6, true, DisplayName = "VB6: over the file's")]
    [DataRow(FormDesignerKind.RDForms, false, DisplayName = "RDForms: over the program's own icon")]
    [DataRow(FormDesignerKind.RDForms, true, DisplayName = "RDForms: over the file's")]
    public void ARefusedPicture_LeavesTheOneBefore(FormDesignerKind kind, bool ofTheFile) => OnForm(kind, (host, form) =>
    {
        var session = Substitute.For<ISessionObjectHost>();
        var image = Control(host, form, "Image1");
        object before = ofTheFile ? Get(host, image, "MouseIcon")! : ProgramsPicture(Icon, "icon", session);
        if (!ofTheFile)
        {
            Set(host, image, "MouseIcon", before);
        }

        Assert.AreEqual(InvalidProperty, ErrorOf(() => Set(host, image, "MouseIcon", ProgramsPicture(Bitmap, "bitmap", session))));

        Assert.AreSame(before, Get(host, image, "MouseIcon"));
        session.Received(1).Release("bitmap", 1);
        session.DidNotReceive().Release("icon", Arg.Any<int>());
    });

    [TestMethod]
    [DoNotParallelize]
    [DataRow(FormDesignerKind.VisualBasic6, "Change")]
    [DataRow(FormDesignerKind.RDForms, "Changed")]
    public void APictureBoxsChange_ReadsTheProgramsOwnPicture(FormDesignerKind kind, string raised) => OnForm(kind, (host, form) =>
    {
        var box = Control(host, form, "Picture1");
        var given = ProgramsPicture(Gif);
        var sink = new Reading(() => Get(host, box, "Picture"));
        host.Server.Advise(box, sink);
        host.Show(form, modal: false);
        host.DoEvents();

        Set(host, box, "Picture", given);
        host.DoEvents();

        CollectionAssert.Contains(sink.Raised, raised);
        Assert.AreSame(given, sink.Read);
    });

    // what a handler of an event reads while it runs.
    private sealed class Reading(Func<object?> read) : IAutomationEventSink
    {
        public List<string> Raised { get; } = [];

        public object? Read { get; private set; }

        public void OnEvent(AutomationEvent raised)
        {
            Raised.Add(raised.Name);
            Read = read();
        }
    }

    [TestMethod]
    [DataRow(FormDesignerKind.VisualBasic6, false, DisplayName = "VB6: the program's empty picture, as LoadPicture() gives")]
    [DataRow(FormDesignerKind.VisualBasic6, true, DisplayName = "VB6: the picture of an Image that has none")]
    [DataRow(FormDesignerKind.RDForms, false, DisplayName = "RDForms: the program's empty picture")]
    public void AnItemGivenAnEmptyPicture_ReadsNothing(FormDesignerKind kind, bool ofAnImage) => OnForm(kind, (host, form) =>
    {
        var list = Control(host, form, "List1");
        _ = Invoke(host, list, "AddItem", AutomationInvocation.Method, "a");
        _ = Invoke(host, list, "ItemIcon", AutomationInvocation.Set, 0, PictureOf(host, form, "Image1"));
        var empty = ofAnImage ? PictureOf(host, form, "Image3") : ProgramsPicture([]);

        _ = Invoke(host, list, "ItemIcon", AutomationInvocation.Set, 0, empty);

        Assert.IsTrue(IsNothing(Get(host, list, "ItemIcon", 0)));
    });

    [TestMethod]
    [DataRow(FormDesignerKind.VisualBasic6)]
    [DataRow(FormDesignerKind.RDForms)]
    public void APicturesPalette_IsReadAndAssigned_AndRefusedForAnIcon(FormDesignerKind kind) => OnForm(kind, (host, form) =>
    {
        // what MS-VBA raises for hPal on a picture with no palette (E_FAIL).
        const int noPalette = unchecked((int)0x80004005);
        var (bitmap, icon) = (PictureOf(host, form, "Image1"), PictureOf(host, form, "Image1", "MouseIcon"));
        Assert.AreEqual("0", TextOf(Get(host, bitmap, "hPal")));

        _ = Invoke(host, bitmap, "hPal", AutomationInvocation.Let, 5);

        Assert.AreEqual("5", TextOf(Get(host, bitmap, "hPal")));
        Assert.AreEqual(noPalette, ErrorOf(() => Get(host, icon, "hPal")));
        Assert.AreEqual(noPalette, ErrorOf(() => Invoke(host, icon, "hPal", AutomationInvocation.Let, 5)));
    });

    [TestMethod]
    [DataRow("StdPicture", true)]
    [DataRow("Picture", true)]
    [DataRow("IPicture", false)]
    public void APictureOfTheFormsFile_IsOfStdolesPictureClasses(string className, bool expected) => OnForm(FormDesignerKind.VisualBasic6, (host, form) =>
        Assert.AreEqual(expected, host.Server.IsInstanceOf(PictureOf(host, form, "Image1"), "stdole", className)));

    [TestMethod]
    public void AnImageListsPicture_OfTheFile_IsReadAndGivenToAnImage() => OnForm(FormDesignerKind.VisualBasic6, (host, form) =>
    {
        var images = Get(host, Control(host, form, "ImageList1"), "ListImages")!;
        var picture = Get(host, Get(host, images, "Item", "open")!, "Picture")!;
        var width = TextOf(Get(host, picture, "Width"));

        Assert.AreSame(picture, Get(host, Get(host, images, "Item", 0)!, "Picture"));
        Set(host, Control(host, form, "Image3"), "Picture", picture);
        Assert.AreSame(picture, PictureOf(host, form, "Image3"));

        _ = Invoke(host, images, "Remove", AutomationInvocation.Method, "open");
        Assert.AreNotEqual("0", width);
        Assert.AreEqual(width, TextOf(Get(host, picture, "Width")));
    });

    [TestMethod]
    [DoNotParallelize]
    public void PaintPicture_DrawsAPictureOfTheFile_AndRefusesAnEmptyOne() => OnForm(FormDesignerKind.VisualBasic6, (host, form) =>
    {
        var box = Control(host, form, "Picture1");
        host.Show(form, modal: false);
        host.DoEvents();
        var point = () => TextOf(Get(host, box, "Point", 1f, 1f));
        Assert.AreEqual(TextOf(Grey), point());

        _ = Invoke(host, box, "PaintPicture", AutomationInvocation.Method, PictureOf(host, form, "Image4"), 0f, 0f);

        // the color of the bitmap's own pixel there, as TestPictureFiles writes it.
        Assert.AreEqual(TextOf(0x636A71), point());
        var empty = PictureOf(host, form, "Image3");
        Assert.AreEqual(InvalidPicture, ErrorOf(() => Invoke(host, box, "PaintPicture", AutomationInvocation.Method, empty, 0f, 0f)));
    });

    [TestMethod]
    [DataRow(FormDesignerKind.VisualBasic6)]
    [DataRow(FormDesignerKind.RDForms)]
    public void APicturesValue_IsItsHandle(FormDesignerKind kind) => OnForm(kind, (host, form) =>
    {
        var (picture, text) = (PictureOf(host, form, "Image1"), Control(host, form, "Text1"));

        _ = Invoke(host, text, "Tag", AutomationInvocation.Let, picture);

        Assert.AreEqual(TextOf(Get(host, picture, "Handle")), TextOf(Get(host, text, "Tag")));
    });

    [TestMethod]
    public void APictureTheHeaderReaderRefuses_IsStillGivenToAnotherControl() => OnForm(FormDesignerKind.VisualBasic6, (host, form) =>
    {
        var picture = PictureOf(host, form, "Image5");

        Set(host, Control(host, form, "Image3"), "Picture", picture);

        Assert.AreSame(picture, PictureOf(host, form, "Image3"));
        Assert.AreEqual(InvalidPicture, ErrorOf(() => Get(host, picture, "Width")));
    });

    [TestMethod]
    [DataRow(FormDesignerKind.VisualBasic6)]
    [DataRow(FormDesignerKind.RDForms)]
    public void APictureOfAFormsFile_NeverCallsTheSession(FormDesignerKind kind) => OnForm(kind, (host, form) =>
    {
        var session = Substitute.For<ISessionObjectHost>();
        var second = Control(host, form, "Image2");
        Set(host, second, "Picture", ProgramsPicture(Gif, session: session));

        var picture = PictureOf(host, form, "Image1");
        _ = Get(host, picture, "Handle");
        Set(host, second, "Picture", picture);

        session.DidNotReceiveWithAnyArgs().Invoke(default!);
        session.Received(1).Release("picture", 1);
    });
}
