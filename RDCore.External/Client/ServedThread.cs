namespace RDCore.External.Client;

// a thread that other threads ask for calls only it can make, and that makes them while it waits: the RDForms UI thread, once its windows are in the
// program's own process. It never waits for the external host, nor for the session's turn, in any other way: what it waits for may need a call of it first.
// In the external host, it waits for the automation apartment in a ServedCall, for the same reason.
internal abstract class ServedThread
{
    [ThreadStatic]
    private static ServedThread? _current;

    // how the calling thread is served while it waits; null for any thread nobody asks for calls.
    public static ServedThread? Current
    {
        get => _current;
        set => _current = value;
    }

    // on the thread: makes the calls that are waiting for it, and returns.
    public abstract void Serve();

    // on the thread: makes the calls asked of it until done is set. Once it is, no other call is made first.
    public abstract void WaitFor(WaitHandle done);
}
