using RDCore.SDK.Runtime;

namespace RDCore.External.Forms;

/// <summary>
/// Where a form starts up when it is shown the first time: the form's <c>StartUpPosition</c>, as a VBA UserForm's designer has it.
/// </summary>
public enum FormStartUpPosition
{
    /// <summary>Where the form's own <c>Left</c> and <c>Top</c> say (<c>0 - Manual</c>).</summary>
    Manual = 0,

    /// <summary>Centered on the window that owns it, which is the active window of the desktop when no window of the program owns it (<c>1 - CenterOwner</c>).</summary>
    CenterOwner = 1,

    /// <summary>Centered on the screen it is shown on (<c>2 - CenterScreen</c>).</summary>
    CenterScreen = 2,

    /// <summary>Where the desktop puts a new window (<c>3 - Windows Default</c>).</summary>
    WindowsDefault = 3,
}

/// <summary>
/// Where a form's window is on the desktop and how big it is, in points: a UserForm's <c>Left</c>, <c>Top</c>, <c>Width</c> and <c>Height</c>, which are its
/// window's, caption bar and border included.
/// </summary>
/// <param name="Left">Where the window is, from the left of the desktop.</param>
/// <param name="Top">Where the window is, from the top of the desktop.</param>
/// <param name="Width">The window's width.</param>
/// <param name="Height">The window's height.</param>
public readonly record struct FormBounds(double Left, double Top, double Width, double Height);

/// <summary>
/// The size of the screen the forms are shown on, in pixels of 1/96 inch.
/// </summary>
/// <param name="Width">The screen's width.</param>
/// <param name="Height">The screen's height.</param>
public readonly record struct ScreenSize(double Width, double Height);

/// <summary>
/// A picture that an RDForms form names by the path of its file (<c>Icon="assets/app.ico"</c>).
/// </summary>
/// <param name="Path">The path, as the form's document writes it.</param>
/// <param name="Content">The content of the file.</param>
public sealed record class FormPicture(string Path, byte[] Content);

/// <summary>
/// A form to host: its name, the designer's state of it, and how its window starts up.
/// </summary>
/// <param name="Name">The name of the form, as its module is named.</param>
/// <param name="State">
/// The designer's state of the form: for a VBA UserForm, the compound file its <c>.frx</c> keeps (<c>FormDesigner.StateOf</c>), which Microsoft Forms reads
/// itself. Empty for a form that has none, which starts out empty.
/// </param>
public sealed record class FormDefinition(string Name, ReadOnlyMemory<byte> State)
{
    /// <summary>
    /// The form's caption, as its designer block says (<c>Caption = "..."</c>): the VBE keeps it in the module's text, not in the designer's state, and applies it to
    /// the form it loads. <see langword="null"/> leaves the form's own.
    /// </summary>
    public string? Caption { get; init; }

    /// <summary>Where the form starts up. <see cref="FormStartUpPosition.CenterOwner"/>, as a new UserForm's designer has it, unless said otherwise.</summary>
    public FormStartUpPosition StartUpPosition { get; init; } = FormStartUpPosition.CenterOwner;

    /// <summary>
    /// Where the form's client area is, from the left of the desktop, in points: its designer block's <c>ClientLeft</c>. The window is there until it is shown,
    /// and stays there when it starts up <see cref="FormStartUpPosition.Manual"/>. <see langword="null"/> when the designer block says none.
    /// </summary>
    public double? ClientLeft { get; init; }

    /// <summary>
    /// Where the form's client area is, from the top of the desktop, in points: its designer block's <c>ClientTop</c>. <see langword="null"/> when the designer
    /// block says none.
    /// </summary>
    public double? ClientTop { get; init; }

    /// <summary>
    /// The width of the form's window's client area, in points: its designer block's <c>ClientWidth</c>, which sizes the window whatever size the designer's
    /// state gives the form. <see langword="null"/> when the designer block says none, which makes the client area the form's own size.
    /// </summary>
    public double? ClientWidth { get; init; }

