using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using System.Runtime.CompilerServices;

namespace RDCore.Runtime.Execution.External.Application;

// Clipboard, RDForms' or VB6's, each one object of a session. What it holds is the form host's to say, and never kept here.
internal sealed class SessionClipboard : ISessionGlobalObject
{
    // VB's object and RDForms' are two, of two classes, for the one clipboard: a VB6 project with an RDForms form can name both.
    private static readonly ConditionalWeakTable<IRuntimeSession, SessionClipboard> OfRDForms = [];
    private static readonly ConditionalWeakTable<IRuntimeSession, SessionClipboard> OfVisualBasic = [];

    public static SessionClipboard Of(IRuntimeSession session, bool visualBasic)
        => (visualBasic ? OfVisualBasic : OfRDForms).GetValue(session, _ => new SessionClipboard());

    VBRuntimeObjectId? ISessionGlobalObject.Object { get; set; }
}
