using RDCore.External.Automation;
using RDCore.External.Forms;
using RDCore.External.Forms.RDForms;
using RDCore.SDK.Workspace.Forms;
using System.Globalization;

namespace RDCore.Tests.External;

/// <summary>
/// The members of a Visual Basic 6.0 form's controls whose values the RDForms model holds otherwise, reached as the code of a form that is not ported writes
/// them: an Image's <c>Stretch</c>, a CheckBox's <c>Value</c> and a ListBox's <c>Style</c>.
/// </summary>
[TestClass]
[TestCategory("External host")]
public sealed class VisualBasicFormLegacyMemberTests
{
    private const int VisualBasicError = unchecked((int)0x800A0000);
    private const int UnknownName = unchecked((int)0x80020006);
    private const int TypeMismatch = unchecked((int)0x80020005);
    private const int Overflow = unchecked((int)0x8002000A);

    private const string Designer =
        "VERSION 5.00\r\n" +
        "Begin VB.Form Form1 \r\n" +
        "   Caption         =   \"Form1\"\r\n" +
        "   ClientHeight    =   3195\r\n" +
        "   ClientWidth     =   4680\r\n" +
        "   Begin VB.Image Image1 \r\n" +
        "      Height          =   495\r\n" +
        "      Left            =   120\r\n" +
        "      Top             =   120\r\n" +
        "      Width           =   495\r\n" +
        "   End\r\n" +
        "   Begin VB.CheckBox Check1 \r\n" +
        "      Caption         =   \"One\"\r\n" +
        "      Height          =   255\r\n" +
        "      Left            =   120\r\n" +
        "      TabIndex        =   0\r\n" +
        "      Top             =   720\r\n" +
        "      Width           =   1215\r\n" +
        "   End\r\n" +
        "   Begin VB.CheckBox Check2 \r\n" +
        "      TabIndex        =   1\r\n" +
        "      Value           =   2  'Grayed\r\n" +
        "   End\r\n" +
        "   Begin VB.CheckBox Checks \r\n" +
        "      Index           =   0\r\n" +
        "      TabIndex        =   2\r\n" +
        "   End\r\n" +
        "   Begin VB.ListBox List1 \r\n" +
        "      TabIndex        =   3\r\n" +
        "   End\r\n" +
        "   Begin VB.ListBox List2 \r\n" +
        "      Style           =   1  'Checkbox\r\n" +
        "      TabIndex        =   4\r\n" +
        "   End\r\n" +
        "End\r\n" +
        "Attribute VB_Name = \"Form1\"\r\n";

    private const string Document =
        "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"Form1\">\n" +
        "  <Image Name=\"Image1\" Left=\"8\" Top=\"8\" Width=\"33\" Height=\"33\" />\n" +
        "  <CheckBox Name=\"Check1\" Left=\"8\" Top=\"48\" Width=\"81\" Height=\"17\" TabIndex=\"0\" />\n" +
        "  <ToggleButton Name=\"Toggle1\" Left=\"8\" Top=\"72\" Width=\"81\" Height=\"25\" TabIndex=\"1\" />\n" +
        "</Form>\n";

    private static object? Get(RDFormsFormHost host, object target, string member, params object?[] arguments)
        => host.Server.Invoke(target, member, AutomationInvocation.Get, arguments, new bool[arguments.Length], CultureInfo.InvariantCulture);

    // the arguments, then the value, last.
    private static void Let(RDFormsFormHost host, object target, string member, params object?[] argumentsThenValue)
        => host.Server.Invoke(target, member, AutomationInvocation.Let, argumentsThenValue, new bool[argumentsThenValue.Length], CultureInfo.InvariantCulture);

    private static int ErrorOf(Action call)
        => Assert.ThrowsExactly<AutomationException>(call).HResult;