    /// <summary>
    /// The height of the form's window's client area, in points: its designer block's <c>ClientHeight</c>. <see langword="null"/> when the designer block says
    /// none, which makes the client area the form's own size.
    /// </summary>
    public double? ClientHeight { get; init; }

    /// <summary>
    /// Whether <c>Show</c> without an argument shows the form modal: its designer's <c>ShowModal</c>, which is <c>True</c> unless the designer block says otherwise.
    /// </summary>
    public bool ShowModal { get; init; } = true;

    /// <summary>
    /// The designer that wrote the form, which says what can host it: a VBA UserForm is a Microsoft Forms form, and a Visual Basic 6.0 form is not.
    /// <see cref="SDK.Workspace.Forms.FormDesignerKind.MSForms"/> unless said otherwise.
    /// </summary>
    public SDK.Workspace.Forms.FormDesignerKind Kind { get; init; } = SDK.Workspace.Forms.FormDesignerKind.MSForms;

    /// <summary>
    /// The text of the form's designer block (<c>Begin VB.Form</c> … <c>End</c>), which declares a Visual Basic 6.0 form's controls and their properties; the
    /// <see cref="State"/> of such a form is its <c>.frx</c>. <see langword="null"/> when there is no text to read, and for a VBA UserForm, whose controls are in
    /// its state.
    /// </summary>
    public string? DesignerText { get; init; }

    /// <summary>
    /// The code page of the texts in a Visual Basic 6.0 form's <see cref="State"/>: the environment's (<c>Environment.AnsiCodePage</c>). A UserForm's state
    /// does not use it. Windows-1252 unless said otherwise.
    /// </summary>
    public int AnsiCodePage { get; init; } = SDK.Workspace.ModuleFileText.DefaultAnsiCodePage;

    /// <summary>
    /// The pictures the form names by the path of their files. A host opens no file of a project: a path that is not here is a picture the form does not have.
    /// </summary>
    public IReadOnlyList<FormPicture> Pictures { get; init; } = [];

    /// <summary>
    /// Whether the program that makes the form runs unattended, with nobody to see the form: a host that can make it where no screen shows it makes it there,
    /// so that the program can load it and use it on a machine with no display. Its <c>Show</c> fails before it reaches the host, as any dialog of such a
    /// program does. <see langword="false"/> unless said otherwise.
    /// </summary>
    public bool Unattended { get; init; }

    /// <summary>
    /// The definition of the form a form module's designer declares: its state, and what its designer block says of its window.
    /// </summary>
    /// <param name="name">The name of the form's module.</param>
    /// <param name="designer">What the designer declares.</param>
    public static FormDefinition Of(string name, SDK.Workspace.Forms.FormDescriptor designer) => new(name, designer.State)
    {
        Kind = designer.Kind,
        DesignerText = designer.DesignerText,
        Caption = designer.Caption,
        StartUpPosition = designer.StartUpPosition is { } position && Enum.IsDefined((FormStartUpPosition)position) ? (FormStartUpPosition)position : FormStartUpPosition.CenterOwner,
        ClientLeft = designer.ClientLeft,
        ClientTop = designer.ClientTop,
        ClientWidth = designer.ClientWidth,
        ClientHeight = designer.ClientHeight,
        ShowModal = designer.ShowModal ?? true,
    };
}

/// <summary>
/// Hosts the forms of a program: each in a window of its own, with the controls its designer gave it, shown and hidden as the program says.
/// </summary>
/// <remarks>
/// <para>
/// A form is an object of the automation server it is hosted by, and its handle is one like any other: what its own object model has - a UserForm's
/// <c>Caption</c>, its <c>Controls</c> - is called through <see cref="Automation.IAutomationServer.Invoke"/>, on the same thread, and its controls are objects of
/// that server too. What the host adds is the window, which is what VBA's form host adds to Microsoft Forms: the caption bar and its close button, where the form starts
/// up, and whether showing it waits.
/// </para>
/// <para>
/// ⚠️ An implementation is called from whichever thread the pipeline runs on and is responsible for running the form on the thread it needs, the one its automation
/// server's objects live on.
/// </para>
/// </remarks>
public interface IFormHost
{
    /// <summary>
    /// Whether this machine can host forms at all.
    /// </summary>
    bool IsAvailable { get; }

