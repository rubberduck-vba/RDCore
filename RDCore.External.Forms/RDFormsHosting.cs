using RDCore.External.Automation;
using RDCore.External.Interaction;
using RDCore.SDK.Platform;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Workspace.Forms;
using System.Globalization;

namespace RDCore.External.Forms.RDForms;

/// <summary>
/// What hosts the forms of a Visual Basic 6.0 project.
/// </summary>
public enum VisualBasicFormsHost
{
    /// <summary>
    /// RDForms, in windows of its own.
    /// </summary>
    RDForms,

    /// <summary>
    /// Nothing: a Visual Basic 6.0 form cannot be shown, as on a machine with no form host.
    /// </summary>
    Off,
}

/// <summary>
/// How the forms of an external host are hosted: the <c>Configuration:Forms</c> section of the settings.
/// </summary>
public sealed class FormsOptions
{
    /// <summary>
    /// What hosts the forms of a Visual Basic 6.0 project (<c>Forms:VB</c>). <see cref="VisualBasicFormsHost.RDForms"/> unless said otherwise.
    /// </summary>
    public VisualBasicFormsHost VB { get; set; } = VisualBasicFormsHost.RDForms;

    /// <summary>
    /// Whether the RDForms windows are headless, shown on no screen (<c>Forms:Headless</c>). <see langword="false"/> unless said otherwise. A program run
    /// unattended (<c>--unattended</c>) shows no form, and the windows its forms are loaded in are headless whatever this says, unless the process has
    /// windows already.
    /// </summary>
    public bool Headless { get; set; }
}

/// <summary>
/// The servers and the form host of an external host that hosts RDForms forms beside the servers of its platform.
/// </summary>
public static class RDFormsHosting
{
    /// <summary>
    /// Composes the automation server and the form host of an external host: RDForms objects go to RDForms, and every other object to
    /// <paramref name="platform"/>. A Visual Basic 6.0 form is hosted by RDForms unless <paramref name="options"/> turns it off, and any other form by
    /// <paramref name="microsoftForms"/>.
    /// </summary>
    /// <param name="platform">The platform's own automation server.</param>
    /// <param name="microsoftForms">The form host of VBA UserForms.</param>
    /// <param name="letCoercionOf">
    /// Makes the let-coercion of a program of the regional settings given, which converts what the program gives its forms and their controls: RDForms has none of
    /// its own.
    /// </param>
    /// <param name="options">How the forms are hosted.</param>
    /// <returns>The automation server and the form host to serve.</returns>
    public static (IAutomationServer Automation, IFormHost Forms) Compose(
        IAutomationServer platform, IFormHost microsoftForms, Func<RegionalSettings, ILetCoercion> letCoercionOf, FormsOptions options)
    {
        if (options.VB == VisualBasicFormsHost.Off)
        {
            return (platform, new RoutingFormHost(null, microsoftForms));
        }

        var server = new RDFormsAutomationServer(options.Headless ? RDFormsPlatform.Headless : RDFormsPlatform.Desktop, letCoercionOf, platform);
        return (new RoutingAutomationServer(server, platform), new RoutingFormHost(new RDFormsFormHost(server), microsoftForms));
    }

    /// <summary>
    /// The dialogs of the programs whose forms a form host <see cref="Compose"/> made hosts: RDForms' dialogs, shown over its forms, when RDForms hosts the
    /// Visual Basic 6.0 forms.
    /// </summary>
    /// <param name="forms">The form host <see cref="Compose"/> made.</param>
    /// <param name="help">What opens the dialogs' help topics; <see cref="ShellHelpViewer.Instance"/> when <see langword="null"/>.</param>
    /// <returns>The dialogs; <see langword="null"/> when RDForms hosts no form of <paramref name="forms"/>.</returns>
    public static IUserInteraction? DialogsOf(IFormHost forms, IHelpViewer? help = null)
        => forms is RoutingFormHost { VisualBasic: { } rdForms } ? new RDFormsUserInteraction(rdForms, help) : null;

