using RDCore.External.Automation;
using RDCore.External.Native;
using RDCore.External.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.StdLib;
using System.Collections.Concurrent;
using System.Globalization;

namespace RDCore.External.Client;

/// <summary>
/// The automation servers of the machine, reached through the external host: every call is made in that process, and only values and handles cross.
/// </summary>
/// <remarks>
/// <para>
/// A server's object is a <see cref="RemoteObject"/> here: the handle the external host gave it, in the incarnation that holds it. The same object is the same
/// <see cref="RemoteObject"/> for as long as it is held, which is what <c>Is</c> asks.
/// </para>
/// <para>
/// When the external host stops, its objects are gone with it. A call on one fails as a call on the object of an out-of-process server that stopped does in MS-VBA - the
/// server is not available (<c>RPC_S_SERVER_UNAVAILABLE</c>, error 462) - and so does the call that was being made when it stopped (<c>RPC_S_CALL_FAILED</c>).
/// </para>
/// <para>
/// A handler of an event runs while the external host waits for it, and the calls it makes say which event they are made for
/// (<see cref="AutomationRequest.HandlingEvent"/>): the thread that runs the handler is the one that knows. Code evaluated while the handler waits at a stop makes its
/// calls for the event too when the event is synchronous: the thread that raised it makes no other call meanwhile.
/// </para>
/// <para>
/// It is the form host of the machine too (<see cref="Forms.IFormHost"/>): a form is an object of the external host's automation servers, whose members are called as
/// any other's, and what the host adds - its window - is asked of the same process, for the same handle.
/// </para>
/// </remarks>
public sealed class RemoteAutomationServer : IAutomationServer, Forms.IFormHost
{
    private const int CallFailed = unchecked((int)0x800706BE);
    private const int ServerUnavailable = unchecked((int)0x800706BA);
    private const int ServerCannotStart = unchecked((int)0x80080005);
    private const int Unspecified = unchecked((int)0x80004005);

    private readonly ExternalHost _host;
    private readonly ConcurrentDictionary<(int Incarnation, long Handle), RemoteObject> _objects = new();
    private readonly ConcurrentDictionary<(int Incarnation, long Handle), IAutomationEventSink> _sinks = new();
    private readonly object _holdGate = new();

    // whether a program runs, as it was last said (Hold), and the incarnation last told it - once the telling succeeded. Two sessions that share this server can
    // have their tellings cross on the way (one's true sent after the other's false): each is sent outside the gate, as it was before there was one.
    private bool _running;
    private Incarnation? _told;

    // the program's App.KeepSystemTheme, as it was last said, and the incarnation last told it, as for the hold.
    private bool _keepSystemTheme;
    private Incarnation? _themeTold;

    // the program's App.Title, as it was last said, and the incarnation last told it, as for the theme.
    private string _applicationName = string.Empty;
    private Incarnation? _nameTold;

    // the program's regional settings, as they were last said, and the incarnation last told them, as for the name.
    private RegionalSettings _regional = RegionalSettings.Default;
    private Incarnation? _regionalTold;

    [ThreadStatic]
    private static long _handlingEvent;

    [ThreadStatic]
    private static bool _isSynchronous;

    // the event of the external host the calling thread makes its calls for, 0 for none, and whether it is synchronous: the thread that raised one makes no other
    // call until it is handled. It is the event whose handler the thread runs; for code evaluated at a stop, the synchronous event of the stopped handler. A thread
    // that makes a call for another takes it from that one.
    internal static (long Number, bool IsSynchronous) HandlingEvent
    {
        get => (_handlingEvent, _isSynchronous);
        set => (_handlingEvent, _isSynchronous) = value;
    }

    /// <summary>
    /// Reaches the machine's automation servers through <paramref name="host"/>, and handles the events they raise.
    /// </summary>
    /// <param name="host">The external host.</param>
    public RemoteAutomationServer(ExternalHost host)
    {
        _host = host;
        _host.AutomationEvent = OnEvent;
        _host.SessionInvoke = OnSessionInvoke;
        _host.SessionRelease = released =>
        {
            if (!_sessionHosts.TryGetValue(released.SessionObject, out var held))
            {
                return;
            }

            held.Host.Release(released.SessionObject, released.Crossings);

            // the entry holds the session's host for as long as a crossing is not accounted for, as the session holds the object (SessionObjectHost):
            // a crossing remembered after this release keeps it.
            lock (_sessionHostsGate)
            {
                if (_sessionHosts.TryGetValue(released.SessionObject, out var current) && current.Crossings > released.Crossings)
                {
                    _sessionHosts[released.SessionObject] = current with { Crossings = current.Crossings - released.Crossings };
                }
                else
                {
                    _ = _sessionHosts.TryRemove(released.SessionObject, out _);
                }
            }
        };
    }