    /// <summary>
    /// Whether this host creates the forms a Visual Basic 6.0 designer wrote. Where it does not, such a form is a class that is not registered: the
    /// <c>New</c> of its class, and any use of its default instance that makes its form, raise 429. <see langword="false"/> unless the host says otherwise.
    /// </summary>
    bool HostsVisualBasic6Forms => false;

    /// <summary>
    /// Whether the windows of this host's forms follow the theme of the application, as <c>App.KeepSystemTheme</c> says: light unless it is
    /// <see langword="true"/>. A value set is given to every form of the host, the ones it has made and the ones it makes, before any of them is shown.
    /// </summary>
    /// <remarks>
    /// A host whose forms have no theme of their own ignores it: <see langword="false"/>, and setting it does nothing, unless the host says otherwise.
    /// </remarks>
    bool KeepSystemTheme
    {
        get => false;
        set { }
    }

    /// <summary>
    /// The name of the program whose forms this host shows, as <c>App.Title</c> says: the name of the application of the host's windows, which the platform
    /// shows where it names one, such as in the application menu of macOS. Empty unless it is set.
    /// </summary>
    /// <remarks>
    /// The windows of a process are one application, named as its first window or dialog is made; a name set later renames it where the platform reads the
    /// name again. By default the name is empty and setting it does nothing, as for a host whose windows have no application name.
    /// </remarks>
    string ApplicationName
    {
        get => string.Empty;
        set { }
    }

    /// <summary>
    /// The regional settings of the program whose forms this host shows, which its forms read a text and write a number or a date by: those of the forms made
    /// after they are set. <see cref="RegionalSettings.Default"/> unless they are set.
    /// </summary>
    /// <remarks>
    /// By default setting them does nothing, as for a host whose forms read the settings of the system.
    /// </remarks>
    RegionalSettings RegionalSettings
    {
        get => RegionalSettings.Default;
        set { }
    }

    /// <summary>
    /// Creates a form from its definition, in a window that is not shown yet.
    /// </summary>
    /// <param name="form">The form.</param>
    /// <returns>The handle of the form: the automation object its own object model is.</returns>
    /// <exception cref="Automation.AutomationException">
    /// Forms cannot be hosted here - the machine has no Microsoft Forms, or only one this process cannot load - or the designer's state cannot be read.
    /// </exception>
    object Create(FormDefinition form);

    /// <summary>
    /// Shows a form. A modal form is the only one its program's user can use until it is hidden, and showing it waits until it is; a modeless one is shown, and
    /// showing it returns at once.
    /// </summary>
    /// <remarks>
    /// While a modal form waits, what is asked of its thread is done: a handler of one of its events that hides it, from the program that waits.
    /// </remarks>
    /// <param name="form">The handle of the form.</param>
    /// <param name="modal">Whether it is shown modal.</param>
    /// <param name="owner">The handle of the form that owns it, or <see langword="null"/> when it has none.</param>
    /// <exception cref="Automation.AutomationException">The handle is not a form of this host, or the form was destroyed.</exception>
    void Show(object form, bool modal, object? owner = null);

    /// <summary>
    /// The size of the primary screen, which needs no form. It starts the windows of the host when none are started.
    /// </summary>
    /// <param name="unattended">Whether the program runs unattended, which has the windows started where no screen is needed.</param>
    /// <returns>The size.</returns>
    /// <exception cref="Automation.AutomationException">
    /// The host has no RDForms to read the size with, as in the default implementation, or its windows cannot be started.
    /// </exception>
    ScreenSize GetScreenSize(bool unattended)
        => throw new Automation.AutomationException(unchecked((int)0x80040154), ExternalMessages.ScreenUnavailable);

    /// <summary>
    /// The failure of a member of the clipboard's when another program holds the clipboard, or does not answer in time: Visual Basic 6.0's error 521, in the
    /// facility its errors are in.
    /// </summary>
    const int ClipboardBusy = unchecked((int)0x800A0209);

