using System.Collections.Concurrent;

namespace RDCore.External.Client;

// one question that the thread of a server's event has for the forms' thread. The answer can run a control's own handler, whose calls to the server are made on
// the event's thread while it waits: the automation apartment, which makes them otherwise, can be inside the very call that waits for the event. Only what is
// asked for that answer is made there.
internal sealed class EventThread
{
    // whether the calling thread handles an event a server raised, or a call a server made to an object of the session.
    [field: ThreadStatic]
    public static bool IsHere { get; private set; }

    // whether the automation apartment makes no other call until the calling thread has handled that event or that call.
    [field: ThreadStatic]
    public static bool IsWaitedFor { get; private set; }

    // on the forms' thread: the question it is answering for a thread the apartment waits for; null for none.
    [ThreadStatic]
    public static EventThread? Asker;

    private readonly BlockingCollection<Action> _handed = [];

    // handles an event or a call of a server's on the calling thread.
    public static void Handle(bool isWaitedFor, Action handle)
    {
        var outer = (IsHere, IsWaitedFor);
        (IsHere, IsWaitedFor) = (true, isWaitedFor);
        try
        {
            handle();
        }
        finally
        {
            (IsHere, IsWaitedFor) = outer;
        }
    }

    // on the forms' thread: has the thread that asked make a call.
    public void Hand(Action call) => _handed.Add(call);

    // on the thread that asked: makes the calls it is handed until the answer is there.
    public void WaitFor(Task answer)
    {
        _ = answer.ContinueWith(_ => _handed.CompleteAdding(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        foreach (var call in _handed.GetConsumingEnumerable())
        {
            call();
        }
    }
}
