using System.Collections.Concurrent;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Runtime.Execution.External;

/// <summary>
/// The platform's own policy over a session's calls: whether a call may be made, by its category, as <c>RuntimeEnvironmentProfile.ExecutionPolicy</c> says.
/// </summary>
/// <remarks>
/// <para>
/// An administrator sets the policy and a workspace cannot. It runs before any other interceptor, so that nothing an extension does can let through what
/// the policy refused. A call its rule blocks is run-time error 70, which a handler can trap; one its rule halts stops the program with run-time error
/// 50003, which no handler catches (<see cref="Refusal"/>).
/// </para>
/// <para>
/// A call's category is <c>LibraryImports</c> for every call of a <c>Declare</c>d procedure, and <c>Automation</c> for creating and calling the objects of a
/// referenced library, <c>New Excel.Application</c> included. Any other call's category is what the provider that runs it says
/// (<see cref="IExternalCallProvider.CategoryOf(ExternalCallRequest)"/>): the standard library's from its declarations, the platform's file system objects
/// and pictures from their own tables. Its rule in the policy decides it.
/// </para>
/// <para>
/// A library the platform implements itself is exempt from <c>Automation</c>, as the standard library is: a call that one of the platform's own providers
/// answers reaches no server, and is decided by the category its provider gives it. The exemption is decided by who answers the call, never by what a
/// library's description says, which a workspace can bring. A call the platform answers (<see cref="ExternalCallRequest.IsAnsweredByPlatform"/>) is the
/// same: a member of a program's form, or of a control the form handed out (<see cref="Forms.PlatformObjects"/>), is the program's own user interface.
/// </para>
/// <para>
/// A policy that refuses nothing and records nothing (<see cref="ExecutionPolicy.IsPassThrough"/>, the default) lets every call through at once. Any other
/// decides a member's category once, for the provider that runs it, unless the provider says its calls are decided one by one
/// (<see cref="IExternalCallProvider.CategoryDependsOnArguments"/>).
/// </para>
/// </remarks>
/// <param name="policy">The session's policy, which never changes in a session.</param>
/// <param name="implementations">The platform's own providers of a library's objects and procedures, whose calls are exempt from <c>Automation</c>.</param>
public sealed class ExecutionPolicyInterceptor(ExecutionPolicy policy, IEnumerable<IExternalCallProvider>? implementations = null)
    : IExternalCallInterceptor
{
    private readonly bool _passThrough = policy.IsPassThrough;
    private readonly IExternalCallProvider[] _implementations = [.. implementations ?? []];

    // a member's category, for the provider that runs it: two providers can run a member of one name (a late-bound Folder of the file system, or of
    // a mail server), so the provider is part of the key. Compared by reference, as the pipeline's own caches are. None for a member whose calls the
    // provider decides one by one, by their arguments: the provider is asked that once too.
    private readonly ConcurrentDictionary<(IExternalCallProvider Provider, VBTypeMemberSymbol Member), ExecutionCategory?> _categories
        = new(ProviderMemberComparer.Instance);

    // the pipeline never asks this: it gives the policy the provider that runs the call (Intercept(request, runner, resolver)). Without one, a call a
    // provider runs is decided as Workspace.
    /// <inheritdoc/>
    public ExternalCallDecision Intercept(ExternalCallRequest request, IRuntimeSession session) => Intercept(request, runner: null, resolver: null);

    /// <summary>
    /// Decides a call that <paramref name="runner"/> runs, reading its arguments through <paramref name="resolver"/> where its category depends on them.
    /// </summary>
    /// <param name="request">The call about to be made.</param>
    /// <param name="runner">The provider the pipeline gives the call to; none where nothing runs it, and the call then reaches nothing.</param>
    /// <param name="resolver">The running session's symbols and their storage; none where the caller has none, and then no argument is read.</param>
    public ExternalCallDecision Intercept(ExternalCallRequest request, IExternalCallProvider? runner, IRuntimeSymbolResolver? resolver)
    {
        if (_passThrough)
        {
            return ExternalCallDecision.Allow;
        }

        var category = CategoryOf(request, runner, resolver);
        var rule = policy[category];
        return !rule.Refuses ? ExternalCallDecision.Allow
            : rule.Mode is ExecutionPolicyMode.Halt ? ExternalCallDecision.Halt(ReasonFor(category))
            : ExternalCallDecision.Block(ReasonFor(category));
    }

    /// <summary>
    /// Whether a call of <paramref name="member"/> that <paramref name="provider"/> runs needs nothing decided, so that it may be made without the pipeline:
    /// the policy refuses nothing and records nothing, or the member's category is one whose rule does neither and does not depend on its arguments.
    /// </summary>
    /// <param name="provider">The provider that runs the member's calls.</param>
    /// <param name="request">A call of the member without its arguments, which <paramref name="provider"/> accepts.</param>
    public bool LetsThrough(IExternalCallProvider provider, ExternalCallRequest request)
        => _passThrough
            || (!request.IsLibraryImport && !request.IsAutomation && KeptCategoryOf(provider, request) is { } category
                && policy[category].IsPassThrough);

    private ExecutionCategory CategoryOf(ExternalCallRequest request, IExternalCallProvider? runner, IRuntimeSymbolResolver? resolver)
    {
        if (request.IsLibraryImport)
        {
            return ExecutionCategory.LibraryImports;
        }

        if (request.IsAutomation && !request.IsAnsweredByPlatform && !_implementations.Any(provider => provider.CanDispatch(request)))
        {
            return ExecutionCategory.Automation;
        }

        // nothing runs the call: it is refused for that, after the policy, and it reaches nothing.
        if (runner is null)
        {
            return ExecutionCategory.Workspace;
        }

        // an object made or obtained is decided as it is asked for; a member of one, once for the member.
        return request.IsCreation || request.Obtains is not null ? runner.CategoryOf(request)
            : KeptCategoryOf(runner, request) ?? (resolver is null ? runner.CategoryOf(request) : runner.CategoryOf(request, resolver));
    }

    private ExecutionCategory? KeptCategoryOf(IExternalCallProvider provider, ExternalCallRequest request)
        => _categories.TryGetValue((provider, request.Member), out var category) ? category
            : _categories.GetOrAdd((provider, request.Member), static key => key.Provider.CategoryDependsOnArguments(key.Member) ? null
                : key.Provider.CategoryOf(new ExternalCallRequest(key.Member, [], default)));

    // what a refusal raises: error 70, which a handler can trap, where the rule blocks; error 50003 where it halts, recorded as the error no handler catches
    // (ISessionErrorState.RaiseUntrappable), which the program stops with. The pipeline's calls and the file statements are refused alike (RD-VBAL §2.6.3).
    internal static VBRuntimeErrorInfo Refusal(IRuntimeSession session, bool halted, SourceLocation at, string what, string reason)
    {
        if (!halted)
        {
            return VBRuntimeErrorInfo.For(VBRuntimeErrorId.PermissionDenied, at, $"{what} was blocked: {reason}");
        }

        var error = VBRuntimeErrorInfo.For(VBRuntimeErrorId.BlockedByExecutionPolicy, at, $"{what} was halted: {reason}");
        session.Errors.RaiseUntrappable(error);
        return error;
    }

    // the reason a refused call gives, which its error's verbose names.
    internal static string ReasonFor(ExecutionCategory category) => category switch
    {
        ExecutionCategory.LibraryImports => "library imports are disabled for this environment",
        ExecutionCategory.Automation => "automation is disabled for this environment",
        ExecutionCategory.ProcessLaunch => "launching a process is disabled for this environment",
        ExecutionCategory.Keystrokes => "sending keystrokes is disabled for this environment",
        ExecutionCategory.FileSystemWrite => "writing to the file system is disabled for this environment",
        ExecutionCategory.FileSystemRead => "reading the file system is disabled for this environment",
        ExecutionCategory.Registry => "the Windows Registry is disabled for this environment",
        ExecutionCategory.Environment => "reading environment variables is disabled for this environment",
        _ => $"{category} is disabled for this environment",
    };

    private sealed class ProviderMemberComparer : IEqualityComparer<(IExternalCallProvider Provider, VBTypeMemberSymbol Member)>
    {
        public static ProviderMemberComparer Instance { get; } = new();

        public bool Equals((IExternalCallProvider Provider, VBTypeMemberSymbol Member) x, (IExternalCallProvider Provider, VBTypeMemberSymbol Member) y)
            => ReferenceEquals(x.Provider, y.Provider) && ReferenceEquals(x.Member, y.Member);

        public int GetHashCode((IExternalCallProvider Provider, VBTypeMemberSymbol Member) obj)
            => HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj.Provider),
                System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj.Member));
    }
}
