using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Runtime.Execution.External;

/// <summary>
/// The platform's own policy over a session's calls: whether a call may be made, by its category, as <c>RuntimeEnvironmentProfile.ExecutionPolicy</c> says.
/// </summary>
/// <remarks>
/// <para>
/// An administrator sets the policy and a workspace cannot. It runs before any other interceptor, so that nothing an extension does can let through what
/// the policy refused. A refused call is <c>Block</c>ed: run-time error 70, which a handler can trap.
/// </para>
/// <para>
/// It decides two categories. <c>LibraryImports</c>: every call of a <c>Declare</c>d procedure. <c>Automation</c>: creating and calling the objects of a
/// referenced library, <c>New Excel.Application</c> included, apart from library imports on purpose: automating a spreadsheet and calling an arbitrary export
/// are not the same risk.
/// </para>
/// <para>
/// A library the platform implements itself is exempt from <c>Automation</c>, as the standard library is: a call that one of the platform's own providers
/// answers (stdole's pictures) reaches no server. The exemption is decided by who answers the call, never by what a library's description says, which a
/// workspace can bring. A call the platform answers (<see cref="ExternalCallRequest.IsAnsweredByPlatform"/>) is let through: a member of a program's form, or
/// of a control the form handed out (<see cref="Forms.PlatformObjects"/>), is the program's own user interface.
/// </para>
/// <para>
/// A policy that refuses nothing and records nothing (<see cref="ExecutionPolicy.IsPassThrough"/>, the default) lets every call through at once.
/// </para>
/// </remarks>
/// <param name="policy">The session's policy, which never changes in a session.</param>
/// <param name="implementations">The platform's own providers of a library's objects and procedures, whose calls are exempt from <c>Automation</c>.</param>
public sealed class ExecutionPolicyInterceptor(ExecutionPolicy policy, IEnumerable<IExternalCallProvider>? implementations = null) : IExternalCallInterceptor
{
    private readonly bool _passThrough = policy.IsPassThrough;
    private readonly IExternalCallProvider[] _implementations = [.. implementations ?? []];

    /// <inheritdoc/>
    public ExternalCallDecision Intercept(ExternalCallRequest request, IRuntimeSession session)
    {
        if (_passThrough)
        {
            return ExternalCallDecision.Allow;
        }

        if (request.IsLibraryImport && policy.LibraryImports.Refuses)
        {
            return ExternalCallDecision.Block("library imports are disabled for this environment");
        }

        return request.IsAutomation && !request.IsAnsweredByPlatform && policy.Automation.Refuses
            && !_implementations.Any(provider => provider.CanDispatch(request))
            ? ExternalCallDecision.Block("automation is disabled for this environment")
            : ExternalCallDecision.Allow;
    }
}
