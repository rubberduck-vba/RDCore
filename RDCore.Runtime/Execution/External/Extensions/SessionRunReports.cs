using System.Runtime.CompilerServices;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Runtime.Execution.External.Extensions;

// what the providers of extensions' libraries report in the runs of a run session (IExtensionRuntime.Report), in the order of the calls, until its runner
// takes them. Only a run session collects: a report made in any other session is dropped.
public sealed class SessionRunReports
{
    private static readonly ConditionalWeakTable<IRuntimeSession, SessionRunReports> Sessions = [];

    private readonly List<RunReport> _reports = [];
    private readonly Lock _lock = new();

    // the reports of a run session, which collects from now on.
    public static SessionRunReports Collect(IRuntimeSession session) => Sessions.GetValue(session, _ => new());

    // the reports of a session that collects them; null for one that does not.
    public static SessionRunReports? Of(IRuntimeSession session) => Sessions.TryGetValue(session, out var reports) ? reports : null;

    public void Add(RunReport report)
    {
        lock (_lock)
        {
            _reports.Add(report);
        }
    }

    // what was reported since the last take, which the next run does not see.
    public IReadOnlyList<RunReport> Take()
    {
        lock (_lock)
        {
            RunReport[] taken = [.. _reports];
            _reports.Clear();
            return taken;
        }
    }
}