    // what answers for each object of a session this end handed over, by its identity: the sessions that share the external host each answer for their own,
    // and how many times the object was handed over that the stand-in's release has not accounted for.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, HeldSessionObject> _sessionHosts = new();
    private readonly object _sessionHostsGate = new();

    private sealed record class HeldSessionObject(ISessionObjectHost Host, int Crossings);

    // the objects of a session among the values that cross: what answers for each is remembered, for the calls and the releases that come back.
    internal void Remember(object? value)
    {
        switch (value)
        {
            case SessionObjectReference reference:
                lock (_sessionHostsGate)
                {
                    var crossings = _sessionHosts.TryGetValue(reference.SessionObject, out var held) ? held.Crossings : 0;
                    _sessionHosts[reference.SessionObject] = new HeldSessionObject(reference.Host, crossings + 1);
                }

                break;
            case Array elements:
                foreach (var element in elements)
                {
                    Remember(element);
                }

                break;
        }
    }

    // what a call or an event left in its arguments crosses to the external host where it is not what the server passed: the server holds that already, and
    // nothing of it is handed over again.
    private void RememberLeft(object?[] passed, object?[] left)
    {
        for (var index = 0; index < left.Length; index++)
        {
            if (!ReferenceEquals(passed[index], left[index]))
            {
                Remember(left[index]);
            }
        }
    }

    // a call the external host's server made to an object of the session, through its stand-in: answered here as an event is, with the calls the session makes
    // meanwhile made on the external host's waiting thread.
    private SessionInvokeResult OnSessionInvoke(Incarnation incarnation, SessionInvokeParams call)
    {
        if (!_sessionHosts.TryGetValue(call.SessionObject, out var held))
        {
            return new SessionInvokeResult { Failure = new ExternalFailure { HResult = unchecked((int)0x800A01A8), Message = "The object of the session is gone." } };
        }

        var outer = HandlingEvent;
        HandlingEvent = (call.Event, call.IsSynchronous);
        try
        {
            var arguments = call.Arguments.Select(argument => ExternalValues.FromWire(argument, handle => ObjectOf(incarnation, handle))).ToArray();
            var passed = (object?[])arguments.Clone();
            var returned = held.Host.Invoke(
                new SessionObjectCall(call.SessionObject, call.Name, call.DispatchId, call.Invocation, arguments, call.IsSynchronous, Thread.Sleep));
            Remember(returned);
            RememberLeft(passed, arguments);
            return new SessionInvokeResult
            {
                Returned = ExternalValues.ToWire(returned, value => HandleIn(incarnation, value)),
                Arguments = [.. arguments.Select(argument => ExternalValues.ToWire(argument, value => HandleIn(incarnation, value)))],
            };
        }
        catch (AutomationException failure)
        {
            return new SessionInvokeResult { Failure = ExternalFailure.Of(failure) };
        }
        finally
        {
            HandlingEvent = outer;
        }
    }

    // an external host that cannot be started is not a machine with no servers: the program that asks for one is told the server could not be started.
    /// <inheritdoc/>
    public bool IsAvailable => !_host.TryConnect(out var incarnation) || incarnation!.IsAutomationAvailable;

    // as for the servers: an external host that cannot be started is not a machine with no forms, and the program that shows one is told it could not be started.
    bool Forms.IFormHost.IsAvailable => !_host.TryConnect(out var incarnation) || incarnation!.IsFormHostAvailable;

    // nor a host of no Visual Basic 6.0 forms: the New of such a form's class goes on to the form's creation, which says the host could not be started.
    bool Forms.IFormHost.HostsVisualBasic6Forms => !_host.TryConnect(out var incarnation) || incarnation!.HostsVisualBasic6Forms;

    /// <inheritdoc/>
    public object Create(Forms.FormDefinition form)
    {
        var incarnation = Connect();
        TellBeforeAWindow(incarnation);
        var created = Send<FormCreateParams, AutomationObjectResult>(incarnation, ExternalProtocol.FormCreate, FormCreateParams.Of(form, _handlingEvent));
        return ObjectOf(incarnation, created.Handle);
    }

