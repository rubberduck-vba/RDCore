using NSubstitute;
using RDCore.External.Automation;
using RDCore.External.Forms.RDForms;
using RDCore.Forms.Model;
using RDCore.Forms.Xaml;
using RDCore.SDK.Workspace.Forms;
using System.Globalization;
using System.Runtime.InteropServices;

namespace RDCore.Tests.External;

/// <summary>
/// The fonts the Font properties of RDForms components hand out: what a change through one makes each component that holds it draw. A font of the program's
/// (<c>New StdFont</c>) is the session's: the components draw the values it crossed with, and those it holds once it changed, and its members are the
/// session's.
/// </summary>
[TestClass]
public sealed class RDFormsFontsTests
{
    private const string Program = "font 7";

    private static readonly SessionFont Arial = new("Arial", IsNamed: true, 12m, 700, 0, Italic: false, Underline: false, Strikethrough: false);

    private static ComponentInstance Label(string name) => new(ComponentClasses.Label, name);

    private static void Assign(RDFormsFont font, string member, object value)
        => _ = RDFormsFontMembers.Invoke(font, member, AutomationInvocation.Let, [value], ProgramCoercion.Of(RDCore.SDK.Runtime.RegionalSettings.Default));

    private static SessionObjectReference ProgramFont(ISessionObjectHost host) => new(Program, host) { Font = Arial };

    [TestMethod]
    public void AChangeThroughTheFont_IsWhatTheComponentDraws()
    {
        var label = Label("Label1");
        var fonts = new RDFormsFonts();
        var font = fonts.FontOf(label, Properties.Font);

        Assign(font, "Bold", true);
        Assign(font, "Name", "Arial");
        Assign(font, "Size", 14m);

        var drawn = label.Get(Properties.Font);
        Assert.AreEqual(("Arial", 14.25, FormFont.BoldWeight), (drawn.Name, drawn.Size, drawn.Weight));
        Assert.AreSame(font, fonts.FontOf(label, Properties.Font));
    }

    [TestMethod]
    public void AFontShared_IsDrawnByEachComponent_AndTheOneLetGoOfChangesNoMore()
    {
        var first = Label("Label1");
        var second = Label("Label2");
        var fonts = new RDFormsFonts();
        var own = fonts.FontOf(second, Properties.Font);
        var shared = fonts.FontOf(first, Properties.Font);

        fonts.Share(second, Properties.Font, shared);
        Assign(shared, "Italic", true);
        Assign(own, "Underline", true);

        Assert.IsTrue(first.Get(Properties.Font).Italic);
        Assert.IsTrue(second.Get(Properties.Font).Italic);
        Assert.IsFalse(second.Get(Properties.Font).Underline);
        Assert.AreSame(shared, fonts.FontOf(second, Properties.Font));
    }

    [TestMethod]
    public void AFontOfTheProgramsSetToTwoComponents_IsOneFont_ThatHoldsOneCrossing_AndIsDrawnByBothAsItChanges()
    {
        var host = Substitute.For<ISessionObjectHost>();
        var first = Label("Label1");
        var second = Label("Label2");
        var fonts = new RDFormsFonts();

        fonts.Share(first, Properties.Font, ProgramFont(host), Arial);
        fonts.Share(second, Properties.Font, ProgramFont(host), Arial);
        fonts.Changed(ProgramFont(host) with { Font = Arial with { Italic = true } });

        var font = fonts.FontOf(first, Properties.Font);
        Assert.AreSame(font, fonts.FontOf(second, Properties.Font));
        Assert.AreEqual(Program, font.Program?.SessionObject);
        Assert.AreEqual(("Arial", 12d, FormFont.BoldWeight, true), (first.Get(Properties.Font).Name, first.Get(Properties.Font).Size,
            first.Get(Properties.Font).Weight, first.Get(Properties.Font).Italic));
        Assert.IsTrue(second.Get(Properties.Font).Italic);
        host.Received(1).Release(Program, 1);
    }

    [TestMethod]
    public void AFontOfTheProgramsThatNoComponentHolds_OrWhoseFormIsGone_IsLetGoOf_AndDrawnNoMore()
    {
        var host = Substitute.For<ISessionObjectHost>();
        var first = Label("Label1");
        var second = Label("Label2");
        var fonts = new RDFormsFonts();

        fonts.Share(first, Properties.Font, ProgramFont(host), Arial);
        fonts.Share(first, Properties.Font, fonts.FontOf(second, Properties.Font));
        host.Received(1).Release(Program, 1);

        fonts.Share(second, Properties.Font, ProgramFont(host), Arial);
        fonts.ReleaseAll();
        host.Received(2).Release(Program, 1);

        fonts.Changed(ProgramFont(host) with { Font = Arial with { Underline = true } });
        Assert.IsFalse(second.Get(Properties.Font).Underline);
    }