    /// <summary>
    /// Tells a run of an exception of the windows themselves, one that no call of its program made, such as one in a window that draws itself: the run is
    /// told, its forms are then hidden, so that nothing of it waits for one of them, and the windows go on. An exception that comes while no run is listening
    /// ends the process, unless a run of this process was told of an earlier one: it is then let go.
    /// </summary>
    /// <param name="forms">The form host <see cref="Compose"/> made, whose forms are the run's.</param>
    /// <param name="failed">What is told, on the windows' thread.</param>
    /// <returns>What ends the telling when it is disposed.</returns>
    public static IDisposable OnFailure(IFormHost forms, Action<Exception> failed) => RDFormsUI.OnFailure(failure =>
    {
        failed(failure);
        if (forms is RoutingFormHost { VisualBasic: { } rdForms })
        {
            foreach (var form in rdForms.Server.Forms.ToArray())
            {
                try
                {
                    form.Hide();
                }
                catch (Exception)
                {
                    // a window that fails again as it is hidden: the run has its reason to end already, and the other forms are still to hide.
                }
            }
        }
    });

    // the objects of RDForms to RDForms, by their handles, and everything else to the platform's server: creating an object by its name included.
    private sealed class RoutingAutomationServer(RDFormsAutomationServer forms, IAutomationServer platform) : IAutomationServer
    {
        // RDForms' objects are there to reach on any platform, the controls of its forms included; an object the platform's server cannot create raises 429
        // when it is asked for, as on a machine with no automation servers.
        public bool IsAvailable => true;

        public void Prepare() => platform.Prepare();

        public object CreateObject(string progId) => platform.CreateObject(progId);

        public object GetObject(ExternalObjectRequest request) => platform.GetObject(request);

        public IReadOnlyList<string>? RegisteredNamesOf(string name) => platform.RegisteredNamesOf(name);

        public object? Invoke(object target, string member, AutomationInvocation invocation, object?[] arguments, bool[] byReference, CultureInfo culture)
            => ServerOf(target).Invoke(target, member, invocation, arguments, byReference, culture);

        // a call that names its arguments goes to the object's server as well: the interface's own refuses every name (446).
        public object? Invoke(
            object target, string member, AutomationInvocation invocation, object?[] arguments, bool[] byReference, IReadOnlyList<string> names, CultureInfo culture)
            => ServerOf(target).Invoke(target, member, invocation, arguments, byReference, names, culture);

        public string? ClassNameOf(object target) => ServerOf(target).ClassNameOf(target);

        public bool IsFormHostObject(object target) => ServerOf(target).IsFormHostObject(target);

        public bool? IsInstanceOf(object target, string library, string className) => ServerOf(target).IsInstanceOf(target, library, className);

        public SessionPicture? PictureOf(object target) => ServerOf(target).PictureOf(target);

        public bool MoveNext(object enumerator, out object? current) => ServerOf(enumerator).MoveNext(enumerator, out current);

        public void Reset(object enumerator) => ServerOf(enumerator).Reset(enumerator);

        public void Advise(object source, IAutomationEventSink sink) => ServerOf(source).Advise(source, sink);

        public void Unadvise(object source) => ServerOf(source).Unadvise(source);

        public void Release(object handle) => ServerOf(handle).Release(handle);

        // either server can hold an object of the session.
        public void SessionObjectChanged(SessionObjectReference changed)
        {
            forms.SessionObjectChanged(changed);
            platform.SessionObjectChanged(changed);
        }

        private IAutomationServer ServerOf(object handle) => forms.Owns(handle) ? forms : platform;
    }