    /// <inheritdoc/>
    public Forms.ScreenSize GetScreenSize(bool unattended)
    {
        var answered = SendToWindows<FormUnattendedParams, FormScreenResult>(
            ExternalProtocol.FormScreen, new FormUnattendedParams { Unattended = unattended, HandlingEvent = _handlingEvent });
        return new(answered.Width, answered.Height);
    }

    /// <inheritdoc/>
    public bool ClipboardHasText(bool unattended)
        => SendToWindows<FormUnattendedParams, FormClipboardHasTextResult>(
            ExternalProtocol.FormClipboardHasText, new FormUnattendedParams { Unattended = unattended, HandlingEvent = _handlingEvent }).HasText;

    /// <inheritdoc/>
    public string? GetClipboardText(bool unattended)
        => SendToWindows<FormUnattendedParams, FormClipboardTextResult>(
            ExternalProtocol.FormClipboardText, new FormUnattendedParams { Unattended = unattended, HandlingEvent = _handlingEvent }).Text;

    /// <inheritdoc/>
    public void SetClipboardText(string? text, bool unattended)
        => _ = SendToWindows<FormSetClipboardTextParams, ExternalDoneResult>(
            ExternalProtocol.FormSetClipboardText, new FormSetClipboardTextParams { Text = text, Unattended = unattended, HandlingEvent = _handlingEvent });

    // the host's windows can be started for the request, which takes the program's name then, so the host is told as before a window.
    private TResult SendToWindows<TParams, TResult>(string method, TParams request)
        where TParams : AutomationRequest
        where TResult : ExternalResult
    {
        var incarnation = Connect();
        TellBeforeAWindow(incarnation);
        return Send<TParams, TResult>(incarnation, method, request);
    }

    // an incarnation not told yet (one the window starts, the session having got it ready in the background too late, or one that is up and was never
    // told) is told, before it makes a window (a form, or a dialog, which can be its first), whether a program runs, false as well as true, so that what
    // the window posts as it is made waits as it would in a host told; the theme its windows are in, so that the window is made in it; the program's
    // name, which the first window of the host names its application with; and its regional settings, which a form converts by.
    private void TellBeforeAWindow(Incarnation incarnation)
    {
        TellHold(incarnation, onlyIfUntold: true);
        TellTheme(incarnation, onlyIfUntold: true);
        TellName(incarnation, onlyIfUntold: true);
        TellRegional(incarnation, onlyIfUntold: true);
    }

    /// <inheritdoc/>
    public void Show(object form, bool modal, object? owner = null)
    {
        // the external host gives its form an owner only when it holds the owner: an owner from another incarnation of the host is not one of its forms.
        var remote = Live(form);
        long? ownerHandle = owner is RemoteObject { Incarnation.IsLost: false } held && held.Incarnation == remote.Incarnation ? held.Handle : null;
        _ = Send<FormShowParams, ExternalDoneResult>(remote.Incarnation, ExternalProtocol.FormShow,
            new FormShowParams { Target = remote.Handle, Modal = modal, Owner = ownerHandle, HandlingEvent = _handlingEvent });
    }

    /// <inheritdoc/>
    public void Hide(object form)
    {
        var remote = Live(form);
        _ = Send<FormParams, ExternalDoneResult>(remote.Incarnation, ExternalProtocol.FormHide, new FormParams { Target = remote.Handle, HandlingEvent = _handlingEvent });
    }

    /// <inheritdoc/>
    public bool IsShown(object form)
    {
        var remote = Live(form);
        return Send<FormParams, FormIsShownResult>(remote.Incarnation, ExternalProtocol.FormIsShown, new FormParams { Target = remote.Handle, HandlingEvent = _handlingEvent }).IsShown;
    }

    /// <inheritdoc/>
    public string GetCaption(object form)
    {
        var remote = Live(form);
        return Send<FormCaptionParams, FormCaptionResult>(remote.Incarnation, ExternalProtocol.FormCaption, new FormCaptionParams { Target = remote.Handle, HandlingEvent = _handlingEvent }).Caption;
    }

    /// <inheritdoc/>
    public void SetCaption(object form, string caption)
    {
        var remote = Live(form);
        _ = Send<FormCaptionParams, FormCaptionResult>(
            remote.Incarnation, ExternalProtocol.FormCaption, new FormCaptionParams { Target = remote.Handle, Caption = caption, HandlingEvent = _handlingEvent });
    }

