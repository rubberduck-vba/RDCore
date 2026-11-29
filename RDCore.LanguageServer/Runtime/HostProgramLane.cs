namespace RDCore.LanguageServer.Runtime;

// the one lane of the programs the environment host runs, as the language server sends them: the host runs one at a time. The shell's program (a run, a
// debug run, a resume) goes in at once, as it always has; an extension's run waits, in the order it came, for the shell's program and for the extension run
// before it to end. Its wait ends when they do, when it is cancelled, or never begins when Capacity runs are waiting already.
internal interface IHostProgramLane
{
    // the shell's program, from now until the returned handle is disposed.
    IDisposable ShellRun();

    // the lane, for one extension run, once it is free; null when Capacity runs wait already, which is a refusal and not a wait.
    Task<IDisposable?> EnterAsync(CancellationToken token);
}

internal sealed class HostProgramLane(int capacity = HostProgramLane.DefaultCapacity) : IHostProgramLane
{
    // how many extension runs may wait for the lane: a runner sends one test at a time, so more than this is a client that does not wait for its answers.
    public const int DefaultCapacity = 16;

    private readonly Lock _gate = new();
    private readonly LinkedList<TaskCompletionSource> _waiting = [];
    private int _shellRuns;
    private bool _extensionRun;

    public int Capacity => capacity;

    public IDisposable ShellRun()
    {
        lock (_gate)
        {
            _shellRuns++;
        }

        return new Exit(() =>
        {
            lock (_gate)
            {
                _shellRuns--;
                Next();
            }
        });
    }

    public async Task<IDisposable?> EnterAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        TaskCompletionSource granted;
        LinkedListNode<TaskCompletionSource> place;
        lock (_gate)
        {
            if (_shellRuns == 0 && !_extensionRun && _waiting.Count == 0)
            {
                _extensionRun = true;
                return new Exit(Leave);
            }

            if (_waiting.Count >= capacity)
            {
                return null;
            }

            granted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            place = _waiting.AddLast(granted);
        }

        // a run cancelled while it waits leaves its place; one the lane was given first has the lane, and gives it back.
        await using (token.Register(() =>
        {
            lock (_gate)
            {
                if (place.List is not null)
                {
                    _waiting.Remove(place);
                }
            }

            _ = granted.TrySetCanceled(token);
        }))
        {
            await granted.Task;
        }

        return new Exit(Leave);
    }

    private void Leave()
    {
        lock (_gate)
        {
            _extensionRun = false;
            Next();
        }
    }

    // under the gate: the first run that still waits is given the lane, once nothing runs on it.
    private void Next()
    {
        if (_shellRuns > 0 || _extensionRun)
        {
            return;
        }

        while (_waiting.First is { } first)
        {
            _waiting.RemoveFirst();
            if (first.Value.TrySetResult())
            {
                _extensionRun = true;
                return;
            }
        }
    }

    private sealed class Exit(Action leave) : IDisposable
    {
        private int _left;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _left, 1) == 0)
            {
                leave();
            }
        }
    }
}
