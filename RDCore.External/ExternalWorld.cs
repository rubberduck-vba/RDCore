using RDCore.External.Automation;
using RDCore.External.Forms;
using RDCore.External.Interaction;
using RDCore.External.Native;
using RDCore.External.Settings;

namespace RDCore.External;

/// <summary>
/// What a runtime reaches outside the platform: the objects of automation servers, the functions of native libraries, the person running the program, the desktop it
/// runs on, and the settings it keeps.
/// </summary>
/// <remarks>
/// The runtime does not know the platform it runs on, nor which process its calls are made in: its host says, by composing it with one of these. A runtime that
/// is given none reaches nothing (<see cref="None"/>): its dialogs answer themselves, its desktop does nothing, and its settings keep nothing - which is what an
/// analysis runs with.
/// </remarks>
/// <param name="Automation">What reaches the automation servers that the objects of a referenced library are held by.</param>
/// <param name="Libraries">What calls the functions of the native libraries that <c>Declare</c> statements name.</param>
public sealed record class ExternalWorld(IAutomationServer Automation, INativeLibraryHost Libraries)
{
    /// <summary>
    /// The external host that <see cref="Automation"/> and <see cref="Libraries"/> make their calls in, where stopping a run ends the call it waits for
    /// (<see cref="Client.RunCalls"/>): <see langword="null"/>, so that it ends none, when they make them elsewhere.
    /// </summary>
    public Client.ExternalHost? Host { get; init; }

    /// <summary>
    /// What calls the functions of the native libraries the execution policy trusts in the process that runs the program, rather than in
    /// <see cref="Libraries"/>'s: <see langword="null"/>, so every library keeps <see cref="Libraries"/>, unless the host allows it when it brings the
    /// runtime up. A host sets it in code, and never from configuration.
    /// </summary>
    /// <remarks>
    /// A crash in a library called here ends the run, as it does in MS-VBA: what <see cref="Libraries"/> contains in a process of its own is not contained.
    /// </remarks>
    public INativeLibraryHost? InProcessLibraries { get; init; }

    /// <summary>
    /// Where a notice of the external world is said, such as a trusted library kept in <see cref="Libraries"/>'s process: <see langword="null"/>, so it is
    /// said where the program's output goes, unless the host says otherwise (a built program, whose output a script may read, says it on its error stream).
    /// </summary>
    public TextWriter? Notices { get; init; }

    /// <summary>
    /// What hosts the program's forms - its UserForms - in windows of their own. <see cref="UnavailableFormHost"/> unless the host says otherwise: a form's
    /// members are then known, and showing it is a run-time error that says the platform hosts no forms.
    /// </summary>
    /// <remarks>A form is an object of <see cref="Automation"/>, whose members are called as any of its objects' are; the two are the same process's.</remarks>
    public IFormHost Forms { get; init; } = UnavailableFormHost.Instance;

    /// <summary>
    /// Tells a run of an exception of the windows of its forms, until what it returns is disposed: <see langword="null"/> when no form is hosted in the process
    /// that runs the program. In a process that hosts them, such an exception ends the process unless a run is told of it.
    /// </summary>
    /// <remarks>
    /// A host that hosts the forms in its own process sets it with <see cref="Forms"/>. An exception of a call the program makes is a run-time error of that
    /// call, and is not told here.
    /// </remarks>
    public Func<Action<Exception>, IDisposable>? InProcessFormsFailure { get; init; }

    /// <summary>
    /// Who answers the dialogs of <c>MsgBox</c> and <c>InputBox</c>. <see cref="NoUserInteraction"/> unless the host says otherwise.
    /// </summary>
    public IUserInteraction Interaction { get; init; } = NoUserInteraction.Instance;

    /// <summary>
    /// The title of a dialog the program gives none: the name of the workspace project, as the host says it. <c>"RDCore"</c> unless the host says otherwise.
    /// </summary>
    public string DialogTitle { get; init; } = DefaultDialogTitle;

    /// <summary>
    /// The title of a dialog when neither the program nor the host gives one.
    /// </summary>
    public const string DefaultDialogTitle = "RDCore";

    /// <summary>
    /// The desktop of <c>DoEvents</c>, <c>Beep</c>, <c>AppActivate</c>, <c>SendKeys</c> and <c>Shell</c>. <see cref="NoDesktop"/> unless the host says otherwise.
    /// </summary>
    public IDesktop Desktop { get; init; } = NoDesktop.Instance;

    /// <summary>
    /// Where <c>SaveSetting</c>, <c>GetSetting</c>, <c>GetAllSettings</c> and <c>DeleteSetting</c> keep their settings. <see cref="NoSettings"/> unless the host
    /// says otherwise.
    /// </summary>
    public IProgramSettings ProgramSettings { get; init; } = NoSettings.Instance;

    /// <summary>
    /// The workspace application settings of <c>GetJsonSetting</c>, <c>GetAllJsonSettings</c> and <c>SaveJsonSetting</c>. <see cref="NoSettings"/> unless the host
    /// says otherwise.
    /// </summary>
    public IWorkspaceSettings WorkspaceSettings { get; init; } = NoSettings.Instance;

    /// <summary>
    /// What <c>Command</c> returns: the arguments of the command that started the program (<strong>MS-VBAL §6.1.2.8.1.3</strong>, "implementation dependent").
    /// Empty unless the host says otherwise, as it is in a program an Office application runs.
    /// </summary>
    public string CommandLine { get; init; } = string.Empty;

    /// <summary>
    /// The libraries the platform's extensions provide, whose calls the providers their factories make run, in the order they are asked. None unless the
    /// host says otherwise.
    /// </summary>
    public IReadOnlyList<RDCore.SDK.Extensibility.Libraries.LoadedExtensionLibrary> ExtensionLibraries { get; init; } = [];

    /// <summary>
    /// What sees each external call after the platform's execution policy and before the call is made, in order, and may refuse it or answer it. None unless
    /// the host says otherwise.
    /// </summary>
    /// <remarks>
    /// Every pipeline that runs code of the session has them, the one a debugger evaluates an expression with included. A program with any runs in the
    /// interpreter, whatever engine the session runs with (<strong>RD-VBAL §3.5.6</strong>). A mathematical or conversion function whose argument raises an
    /// error, such as <c>Abs(X / 0)</c>, isn't called, so no interceptor sees it. Nor does an interceptor see such a function given a date out of range.
    /// </remarks>
    public IReadOnlyList<RDCore.SDK.Runtime.Abstract.Execution.IExternalCallInterceptor> Interceptors { get; init; } = [];

    /// <summary>
    /// The outside world of a runtime that reaches none of it.
    /// </summary>
    public static ExternalWorld None { get; } = new(UnavailableAutomationServer.Instance, UnavailableNativeLibraryHost.Instance);
}
