using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Values;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Semantics;
using System.Runtime.CompilerServices;

namespace RDCore.Runtime.Execution.External.Forms;

/// <summary>
/// The forms of a session: those that are loaded, in the order they were, and those that were unloaded - what a UserForm is to the program between the moment it
/// is created and the moment it is let go of.
/// </summary>
/// <remarks>
/// <para>
/// A form is loaded when its instance is created: on <c>New</c>, and on the first reference to its default instance, whatever the reference is (observed in Excel).
/// It is unloaded by <c>Unload</c>, and then it is an object whose own variables are still there but whose form is gone: a member its
/// designer declares fails, and nothing loads it again. It is let go of either way, and its <c>Terminate</c> runs once - at <c>Unload</c>, or when
/// the last reference to a form that was never unloaded goes.
/// </para>
/// <para>
/// The session outlives the pipelines that run its programs, so what it knows of its forms is kept by the session, not by a pipeline.
/// </para>
/// </remarks>
internal sealed class SessionForms
{
    private static readonly ConditionalWeakTable<IRuntimeSession, SessionForms> Sessions = [];

    private readonly object _gate = new();
    private readonly List<VBRuntimeObjectId> _loaded = [];
    private readonly HashSet<VBRuntimeObjectId> _unloaded = [];
    private readonly Dictionary<VBRuntimeObjectId, IBindingHandle> _held = [];
    private readonly Dictionary<VBRuntimeObjectId, (VBRuntimeObjectId[] Controls, Action Leave, Action Stop)> _listening = [];
    private readonly Dictionary<object, (VBRuntimeObjectId Form, HashSet<string> Names)> _designed = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, SDK.Workspace.Forms.FormDescriptor> _designers = new(StringComparer.Ordinal);
    private readonly Dictionary<VBRuntimeObjectId, IBindingHandle> _loadedHolds = [];
    private readonly HashSet<VBRuntimeObjectId> _unloading = [];
    private readonly List<VBRuntimeObjectId> _modal = [];
    private readonly HashSet<VBRuntimeObjectId> _loadedVisualBasic6 = [];
    private bool _holding;

    // the form host's side of the pipeline that runs the session's program: what says whether a host can create a form, when a New makes one.
    private FormCallProvider? _creator;

    // a program that waits for its forms (WaitWhileLoaded), and the error no handler of its forms caught, which ends it.
    private bool _waiting;
    private RuntimeSemanticsEvaluationResult? _failed;

    /// <summary>
    /// Sets <paramref name="provider"/> as what says, from then on, whether a <c>New</c> of a form's class can make its form (<see cref="CreationFailure"/>):
    /// the provider of the pipeline that runs the session's program.
    /// </summary>
    /// <param name="provider">The pipeline's provider of the forms' members.</param>
    public void CreatesWith(FormCallProvider provider)
    {
        lock (_gate)
        {
            _creator = provider;
        }
    }

    /// <summary>
    /// The error of a <c>New</c> of <paramref name="classModule"/> at <paramref name="site"/>, when it is a form's class whose form no host can create
    /// (<see cref="FormCallProvider.CreationFailure"/>); <see langword="null"/> otherwise, and for a session no program runs in.
    /// </summary>
    /// <param name="classModule">The class of the object to create.</param>
    /// <param name="site">Where the <c>New</c> is written.</param>
    public RuntimeSemanticsEvaluationResult? CreationFailure(VBClassModuleSymbol classModule, SourceLocation site)
    {
        FormCallProvider? creator;
        lock (_gate)
        {
            creator = _creator;
        }

        return creator?.CreationFailure(classModule, site);
    }

    /// <summary>
    /// Records what the designers of a program's forms declare: which forms keep Visual Basic 6.0's form model (their lifecycle is VB6's, and their
    /// handlers are <c>Form_</c>'s), and which classes of the libraries each form is an object of (<see cref="LibraryClassesOf"/>).
    /// </summary>
    /// <param name="forms">What the designers of the program's forms declare, by the address of the form's module (<see cref="ProgramImage.Forms"/>).</param>
    public void Declare(IReadOnlyDictionary<string, SDK.Workspace.Forms.FormDescriptor> forms)
    {
        lock (_gate)
        {
            foreach (var (module, designer) in forms)
            {
                _designers[module] = designer;
            }
        }
    }

    /// <summary>
    /// Whether a form's class keeps Visual Basic 6.0's form model: a VB6 form's, or an RDForms form's.
    /// </summary>
    /// <param name="form">The form's class.</param>
    public bool IsVisualBasic6(VBClassModuleSymbol form)
    {
        lock (_gate)
        {
            return _designers.TryGetValue(form.Uri.AbsoluteUri, out var designer) && designer.HasVisualBasic6FormModel;
        }
    }

