using RDCore.External.Automation;
using RDCore.External.Client;
using RDCore.External.Protocol;
using RDCore.SDK.Platform.Channels;
using RDCore.SDK.Runtime.Abstract.StdLib;
using System.Collections.Concurrent;
using System.Globalization;

namespace RDCore.External.Hosting;

/// <summary>
/// Answers the requests of an environment host about the objects of the automation servers, with the servers of the platform the external host runs on.
/// </summary>
/// <remarks>
/// <para>
/// Every request is a call the program is waiting for, and is made as it arrives, on the thread it arrives on: the platform's server takes it to the thread it has to be
/// made from. A call made by a handler of an event, or by code evaluated where the handler of a synchronous one is stopped, is the exception
/// (<see cref="AutomationRequest.HandlingEvent"/>): the thread the server raised the event on is waiting for the handlers, and is the one that makes it.
/// </para>
/// <para>
/// An event goes to the environment host, which says when it is handled, and the thread that raised it waits for the answer - doing meanwhile the calls the handlers make,
/// and for an asynchronous event, the work the server asks of it.
/// </para>
/// </remarks>
/// <param name="platform">The automation servers of the platform.</param>
/// <param name="forms">
/// The form host of the platform, whose forms are objects of <paramref name="platform"/> like any other: they share its handles, and a member of a form is an
/// <see cref="ExternalProtocol.AutomationInvoke"/> of one. A platform that hosts no forms is told so when one is asked for.
/// </param>
/// <param name="dialogs">
/// The dialogs shown beside the forms (<see cref="ExternalProtocol.FormMessageBox"/>, <see cref="ExternalProtocol.FormInputBox"/>);
/// <see langword="null"/> when the external host shows none, which <see cref="Status"/> says.
/// </param>
public sealed class ExternalAutomationService(IAutomationServer platform, Forms.IFormHost? forms = null, Interaction.IUserInteraction? dialogs = null)
{
    private readonly Forms.IFormHost _forms = forms ?? Forms.UnavailableFormHost.Instance;

    // the dialogs open, by the number the environment host gave each: what closes one when the program that waits for it is stopped.
    private readonly ConcurrentDictionary<long, CancellationTokenSource> _dialogs = new();

    private readonly ExternalHandles _handles = new();
    private readonly ConcurrentDictionary<long, EventWait> _events = new();
    private long _lastEvent;

    /// <summary>
    /// Sends an event to the environment host, and completes once it is handled; set once the connection to it is up.
    /// </summary>
    public Func<AutomationEventParams, Task<AutomationEventResult>>? RaiseOnClient { get; set; }

