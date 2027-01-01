using NSubstitute;
using RDCore.External.Automation;
using RDCore.External.Client;
using RDCore.External.Forms;
using RDCore.External.Forms.RDForms;
using RDCore.SDK.Workspace.Forms;
using RDCore.Tests.Runtime.Pictures;
using System.Globalization;

namespace RDCore.Tests.External;

/// <summary>
/// An object given to a text, number or Boolean property of an RDForms form's control stands for the value of its default member, as a COM server's
/// <c>VariantChangeType</c> reads it (MS-VBAL §5.5.1.2.13): another control, a font, or an object of the program's, whose <c>Property Get</c> runs once
/// and which the session is told is let go of once.
/// </summary>
[TestClass]
[TestCategory("External host")]
public sealed class RDFormsObjectValueTests
{
    private const int VisualBasicError = unchecked((int)0x800A0000);
    private const int TypeMismatch = unchecked((int)0x80020005);
    private const int MemberNotFound = unchecked((int)0x80020003);
    private const int Disconnected = unchecked((int)0x80010108);

    private const string Box = "box 1";

    private const string Designer =
        "VERSION 5.00\r\n" +
        "Begin VB.Form Form1 \r\n" +
        "   Caption         =   \"Form1\"\r\n" +
        "   ClientHeight    =   3195\r\n" +
        "   ClientWidth     =   4680\r\n" +
        "   Begin VB.TextBox Text1 \r\n" +
        "      TabIndex        =   0\r\n" +
        "      Tag             =   \"kept\"\r\n" +
        "      Text            =   \"one\"\r\n" +
        "   End\r\n" +
        "   Begin VB.TextBox Text2 \r\n" +
        "      TabIndex        =   1\r\n" +
        "      Text            =   \"1500\"\r\n" +
        "   End\r\n" +
        "   Begin VB.CheckBox Check1 \r\n" +
        "      TabIndex        =   2\r\n" +
        "   End\r\n" +
        "   Begin VB.CheckBox Check2 \r\n" +
        "      TabIndex        =   3\r\n" +
        "      Value           =   1  'Checked\r\n" +
        "   End\r\n" +
        "   Begin VB.Label Label1 \r\n" +
        "      Caption         =   \"a label\"\r\n" +
        "   End\r\n" +
        "   Begin VB.Image Image1 \r\n" +
        "   End\r\n" +
        "   Begin VB.PictureBox Picture1 \r\n" +
        "      TabIndex        =   4\r\n" +
        "   End\r\n" +
        "   Begin VB.ListBox List1 \r\n" +
        "      TabIndex        =   5\r\n" +
        "   End\r\n" +
        "End\r\n" +
        "Attribute VB_Name = \"Form1\"\r\n";

    private const string Document =
        "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"Form1\">\n" +
        "  <TextBox Name=\"TextBox1\" Text=\"one\" TabIndex=\"0\" />\n" +
        "  <TextBox Name=\"TextBox2\" Text=\"two\" TabIndex=\"1\" />\n" +
        "  <CheckBox Name=\"CheckBox1\" TabIndex=\"2\" />\n" +
        "  <ListBox Name=\"ListBox1\" TabIndex=\"3\" />\n" +
        "</Form>\n";

    private static object? Invoke(RDFormsFormHost host, object target, string member, AutomationInvocation invocation, params object?[] arguments)
        => host.Server.Invoke(target, member, invocation, arguments, new bool[arguments.Length], CultureInfo.InvariantCulture);

    private static object? Get(RDFormsFormHost host, object target, string member, params object?[] arguments)
        => Invoke(host, target, member, AutomationInvocation.Get, arguments);

    private static void Let(RDFormsFormHost host, object target, string member, object? value) => Invoke(host, target, member, AutomationInvocation.Let, value);

    private static string? TextOf(object? value) => Convert.ToString(value, CultureInfo.InvariantCulture);

    private static int ErrorOf(Action call) => Assert.ThrowsExactly<AutomationException>(call).HResult;

    // an object of the program's, whose default member answers what the test says.
    private static ISessionObjectHost Answering(Func<SessionObjectCall, object?> answer)
    {
        var session = Substitute.For<ISessionObjectHost>();
        session.Invoke(Arg.Any<SessionObjectCall>()).Returns(call => answer(call.Arg<SessionObjectCall>()));
        return session;
    }