    /// <summary>
    /// The classes of the libraries that an object of a form's class is also of, those its designer composes the class with
    /// (<see cref="LanguageCore.Static.FormClasses.Of"/>), such as <c>VB.Form</c>, <c>MSForms.UserForm</c> or <c>RDForms.Form</c>. None for a class with no
    /// declared designer or with a designer of another kind, and none for a UserControl, a PropertyPage or a UserDocument: its designer's class is its
    /// base class (<see cref="SDK.Workspace.Forms.FormDescriptor.BaseClass"/>), which its objects are not of here.
    /// </summary>
    /// <param name="form">The form's class.</param>
    /// <param name="resolver">Resolves the classes of the libraries the project references.</param>
    public IEnumerable<VBClassModuleSymbol> LibraryClassesOf(VBClassModuleSymbol form, ISymbolResolver resolver)
    {
        SDK.Workspace.Forms.FormDescriptor? designer;
        lock (_gate)
        {
            designer = _designers.GetValueOrDefault(form.Uri.AbsoluteUri);
        }

        return designer is { BaseClass: null } ? LanguageCore.Static.FormClasses.Of(designer, resolver, form.Uri, form.WorkspaceRoot) : [];
    }

    /// <summary>
    /// Loads a Visual Basic 6.0 form: it is added at the end of the loaded forms, which hold a reference to it until it is unloaded. A form that is loaded
    /// already is left as it is.
    /// </summary>
    /// <param name="session">The session the form is of.</param>
    /// <param name="form">The instance of the form's class.</param>
    public void LoadVisualBasic6(IRuntimeSession session, VBRuntimeObjectId form)
    {
        var holder = new ValueBindingHandle(new VBObjectValue(form).RuntimeValue);
        lock (_gate)
        {
            if (_loaded.Contains(form))
            {
                return;
            }

            _loaded.Add(form);
            _ = _loadedVisualBasic6.Add(form);
            _loadedHolds[form] = holder;
        }

        session.Objects.AddRef(form, holder);
    }

    /// <summary>
    /// Whether a form is loaded.
    /// </summary>
    /// <param name="form">The instance of the form's class.</param>
    public bool IsLoaded(VBRuntimeObjectId form)
    {
        lock (_gate)
        {
            return _loaded.Contains(form);
        }
    }

    /// <summary>
    /// A Visual Basic 6.0 form begins to unload: one that is not loaded, or is being unloaded already, cannot.
    /// </summary>
    /// <param name="form">The instance of the form's class.</param>
    /// <returns>Whether it begins to unload.</returns>
    public bool BeginUnload(VBRuntimeObjectId form)
    {
        lock (_gate)
        {
            return _loaded.Contains(form) && _unloading.Add(form);
        }
    }

    /// <summary>
    /// A Visual Basic 6.0 form's unload is over: unloaded, it leaves the loaded forms; cancelled, it stays among them.
    /// </summary>
    /// <param name="form">The instance of the form's class.</param>
    /// <param name="unloaded">Whether it was unloaded.</param>
    public void EndUnload(VBRuntimeObjectId form, bool unloaded)
    {
        lock (_gate)
        {
            _ = _unloading.Remove(form);
            if (unloaded)
            {
                _ = _loaded.Remove(form);
                _ = _loadedVisualBasic6.Remove(form);
                Monitor.PulseAll(_gate);
            }
        }
    }

    /// <summary>
    /// The loaded forms let go of a Visual Basic 6.0 form that was unloaded: the last reference to it runs its <c>Terminate</c>.
    /// </summary>
    /// <param name="session">The session the form is of.</param>
    /// <param name="form">The instance of the form's class.</param>
    public RuntimeSemanticsEvaluationResult LetGoOfLoaded(IRuntimeSession session, VBRuntimeObjectId form)
    {
        IBindingHandle? holder;
        lock (_gate)
        {
            if (_loaded.Contains(form) || !_loadedHolds.Remove(form, out holder))
            {
                return RuntimeSemanticsEvaluationResult.Success(VBVoidValue.Void);
            }
        }

        _ = session.ReleaseReference(form, holder);
        return RuntimeSemanticsEvaluationResult.Success(VBVoidValue.Void);
    }

    /// <summary>
    /// The modal forms being waited for, the topmost last.
    /// </summary>
    public IReadOnlyList<VBRuntimeObjectId> Modal
    {
        get
        {
            lock (_gate)
            {
                return [.. _modal];
            }
        }
    }

    /// <summary>
    /// A form is shown modal, over those that are already.
    /// </summary>
    /// <param name="form">The instance of the form's class.</param>
    public void BeginModal(VBRuntimeObjectId form)
    {
        lock (_gate)
        {
            _modal.Add(form);
        }
    }

    /// <summary>
    /// A form's modal show is over.
    /// </summary>
    /// <param name="form">The instance of the form's class.</param>
    public void EndModal(VBRuntimeObjectId form)
    {
        lock (_gate)
        {
            var index = _modal.LastIndexOf(form);
            if (index >= 0)
            {
                _modal.RemoveAt(index);
            }
        }
    }

