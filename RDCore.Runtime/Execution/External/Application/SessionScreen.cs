using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using System.Runtime.CompilerServices;

namespace RDCore.Runtime.Execution.External.Application;

// what Visual Basic 6.0's Screen keeps of what a session's program assigns it: the session outlives the pipelines that run its programs.
internal sealed class SessionScreen : ISessionGlobalObject
{
    private static readonly ConditionalWeakTable<IRuntimeSession, SessionScreen> Sessions = [];

    public static SessionScreen Of(IRuntimeSession session) => Sessions.GetValue(session, _ => new SessionScreen());

    public short MousePointer { get; set; }

    VBRuntimeObjectId? ISessionGlobalObject.Object { get; set; }
}