    // the default member was read once, as a call the program waits for, and the object let go of once.
    private static void AssertReadOnce(ISessionObjectHost session)
    {
        session.ReceivedWithAnyArgs(1).Invoke(default!);
        session.Received(1).Invoke(Arg.Is<SessionObjectCall>(call => call.SessionObject == Box && call.Name == null && call.DispatchId == 0
            && call.Invocation == AutomationInvocation.Get && call.Arguments.Length == 0 && call.IsSynchronous));
        session.ReceivedWithAnyArgs(1).Release(default!, default);
        session.Received(1).Release(Box, 1);
    }

    private static FormDefinition Definition(FormDesignerKind kind) => new("Form1", ReadOnlyMemory<byte>.Empty)
    {
        Kind = kind, Caption = "Form1", DesignerText = kind == FormDesignerKind.VisualBasic6 ? Designer : Document,
    };

    private static void OnForm(Action<RDFormsFormHost, object> test, FormDesignerKind kind = FormDesignerKind.VisualBasic6)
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

    [TestMethod]
    [DataRow("Text1", "Tag", "Text2", "1500", DisplayName = "a TextBox's text, to a String")]
    [DataRow("Text1", "Text", "Text2", "1500", DisplayName = "a TextBox's text, to a member VB names otherwise than RDForms")]
    [DataRow("Text1", "Tag", "Label1", "a label", DisplayName = "a Label's caption")]
    [DataRow("Text1", "Width", "Text2", "1500", DisplayName = "a TextBox's text, to a Single")]
    [DataRow("Text1", "Enabled", "Check1", "False", DisplayName = "a CheckBox's value, to a Boolean")]
    [DataRow("Check1", "Value", "Check2", "1", DisplayName = "a CheckBox's value, to another's")]
    public void AControl_GivesItsDefaultMembersValue(string target, string member, string given, string expected) => OnForm((host, form) =>
    {
        var control = Get(host, form, target)!;

        Let(host, control, member, Get(host, form, given));

        Assert.AreEqual(expected, TextOf(Get(host, control, member)));
    });

    [TestMethod]
    public void AControlGivenToAnRDFormsForm_GivesItsValue() => OnForm((host, form) =>
    {
        var (text, box, list) = (Get(host, form, "TextBox2")!, Get(host, form, "CheckBox1")!, Get(host, form, "ListBox1")!);
        var other = Invoke(host, Get(host, form, "Controls")!, "Add", AutomationInvocation.Method, "RDForms.CheckBox", "Added")!;
        Let(host, other, "Value", true);
        _ = Invoke(host, list, "AddItem", AutomationInvocation.Method, text);
        var item = Get(host, Get(host, list, "Items")!, "Item", 0)!;

        Let(host, box, "Value", other);
        Let(host, item, "Tag", text);
        Let(host, other, "Name", Get(host, form, "TextBox1"));

        Assert.AreEqual(true, Get(host, box, "Value"), "a Variant property that holds a Boolean or Null");
        Assert.AreEqual("two", Get(host, item, "Text"), "a String argument");
        Assert.AreEqual("two", Get(host, item, "Tag"), "an item's String");
        Assert.AreEqual("one", Get(host, other, "Name"), "the name of a control the program added");
    }, FormDesignerKind.RDForms);

    [TestMethod]
    public void AFont_GivesItsName() => OnForm((host, form) =>
    {
        var text = Get(host, form, "Text1")!;
        var font = Get(host, text, "Font")!;
        Let(host, font, "Name", "Arial");

        Let(host, text, "Tag", font);
        Let(host, font, "Bold", Get(host, form, "Check2"));

        Assert.AreEqual("Arial", Get(host, text, "Tag"));
        Assert.AreEqual(true, Get(host, font, "Bold"), "a member of the font, given a CheckBox");
    });