    /// <summary>
    /// Forgets every form, as an <c>End</c> forgets every object: none of them raises anything as it goes.
    /// </summary>
    public void Clear()
    {
        lock (_gate)
        {
            _loaded.Clear();
            _unloaded.Clear();
            _held.Clear();
            _listening.Clear();
            _designed.Clear();
            _loadedHolds.Clear();
            _unloading.Clear();
            _modal.Clear();
            _loadedVisualBasic6.Clear();
            Collection = null;
            FormsCollection = null;
            Monitor.PulseAll(_gate);
        }
    }

    /// <summary>
    /// The name of a Visual Basic 6.0 form that is loaded: any one of them, when several are.
    /// </summary>
    /// <param name="session">The session whose forms are looked at.</param>
    /// <returns>The form's name, or <see langword="null"/> when no VB6 form is loaded.</returns>
    public string? LoadedVisualBasic6(IRuntimeSession session)
    {
        VBRuntimeObjectId[] loaded;
        lock (_gate)
        {
            loaded = [.. _loadedVisualBasic6];
        }

        return loaded
            .Select(form => session.Symbols.TryGetInstance(form, out var live) ? live.ClassModule.Name : null)
            .FirstOrDefault(name => name is not null);
    }

    /// <summary>
    /// Waits while a Visual Basic 6.0 form is loaded or a handler of the program is running: a VB6 program does not end with its entry point, and runs until its
    /// last form is unloaded (observed in VB6, a form shown or only loaded) and the handler that unloaded it is done, whatever it calls next (observed in VB6,
    /// with <c>DoEvents</c> and with a call to another process). Such a handler can load another form. Meanwhile the turn is given up, so that the forms' events
    /// are handled as the program's, as in a modal form's <c>Show</c>, and the messages of the forms' windows are let through, as they are once a program ends
    /// (<see cref="HoldWhileRunning"/>). Returns at once for a program that has no VB6 form.
    /// </summary>
    /// <remarks>
    /// The wait is over when no VB6 form is loaded and no handler is running, when a handler ends or stops the program (<see cref="ISessionHalt.Pending"/>),
    /// when a handler fails with an error nothing catches while a form is loaded (<see cref="TryFail"/>), or when <paramref name="end"/> is cancelled. When
    /// <paramref name="end"/> is cancelled, the program is ended as an <c>End</c> ends it, and its forms are hidden with none of its code run. A handler's
    /// error that ends the wait ends the program with that error, and the forms are hidden as that handler's event ends, the same way. A program run
    /// unattended (<see cref="IRuntimeSession.RunsUnattended"/>) waits for its handlers only: nobody is there to unload a form
    /// they leave loaded, which is an error.
    /// </remarks>
    /// <param name="session">The session the program runs in.</param>
    /// <param name="end">Ends the program, as the debugger's End or a cancelled run does.</param>
    /// <returns>
    /// The error the program ends with: the one a handler failed with, or <c>VBR50001</c> for a program run unattended whose handlers left a form loaded;
    /// <see langword="null"/> otherwise.
    /// </returns>
    public RuntimeSemanticsEvaluationResult? WaitWhileLoaded(IRuntimeSession session, CancellationToken end)
    {
        var turn = session.Turn as SessionTurn;
        lock (_gate)
        {
            // with no form to hide, a stop that came before the wait is answered as the run ends (RuntimeExecutionPipeline.RunProgram).
            if (_loadedVisualBasic6.Count == 0
                && (end.IsCancellationRequested || turn is not { HasHandlers: true } || !_designers.Values.Any(form => form.HasVisualBasic6FormModel)))
            {
                return null;
            }
        }

        // an event can come between the end of a wait and the turn taken back: what it left is seen with the turn, when none can.
        RuntimeSemanticsEvaluationResult? failed;
        do
        {
            failed = WaitOnce(session, turn, end);
        }
        while (failed is null && GoesOnWaiting(session, turn, end));

        if (failed is not null)
        {
            return failed;
        }

        // a handler whose call the end cut asks for a break, before the program looks or after: it is ended all the same.
        if (end.IsCancellationRequested)
        {
            (session.Halt as SessionHalt)?.EndTheProgram();
            HideAll(session);
        }

        return session.RunsUnattended && session.Halt.Pending is null && LoadedVisualBasic6(session) is { } loaded
            ? RuntimeSemanticsEvaluationResult.Error(Unattended.NobodyToUnload(session, loaded))
            : null;
    }

    // whether something of the program is left: a form somebody can unload, or a handler, which can load another; and nothing ended the program.
    private bool GoesOnWaiting(IRuntimeSession session, SessionTurn? turn, CancellationToken end)
    {
        lock (_gate)
        {
            return ((_loadedVisualBasic6.Count > 0 && !session.RunsUnattended) || turn is { HasHandlers: true })
                && session.Halt.Pending is null && _failed is null && !end.IsCancellationRequested;
        }
    }