    /// <summary>
    /// Whether the system's clipboard holds a text, an empty one included. It needs no form, and starts the windows of the host when none are started.
    /// </summary>
    /// <param name="unattended">Whether the program runs unattended: its clipboard is one in memory, and never the system's.</param>
    /// <exception cref="Automation.AutomationException">
    /// Another program holds the clipboard (<see cref="ClipboardBusy"/>), the host has no RDForms to read it with, as in the default implementation, or its
    /// windows cannot be started.
    /// </exception>
    bool ClipboardHasText(bool unattended)
        => throw new Automation.AutomationException(unchecked((int)0x80040154), ExternalMessages.ClipboardUnavailable);

    /// <summary>
    /// The text of the system's clipboard.
    /// </summary>
    /// <param name="unattended"><inheritdoc cref="ClipboardHasText" path="/param[@name='unattended']"/></param>
    /// <returns>The text, or <see langword="null"/> when the clipboard holds none.</returns>
    /// <exception cref="Automation.AutomationException"><inheritdoc cref="ClipboardHasText" path="/exception"/></exception>
    string? GetClipboardText(bool unattended)
        => throw new Automation.AutomationException(unchecked((int)0x80040154), ExternalMessages.ClipboardUnavailable);

    /// <summary>
    /// Puts a text on the system's clipboard, in place of all it holds, or empties it.
    /// </summary>
    /// <param name="text">The text, or <see langword="null"/> to empty the clipboard.</param>
    /// <param name="unattended"><inheritdoc cref="ClipboardHasText" path="/param[@name='unattended']"/></param>
    /// <exception cref="Automation.AutomationException"><inheritdoc cref="ClipboardHasText" path="/exception"/></exception>
    void SetClipboardText(string? text, bool unattended)
        => throw new Automation.AutomationException(unchecked((int)0x80040154), ExternalMessages.ClipboardUnavailable);

    /// <summary>
    /// Hides a form, which ends the wait of the <see cref="Show"/> that showed it modal. A form that is not shown is left as it is.
    /// </summary>
    /// <param name="form">The handle of the form.</param>
    /// <exception cref="Automation.AutomationException">The handle is not a form of this host, or the form was destroyed.</exception>
    void Hide(object form);

    /// <summary>
    /// Whether a form is shown.
    /// </summary>
    /// <param name="form">The handle of the form.</param>
    /// <exception cref="Automation.AutomationException">The handle is not a form of this host, or the form was destroyed.</exception>
    bool IsShown(object form);

    /// <summary>
    /// Gets a form's caption: its window's, which is what a UserForm's <c>Caption</c> is.
    /// </summary>
    /// <param name="form">The handle of the form.</param>
    /// <exception cref="Automation.AutomationException">The handle is not a form of this host, or the form was destroyed.</exception>
    string GetCaption(object form);

    /// <summary>
    /// Sets a form's caption.
    /// </summary>
    /// <param name="form">The handle of the form.</param>
    /// <param name="caption">The caption.</param>
    /// <exception cref="Automation.AutomationException">The handle is not a form of this host, or the form was destroyed.</exception>
    void SetCaption(object form, string caption);

    /// <summary>
    /// Gets where a form's window is and how big it is, in points.
    /// </summary>
    /// <param name="form">The handle of the form.</param>
    /// <exception cref="Automation.AutomationException">The handle is not a form of this host, or the form was destroyed.</exception>
    FormBounds GetBounds(object form);

    /// <summary>
    /// Moves a form's window and sizes it, in points. The form inside it is sized to the window's client area. If that size changes,
    /// <see cref="FormWindowEvents.Resize"/> is raised before this returns.
    /// </summary>
    /// <param name="form">The handle of the form.</param>
    /// <param name="bounds">Where the window goes, and its size.</param>
    /// <exception cref="Automation.AutomationException">The handle is not a form of this host, or the form was destroyed.</exception>
    void SetBounds(object form, FormBounds bounds);

