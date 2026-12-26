namespace RDCore.External.Automation;

/// <summary>
/// How a member of an automation server is reached.
/// </summary>
/// <remarks>
/// The same four ways that <c>IDispatch::Invoke</c> distinguishes, which is also how a library's description kinds its members.
/// </remarks>
public enum AutomationInvocation
{
    /// <summary>A method, or a property that takes arguments, is read: <c>DISPATCH_METHOD</c> together with <c>DISPATCH_PROPERTYGET</c>, which is what VBA itself asks for.</summary>
    Get,

    /// <summary>A method is called; there is no value to read it as.</summary>
    Method,

    /// <summary>A property is assigned a value (<c>Property Let</c>): <c>DISPATCH_PROPERTYPUT</c>.</summary>
    Let,

    /// <summary>A property is assigned an object (<c>Property Set</c>): <c>DISPATCH_PROPERTYPUTREF</c>.</summary>
    Set,
}

/// <summary>
/// A failure of an automation server, as it reports one: a status code and what it has to say about it.
/// </summary>
/// <remarks>
/// The code is the server's own <c>HRESULT</c>. Which VBA error it is - an Excel <c>1004</c> arrives as <c>0x800A03EC</c> - is decided where the error is
/// raised, by the runtime, not by whatever reached the server.
/// </remarks>
public sealed class AutomationException : Exception
{
    /// <summary>
    /// Creates the failure.
    /// </summary>
    /// <param name="hResult">The status code the server reported.</param>
    /// <param name="message">What the server said, if it said anything.</param>
    /// <param name="source">The name of the server that said it, if it named itself.</param>
    public AutomationException(int hResult, string? message = null, string? source = null)
        : base(message)
    {
        HResult = hResult;
        _source = source;
    }

    private string? _source;

    // the name the server gave itself, or null when it named none: not the name of the assembly the failure was thrown from, which is what Exception.Source
    // says for an exception that was given none.
    public override string? Source
    {
        get => _source;
        set => _source = value;
    }
}

/// <summary>
/// Everything that touches the automation servers of a machine: creating an object by its name, calling a member by its name, and letting go.
/// </summary>
/// <remarks>
/// The seam under the runtime's calls to the objects of a library, and the only part of them that is not the same on every platform. Everything above it speaks in
/// neutral values: <see langword="null"/> is an <c>Empty</c> and <see cref="DBNull"/> a <c>Null</c>, <see cref="System.Reflection.Missing"/> an omitted
/// argument, and a server's object is a handle nothing here looks inside. A <c>Currency</c> is a <see cref="System.Runtime.InteropServices.CurrencyWrapper"/>
/// and an <c>Error</c> an <see cref="System.Runtime.InteropServices.ErrorWrapper"/>, so that a server told apart the types the language tells apart.
/// An array a server gives has the element type the server gave it: one of <c>Currency</c> is an array of
/// <see cref="System.Runtime.InteropServices.CurrencyWrapper"/>, one of objects an array of <see cref="System.Runtime.InteropServices.UnknownWrapper"/>, each
/// holding an object or, for <c>Nothing</c>, none, and one of <c>Variant</c>s an array of <see cref="object"/>.
/// <para>
/// The server is also the owner of the objects it made (<see cref="SDK.Runtime.Abstract.Execution.IExternalObjectOwner.Release"/> lets one go): a session outlives
/// the pipelines that run its programs, so what holds its objects has to be there for all of them, and there is one server to a machine.
/// </para>
/// <para>
/// ⚠️ An implementation is called from whichever thread the pipeline runs on and is responsible for running the server on the thread the server needs.
/// </para>
/// </remarks>
public interface IAutomationServer : SDK.Runtime.Abstract.Execution.IExternalObjectOwner
{
    /// <summary>
    /// Whether this machine has automation servers to reach at all.
    /// </summary>
    bool IsAvailable { get; }

    /// <summary>
    /// Gets ready to be called, without waiting: what reaches the servers and has to be started is started now, in the background, so that the first call a program
    /// makes does not wait for it.
    /// </summary>
    /// <remarks>
    /// Asked for by a host that knows a program can make such a call - one whose project references a library, in an environment that lets it use one; a host that knows
    /// none can does not ask, and nothing is started. A server that has nothing to start does nothing.
    /// </remarks>
    void Prepare()
    {
    }