    // gives the turn up until nothing of the program is left, or it is ended: the error of the handler that ended it, if one did.
    private RuntimeSemanticsEvaluationResult? WaitOnce(IRuntimeSession session, SessionTurn? turn, CancellationToken end)
    {
        RDCore.External.Forms.IFormHost? host;
        lock (_gate)
        {
            host = _host;
            (_waiting, _failed) = (true, null);
        }

        RuntimeSemanticsEvaluationResult? failed;

        // a handler is counted until its event is over: the turn says when, and the program looks again then.
        if (turn is not null)
        {
            turn.Changed += Wake;
        }

        try
        {
            // nothing of the program runs while it waits: the windows' messages its run holds (Turn.Running, which a yield does not tell) reach the forms, a
            // close button's included, until it runs again.
            using (end.Register(Wake))
            using (session.Turn.Yield())
            {
                host?.Hold(false);
                bool hasFailed;
                try
                {
                    lock (_gate)
                    {
                        while (GoesOnWaiting(session, turn, end))
                        {
                            _ = Monitor.Wait(_gate);
                        }
                    }
                }
                finally
                {
                    // the host can be one that a handler met during the wait, with the program's first form.
                    lock (_gate)
                    {
                        (hasFailed, host) = (_failed is not null, _host);
                    }

                    // the forms are hidden as the event of the handler that failed ends, and a handler that shows one can't be done before.
                    if (hasFailed)
                    {
                        turn?.EndTheProgram();
                    }

                    host?.Hold(true);
                }
            }
        }
        finally
        {
            if (turn is not null)
            {
                turn.Changed -= Wake;
            }

            // with the turn: a handler that ran before the program had it back can have failed too.
            lock (_gate)
            {
                failed = _failed;
                (_waiting, _failed) = (false, null);
            }
        }

        return failed;
    }

    /// <summary>
    /// Ends a program that waits while a form is loaded (<see cref="WaitWhileLoaded"/>) with the error a handler of its forms failed with: an error nothing
    /// catches ends a Visual Basic 6.0 program. From then on none of the program's code runs, as after an <c>End</c>: the session's halt
    /// says so, until the program ends with the error (<see cref="RuntimeExecutionPipeline.RunProgram"/>).
    /// </summary>
    /// <param name="session">The session the program runs in.</param>
    /// <param name="failed">What the handler failed with.</param>
    /// <returns>
    /// Whether a program waits while a form is loaded, and is ended with the error; <see langword="false"/> when no program waits, or no form is loaded, and
    /// the error is only told.
    /// </returns>
    public bool TryFail(IRuntimeSession session, RuntimeSemanticsEvaluationResult failed)
    {
        lock (_gate)
        {
            if (!_waiting || _loadedVisualBasic6.Count == 0)
            {
                return false;
            }

            _failed ??= failed;
            (session.Halt as SessionHalt)?.EndTheProgram();
            Monitor.PulseAll(_gate);
            return true;
        }
    }

    // a program that waits for its forms checks again whether its wait is over.
    private void Wake()
    {
        lock (_gate)
        {
            Monitor.PulseAll(_gate);
        }
    }

    /// <summary>
    /// Whether an instance is of a Visual Basic 6.0 form's class.
    /// </summary>
    /// <param name="session">The session the instance is of.</param>
    /// <param name="form">The instance.</param>
    public bool IsVisualBasic6(IRuntimeSession session, VBRuntimeObjectId form)
        => session.Symbols.TryGetInstance(form, out var live) && IsVisualBasic6(live.ClassModule);

    /// <summary>
    /// Holds the messages of the windows of <paramref name="host"/>'s forms while a program of the session runs, from now on (<see cref="RDCore.External.Forms.IFormHost.Hold"/>):
    /// MS-VBA dispatches none until the program waits for them or ends. Done once, when the session's first form is created. When a handler creates it while
    /// the program waits for its handlers and forms (<see cref="WaitWhileLoaded"/>), they are let through for as long as it does.
    /// </summary>
    /// <param name="session">The session whose programs hold them.</param>
    /// <param name="host">The host of the session's forms.</param>
    public void HoldWhileRunning(IRuntimeSession session, RDCore.External.Forms.IFormHost host)
    {
        bool waits;
        lock (_gate)
        {
            if (_holding)
            {
                return;
            }

            _holding = true;
            _host = host;
            waits = _waiting;
        }

        session.Turn.Running += host.Hold;
        host.Hold(session.Turn.IsRunning && !waits);
    }

    private RDCore.External.Forms.IFormHost? _host;

    /// <summary>
    /// Hides the forms (<see cref="HideAll"/>) when the code a server called or raised an event for ended the program: an <c>End</c>, an error, or a debugger
    /// that stopped it there. That ends the wait of the call the program is in, a modal form's <c>Show</c> (<strong>MS-VBAL §5.4.2.22</strong>).
    /// </summary>
    /// <param name="session">The session whose forms they are.</param>
    public void HideAllIfEnded(IRuntimeSession session)
    {
        if (session.Halt.Pending is RuntimeHaltKind.End)
        {
            HideAll(session);
        }
    }