    // a Visual Basic 6.0 form to RDForms when it hosts them, and nothing when it does not; any other form to the host of UserForms. A form is called through the
    // host that created it.
    private sealed class RoutingFormHost(RDFormsFormHost? visualBasic, IFormHost microsoftForms) : IFormHost
    {
        public RDFormsFormHost? VisualBasic => visualBasic;

        public bool IsAvailable => visualBasic is not null || microsoftForms.IsAvailable;

        public bool HostsVisualBasic6Forms => visualBasic is not null;

        // RDForms' windows follow it; a UserForm's do not, as Microsoft Forms has no theme of its own.
        public bool KeepSystemTheme
        {
            get => visualBasic?.KeepSystemTheme ?? false;
            set
            {
                if (visualBasic is not null)
                {
                    visualBasic.KeepSystemTheme = value;
                }
            }
        }

        // RDForms' windows are an application the platform names; a UserForm's are the Microsoft Forms host's own.
        public string ApplicationName
        {
            get => visualBasic?.ApplicationName ?? string.Empty;
            set
            {
                if (visualBasic is not null)
                {
                    visualBasic.ApplicationName = value;
                }
            }
        }

        // a UserForm reads the settings of the system, as Microsoft Forms does.
        public RegionalSettings RegionalSettings
        {
            get => visualBasic?.RegionalSettings ?? RegionalSettings.Default;
            set
            {
                if (visualBasic is not null)
                {
                    visualBasic.RegionalSettings = value;
                }
            }
        }

        // RDForms renders an RDForms form, and a VB6 form in place.
        public object Create(FormDefinition form) => form.Kind is FormDesignerKind.VisualBasic6 or FormDesignerKind.RDForms
            ? ((IFormHost?)visualBasic ?? UnavailableFormHost.Instance).Create(form)
            : microsoftForms.Create(form);

        // RDForms reads the screen, whatever hosts a form: a UserForm's host is not asked.
        public ScreenSize GetScreenSize(bool unattended) => ((IFormHost?)visualBasic ?? UnavailableFormHost.Instance).GetScreenSize(unattended);

        // and the clipboard, for a UserForm's program too.
        public bool ClipboardHasText(bool unattended) => ((IFormHost?)visualBasic ?? UnavailableFormHost.Instance).ClipboardHasText(unattended);

        public string? GetClipboardText(bool unattended) => ((IFormHost?)visualBasic ?? UnavailableFormHost.Instance).GetClipboardText(unattended);

        public void SetClipboardText(string? text, bool unattended)
            => ((IFormHost?)visualBasic ?? UnavailableFormHost.Instance).SetClipboardText(text, unattended);

        // an owner from another host is not one of this host's forms.
        public void Show(object form, bool modal, object? owner = null)
        {
            var host = HostOf(form);
            host.Show(form, modal, owner is not null && ReferenceEquals(HostOf(owner), host) ? owner : null);
        }

        public void Hide(object form) => HostOf(form).Hide(form);

        public bool IsShown(object form) => HostOf(form).IsShown(form);

        public string GetCaption(object form) => HostOf(form).GetCaption(form);

        public void SetCaption(object form, string caption) => HostOf(form).SetCaption(form, caption);

        public FormBounds GetBounds(object form) => HostOf(form).GetBounds(form);

        public void SetBounds(object form, FormBounds bounds) => HostOf(form).SetBounds(form, bounds);

        public void SetStartUpPosition(object form, FormStartUpPosition position) => HostOf(form).SetStartUpPosition(form, position);

        public void Leave(object form) => HostOf(form).Leave(form);

        public void Destroy(object form) => HostOf(form).Destroy(form);

        public void Hold(bool running)
        {
            ((IFormHost?)visualBasic)?.Hold(running);
            microsoftForms.Hold(running);
        }

        public void DoEvents()
        {
            visualBasic?.DoEvents();
            microsoftForms.DoEvents();
        }

        private IFormHost HostOf(object form) => visualBasic is not null && visualBasic.Owns(form) ? visualBasic : microsoftForms;
    }
}