    /// <summary>
    /// Creates an object by the name its class is registered under (<c>Scripting.Dictionary</c>).
    /// </summary>
    /// <param name="progId">The programmatic identifier of the class.</param>
    /// <returns>The handle of the new object.</returns>
    /// <exception cref="AutomationException">The class is not registered here, or the server would not start.</exception>
    object CreateObject(string progId);

    /// <summary>
    /// Gets an object by name, as <c>CreateObject</c> and <c>GetObject</c> do: one created here or on a server machine, one that is running, or the one a file
    /// or a moniker is.
    /// </summary>
    /// <remarks>
    /// A server that only creates objects here creates them, and has none running and no file to open: the class is not registered, as far as the program can
    /// tell (error <c>429</c>).
    /// </remarks>
    /// <param name="request">How the object is obtained.</param>
    /// <returns>The handle of the object.</returns>
    /// <exception cref="AutomationException">There is no such object, the server would not start, or the machine named is not there.</exception>
    object GetObject(SDK.Runtime.Abstract.Execution.ExternalObjectRequest request)
        => request is { Source: SDK.Runtime.Abstract.Execution.ExternalObjectSource.Create, ProgId: { Length: > 0 } progId, ServerName: null or "" }
            ? CreateObject(progId)
            : throw new AutomationException(unchecked((int)0x80040154), $"{request.Describe()}: nothing here can get it.");

    /// <summary>
    /// Gets every name registered on this machine for the class that a name is, so that two names of one class can be told to be: <c>WScript.Shell</c> and
    /// <c>WScript.Shell.1</c>. Where the machine makes another class in that one's place, its names are included. No object is made, and no server is
    /// started.
    /// </summary>
    /// <param name="name">
    /// The programmatic identifier of a class, read as <see cref="CreateObject"/> reads it, or its class identifier in braces.
    /// </param>
    /// <returns>
    /// The programmatic identifiers, none for a class that has none; <see langword="null"/> when no class has <paramref name="name"/>, or when the server
    /// cannot tell.
    /// </returns>
    /// <exception cref="AutomationException">The machine's classes cannot be reached, or the machine does not say which class it makes.</exception>
    IReadOnlyList<string>? RegisteredNamesOf(string name) => null;

    /// <summary>
    /// Calls a member of an object by its name.
    /// </summary>
    /// <param name="target">The handle of the object.</param>
    /// <param name="member">The name of the member.</param>
    /// <param name="invocation">How the member is reached.</param>
    /// <param name="arguments">
    /// The arguments in the member's order, a value being assigned last. An argument that is passed by reference and that the server wrote to holds what it
    /// wrote when this returns.
    /// </param>
    /// <param name="byReference">Whether each argument is passed by reference; the same length as <paramref name="arguments"/>.</param>
    /// <returns>
    /// What the member returned: <see langword="null"/> for a member that returns nothing, or an <c>Empty</c>; an empty
    /// <see cref="System.Runtime.InteropServices.DispatchWrapper"/> for <c>Nothing</c>.
    /// </returns>
    /// <exception cref="AutomationException">The member does not exist, would not accept the arguments, or failed.</exception>
    /// <param name="culture">
    /// The locale the call is made in: how a server reads a number or a date it is given as text, and the language it answers in. The environment's own;
    /// the invariant culture is a locale no server has, and is made the one that every server has.
    /// </param>
    object? Invoke(object target, string member, AutomationInvocation invocation, object?[] arguments, bool[] byReference, System.Globalization.CultureInfo culture);

