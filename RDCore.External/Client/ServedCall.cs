using System.Collections.Concurrent;

namespace RDCore.External.Client;

// a call that a served thread (ServedThread) waits for the automation apartment to make. The handlers of an event raised inside it can need that thread, and are what
// the call waits for: the thread makes their calls meanwhile, and nothing else that is asked of it, so that nothing else runs in the middle of its own handler.
// An event raised for another program while the apartment makes the call counts as raised inside it: the two can't be told apart.
internal sealed class ServedCall
{
    // the one being made for the apartment; null for any other call, and between calls. A process has one apartment, which sets it, or the thread of an event it
    // waits for, which makes the call instead (EventThread); a server can raise the event on a thread of its own, which reads it.
    public static volatile ServedCall? Made;

    // the one inside which the event was raised whose handlers the calling thread waits for; null for none.
    [ThreadStatic]
    public static ServedCall? OfEvent;

    private readonly BlockingCollection<Task> _asked = [];

    // on another thread: asks the thread that waits to make a call, which completes there; false once it waits no more.
    public bool TryAsk<T>(Func<T> call, out Task<T> asked)
    {
        asked = new Task<T>(call);
        try
        {
            _asked.Add(asked);
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    // on the thread that made the call: it is over.
    public void Over() => _asked.CompleteAdding();

    // on the served thread: makes what is asked until the call is made.
    public void Wait()
    {
        foreach (var asked in _asked.GetConsumingEnumerable())
        {
            asked.RunSynchronously(TaskScheduler.Default);
        }
    }
}