    /// <summary>
    /// Answers the calls of the environment host that come over <paramref name="channel"/>, and raises the events of the servers' objects over it.
    /// </summary>
    /// <param name="channel">The channel of calls to the environment host; it is started by its owner.</param>
    public void ServeOn(CallChannel channel)
    {
        channel.Handle<AutomationStatusParams, AutomationStatusResult>(ExternalProtocol.AutomationStatus, Status);
        channel.Handle<AutomationCreateParams, AutomationObjectResult>(ExternalProtocol.AutomationCreate, Create);
        channel.Handle<AutomationObtainParams, AutomationObjectResult>(ExternalProtocol.AutomationObtain, Obtain);
        channel.Handle<AutomationRegisteredNamesParams, AutomationRegisteredNamesResult>(ExternalProtocol.AutomationRegisteredNames, RegisteredNames);
        channel.Handle<AutomationInvokeParams, AutomationInvokeResult>(ExternalProtocol.AutomationInvoke, Invoke);
        channel.Handle<AutomationClassNameParams, AutomationClassNameResult>(ExternalProtocol.AutomationClassName, ClassName);
        channel.Handle<AutomationIsInstanceOfParams, AutomationIsInstanceOfResult>(ExternalProtocol.AutomationIsInstanceOf, IsInstanceOf);
        channel.Handle<AutomationPictureParams, AutomationPictureResult>(ExternalProtocol.AutomationPicture, Picture);
        channel.Handle<AutomationMoveNextParams, AutomationMoveNextResult>(ExternalProtocol.AutomationMoveNext, MoveNext);
        channel.Handle<AutomationResetParams, ExternalDoneResult>(ExternalProtocol.AutomationReset, Reset);
        channel.Handle<AutomationAdviseParams, ExternalDoneResult>(ExternalProtocol.AutomationAdvise, Advise);
        channel.Handle<AutomationUnadviseParams, ExternalDoneResult>(ExternalProtocol.AutomationUnadvise, Unadvise);
        channel.Handle<AutomationReleaseParams, ExternalDoneResult>(ExternalProtocol.AutomationRelease, Release);
        channel.Handle<SessionChangedParams, ExternalDoneResult>(ExternalProtocol.SessionChanged, SessionChanged);
        channel.Handle<FormCreateParams, AutomationObjectResult>(ExternalProtocol.FormCreate, CreateForm);
        channel.Handle<FormShowParams, ExternalDoneResult>(ExternalProtocol.FormShow, ShowForm);
        channel.Handle<FormParams, ExternalDoneResult>(ExternalProtocol.FormHide, HideForm);
        channel.Handle<FormParams, FormIsShownResult>(ExternalProtocol.FormIsShown, IsFormShown);
        channel.Handle<FormCaptionParams, FormCaptionResult>(ExternalProtocol.FormCaption, FormCaption);
        channel.Handle<FormBoundsParams, FormBoundsResult>(ExternalProtocol.FormBounds, FormBounds);
        channel.Handle<FormStartUpPositionParams, ExternalDoneResult>(ExternalProtocol.FormStartUpPosition, SetStartUpPosition);
        channel.Handle<FormParams, ExternalDoneResult>(ExternalProtocol.FormLeave, LeaveForm);
        channel.Handle<FormHoldParams, ExternalDoneResult>(ExternalProtocol.FormHold, HoldForms);
        channel.Handle<FormDoEventsParams, ExternalDoneResult>(ExternalProtocol.FormDoEvents, DoEvents);
        channel.Handle<FormMessageBoxParams, FormMessageBoxResult>(ExternalProtocol.FormMessageBox, MessageBox);
        channel.Handle<FormInputBoxParams, FormInputBoxResult>(ExternalProtocol.FormInputBox, InputBox);
        channel.Handle<FormCloseDialogParams, ExternalDoneResult>(ExternalProtocol.FormCloseDialog, CloseDialog);
        channel.Handle<FormKeepSystemThemeParams, ExternalDoneResult>(ExternalProtocol.FormKeepSystemTheme, KeepSystemTheme);
        channel.Handle<FormApplicationNameParams, ExternalDoneResult>(ExternalProtocol.FormApplicationName, ApplicationName);
        channel.Handle<FormRegionalSettingsParams, ExternalDoneResult>(ExternalProtocol.FormRegionalSettings, RegionalSettings);
        channel.Handle<FormUnattendedParams, FormScreenResult>(ExternalProtocol.FormScreen, ScreenSize);
        channel.Handle<FormUnattendedParams, FormClipboardHasTextResult>(ExternalProtocol.FormClipboardHasText, ClipboardHasText);
        channel.Handle<FormUnattendedParams, FormClipboardTextResult>(ExternalProtocol.FormClipboardText, ClipboardText);
        channel.Handle<FormSetClipboardTextParams, ExternalDoneResult>(ExternalProtocol.FormSetClipboardText, SetClipboardText);
        RaiseOnClient = raised => channel.CallAsync<AutomationEventParams, AutomationEventResult>(ExternalProtocol.AutomationEvent, raised);
        InvokeOnClient = call => channel.CallAsync<SessionInvokeParams, SessionInvokeResult>(ExternalProtocol.SessionInvoke, call);
        ReleaseOnClient = released => channel.CallAsync<SessionReleaseParams, ExternalDoneResult>(ExternalProtocol.SessionRelease, released);
    }

    /// <summary>
    /// Calls an object of the environment host's session, as a server called its stand-in, and completes once it is answered; set once the connection is up.
    /// </summary>
    public Func<SessionInvokeParams, Task<SessionInvokeResult>>? InvokeOnClient { get; set; }

    /// <summary>
    /// Tells the environment host that a stand-in of an object of its session was let go of; set once the connection is up.
    /// </summary>
    public Func<SessionReleaseParams, Task<ExternalDoneResult>>? ReleaseOnClient { get; set; }