    [TestMethod]
    public void AMemberOfAFontOfTheProgramsIs_TheSessionFontsMember()
    {
        var host = Substitute.For<ISessionObjectHost>();
        host.Invoke(Arg.Is<SessionObjectCall>(call => call.Invocation == AutomationInvocation.Get)).Returns("Arial");
        var label = Label("Label1");
        var fonts = new RDFormsFonts();
        fonts.Share(label, Properties.Font, ProgramFont(host), Arial);
        var font = fonts.FontOf(label, Properties.Font);

        Assign(font, "Italic", true);
        var name = RDFormsFontMembers.Invoke(font, "[DISPID=0]", AutomationInvocation.Get, [], ProgramCoercion.Of(RDCore.SDK.Runtime.RegionalSettings.Default));

        host.Received(1).Invoke(Arg.Is<SessionObjectCall>(call => call.SessionObject == Program && call.Name == "Italic"
            && call.Invocation == AutomationInvocation.Let && call.Arguments.SequenceEqual(new object?[] { true }) && call.IsSynchronous));
        Assert.AreEqual("Arial", name);
        Assert.IsFalse(label.Get(Properties.Font).Italic, "what is drawn is what the session says the font holds once it changed");
    }

    // CS0618: a Currency is a CurrencyWrapper, as a server gives one.
#pragma warning disable CS0618
    [TestMethod]
    public void ASize_IsGivenAsACurrency_ByAComponentsOwnFont_AndByAFontOfTheProgram()
    {
        var host = Substitute.For<ISessionObjectHost>();
        host.Invoke(Arg.Is<SessionObjectCall>(call => call.Name == "Size")).Returns(new CurrencyWrapper(9.75m));
        var own = Label("Label1");
        var shared = Label("Label2");
        var fonts = new RDFormsFonts();
        fonts.Share(shared, Properties.Font, ProgramFont(host), Arial);
        Assign(fonts.FontOf(own, Properties.Font), "Size", 12m);

        Assert.AreEqual(12m, Assert.IsInstanceOfType<CurrencyWrapper>(SizeOf(fonts.FontOf(own, Properties.Font))).WrappedObject);
        Assert.AreEqual(9.75m, Assert.IsInstanceOfType<CurrencyWrapper>(SizeOf(fonts.FontOf(shared, Properties.Font))).WrappedObject);

        static object? SizeOf(RDFormsFont font) => RDFormsFontMembers.Invoke(font, "Size", AutomationInvocation.Get, [], ProgramCoercion.Of(RDCore.SDK.Runtime.RegionalSettings.Default));
    }
#pragma warning restore CS0618

    // a form in the format 2026.1, in Tahoma, with Label1 and Label2, which set no font.
    private static (ComponentInstance Root, ComponentInstance First, ComponentInstance Second) FormOf2026()
    {
        var root = FormXaml.Read($"<Form xmlns=\"{FormXaml.Namespace2026_1}\" Name=\"Form1\"><Label Name=\"Label1\" /><Label Name=\"Label2\" /></Form>").Form!.Root;
        _ = root.Set(Properties.Font, new FormFont("Tahoma", 9.75));
        return (root, root.Contents[0], root.Contents[1]);
    }

    private static object? Read(RDFormsFont font, string member)
        => RDFormsFontMembers.Invoke(font, member, AutomationInvocation.Get, [], CultureInfo.InvariantCulture);

    [TestMethod]
    [DataRow("Bold", true)]
    [DataRow("Weight", 700)]
    public void AMemberOfAFontAssigned_IsTheControlsOwn_AndTheRestFollowsTheForm_InAFontKeptFromBeforeToo(string member, object value)
    {
        var (root, label, _) = FormOf2026();
        var fonts = new RDFormsFonts();
        var kept = fonts.FontOf(label, Properties.Font);

        Assign(kept, member, value);
        Assign(fonts.FontOf(root, Properties.Font), "Size", 12m);
        Assign(fonts.FontOf(root, Properties.Font), "Name", "Arial");

        Assert.AreEqual(FormFontParts.All & ~FormFontParts.Weight, label.InheritedParts(Properties.Font));
        Assert.AreEqual(new FormFont("Arial", 12, FormFont.BoldWeight), label.Get(Properties.Font));
        Assert.AreEqual(("Arial", 12m, true), (Read(kept, "Name"), (decimal)RDFormsValues.LetCoerced(Read(kept, "Size"), typeof(decimal), CultureInfo.InvariantCulture)!, Read(kept, "Bold")));
        Assert.AreSame(kept, fonts.FontOf(label, Properties.Font));
    }

