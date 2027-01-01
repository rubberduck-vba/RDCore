using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Workspace;
using System.Runtime.CompilerServices;

namespace RDCore.Runtime.Execution.External.Application;

// Screen, RDForms' or VB6's, each one object of a session: the session outlives the pipelines that run its programs.
internal sealed class SessionScreen : ISessionGlobalObject
{
    // VB's object and RDForms' are two, of two classes, for the one screen: a VB6 project with an RDForms form can name both.
    private static readonly ConditionalWeakTable<IRuntimeSession, SessionScreen> OfRDForms = [];
    private static readonly ConditionalWeakTable<IRuntimeSession, SessionScreen> OfVisualBasic = [];
    private static readonly ConditionalWeakTable<IRuntimeSession, StrongBox<short>> Pointers = [];
    private static readonly ConditionalWeakTable<IRuntimeSession, StrongBox<ProjectScreenUnit>> Units = [];

    public static SessionScreen Of(IRuntimeSession session, bool visualBasic)
        => (visualBasic ? OfVisualBasic : OfRDForms).GetValue(session, _ => new SessionScreen());

    // the mouse pointer a session's program assigns, which is one for the two objects.
    public static StrongBox<short> PointerOf(IRuntimeSession session) => Pointers.GetOrCreateValue(session);

    // the unit of VB's object, which a program has one of: the code of the projects it references gets it too. A session that is told none has the unit of a
    // project of its language with no form and no setting.
    public static ProjectScreenUnit UnitOf(IRuntimeSession session)
        => Units.GetValue(session, each => new(new RDCoreProject().ScreenUnitIn(each.Environment.Language))).Value;

    public static void Measures(IRuntimeSession session, ProjectScreenUnit unit) => Units.AddOrUpdate(session, new(unit));

    VBRuntimeObjectId? ISessionGlobalObject.Object { get; set; }
}