    /// <summary>
    /// Hides every loaded form of the session that is shown, as a program that ends does (an <c>End</c> in a handler of one of their events, or a debugger that ended
    /// the program there): the modal form the program waits for returns from its <c>Show</c>, and the program goes on to its end.
    /// </summary>
    /// <remarks>
    /// Hiding runs none of the program's code: no <c>QueryClose</c>, no <c>Deactivate</c>; the events the forms raise as they go find a program that is ending.
    /// </remarks>
    /// <param name="session">The session whose forms they are.</param>
    public void HideAll(IRuntimeSession session)
    {
        RDCore.External.Forms.IFormHost? host;
        VBRuntimeObjectId[] loaded;
        lock (_gate)
        {
            host = _host;
            loaded = [.. _loaded];
        }

        if (host is null)
        {
            return;
        }

        foreach (var form in loaded)
        {
            if (!session.ExternalObjects.TryGet(form, out _, out var hosted) || hosted is null)
            {
                continue;
            }

            using (session.Turn.Yield())
            {
                try
                {
                    if (host.IsShown(hosted))
                    {
                        host.Hide(hosted);
                    }
                }
                catch (RDCore.External.Automation.AutomationException)
                {
                    // a form whose window is gone already is hidden.
                }
            }
        }
    }

    /// <summary>
    /// The <c>Controls</c> collection of a hosted form, and the names of the controls its designer declares: those <c>Controls.Remove</c> cannot remove (444).
    /// </summary>
    /// <param name="form">The instance of the form's class.</param>
    /// <param name="controls">The handle of its <c>Controls</c> collection.</param>
    /// <param name="names">The names its designer declares.</param>
    public void Designed(VBRuntimeObjectId form, object controls, IEnumerable<string> names)
    {
        lock (_gate)
        {
            _designed[controls] = (form, new HashSet<string>(names, StringComparer.OrdinalIgnoreCase));
        }
    }

    /// <summary>
    /// The names of the controls a hosted form's designer declares, by the handle of the form's <c>Controls</c> collection; <see langword="null"/> for a collection that
    /// is no hosted form's.
    /// </summary>
    /// <param name="controls">The handle of a <c>Controls</c> collection.</param>
    public IReadOnlySet<string>? DesignedNamesOf(object controls)
    {
        lock (_gate)
        {
            return _designed.TryGetValue(controls, out var designed) ? designed.Names : null;
        }
    }

    /// <summary>
    /// A hosted form is listened to, and its controls (<see cref="FormEvents"/>), until it is unloaded or let go of.
    /// </summary>
    /// <param name="form">The instance of the form's class.</param>
    /// <param name="controls">Its controls, as the program knows them.</param>
    /// <param name="leave">What makes the focus leave the form, when it is unloaded (<see cref="Leave"/>).</param>
    /// <param name="stop">What stops listening, and lets the controls go.</param>
    public void Listening(VBRuntimeObjectId form, VBRuntimeObjectId[] controls, Action leave, Action stop)
    {
        lock (_gate)
        {
            _listening[form] = (controls, leave, stop);
        }
    }

    /// <summary>
    /// The focus leaves a form that is being unloaded, while it is still listened to: the extender's events of the control that had it - its pending update, its
    /// <c>Exit</c> - after the form's <c>QueryClose</c> and before its <c>Terminate</c>. A form that is not listened to is left
    /// as it is.
    /// </summary>
    /// <param name="form">The instance of the form's class.</param>
    public void Leave(VBRuntimeObjectId form)
    {
        Action? leave;
        lock (_gate)
        {
            leave = _listening.TryGetValue(form, out var listened) ? listened.Leave : null;
        }

        leave?.Invoke();
    }

    /// <summary>
    /// Whether an object is a hosted form that is listened to, or a control such a form listens to: its events are the form's to handle, whatever
    /// <c>WithEvents</c> variable holds it or lets it go.
    /// </summary>
    /// <param name="source">The object.</param>
    public bool IsListened(VBRuntimeObjectId source)
    {
        lock (_gate)
        {
            return _listening.ContainsKey(source) || _listening.Values.Any(listened => listened.Controls.Contains(source));
        }
    }

    /// <summary>
    /// Stops listening to a form and its controls, when it is unloaded or let go of. A form that is not listened to is left as it is.
    /// </summary>
    /// <param name="form">The instance of the form's class.</param>
    public void StopListening(VBRuntimeObjectId form)
    {
        Action? stop;
        lock (_gate)
        {
            stop = _listening.Remove(form, out var listened) ? listened.Stop : null;
            foreach (var controls in _designed.Where(designed => designed.Value.Form.Equals(form)).Select(designed => designed.Key).ToList())
            {
                _ = _designed.Remove(controls);
            }
        }

        stop?.Invoke();
    }

    /// <summary>
    /// The identity of the session's <c>UserForms</c> collection: one object, the same every time it is asked for. Its instance is made
    /// by whatever first asks for it.
    /// </summary>
    public VBRuntimeObjectId? Collection { get; set; }