    /// <summary>
    /// Calls a member of an object by its name, with arguments that are named: <c>x.Find(What:="a")</c> of an object no library declares the class of.
    /// </summary>
    /// <param name="target">The handle of the object.</param>
    /// <param name="member">The name of the member.</param>
    /// <param name="invocation">How the member is reached.</param>
    /// <param name="arguments">
    /// The arguments that are not named, then the named ones in the order of <paramref name="names"/>, then a value being assigned. An argument that is passed
    /// by reference and that the server wrote to holds what it wrote when this returns.
    /// </param>
    /// <param name="byReference">Whether each argument is passed by reference; the same length as <paramref name="arguments"/>.</param>
    /// <param name="names">The names of the arguments that are named; none for a call that names none.</param>
    /// <param name="culture">The locale the call is made in, as for the call without names.</param>
    /// <returns>
    /// What the member returned: <see langword="null"/> for a member that returns nothing, or an <c>Empty</c>; an empty
    /// <see cref="System.Runtime.InteropServices.DispatchWrapper"/> for <c>Nothing</c>.
    /// </returns>
    /// <exception cref="AutomationException">
    /// The member does not exist, would not accept the arguments, or failed. A server that cannot be given names fails with error 446 (<c>0x800A01BE</c>),
    /// as an object that does not support named arguments does.
    /// </exception>
    object? Invoke(
        object target, string member, AutomationInvocation invocation, object?[] arguments, bool[] byReference, IReadOnlyList<string> names,
        System.Globalization.CultureInfo culture)
        => names.Count == 0
            ? Invoke(target, member, invocation, arguments, byReference, culture)
            : throw new AutomationException(unchecked((int)0x800A01BE), $"'{member}' cannot be given named arguments here.");

    /// <summary>
    /// Gets the name a server gives the class of an object, qualified by the library that declares it (<c>Excel._Worksheet</c>), if it gives one.
    /// </summary>
    /// <remarks>
    /// What an object that a member declares to be an <c>Object</c> is an instance of; <see langword="null"/> when the server describes none.
    /// </remarks>
    /// <param name="target">The handle of the object.</param>
    string? ClassNameOf(object target);

    /// <summary>
    /// Gets whether an object is one of a form host's own, which the host made for a form it hosts: the RDForms <c>Controls</c> collection of a Visual
    /// Basic 6.0 form, and its menu arrays, which no library declares the class of.
    /// </summary>
    /// <remarks>
    /// A COM object is never one, whether its server describes its class or not: a form host of Microsoft Forms is a COM server, and its objects are its
    /// library's classes. <see langword="false"/> for a server that hosts no forms.
    /// </remarks>
    /// <param name="target">The handle of the object.</param>
    bool IsFormHostObject(object target) => false;

    /// <summary>
    /// Gets whether an object is an instance of a class of the library its own class is of, as the object says: whether it answers to the class's interface.
    /// </summary>
    /// <remarks>
    /// What <c>TypeOf ... Is</c> asks of an object of a server (<strong>MS-VBAL §5.6.7</strong>), and what only the object knows: a form's control is a
    /// <c>MSForms.Label</c>, and a <c>MSForms.Control</c> too, the extender its form wraps it in. <see langword="null"/> when the server cannot tell - the class
    /// is of another library, or the object describes none.
    /// </remarks>
    /// <param name="target">The handle of the object.</param>
    /// <param name="library">The library that declares the class.</param>
    /// <param name="className">The name of the class, or of the interface.</param>
    bool? IsInstanceOf(object target, string library, string className) => null;

    /// <summary>
    /// Gets what an object pictures, when it is a picture that this server holds: a picture of a form's file, which a form host makes for the program.
    /// </summary>
    /// <remarks>
    /// What <c>SavePicture</c>, and another server that is given the picture, make a picture of their own from.
    /// </remarks>
    /// <param name="target">The handle of the object.</param>
    /// <returns>The picture's file and the image of it; <see langword="null"/> for any other object, and for a server that cannot tell.</returns>
    /// <exception cref="AutomationException">The server cannot be reached.</exception>
    SessionPicture? PictureOf(object target) => null;

    /// <summary>
    /// Moves the enumerator an object's enumeration member returned (<c>_NewEnum</c>) to its next member.
    /// </summary>
    /// <remarks>
    /// MS-VBAL §5.4.2.4 leaves the enumeration of an object implementation-defined; for a server's it is an <c>IEnumVARIANT</c>, which a <c>For Each</c> asks
    /// for each member in turn.
    /// </remarks>
    /// <param name="enumerator">The handle of the enumerator.</param>
    /// <param name="current">The member it moved to.</param>
    /// <returns><see langword="false"/> when the members have run out.</returns>
    /// <exception cref="AutomationException">The enumerator failed.</exception>
    bool MoveNext(object enumerator, out object? current);

