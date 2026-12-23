using RDCore.External.Automation;
using RDCore.External.Forms;
using RDCore.External.Forms.RDForms;
using RDCore.Forms.Porting;
using RDCore.SDK.Workspace.Forms;
using System.Globalization;

namespace RDCore.Tests.External;

/// <summary>
/// The members of a Visual Basic 6.0 form's controls that the RDForms model names or values otherwise, reached as the code of a form that is not ported writes
/// them: an Image's <c>Stretch</c>, a CheckBox's <c>Value</c> and a ListBox's <c>Style</c>.
/// </summary>
[TestClass]
[TestCategory("External host")]
public sealed class VisualBasicFormLegacyMemberTests
{
    private const int VisualBasicError = unchecked((int)0x800A0000);
    private const int UnknownName = unchecked((int)0x80020006);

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
        "</Form>\n";

    private static object? Get(RDFormsFormHost host, object target, string member, params object?[] arguments)
        => host.Server.Invoke(target, member, AutomationInvocation.Get, arguments, new bool[arguments.Length], CultureInfo.InvariantCulture);

    // the arguments, then the value, last.
    private static void Let(RDFormsFormHost host, object target, string member, params object?[] argumentsThenValue)
        => host.Server.Invoke(target, member, AutomationInvocation.Let, argumentsThenValue, new bool[argumentsThenValue.Length], CultureInfo.InvariantCulture);

    private static int ErrorOf(Action call)
        => Assert.ThrowsExactly<AutomationException>(call).HResult;

    private static void OnForm(Action<RDFormsFormHost, object> test, RDFormsAutomationServer? server = null, FormDesignerKind kind = FormDesignerKind.VisualBasic6)
    {
        var host = new RDFormsFormHost(server ?? new RDFormsAutomationServer(RDFormsPlatform.Headless));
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

        var element = Get(host, form, "Checks", (short)0)!;
        Let(host, element, "Value", 2);
        Assert.AreEqual((short)2, Get(host, element, "Value"), "Checks(0)");
    });

    // assigned as VB's Integer; one that is then none of 0, 1 and 2 goes on as the program gave it, so that nothing new is refused.
    [TestMethod]
    [DataRow(true, (short)1)]
    [DataRow((short)-1, (short)1)]
    [DataRow(3, (short)1)]
    [DataRow("True", (short)1)]
    [DataRow("2", (short)2)]
    [DataRow(1.5, (short)2)]
    [DataRow(1e20, (short)1)]
    [DataRow(null, (short)0)]
    public void AValueAssignedToACheckBox_IsReadAsVBsInteger(object? assigned, short read) => OnForm((host, form) =>
    {
        var check = Get(host, form, "Check1")!;
        var arguments = new[] { assigned };

        Let(host, check, "Value", arguments);

        Assert.AreEqual(read, Get(host, check, "Value"));
        Assert.AreEqual(assigned, arguments[0], "what was passed by reference is written back from these");
    });

    [TestMethod]
    public void AListBoxsStyle_Is0Or1_AndAProgramCannotSetIt() => OnForm((host, form) =>
    {
        var checking = Get(host, form, "List2")!;

        Assert.AreEqual((short)0, Get(host, Get(host, form, "List1")!, "Style"));
        Assert.AreEqual((short)1, Get(host, checking, "Style"));
        Assert.AreEqual(VisualBasicError | 382, ErrorOf(() => Let(host, checking, "Style", (short)0)));
        Assert.AreEqual(unchecked((int)0x8002000E), ErrorOf(() => Let(host, checking, "Style")), "an assignment of nothing: DISP_E_BADPARAMCOUNT");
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

    // the rows the package's map does not have yet: a member renamed, its values the same.
    private static RDFormsAutomationServer Renaming(string legacyName, string rdformsName)
        => new(RDFormsPlatform.Headless)
        {
            VisualBasicMemberOf = (legacyClass, member) => legacyClass == "ListBox" && member == legacyName
                ? new MemberPort(legacyClass, legacyName, rdformsName, PortUnit.None, null, null)
                : FormsPortMap.VB6.MemberOf(legacyClass, member),
        };

    [TestMethod]
    public void ARenamedMember_IsTheModels_AndItsLongReadsAsAnInteger() => OnForm((host, form) =>
    {
        var list = Get(host, form, "List1")!;
        host.Server.Invoke(list, "AddItem", AutomationInvocation.Method, ["one"], [false], CultureInfo.InvariantCulture);

        Let(host, list, "OldData", 0, 7);
        Assert.AreEqual((short)7, Get(host, list, "OldData", 0));

        Let(host, list, "OldData", 0, 100000);
        Assert.AreEqual(100000, Get(host, list, "OldData", 0), "one no Integer holds stays a Long");
    }, Renaming("OldData", "ItemData"));

    [TestMethod]
    public void ARenamedReadOnlyMember_IsError383_ByTheNameTheProgramWrote() => OnForm((host, form) =>
    {
        var list = Get(host, form, "List1")!;

        var failure = Assert.ThrowsExactly<AutomationException>(() => Let(host, list, "OldCount", 0));

        Assert.AreEqual(VisualBasicError | 383, failure.HResult);
        StringAssert.Contains(failure.Message, "OldCount");
    }, Renaming("OldCount", "ListCount"));

    // List is a method and a property of the model, NewIndex a method alone, Enabled a property alone.
    [TestMethod]
    [DataRow("List", "ListCount", 0, "one")]
    [DataRow("NewIndex", "ListCount", null, (short)0)]
    [DataRow("Enabled", "ListCount", null, true)]
    public void AMemberTheModelHasByTheNameWritten_IsNotRenamed(string written, string renamedTo, int? argument, object read) => OnForm((host, form) =>
    {
        var list = Get(host, form, "List1")!;
        host.Server.Invoke(list, "AddItem", AutomationInvocation.Method, ["one"], [false], CultureInfo.InvariantCulture);

        Assert.AreEqual(read, Get(host, list, written, argument is { } index ? [index] : []));
    }, Renaming(written, renamedTo));
}