    /// <summary>
    /// The identity of the session's <c>Forms</c> collection, a Visual Basic 6.0 program's: one object, the same every time it is asked for. Its instance is made
    /// by whatever first asks for it.
    /// </summary>
    public VBRuntimeObjectId? FormsCollection { get; set; }

    /// <summary>
    /// Holds a form the collection loaded (<c>UserForms.Add</c>), which stays loaded with nothing else referring to it (U05), until it is unloaded.
    /// </summary>
    /// <param name="form">The form.</param>
    /// <param name="holder">The reference the collection holds it by.</param>
    public void Hold(VBRuntimeObjectId form, IBindingHandle holder)
    {
        lock (_gate)
        {
            _held[form] = holder;
        }
    }

    /// <summary>
    /// Lets go of a form the collection held, when it is unloaded.
    /// </summary>
    /// <param name="form">The form.</param>
    /// <param name="holder">The reference the collection held it by.</param>
    /// <returns>Whether the collection held it.</returns>
    public bool LetGo(VBRuntimeObjectId form, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IBindingHandle? holder)
    {
        lock (_gate)
        {
            return _held.Remove(form, out holder);
        }
    }

    /// <summary>The forms of <paramref name="session"/>.</summary>
    public static SessionForms Of(IRuntimeSession session) => Sessions.GetValue(session, _ => new SessionForms());

    /// <summary>The forms that are loaded, in the order they were.</summary>
    public IReadOnlyList<VBRuntimeObjectId> Loaded
    {
        get
        {
            lock (_gate)
            {
                return [.. _loaded];
            }
        }
    }

    /// <summary>A form is loaded: its instance was created.</summary>
    public void Load(VBRuntimeObjectId form)
    {
        lock (_gate)
        {
            if (!_loaded.Contains(form))
            {
                _loaded.Add(form);
            }
        }
    }

    /// <summary>Whether a form was unloaded.</summary>
    public bool IsUnloaded(VBRuntimeObjectId form)
    {
        lock (_gate)
        {
            return _unloaded.Contains(form);
        }
    }

    /// <summary>A form is unloaded: it is no longer loaded, and its object is one whose form is gone.</summary>
    public void Unload(VBRuntimeObjectId form)
    {
        lock (_gate)
        {
            _ = _loaded.Remove(form);
            _ = _unloaded.Add(form);
        }
    }

    /// <summary>
    /// A form's object is let go of, and forgotten.
    /// </summary>
    /// <returns>Whether the form was still loaded, and is terminated now; <see langword="false"/> for one that was unloaded, and terminated then.</returns>
    public bool Release(VBRuntimeObjectId form)
    {
        lock (_gate)
        {
            if (_unloaded.Remove(form))
            {
                return false;
            }

            return _loaded.Remove(form);
        }
    }
}

/// <summary>
/// The event procedures of a form's own code: <c>UserForm_Initialize</c>, <c>UserForm_QueryClose</c>, <c>UserForm_Terminate</c>, by the name VBA gives them
/// whatever the form is named.
/// </summary>
internal static class FormHandlers
{
    /// <summary>The <c>CloseMode</c> of a form <c>Unload</c> unloads (<strong>MS-VBAL §6.1.1.13</strong> <c>vbFormCode</c>).</summary>
    public const short FormCode = 1;

    /// <summary>The <c>CloseMode</c> of a form its user closes - its close button, Alt+F4 (<strong>MS-VBAL §6.1.1.13</strong> <c>vbFormControlMenu</c>).</summary>
    public const short FormControlMenu = 0;

    /// <summary>
    /// Unloads a form, as <c>Unload</c> does and as its user closing it does (observed in Excel): its <c>QueryClose</c> first, which can cancel it;
    /// then the focus leaves it (<see cref="SessionForms.Leave"/>); then its <c>Terminate</c>, its window, its default instance - which the next reference makes
    /// again - and the collection's hold on it, if <c>UserForms.Add</c> loaded it. The object stays, for whatever holds it, and its designer's members fail. A form that was unloaded already is left as it is.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="bindings">What calls a procedure of the session's code.</param>
    /// <param name="form">The form's instance.</param>
    /// <param name="closeMode">Why it is unloaded: <see cref="FormCode"/>, <see cref="FormControlMenu"/>.</param>
    public static RuntimeSemanticsEvaluationResult Unload(IRuntimeSession session, ICallableBindingFactory bindings, VBRuntimeObjectId form, short closeMode)
    {
        var forms = SessionForms.Of(session);
        if (forms.IsVisualBasic6(session, form))
        {
            return UnloadVisualBasic6(session, bindings, form, closeMode);
        }

        if (forms.IsUnloaded(form))
        {
            return RuntimeSemanticsEvaluationResult.Success(VBVoidValue.Void);
        }

        var asked = QueryClose(session, bindings, form, closeMode, out var cancelled);
        if (!asked.IsSuccess || cancelled)
        {
            return asked.IsSuccess ? RuntimeSemanticsEvaluationResult.Success(VBVoidValue.Void) : asked;
        }

        try
        {
            forms.Leave(form);
        }
        catch (RDCore.External.Automation.AutomationException)
        {
            // a form whose window is gone already - its host went with it - has no control to leave.
        }

        forms.Unload(form);
        forms.StopListening(form);
        var terminated = Raise(session, bindings, form, "Terminate");

        // the form's window goes with it; the object stays, for whatever holds it (L15) - but no longer for the collection, if it loaded it (UserForms.Add).
        session.ExternalObjects.Release(form);
        ReleaseDefaultInstance(session, form);
        if (forms.LetGo(form, out var holder))
        {
            _ = session.ReleaseReference(form, holder);
        }

        return terminated.IsSuccess ? RuntimeSemanticsEvaluationResult.Success(VBVoidValue.Void) : terminated;
    }