    // an object of the environment host's session, as this end gives it to a server: the server's side makes the stand-in, whose calls go back over the channel.
    private SessionObjectReference SessionObjectOf(string sessionObject)
        => new(sessionObject, _sessionObjects ??= new ForwardingSessionObjectHost(this));

    private ISessionObjectHost? _sessionObjects;

    // what answers for the objects of the environment host's session, on this end: the calls go back over the channel, as an event does - and the calls the session
    // makes meanwhile are made on the thread that waits.
    private sealed class ForwardingSessionObjectHost(ExternalAutomationService service) : ISessionObjectHost
    {
        public object? Invoke(SessionObjectCall call) => service.CallSession(call);

        public void Release(string sessionObject, int crossings)
        {
            if (service.ReleaseOnClient is { } release)
            {
                _ = release(new SessionReleaseParams { SessionObject = sessionObject, Crossings = crossings });
            }
        }
    }

    // the answer to what was sent, once Serve has returned: null when the reply failed. Serve returns once the reply is complete, so it is read here, and never
    // waited for.
    private static T? Answer<T>(Task<T> reply) where T : class
    {
#pragma warning disable VSTHRD002 // the reply is complete: Result reads it, and does not wait.
        return reply.IsCompletedSuccessfully ? reply.Result : null;
#pragma warning restore VSTHRD002
    }

    // sends a call to the environment host, and waits for the answer on the thread the server called the stand-in on.
    private object? CallSession(SessionObjectCall call)
    {
        if (InvokeOnClient is not { } send)
        {
            throw new AutomationException(unchecked((int)0x80004005), "The environment host is not connected.");
        }

        var number = Interlocked.Increment(ref _lastEvent);
        var waiting = new EventWait();
        _events[number] = waiting;
        try
        {
            var reply = send(new SessionInvokeParams
            {
                Event = number,
                SessionObject = call.SessionObject,
                Name = call.Name,
                DispatchId = call.DispatchId,
                Invocation = call.Invocation,
                Arguments = [.. call.Arguments.Select(argument => ExternalValues.ToWire(argument, _handles.HandleOf))],
                IsSynchronous = call.IsSynchronous,
            });

            waiting.Serve(reply, call.IsSynchronous ? null : call.Serve);
            if (Answer(reply) is not { } result)
            {
                throw new AutomationException(unchecked((int)0x80004005), "The environment host did not answer the call.");
            }

            if (result.Failure is { } failure)
            {
                throw failure.ToException();
            }

            var answered = result.Arguments;
            for (var index = 0; index < answered.Length && index < call.Arguments.Length; index++)
            {
                call.Arguments[index] = ExternalValues.FromWire(answered[index], _handles.ObjectOf, SessionObjectOf);
            }

            return ExternalValues.FromWire(result.Returned, _handles.ObjectOf, SessionObjectOf);
        }
        finally
        {
            _ = _events.TryRemove(number, out _);
        }
    }

    /// <summary>Answers <see cref="ExternalProtocol.AutomationStatus"/>.</summary>
    public AutomationStatusResult Status(AutomationStatusParams request) => new()
    {
        IsAvailable = platform.IsAvailable,
        IsFormHostAvailable = _forms.IsAvailable,
        HostsVisualBasic6Forms = _forms.HostsVisualBasic6Forms,
        HasDialogs = dialogs is not null,
    };

    /// <summary>
    /// Answers <see cref="ExternalProtocol.FormMessageBox"/>, once the dialog is closed: by one of its buttons, or by
    /// <see cref="ExternalProtocol.FormCloseDialog"/>, which answers what its close button does.
    /// </summary>
    /// <param name="request">The message box.</param>
    public FormMessageBoxResult MessageBox(FormMessageBoxParams request) => Answer(request.HandlingEvent, () =>
    {
        var shown = request.ToRequest();
        var answer = Dialog(request.Dialog, token => Dialogs.ShowMessage(shown, token),
            () => VBMsgBoxButtons.EscapeResultOf(shown.Style) ?? VBMsgBoxButtons.ChoicesOf(shown.Style)[VBMsgBoxButtons.DefaultChoiceOf(shown.Style)]);
        return new FormMessageBoxResult { Result = (int)answer };
    }, Failed<FormMessageBoxResult>);