    [TestMethod]
    public void AMemberAssignedTheValueItHas_IsTheControlsOwnAllTheSame()
    {
        var (root, label, _) = FormOf2026();
        var fonts = new RDFormsFonts();

        Assign(fonts.FontOf(label, Properties.Font), "Italic", false);
        Assign(fonts.FontOf(root, Properties.Font), "Italic", true);

        Assert.IsFalse(label.Get(Properties.Font).Italic);
        Assert.AreEqual(FormFontParts.All & ~FormFontParts.Italic, label.InheritedParts(Properties.Font));
    }

    // the form's size, 9.75, and then one of the label's own, which a new name draws again.
    [TestMethod]
    public void ANameAssigned_LeavesASizeToTheForm_AndDrawsOneOfItsOwnAgain()
    {
        var (root, label, other) = FormOf2026();
        var fonts = new RDFormsFonts();

        Assign(fonts.FontOf(label, Properties.Font), "Name", "Arial");
        Assign(fonts.FontOf(other, Properties.Font), "Size", 9m);
        Assign(fonts.FontOf(other, Properties.Font), "Name", "MS Sans Serif");
        _ = root.Set(Properties.Font, new FormFont("Courier New", 18));

        Assert.AreEqual(new FormFont("Arial", 18), label.Get(Properties.Font));
        Assert.AreEqual(new FormFont("MS Sans Serif", 8.25), other.Get(Properties.Font));
    }

    // Set Label2.Font = Label1.Font: one font, which Label1 has from the form and Label2 has as its own. Set Label1.Font = Label1.Font makes it Label1's own.
    [TestMethod]
    public void AFontSet_IsTheControlsOwnInEveryPart_AndIsStillOneFont()
    {
        var (root, first, second) = FormOf2026();
        var fonts = new RDFormsFonts();
        var font = fonts.FontOf(first, Properties.Font);

        fonts.Share(second, Properties.Font, font);
        Assert.AreEqual(FormFontParts.None, second.InheritedParts(Properties.Font));
        _ = root.Set(Properties.Font, new FormFont("Arial", 12));
        Assert.AreEqual((new FormFont("Arial", 12), new FormFont("Arial", 12)), (first.Get(Properties.Font), second.Get(Properties.Font)));

        fonts.Share(first, Properties.Font, font);
        _ = root.Set(Properties.Font, new FormFont("Tahoma", 9));
        Assert.AreEqual((new FormFont("Arial", 12), FormFontParts.None), (first.Get(Properties.Font), first.InheritedParts(Properties.Font)));
        Assert.AreEqual("Arial", Read(font, "Name"));
    }

    // Form1, with Text1, a TextBox in the form's font.
    private const string Designer =
        "VERSION 5.00\r\n" +
        "Begin VB.Form Form1 \r\n" +
        "   Caption         =   \"Form1\"\r\n" +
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

    [TestMethod]
    public void AChangeToldToTheServer_IsDrawnByTheFormsControl_WhichReadsBackTheProgramsFont_UntilTheFormIsGone()
    {
        var host = Substitute.For<ISessionObjectHost>();
        var forms = new RDFormsFormHost(new RDFormsAutomationServer(RDFormsPlatform.Headless, ProgramCoercion.Of));
        var form = forms.Create(new RDCore.External.Forms.FormDefinition("Form1", ReadOnlyMemory<byte>.Empty)
        {
            Kind = FormDesignerKind.VisualBasic6,
            Caption = "Form1",
            DesignerText = Designer,
        });
        object? read;
        FormFont drawn;
        try
        {
            var text = forms.Server.Invoke(form, "Text1", AutomationInvocation.Get, [], [], CultureInfo.InvariantCulture)!;
            _ = forms.Server.Invoke(text, "Font", AutomationInvocation.Set, [ProgramFont(host)], [false], CultureInfo.InvariantCulture);

            forms.Server.SessionObjectChanged(ProgramFont(host) with { Font = Arial with { Italic = true } });

            read = forms.Server.Invoke(text, "Font", AutomationInvocation.Get, [], [], CultureInfo.InvariantCulture);
            drawn = RDFormsUI.Run(forms.Server.Program, () => RDFormsAutomationServer.HandleOf(text).Component.Get(Properties.Font));
            host.DidNotReceive().Release(Program, Arg.Any<int>());
        }
        finally
        {
            forms.Destroy(form);
        }

        Assert.AreEqual(Program, (read as SessionObjectReference)?.SessionObject);
        Assert.AreEqual(("Arial", true), (drawn.Name, drawn.Italic));
        host.Received(1).Release(Program, 1);
    }
}