    // a Visual Basic 6.0 form: one that is not loaded, or is being unloaded, is left as it is. QueryUnload, then Unload, each of which can cancel it; then the focus
    // leaves it, its window goes, and it is no longer loaded once its Unload has returned. Its instance stays, with its variables and under its name: the next built-in
    // member loads it again, and its Terminate waits for its last reference.
    private static RuntimeSemanticsEvaluationResult UnloadVisualBasic6(IRuntimeSession session, ICallableBindingFactory bindings, VBRuntimeObjectId form, short unloadMode)
    {
        var forms = SessionForms.Of(session);
        if (!forms.BeginUnload(form))
        {
            return RuntimeSemanticsEvaluationResult.Success(VBVoidValue.Void);
        }

        var kept = true;
        try
        {
            var asked = Ask(session, bindings, form, "QueryUnload", [0, unloadMode], out var cancelled);
            if (!asked.IsSuccess || cancelled)
            {
                return asked.IsSuccess ? RuntimeSemanticsEvaluationResult.Success(VBVoidValue.Void) : asked;
            }

            var unloading = Ask(session, bindings, form, "Unload", [0], out cancelled);
            if (!unloading.IsSuccess || cancelled)
            {
                return unloading.IsSuccess ? RuntimeSemanticsEvaluationResult.Success(VBVoidValue.Void) : unloading;
            }

            try
            {
                forms.Leave(form);
            }
            catch (RDCore.External.Automation.AutomationException)
            {
                // a form whose window is gone already (its host went with it) has no control to leave.
            }

            forms.StopListening(form);
            session.ExternalObjects.Release(form);
            kept = false;
        }
        finally
        {
            forms.EndUnload(form, unloaded: !kept);
        }

        // the loaded forms let go of it: what else holds it (its name, a variable, a running procedure's Me) keeps it, and the last of them runs its Terminate.
        return forms.LetGoOfLoaded(session, form);
    }

    // a form's default instance that is unloaded is let go of, as Set UserForm1 = Nothing lets it go: the next reference to it makes another (L12, L55).
    private static void ReleaseDefaultInstance(IRuntimeSession session, VBRuntimeObjectId form)
    {
        if (!session.Symbols.TryGetInstance(form, out var live))
        {
            return;
        }

        var resolver = session.Symbols.Resolver;
        var instance = new VBPredeclaredInstanceSymbol(live.ClassModule);
        if (!resolver.TryGetAddress(instance, out var address) || !resolver.TryRead(address, out var holder)
            || holder.Value is not VBRuntimeValue<VBRuntimeObjectId> { StoredValue: var held } || !held.Equals(form))
        {
            return;
        }

        var before = ObjectReferences.HeldIn(session, holder);
        holder.SetValue(resolver, VBObjectValue.Nothing.RuntimeValue);
        ObjectReferences.Rebind(session, holder, before);
    }

    /// <summary>
    /// Runs a form's handler of an event that has no arguments, if its code has one that declares no parameters.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="bindings">What calls a procedure of the session's code.</param>
    /// <param name="form">The form's instance.</param>
    /// <param name="name">The event: <c>Initialize</c>, <c>Terminate</c>.</param>
    public static RuntimeSemanticsEvaluationResult Raise(IRuntimeSession session, ICallableBindingFactory bindings, VBRuntimeObjectId form, string name)
        => session.Symbols.TryGetInstance(form, out var live) && CalledBy(live.ClassModule, $"{PrefixOf(session, live.ClassModule)}_{name}", given: 0) is { } handler
            ? bindings.ForMember(handler).Call(session.Symbols.Resolver, [new VBObjectValue(form).RuntimeValue])
            : RuntimeSemanticsEvaluationResult.Success(VBVoidValue.Void);

