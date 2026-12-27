using RDCore.External;
using RDCore.External.Native;
using RDCore.External.Windows.Automation;
using RDCore.External.Windows.Forms;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Workspace.Forms;
using RDCore.Tests.Cli;
using RDCore.Tests.External;
using RDCore.Tests.Runtime.Libraries;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace RDCore.Tests.Workspace.Forms;

/// <summary>
/// A program's forms, hosted: the members a form's designer declares reach the form host - <c>Show</c>, <c>Hide</c>, <c>Visible</c>, <c>Caption</c> - or the
/// Microsoft Forms form it creates the first time the program uses the form, whose controls are objects of the automation server like any other. In the process, on
/// one apartment, and through an external host, as <c>rdc</c> runs a program. Inconclusive on a machine without Microsoft Forms, as the Excel tests are without Excel.
/// </summary>
[TestClass]
[TestCategory("MSForms")]
[DoNotParallelize]
// Windows only past RequireMicrosoftForms(), which is inconclusive on any other platform.
[SupportedOSPlatform("windows")]
public sealed class FormHostingTests
{
    // a cap on a hang, not a budget: each wait is on the event itself, which a loaded machine brings as late as it does.
    private static readonly TimeSpan SafetyCap = TimeSpan.FromMinutes(5);

    private const uint WM_CLOSE = 0x0010;

    // Microsoft Forms 2.0 as the platform ships it (`rdc export-library` of FM20.DLL): every control a real form has is one of its classes.
    internal static ILibrarySource Shipped => ShippedLibrariesTests.Platform;

    internal static void RequireMicrosoftForms()
    {
        if (!OperatingSystem.IsWindows() || Type.GetTypeFromProgID("Forms.Form.1") is null)
        {
            Assert.Inconclusive("Microsoft Forms 2.0 is not installed on this machine.");
        }
    }

    // the servers and the form host of the test's own, on one apartment, as the external host composes them.
    internal static (ExternalWorld World, ComApartment Apartment) InProcess()
    {
        var apartment = new ComApartment();
        return (new ExternalWorld(new ComAutomationServer(apartment), UnavailableNativeLibraryHost.Instance) { Forms = new WindowsFormHost(apartment) }, apartment);
    }