    /// <inheritdoc/>
    public Forms.FormBounds GetBounds(object form)
    {
        var remote = Live(form);
        return Send<FormBoundsParams, FormBoundsResult>(remote.Incarnation, ExternalProtocol.FormBounds, new FormBoundsParams { Target = remote.Handle, HandlingEvent = _handlingEvent }).Bounds;
    }

    /// <inheritdoc/>
    public void SetBounds(object form, Forms.FormBounds bounds)
    {
        var remote = Live(form);
        _ = Send<FormBoundsParams, FormBoundsResult>(
            remote.Incarnation, ExternalProtocol.FormBounds, new FormBoundsParams { Target = remote.Handle, Bounds = bounds, HandlingEvent = _handlingEvent });
    }

    /// <inheritdoc/>
    public void SetStartUpPosition(object form, Forms.FormStartUpPosition position)
    {
        var remote = Live(form);
        var request = new FormStartUpPositionParams { Target = remote.Handle, Position = position, HandlingEvent = _handlingEvent };
        _ = Send<FormStartUpPositionParams, ExternalDoneResult>(remote.Incarnation, ExternalProtocol.FormStartUpPosition, request);
    }

    /// <inheritdoc/>
    public void Leave(object form)
    {
        var remote = Live(form);
        _ = Send<FormParams, ExternalDoneResult>(remote.Incarnation, ExternalProtocol.FormLeave, new FormParams { Target = remote.Handle, HandlingEvent = _handlingEvent });
    }

    // an external host that is not running hosts no window to hold the messages of: it is not started for that, and is told when a form or a dialog starts
    // it (TellBeforeAWindow).
    /// <inheritdoc/>
    public void Hold(bool running)
    {
        lock (_holdGate)
        {
            _running = running;
        }

        if (_host.Running is { } incarnation)
        {
            TellHold(incarnation, onlyIfUntold: false);
        }
    }

    // says to an incarnation whether a program runs; one that was told already is not told again when only the untold are.
    private void TellHold(Incarnation incarnation, bool onlyIfUntold)
    {
        bool running;
        lock (_holdGate)
        {
            if (onlyIfUntold && ReferenceEquals(_told, incarnation))
            {
                return;
            }

            running = _running;
        }

        // an incarnation the telling failed for is not told: the next form tells it again.
        try
        {
            _ = Send<FormHoldParams, ExternalDoneResult>(incarnation, ExternalProtocol.FormHold, new FormHoldParams { Running = running, HandlingEvent = _handlingEvent });
        }
        catch (AutomationException) when (incarnation.IsLost)
        {
            // one that ended meanwhile has no window left to hold the messages of, and what is asked of it next says that it ended.
            return;
        }

        lock (_holdGate)
        {
            _told = incarnation;
        }
    }

    // kept here, and told to the external host when it runs: one that does not is not started for it, and is told when a form or a dialog starts it
    // (TellBeforeAWindow). A telling that fails leaves that incarnation untold, and its next window tells it again.
    bool Forms.IFormHost.KeepSystemTheme
    {
        get
        {
            lock (_holdGate)
            {
                return _keepSystemTheme;
            }
        }
        set
        {
            lock (_holdGate)
            {
                _keepSystemTheme = value;
            }

            if (_host.Running is { } incarnation)
            {
                try
                {
                    TellTheme(incarnation, onlyIfUntold: false);
                }
                catch (AutomationException)
                {
                    lock (_holdGate)
                    {
                        _themeTold = null;
                    }
                }
            }
        }
    }

    // says to an incarnation the theme its windows are in; one that was told already is not told again when only the untold are.
    private void TellTheme(Incarnation incarnation, bool onlyIfUntold)
    {
        bool keep;
        lock (_holdGate)
        {
            if (onlyIfUntold && ReferenceEquals(_themeTold, incarnation))
            {
                return;
            }

            keep = _keepSystemTheme;
        }

        _ = Send<FormKeepSystemThemeParams, ExternalDoneResult>(
            incarnation, ExternalProtocol.FormKeepSystemTheme, new FormKeepSystemThemeParams { KeepSystemTheme = keep, HandlingEvent = _handlingEvent });
        lock (_holdGate)
        {
            _themeTold = incarnation;
        }
    }