    /// <summary>
    /// Asks a form whether it may close (<c>UserForm_QueryClose(Cancel, CloseMode)</c>): the handler gets <c>Cancel</c> by reference, and a form whose handler
    /// leaves it anything but 0 stays loaded. A form whose code has no handler closes.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="bindings">What calls a procedure of the session's code.</param>
    /// <param name="form">The form's instance.</param>
    /// <param name="closeMode">Why it closes (<c>VbQueryClose</c>).</param>
    /// <param name="cancelled">Whether the handler cancelled it.</param>
    public static RuntimeSemanticsEvaluationResult QueryClose(
        IRuntimeSession session, ICallableBindingFactory bindings, VBRuntimeObjectId form, short closeMode, out bool cancelled)
        => Ask(session, bindings, form, "QueryClose", [0, closeMode], out cancelled);

    // runs a form's handler of an event whose first argument is Cancel, by reference, with the rest given: whatever the handler leaves in Cancel but 0 cancels what
    // the event asks about. A form whose code has no handler cancels nothing.
    private static RuntimeSemanticsEvaluationResult Ask(
        IRuntimeSession session, ICallableBindingFactory bindings, VBRuntimeObjectId form, string name, short[] given, out bool cancelled)
    {
        cancelled = false;
        if (HandlerOf(session, form, name) is not { } handler)
        {
            return RuntimeSemanticsEvaluationResult.Success(VBVoidValue.Void);
        }

        // MS-VBAL §5.4.2.20: an argument passed by reference is a location the handler can write to, which is where the cancellation is read from.
        var parameters = MemberParameters.WithoutMe(MemberParameters.Of(handler)).ToArray();
        var values = given.Select(value => new VBIntegerValue(value)).ToArray();
        var temporaries = new List<MemoryAddress>();
        var arguments = new List<IRuntimeValue> { new VBObjectValue(form).RuntimeValue };
        MemoryAddress? cancel = null;
        try
        {
            for (var index = 0; index < parameters.Length; index++)
            {
                var value = index < values.Length ? values[index] : new VBIntegerValue(0);
                if (RuntimeProcedureInvoker.IsByRef(parameters[index].ParameterKind)
                    && session.Storage.TryAllocate(VBIntegerType.TypeInfo.DefaultValue.Size, new ValueBindingHandle(value.RuntimeValue), out var address))
                {
                    temporaries.Add(address);
                    cancel ??= index == 0 ? address : null;
                    arguments.Add(new VBRuntimeReference(address));
                }
                else
                {
                    arguments.Add(value.RuntimeValue);
                }
            }

            var handled = bindings.ForMember(handler).Call(session.Symbols.Resolver, [.. arguments]);
            if (!handled.IsSuccess)
            {
                return handled;
            }

            cancelled = cancel is { } location && session.Symbols.Resolver.TryRead(location, out var cell)
                && VBIntegerType.TypeInfo.CreateValue(new ValueBindingHandle(cell.Value)) is VBIntegerValue { Value: not 0 };
            return handled;
        }
        finally
        {
            foreach (var address in temporaries)
            {
                _ = session.Storage.TryDeallocate(address);
            }
        }
    }

    // UserForm_<event>: VBA names a form's event procedures after the UserForm, not after the form; VB6 names them after the Form, Form_<event>.
    private static VBTypeMemberSymbol? HandlerOf(IRuntimeSession session, VBRuntimeObjectId form, string name)
        => session.Symbols.TryGetInstance(form, out var live)
            ? live.ClassModule.Members.OfType<VBTypeMemberSymbol>().FirstOrDefault(member =>
                member is VBProcedureMemberSymbol && string.Equals(member.Name, $"{PrefixOf(session, live.ClassModule)}_{name}", StringComparison.OrdinalIgnoreCase))
            : null;

    /// <summary>
    /// The procedure of a form's code that an event calls: the one of the event procedure's name, when it declares as many parameters as the event gives. A
    /// raised event calls no other, as the hint RDC00407 says. The number alone is compared: not the types, nor how each is passed. <c>QueryClose</c>,
    /// <c>QueryUnload</c> and <c>Unload</c>, which the session asks, do not go through here: their procedure is called whatever the number.
    /// </summary>
    /// <param name="form">The form's class.</param>
    /// <param name="name">The event procedure's name: <c>CommandButton1_Click</c>.</param>
    /// <param name="given">The number of arguments the event gives.</param>
    public static VBProcedureMemberSymbol? CalledBy(VBClassModuleSymbol form, string name, int given)
        => form.Members.OfType<VBProcedureMemberSymbol>().FirstOrDefault(member => string.Equals(member.Name, name, StringComparison.OrdinalIgnoreCase)) is { } handler
            && MemberParameters.WithoutMe(MemberParameters.Of(handler)).Length == given ? handler : null;

    /// <summary>
    /// What a form's event procedures are named after: <c>Form</c> for a Visual Basic 6.0 form, <c>UserForm</c> for any other.
    /// </summary>
    /// <param name="session">The session the form is of.</param>
    /// <param name="form">The form's class.</param>
    public static string PrefixOf(IRuntimeSession session, VBClassModuleSymbol form)
        => SessionForms.Of(session).IsVisualBasic6(form) ? "Form" : SDK.Workspace.Forms.FormObject.ClassName;
}