    private static void OnForm(Action<RDFormsFormHost, object> test, FormDesignerKind kind = FormDesignerKind.VisualBasic6)
    {
        var host = new RDFormsFormHost(new RDFormsAutomationServer(RDFormsPlatform.Headless));
        var text = kind == FormDesignerKind.VisualBasic6 ? Designer : Document;
        var form = host.Create(new FormDefinition("Form1", ReadOnlyMemory<byte>.Empty) { Kind = kind, Caption = "Form1", DesignerText = text });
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
    public void Stretch_OfAnUnportedForm_IsReadAndSet() => OnForm((host, form) =>
    {
        var image = Get(host, form, "Image1")!;
        Assert.AreEqual(false, Get(host, image, "Stretch"));

        Let(host, image, "Stretch", true);
        Assert.AreEqual(true, Get(host, image, "Stretch"));

        Let(host, image, "Stretch", (short)0);
        Assert.AreEqual(false, Get(host, image, "Stretch"));

        Let(host, image, "Stretch", (short)5);
        Assert.AreEqual(true, Get(host, image, "Stretch"), "a number that is not 0 is True");

        Assert.AreEqual(unchecked((int)0x8002000E), ErrorOf(() => Let(host, image, "Stretch")), "an assignment of nothing: DISP_E_BADPARAMCOUNT");
    });

    [TestMethod]
    [DataRow("Value")]
    [DataRow("_Default")]
    [DataRow("[DISPID=0]")]
    public void ACheckBoxsValue_Is0Or1Or2_AnInteger(string member) => OnForm((host, form) =>
    {
        var check = Get(host, form, "Check1")!;
        foreach (var value in new short[] { 2, 1, 0 })
        {
            Let(host, check, member, value);

            Assert.AreEqual(value, Get(host, check, member));
        }
    });

    [TestMethod]
    public void AGrayedCheckBox_Is2_DesignedAssignedThroughItsForm_OrAnElementOfAnArray() => OnForm((host, form) =>
    {
        Assert.AreEqual((short)2, Get(host, Get(host, form, "Check2")!, "Value"), "designed");

        Let(host, form, "Check1", (short)2);
        Assert.AreEqual((short)2, Get(host, Get(host, form, "Check1")!, "Value"), "Form1.Check1 = 2");

        Assert.AreEqual(VisualBasicError | 380, ErrorOf(() => Let(host, form, "Check1", true)), "Form1.Check1 = True");

        var element = Get(host, form, "Checks", (short)0)!;
        Let(host, element, "Value", 2);
        Assert.AreEqual((short)2, Get(host, element, "Value"), "Checks(0)");
    });

    // VB6's answers to Check1.Value = x, with the box at 0: those for True, -1, 1, 2, 3, "1", Null and False are measured in VB6. Those for Empty (null here),
    // "True", 1.5 and 1E20 are not: these convert as for any other Integer member.
    [TestMethod]
    [DataRow((short)1, (short)1, 0)]
    [DataRow((short)2, (short)2, 0)]
    [DataRow("1", (short)1, 0)]
    [DataRow(false, (short)0, 0)]
    [DataRow(true, (short)0, VisualBasicError | 380)]
    [DataRow((short)-1, (short)0, VisualBasicError | 380)]
    [DataRow((short)3, (short)0, VisualBasicError | 380)]
    [DataRow(null, (short)0, 0)]
    [DataRow(1.5, (short)2, 0)]
    [DataRow("True", (short)0, TypeMismatch)]
    [DataRow(1e20, (short)0, Overflow)]
    public void AValueAssignedToACheckBox_IsTakenAsVB6TakesIt(object? assigned, short read, int error) => OnForm((host, form) =>
    {
        var check = Get(host, form, "Check1")!;
        var arguments = new[] { assigned };

        if (error == 0)
        {
            Let(host, check, "Value", arguments);
        }
        else
        {
            Assert.AreEqual(error, ErrorOf(() => Let(host, check, "Value", arguments)));
        }

        Assert.AreEqual(read, Get(host, check, "Value"));
        Assert.AreEqual(assigned, arguments[0], "what was passed by reference is written back from these");
    });

    [TestMethod]
    public void ANullAssignedToACheckBox_IsError94_AndLeavesIt() => OnForm((host, form) =>
    {
        var check = Get(host, form, "Check1")!;
        Let(host, check, "Value", (short)1);

        Assert.AreEqual(VisualBasicError | 94, ErrorOf(() => Let(host, check, "Value", DBNull.Value)));
        Assert.AreEqual((short)1, Get(host, check, "Value"));
    });

    // VB6 raises a Click once for a value that changes, a change to 0 included, and none for one that does not or for an assignment that fails.
    [TestMethod]
    [DoNotParallelize]
    public void ACheckBoxsValue_RaisesClick_OnlyWhereItChanges() => OnForm((host, form) =>
    {
        var check = Get(host, form, "Check1")!;
        var clicks = new Clicks();
        host.Server.Advise(check, clicks);
        host.Show(form, modal: false);
        host.DoEvents();

        int Heard(short value)
        {
            var before = clicks.Count;
            Let(host, check, "Value", value);
            host.DoEvents();
            return clicks.Count - before;
        }

        Assert.AreEqual(1, Heard(2), "0 to 2");
        Assert.AreEqual(0, Heard(2), "2 again");
        Assert.AreEqual(1, Heard(0), "2 to 0");
        Assert.AreEqual(VisualBasicError | 380, ErrorOf(() => Let(host, check, "Value", true)));
        host.DoEvents();
        Assert.AreEqual(2, clicks.Count, "none for the refused assignment");
    });

    private sealed class Clicks : IAutomationEventSink
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public void OnEvent(AutomationEvent raised)
        {
            if (raised.Name == "Click")
            {
                Interlocked.Increment(ref _count);
            }
        }
    }