    // kept and told as the theme is.
    string Forms.IFormHost.ApplicationName
    {
        get
        {
            lock (_holdGate)
            {
                return _applicationName;
            }
        }
        set
        {
            lock (_holdGate)
            {
                _applicationName = value;
            }

            if (_host.Running is { } incarnation)
            {
                try
                {
                    TellName(incarnation, onlyIfUntold: false);
                }
                catch (AutomationException)
                {
                    lock (_holdGate)
                    {
                        _nameTold = null;
                    }
                }
            }
        }
    }

    // says to an incarnation the name of the program whose forms it shows; one that was told already is not told again when only the untold are.
    private void TellName(Incarnation incarnation, bool onlyIfUntold)
    {
        string name;
        lock (_holdGate)
        {
            if (onlyIfUntold && ReferenceEquals(_nameTold, incarnation))
            {
                return;
            }

            name = _applicationName;
        }

        _ = Send<FormApplicationNameParams, ExternalDoneResult>(
            incarnation, ExternalProtocol.FormApplicationName, new FormApplicationNameParams { Name = name, HandlingEvent = _handlingEvent });
        lock (_holdGate)
        {
            _nameTold = incarnation;
        }
    }

    // kept and told as the name is.
    RegionalSettings Forms.IFormHost.RegionalSettings
    {
        get
        {
            lock (_holdGate)
            {
                return _regional;
            }
        }
        set
        {
            lock (_holdGate)
            {
                _regional = value;
            }

            if (_host.Running is { } incarnation)
            {
                try
                {
                    TellRegional(incarnation, onlyIfUntold: false);
                }
                catch (AutomationException)
                {
                    lock (_holdGate)
                    {
                        _regionalTold = null;
                    }
                }
            }
        }
    }

    // says to an incarnation the regional settings of the program whose forms it shows; one that was told already is not told again when only the untold are.
    private void TellRegional(Incarnation incarnation, bool onlyIfUntold)
    {
        RegionalSettings regional;
        lock (_holdGate)
        {
            if (onlyIfUntold && ReferenceEquals(_regionalTold, incarnation))
            {
                return;
            }

            regional = _regional;
        }

        _ = Send<FormRegionalSettingsParams, ExternalDoneResult>(
            incarnation, ExternalProtocol.FormRegionalSettings, new FormRegionalSettingsParams { Regional = regional, HandlingEvent = _handlingEvent });
        lock (_holdGate)
        {
            _regionalTold = incarnation;
        }
    }

    /// <inheritdoc/>
    public void DoEvents()
    {
        if (_host.Running is { } incarnation)
        {
            _ = Send<FormDoEventsParams, ExternalDoneResult>(incarnation, ExternalProtocol.FormDoEvents, new FormDoEventsParams { HandlingEvent = _handlingEvent });
        }
    }

    // a form is destroyed when it is let go of, as any of the external host's objects is released: there is nothing to ask of it before.
    /// <inheritdoc/>
    public void Destroy(object form) => Release(form);

    // the external host is started on a thread of its own; a call that comes before it is up waits for it as it would have started it.
    /// <inheritdoc/>
    public void Prepare() => _host.Prepare();

    /// <inheritdoc/>
    public object GetObject(SDK.Runtime.Abstract.Execution.ExternalObjectRequest request)
    {
        var incarnation = Connect();
        var obtained = Send<AutomationObtainParams, AutomationObjectResult>(incarnation, ExternalProtocol.AutomationObtain, new AutomationObtainParams
        {
            Source = request.Source,
            ProgId = request.ProgId,
            PathName = request.PathName,
            ServerName = request.ServerName,
            HandlingEvent = _handlingEvent,
        });
        return ObjectOf(incarnation, obtained.Handle);
    }

    /// <inheritdoc/>
    public IReadOnlyList<string>? RegisteredNamesOf(string name)
        => Send<AutomationRegisteredNamesParams, AutomationRegisteredNamesResult>(
            Connect(), ExternalProtocol.AutomationRegisteredNames, new AutomationRegisteredNamesParams { Name = name, HandlingEvent = _handlingEvent }).Names;

    /// <inheritdoc/>
    public object CreateObject(string progId)
    {
        var incarnation = Connect();
        var created = Send<AutomationCreateParams, AutomationObjectResult>(incarnation, ExternalProtocol.AutomationCreate, new AutomationCreateParams { ProgId = progId, HandlingEvent = _handlingEvent });
        return ObjectOf(incarnation, created.Handle);
    }

