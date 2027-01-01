using RDCore.External.Automation;
using RDCore.External.Forms;
using RDCore.External.Forms.RDForms;
using RDCore.SDK.Workspace.Forms;
using System.Globalization;

namespace RDCore.Tests.External;

/// <summary>
/// The members of a Visual Basic 6.0 form's controls that the RDForms model names or values otherwise, reached as the code of a form that is not ported writes
/// them: an Image's <c>Stretch</c>, a CheckBox's <c>Value</c>, a ListBox's <c>Style</c> and <c>ListIndex</c>, a Shape's <c>BorderStyle</c>; the classes of its
/// two scroll bars; and the names of RDForms' that its controls do not answer to.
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
        "   Begin VB.ComboBox Combo1 \r\n" +
        "      Style           =   2  'Dropdown List\r\n" +
        "      TabIndex        =   5\r\n" +
        "   End\r\n" +
        "   Begin VB.Shape Shape1 \r\n" +
        "   End\r\n" +
        // each of the other's shape: the class of a scroll bar is not read from its size.
        "   Begin VB.HScrollBar HScroll1 \r\n" +
        "      Height          =   1215\r\n" +
        "      TabIndex        =   6\r\n" +
        "      Width           =   255\r\n" +
        "   End\r\n" +
        "   Begin VB.VScrollBar VScroll1 \r\n" +
        "      Height          =   255\r\n" +
        "      TabIndex        =   7\r\n" +
        "      Width           =   1215\r\n" +
        "   End\r\n" +
        "   Begin VB.TextBox Text1 \r\n" +
        "      TabIndex        =   8\r\n" +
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

    private static void OnForm(Action<RDFormsFormHost, object> test, FormDesignerKind kind = FormDesignerKind.VisualBasic6, string designer = Designer)
    {
        var host = new RDFormsFormHost(new RDFormsAutomationServer(RDFormsPlatform.Headless, ProgramCoercion.Of));
        var text = kind == FormDesignerKind.VisualBasic6 ? designer : Document;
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

    // VB's member is an Integer, and RDForms' SelectedIndex and ItemCount are Longs: a number no Integer holds is VB's error 6.
    [TestMethod]
    [DataRow("ListIndex", 40000, 6)]
    [DataRow("ListIndex", 5, 380)]
    [DataRow("ListCount", 40000, 6)]
    [DataRow("ListCount", 1, 383)]
    public void AListsIndexOrCount_IsRefusedAsVBsIntegerIs(string member, object assigned, int error) => OnForm((host, form)
        => Assert.AreEqual(VisualBasicError | error, ErrorOf(() => Let(host, Get(host, form, "List1")!, member, assigned))));

    // read by VB's names, as Integers, and set by them.
    [TestMethod]
    [DataRow("Combo1", "Style", (short)2)]
    [DataRow("Check1", "Style", (short)0)]
    [DataRow("List1", "MultiSelect", (short)0)]
    [DataRow("List1", "ListIndex", (short)-1)]
    [DataRow("List1", "ListCount", (short)0)]
    public void AMemberRDFormsRenames_IsReadByVBsName_AnInteger(string control, string member, object read) => OnForm((host, form)
        => Assert.AreEqual(read, Get(host, Get(host, form, control)!, member)));

    [TestMethod]
    [DataRow("Shape1", "BorderStyle", (short)3)]
    [DataRow("Shape1", "BorderWidth", (short)2)]
    [DataRow("Check1", "Alignment", (short)1)]
    [DataRow(null, "DrawWidth", (short)2, DisplayName = "the form's DrawWidth")]
    public void AMemberRDFormsRenames_IsSetByVBsName_AndReadBack(string? control, string member, object assigned) => OnForm((host, form) =>
    {
        var target = control is null ? form : Get(host, form, control)!;

        Let(host, target, member, assigned);

        Assert.AreEqual(assigned, Get(host, target, member));
    });

    private static void AddItems(RDFormsFormHost host, object list, params string[] items)
    {
        foreach (var item in items)
        {
            _ = host.Server.Invoke(list, "AddItem", AutomationInvocation.Method, [item], [false], CultureInfo.InvariantCulture);
        }
    }

    // RDForms' Value of these three is VB's Text, which a form that is not ported keeps, by its name and as the default member.
    [TestMethod]
    [DataRow("Text1")]
    [DataRow("Combo1")]
    [DataRow("List1")]
    public void AText_OfAnUnportedForm_IsReadAndSet(string control) => OnForm((host, form) =>
    {
        var target = Get(host, form, control)!;
        if (control != "Text1")
        {
            AddItems(host, target, "one", "two");
        }

        Let(host, target, "Text", "one");
        Assert.AreEqual("one", Get(host, target, "_Default"));
        Let(host, target, "_Default", "two");
        Assert.AreEqual("two", Get(host, target, "Text"));
    });

    [TestMethod]
    [DataRow("Text")]
    [DataRow("_Default")]
    public void ADropdownListsRefusedText_IsError383_NamingText(string member) => OnForm((host, form) =>
    {
        var combo = Get(host, form, "Combo1")!;

        var failure = Assert.ThrowsExactly<AutomationException>(() => Let(host, combo, member, "nobody"));

        Assert.AreEqual(VisualBasicError | 383, failure.HResult);
        StringAssert.Contains(failure.Message, "Text");
    });

    private static object? AddTo(RDFormsFormHost host, object form, string progId) => host.Server.Invoke(Get(host, form, "Controls")!, "Add",
        AutomationInvocation.Method, [progId, "Added"], new bool[2], CultureInfo.InvariantCulture);

    // RDForms has one class for VB's two scroll bars, and a form that is not ported keeps the two, those a program adds included.
    [TestMethod]
    [DataRow("HScrollBar", "VScrollBar", "HScroll1")]
    [DataRow("VScrollBar", "HScrollBar", "VScroll1")]
    public void AScrollBar_IsOfItsOwnClassOfVBs_DesignedOrAdded(string own, string other, string designed) => OnForm((host, form) =>
    {
        foreach (var bar in new[] { Get(host, form, designed)!, AddTo(host, form, $"VB.{own}")! })
        {
            Assert.AreEqual($"VB.{own}", host.Server.ClassNameOf(bar));
            Assert.IsTrue(host.Server.IsInstanceOf(bar, "VB", own));
            Assert.IsFalse(host.Server.IsInstanceOf(bar, "VB", other));
        }
    });

    // the names RDForms gives VB's members, and what it adds under names VB6 has none of, are not a VB6 form's: DISP_E_UNKNOWNNAME, error 438.
    [TestMethod]
    [DataRow("HScroll1", "Orientation")]
    [DataRow("VScroll1", "Orientation")]
    [DataRow("List1", "Items")]
    [DataRow("List1", "SelectedItem")]
    [DataRow("List1", "SelectedIndex")]
    [DataRow("List1", "ItemCount")]
    [DataRow("List1", "SelectionMode")]
    [DataRow("Combo1", "Items")]
    [DataRow("Combo1", "SelectedItem")]
    [DataRow("Combo1", "DropDownStyle")]
    [DataRow("Shape1", "LineWidth")]
    [DataRow(null, "LineWidth", DisplayName = "the form's LineWidth")]
    [DataRow("Text1", "Value")]
    [DataRow("Combo1", "Value")]
    [DataRow("List1", "Value")]
    public void AMemberThatOnlyRDFormsHas_IsNoneOfAnUnportedForm(string? control, string member) => OnForm((host, form) =>
    {
        var target = control is null ? form : Get(host, form, control)!;

        Assert.AreEqual(UnknownName, ErrorOf(() => Get(host, target, member)));
        Assert.AreEqual(UnknownName, ErrorOf(() => Let(host, target, member, (short)0)));
    });

    // RD-VBA adds members to VB's classes, which an unported form's code reaches late bound as well.
    [TestMethod]
    public void AnAdditionToVBsClasses_IsAMemberOfAnUnportedFormsControl() => OnForm((host, form)
        => Assert.AreEqual(1d, Convert.ToDouble(Get(host, Get(host, form, "List1")!, "Opacity"), CultureInfo.InvariantCulture)));

    [TestMethod]
    public void AControlNamedAsAMemberThatOnlyRDFormsHas_IsReachedThroughItsForm() => OnForm((host, form) =>
    {
        var shape = Get(host, form, "LineWidth")!;
        Let(host, form, "LineWidth", (short)3);

        Assert.AreEqual("VB.Shape", host.Server.ClassNameOf(shape));
        Assert.AreEqual(3, Convert.ToInt32(Get(host, shape, "Shape"), CultureInfo.InvariantCulture), "a control assigned a value gives it to its default member");
    }, designer: Designer.Replace("VB.Shape Shape1", "VB.Shape LineWidth", StringComparison.Ordinal));

    // the ProgID a ported form's code still gives in a variable. The numbers are RDForms' and MSForms': 0 is vertical, and 1 horizontal.
    [TestMethod]
    [DataRow("VB.HScrollBar", 1)]
    [DataRow("VB.VScrollBar", 0)]
    public void AScrollBarAddedToAnRDFormsFormByItsVB6ProgID_HasItsOrientation(string progId, int orientation) => OnForm((host, form) =>
    {
        var bar = AddTo(host, form, progId)!;

        Assert.AreEqual("RDForms.ScrollBar", host.Server.ClassNameOf(bar));
        Assert.AreEqual(orientation, Convert.ToInt32(Get(host, bar, "Orientation"), CultureInfo.InvariantCulture));
    }, kind: FormDesignerKind.RDForms);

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

    // a common control is of a library of its own, by its ProgID or its class in the form's file; the names of its two versions are one class of RDForms.
    [TestMethod]
    [DataRow("MSComctlLib.ProgCtrl.2")]
    [DataRow("COMCTL.ProgCtrl.1")]
    public void AProgressBar_IsOfTheCommonControlsLibrary_DesignedOrAdded(string progId) => OnForm((host, form) =>
    {
        foreach (var bar in new[] { Get(host, form, "Bar1")!, AddTo(host, form, progId)! })
        {
            Assert.AreEqual("MSComctlLib.ProgressBar", host.Server.ClassNameOf(bar));
            Assert.IsTrue(host.Server.IsInstanceOf(bar, "MSComctlLib", "ProgressBar"));
            Assert.IsTrue(host.Server.IsInstanceOf(bar, "ComctlLib", "ProgressBar"));
            Assert.IsTrue(host.Server.IsInstanceOf(bar, "VB", "Control"));
            Assert.IsFalse(host.Server.IsInstanceOf(bar, "VB", "ProgressBar"), "VB's library has no such class");
        }

        var text = Get(host, form, "Text1")!;
        Assert.IsFalse(host.Server.IsInstanceOf(text, "MSComctlLib", "ProgressBar"));
        Assert.IsNull(host.Server.IsInstanceOf(text, "MSComctlLib", "Toolbar"), "a class the port map does not know is not the server's to answer for");
    }, designer: Designer.Replace("VB.Shape Shape1", "MSComctlLib.ProgressBar Bar1", StringComparison.Ordinal));

    // an object member with no object is Nothing, not Empty: Form1.ActiveControl Is Nothing is an answer, and not error 424.
    [TestMethod]
    [DataRow(FormDesignerKind.VisualBasic6)]
    [DataRow(FormDesignerKind.RDForms)]
    public void AnObjectMemberWithNoObject_IsNothing(FormDesignerKind kind) => OnForm((host, form)
        => Assert.IsTrue(RDFormsValues.IsNothing(Get(host, form, "ActiveControl"))), kind: kind);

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