    /// <summary>
    /// Returns an enumerator to before the first member.
    /// </summary>
    /// <param name="enumerator">The handle of the enumerator.</param>
    /// <exception cref="AutomationException">The enumerator cannot be reset.</exception>
    void Reset(object enumerator);

    /// <summary>
    /// Starts listening to the events of an object.
    /// </summary>
    /// <remarks>
    /// An object that raises none, or that does not say which, is listened to for nothing and is not an error. Every event it raises is handed to
    /// <paramref name="sink"/>, saying whether a call the program waits for raised it, which is what keeps an event that no call is waiting for from being handled in the
    /// middle of a procedure. An object that is listened to already is left as it is: its events go on to the sink they went to, until <see cref="Unadvise"/>.
    /// </remarks>
    /// <param name="source">The handle of the object that raises the events.</param>
    /// <param name="sink">Where they go.</param>
    void Advise(object source, IAutomationEventSink sink);

    /// <summary>
    /// Stops listening to the events of an object. An object that is not listened to is left as it is.
    /// </summary>
    /// <param name="source">The handle of the object that raises the events.</param>
    void Unadvise(object source);

    /// <summary>
    /// An object of the session that the server holds changed: what the server's side draws of it is made again from what <paramref name="changed"/> carries,
    /// a font's values (<see cref="SessionObjectReference.Font"/>). A server that holds no such object, or draws none, does nothing.
    /// </summary>
    /// <param name="changed">The object, with what it holds now.</param>
    void SessionObjectChanged(SessionObjectReference changed)
    {
    }
}

/// <summary>
/// An event that a server's object raised.
/// </summary>
/// <param name="name">The name of the event.</param>
/// <param name="arguments">
/// What the server raised it with, in the order of the event's parameters. An argument the server passed by reference holds, once the event is handled, what the
/// procedures left in it - the <c>Cancel</c> of an event that can be cancelled.
/// </param>
/// <param name="isSynchronous">
/// Whether a call that the program is waiting for is what raised it: a <em>synchronous</em> event is the answer to that call, and is handled at once, inside it. Any other
/// event is <em>asynchronous</em>, and is handled between two activations - when nothing runs, or when the program pumps (<c>DoEvents</c>).
/// </param>
/// <param name="serve">
/// What the thread the server raised the event on does with the time an asynchronous event waits: the calls that are asked of it meanwhile. A program that runs makes
/// its own calls while the event waits, and blocking the thread they are made on would keep the program from ever reaching the point where the event is handled.
/// </param>
public sealed class AutomationEvent(string name, object?[] arguments, bool isSynchronous, Action<TimeSpan> serve)
{
    /// <summary>
    /// The name of the event.
    /// </summary>
    public string Name { get; } = name;

    /// <summary>
    /// What the server raised it with; an argument it passed by reference holds what the handlers left in it once the event is handled.
    /// </summary>
    public object?[] Arguments { get; } = arguments;

    /// <summary>
    /// Whether a call that the program is waiting for is what raised it.
    /// </summary>
    public bool IsSynchronous { get; } = isSynchronous;

    /// <summary>
    /// Waits up to the given time, doing the work that is asked of the thread that raised the event meanwhile.
    /// </summary>
    public Action<TimeSpan> Serve { get; } = serve;

    /// <summary>
    /// The dispatch identifier the server raised the event with, which a sink's member answers to (<c>VB_UserMemId</c>); <see langword="null"/> for an event that
    /// is not raised through a connection point - a form's window's.
    /// </summary>
    public int? DispatchId { get; init; }
}

/// <summary>
/// Where the events of a server's object go.
/// </summary>
/// <remarks>
/// The session's side of an event, or whatever carries it there: it is told which event, and with what, on whatever thread the server raised it on, and returns once
/// the event is handled. When that is - at once, or once the session is open to it - is the sink's to decide: the server only says which kind of event it is.
/// </remarks>
public interface IAutomationEventSink
{
    /// <summary>
    /// Handles an event: the procedures that handle it run, and return.
    /// </summary>
    /// <param name="raised">The event.</param>
    void OnEvent(AutomationEvent raised);
}
