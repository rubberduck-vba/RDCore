using RDCore.External.Automation;
using RDCore.External.Client;
using RDCore.External.Forms;
using RDCore.External.Windows.Automation;
using RDCore.External.Windows.Forms;
using RDCore.SDK.Workspace.Forms;
using RDCore.Tests.Runtime.Libraries;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace RDCore.Tests.External;

/// <summary>
/// The Windows form host: a VBA UserForm's designer state loaded by Microsoft Forms itself, in a window of the host's own, on the apartment the automation server's
/// objects live on; shown modeless and modal, hidden and destroyed. Inconclusive on a machine without Microsoft Forms, as the Excel tests are without Excel.
/// </summary>
// one at a time: each test has an apartment of its own, and Microsoft Forms, loaded in two apartments at once, fails to load a form now and then
// (E_UNEXPECTED) - which an external host, whose forms all live on its one apartment, never asks of it.
[TestClass]
[TestCategory("External host")]
[TestCategory("MSForms")]
[DoNotParallelize]
// Windows only past Host(), which is inconclusive on any other platform.
[SupportedOSPlatform("windows")]
public sealed class WindowsFormHostTests
{
    private const uint WM_CLOSE = 0x0010;
    // a cap on a hang, not a budget: each wait is on the event itself, which a loaded machine brings as late as it does.
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(5);

    private sealed class Hosting : IDisposable
    {
        public ComApartment Apartment { get; } = new();

        public ComAutomationServer Automation { get; }

        public WindowsFormHost Forms { get; }

        public Hosting()
        {
            Automation = new ComAutomationServer(Apartment);
            Forms = new WindowsFormHost(Apartment);
        }

        public object? Get(object target, string member, params object?[] arguments)
            => Automation.Invoke(target, member, AutomationInvocation.Get, arguments, new bool[arguments.Length], CultureInfo.InvariantCulture);

        public void Dispose() => Apartment.Dispose();
    }

    private static Hosting Host()
    {
        if (!OperatingSystem.IsWindows() || Type.GetTypeFromProgID("Forms.Form.1") is null)
        {
            Assert.Inconclusive("Microsoft Forms 2.0 is not installed on this machine.");
        }

        return new Hosting();
    }

