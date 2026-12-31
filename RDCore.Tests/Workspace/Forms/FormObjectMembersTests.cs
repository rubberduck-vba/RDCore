using RDCore.External;
using RDCore.External.Automation;
using RDCore.External.Forms;
using RDCore.External.Native;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Workspace.Forms;
using RDCore.Tests.Cli;
using RDCore.Tests.Runtime.Libraries;
using System.Globalization;

namespace RDCore.Tests.Workspace.Forms;

/// <summary>
/// The members of the VBA form object of a UserForm (<see cref="FormObject"/>): each one declared on a form's class is answered, or is in the list here of those
/// that are not answered; <c>Move</c> moves and sizes the form's window; <c>StartUpPosition</c> is the instance's, and the form host is told it; and a control
/// named like one of them is the control. A stand-in server and form host have no window: these run on any platform. Each case is a workspace run of its
/// own, so all but the tests that run one program for many members or arguments are in the Slow category.
/// </summary>
[TestClass]
public sealed class FormObjectMembersTests
{
    private static ILibrarySource Shipped => ShippedLibrariesTests.Platform;

    private static readonly string Panel = string.Join("\r\n", [
        "VERSION 5.00",
        "Begin {C62A69F0-16DC-11CE-9E98-00AA00574A4F} Panel ",
        "   Caption         =   \"Panel\"",
        "   OleObjectBlob   =   \"Panel.frx\":0000",
        "End",
        "Attribute VB_Name = \"Panel\"",
        "Attribute VB_GlobalNameSpace = False",
        "Attribute VB_Creatable = False",
        "Attribute VB_PredeclaredId = True",
        "Attribute VB_Exposed = False",
        "Option Explicit",
        string.Empty]);

    // the members of the form object that are declared and not answered: each raises 438.
    private static readonly string[] NotHosted = ["PrintForm Method", "WhatsThisMode Method"];

    private static Task<string[]> RunAsync(StandInForms forms, FormControlDescriptor[] controls, params string[] body)
        => RunPanelAsync(forms, controls, startUpPosition: null, code: [], body);

    // the same, of a Panel whose designer block says the StartUpPosition given, if any, and whose code has the procedures given.
    private static Task<string[]> RunPanelAsync(
        StandInForms forms, FormControlDescriptor[] controls, string? startUpPosition, string[] code, params string[] body)
    {
        var properties = new Dictionary<string, string> { ["Caption"] = "Panel" };
        if (startUpPosition is not null)
        {
            properties["StartUpPosition"] = startUpPosition;
        }

        return RunDesignedAsync(forms, controls, properties, code, body);
    }

    private static Task<string[]> RunDesignedAsync(
        StandInForms forms, FormControlDescriptor[] controls, Dictionary<string, string> properties, string[] code, params string[] body)
    {
        var designer = new FormDescriptor(
            "Panel", FormDesignerKind.MSForms, new FormControlClass("MSForms", "UserForm", FormDesigner.MSFormsClassId), properties, controls);
        var world = new ExternalWorld(new StandInServer(), UnavailableNativeLibraryHost.Instance) { Forms = forms };
        return ModuleWorkspace.RunAsync(
            [],
            ModuleWorkspace.StandardModule("Program", ["Public Sub Main()", .. body, "End Sub"]),
            new ModuleWorkspace.WorkspaceLibraries([], Shipped, Outside: world),
            [("Panel", Panel + string.Join("\r\n", code), designer)]);
    }

    private static string AccessorOf(MemberDescription member) => $"{member.Name} {member.Kind}";

    private static string StatementOf(MemberDescription member) => member.Kind switch
    {
        MemberKind.PropertyGet => $"v = f.{member.Name}",
        MemberKind.PropertyLet => $"f.{member.Name} = " + member.Parameters[0].Type switch { "String" => "\"x\"", "Boolean" => "False", _ => "0" },
        _ => $"f.{member.Name} {string.Join(", ", member.Parameters.Where(parameter => !parameter.IsOptional).Select(_ => "1"))}".TrimEnd(),
    };