    internal static byte[] Fixture(string fileName)
    {
        var assembly = typeof(FormHostingTests).Assembly;
        var name = assembly.GetManifestResourceNames().Single(resource => resource.EndsWith($".Fixtures.{fileName}", StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(name)!;
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    // MVVM's ExampleView - its designer, AmountBox and all - with no code behind it: the header and the attributes of the module, and nothing of MVVM.
    internal static (string Name, string Source, FormDescriptor Designer) ExampleView(params string[] code)
    {
        var frm = Encoding.UTF8.GetString(Fixture("ExampleView.frm"));
        var lines = frm.Split("\r\n");
        var header = string.Join("\r\n", lines.Take(Array.FindLastIndex(lines, line => line.StartsWith("Attribute VB_", StringComparison.Ordinal)) + 1));
        return ("ExampleView", header + "\r\nOption Explicit\r\n" + string.Join("\r\n", code) + "\r\n", FormDesigner.Read(frm, Fixture("ExampleView.frx"))!);
    }

    private static Task<string[]> RunWithCodeAsync(ExternalWorld world, string[] code, params string[] body)
        => ModuleWorkspace.RunAsync([], Program(body), new ModuleWorkspace.WorkspaceLibraries(["MSForms"], Shipped, Outside: world), [ExampleView(code)]);

    // the form's code, handling the events of a control and of the form
    private static readonly string[] Handlers =
    [
        "Private Sub AmountBox_Change()", "    Debug.Print \"changed to \"; AmountBox.Text", "End Sub",
        "Private Sub UserForm_Click()", "    Debug.Print \"form clicked\"", "End Sub",
    ];

    private static readonly string[] Resizes = ["Private Sub UserForm_Resize()", "    Debug.Print \"Resize\"", "End Sub"];

    private static string Program(params string[] body)
        => $"Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\n{string.Join("\r\n", body)}\r\nEnd Sub\r\n";

    private static Task<string[]> RunAsync(ExternalWorld world, params string[] body)
        => ModuleWorkspace.RunAsync([], Program(body), new ModuleWorkspace.WorkspaceLibraries(["MSForms"], Shipped, Outside: world), [ExampleView()]);

    [TestMethod]
    public async Task AFormsCaption_IsItsDesignersUntilTheProgramSetsIt()
    {
        RequireMicrosoftForms();
        var (world, apartment) = InProcess();
        using var _ = apartment;

        var printed = await RunAsync(world,
            "Debug.Print ExampleView.Caption",
            "ExampleView.Caption = \"Changed\"",
            "Debug.Print ExampleView.Caption",
            "Debug.Print ExampleView.Name");

        CollectionAssert.AreEqual(new[] { "ExampleView", "Changed", "ExampleView" }, printed);
    }

    // the form object's Left, Top, Width and Height are its window's, which the form host has: a Single, as in Excel, read and written without an error.
    [TestMethod]
    public Task AFormsLeftTopWidthAndHeight_AreItsWindows() => AFormsLeftTopWidthAndHeight_AreItsWindowsAsync(false);

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public Task AFormsLeftTopWidthAndHeight_AreItsWindows_ThroughAnExternalHost() => AFormsLeftTopWidthAndHeight_AreItsWindowsAsync(true);

    private async Task AFormsLeftTopWidthAndHeight_AreItsWindowsAsync(bool external)
    {
        RequireMicrosoftForms();
        var (world, apartment) = InProcess();
        using var _ = apartment;
        using var host = ExternalHosts.New();

        var printed = await RunAsync(external ? ExternalHosts.WorldOf(host) : world,
            "Debug.Print TypeName(ExampleView.Left)",
            "On Error Resume Next",
            "ExampleView.Width = ExampleView.Width + 30",
            "ExampleView.Height = ExampleView.Height + 20",
            "ExampleView.Left = ExampleView.Left",
            "ExampleView.Top = ExampleView.Top",
            "Debug.Print Err.Number");

        CollectionAssert.AreEqual(new[] { "Single", "0" }, printed, string.Join(" | ", printed));
    }

    [TestMethod]
    public async Task AModelessForm_IsShown_AndHidden()
    {
        RequireMicrosoftForms();
        var (world, apartment) = InProcess();
        using var _ = apartment;

        var printed = await RunAsync(world,
            "Debug.Print ExampleView.Visible",
            "ExampleView.Show vbModeless",
            "Debug.Print ExampleView.Visible",
            "ExampleView.Hide",
            "Debug.Print ExampleView.Visible");

        CollectionAssert.AreEqual(new[] { "False", "True", "False" }, printed);
    }

    [TestMethod]
    public async Task AControl_IsAnObjectOfTheForm_WhoseMembersAreCalled()
    {
        RequireMicrosoftForms();
        var (world, apartment) = InProcess();
        using var _ = apartment;

        // AmountBox's text is "", as MVVM's designer saved it and MS-VBA reads it (observed in Excel) - Microsoft Forms returns it as a null String.
        var printed = await RunAsync(world,
            "Debug.Print ExampleView.InsideWidth > 0",
            "Debug.Print TypeName(ExampleView.AmountBox), \"[\" & ExampleView.AmountBox.Text & \"]\"",
            "ExampleView.AmountBox.Text = \"42\"",
            "Debug.Print ExampleView.AmountBox.Text");

        CollectionAssert.AreEqual(new[] { "True", "TextBox       []", "42" }, printed, string.Join(" | ", printed));
    }

    [TestMethod]
    public async Task AModalForm_IsWaitedFor_UntilItsCloseButtonIsClicked()
    {
        RequireMicrosoftForms();
        var (world, apartment) = InProcess();
        using var _ = apartment;
        var caption = $"ExampleView {Guid.NewGuid():N}";

        // the form says when it is closed: the line after Show comes after it, as Show waits for a modal form, as the designer's ShowModal says it is.
        string[] code = ["Private Sub UserForm_QueryClose(Cancel As Integer, CloseMode As Integer)", "    Debug.Print \"closing\"", "End Sub"];
        var running = RunWithCodeAsync(world, code,
            $"ExampleView.Caption = \"{caption}\"",
            "ExampleView.Show",
            "Debug.Print \"shown, and closed\"");

        var window = await WindowOfAsync(caption);
        Assert.IsTrue(PostMessage(window, WM_CLOSE, IntPtr.Zero, IntPtr.Zero));
        CollectionAssert.AreEqual(new[] { "closing", "shown, and closed" }, await running.WaitAsync(SafetyCap));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AForm_ThroughAnExternalHost_IsHostedThere()
    {
        RequireMicrosoftForms();
        using var host = ExternalHosts.New();

        var printed = await RunAsync(ExternalHosts.WorldOf(host),
            "ExampleView.Caption = \"Remote\"",
            "Debug.Print ExampleView.Caption",
            "ExampleView.Show vbModeless",
            "Debug.Print ExampleView.Visible",
            "ExampleView.AmountBox.Text = \"7\"",
            "Debug.Print ExampleView.AmountBox.Text",
            "ExampleView.Hide",
            "Debug.Print ExampleView.Visible");

        CollectionAssert.AreEqual(new[] { "Remote", "True", "7", "False" }, printed);
    }

    // Observed in Excel: an unloaded form's window is gone; the default instance is made again, with its designer's caption, and a form an Unload leaves is one
    // whose designer's members fail, as MS-VBA's do (-2147418105).
    [TestMethod]
    public async Task AnUnloadedForm_IsGoneWithItsWindow()
    {
        RequireMicrosoftForms();
        var (world, apartment) = InProcess();
        using var _ = apartment;
        var caption = $"ExampleView {Guid.NewGuid():N}";

        var printed = await RunAsync(world,
            $"ExampleView.Caption = \"{caption}\"",
            "ExampleView.Show vbModeless",
            "Unload ExampleView",
            "Debug.Print ExampleView.Caption; ExampleView.Visible",
            "Dim f As ExampleView",
            "Set f = New ExampleView",
            "f.Caption = \"Another\"",
            "Unload f",
            "On Error Resume Next",
            "Debug.Print f.Caption",
            "Debug.Print Err.Number");

        // the statement that failed under On Error Resume Next prints nothing at all (L51).
        CollectionAssert.AreEqual(new[] { "ExampleViewFalse", "-2147418105" }, printed, string.Join(" | ", printed));
        Assert.AreEqual(IntPtr.Zero, FindWindow("RDCore.UserForm", caption), "the unloaded form's window is destroyed");
    }

    // a program that loads a UserForm, lets its state change, closes it, then asks its default instance for that state, as a smart-UI program does (MS-VBA):
    // Hide keeps the form, its controls' state and its variables; Unload lets the default instance go, unlike a Visual Basic 6.0 form's, so the next reference
    // makes another, with a second Initialize, its designer's controls and fresh variables, while a variable that held the first holds it still.
    [TestMethod]
    public async Task AUserFormsDefaultInstance_KeepsItsStateWhileHidden_AndIsANewOneAfterUnload()
    {
        RequireMicrosoftForms();
        var (world, apartment) = InProcess();
        using var _ = apartment;
        string[] code = ["Public Answer As String",
            "Private Sub UserForm_Initialize()", "    Debug.Print \"Initialize\"", "End Sub",
            "Private Sub UserForm_Terminate()", "    Debug.Print \"Terminate\"", "End Sub"];

        var printed = await RunWithCodeAsync(world, code,
            "Load ExampleView",
            "ExampleView.AmountBox.Text = \"typed\"",
            "ExampleView.Answer = \"ok\"",
            "ExampleView.Hide",
            "Debug.Print ExampleView.AmountBox.Text & \"/\" & ExampleView.Answer",
            "Dim f As ExampleView",
            "Set f = ExampleView",
            "Debug.Print f Is ExampleView",
            "Unload ExampleView",
            "Debug.Print \"[\" & ExampleView.Answer & \"]\"",
            "Debug.Print \"[\" & ExampleView.AmountBox.Text & \"]\"",
            "Debug.Print f Is ExampleView",
            "Debug.Print f.Answer",
            "Unload ExampleView",
            "Debug.Print \"end\"");

        CollectionAssert.AreEqual(new[] { "Initialize", "typed/ok", "True", "Terminate", "Initialize", "[]", "[]", "False", "ok", "Terminate", "end" },
            printed, string.Join(" | ", printed));
    }

    // a control raises its event inside the call that made it - Change while its Text is assigned - and the handler the form's code has for it runs then, inside it.
    [TestMethod]
    public async Task AControlsEvent_RunsTheHandlerNamedAfterIt()
    {
        RequireMicrosoftForms();
        var (world, apartment) = InProcess();
        using var _ = apartment;

        var printed = await RunWithCodeAsync(world, Handlers, "ExampleView.Show vbModeless", "ExampleView.AmountBox.Text = \"42\"", "Debug.Print \"after\"", "Unload ExampleView");

        CollectionAssert.AreEqual(new[] { "changed to 42", "after" }, printed, string.Join(" | ", printed));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AControlsEvent_ThroughAnExternalHost_RunsTheHandler()
    {
        RequireMicrosoftForms();
        using var host = ExternalHosts.New();

        var printed = await RunWithCodeAsync(ExternalHosts.WorldOf(host), Handlers, "ExampleView.Show vbModeless", "ExampleView.AmountBox.Text = \"7\"", "Debug.Print \"after\"", "Unload ExampleView");

        CollectionAssert.AreEqual(new[] { "changed to 7", "after" }, printed, string.Join(" | ", printed));
    }

    // what an object answers to is asked of it where it lives: in the external host (observed in Excel).
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AControl_ThroughAnExternalHost_IsTheExtenderItIsWrappedIn()
    {
        RequireMicrosoftForms();
        using var host = ExternalHosts.New();

        var printed = await RunWithCodeAsync(ExternalHosts.WorldOf(host), Handlers, "Debug.Print TypeOf ExampleView.AmountBox Is MSForms.Control",
            "Debug.Print TypeOf ExampleView.AmountBox Is MSForms.ComboBox", "Dim c As MSForms.Control", "Set c = ExampleView.AmountBox", "Debug.Print c.Name", "Unload ExampleView");

        CollectionAssert.AreEqual(new[] { "True", "False", "AmountBox" }, printed, string.Join(" | ", printed));
    }

    // a modal Show waits; a click on the form while it does is the answer to that call, and runs UserForm_Click inside it - which hides the form, which ends the wait.
    [TestMethod]
    public Task AClickOnAModalForm_RunsItsHandler_WhichCanHideIt() => AClickOnAModalForm_RunsItsHandler_WhichCanHideItAsync(false);

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public Task AClickOnAModalForm_RunsItsHandler_WhichCanHideIt_ThroughAnExternalHost() => AClickOnAModalForm_RunsItsHandler_WhichCanHideItAsync(true);

    private async Task AClickOnAModalForm_RunsItsHandler_WhichCanHideItAsync(bool external)
    {
        RequireMicrosoftForms();
        var (world, apartment) = InProcess();
        using var _ = apartment;
        using var host = ExternalHosts.New();
        var caption = $"ExampleView {Guid.NewGuid():N}";
        string[] code = ["Private Sub UserForm_Click()", "    Debug.Print \"form clicked\"", "    Me.Hide", "End Sub"];

        var running = RunWithCodeAsync(external ? ExternalHosts.WorldOf(host) : world, code, $"ExampleView.Caption = \"{caption}\"", "ExampleView.Show", "Debug.Print \"after\"");

        // the form's own window is the only child of the host's: a click on it, away from its controls, is the form's.
        var window = await WindowOfAsync(caption);
        var form = FindWindowEx(window, IntPtr.Zero, null, null);
        Assert.AreNotEqual(IntPtr.Zero, form);
        Assert.IsTrue(GetClientRect(form, out var client));
        var at = (IntPtr)(((client.Bottom - 4) << 16) | ((client.Right - 4) & 0xFFFF));
        Assert.IsTrue(PostMessage(form, 0x0201, (IntPtr)1, at));
        Assert.IsTrue(PostMessage(form, 0x0202, IntPtr.Zero, at));

        CollectionAssert.AreEqual(new[] { "form clicked", "after" }, await running.WaitAsync(SafetyCap));
    }

    // Observed in Excel: Show activates the form; showing another deactivates the first, then activates the other.
    [TestMethod]
    public async Task ShowingAForm_ActivatesIt_AndDeactivatesTheOneBefore()
    {
        RequireMicrosoftForms();
        var (world, apartment) = InProcess();
        using var _ = apartment;
        string[] code =
        [
            "Private Sub UserForm_Activate()", "    Debug.Print \"Activate \"; Me.Caption", "End Sub",
            "Private Sub UserForm_Deactivate()", "    Debug.Print \"Deactivate \"; Me.Caption", "End Sub",
        ];

        var printed = await RunWithCodeAsync(world, code,
            "ExampleView.Show vbModeless", "Dim other As ExampleView", "Set other = New ExampleView", "other.Caption = \"Other\"", "other.Show vbModeless",
            "Unload other", "Unload ExampleView");

        CollectionAssert.AreEqual(new[] { "Activate ExampleView", "Deactivate ExampleView", "Activate Other" }, printed, string.Join(" | ", printed));
    }

    // the close button asks the form (QueryClose, vbFormControlMenu = 0), which unloads it as Unload does - which ends a modal Show; a QueryClose that cancels keeps it.
    [TestMethod]
    public Task TheCloseButton_AsksTheForm_ThenUnloadsIt() => TheCloseButton_AsksTheForm_ThenUnloadsItAsync(false);

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public Task TheCloseButton_AsksTheForm_ThenUnloadsIt_ThroughAnExternalHost() => TheCloseButton_AsksTheForm_ThenUnloadsItAsync(true);

    private async Task TheCloseButton_AsksTheForm_ThenUnloadsItAsync(bool external)
    {
        RequireMicrosoftForms();
        var (world, apartment) = InProcess();
        using var _ = apartment;
        using var host = ExternalHosts.New();
        var caption = $"ExampleView {Guid.NewGuid():N}";
        string[] code =
        [
            "Private Asked As Long",
            "Private Sub UserForm_QueryClose(Cancel As Integer, CloseMode As Integer)", "    Asked = Asked + 1", "    Debug.Print \"QueryClose\"; CloseMode",
            "    If Asked = 1 Then Cancel = True", "End Sub",
            "Private Sub UserForm_Terminate()", "    Debug.Print \"Terminate\"", "End Sub",
        ];

        var running = RunWithCodeAsync(external ? ExternalHosts.WorldOf(host) : world, code, $"ExampleView.Caption = \"{caption}\"", "ExampleView.Show", "Debug.Print \"after\"");

        // the close button clicked twice: the window takes the clicks in the order they came. The first QueryClose cancels, so the form stays and Show still
        // waits, and the second is asked of it; had the first unloaded the form, the second would have gone with its window, and the program said so sooner.
        var window = await WindowOfAsync(caption);
        Assert.IsTrue(PostMessage(window, WM_CLOSE, IntPtr.Zero, IntPtr.Zero));
        Assert.IsTrue(PostMessage(window, WM_CLOSE, IntPtr.Zero, IntPtr.Zero));
        CollectionAssert.AreEqual(new[] { "QueryClose 0", "QueryClose 0", "Terminate", "after" }, await running.WaitAsync(SafetyCap));
        Assert.AreEqual(IntPtr.Zero, FindWindow("RDCore.UserForm", caption), "the unloaded form's window is destroyed");
    }

    // a class that holds the form in a WithEvents variable, assigned once the form is hosted: the close button still asks the form, which ends its Show.
    [TestMethod]
    public Task TheCloseButton_OfAFormAClassHoldsWithEvents_AsksTheForm() => TheCloseButton_OfAFormAClassHoldsWithEvents_AsksTheFormAsync(false);

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public Task TheCloseButton_OfAFormAClassHoldsWithEvents_AsksTheForm_ThroughAnExternalHost() => TheCloseButton_OfAFormAClassHoldsWithEvents_AsksTheFormAsync(true);

    private async Task TheCloseButton_OfAFormAClassHoldsWithEvents_AsksTheFormAsync(bool external)
    {
        RequireMicrosoftForms();
        var (world, apartment) = InProcess();
        using var _ = apartment;
        using var host = ExternalHosts.New();
        var caption = $"ExampleView {Guid.NewGuid():N}";
        string[] code =
        [
            "Public Event Closed()",
            "Private Sub UserForm_QueryClose(Cancel As Integer, CloseMode As Integer)", "    Debug.Print \"QueryClose\"; CloseMode", "    RaiseEvent Closed", "End Sub",
        ];
        (string Name, string Source)[] classes =
        [
            ("Owner", ModuleWorkspace.ClassModule(
                "Owner",
                "Private WithEvents Held As ExampleView",
                "Public Sub Run()", "    Set Held = ExampleView", "    Held.Show", "    Debug.Print \"shown\"", "End Sub",
                "Private Sub Held_Closed()", "    Debug.Print \"Closed\"", "End Sub")),
        ];

        var running = ModuleWorkspace.RunAsync(
            classes, Program($"ExampleView.Caption = \"{caption}\"", "Dim o As New Owner", "o.Run"),
            new ModuleWorkspace.WorkspaceLibraries(["MSForms"], Shipped, Outside: external ? ExternalHosts.WorldOf(host) : world), [ExampleView(code)]);

        var window = await WindowOfAsync(caption);
        Assert.IsTrue(PostMessage(window, WM_CLOSE, IntPtr.Zero, IntPtr.Zero));
        CollectionAssert.AreEqual(new[] { "QueryClose 0", "Closed", "shown" }, await running.WaitAsync(TimeSpan.FromSeconds(30)));
    }

    // a control added at run time, held by a WithEvents variable, and a handler named after it - which MS-VBA does not run (observed in Excel)
    private static readonly string[] Dynamic =
    [
        "Public WithEvents Chk As MSForms.CheckBox",
        "Private Sub Chk_Click()", "    Debug.Print \"ChkClick\"", "End Sub",
        "Private Sub Chk_Change()", "    Debug.Print \"ChkChange\"", "End Sub",
        "Private Sub Dyn1_Click()", "    Debug.Print \"Dyn1Click\"", "End Sub",
        "Public Sub AddCheck()", "    Set Chk = Me.Controls.Add(\"Forms.CheckBox.1\", \"Dyn1\", True)", "End Sub",
    ];

    // Observed in Excel: what Controls.Add and Controls.Remove do, as MS-VBA has it. ExampleView has 13 controls of its designer's.
    [TestMethod]
    [DataRow(new[] { "Debug.Print ExampleView.Controls.Count", "ExampleView.AddCheck", "Debug.Print ExampleView.Controls.Count", "Debug.Print TypeName(ExampleView.Chk)", "Debug.Print ExampleView.Chk.Name" },
        new[] { "13", "14", "CheckBox", "Dyn1" }, DisplayName = "Add, and what it returns")]
    [DataRow(new[] { "ExampleView.AddCheck", "ExampleView.Chk.Value = True" }, new[] { "ChkChange", "ChkClick" },
        DisplayName = "its events, to the WithEvents variable's handlers, not to one named after it")]
    [DataRow(new[] { "ExampleView.AddCheck", "Set ExampleView.Chk = Nothing", "ExampleView.Controls(\"Dyn1\").Value = True", "Debug.Print ExampleView.Controls(\"Dyn1\").Value" },
        new[] { "True" }, DisplayName = "nothing to handle them once the variable lets go")]
    [DataRow(new[] { "ExampleView.AddCheck", "Debug.Print TypeName(ExampleView.Controls(\"Dyn1\"))", "Debug.Print ExampleView.Controls(\"Dyn1\") Is ExampleView.Chk" },
        new[] { "CheckBox", "True" }, DisplayName = "the same object, by its name")]
    [DataRow(new[] { "ExampleView.AddCheck", "ExampleView.Controls.Remove \"Dyn1\"", "Debug.Print Err.Number", "Debug.Print ExampleView.Controls.Count",
        "Debug.Print ExampleView.Chk Is Nothing", "Debug.Print ExampleView.Chk.Name", "Debug.Print Err.Number" },
        new[] { "0", "13", "False", "-2147418113" }, DisplayName = "Remove, and the object it leaves")]
    [DataRow(new[] { "ExampleView.Controls.Remove \"AmountBox\"", "Debug.Print Err.Number", "Debug.Print ExampleView.Controls.Count" },
        new[] { "444", "13" }, DisplayName = "a control of the designer's cannot be removed")]
    [DataRow(new[] { "ExampleView.Controls.Remove 0", "Debug.Print Err.Number", "Debug.Print ExampleView.Controls.Count" },
        new[] { "444", "13" }, DisplayName = "by its position either")]
    [DataRow(new[] { "ExampleView.AddCheck", "ExampleView.AddCheck", "Debug.Print Err.Number", "Debug.Print ExampleView.Controls.Count" },
        new[] { "0", "15" }, DisplayName = "a name a control has is no error")]
    [DataRow(new[] { "ExampleView.Controls.Add \"Forms.Nope.1\"", "Debug.Print Err.Number" }, new[] { "-2147221005" }, DisplayName = "a class that is not registered")]
    [DataRow(new[] { "Dim c As Object", "Set c = ExampleView.Controls.Add(\"Forms.CheckBox.1\")", "Debug.Print c.Name", "Set c = ExampleView.Controls.Add(\"Forms.CheckBox.1\")", "Debug.Print c.Name" },
        new[] { "CheckBox1", "CheckBox2" }, DisplayName = "named after its class")]
    [DataRow(new[] { "Dim c As Object", "Set c = ExampleView.Controls.Add(\"Forms.CommandButton.1\", \"Go\")", "Debug.Print TypeName(c)", "Debug.Print ExampleView.Controls(\"Go\").Name",
        "ExampleView.Controls.Remove \"Go\"", "Debug.Print ExampleView.Controls.Count" }, new[] { "CommandButton", "Go", "13" }, DisplayName = "any class of Microsoft Forms")]
    [DataRow(new[] { "ExampleView.AddCheck", "Unload ExampleView", "Debug.Print ExampleView.Controls.Count" }, new[] { "13" }, DisplayName = "gone with the form")]
    [DataRow(new[] { "Debug.Print ExampleView.AmountBox.Left > 0", "ExampleView.AmountBox.Left = 3", "Debug.Print ExampleView.AmountBox.Left", "Debug.Print Err.Number" },
        new[] { "True", "3", "0" }, DisplayName = "the extender's members of a designer's control, which its class does not declare")]
    [DataRow(new[] { "Debug.Print TypeOf ExampleView.AmountBox Is MSForms.Control", "Debug.Print TypeOf ExampleView.AmountBox Is MSForms.TextBox",
        "Debug.Print TypeOf ExampleView.AmountBox Is MSForms.ComboBox", "Debug.Print TypeOf ExampleView.Controls(0) Is MSForms.Control" },
        new[] { "True", "True", "False", "True" }, DisplayName = "a control is the extender it is wrapped in, and its own class")]
    [DataRow(new[] { "Dim c As MSForms.Control", "Set c = ExampleView.AmountBox", "Debug.Print TypeName(c)", "Debug.Print c Is ExampleView.AmountBox", "Debug.Print c.Name",
        "Dim t As MSForms.TextBox", "Set t = c", "Debug.Print TypeName(t)" },
        new[] { "TextBox", "True", "AmountBox", "TextBox" }, DisplayName = "a variable of the extender's class holds the control")]
    [DataRow(new[] { "Dim c As MSForms.Control", "Set c = ExampleView", "Debug.Print Err.Number", "Dim d As Object", "Set d = CreateObject(\"Scripting.Dictionary\")",
        "Debug.Print TypeOf d Is MSForms.Control" },
        new[] { "13", "False" }, DisplayName = "a form, and an object of another library, are none")]
    // MVVM's SelectedItemText binding applies to a ComboBox's Text only where the two differ: an empty control's Text is "", which Microsoft Forms returns as a
    // null String (it read "0", the text of the number a number's default is, and the binding applied where MS-VBA's does not).
    [DataRow(new[] { "Debug.Print \"[\" & ExampleView.ComboBox1.Text & \"]\"", "Dim c As Variant", "c = CallByName(ExampleView.ComboBox1, \"Text\", VbGet)",
        "Debug.Print VarType(c) & \" \" & Len(c)", "Dim v As Variant", "v = \"\"", "Debug.Print v <> c" }, new[] { "[]", "8 0", "False" },
        DisplayName = "an empty ComboBox's Text is \"\"")]
    [DataRow(new[] { "Dim a(0 To 1) As Variant", "a(0) = \"x\"", "a(1) = \"y\"", "ExampleView.ComboBox1.List = a", "Dim c As Variant",
        "c = CallByName(ExampleView.ComboBox1, \"Text\", VbGet)", "Debug.Print \"[\" & c & \"]\" & VarType(c)", "Debug.Print ExampleView.ComboBox1.ListIndex",
        "Debug.Print \"[\" & ExampleView.ComboBox1.Value & \"]\"" }, new[] { "[]8", "-1", "[]" }, DisplayName = "and still is once it has a List")]
    public async Task ControlsAddedAtRunTime_AreWhatMSVBAMakesThem(string[] body, string[] printed)
    {
        RequireMicrosoftForms();
        var (world, apartment) = InProcess();
        using var _ = apartment;

        var actual = await RunWithCodeAsync(world, Dynamic, ["On Error Resume Next", .. body]);
        CollectionAssert.AreEqual(printed, actual, string.Join(" | ", actual));
    }

    // the handlers of the extender's events of two controls, AmountBox (the first in the tab order) and ComboBox1, as the Excel oracle's FocusForm has them; and Go,
    // which moves the focus as the program does, then lets the form take in what that posted (DoEvents), as the oracle's Go does.
    private static readonly string[] Focus =
    [
        "Public CancelExit As Boolean",
        "Public CancelUpdate As Boolean",
        "Private Sub UserForm_Initialize()", "    Debug.Print \"Initialize\"", "End Sub",
        "Private Sub UserForm_Activate()", "    Debug.Print \"Activate\"", "End Sub",
        "Private Sub UserForm_QueryClose(Cancel As Integer, CloseMode As Integer)", "    Debug.Print \"QueryClose\"; CloseMode", "End Sub",
        "Private Sub UserForm_Terminate()", "    Debug.Print \"Terminate\"", "End Sub",
        "Private Sub AmountBox_Enter()", "    Debug.Print \"AmountEnter\"", "End Sub",
        "Private Sub AmountBox_Exit(ByVal Cancel As MSForms.ReturnBoolean)", "    Debug.Print \"AmountExit\"", "    If CancelExit Then Cancel = True", "End Sub",
        "Private Sub AmountBox_BeforeUpdate(ByVal Cancel As MSForms.ReturnBoolean)", "    Debug.Print \"AmountBeforeUpdate\"", "    If CancelUpdate Then Cancel = True", "End Sub",
        "Private Sub AmountBox_AfterUpdate()", "    Debug.Print \"AmountAfterUpdate\"", "End Sub",
        "Private Sub AmountBox_Change()", "    Debug.Print \"AmountChange\"", "End Sub",
        "Private Sub ComboBox1_Enter()", "    Debug.Print \"ComboEnter\"", "End Sub",
        "Private Sub ComboBox1_Exit(ByVal Cancel As MSForms.ReturnBoolean)", "    Debug.Print \"ComboExit\"", "End Sub",
        "Public Sub Go(ByVal name As String)", "    Me.Controls(name).SetFocus", "    DoEvents", "End Sub",
    ];

    // Observed in Excel: the extender's events as the focus moves, in the order Excel raises them - by Microsoft Forms itself, and by the host when the form is unloaded.
    [TestMethod]
    [DataRow(new[] { "ExampleView.Show vbModeless", "Debug.Print ExampleView.ActiveControl.Name", "Unload ExampleView" },
        new[] { "Initialize", "AmountEnter", "Activate", "AmountBox", "QueryClose 1", "AmountExit", "Terminate" },
        DisplayName = "Show enters the first control before Activate, Unload exits it after QueryClose")]
    [DataRow(new[] { "ExampleView.Show vbModeless", "ExampleView.Go \"AmountBox\"", "ExampleView.Go \"ComboBox1\"", "ExampleView.Go \"AmountBox\"", "Unload ExampleView" },
        new[] { "Initialize", "AmountEnter", "Activate", "AmountExit", "ComboEnter", "ComboExit", "AmountEnter", "QueryClose 1", "AmountExit", "Terminate" },
        DisplayName = "a move exits one control and enters the next")]
    [DataRow(new[] { "ExampleView.Show vbModeless", "ExampleView.Go \"AmountBox\"", "ExampleView.AmountBox.Text = \"5\"", "ExampleView.Go \"ComboBox1\"", "Unload ExampleView" },
        new[] { "Initialize", "AmountEnter", "Activate", "AmountChange", "AmountBeforeUpdate", "AmountAfterUpdate", "AmountExit", "ComboEnter", "QueryClose 1",
            "ComboExit", "Terminate" },
        DisplayName = "a changed control is updated before it is exited")]
    [DataRow(new[] { "ExampleView.CancelExit = True", "ExampleView.Show vbModeless", "ExampleView.Go \"ComboBox1\"", "Debug.Print ExampleView.ActiveControl.Name",
        "ExampleView.CancelExit = False", "Unload ExampleView" },
        new[] { "Initialize", "AmountEnter", "Activate", "AmountExit", "AmountBox", "QueryClose 1", "AmountExit", "Terminate" },
        DisplayName = "Exit cancelled keeps the focus")]
    [DataRow(new[] { "ExampleView.CancelUpdate = True", "ExampleView.Show vbModeless", "ExampleView.AmountBox.Text = \"5\"", "ExampleView.Go \"ComboBox1\"",
        "Debug.Print ExampleView.ActiveControl.Name", "Debug.Print ExampleView.AmountBox.Text", "ExampleView.CancelUpdate = False", "Unload ExampleView" },
        new[] { "Initialize", "AmountEnter", "Activate", "AmountChange", "AmountBeforeUpdate", "AmountBox", "5", "QueryClose 1", "AmountBeforeUpdate", "AmountAfterUpdate",
            "AmountExit", "Terminate" },
        DisplayName = "BeforeUpdate cancelled keeps the focus, and the update pending")]
    [DataRow(new[] { "ExampleView.Show vbModeless", "ExampleView.Hide", "ExampleView.Show vbModeless", "Unload ExampleView" },
        new[] { "Initialize", "AmountEnter", "Activate", "Activate", "QueryClose 1", "AmountExit", "Terminate" },
        DisplayName = "Hide and Show again enter and exit nothing")]
    [DataRow(new[] { "Load ExampleView", "ExampleView.Go \"AmountBox\"", "ExampleView.Go \"ComboBox1\"", "Debug.Print Err.Number", "Unload ExampleView" },
        new[] { "Initialize", "AmountEnter", "AmountExit", "ComboEnter", "0", "QueryClose 1", "ComboExit", "Terminate" },
        DisplayName = "a form that is not shown")]
    [DataRow(new[] { "ExampleView.CancelExit = True", "ExampleView.Show vbModeless", "Unload ExampleView", "Debug.Print Err.Number" },
        new[] { "Initialize", "AmountEnter", "Activate", "QueryClose 1", "AmountExit", "Terminate", "0" },
        DisplayName = "Exit cancelled at Unload changes nothing")]
    [DataRow(new[] { "ExampleView.CancelUpdate = True", "ExampleView.Show vbModeless", "ExampleView.AmountBox.Text = \"5\"", "Unload ExampleView", "Debug.Print Err.Number" },
        new[] { "Initialize", "AmountEnter", "Activate", "AmountChange", "QueryClose 1", "AmountBeforeUpdate", "AmountBeforeUpdate", "AmountExit", "Terminate", "0" },
        DisplayName = "BeforeUpdate cancelled at Unload is asked once more, then not made")]
    [DataRow(new[] { "ExampleView.Show vbModeless", "ExampleView.Hide", "ExampleView.Go \"ComboBox1\"", "Debug.Print ExampleView.ActiveControl.Name", "Debug.Print \"shown\"",
        "ExampleView.Show vbModeless", "Unload ExampleView" },
        new[] { "Initialize", "AmountEnter", "Activate", "AmountExit", "ComboEnter", "ComboBox1", "shown", "Activate", "QueryClose 1", "ComboExit", "Terminate" },
        DisplayName = "the focus moves on a hidden form too")]
    [DataRow(new[] { "ExampleView.Show vbModeless", "ExampleView.Go \"ComboBox1\"", "ExampleView.AmountBox.Text = \"7\"", "DoEvents", "ExampleView.Go \"AmountBox\"",
        "ExampleView.Go \"ComboBox1\"", "Unload ExampleView" },
        new[] { "Initialize", "AmountEnter", "Activate", "AmountExit", "ComboEnter", "AmountChange", "ComboExit", "AmountEnter", "AmountExit", "ComboEnter", "QueryClose 1",
            "ComboExit", "Terminate" },
        DisplayName = "a change while the focus is elsewhere, pumped at once, is no update")]
    [DataRow(new[] { "Load ExampleView", "ExampleView.AmountBox.Text = \"1\"", "DoEvents", "Debug.Print \"pumped\"", "ExampleView.Show vbModeless", "Unload ExampleView" },
        new[] { "Initialize", "AmountChange", "pumped", "AmountEnter", "Activate", "QueryClose 1", "AmountExit", "Terminate" },
        DisplayName = "nothing is entered before Show, and a change pumped before it is no update")]
    [DataRow(new[] { "ExampleView.CancelExit = True", "ExampleView.Show vbModeless", "ExampleView.Controls(\"ComboBox1\").SetFocus", "Debug.Print Err.Number",
        "Debug.Print Err.Description", "Err.Clear", "Debug.Print ExampleView.ActiveControl.Name", "ExampleView.CancelExit = False", "Unload ExampleView" },
        new[] { "Initialize", "AmountEnter", "Activate", "AmountExit", "-2147467259", "Unspecified error.", "AmountBox", "QueryClose 1", "AmountExit", "Terminate" },
        DisplayName = "the SetFocus whose move Exit cancels fails")]
    [DataRow(new[] { "ExampleView.CancelUpdate = True", "ExampleView.Show vbModeless", "ExampleView.AmountBox.Text = \"5\"", "ExampleView.Controls(\"ComboBox1\").SetFocus",
        "Debug.Print Err.Number", "Debug.Print Err.Description", "Err.Clear", "ExampleView.CancelUpdate = False", "Unload ExampleView" },
        new[] { "Initialize", "AmountEnter", "Activate", "AmountChange", "AmountBeforeUpdate", "-2147467259", "Unspecified error.", "QueryClose 1", "AmountBeforeUpdate",
            "AmountAfterUpdate", "AmountExit", "Terminate" },
        DisplayName = "the SetFocus whose move BeforeUpdate cancels fails")]
    public async Task TheExtendersEvents_FollowTheFocus_AsMSVBARaisesThem(string[] body, string[] printed)
    {
        RequireMicrosoftForms();
        var (world, apartment) = InProcess();
        using var _ = apartment;

        var actual = await RunWithCodeAsync(world, Focus, ["On Error Resume Next", .. body]);
        CollectionAssert.AreEqual(printed, actual, string.Join(" | ", actual));
    }

    // Observed in Excel: the same changes as in the test above, with nothing pumped between the program's statements - which MS-VBA does not do until DoEvents, a modal Show
    // or the program's end, and Microsoft Forms then counts the change as the focused control's.
    // MS-VBA dispatches no message while a program runs: a change Microsoft Forms posts, nothing pumped, is the next focused control's update (E09, E12, against E14, E15).
    [TestMethod]
    [DataRow(new[] { "ExampleView.Show vbModeless", "ExampleView.Go \"ComboBox1\"", "ExampleView.AmountBox.Text = \"7\"", "ExampleView.Go \"AmountBox\"", "ExampleView.Go \"ComboBox1\"",
        "Unload ExampleView" },
        new[] { "Initialize", "AmountEnter", "Activate", "AmountExit", "ComboEnter", "AmountChange", "ComboExit", "AmountEnter", "AmountBeforeUpdate",
            "AmountAfterUpdate", "AmountExit", "ComboEnter", "QueryClose 1", "ComboExit", "Terminate" },
        DisplayName = "a change while the focus is elsewhere is updated when the control is next exited")]
    [DataRow(new[] { "Load ExampleView", "Debug.Print \"afterLoad\"", "ExampleView.AmountBox.Text = \"1\"", "Debug.Print \"afterText\"", "ExampleView.Show vbModeless",
        "Debug.Print \"afterShow\"", "Unload ExampleView" },
        new[] { "Initialize", "afterLoad", "AmountChange", "afterText", "AmountEnter", "AmountBeforeUpdate", "AmountAfterUpdate", "Activate", "afterShow", "QueryClose 1",
            "AmountExit", "Terminate" },
        DisplayName = "a change before Show, not pumped, is updated when Show enters the control")]
    public async Task TheExtendersEvents_OfAChangeNothingPumped_AreMSVBAs(string[] body, string[] printed)
    {
        RequireMicrosoftForms();
        var (world, apartment) = InProcess();
        using var _ = apartment;

        var actual = await RunWithCodeAsync(world, Focus, ["On Error Resume Next", .. body]);
        CollectionAssert.AreEqual(printed, actual, string.Join(" | ", actual));
    }

    // Observed in Excel: the Cancel argument is an object of Microsoft Forms' that says it is an IReturnBoolean, and has no class to say otherwise.
    [TestMethod]
    [Ignore("TypeName of a server's object names the class the runtime binds it as (the parameter's ReturnBoolean), or the class whose default interface the object answers to; MS-VBA names the interface an object without class information says it is (IReturnBoolean). Follow-up.")]
    public async Task TheCancelArgument_IsNamedAsTheObjectSaysItIs()
    {
        RequireMicrosoftForms();
        var (world, apartment) = InProcess();
        using var _ = apartment;
        string[] code = ["Private Sub AmountBox_Exit(ByVal Cancel As MSForms.ReturnBoolean)", "    Debug.Print TypeName(Cancel)", "End Sub"];

        CollectionAssert.AreEqual(new[] { "IReturnBoolean" }, await RunWithCodeAsync(world, code, "ExampleView.Show vbModeless", "Unload ExampleView"));
    }

    // the Cancel argument is Microsoft Forms' object, in the external host, which the handler's assignment reaches across the process; the SetFocus whose move is
    // cancelled fails, as Excel's does.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AChangeNothingPumped_ThroughAnExternalHost_IsTheNextUpdate()
    {
        // E09 where the forms are: the external host holds their messages while the program runs, and DoEvents (Go's) dispatches them.
        RequireMicrosoftForms();
        using var host = ExternalHosts.New();

        var actual = await RunWithCodeAsync(ExternalHosts.WorldOf(host), Focus, "On Error Resume Next", "ExampleView.Show vbModeless", "ExampleView.Go \"ComboBox1\"",
            "ExampleView.AmountBox.Text = \"7\"", "ExampleView.Go \"AmountBox\"", "ExampleView.Go \"ComboBox1\"", "Unload ExampleView");

        CollectionAssert.AreEqual(new[]
        {
            "Initialize", "AmountEnter", "Activate", "AmountExit", "ComboEnter", "AmountChange", "ComboExit", "AmountEnter", "AmountBeforeUpdate",
            "AmountAfterUpdate", "AmountExit", "ComboEnter", "QueryClose 1", "ComboExit", "Terminate",
        }, actual, string.Join(" | ", actual));
    }

    // the forms of a world, which let its external host start when the first one is created, and not before.
    private sealed class StartedByTheFirstForm(RDCore.External.Forms.IFormHost forms, Action starting) : RDCore.External.Forms.IFormHost
    {
        public bool IsAvailable => forms.IsAvailable;

        public bool HostsVisualBasic6Forms => forms.HostsVisualBasic6Forms;

        public object Create(RDCore.External.Forms.FormDefinition form)
        {
            starting();
            return forms.Create(form);
        }

        public void Show(object form, bool modal, object? owner = null) => forms.Show(form, modal, owner);

        public void Hide(object form) => forms.Hide(form);

        public bool IsShown(object form) => forms.IsShown(form);

        public string GetCaption(object form) => forms.GetCaption(form);

        public void SetCaption(object form, string caption) => forms.SetCaption(form, caption);

        public RDCore.External.Forms.FormBounds GetBounds(object form) => forms.GetBounds(form);

        public void SetBounds(object form, RDCore.External.Forms.FormBounds bounds) => forms.SetBounds(form, bounds);

        public void Leave(object form) => forms.Leave(form);

        public void Destroy(object form) => forms.Destroy(form);

        public void Hold(bool running) => forms.Hold(running);

        public void DoEvents() => forms.DoEvents();
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AChangeNothingPumped_ThroughAnExternalHostTheFirstFormStarts_IsTheNextUpdate()
    {
        // the host the run got ready as it started is not up when the program creates its first form, which starts it: the program runs, and the forms'
        // messages wait all the same.
        RequireMicrosoftForms();
        using var canStart = new ManualResetEventSlim(false);
        using var host = ExternalHosts.New(() => canStart.IsSet);

        var world = ExternalHosts.WorldOf(host, servers => new StartedByTheFirstForm(servers, canStart.Set));
        var actual = await RunWithCodeAsync(world, Focus, "On Error Resume Next", "ExampleView.Show vbModeless", "ExampleView.Go \"ComboBox1\"",
            "ExampleView.AmountBox.Text = \"7\"", "ExampleView.Go \"AmountBox\"", "ExampleView.Go \"ComboBox1\"", "Unload ExampleView");

        CollectionAssert.AreEqual(new[]
        {
            "Initialize", "AmountEnter", "Activate", "AmountExit", "ComboEnter", "AmountChange", "ComboExit", "AmountEnter", "AmountBeforeUpdate",
            "AmountAfterUpdate", "AmountExit", "ComboEnter", "QueryClose 1", "ComboExit", "Terminate",
        }, actual, string.Join(" | ", actual));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task TheExtendersEvents_ThroughAnExternalHost_AreCancelled()
    {
        RequireMicrosoftForms();
        using var host = ExternalHosts.New();

        var actual = await RunWithCodeAsync(ExternalHosts.WorldOf(host), Focus, "On Error Resume Next",
            "ExampleView.CancelExit = True", "ExampleView.Show vbModeless", "ExampleView.Go \"ComboBox1\"", "Debug.Print Err.Number", "Err.Clear",
            "Debug.Print ExampleView.ActiveControl.Name", "ExampleView.CancelExit = False",
            "ExampleView.CancelUpdate = True", "ExampleView.AmountBox.Text = \"5\"", "ExampleView.Go \"ComboBox1\"", "Debug.Print Err.Number", "Err.Clear",
            "Debug.Print ExampleView.ActiveControl.Name", "ExampleView.CancelUpdate = False",
            "ExampleView.Go \"ComboBox1\"", "Debug.Print Err.Number", "Unload ExampleView");

        CollectionAssert.AreEqual(new[]
        {
            "Initialize", "AmountEnter", "Activate", "AmountExit", "-2147467259", "AmountBox", "AmountChange", "AmountBeforeUpdate", "-2147467259", "AmountBox",
            "AmountBeforeUpdate", "AmountAfterUpdate", "AmountExit", "ComboEnter", "0", "QueryClose 1", "ComboExit", "Terminate",
        }, actual, string.Join(" | ", actual));
    }

    // a sink a program connects to a control itself, as MVVM's ControlEventsPunk does: shlwapi's ConnectToConnectionPoint, IDispatch, and members by the dispatch
    // identifiers of VBA's extender (and Change's, 2). Kind 0 connects IDispatch's point, 1 Microsoft Forms' ControlEvents'.
    private static readonly (string Name, string Source) Punk = ("Punk", ModuleWorkspace.ClassModule("Punk",
        "Option Explicit",
        "Private Type GUID", "    Data1 As Long", "    Data2 As Integer", "    Data3 As Integer", "    Data4(0 To 7) As Byte", "End Type",
        "Private Declare PtrSafe Function ConnectToConnectionPoint Lib \"shlwapi\" Alias \"#168\" (ByVal Punk As stdole.IUnknown, ByRef riidEvent As GUID, ByVal fConnect As Long, ByVal PunkTarget As stdole.IUnknown, ByRef pdwCookie As Long, Optional ByVal ppcpOut As LongPtr) As Long",
        "Public Tag As String",
        "Public CancelExit As Boolean",
        "Public CancelUpdate As Boolean",
        "Private Target As Object",
        "Private Cookie As Long",
        "Private Iid As GUID",
        "Public Function Connect(ByVal t As Object, ByVal kind As Long) As Long",
        "    Set Target = t",
        "    If kind = 0 Then",
        "        Iid.Data1 = &H20400: Iid.Data4(0) = &HC0: Iid.Data4(7) = &H46",
        "    Else",
        "        Iid.Data1 = &H9A4BBF53: Iid.Data2 = &H4E46: Iid.Data3 = &H101B: Iid.Data4(0) = &H8B: Iid.Data4(1) = &HBD: Iid.Data4(3) = &HAA: Iid.Data4(5) = &H3E: Iid.Data4(6) = &H3B: Iid.Data4(7) = &H29",
        "    End If",
        "    Connect = ConnectToConnectionPoint(Me, Iid, 1, t, Cookie, 0)",
        "End Function",
        "Public Function Disconnect() As Long", "    Disconnect = ConnectToConnectionPoint(Me, Iid, 0, Target, Cookie, 0)", "End Function",
        "Public Property Get CookieValue() As Long", "    CookieValue = Cookie", "End Property",
        "Public Sub OnAfterUpdate()", "Attribute OnAfterUpdate.VB_UserMemId = -2147384832", "    Debug.Print Tag & \"AfterUpdate\"", "End Sub",
        "Public Sub OnBeforeUpdate(ByVal Cancel As MSForms.IReturnBoolean)", "Attribute OnBeforeUpdate.VB_UserMemId = -2147384831", "    Debug.Print Tag & \"BeforeUpdate\"",
        "    If CancelUpdate Then Cancel.Value = True", "End Sub",
        "Public Sub OnEnter()", "Attribute OnEnter.VB_UserMemId = -2147384830", "    Debug.Print Tag & \"Enter\"", "End Sub",
        "Public Sub OnExit(ByVal Cancel As MSForms.IReturnBoolean)", "Attribute OnExit.VB_UserMemId = -2147384829", "    Debug.Print Tag & \"Exit\"",
        "    If CancelExit Then Cancel.Value = True", "End Sub",
        "Public Sub OnEnter82()", "Attribute OnEnter82.VB_UserMemId = -2147384318", "    Debug.Print Tag & \"Enter82\"", "End Sub",
        "Public Sub OnChange()", "Attribute OnChange.VB_UserMemId = 2", "    Debug.Print Tag & \"Change\"", "End Sub"));

    // Observed in Excel: what a connected sink is called for, and when, and what ConnectToConnectionPoint returns.
    [TestMethod]
    [DataRow(new[] { "Dim p As New Punk", "p.Tag = \"P:\"", "Debug.Print p.Connect(ExampleView.AmountBox, 0)", "Debug.Print p.CookieValue <> 0", "ExampleView.Show vbModeless",
        "ExampleView.Go \"ComboBox1\"", "ExampleView.Go \"AmountBox\"", "ExampleView.AmountBox.Text = \"5\"", "ExampleView.Go \"ComboBox1\"", "Debug.Print p.Disconnect",
        "ExampleView.Go \"AmountBox\"", "Unload ExampleView" },
        new[] { "Initialize", "0", "True", "AmountEnter", "P:Enter", "Activate", "AmountExit", "P:Exit", "ComboEnter", "ComboExit", "AmountEnter", "P:Enter", "AmountChange",
            "P:Change", "AmountBeforeUpdate", "P:BeforeUpdate", "AmountAfterUpdate", "P:AfterUpdate", "AmountExit", "P:Exit", "ComboEnter", "0", "ComboExit", "AmountEnter",
            "QueryClose 1", "AmountExit", "Terminate" },
        DisplayName = "the extender's events and the control's own, after the form's handler, until it is disconnected")]
    [DataRow(new[] { "Dim p As New Punk", "p.Tag = \"P:\"", "Debug.Print p.Connect(ExampleView.AmountBox, 1)", "Debug.Print p.CookieValue", "ExampleView.Show vbModeless",
        "ExampleView.Go \"ComboBox1\"", "Unload ExampleView" },
        new[] { "Initialize", "-2147467262", "0", "AmountEnter", "Activate", "AmountExit", "ComboEnter", "QueryClose 1", "ComboExit", "Terminate" },
        DisplayName = "an interface other than IDispatch is E_NOINTERFACE")]
    [DataRow(new[] { "Dim p As New Punk", "p.Tag = \"P:\"", "Debug.Print p.Connect(ExampleView.Controls(\"AmountBox\"), 0)", "p.CancelExit = True", "ExampleView.Show vbModeless",
        "ExampleView.Go \"ComboBox1\"", "Debug.Print Err.Number", "Err.Clear", "Debug.Print ExampleView.ActiveControl.Name", "p.CancelExit = False", "Unload ExampleView" },
        new[] { "Initialize", "0", "AmountEnter", "P:Enter", "Activate", "AmountExit", "P:Exit", "-2147467259", "AmountBox", "QueryClose 1", "AmountExit", "P:Exit", "Terminate" },
        DisplayName = "the sink cancels Exit")]
    [DataRow(new[] { "Dim p As New Punk", "p.Tag = \"P:\"", "Debug.Print p.Connect(ExampleView.AmountBox, 0)", "p.CancelUpdate = True", "ExampleView.Show vbModeless",
        "ExampleView.AmountBox.Text = \"5\"", "ExampleView.Go \"ComboBox1\"", "Debug.Print Err.Number", "Err.Clear", "p.CancelUpdate = False", "Unload ExampleView" },
        new[] { "Initialize", "0", "AmountEnter", "P:Enter", "Activate", "AmountChange", "P:Change", "AmountBeforeUpdate", "P:BeforeUpdate", "-2147467259", "QueryClose 1",
            "AmountBeforeUpdate", "P:BeforeUpdate", "AmountAfterUpdate", "P:AfterUpdate", "AmountExit", "P:Exit", "Terminate" },
        DisplayName = "the sink cancels BeforeUpdate")]
    [DataRow(new[] { "Dim p As New Punk", "Dim q As New Punk", "p.Tag = \"P:\"", "q.Tag = \"Q:\"", "Debug.Print p.Connect(ExampleView.AmountBox, 0)",
        "Debug.Print q.Connect(ExampleView.AmountBox, 0)", "Debug.Print p.CookieValue <> q.CookieValue", "ExampleView.Show vbModeless", "ExampleView.Go \"ComboBox1\"",
        "Unload ExampleView" },
        new[] { "Initialize", "0", "0", "True", "AmountEnter", "P:Enter", "Q:Enter", "Activate", "AmountExit", "P:Exit", "Q:Exit", "ComboEnter", "QueryClose 1", "ComboExit",
            "Terminate" },
        DisplayName = "two sinks, in the order they were connected")]
    [DataRow(new[] { "Dim p As New Punk", "p.Tag = \"P:\"", "ExampleView.Show vbModeless", "Debug.Print p.Connect(ExampleView.AmountBox, 0)", "ExampleView.Go \"ComboBox1\"",
        "Set p = Nothing", "ExampleView.Go \"AmountBox\"", "Unload ExampleView" },
        new[] { "Initialize", "AmountEnter", "Activate", "0", "AmountExit", "P:Exit", "ComboEnter", "ComboExit", "AmountEnter", "P:Enter", "QueryClose 1", "AmountExit", "P:Exit",
            "Terminate" },
        DisplayName = "the connection holds the sink the program let go of")]
    [DataRow(new[] { "Dim p As New Punk", "Dim c As Collection", "Set c = New Collection", "Debug.Print p.Connect(c, 0)", "Debug.Print Err.Number", "Debug.Print p.CookieValue" },
        new[] { "-2147467262", "0", "0" },
        DisplayName = "an object that has no connection points is E_NOINTERFACE")]
    [DataRow(new[] { "Dim p As New Punk", "Debug.Print p.Connect(ExampleView.AmountBox, 0)", "Debug.Print p.Disconnect", "Debug.Print p.Disconnect", "Unload ExampleView" },
        new[] { "Initialize", "0", "0", "0", "QueryClose 1", "Terminate" },
        DisplayName = "disconnecting, twice")]
    public async Task ASinkConnectedToAControl_IsCalledAsMSVBACallsIt(string[] body, string[] printed)
    {
        RequireMicrosoftForms();
        var (world, apartment) = InProcess();
        using var _ = apartment;

        var actual = await ModuleWorkspace.RunAsync(
            [Punk], Program(["On Error Resume Next", .. body]), new ModuleWorkspace.WorkspaceLibraries(["MSForms", "stdole"], Shipped, Outside: world), [ExampleView(Focus)]);
        CollectionAssert.AreEqual(printed, actual, string.Join(" | ", actual));
    }

    // MVVM's ControlEventsPunk keeps the interface and the cookie in the fields of a record (`This`), which ConnectToConnectionPoint reads and writes by reference.
    private static readonly (string Name, string Source) RecordPunk = ("RecordPunk", ModuleWorkspace.ClassModule("RecordPunk",
        "Option Explicit",
        "Private Type GUID", "    Data1 As Long", "    Data2 As Integer", "    Data3 As Integer", "    Data4(0 To 7) As Byte", "End Type",
        "Private Type TState", "    RefIID As GUID", "    Target As Object", "    Cookie As Long", "End Type",
        "Private This As TState",
        "Private Declare PtrSafe Function ConnectToConnectionPoint Lib \"shlwapi\" Alias \"#168\" (ByVal Punk As stdole.IUnknown, ByRef riidEvent As GUID, ByVal fConnect As Long, ByVal PunkTarget As stdole.IUnknown, ByRef pdwCookie As Long, Optional ByVal ppcpOut As LongPtr) As Long",
        "Public Function Connect(ByVal t As Object) As Long",
        "    Set This.Target = t",
        "    This.RefIID.Data1 = &H20400: This.RefIID.Data4(0) = &HC0: This.RefIID.Data4(7) = &H46",
        "    Connect = ConnectToConnectionPoint(Me, This.RefIID, 1, This.Target, This.Cookie, 0&)",
        "End Function",
        "Public Function Disconnect() As Long", "    Disconnect = ConnectToConnectionPoint(Me, This.RefIID, 0, This.Target, This.Cookie, 0&)", "End Function",
        "Public Property Get CookieValue() As Long", "    CookieValue = This.Cookie", "End Property",
        "Public Sub OnEnter()", "Attribute OnEnter.VB_UserMemId = -2147384830", "    Debug.Print \"R:Enter\"", "End Sub"));

    [TestMethod]
    public async Task ASinkThatKeepsItsStateInARecord_IsConnected_AndDisconnected()
    {
        RequireMicrosoftForms();
        var (world, apartment) = InProcess();
        using var _ = apartment;

        var actual = await ModuleWorkspace.RunAsync([RecordPunk], Program(["On Error Resume Next", "Dim p As New RecordPunk", "Debug.Print p.Connect(ExampleView.AmountBox)",
            "Debug.Print p.CookieValue <> 0", "ExampleView.Show vbModeless", "ExampleView.Go \"ComboBox1\"", "Debug.Print p.Disconnect", "ExampleView.Go \"AmountBox\"",
            "Debug.Print Err.Number", "Unload ExampleView"]),
            new ModuleWorkspace.WorkspaceLibraries(["MSForms", "stdole"], Shipped, Outside: world), [ExampleView(Focus)]);
        CollectionAssert.AreEqual(new[] { "Initialize", "0", "True", "AmountEnter", "R:Enter", "Activate", "AmountExit", "ComboEnter", "0", "ComboExit", "AmountEnter",
            "0", "QueryClose 1", "AmountExit", "Terminate" }, actual, string.Join(" | ", actual));
    }

    // the dispatch identifier an event is raised with crosses from the external host with it, and the sink's Cancel is Microsoft Forms' object there.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ASinkConnectedToAControl_ThroughAnExternalHost_IsCalledByTheIdentifierTheEventIsRaisedWith()
    {
        RequireMicrosoftForms();
        using var host = ExternalHosts.New();

        var actual = await ModuleWorkspace.RunAsync(
            [Punk],
            Program("On Error Resume Next", "Dim p As New Punk", "p.Tag = \"P:\"", "Debug.Print p.Connect(ExampleView.AmountBox, 0)", "p.CancelExit = True",
                "ExampleView.Show vbModeless", "ExampleView.AmountBox.Text = \"5\"", "ExampleView.Go \"ComboBox1\"", "Debug.Print Err.Number", "Err.Clear", "p.CancelExit = False",
                "Debug.Print p.Disconnect", "Unload ExampleView"),
            new ModuleWorkspace.WorkspaceLibraries(["MSForms", "stdole"], Shipped, Outside: ExternalHosts.WorldOf(host)), [ExampleView(Focus)]);

        CollectionAssert.AreEqual(new[]
        {
            "Initialize", "0", "AmountEnter", "P:Enter", "Activate", "AmountChange", "P:Change", "AmountBeforeUpdate", "P:BeforeUpdate", "AmountAfterUpdate", "P:AfterUpdate",
            "AmountExit", "P:Exit", "-2147467259", "0", "QueryClose 1", "AmountExit", "Terminate",
        }, actual, string.Join(" | ", actual));
    }

    // observed in Excel: a change of Width or Height raises Resize inside the assignment, on a form that is hidden too.
    [TestMethod]
    public Task AWidthOrHeightSetFromCode_RunsUserFormResize_InsideTheAssignment() => AWidthOrHeightSetFromCode_RunsUserFormResizeAsync(false);

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public Task AWidthOrHeightSetFromCode_RunsUserFormResize_ThroughAnExternalHost() => AWidthOrHeightSetFromCode_RunsUserFormResizeAsync(true);

    private async Task AWidthOrHeightSetFromCode_RunsUserFormResizeAsync(bool external)
    {
        RequireMicrosoftForms();
        var (world, apartment) = InProcess();
        using var _ = apartment;
        using var host = ExternalHosts.New();

        var printed = await RunWithCodeAsync(external ? ExternalHosts.WorldOf(host) : world, Resizes,
            "Debug.Print \"before\"", "ExampleView.Width = 300", "Debug.Print \"width\"", "ExampleView.Height = 220", "Debug.Print \"height\"");

        CollectionAssert.AreEqual(new[] { "before", "Resize", "width", "Resize", "height" }, printed, string.Join(" | ", printed));
    }

    // the inside is the new one: the width, less the window's borders.
    [TestMethod]
    public async Task AResizeHandler_ReadsTheSizeThatWasSet()
    {
        RequireMicrosoftForms();
        var (world, apartment) = InProcess();
        using var _ = apartment;
        string[] code =
        [
            "Private Sub UserForm_Resize()", "    Debug.Print Me.Width & \" \" & (Me.InsideWidth > Me.Width - 20 And Me.InsideWidth < Me.Width)", "End Sub",
        ];

        var printed = await RunWithCodeAsync(world, code, "ExampleView.Width = 400.1");

        CollectionAssert.AreEqual(new[] { "400.1 True" }, printed, string.Join(" | ", printed));
    }

    // observed in Excel: no Resize for the size the form has, for less than a pixel more, or for a new place.
    [TestMethod]
    public async Task TheSizeItHas_OrANewPlace_RunsNoResize()
    {
        RequireMicrosoftForms();
        var (world, apartment) = InProcess();
        using var _ = apartment;

        var printed = await RunWithCodeAsync(world, Resizes,
            "ExampleView.Width = 300", "ExampleView.Width = ExampleView.Width", "ExampleView.Width = 300.1", "ExampleView.Left = 50", "ExampleView.Top = 50",
            "Debug.Print \"after\"");

        CollectionAssert.AreEqual(new[] { "Resize", "after" }, printed, string.Join(" | ", printed));
    }

    // observed in Excel: a size set in Resize raises another inside the first. What the handler sets is compared with the size it was raised for.
    [TestMethod]
    public async Task AResizeHandlerThatSetsAnotherSize_RunsOnceMore()
    {
        RequireMicrosoftForms();
        var (world, apartment) = InProcess();
        using var _ = apartment;
        string[] code =
        [
            "Private Runs As Long",
            "Private Sub UserForm_Resize()", "    Runs = Runs + 1", "    Debug.Print \"Resize \" & Me.Width",
            "    If Runs = 1 Then", "        Me.Width = Me.Width", "        Me.Width = 350", "        Debug.Print \"set\"", "    End If",
            "End Sub",
        ];

        var printed = await RunWithCodeAsync(world, code, "ExampleView.Width = 300", "ExampleView.Width = 350", "Debug.Print \"after\"");

        CollectionAssert.AreEqual(new[] { "Resize 300", "Resize 350", "set", "after" }, printed, string.Join(" | ", printed));
    }

    // observed in Excel: Load and Show raise no Resize.
    [TestMethod]
    public async Task LoadingAndShowingAForm_RunsNoResize()
    {
        RequireMicrosoftForms();
        var (world, apartment) = InProcess();
        using var _ = apartment;

        var printed = await RunWithCodeAsync(world, Resizes,
            "Load ExampleView", "ExampleView.Width = ExampleView.Width", "ExampleView.Show vbModeless", "DoEvents", "Debug.Print \"shown\"",
            "ExampleView.Width = 300", "Unload ExampleView");

        CollectionAssert.AreEqual(new[] { "shown", "Resize" }, printed, string.Join(" | ", printed));
    }

    // observed in Excel: a size set in Initialize raises Resize there.
    [TestMethod]
    public async Task AWidthSetInInitialize_RunsUserFormResizeThere()
    {
        RequireMicrosoftForms();
        var (world, apartment) = InProcess();
        using var _ = apartment;
        string[] code = ["Private Sub UserForm_Initialize()", "    Me.Width = 300", "    Debug.Print \"set\"", "End Sub", .. Resizes];

        var printed = await RunWithCodeAsync(world, code, "ExampleView.Show vbModeless", "Debug.Print \"shown\"", "Unload ExampleView");

        CollectionAssert.AreEqual(new[] { "Resize", "set", "shown" }, printed, string.Join(" | ", printed));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task UserFormResize_RunsInEitherEngine(VBExecutionEngine engine)
    {
        RequireMicrosoftForms();
        var (world, apartment) = InProcess();
        using var _ = apartment;
        string[] printed = [];

        await ModuleWorkspace.InspectAsync([], Program("ExampleView.Width = 300", "Debug.Print \"after\""), (_, result, _) =>
        {
            printed = [.. result.Output.Select(line => line.Trim())];
            return Task.CompletedTask;
        }, libraries: new ModuleWorkspace.WorkspaceLibraries(["MSForms"], Shipped, Outside: world), engine: engine, forms: [ExampleView(Resizes)]);

        CollectionAssert.AreEqual(new[] { "Resize", "after" }, printed, string.Join(" | ", printed));
    }

    // observed in Excel for a size set by Main: an error that UserForm_Resize leaves ends the program, whatever On Error the code that sets the size has. A
    // form shown modal is hidden for it.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("ExampleView.Width = 300", "Resize", DisplayName = "a size set by Main")]
    [DataRow("ExampleView.Show vbModal", "Activate | Resize", DisplayName = "a size set in UserForm_Activate, shown modal")]
    [DataRow("ExampleView.Show vbModeless", "Activate | Resize", DisplayName = "a size set in UserForm_Activate, shown modeless")]
    public async Task AnErrorInUserFormResize_EndsTheProgram(string raises, string expected)
    {
        RequireMicrosoftForms();
        string[] code =
        [
            "Private Sub UserForm_Activate()", "    On Error Resume Next", "    Debug.Print \"Activate\"", "    Me.Width = 300", "    Debug.Print \"set\"",
            "    Me.Hide", "End Sub",
            "Private Sub UserForm_Resize()", "    Debug.Print \"Resize\"", "    Err.Raise 1000", "End Sub",
        ];
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var (world, apartment) = InProcess();
            using var _ = apartment;
            await ModuleWorkspace.InspectAsync([], Program("On Error Resume Next", raises, "Debug.Print \"after\""), (_, result, _) =>
            {
                Assert.AreEqual(expected, string.Join(" | ", result.Output.Select(line => line.Trim())), engine.ToString());
                Assert.AreEqual((ExecutionOutcome.RuntimeError, 1000), (result.Outcome, result.ErrorNumber), $"{engine}: {result.ErrorMessage}");
                return Task.CompletedTask;
            }, libraries: new ModuleWorkspace.WorkspaceLibraries(["MSForms"], Shipped, Outside: world), engine: engine, forms: [ExampleView(code)]);
        }
    }

    // Move moves and sizes the form's window; a side it is not given stays as it is. The sides are multiples of 3 points, a whole number of pixels at the
    // usual DPIs.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public Task Move_MovesAndSizesTheFormsWindow() => Move_MovesAndSizesTheFormsWindowAsync(false);

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public Task Move_MovesAndSizesTheFormsWindow_ThroughAnExternalHost() => Move_MovesAndSizesTheFormsWindowAsync(true);

    private async Task Move_MovesAndSizesTheFormsWindowAsync(bool external)
    {
        RequireMicrosoftForms();
        var (world, apartment) = InProcess();
        using var _ = apartment;
        using var host = ExternalHosts.New();
        const string Bounds = "Debug.Print ExampleView.Left & \" \" & ExampleView.Top & \" \" & ExampleView.Width & \" \" & ExampleView.Height";

        var printed = await RunAsync(external ? ExternalHosts.WorldOf(host) : world,
            "ExampleView.Move 90, 60, 300, 210",
            Bounds,
            "ExampleView.Move 93",
            Bounds);

        CollectionAssert.AreEqual(new[] { "90 60 300 210", "93 60 300 210" }, printed, string.Join(" | ", printed));
    }

    // Move gives the window its place and its size at once: one Resize for a new size, whose handler reads all four as given, inside the call; none for a new
    // place alone.
    [TestMethod]
    public Task Move_RunsUserFormResizeOnce_ForANewSizeOnly() => Move_RunsUserFormResizeOnceAsync(false);

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public Task Move_RunsUserFormResizeOnce_ForANewSizeOnly_ThroughAnExternalHost() => Move_RunsUserFormResizeOnceAsync(true);

    private async Task Move_RunsUserFormResizeOnceAsync(bool external)
    {
        RequireMicrosoftForms();
        var (world, apartment) = InProcess();
        using var _ = apartment;
        using var host = ExternalHosts.New();
        string[] code =
        [
            "Private Sub UserForm_Resize()", "    Debug.Print \"Resize \" & Me.Left & \" \" & Me.Top & \" \" & Me.Width & \" \" & Me.Height", "End Sub",
        ];

        var printed = await RunWithCodeAsync(external ? ExternalHosts.WorldOf(host) : world, code,
            "ExampleView.Move 90, 60, 300, 210", "Debug.Print \"sized\"", "ExampleView.Move 93", "Debug.Print \"moved\"");

        CollectionAssert.AreEqual(new[] { "Resize 90 60 300 210", "sized", "moved" }, printed, string.Join(" | ", printed));
    }

    // a form that places and sizes itself, as programs written for Excel do: it is shown there, and Resize runs for the size alone.
    [TestMethod]
    public Task AFormThatPlacesAndSizesItselfInInitialize_IsShownThere_AfterOneResize() => AFormThatPlacesAndSizesItselfInInitializeAsync(false);

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public Task AFormThatPlacesAndSizesItselfInInitialize_IsShownThere_AfterOneResize_ThroughAnExternalHost()
        => AFormThatPlacesAndSizesItselfInInitializeAsync(true);

    private async Task AFormThatPlacesAndSizesItselfInInitializeAsync(bool external)
    {
        RequireMicrosoftForms();
        var (world, apartment) = InProcess();
        using var _ = apartment;
        using var host = ExternalHosts.New();
        string[] code =
        [
            "Private Sub UserForm_Initialize()", "    Me.StartUpPosition = 0", "    Me.Left = 99", "    Me.Top = 51", "    Me.Width = 300", "    Debug.Print \"set\"", "End Sub",
            "Private Sub UserForm_Resize()", "    Debug.Print \"Resize \" & Me.StartUpPosition & \" \" & Me.Left & \" \" & Me.Top & \" \" & Me.Width", "End Sub",
        ];

        var printed = await RunWithCodeAsync(external ? ExternalHosts.WorldOf(host) : world, code,
            "ExampleView.Show vbModeless", "DoEvents", "Debug.Print \"shown \" & ExampleView.Left & \" \" & ExampleView.Top & \" \" & ExampleView.Width", "Unload ExampleView");

        CollectionAssert.AreEqual(new[] { "Resize 0 99 51 300", "set", "shown 99 51 300" }, printed, string.Join(" | ", printed));
    }

    // the host's window of the form, once Windows says it is shown: the cap only keeps a form that is never shown from hanging the run.
    private static Task<IntPtr> WindowOfAsync(string caption) => WindowShown.WaitAsync("RDCore.UserForm", caption).WaitAsync(SafetyCap);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string className, string title);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? className, string? title);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr window, out Rect rectangle);
}