    /// <inheritdoc/>
    public object? Invoke(object target, string member, AutomationInvocation invocation, object?[] arguments, bool[] byReference, CultureInfo culture)
        => Invoke(target, member, invocation, arguments, byReference, [], culture);

    /// <inheritdoc/>
    public object? Invoke(
        object target, string member, AutomationInvocation invocation, object?[] arguments, bool[] byReference, IReadOnlyList<string> names, CultureInfo culture)
    {
        var remote = Live(target);
        var incarnation = remote.Incarnation;
        foreach (var argument in arguments)
        {
            Remember(argument);
        }

        var invoked = Send<AutomationInvokeParams, AutomationInvokeResult>(incarnation, ExternalProtocol.AutomationInvoke, new AutomationInvokeParams
        {
            Target = remote.Handle,
            Member = member,
            Invocation = invocation,
            Arguments = [.. arguments.Select(argument => ExternalValues.ToWire(argument, value => HandleIn(incarnation, value)))],
            ByReference = byReference,
            ArgumentNames = [.. names],
            Culture = culture.Name,
            HandlingEvent = _handlingEvent,
        });

        for (var index = 0; index < arguments.Length && index < byReference.Length && index < invoked.Arguments.Length; index++)
        {
            if (byReference[index])
            {
                // an object of the session the server left where it was is the one it was given: the server can have let go of it by now, and the session
                // would not find it by its identity.
                var left = ExternalValues.FromWire(invoked.Arguments[index], handle => ObjectOf(incarnation, handle));
                if (left is not ISessionObjectStandIn found || arguments[index] is not ISessionObjectStandIn given || found.SessionObject != given.SessionObject)
                {
                    arguments[index] = left;
                }
            }
        }

        return ExternalValues.FromWire(invoked.Returned, handle => ObjectOf(incarnation, handle));
    }

    /// <inheritdoc/>
    public string? ClassNameOf(object target) => ClassOf(target)?.Name;

    /// <inheritdoc/>
    public bool IsFormHostObject(object target) => ClassOf(target)?.IsFormHostObject is true;

    // what the external host's server says of the class of an object; nothing for an object that is lost, or that it cannot say anything of.
    private AutomationClassNameResult? ClassOf(object target)
    {
        if (target is not RemoteObject { Incarnation.IsLost: false } remote)
        {
            return null;
        }

        try
        {
            return Send<AutomationClassNameParams, AutomationClassNameResult>(
                remote.Incarnation,
                ExternalProtocol.AutomationClassName,
                new AutomationClassNameParams { Target = remote.Handle, HandlingEvent = _handlingEvent });
        }
        catch (AutomationException)
        {
            return null;
        }
    }

    /// <inheritdoc/>
    public bool? IsInstanceOf(object target, string library, string className)
    {
        if (target is not RemoteObject { Incarnation.IsLost: false } remote)
        {
            return null;
        }

        try
        {
            return Send<AutomationIsInstanceOfParams, AutomationIsInstanceOfResult>(
                remote.Incarnation, ExternalProtocol.AutomationIsInstanceOf,
                new AutomationIsInstanceOfParams { Target = remote.Handle, Library = library, ClassName = className, HandlingEvent = _handlingEvent }).IsInstance;
        }
        catch (AutomationException)
        {
            return null;
        }
    }

    /// <inheritdoc/>
    public SessionPicture? PictureOf(object target)
    {
        if (target is not RemoteObject)
        {
            return null;
        }

        // a lost host's failure is the program's: a picture that could not be read is not one that holds nothing.
        var remote = Live(target);
        return Send<AutomationPictureParams, AutomationPictureResult>(
            remote.Incarnation, ExternalProtocol.AutomationPicture,
            new AutomationPictureParams { Target = remote.Handle, HandlingEvent = _handlingEvent }).Picture;
    }

    /// <inheritdoc/>
    public bool MoveNext(object enumerator, out object? current)
    {
        var remote = Live(enumerator);
        var moved = Send<AutomationMoveNextParams, AutomationMoveNextResult>(
            remote.Incarnation, ExternalProtocol.AutomationMoveNext, new AutomationMoveNextParams { Enumerator = remote.Handle, HandlingEvent = _handlingEvent });
        current = ExternalValues.FromWire(moved.Current, handle => ObjectOf(remote.Incarnation, handle));
        return moved.Moved;
    }

    /// <inheritdoc/>
    public void Reset(object enumerator)
    {
        var remote = Live(enumerator);
        _ = Send<AutomationResetParams, ExternalDoneResult>(remote.Incarnation, ExternalProtocol.AutomationReset, new AutomationResetParams { Enumerator = remote.Handle, HandlingEvent = _handlingEvent });
    }