    // every place a value is read more than once on its way: the Property Get of the program's runs once all the same.
    [TestMethod]
    [DataRow("Text1", "Tag", "boxed", "boxed", DisplayName = "a String")]
    [DataRow("Text1", "Text", "boxed", "boxed", DisplayName = "a member VB names otherwise")]
    [DataRow("Check1", "Value", "1", "1", DisplayName = "a CheckBox's Value, which VB6 numbers")]
    [DataRow("Image1", "Stretch", true, "True", DisplayName = "an Image's Stretch, which RDForms has as a size mode")]
    [DataRow("List1", "ListIndex", 0, "0", DisplayName = "a ListBox's ListIndex, an Integer in VB6 and a Long in RDForms")]
    [DataRow("Text1", "FontBold", true, "True", DisplayName = "a property of the control's font")]
    public void AnObjectOfThePrograms_IsReadOnce_AndLetGoOfOnce(string target, string member, object answer, string expected) => OnForm((host, form) =>
    {
        _ = Invoke(host, Get(host, form, "List1")!, "AddItem", AutomationInvocation.Method, "first");
        var control = Get(host, form, target)!;
        var session = Answering(_ => answer);

        Let(host, control, member, new SessionObjectReference(Box, session));

        Assert.AreEqual(expected, TextOf(Get(host, control, member)));
        AssertReadOnce(session);
    });

    // CurrentX of a form that is not shown reads 0, whatever it is assigned.
    [TestMethod]
    public void AnObjectGivenToCurrentX_OrToAStringArgument_IsReadOnce() => OnForm((host, form) =>
    {
        var (x, item) = (Answering(_ => 5), Answering(_ => "boxed"));
        var list = Get(host, form, "List1")!;

        Let(host, Get(host, form, "Picture1")!, "CurrentX", new SessionObjectReference(Box, x));
        _ = Invoke(host, list, "AddItem", AutomationInvocation.Method, new SessionObjectReference(Box, item));

        AssertReadOnce(x);
        AssertReadOnce(item);
        Assert.AreEqual("boxed", Get(host, list, "List", 0));
    });

    [TestMethod]
    [DataRow(MemberNotFound, TypeMismatch, DisplayName = "no default member: 13")]
    [DataRow(VisualBasicError | 449, TypeMismatch, DisplayName = "a default member that needs an index, a Collection's: 13")]
    [DataRow(VisualBasicError | 1000, VisualBasicError | 1000, DisplayName = "an error the Property Get raises is the assignment's")]
    public void AnObjectWithNoValueToGive_IsAnError_AndTheValueStays_AndTheObjectIsLetGoOf(int failure, int expected) => OnForm((host, form) =>
    {
        var text = Get(host, form, "Text1")!;
        var session = Answering(_ => throw new AutomationException(failure, "failed"));

        Assert.AreEqual(expected, ErrorOf(() => Let(host, text, "Tag", new SessionObjectReference(Box, session))));

        Assert.AreEqual("kept", Get(host, text, "Tag"));
        AssertReadOnce(session);
    });

    [TestMethod]
    public void AnObjectADefaultMemberReturns_IsReadInTurn_AndEachIsLetGoOfOnce() => OnForm((host, form) =>
    {
        var text = Get(host, form, "Text1")!;
        var label = Get(host, form, "Label1")!;
        ISessionObjectHost session = null!;
        session = Answering(call => call.SessionObject == Box ? new SessionObjectReference("box 2", session) : label);

        Let(host, text, "Tag", new SessionObjectReference(Box, session));

        Assert.AreEqual("a label", Get(host, text, "Tag"));
        session.ReceivedWithAnyArgs(2).Invoke(default!);
        session.Received(1).Release(Box, 1);
        session.Received(1).Release("box 2", 1);
    });

    [TestMethod]
    public void ADefaultMemberThatReturnsItsOwnObject_IsOutOfStackSpace_AndEveryHandOverIsAccountedFor() => OnForm((host, form) =>
    {
        var text = Get(host, form, "Text1")!;
        var (handedOver, letGoOf) = (1, 0);
        ISessionObjectHost session = null!;
        session = Answering(_ =>
        {
            handedOver++;
            return new SessionObjectReference(Box, session);
        });
        session.When(called => called.Release(Box, 1)).Do(_ => letGoOf++);

        Assert.AreEqual(VisualBasicError | 28, ErrorOf(() => Let(host, text, "Tag", new SessionObjectReference(Box, session))));

        Assert.AreEqual(handedOver, letGoOf);
    });