    // one statement for each accessor the form object declares, each on a new form.
    [TestMethod]
    public async Task EveryMemberTheFormObjectDeclares_IsAnswered()
    {
        var members = FormObject.Description.Classes.SelectMany(described => described.Members).ToArray();
        CollectionAssert.IsSubsetOf(NotHosted, members.Select(AccessorOf).ToArray(), "the list names only what is declared");

        var printed = await RunAsync(new StandInForms(), [],
            ["Dim f As Panel, v As Variant", "On Error Resume Next",
                .. members.SelectMany(member => new[] { "Set f = New Panel", "Err.Clear", StatementOf(member), $"Debug.Print \"{AccessorOf(member)} \" & Err.Number" })]);

        var expected = members.Select(member => $"{AccessorOf(member)} {(NotHosted.Contains(AccessorOf(member)) ? 438 : 0)}").ToArray();
        CollectionAssert.AreEqual(expected, printed, string.Join(" | ", printed));
    }

    // MS-VBAL §5.5.1.2: Show's argument is a number, let-coerced from whatever the program gives; one that is none raises the coercion's own error, and
    // the form is not shown.
    [TestMethod]
    public async Task Show_LetCoercesItsArgument_AndRaisesTheCoercionsError()
    {
        (string Statement, int Error, string? Shown)[] cases =
        [
            ("f.Show", 0, "modal"),
            ("f.Show vbModeless", 0, "modeless"),
            ("f.Show \"1\"", 0, "modal"),
            ("f.Show \"&H1\"", 0, "modal"),
            ("f.Show \"0\"", 0, "modeless"),
            ("f.Show True", 0, "modal"),
            ("f.Show Empty", 0, "modeless"),
            ("f.Show \"x\"", 13, null),
            ("f.Show Null", 94, null),
            ("f.Show 1E+10", 6, null),
            ("f.Show CVErr(5)", 13, null),
            ("f.Show New Collection", 13, null),
            ("o.Show \"x\"", 13, null),
        ];
        var forms = new StandInForms();

        var printed = await RunAsync(forms, [],
            ["Dim f As Panel, o As Object", "On Error Resume Next",
                .. cases.SelectMany(row => new[] { "Set f = New Panel", "Set o = f", "Err.Clear", row.Statement, "Debug.Print Err.Number" })]);

        CollectionAssert.AreEqual(cases.Select(row => $"{row.Error}").ToArray(), printed, string.Join(" | ", printed));
        CollectionAssert.AreEqual(cases.Where(row => row.Shown is not null).Select(row => row.Shown).ToArray(), forms.Shown, string.Join(" | ", forms.Shown));
    }