    /// <inheritdoc/>
    public void Advise(object source, IAutomationEventSink sink)
    {
        var remote = Live(source);
        if (!_sinks.TryAdd((remote.Incarnation.Number, remote.Handle), sink))
        {
            return;
        }

        _ = Send<AutomationAdviseParams, ExternalDoneResult>(remote.Incarnation, ExternalProtocol.AutomationAdvise, new AutomationAdviseParams { Source = remote.Handle, HandlingEvent = _handlingEvent });
    }

    /// <inheritdoc/>
    public void Unadvise(object source)
    {
        if (source is not RemoteObject remote || !_sinks.TryRemove((remote.Incarnation.Number, remote.Handle), out _) || remote.Incarnation.IsLost)
        {
            return;
        }

        var request = new AutomationUnadviseParams { Source = remote.Handle, HandlingEvent = _handlingEvent };
        if (RunCalls.LetsGoWithoutWaiting)
        {
            remote.Incarnation.Post(ExternalProtocol.AutomationUnadvise, request);
            return;
        }

        _ = Send<AutomationUnadviseParams, ExternalDoneResult>(remote.Incarnation, ExternalProtocol.AutomationUnadvise, request);
    }

    // an object whose external host stopped is gone already: there is nothing left to let go of.
    /// <inheritdoc/>
    public void Release(object handle)
    {
        if (handle is not RemoteObject remote)
        {
            return;
        }

        var key = (remote.Incarnation.Number, remote.Handle);
        _ = _objects.TryRemove(key, out _);
        _ = _sinks.TryRemove(key, out _);
        if (remote.Incarnation.IsLost)
        {
            return;
        }

        // a stopped run waits for nothing, and another session's call may be in the way: its objects are let go of in their turn.
        var request = new AutomationReleaseParams { Handle = remote.Handle, HandlingEvent = _handlingEvent };
        if (RunCalls.LetsGoWithoutWaiting)
        {
            remote.Incarnation.Post(ExternalProtocol.AutomationRelease, request);
            return;
        }

        try
        {
            _ = Send<AutomationReleaseParams, ExternalDoneResult>(remote.Incarnation, ExternalProtocol.AutomationRelease, request);
        }
        catch (AutomationException)
        {
            // an object that cannot be let go of is let go of by the process that holds it, when it stops.
        }
    }

    // an object of the session's that crossed to the external host changed, and its servers draw it again: one that is not running holds none, and is not
    // started for it.
    /// <inheritdoc/>
    public void SessionObjectChanged(SessionObjectReference changed)
    {
        if (!_sessionHosts.ContainsKey(changed.SessionObject) || _host.Running is not { } incarnation)
        {
            return;
        }

        try
        {
            _ = Send<SessionChangedParams, ExternalDoneResult>(incarnation, ExternalProtocol.SessionChanged,
                new SessionChangedParams { SessionObject = changed.SessionObject, Font = changed.Font, HandlingEvent = _handlingEvent });
        }
        catch (AutomationException)
        {
            // what the program changed is changed: a process that cannot be told draws what it drew, as one that stopped draws nothing.
        }
    }

    // an event the external host's servers raised: its handlers run on this thread, and the calls they make say they are made for it.
    private AutomationEventResult OnEvent(Incarnation incarnation, AutomationEventParams raised)
    {
        if (!_sinks.TryGetValue((incarnation.Number, raised.Source), out var sink))
        {
            return new AutomationEventResult { Arguments = raised.Arguments };
        }

        var outer = HandlingEvent;
        HandlingEvent = (raised.Event, raised.IsSynchronous);
        try
        {
            var arguments = raised.Arguments.Select(argument => ExternalValues.FromWire(argument, handle => ObjectOf(incarnation, handle))).ToArray();
            var passed = (object?[])arguments.Clone();
            sink.OnEvent(new AutomationEvent(raised.Name, arguments, raised.IsSynchronous, Thread.Sleep) { DispatchId = raised.DispatchId });
            RememberLeft(passed, arguments);
            return new AutomationEventResult { Arguments = [.. arguments.Select(argument => ExternalValues.ToWire(argument, value => HandleIn(incarnation, value)))] };
        }
        catch (AutomationException failure)
        {
            return new AutomationEventResult { Arguments = raised.Arguments, Failure = ExternalFailure.Of(failure) };
        }
        finally
        {
            HandlingEvent = outer;
        }
    }