    /// <summary>
    /// Says where a form starts up, as its <c>StartUpPosition</c> written in code does: nothing moves, and the form is placed by it at its first
    /// <c>Show</c>, or, written after that, at the next <c>Show</c> that finds it hidden.
    /// </summary>
    /// <remarks>
    /// A host whose forms take no start-up position from the program ignores it, which is what a host does unless it says otherwise.
    /// </remarks>
    /// <param name="form">The handle of the form.</param>
    /// <param name="position">Where it starts up.</param>
    /// <exception cref="Automation.AutomationException">The handle is not a form of this host, or the form was destroyed.</exception>
    void SetStartUpPosition(object form, FormStartUpPosition position)
    {
    }

    /// <summary>
    /// The focus leaves a form for good, as it does when the form is unloaded: the form is deactivated and closed, and the control that has the focus is left - the
    /// events of the extender MS-VBA wraps it in, its pending update (<c>BeforeUpdate</c>, asked once more when it is cancelled, then <c>AfterUpdate</c> unless it
    /// is cancelled again) and its <c>Exit</c>, whose cancel changes nothing (observed in Excel). The form's window stays until
    /// it is destroyed.
    /// </summary>
    /// <param name="form">The handle of the form.</param>
    /// <exception cref="Automation.AutomationException">The handle is not a form of this host, or the form was destroyed.</exception>
    void Leave(object form);

    /// <summary>
    /// Destroys a form and its window, and lets go of what it holds. A form that is shown is hidden first; one that was destroyed already is left as it is.
    /// </summary>
    /// <param name="form">The handle of the form.</param>
    void Destroy(object form);

    /// <summary>
    /// Says whether a program runs. While one does, the messages of the forms' windows wait - what their user does, what they draw, what Microsoft Forms posts to its
    /// own windows - as MS-VBA dispatches none until the program waits for them (<see cref="DoEvents"/>, a modal <see cref="Show"/>) or ends (observed in Excel):
    /// a change Microsoft Forms has not taken in yet is the next focused control's update.
    /// </summary>
    /// <param name="running">Whether a program runs.</param>
    void Hold(bool running)
    {
    }

    /// <summary>
    /// Dispatches the messages that wait in the forms' windows, held or not, as <c>DoEvents</c> does: what a form raises meanwhile is the answer to this call.
    /// </summary>
    void DoEvents()
    {
    }
}

/// <summary>
/// The events a form host raises for the window a form is in, on the form's handle, to whatever listens to the form's events: the program's side of the form, which
/// runs its handlers.
/// </summary>
/// <remarks>
/// <c>Activate</c>, <c>Deactivate</c> and <c>Resize</c> are the VBA form object's events, raised by name. The close button is not an event of the form: it asks
/// the program to close the form (<see cref="Close"/>). That is the program's to decide (its <c>QueryClose</c> can cancel it) and to do, as <c>Unload</c>
/// does.
/// </remarks>
public static class FormWindowEvents
{
    /// <summary>The form's window is shown, and is the active form: the form object's <c>Activate</c>.</summary>
    public const string Activate = "Activate";

    /// <summary>Another form is shown, and is the active one: the form object's <c>Deactivate</c>.</summary>
    public const string Deactivate = "Deactivate";

    /// <summary>
    /// <see cref="IFormHost.SetBounds"/> gave the inside of the form's window another size: the form object's <c>Resize</c>. Not raised as the form is made or
    /// shown, or for a new place alone.
    /// </summary>
    public const string Resize = "Resize";

    /// <summary>
    /// The user closed the form's window - its close button, Alt+F4: the program asks the form (<c>QueryClose</c>, with <c>vbFormControlMenu</c>) and unloads it
    /// unless it cancels. Not an event any handler is named after.
    /// </summary>
    public const string Close = "[Close]";
}