    [TestMethod]
    public void AListBoxsStyle_Is0Or1_AndAProgramCannotSetIt() => OnForm((host, form) =>
    {
        var checking = Get(host, form, "List2")!;

        Assert.AreEqual((short)0, Get(host, Get(host, form, "List1")!, "Style"));
        Assert.AreEqual((short)1, Get(host, checking, "Style"));
        Assert.AreEqual(VisualBasicError | 382, ErrorOf(() => Let(host, checking, "Style", (short)0)));
    });

    [TestMethod]
    public void AMemberThePortMapHasNoValuesFor_IsTheModelsOwn() => OnForm((host, form) =>
    {
        var check = Get(host, form, "Check1")!;

        Assert.AreEqual(120d, Convert.ToDouble(Get(host, check, "Left"), CultureInfo.InvariantCulture), "twips");
        Let(host, check, "Left", 240);
        Assert.AreEqual(240d, Convert.ToDouble(Get(host, check, "Left"), CultureInfo.InvariantCulture));
        Assert.AreEqual("One", Get(host, check, "Caption"));
    });

    [TestMethod]
    public void AnRDFormsForm_HasNoneOfVBsNamesAndValues() => OnForm((host, form) =>
    {
        var check = Get(host, form, "Check1")!;
        Let(host, check, "Value", true);

        Assert.AreEqual(true, Get(host, check, "Value"));
        Assert.AreEqual(UnknownName, ErrorOf(() => Get(host, Get(host, form, "Image1")!, "Stretch")));
    }, kind: FormDesignerKind.RDForms);

    // DBNull is VBA's Null, and null its Empty: IsNull(Check1.Value) is False for an Empty, and Check1.Value = False is True.
    [TestMethod]
    [DataRow("Check1")]
    [DataRow("Toggle1")]
    public void ANullValueOfAnRDFormsControl_IsReadAsNull_NotEmpty(string name) => OnForm((host, form) =>
    {
        var control = Get(host, form, name)!;
        Let(host, control, "Value", DBNull.Value);

        Assert.AreEqual(DBNull.Value, Get(host, control, "Value"));

        Let(host, control, "Value", false);
        Assert.AreEqual(false, Get(host, control, "Value"));
    }, kind: FormDesignerKind.RDForms);
}