    // the number of the last dialog shown, which a close names it by.
    private static long _lastDialog;

    // whether the external host shows the program's dialogs beside its forms; one that cannot be started shows none.
    internal bool HasDialogs => _host.TryConnect(out var incarnation) && incarnation!.HasDialogs;

    // a MsgBox and an InputBox, shown by the external host and answered once closed, as a modal form is: an event raised meanwhile is handled here as any is.
    internal VBMsgBoxResult ShowMessage(Interaction.MessageBoxRequest request, CancellationToken token)
        => (VBMsgBoxResult)Dialog(token, (incarnation, number) => Send<FormMessageBoxParams, FormMessageBoxResult>(
            incarnation, ExternalProtocol.FormMessageBox, FormMessageBoxParams.Of(request, number, _handlingEvent))).Result;

    internal string? Prompt(Interaction.InputBoxRequest request, CancellationToken token)
        => Dialog(token, (incarnation, number) => Send<FormInputBoxParams, FormInputBoxResult>(
            incarnation, ExternalProtocol.FormInputBox, FormInputBoxParams.Of(request, number, _handlingEvent))).Value;

    // a dialog shown until it is answered, or until the token is cancelled: the external host is then told to close it, and the run stops waiting.
    private TResult Dialog<TResult>(CancellationToken token, Func<Incarnation, long, TResult> show)
    {
        token.ThrowIfCancellationRequested();
        var incarnation = Connect();
        TellBeforeAWindow(incarnation);
        var number = Interlocked.Increment(ref _lastDialog);
        TResult answered;
        using (token.Register(() => CloseDialog(incarnation, number)))
        {
            answered = show(incarnation, number);
        }

        token.ThrowIfCancellationRequested();
        return answered;
    }

    private static void CloseDialog(Incarnation incarnation, long number)
    {
        try
        {
            _ = Send<FormCloseDialogParams, ExternalDoneResult>(incarnation, ExternalProtocol.FormCloseDialog, new FormCloseDialogParams { Dialog = number });
        }
        catch (AutomationException)
        {
            // an external host that stopped closed its dialogs with it.
        }
    }

    private Incarnation Connect()
    {
        try
        {
            return _host.Connect();
        }
        catch (ExternalHostUnavailableException unavailable)
        {
            throw new AutomationException(ServerCannotStart, unavailable.Message);
        }
    }

    private RemoteObject ObjectOf(Incarnation incarnation, long handle)
        => _objects.GetOrAdd((incarnation.Number, handle), key => new RemoteObject(incarnation, key.Handle));

    // what crosses for an object: its handle, in the incarnation the call is made to - an object of another is not there to be given.
    private static long HandleIn(Incarnation incarnation, object value)
        => value is RemoteObject remote && remote.Incarnation == incarnation
            ? remote.Handle
            : throw new AutomationException(ServerUnavailable, ExternalMessages.ObjectHostStopped);

    private static RemoteObject Live(object value)
        => value is RemoteObject { Incarnation.IsLost: false } remote
            ? remote
            : throw new AutomationException(ServerUnavailable, ExternalMessages.ObjectHostStopped);

    private static TResult Send<TParams, TResult>(Incarnation incarnation, string method, TParams request) where TResult : ExternalResult
    {
        TResult result;
        try
        {
            result = incarnation.Send<TParams, TResult>(method, request);
        }
        catch (ExternalHostStoppedException lost)
        {
            throw new AutomationException(CallFailed, lost.Message);
        }
        catch (Exception exception) when (exception is not AutomationException)
        {
            throw new AutomationException(Unspecified, string.Format(CultureInfo.CurrentCulture, ExternalMessages.HostFailed, exception.Message));
        }

        return result.Failure is { } failure ? throw failure.ToException() : result;
    }
}

/// <summary>
/// An object that the external host holds: its handle, in the incarnation that holds it.
/// </summary>
/// <param name="incarnation">The process that holds it.</param>
/// <param name="handle">The handle that process gave it.</param>
internal sealed class RemoteObject(Incarnation incarnation, long handle)
{
    /// <summary>
    /// The process that holds it.
    /// </summary>
    public Incarnation Incarnation { get; } = incarnation;

    /// <summary>
    /// The handle that process gave it.
    /// </summary>
    public long Handle { get; } = handle;
}