    /// <summary>
    /// Answers <see cref="ExternalProtocol.FormInputBox"/>, once the dialog is closed: confirmed, cancelled, or closed by
    /// <see cref="ExternalProtocol.FormCloseDialog"/>, which cancels it.
    /// </summary>
    /// <param name="request">The input box.</param>
    public FormInputBoxResult InputBox(FormInputBoxParams request) => Answer(request.HandlingEvent, () =>
    {
        var shown = request.ToRequest();
        return new FormInputBoxResult { Value = Dialog(request.Dialog, token => Dialogs.Prompt(shown, token), () => null) };
    }, Failed<FormInputBoxResult>);

    /// <summary>
    /// Answers <see cref="ExternalProtocol.FormCloseDialog"/>: the dialog is closed, if it is still open.
    /// </summary>
    /// <param name="request">The dialog.</param>
    public ExternalDoneResult CloseDialog(FormCloseDialogParams request)
    {
        // a close can overtake the request that shows the dialog, which is then closed as soon as it opens; one that comes as the dialog closes finds it gone.
        try
        {
            _dialogs.GetOrAdd(request.Dialog, _ => new CancellationTokenSource()).Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        return new ExternalDoneResult();
    }

    private Interaction.IUserInteraction Dialogs
        => dialogs ?? throw new AutomationException(ExternalProtocol.NoDialogs, "The external host shows no dialogs.");

    // shows a dialog, numbered as the environment host numbered it until it is closed; one closed because its program stopped answers what closed answers.
    private T Dialog<T>(long number, Func<CancellationToken, T> show, Func<T> closed)
    {
        var open = _dialogs.GetOrAdd(number, _ => new CancellationTokenSource());
        try
        {
            return open.IsCancellationRequested ? closed() : show(open.Token);
        }
        catch (OperationCanceledException) when (open.IsCancellationRequested)
        {
            return closed();
        }
        finally
        {
            _ = _dialogs.TryRemove(number, out _);
            open.Dispose();
        }
    }

    /// <summary>Answers <see cref="ExternalProtocol.FormCreate"/>.</summary>
    public AutomationObjectResult CreateForm(FormCreateParams request)
        => Answer(request.HandlingEvent, () => new AutomationObjectResult { Handle = _handles.HandleOf(_forms.Create(request.ToDefinition())) }, Failed<AutomationObjectResult>);

    /// <summary>Answers <see cref="ExternalProtocol.FormShow"/>: a modal form is answered once it is hidden.</summary>
    public ExternalDoneResult ShowForm(FormShowParams request) => Answer(request.HandlingEvent, () =>
    {
        _forms.Show(_handles.ObjectOf(request.Target), request.Modal, request.Owner is { } owner ? _handles.ObjectOf(owner) : null);
        return new ExternalDoneResult();
    }, Failed<ExternalDoneResult>);

    /// <summary>Answers <see cref="ExternalProtocol.FormHide"/>.</summary>
    public ExternalDoneResult HideForm(FormParams request) => Answer(request.HandlingEvent, () =>
    {
        _forms.Hide(_handles.ObjectOf(request.Target));
        return new ExternalDoneResult();
    }, Failed<ExternalDoneResult>);

    /// <summary>Answers <see cref="ExternalProtocol.FormLeave"/>.</summary>
    public ExternalDoneResult LeaveForm(FormParams request) => Answer(request.HandlingEvent, () =>
    {
        _forms.Leave(_handles.ObjectOf(request.Target));
        return new ExternalDoneResult();
    }, Failed<ExternalDoneResult>);

    /// <summary>Answers <see cref="ExternalProtocol.FormHold"/>.</summary>
    public ExternalDoneResult HoldForms(FormHoldParams request) => Answer(request.HandlingEvent, () =>
    {
        _forms.Hold(request.Running);
        return new ExternalDoneResult();
    }, Failed<ExternalDoneResult>);

    /// <summary>Answers <see cref="ExternalProtocol.FormDoEvents"/>.</summary>
    public ExternalDoneResult DoEvents(FormDoEventsParams request) => Answer(request.HandlingEvent, () =>
    {
        _forms.DoEvents();
        return new ExternalDoneResult();
    }, Failed<ExternalDoneResult>);

    /// <summary>
    /// Answers <see cref="ExternalProtocol.FormKeepSystemTheme"/>.
    /// </summary>
    /// <param name="request">The request, which says whether the forms' windows follow the application's theme.</param>
    public ExternalDoneResult KeepSystemTheme(FormKeepSystemThemeParams request) => Answer(request.HandlingEvent, () =>
    {
        _forms.KeepSystemTheme = request.KeepSystemTheme;
        return new ExternalDoneResult();
    }, Failed<ExternalDoneResult>);

    /// <summary>
    /// Answers <see cref="ExternalProtocol.FormApplicationName"/>.
    /// </summary>
    /// <param name="request">The request, which names the program whose forms the windows show.</param>
    public ExternalDoneResult ApplicationName(FormApplicationNameParams request) => Answer(request.HandlingEvent, () =>
    {
        _forms.ApplicationName = request.Name;
        return new ExternalDoneResult();
    }, Failed<ExternalDoneResult>);

    /// <summary>
    /// Answers <see cref="ExternalProtocol.FormRegionalSettings"/>.
    /// </summary>
    /// <param name="request">The request, which has the regional settings of the program whose forms the windows show.</param>
    public ExternalDoneResult RegionalSettings(FormRegionalSettingsParams request) => Answer(request.HandlingEvent, () =>
    {
        _forms.RegionalSettings = request.Regional;
        return new ExternalDoneResult();
    }, Failed<ExternalDoneResult>);

    /// <summary>Answers <see cref="ExternalProtocol.FormIsShown"/>.</summary>
    public FormIsShownResult IsFormShown(FormParams request)
        => Answer(request.HandlingEvent, () => new FormIsShownResult { IsShown = _forms.IsShown(_handles.ObjectOf(request.Target)) }, Failed<FormIsShownResult>);

    /// <summary>
    /// Answers <see cref="ExternalProtocol.FormScreen"/>.
    /// </summary>
    /// <param name="request">The request, which says whether the program runs unattended.</param>
    public FormScreenResult ScreenSize(FormUnattendedParams request) => Answer(request.HandlingEvent, () =>
    {
        var size = _forms.GetScreenSize(request.Unattended);
        return new FormScreenResult { Width = size.Width, Height = size.Height };
    }, Failed<FormScreenResult>);

    /// <summary>
    /// Answers <see cref="ExternalProtocol.FormClipboardHasText"/>.
    /// </summary>
    /// <param name="request">The request, which says whether the program runs unattended.</param>
    public FormClipboardHasTextResult ClipboardHasText(FormUnattendedParams request) => Answer(request.HandlingEvent,
        () => new FormClipboardHasTextResult { HasText = _forms.ClipboardHasText(request.Unattended) }, Failed<FormClipboardHasTextResult>);

    /// <summary>
    /// Answers <see cref="ExternalProtocol.FormClipboardText"/>.
    /// </summary>
    /// <param name="request">The request, which says whether the program runs unattended.</param>
    public FormClipboardTextResult ClipboardText(FormUnattendedParams request) => Answer(request.HandlingEvent,
        () => new FormClipboardTextResult { Text = _forms.GetClipboardText(request.Unattended) }, Failed<FormClipboardTextResult>);

    /// <summary>
    /// Answers <see cref="ExternalProtocol.FormSetClipboardText"/>.
    /// </summary>
    /// <param name="request">The request, which has the text, or none to empty the clipboard.</param>
    public ExternalDoneResult SetClipboardText(FormSetClipboardTextParams request) => Answer(request.HandlingEvent, () =>
    {
        _forms.SetClipboardText(request.Text, request.Unattended);
        return new ExternalDoneResult();
    }, Failed<ExternalDoneResult>);

    /// <summary>Answers <see cref="ExternalProtocol.FormCaption"/>.</summary>
    public FormCaptionResult FormCaption(FormCaptionParams request) => Answer(request.HandlingEvent, () =>
    {
        var form = _handles.ObjectOf(request.Target);
        if (request.Caption is { } caption)
        {
            _forms.SetCaption(form, caption);
        }

        return new FormCaptionResult { Caption = _forms.GetCaption(form) };
    }, Failed<FormCaptionResult>);

    /// <summary>
    /// Answers <see cref="ExternalProtocol.FormBounds"/>.
    /// </summary>
    public FormBoundsResult FormBounds(FormBoundsParams request) => Answer(request.HandlingEvent, () =>
    {
        var form = _handles.ObjectOf(request.Target);
        if (request.Bounds is { } bounds)
        {
            _forms.SetBounds(form, bounds);
        }

        return new FormBoundsResult { Bounds = _forms.GetBounds(form) };
    }, Failed<FormBoundsResult>);

    /// <summary>
    /// Answers <see cref="ExternalProtocol.FormStartUpPosition"/>.
    /// </summary>
    public ExternalDoneResult SetStartUpPosition(FormStartUpPositionParams request) => Answer(request.HandlingEvent, () =>
    {
        _forms.SetStartUpPosition(_handles.ObjectOf(request.Target), request.Position);
        return new ExternalDoneResult();
    }, Failed<ExternalDoneResult>);

    /// <summary>Answers <see cref="ExternalProtocol.AutomationCreate"/>.</summary>
    public AutomationObjectResult Create(AutomationCreateParams request)
        => Answer(request.HandlingEvent, () => new AutomationObjectResult { Handle = _handles.HandleOf(platform.CreateObject(request.ProgId)) }, Failed<AutomationObjectResult>);

    /// <summary>Answers <see cref="ExternalProtocol.AutomationObtain"/>.</summary>
    public AutomationObjectResult Obtain(AutomationObtainParams request)
        => Answer(request.HandlingEvent, () => new AutomationObjectResult
        {
            Handle = _handles.HandleOf(platform.GetObject(new SDK.Runtime.Abstract.Execution.ExternalObjectRequest(request.Source, request.ProgId, request.PathName, request.ServerName))),
        }, Failed<AutomationObjectResult>);

    /// <summary>
    /// Answers <see cref="ExternalProtocol.AutomationRegisteredNames"/>.
    /// </summary>
    public AutomationRegisteredNamesResult RegisteredNames(AutomationRegisteredNamesParams request)
        => Answer(request.HandlingEvent, () => new AutomationRegisteredNamesResult { Names = platform.RegisteredNamesOf(request.Name)?.ToArray() },
            Failed<AutomationRegisteredNamesResult>);

    /// <summary>Answers <see cref="ExternalProtocol.AutomationInvoke"/>.</summary>
    public AutomationInvokeResult Invoke(AutomationInvokeParams request) => Answer(request.HandlingEvent, () =>
    {
        var target = _handles.ObjectOf(request.Target);
        var arguments = request.Arguments.Select(argument => ExternalValues.FromWire(argument, _handles.ObjectOf, SessionObjectOf)).ToArray();
        var returned = platform.Invoke(target, request.Member, request.Invocation, arguments, request.ByReference, request.ArgumentNames, CultureInfo.GetCultureInfo(request.Culture));

        // what the server wrote to an argument passed by reference is all the caller reads of the arguments.
        return new AutomationInvokeResult
        {
            Returned = ExternalValues.ToWire(returned, _handles.HandleOf),
            Arguments = [.. arguments.Select((argument, index) => index < request.ByReference.Length && request.ByReference[index]
                ? ExternalValues.ToWire(argument, _handles.HandleOf)
                : new ExternalValue())],
        };
    }, Failed<AutomationInvokeResult>);

    /// <summary>Answers <see cref="ExternalProtocol.AutomationClassName"/>.</summary>
    public AutomationClassNameResult ClassName(AutomationClassNameParams request)
        => Answer(request.HandlingEvent, () =>
            {
                var target = _handles.ObjectOf(request.Target);
                return new AutomationClassNameResult { Name = platform.ClassNameOf(target), IsFormHostObject = platform.IsFormHostObject(target) };
            }, Failed<AutomationClassNameResult>);

    /// <summary>Answers <see cref="ExternalProtocol.AutomationIsInstanceOf"/>.</summary>
    public AutomationIsInstanceOfResult IsInstanceOf(AutomationIsInstanceOfParams request)
        => Answer(request.HandlingEvent, () => new AutomationIsInstanceOfResult
        {
            IsInstance = platform.IsInstanceOf(_handles.ObjectOf(request.Target), request.Library, request.ClassName),
        }, Failed<AutomationIsInstanceOfResult>);

    /// <summary>
    /// Answers <see cref="ExternalProtocol.AutomationPicture"/>.
    /// </summary>
    public AutomationPictureResult Picture(AutomationPictureParams request)
        => Answer(request.HandlingEvent, () => new AutomationPictureResult { Picture = platform.PictureOf(_handles.ObjectOf(request.Target)) },
            Failed<AutomationPictureResult>);

    /// <summary>Answers <see cref="ExternalProtocol.AutomationMoveNext"/>.</summary>
    public AutomationMoveNextResult MoveNext(AutomationMoveNextParams request) => Answer(request.HandlingEvent, () =>
    {
        var moved = platform.MoveNext(_handles.ObjectOf(request.Enumerator), out var current);
        return new AutomationMoveNextResult { Moved = moved, Current = ExternalValues.ToWire(current, _handles.HandleOf) };
    }, Failed<AutomationMoveNextResult>);

    /// <summary>Answers <see cref="ExternalProtocol.AutomationReset"/>.</summary>
    public ExternalDoneResult Reset(AutomationResetParams request) => Answer(request.HandlingEvent, () =>
    {
        platform.Reset(_handles.ObjectOf(request.Enumerator));
        return new ExternalDoneResult();
    }, Failed<ExternalDoneResult>);

    /// <summary>Answers <see cref="ExternalProtocol.AutomationAdvise"/>.</summary>
    public ExternalDoneResult Advise(AutomationAdviseParams request) => Answer(request.HandlingEvent, () =>
    {
        platform.Advise(_handles.ObjectOf(request.Source), new ForwardingSink(this, request.Source));
        return new ExternalDoneResult();
    }, Failed<ExternalDoneResult>);

    /// <summary>Answers <see cref="ExternalProtocol.AutomationUnadvise"/>.</summary>
    public ExternalDoneResult Unadvise(AutomationUnadviseParams request) => Answer(request.HandlingEvent, () =>
    {
        platform.Unadvise(_handles.ObjectOf(request.Source));
        return new ExternalDoneResult();
    }, Failed<ExternalDoneResult>);

    /// <summary>Answers <see cref="ExternalProtocol.AutomationRelease"/>.</summary>
    public ExternalDoneResult Release(AutomationReleaseParams request) => Answer(request.HandlingEvent, () =>
    {
        if (_handles.TryRemove(request.Handle, out var released))
        {
            platform.Release(released!);
        }

        return new ExternalDoneResult();
    }, Failed<ExternalDoneResult>);

    /// <summary>
    /// Lets go of every object held for the environment host, once it is gone: a server that ends when nobody holds an object of it, as Excel does after
    /// <c>Quit</c>, would otherwise go on after this process.
    /// </summary>
    /// <param name="timeout">How long to wait for the servers: one that does not answer is left with its objects.</param>
    public void ReleaseAll(TimeSpan timeout)
    {
        var releasing = new Thread(() =>
        {
            foreach (var held in _handles.RemoveAll())
            {
                try
                {
                    platform.Release(held);
                }
                catch (Exception)
                {
                    // a server that is gone has nothing left to let go of, and the others' objects are still to let go of.
                }
            }
        }) { IsBackground = true, Name = "RDCore automation release" };
        releasing.Start();
        _ = releasing.Join(timeout);
    }

    /// <summary>
    /// Answers <see cref="ExternalProtocol.SessionChanged"/>.
    /// </summary>
    /// <param name="request">The object of the session, with what it holds now.</param>
    public ExternalDoneResult SessionChanged(SessionChangedParams request) => Answer(request.HandlingEvent, () =>
    {
        platform.SessionObjectChanged(SessionObjectOf(request.SessionObject) with { Font = request.Font });
        return new ExternalDoneResult();
    }, Failed<ExternalDoneResult>);

    private static TResult Failed<TResult>(AutomationException failure) where TResult : ExternalResult, new() => new() { Failure = ExternalFailure.Of(failure) };

    // makes the call where it has to be made - on the thread waiting for the event whose handler makes it, if one does - and answers what the server reported.
    private TResult Answer<TResult>(long handlingEvent, Func<TResult> call, Func<AutomationException, TResult> failed)
    {
        try
        {
            return handlingEvent != 0 && _events.TryGetValue(handlingEvent, out var waiting) ? waiting.Run(call) : call();
        }
        catch (AutomationException failure)
        {
            return failed(failure);
        }
    }

    // sends an event to the environment host, and waits for the handlers on the thread that raised it.
    private void Raise(long source, AutomationEvent raised)
    {
        if (RaiseOnClient is not { } send)
        {
            return;
        }

        // the objects the event passes, by handle, until its answer is read: the session lets go of the ones no handler kept before it answers.
        var passed = new Dictionary<long, object>();
        long HandleOf(object value)
        {
            var handle = _handles.HandleOf(value);
            passed[handle] = value;
            return handle;
        }

        var number = Interlocked.Increment(ref _lastEvent);
        var waiting = new EventWait();
        _events[number] = waiting;
        try
        {
            var reply = send(new AutomationEventParams
            {
                Event = number,
                Source = source,
                Name = raised.Name,
                Arguments = [.. raised.Arguments.Select(argument => ExternalValues.ToWire(argument, HandleOf))],
                IsSynchronous = raised.IsSynchronous,
                DispatchId = raised.DispatchId,
            });

            waiting.Serve(reply, raised.IsSynchronous ? null : raised.Serve);
            if (Answer(reply) is not { Failure: null } result)
            {
                return;
            }

            // what the handlers left in the arguments is what the server finds in the ones it passed by reference.
            var answered = result.Arguments;
            for (var index = 0; index < answered.Length && index < raised.Arguments.Length; index++)
            {
                raised.Arguments[index] = ExternalValues.FromWire(
                    answered[index], handle => passed.TryGetValue(handle, out var own) ? own : _handles.ObjectOf(handle), SessionObjectOf);
            }
        }
        catch (AutomationException)
        {
            // an argument that cannot cross either way is one the server gets back as it passed it.
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // an environment host that is gone handles nothing: the server gets its arguments back as it passed them.
        }
        finally
        {
            _ = _events.TryRemove(number, out _);
        }
    }

    // the environment host's side of the events of an object, as the platform's server sees it.
    private sealed class ForwardingSink(ExternalAutomationService service, long source) : IAutomationEventSink
    {
        public void OnEvent(AutomationEvent raised) => service.Raise(source, raised);
    }

    // the thread that raised an event, while it waits for the handlers: the calls they make are made on it.
    private sealed class EventWait
    {
        private readonly BlockingCollection<Action> _calls = [];
        private readonly object _gate = new();
        private bool _over;

        // makes the call on the waiting thread, and waits for it; a call that comes once the thread has stopped waiting is made where it comes.
        public T Run<T>(Func<T> call)
        {
            T result = default!;
            Exception? failure = null;
            using var done = new ManualResetEventSlim();
            void Make()
            {
                try
                {
                    result = call();
                }
                catch (Exception exception)
                {
                    failure = exception;
                }
                finally
                {
                    done.Set();
                }
            }

            lock (_gate)
            {
                if (_over)
                {
                    return call();
                }

                _calls.Add(Make);
            }

            done.Wait();
            if (failure is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            }

            return result;
        }

        // makes the calls the handlers make until they are done; an asynchronous event also does the work the server asks of its thread meanwhile.
        public void Serve(Task reply, Action<TimeSpan>? serve)
        {
            // a form's thread that waits for the call the event is raised inside makes what they ask of it.
            var outer = ServedCall.OfEvent;
            ServedCall.OfEvent = ServedCall.Made;
            try
            {
                MakeCalls(reply, serve);
            }
            finally
            {
                ServedCall.OfEvent = outer;
            }
        }

        private void MakeCalls(Task reply, Action<TimeSpan>? serve)
        {
            // the answer wakes the thread as a call would.
            _ = reply.ContinueWith(_ => Wake(), TaskScheduler.Default);
            var patience = serve is null ? Timeout.InfiniteTimeSpan : TimeSpan.FromMilliseconds(5);
            while (!reply.IsCompleted)
            {
                if (_calls.TryTake(out var call, patience))
                {
                    call();
                    continue;
                }

                serve?.Invoke(TimeSpan.FromMilliseconds(5));
            }

            // a call that came in with the answer is made before the thread goes back to the server.
            lock (_gate)
            {
                _over = true;
            }

            while (_calls.TryTake(out var call))
            {
                call();
            }
        }

        private void Wake()
        {
            lock (_gate)
            {
                if (!_over)
                {
                    _calls.Add(() => { });
                }
            }
        }
    }
}