    // a PictureBox's default member is its Picture, which it still shows: the picture is read for its own default member, and not let go of.
    [TestMethod]
    public void APictureBox_GivesItsPicturesValue_AndKeepsThePicture() => OnForm((host, form) =>
    {
        var (text, box) = (Get(host, form, "Text1")!, Get(host, form, "Picture1")!);
        var session = Answering(_ => 77);
        var picture = new SessionObjectReference(Box, session) { Picture = new SessionPicture(TestPictureFiles.Gif(7, 5), 7, 5, IsNew: false) };
        _ = Invoke(host, box, "Picture", AutomationInvocation.Set, picture);

        Let(host, text, "Tag", box);

        Assert.AreEqual("77", Get(host, text, "Tag"));
        Assert.AreSame(picture, Get(host, box, "Picture"));
        session.DidNotReceiveWithAnyArgs().Release(default!, default);
    });

    // the program's Property Get unloads the form: the control it was read for is gone, and nothing is assigned to it.
    [TestMethod]
    public void APropertyGetThatDestroysTheForm_FailsTheAssignment() => OnForm((host, form) =>
    {
        var text = Get(host, form, "Text1")!;
        var session = Answering(_ =>
        {
            host.Destroy(form);
            return "boxed";
        });

        Assert.AreEqual(Disconnected, ErrorOf(() => Let(host, text, "Tag", new SessionObjectReference(Box, session))));

        AssertReadOnce(session);
    });

    // what takes an object is given the object, and a Set gives it: the default member is not read.
    [TestMethod]
    public void ASet_AndAnItemsValue_AreGivenTheObject_NotItsValue()
    {
        var session = Answering(_ => "boxed");
        var given = new SessionObjectReference(Box, session);
        OnForm((host, form) =>
        {
            var text = Get(host, form, "Text1")!;
            foreach (var set in new[] { given, Get(host, form, "Text2") })
            {
                Assert.AreEqual(TypeMismatch, ErrorOf(() => Invoke(host, text, "Tag", AutomationInvocation.Set, set)));
                Assert.AreEqual("kept", Get(host, text, "Tag"));
            }
        });
        OnForm((host, form) =>
        {
            var list = Get(host, form, "ListBox1")!;
            _ = Invoke(host, list, "AddItem", AutomationInvocation.Method, "first");
            var item = Get(host, Get(host, list, "Items")!, "Item", 0)!;
            Assert.AreEqual(VisualBasicError | 13, ErrorOf(() => Let(host, item, "Value", given)));
        }, FormDesignerKind.RDForms);

        session.DidNotReceiveWithAnyArgs().Invoke(default!);
    }

    // an object of the platform's servers, as a Recordset's Field: what its default member answers is what the test says.
    private static IAutomationServer Platform(Func<object, object?> valueOf)
    {
        var platform = Substitute.For<IAutomationServer>();
        platform.IsAvailable.Returns(true);
        platform.Invoke(Arg.Any<object>(), "[DISPID=0]", AutomationInvocation.Get, Arg.Any<object?[]>(), Arg.Any<bool[]>(), Arg.Any<CultureInfo>())
            .Returns(call => valueOf(call.ArgAt<object>(0)));
        return platform;
    }

    // a form of an external host, whose platform has servers of its own.
    private static void OnComposedForm(IAutomationServer platform, Action<IAutomationServer, object> test, FormDesignerKind kind = FormDesignerKind.VisualBasic6)
    {
        var (automation, forms) = RDFormsHosting.Compose(platform, UnavailableFormHost.Instance, ProgramCoercion.Of, new FormsOptions { Headless = true });
        var form = forms.Create(Definition(kind));
        try
        {
            test(automation, form);
        }
        finally
        {
            forms.Destroy(form);
        }
    }

    private static object? Call(IAutomationServer servers, object target, string member, AutomationInvocation invocation, params object?[] arguments)
        => servers.Invoke(target, member, invocation, arguments, new bool[arguments.Length], CultureInfo.InvariantCulture);