    // the stand-in's window is at 10, 20 and is 300 by 200.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("f.Move 100", "Set 100 20 300 200", DisplayName = "Left alone")]
    [DataRow("f.Move 100, 50", "Set 100 50 300 200", DisplayName = "Left and Top")]
    [DataRow("f.Move 100, 50, 310", "Set 100 50 310 200", DisplayName = "three")]
    [DataRow("f.Move 100, 50, 310, 220", "Set 100 50 310 220", DisplayName = "all four")]
    [DataRow("f.Move 130, , 310", "Set 130 20 310 200", DisplayName = "a gap")]
    [DataRow("f.Move Left:=140, Height:=230", "Set 140 20 300 230", DisplayName = "named")]
    [DataRow("f.Move \"150\", \"60\"", "Set 150 60 300 200", DisplayName = "numbers in strings")]
    [DataRow("Set o = f: o.Move 100, 50", "Set 100 50 300 200", DisplayName = "late bound")]
    [DataRow("f.Move 10, 20, 0, 0", "Set 10 20 0 0", DisplayName = "a size of nothing")]
    [DataRow("f.Move Empty", "Set 0 20 300 200", DisplayName = "Empty")]
    public async Task Move_SizesTheWindowOnce_AndLeavesOutWhatItIsNotGiven(string statement, string set)
    {
        var forms = new StandInForms();

        var printed = await RunAsync(forms, [], "Dim f As Panel, o As Object", "On Error Resume Next", "Set f = New Panel", statement, "Debug.Print Err.Number");

        CollectionAssert.AreEqual(new[] { "0" }, printed, string.Join(" | ", printed));
        CollectionAssert.AreEqual(new[] { "Get", set }, forms.Calls, string.Join(" | ", forms.Calls));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("f.Move \"abc\"", "13", DisplayName = "the first is no number")]
    [DataRow("f.Move 10, 20, \"abc\"", "13", DisplayName = "the third is no number")]
    [DataRow("f.Move 10, Null", "94", DisplayName = "Null")]
    [DataRow("f.Move 10, 20, 1E+300", "6", DisplayName = "past a Single")]
    [DataRow("f.Move 10, New Collection", "13", DisplayName = "an object")]
    [DataRow("f.Move 10, 20, -5, 100", "5", DisplayName = "a negative width")]
    [DataRow("f.Move 10, 20, 100, -5", "5", DisplayName = "a negative height")]
    public async Task Move_WithAnArgumentItCannotTake_RaisesItsError_AndLeavesTheWindowAsItWas(string statement, string error)
    {
        var forms = new StandInForms();

        var printed = await RunAsync(forms, [], "Dim f As Panel, o As Object", "On Error Resume Next", "Set f = New Panel", statement, "Debug.Print Err.Number");

        CollectionAssert.AreEqual(new[] { error }, printed, string.Join(" | ", printed));
        Assert.IsEmpty(forms.Calls, string.Join(" | ", forms.Calls));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task StartUpPosition_IsWhatWasWrittenToTheInstance_AndTheDesignersForAnother()
    {
        var printed = await RunPanelAsync(new StandInForms(), [], "2", [],
            "Dim a As Panel, b As Panel", "Set a = New Panel", "Set b = New Panel",
            "Debug.Print a.StartUpPosition", "a.StartUpPosition = 0", "Debug.Print a.StartUpPosition", "Debug.Print b.StartUpPosition");

        CollectionAssert.AreEqual(new[] { "2", "0", "2" }, printed, string.Join(" | ", printed));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task StartUpPosition_OfADesignerThatSaysNone_IsCenterOwner()
    {
        var printed = await RunAsync(new StandInForms(), [], "Dim f As Panel", "Set f = New Panel", "Debug.Print f.StartUpPosition");

        CollectionAssert.AreEqual(new[] { "1" }, printed, string.Join(" | ", printed));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task StartUpPosition_OfADefaultInstanceMadeAgainAfterUnload_IsTheDesigners()
    {
        var printed = await RunPanelAsync(new StandInForms(), [], "2", [],
            "Panel.StartUpPosition = 0", "Debug.Print Panel.StartUpPosition", "Unload Panel", "Debug.Print Panel.StartUpPosition");

        CollectionAssert.AreEqual(new[] { "0", "2" }, printed, string.Join(" | ", printed));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task StartUpPosition_InUserFormTerminate_IsTheDesigners_NotTheWrittenOne()
    {
        var printed = await RunPanelAsync(new StandInForms(), [], null,
            ["Private Sub UserForm_Terminate()", "    Debug.Print Me.StartUpPosition", "End Sub", string.Empty],
            "Dim f As Panel", "Set f = New Panel", "f.StartUpPosition = 3", "Set f = Nothing", "Debug.Print \"gone\"");

        CollectionAssert.AreEqual(new[] { "1", "gone" }, printed, string.Join(" | ", printed));
    }

    // the value reads back as written, and the host is told it.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("f.StartUpPosition = 0", "Manual", "0", DisplayName = "Manual")]
    [DataRow("f.StartUpPosition = \"3\"", "WindowsDefault", "3", DisplayName = "a numeric string")]
    [DataRow("Set o = f: o.StartUpPosition = 2", "CenterScreen", "2", DisplayName = "late bound")]
    public async Task StartUpPosition_Written_IsGivenToTheFormHost(string statement, string told, string reads)
    {
        var forms = new StandInForms();

        var printed = await RunAsync(forms, [],
            "Dim f As Panel, o As Object", "On Error Resume Next", "Set f = New Panel", statement, "Debug.Print Err.Number & \" \" & f.StartUpPosition");

        CollectionAssert.AreEqual(new[] { $"0 {reads}" }, printed, string.Join(" | ", printed));
        CollectionAssert.AreEqual(new[] { $"Start {told}" }, forms.Calls, string.Join(" | ", forms.Calls));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("f.StartUpPosition = (\"x\")", "13", DisplayName = "no number")]
    [DataRow("f.StartUpPosition = (Null)", "94", DisplayName = "Null")]
    [DataRow("f.StartUpPosition = 40000", "6", DisplayName = "past an Integer")]
    [DataRow("f.StartUpPosition = 4", "380", DisplayName = "past the last position")]
    [DataRow("f.StartUpPosition = -1", "380", DisplayName = "before the first")]
    public async Task StartUpPosition_WrittenWithNoPosition_RaisesItsError_AndStaysAsItWas(string statement, string error)
    {
        var forms = new StandInForms();

        var printed = await RunAsync(forms, [],
            "Dim f As Panel", "On Error Resume Next", "Set f = New Panel", statement, "Debug.Print Err.Number & \" \" & f.StartUpPosition");

        CollectionAssert.AreEqual(new[] { $"{error} 1" }, printed, string.Join(" | ", printed));
        Assert.IsEmpty(forms.Calls, string.Join(" | ", forms.Calls));
    }

    // the value reaches the form host whatever the variable it is written from holds it as, assigned or through CallByName.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task StartUpPosition_WrittenFromAVariableOfAnyType_IsGivenToTheFormHost()
    {
        var forms = new StandInForms();

        var printed = await RunAsync(forms, [],
            "Dim f As Panel, o As Object, n As Integer, l As Long, s As String, v As Variant",
            "On Error Resume Next", "Set f = New Panel", "Set o = f", "n = 2: l = 3: s = \"0\": v = 2",
            "f.StartUpPosition = n: Debug.Print Err.Number & \" \" & f.StartUpPosition",
            "f.StartUpPosition = l: Debug.Print Err.Number & \" \" & f.StartUpPosition",
            "f.StartUpPosition = s: Debug.Print Err.Number & \" \" & f.StartUpPosition",
            "f.StartUpPosition = v: Debug.Print Err.Number & \" \" & f.StartUpPosition",
            "CallByName f, \"StartUpPosition\", VbLet, l: Debug.Print Err.Number & \" \" & f.StartUpPosition",
            "CallByName f, \"StartUpPosition\", VbLet, s: Debug.Print Err.Number & \" \" & f.StartUpPosition",
            "CallByName f, \"StartUpPosition\", VbLet, n: Debug.Print Err.Number & \" \" & f.StartUpPosition",
            "v = 3: CallByName f, \"StartUpPosition\", VbLet, v: Debug.Print Err.Number & \" \" & f.StartUpPosition",
            "o.StartUpPosition = s: Debug.Print Err.Number & \" \" & f.StartUpPosition");

        CollectionAssert.AreEqual(new[] { "0 2", "0 3", "0 0", "0 2", "0 3", "0 0", "0 2", "0 3", "0 0" }, printed, string.Join(" | ", printed));
        CollectionAssert.AreEqual(
            new[]
            {
                "Start CenterScreen", "Start WindowsDefault", "Start Manual", "Start CenterScreen",
                "Start WindowsDefault", "Start Manual", "Start CenterScreen", "Start WindowsDefault", "Start Manual",
            },
            forms.Calls, string.Join(" | ", forms.Calls));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task StartUpPosition_TheHostRefuses_IsNotKept()
    {
        var printed = await RunAsync(new StandInForms { RefusesStartUpPosition = true }, [],
            "Dim f As Panel", "On Error Resume Next", "Set f = New Panel", "f.StartUpPosition = 0",
            "Debug.Print (Err.Number <> 0) & \" \" & f.StartUpPosition");

        CollectionAssert.AreEqual(new[] { "True 1" }, printed, string.Join(" | ", printed));
    }

    // no form can be made by this host, so what is read and written here needs none. The values are the designer's Tag, HelpContextID, RightToLeft,
    // WhatsThisButton and WhatsThisHelp, as the block writes them.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("designed", "7", "-1", "0", "0", "[designed] 7 False False False", DisplayName = "right to left, which is never read")]
    [DataRow("other", "8", "0", "-1", "0", "[other] 8 False True False", DisplayName = "the What's This button")]
    [DataRow("", "0", "0", "0", "-1", "[] 0 False False True", DisplayName = "What's This help")]
    [DataRow(null, null, null, null, null, "[] 0 False False False", DisplayName = "a designer that says none")]
    public async Task APropertyThatNeedsNoWindow_IsTheDesigners_UntilWritten(
        string? tag, string? helpContextId, string? rightToLeft, string? button, string? help, string reads)
    {
        var properties = new (string Name, string? Value)[]
        {
            ("Tag", tag), ("HelpContextID", helpContextId), ("RightToLeft", rightToLeft), ("WhatsThisButton", button), ("WhatsThisHelp", help),
        }.Where(property => property.Value is not null).ToDictionary(property => property.Name, property => property.Value!);

        var printed = await RunDesignedAsync(new StandInForms { CreatesNoForm = true }, [], properties, [],
            "Dim f As Panel", "Set f = New Panel",
            "Debug.Print \"[\" & f.Tag & \"] \" & f.HelpContextID & \" \" & f.RightToLeft & \" \" & f.WhatsThisButton & \" \" & f.WhatsThisHelp");

        CollectionAssert.AreEqual(new[] { reads }, printed, string.Join(" | ", printed));
    }

    // each value is written as its property's type, early or late bound, and is the instance's own; one that is not a value of the type leaves it as it was.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task APropertyThatNeedsNoWindow_Written_IsTheInstances()
    {
        var printed = await RunDesignedAsync(
            new StandInForms { CreatesNoForm = true }, [], new() { ["Tag"] = "designed", ["HelpContextID"] = "7" }, [],
            "Dim a As Panel, b As Panel, o As Object, n As Integer", "On Error Resume Next", "Set a = New Panel", "Set b = New Panel", "Set o = a", "n = 5",
            "a.Tag = \"a\": a.HelpContextID = \"12\": a.RightToLeft = 3",
            "Debug.Print a.Tag & \" \" & a.HelpContextID & \" \" & a.RightToLeft",
            "Debug.Print b.Tag & \" \" & b.HelpContextID & \" \" & b.RightToLeft",
            "o.Tag = n: o.HelpContextID = -1: CallByName a, \"RightToLeft\", VbLet, 0",
            "Debug.Print o.Tag & \" \" & TypeName(o.Tag) & \" \" & o.HelpContextID & \" \" & CallByName(a, \"RightToLeft\", VbGet)",
            "a.Tag = (Null): Debug.Print Err.Number & \" \" & a.Tag: Err.Clear",
            "a.HelpContextID = (\"x\"): Debug.Print Err.Number & \" \" & a.HelpContextID");

        CollectionAssert.AreEqual(new[] { "a 12 False", "designed 7 False", "5 String -1 False", "94 5", "13 -1" }, printed, string.Join(" | ", printed));
    }

    // in UserForm_Terminate what was written is gone, however the form ends; the window's members are gone too in the one that Unload runs.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task Tag_InUserFormTerminate_IsTheDesigners_HoweverTheFormEnds()
    {
        var printed = await RunDesignedAsync(new StandInForms(), [], new() { ["Tag"] = "designed" },
            ["Private Sub UserForm_Terminate()", "    Dim t As String, x As Single", "    On Error Resume Next", "    t = Me.Tag",
                "    Debug.Print \"[\" & t & \"] \" & Err.Number", "    x = Me.Left", "    Debug.Print Err.Number", "End Sub", string.Empty],
            "Dim f As Panel", "Set f = New Panel", "f.Tag = \"kept\"", "f.Show vbModeless", "f.Hide", "Debug.Print f.Tag", "Set f = Nothing",
            "Set f = New Panel", "f.Tag = \"kept\"", "Unload f", "Set f = Nothing", "Debug.Print \"gone\"");

        CollectionAssert.AreEqual(
            new[] { "kept", "[designed] 0", "0", "[designed] 0", "-2147418105", "gone" }, printed, string.Join(" | ", printed));
    }

    // a default instance that is made again is a new object, with the designer's values.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task Tag_OfADefaultInstanceMadeAgainAfterUnload_IsTheDesigners()
    {
        var printed = await RunDesignedAsync(new StandInForms(), [], new() { ["Tag"] = "designed" }, [],
            "Panel.Tag = \"a\"", "Debug.Print Panel.Tag", "Unload Panel", "Debug.Print Panel.Tag");

        CollectionAssert.AreEqual(new[] { "a", "designed" }, printed, string.Join(" | ", printed));
    }

    // the stand-in server answers every member with error 5, which is then what reaching the control through it raises.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("Tag", DisplayName = "a member the session keeps")]
    [DataRow("Left", DisplayName = "a member of the window")]
    [DataRow("Name", DisplayName = "a member answered without a window")]
    [DataRow("Move", DisplayName = "Move")]
    public async Task AControlNamedLikeAMember_IsTheControl(string name)
    {
        var control = new FormControlDescriptor(name, new FormControlClass("VBA", "Collection"), null, null, []);

        var printed = await RunAsync(new StandInForms(), [control],
            "Dim f As Panel, c As Object", "On Error Resume Next", "Set f = New Panel", $"Set c = f.{name}", "Debug.Print Err.Number");

        CollectionAssert.AreEqual(new[] { "5" }, printed, string.Join(" | ", printed));
    }

    // Excel compiles a form's own Private variable of the name of one of these properties, which is then what the bare name means in the form's code.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AVariableOfTheFormNamedLikeAProperty_IsTheVariable()
    {
        var forms = new StandInForms();

        var printed = await RunPanelAsync(forms, [], "2",
            ["Private StartUpPosition As Long", "Private Left As Single",
                "Public Sub Fill()", "    StartUpPosition = 70000", "    Left = 1.5",
                "    Debug.Print StartUpPosition & \" \" & Left", "End Sub", string.Empty],
            "Dim f As Panel", "Set f = New Panel", "f.Fill");

        CollectionAssert.AreEqual(new[] { "70000 1.5" }, printed, string.Join(" | ", printed));
        Assert.IsEmpty(forms.Calls, string.Join(" | ", forms.Calls));
    }

    // a server whose objects raise nothing and fail every member with error 5: the forms of StandInForms are its objects.
    private sealed class StandInServer : IAutomationServer
    {
        public bool IsAvailable => true;

        public object CreateObject(string progId) => throw new AutomationException(unchecked((int)0x800401F3));

        public object? Invoke(object target, string member, AutomationInvocation invocation, object?[] arguments, bool[] byReference, CultureInfo culture)
            => throw new AutomationException(unchecked((int)0x800A0005));

        public string? ClassNameOf(object target) => null;

        public bool MoveNext(object enumerator, out object? current)
        {
            current = null;
            return false;
        }

        public void Reset(object enumerator)
        {
        }

        public void Advise(object source, IAutomationEventSink sink)
        {
        }

        public void Unadvise(object source)
        {
        }

        public void Release(object handle)
        {
        }
    }

    // forms with no window, which say when their bounds are read and written, and where they are told to start up.
    private sealed class StandInForms : IFormHost
    {
        private FormBounds _bounds = new(10, 20, 300, 200);

        public List<string> Calls { get; } = [];

        public List<string> Shown { get; } = [];

        public bool RefusesStartUpPosition { get; init; }

        public bool CreatesNoForm { get; init; }

        public void SetStartUpPosition(object form, FormStartUpPosition position)
        {
            if (RefusesStartUpPosition)
            {
                throw new AutomationException(unchecked((int)0x800A0005));
            }

            Calls.Add($"Start {position}");
        }

        public bool IsAvailable => true;

        public object Create(FormDefinition form)
            => CreatesNoForm ? throw new AutomationException(unchecked((int)0x80040154)) : new object();

        public void Show(object form, bool modal, object? owner = null) => Shown.Add(modal ? "modal" : "modeless");

        public void Hide(object form)
        {
        }

        public bool IsShown(object form) => false;

        public string GetCaption(object form) => string.Empty;

        public void SetCaption(object form, string caption)
        {
        }

        public FormBounds GetBounds(object form)
        {
            Calls.Add("Get");
            return _bounds;
        }

        public void SetBounds(object form, FormBounds bounds)
        {
            Calls.Add(string.Create(CultureInfo.InvariantCulture, $"Set {bounds.Left} {bounds.Top} {bounds.Width} {bounds.Height}"));
            _bounds = bounds;
        }

        public void Leave(object form)
        {
        }

        public void Destroy(object form)
        {
        }
    }
}
