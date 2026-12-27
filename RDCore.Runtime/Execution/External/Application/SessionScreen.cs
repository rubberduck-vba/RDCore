using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using System.Runtime.CompilerServices;

namespace RDCore.Runtime.Execution.External.Application;

// Screen, RDForms' or VB6's, each one object of a session: the session outlives the pipelines that run its programs.
internal sealed class SessionScreen : ISessionGlobalObject
{
    // VB's object and RDForms' are two, of two classes, for the one screen: a VB6 project with an RDForms form can name both.
    private static readonly ConditionalWeakTable<IRuntimeSession, SessionScreen> OfRDForms = [];
    private static readonly ConditionalWeakTable<IRuntimeSession, SessionScreen> OfVisualBasic = [];
    private static readonly ConditionalWeakTable<IRuntimeSession, StrongBox<short>> Pointers = [];

    public static SessionScreen Of(IRuntimeSession session, bool visualBasic)
        => (visualBasic ? OfVisualBasic : OfRDForms).GetValue(session, _ => new SessionScreen());

    // the mouse pointer a session's program assigns, which is one for the two objects.
    public static StrongBox<short> PointerOf(IRuntimeSession session) => Pointers.GetOrCreateValue(session);

    VBRuntimeObjectId? ISessionGlobalObject.Object { get; set; }
}