/// <summary>
/// The members of a Visual Basic 6.0 control array that the <c>Load</c> and <c>Unload</c> statements call for one of its elements (<c>Load mnuRecent(3)</c>),
/// given the element's index: the element is not reached first, since it does not exist before <c>Load</c>.
/// </summary>
/// <remarks>
/// A program cannot name them: a name in brackets is the platform's, as <see cref="FormWindowEvents.Close"/> is. The array's server raises what VB6 raises for
/// them: 360 for an element that is loaded already, 340 for one that is not, 362 for the unloading of one the form's file declares.
/// </remarks>
public static class FormControlArrayMembers
{
    /// <summary>
    /// Loads a new element of the array, of the index given.
    /// </summary>
    public const string Load = "[Load]";

    /// <summary>
    /// Unloads the element of the index given.
    /// </summary>
    public const string Unload = "[Unload]";
}

/// <summary>
/// The member of a Visual Basic 6.0 form or PictureBox that its <c>Print</c> method calls (<c>picBoard.Print "Score:"; score</c>), with the output list
/// evaluated: the object lays it out on its surface, in its font.
/// </summary>
/// <remarks>
/// A program cannot name it: a name in brackets is the platform's, as <see cref="FormWindowEvents.Close"/> is. Its first argument is a <c>Boolean</c>, whether the
/// output ends the line. A pair of arguments follows for each part of the output list, in source order: the part's <see cref="FormPrintPartKind"/> as an
/// <c>Integer</c>, then its <c>String</c> text, its <c>Long</c> count or column, or <c>Empty</c> for a <c>Tab</c> to the next print zone.
/// </remarks>
public static class FormPrintMembers
{
    /// <summary>
    /// Prints an output list on the object.
    /// </summary>
    public const string Print = "[Print]";
}

/// <summary>
/// What a part of an output list is, as <see cref="FormPrintMembers.Print"/> takes it.
/// </summary>
public enum FormPrintPartKind : short
{
    /// <summary>
    /// A text: the output string of an expression.
    /// </summary>
    Text = 0,

    /// <summary>
    /// <c>Spc(n)</c>: a number of columns.
    /// </summary>
    Spc = 1,

    /// <summary>
    /// <c>Tab(n)</c>, a column; <c>Tab</c> with no column, or a comma, the next print zone.
    /// </summary>
    Tab = 2,
}

/// <summary>
/// The form host of a machine that has none: no form can be created.
/// </summary>
public sealed class UnavailableFormHost : IFormHost
{
    private const int ClassNotRegistered = unchecked((int)0x80040154);

    private UnavailableFormHost()
    {
    }

    /// <summary>The one instance.</summary>
    public static UnavailableFormHost Instance { get; } = new();

    /// <inheritdoc/>
    public bool IsAvailable => false;

    /// <inheritdoc/>
    public object Create(FormDefinition form) => throw new Automation.AutomationException(ClassNotRegistered, ExternalMessages.FormsUnavailable);

    /// <inheritdoc/>
    public void Show(object form, bool modal, object? owner = null) => throw new Automation.AutomationException(ClassNotRegistered, ExternalMessages.FormsUnavailable);

    /// <inheritdoc/>
    public void Hide(object form) => throw new Automation.AutomationException(ClassNotRegistered, ExternalMessages.FormsUnavailable);

    /// <inheritdoc/>
    public bool IsShown(object form) => false;

    /// <inheritdoc/>
    public string GetCaption(object form) => throw new Automation.AutomationException(ClassNotRegistered, ExternalMessages.FormsUnavailable);

    /// <inheritdoc/>
    public void SetCaption(object form, string caption) => throw new Automation.AutomationException(ClassNotRegistered, ExternalMessages.FormsUnavailable);

    /// <inheritdoc/>
    public FormBounds GetBounds(object form) => throw new Automation.AutomationException(ClassNotRegistered, ExternalMessages.FormsUnavailable);

    /// <inheritdoc/>
    public void SetBounds(object form, FormBounds bounds) => throw new Automation.AutomationException(ClassNotRegistered, ExternalMessages.FormsUnavailable);

    /// <inheritdoc/>
    public void Leave(object form)
    {
    }

    /// <inheritdoc/>
    public void Destroy(object form)
    {
    }
}