    private static byte[] Fixture(string fileName)
    {
        var assembly = typeof(WindowsFormHostTests).Assembly;
        var name = assembly.GetManifestResourceNames().Single(resource => resource.EndsWith($".Fixtures.{fileName}", StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(name)!;
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    // MVVM's ExampleView, as the VBE exported it: 13 controls, captioned "ExampleView" by its designer block - or by a caption of the test's own, which tells its
    // window apart from those of the tests that run alongside it.
    private static FormDefinition ExampleView(string? caption = null)
    {
        var source = Encoding.UTF8.GetString(Fixture("ExampleView.frm"));
        var frx = Fixture("ExampleView.frx");
        return new("ExampleView", FormDesigner.StateOf(source, frx)) { Caption = caption ?? FormDesigner.Read(source, frx)!.Caption };
    }

    private static string Unique() => $"ExampleView {Guid.NewGuid():N}";

    [TestMethod]
    public void AForm_IsLoadedFromItsDesignersState_AndIsAnObjectOfTheAutomationServer()
    {
        using var host = Host();
        var form = host.Forms.Create(ExampleView());

        Assert.AreEqual("ExampleView", host.Forms.GetCaption(form), "the caption is the designer block's");
        var controls = host.Get(form, "Controls")!;
        Assert.AreEqual(13, host.Get(controls, "Count"));
        Assert.AreEqual("AmountBox", host.Get(host.Get(form, "AmountBox")!, "Name"), "a control is a member of its form, by its name");
        Assert.IsFalse(host.Forms.IsShown(form), "a form that is created is not shown");

        host.Forms.Destroy(form);
    }

    // the bounds are the window's, in points, to within a pixel; the form is sized with its window.
    [TestMethod]
    public void AFormsBounds_AreItsWindows_AndSizeTheFormWithIt()
    {
        using var host = Host();
        var form = host.Forms.Create(ExampleView(Unique()));
        var before = host.Forms.GetBounds(form);
        var inside = Convert.ToDouble(host.Get(form, "InsideWidth"), System.Globalization.CultureInfo.InvariantCulture);

        host.Forms.SetBounds(form, new FormBounds(50, 60, before.Width + 30, before.Height + 20));
        var after = host.Forms.GetBounds(form);

        Assert.AreEqual(50, after.Left, 1);
        Assert.AreEqual(60, after.Top, 1);
        Assert.AreEqual(before.Width + 30, after.Width, 1);
        Assert.AreEqual(before.Height + 20, after.Height, 1);
        Assert.IsTrue(Convert.ToDouble(host.Get(form, "InsideWidth"), System.Globalization.CultureInfo.InvariantCulture) > inside, "the form is sized with its window");
        host.Forms.Destroy(form);
    }

    [TestMethod]
    public void AFormWithNoDesignerState_IsAnEmptyForm()
    {
        using var host = Host();
        var form = host.Forms.Create(new FormDefinition("Empty", ReadOnlyMemory<byte>.Empty));

        Assert.AreEqual(0, host.Get(host.Get(form, "Controls")!, "Count"));
        host.Forms.Destroy(form);
    }

    [TestMethod]
    public void AModelessForm_IsShownAtOnce_AndHidden()
    {
        using var host = Host();
        var caption = Unique();
        var form = host.Forms.Create(ExampleView(caption));

        host.Forms.Show(form, modal: false);
        Assert.IsTrue(host.Forms.IsShown(form));
        Assert.AreNotEqual(IntPtr.Zero, WindowOf(caption), "the window's caption is the form's");

        host.Forms.SetCaption(form, caption + " again");
        Assert.AreEqual(caption + " again", host.Forms.GetCaption(form));
        Assert.AreNotEqual(IntPtr.Zero, WindowOf(caption + " again"));

        host.Forms.Hide(form);
        Assert.IsFalse(host.Forms.IsShown(form));
        host.Forms.Destroy(form);
    }

    [TestMethod]
    public async Task AModalForm_WaitsUntilItIsHidden()
    {
        using var host = Host();
        var form = host.Forms.Create(ExampleView());

        var activated = ActivatedAsync(host, form);
        var hidden = 0;
        var showing = Task.Run(() =>
        {
            host.Forms.Show(form, modal: true);
            return Volatile.Read(ref hidden) == 1;
        });
        await activated.WaitAsync(Patience);

        // what is asked of the apartment while the form waits is done: a Hide, as a handler of the form's would ask it. The Show returns after it, never
        // before.
        Volatile.Write(ref hidden, 1);
        host.Forms.Hide(form);
        Assert.IsTrue(await showing.WaitAsync(Patience), "a modal Show waits until its form is hidden");
        Assert.IsFalse(host.Forms.IsShown(form));
        host.Forms.Destroy(form);
    }

    [TestMethod]
    public async Task AModalForm_WhoseCloseButtonIsClicked_IsHidden_AndStopsWaiting()
    {
        using var host = Host();
        var caption = Unique();
        var form = host.Forms.Create(ExampleView(caption));

        var activated = ActivatedAsync(host, form);
        var showing = Task.Run(() => host.Forms.Show(form, modal: true));
        await activated.WaitAsync(Patience);

        // a form nothing listens to is hidden by its close button: the test stops listening once it has heard the form shown.
        host.Automation.Unadvise(form);
        Assert.IsTrue(PostMessage(WindowOf(caption), WM_CLOSE, IntPtr.Zero, IntPtr.Zero));
        await showing.WaitAsync(Patience);
        Assert.IsFalse(host.Forms.IsShown(form));
        host.Forms.Destroy(form);
    }

    [TestMethod]
    public void TheWindow_IsTheFormsSize_AtItsDpi()
    {
        using var host = Host();
        var caption = Unique();
        var form = host.Forms.Create(ExampleView(caption));
        host.Forms.Show(form, modal: false);

        var window = WindowOf(caption);
        var dpi = host.Apartment.Invoke(() => GetDpiForWindow(window));
        _ = GetClientRect(window, out var client);

        // InsideWidth and InsideHeight are the form's client area, in points.
        var width = Convert.ToDouble(host.Get(form, "InsideWidth"), CultureInfo.InvariantCulture);
        var height = Convert.ToDouble(host.Get(form, "InsideHeight"), CultureInfo.InvariantCulture);
        Assert.AreEqual(width * dpi / 72, client.Right - client.Left, 2, $"at {dpi} dpi");
        Assert.AreEqual(height * dpi / 72, client.Bottom - client.Top, 2, $"at {dpi} dpi");
        host.Forms.Destroy(form);
    }

    // the active control is one the program may hold too: the automation server releasing the program's reference to it left the site's cut off, and the next
    // activation of the window raised InvalidComObjectException in the window procedure - which takes the process down (found through the external host).
    [TestMethod]
    public void AControlTheProgramLetsGoOf_IsStillTheFormsActiveOne()
    {
        using var host = Host();
        var caption = Unique();
        var form = host.Forms.Create(ExampleView(caption));
        host.Forms.Show(form, modal: false);

        var control = host.Get(form, "AmountBox")!;
        _ = host.Automation.Invoke(control, "SetFocus", AutomationInvocation.Method, [], [], CultureInfo.InvariantCulture);
        host.Automation.Release(control);

        // the window is activated again, which tells the active control.
        host.Forms.Hide(form);
        host.Forms.Show(form, modal: false);
        Assert.AreEqual("AmountBox", host.Get(host.Get(form, "ActiveControl")!, "Name"));
        host.Forms.Destroy(form);
    }

    [TestMethod]
    public void AFormThatIsDestroyed_IsNoFormOfTheHost()
    {
        using var host = Host();
        var form = host.Forms.Create(ExampleView());
        host.Forms.Show(form, modal: false);

        host.Forms.Destroy(form);
        host.Forms.Destroy(form);

        var failure = Assert.ThrowsExactly<AutomationException>(() => host.Forms.Show(form, modal: false));
        StringAssert.Contains(failure.Message, "not a form");
    }

    // that Microsoft Forms' live objects know each name the shipped description declares for them, which a call of one asks first (GetIDsOfNames, which runs
    // nothing). A name the object doesn't know is error 438 in a program. It says nothing of what the member answers. The names that start with an underscore
    // are the library's own.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public void EveryMemberTheLibraryDeclares_IsKnownToTheObject()
    {
        using var host = Host();
        Assert.IsTrue(ShippedLibrariesTests.Platform.TryGet("MSForms", out var library));
        var form = host.Forms.Create(new FormDefinition("Empty", ReadOnlyMemory<byte>.Empty));
        var controls = host.Get(form, "Controls")!;
        string[] classes =
        [
            "TextBox", "Label", "CommandButton", "ListBox", "ComboBox", "CheckBox", "OptionButton", "ToggleButton", "Frame", "MultiPage", "TabStrip", "ScrollBar",
            "SpinButton", "Image",
        ];

        IEnumerable<string> Unknown(object target, params string[] declaredBy)
            => declaredBy.SelectMany(name => library.Classes.Single(described => described.Name == name).Members)
                .Select(member => member.Name)
                .Where(name => !name.StartsWith('_') && !IsKnown(host, target, name))
                .Distinct()
                .Select(name => $"{declaredBy[0]}.{name}");

        Assert.IsFalse(IsKnown(host, form, "NoSuchMember"), "the object says which names it doesn't know");
        var unknown = Unknown(form, "UserForm").ToList();
        foreach (var @class in classes)
        {
            unknown.AddRange(Unknown(host.Get(controls, "Add", $"Forms.{@class}.1")!, @class, "Control"));
        }

        Assert.IsEmpty(unknown, string.Join(", ", unknown));
        host.Forms.Destroy(form);
    }

    // asked on the apartment, where the object lives.
    private static bool IsKnown(Hosting host, object target, string name) => host.Apartment.Invoke(() =>
    {
        var noInterface = Guid.Empty;
        return ((IDispatchNames)target).GetIDsOfNames(ref noInterface, [name], 1, 0x0409, new int[1]) >= 0;
    });

    // IDispatch as far as GetIDsOfNames, the one method called.
    [ComImport]
    [Guid("00020400-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDispatchNames
    {
        [PreserveSig]
        int GetTypeInfoCount(out int count);

        [PreserveSig]
        int GetTypeInfo(int index, int locale, out IntPtr typeInfo);

        [PreserveSig]
        int GetIDsOfNames(
            ref Guid identifier, [In, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] names, int count, int locale,
            [Out, MarshalAs(UnmanagedType.LPArray)] int[] identifiers);
    }

    [TestMethod]
    public void AFormHost_OnAPlatformWithNone_CreatesNoForm()
    {
        Assert.IsFalse(UnavailableFormHost.Instance.IsAvailable);
        var failure = Assert.ThrowsExactly<AutomationException>(() => UnavailableFormHost.Instance.Create(new FormDefinition("UserForm1", ReadOnlyMemory<byte>.Empty)));
        Assert.AreEqual(unchecked((int)0x80040154), failure.HResult);
    }

    [TestMethod]
    public async Task AnEventOfAForm_IsHandledOnAThreadTheApartmentWaitsFor()
    {
        using var host = Host();
        var form = host.Forms.Create(ExampleView());
        var sink = new Activation();
        host.Automation.Advise(form, sink);

        host.Forms.Show(form, modal: false);
        await sink.Activated.WaitAsync(Patience);
        host.Forms.Destroy(form);

        Assert.AreEqual((true, true), sink.Thread);
    }

    // the window belongs to the apartment's thread, which alone can destroy it, whatever thread the program's last reference to the form is let go of on.
    [TestMethod]
    public void AFormLetGoOf_OnAnEventsThread_HasNoWindowLeft()
    {
        using var host = Host();
        var caption = Unique();
        var form = host.Forms.Create(ExampleView(caption));
        Assert.AreNotEqual(IntPtr.Zero, WindowOf(caption));

        ServedCallTests.IsDone(ServedCallTests.OnAServersThread(() => EventThread.Handle(isWaitedFor: false, () => host.Automation.Release(form))));

        Assert.AreEqual(IntPtr.Zero, WindowOf(caption), "the window is there still");
    }

    // a server's event that its user causes finds the apartment in no call: a form its handler shows is shown by a call of the program all the same.
    // While a handler runs, the session holds the windows' messages: the apartment takes COM's only, which bring that call.
    [TestMethod]
    [DataRow(false, DisplayName = "the windows' messages are dispatched")]
    [DataRow(true, DisplayName = "the windows' messages are held")]
    public void AFormShown_OnAnEventsThread_RaisesItsEventsInsideThatCall(bool isHeld)
    {
        using var host = Host();
        var form = host.Forms.Create(ExampleView());
        var sink = new Activation();
        host.Automation.Advise(form, sink);

        host.Forms.Hold(isHeld);
        try
        {
            ServedCallTests.IsDone(ServedCallTests.OnAServersThread(() => EventThread.Handle(isWaitedFor: false, () => host.Forms.Show(form, modal: false))));
        }
        finally
        {
            host.Forms.Hold(false);
        }

        Assert.IsTrue(sink.Activated.IsCompleted);
        Assert.IsTrue(sink.IsSynchronous);
        host.Forms.Destroy(form);
    }

    // completed when the form is shown: the host raises the form's Activate once its window is shown, to whatever listens to the form's events.
    private static Task ActivatedAsync(Hosting host, object form)
    {
        var sink = new Activation();
        host.Automation.Advise(form, sink);
        return sink.Activated;
    }

    private sealed class Activation : IAutomationEventSink
    {
        private readonly TaskCompletionSource _activated = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Activated => _activated.Task;

        // whether the event was handled on an event's thread, and one the apartment waits for.
        public (bool IsAnEvents, bool IsWaitedFor) Thread { get; private set; }

        // whether the event was raised inside a call of the program.
        public bool IsSynchronous { get; private set; }

        public void OnEvent(AutomationEvent raised)
        {
            if (raised.Name == FormWindowEvents.Activate)
            {
                Thread = (EventThread.IsHere, EventThread.IsWaitedFor);
                IsSynchronous = raised.IsSynchronous;
                _activated.TrySetResult();
            }
        }
    }

    // the host's window of a form, by its caption: one of the host's form windows, and the only one with that caption.
    private static IntPtr WindowOf(string caption) => FindWindow("RDCore.UserForm", caption);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string className, string title);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr window, out Rect rectangle);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
}