    [TestMethod]
    [DataRow(FormDesignerKind.VisualBasic6, "Text1", "Tag", "Ada", "Ada", DisplayName = "a String")]
    [DataRow(FormDesignerKind.VisualBasic6, "Text1", "Text", "Ada", "Ada", DisplayName = "a TextBox's Text")]
    [DataRow(FormDesignerKind.VisualBasic6, "Text1", "Width", 1500, "1500", DisplayName = "a Single")]
    [DataRow(FormDesignerKind.VisualBasic6, "Check1", "Value", 1, "1", DisplayName = "a VB6 CheckBox's Value")]
    [DataRow(FormDesignerKind.RDForms, "CheckBox1", "Value", true, "True", DisplayName = "an RDForms CheckBox's Value")]
    public void AnObjectOfAnotherServer_GivesItsDefaultMembersValue_AndIsNotLetGoOf(
        FormDesignerKind kind, string target, string member, object answer, string expected)
    {
        var platform = Platform(_ => answer);
        OnComposedForm(platform, (servers, form) =>
        {
            var control = Call(servers, form, target, AutomationInvocation.Get)!;

            _ = Call(servers, control, member, AutomationInvocation.Let, new object());

            Assert.AreEqual(expected, TextOf(Call(servers, control, member, AutomationInvocation.Get)));
        }, kind);

        platform.ReceivedWithAnyArgs(1).Invoke(default!, default!, default, default!, default!, default!);
        platform.DidNotReceiveWithAnyArgs().Release(default!);
    }

    [TestMethod]
    [DataRow(MemberNotFound, TypeMismatch, DisplayName = "no default member: 13")]
    [DataRow(unchecked((int)0x8002000E), TypeMismatch, DisplayName = "a default member that takes a key, a Dictionary's: 13")]
    [DataRow(unchecked((int)0x8002000F), TypeMismatch, DisplayName = "a default member that needs an index: 13")]
    [DataRow(VisualBasicError | 3021, VisualBasicError | 3021, DisplayName = "an error of the member's own keeps its number: a Field at the end of its Recordset")]
    public void AnObjectOfAnotherServer_WithNoValueToGive_IsAnError_AndTheValueStays(int failure, int expected)
        => OnComposedForm(Platform(_ => throw new AutomationException(failure, "failed")), (servers, form) =>
        {
            var text = Call(servers, form, "Text1", AutomationInvocation.Get)!;

            Assert.AreEqual(expected, ErrorOf(() => Call(servers, text, "Tag", AutomationInvocation.Let, new object())));

            Assert.AreEqual("kept", Call(servers, text, "Tag", AutomationInvocation.Get));
        });

    // the server's object the first one returned can be one the program holds as well, which a Release would take from it.
    [TestMethod]
    public void AnObjectOfAnotherServer_ThatReturnsAnother_IsReadInTurn_AndNeitherIsReleased()
    {
        var (first, second) = (new object(), new object());
        var platform = Platform(called => ReferenceEquals(called, first) ? second : "Ada");
        OnComposedForm(platform, (servers, form) =>
        {
            var text = Call(servers, form, "Text1", AutomationInvocation.Get)!;

            _ = Call(servers, text, "Tag", AutomationInvocation.Let, first);

            Assert.AreEqual("Ada", Call(servers, text, "Tag", AutomationInvocation.Get));
        });

        platform.DidNotReceiveWithAnyArgs().Release(default!);
    }

    [TestMethod]
    public void AnObject_WhereThePlatformHasNoServers_IsATypeMismatch()
        => OnComposedForm(UnavailableAutomationServer.Instance, (servers, form) =>
        {
            var text = Call(servers, form, "Text1", AutomationInvocation.Get)!;

            Assert.AreEqual(TypeMismatch, ErrorOf(() => Call(servers, text, "Tag", AutomationInvocation.Let, new object())));
        });

    // the program is across a pipe from both servers: the object crosses as its handle, and the form's side has the object itself.
    [TestMethod]
    public void AnObjectOfAnotherServer_GivenAcrossThePipe_GivesItsValue()
    {
        var field = new object();
        var platform = Platform(called => ReferenceEquals(called, field) ? "Ada" : null);
        platform.CreateObject(Arg.Any<string>()).Returns(field);
        var (automation, forms) = RDFormsHosting.Compose(platform, UnavailableFormHost.Instance, ProgramCoercion.Of, new FormsOptions { Headless = true });
        using var external = ExternalHosts.InThisProcess(automation, forms);
        var servers = new RemoteAutomationServer(external);
        var form = servers.Create(Definition(FormDesignerKind.VisualBasic6));
        try
        {
            var text = Call(servers, form, "Text1", AutomationInvocation.Get)!;

            _ = Call(servers, text, "Tag", AutomationInvocation.Let, servers.CreateObject("Rig.Field"));

            Assert.AreEqual("Ada", Call(servers, text, "Tag", AutomationInvocation.Get));
        }
        finally
        {
            servers.Destroy(form);
        }
    }
}
