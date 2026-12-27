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
/// answers is decided by the category its provider gives it. The exemption is decided by who answers the call, never by what a
/// library's description says, which a workspace can bring. A call the platform answers (<see cref="ExternalCallRequest.IsAnsweredByPlatform"/>) is the
/// same: a member of a program's form, or of a control the form handed out, and a Visual Basic 6.0 program's <c>Forms</c>
/// (<see cref="Forms.PlatformObjects"/>), are the program's own user interface.
/// The members of Microsoft Forms that reach the clipboard are <c>Clipboard</c> there, whichever provider runs them.
/// </para>
/// <para>
/// A policy that refuses nothing and records nothing (<see cref="ExecutionPolicy.IsPassThrough"/>, the default) lets every call through at once. Any other
/// decides a member's category once, for the provider that runs it, unless the provider says its calls are decided one by one
/// (<see cref="IExternalCallProvider.CategoryDependsOnArguments"/>).
/// </para>
/// <para>
/// A category with rules for its libraries or members (<see cref="ExecutionPolicy.HasRules"/>) decides a call by the strictest rule that matches what it
/// reaches (<see cref="ExecutionPolicy.RuleFor(ExecutionCategory, ExecutionTarget?, ExecutionTarget?, out string?)"/>): a <c>Declare</c>'s library and
/// entry point, a class's library or ProgID. Any other category decides it by its own rule, and what the call reaches is never computed.
/// </para>
/// </remarks>
/// <param name="policy">The session's policy, which never changes in a session.</param>
/// <param name="implementations">The platform's own providers of a library's objects and procedures, whose calls are exempt from <c>Automation</c>.</param>
public sealed class ExecutionPolicyInterceptor(ExecutionPolicy policy, IEnumerable<IExternalCallProvider>? implementations = null)
    : IExternalCallInterceptor
{
    private readonly bool _passThrough = policy.IsPassThrough;
    private readonly IExternalCallProvider[] _implementations = [.. implementations ?? []];

    // what a call reaches, which a category's rules for libraries and members match: a Declare's and a member call's, by the member; a New's, by the
    // class it creates, since every creation's member is the class's Initialize. Compared by reference. A CreateObject's or a GetObject's is the ProgID
    // it is given, found per call.
    private readonly ConcurrentDictionary<object, (ExecutionTarget? Target, ExecutionTarget? Also)> _targets = new(ReferenceEqualityComparer.Instance);

    // a member's category, for the provider that runs it: two providers can run a member of one name (a late-bound Folder of the file system, or of
    // a mail server), so the provider is part of the key. Compared by reference, as the pipeline's own caches are. None for a member whose calls the
    // provider decides one by one, by their arguments: the provider is asked that once too.
    private readonly ConcurrentDictionary<(IExternalCallProvider Provider, VBTypeMemberSymbol Member), ExecutionCategory?> _categories
        = new(ProviderMemberComparer.Instance);

    // the pipeline never asks this: it gives the policy the provider that runs the call (the internal Intercept). Without one, a call a
    // provider runs is decided as Workspace.
    /// <inheritdoc/>
    public ExternalCallDecision Intercept(ExternalCallRequest request, IRuntimeSession session)
    {
        var none = default(ExternalCallPipeline.Runner);
        return Intercept(request, session, ref none, resolver: null);
    }

    // decides a call that the runner's provider runs. The policy asks for that provider only for a call that is neither a library import nor an Automation
    // call no provider here runs. Its arguments are read through the resolver where its category depends on them, and none are read without a resolver.
    internal ExternalCallDecision Intercept(
        ExternalCallRequest request, IRuntimeSession session, ref ExternalCallPipeline.Runner runner, IRuntimeSymbolResolver? resolver)
    {
        if (_passThrough)
        {
            return ExternalCallDecision.Allow;
        }

        // a member of an object of Microsoft Forms is decided by that object, so before what is kept of the member, and nothing is kept of it.
        var category = request.IsAnsweredByPlatform && Forms.PlatformObjects.Of(session).ReachesTheClipboard(session, request)
            ? ExecutionCategory.Clipboard
            : CategoryOf(request, ref runner, resolver);
        var rule = policy[category];
        string? key = null;
        if (policy.HasRules(category))
        {
            var (target, also) = TargetsOf(request);
            rule = policy.RuleFor(category, target, also, out key);

            // an object asked for by name is of the class its name resolves to, which a rule can name otherwise: looked up only where a rule is stricter
            // than the one the call has by its text.
            if (category is ExecutionCategory.Automation && (request.IsCreation || request.Obtains is not null)
                && rule.Mode < policy.StrictestMode(category) && runner.Get() is Automation.AutomationCallProvider servers)
            {
                var requested = servers.ClassOf(request);
                foreach (var name in requested.Names)
                {
                    var byName = ExecutionTarget.Of(ExternalCallRequest.ForObject(new(ExternalObjectSource.Create, name)), out _);
                    var named = policy.RuleFor(category, byName, null, out var matched);
                    (rule, key) = named.Mode > rule.Mode ? (named, matched) : (rule, key);
                }

                // a class that can't be told could be the one of the stricter rule.
                if (!requested.IsKnown && policy.StrictestMode(category) is var strictest && rule.Mode < strictest)
                {
                    return strictest is ExecutionPolicyMode.Halt ? ExternalCallDecision.Halt(UnknownClass) : ExternalCallDecision.Block(UnknownClass);
                }
            }
        }

        return !rule.Refuses ? ExternalCallDecision.Allow
            : rule.Mode is ExecutionPolicyMode.Halt ? ExternalCallDecision.Halt(ReasonFor(category, key))
            : ExternalCallDecision.Block(ReasonFor(category, key));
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

    // whether a call of a Declare needs nothing decided or recorded, so that it may be made without the pipeline: the rule it gets, the strictest that matches
    // its library and its function, neither refuses it nor records it. A library import's rule is decided by its member alone, never by its arguments.
    internal bool LetsLibraryImportThrough(ExternalCallRequest request)
    {
        if (!request.IsLibraryImport || _passThrough)
        {
            return request.IsLibraryImport;
        }

        var rule = policy[ExecutionCategory.LibraryImports];
        if (policy.HasRules(ExecutionCategory.LibraryImports))
        {
            var (target, also) = TargetsOf(request);
            rule = policy.RuleFor(ExecutionCategory.LibraryImports, target, also, out _);
        }

        return rule.IsPassThrough;
    }

    private ExecutionCategory CategoryOf(ExternalCallRequest request, ref ExternalCallPipeline.Runner runner, IRuntimeSymbolResolver? resolver)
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
        if (runner.Get() is not { } runs)
        {
            return ExecutionCategory.Workspace;
        }

        // an object made or obtained is decided as it is asked for; a member of one, once for the member.
        return request.IsCreation || request.Obtains is not null ? runs.CategoryOf(request)
            : KeptCategoryOf(runs, request) ?? (resolver is null ? runs.CategoryOf(request) : runs.CategoryOf(request, resolver));
    }

    private (ExecutionTarget? Target, ExecutionTarget? Also) TargetsOf(ExternalCallRequest request)
    {
        if (request.Obtains is not null)
        {
            return (ExecutionTarget.Of(request, out var obtained), obtained);
        }

        // a member bound late of an object whose class no library declares names no library a rule could: its category decides it, and nothing is kept for
        // it, since late binding makes such members without limit. One of an object of a class a library declares is matched by the rules of that class,
        // as the member of it called early-bound is, and nothing is kept for it either: its name is the program's input.
        if (Automation.LateBinding.IsLateBoundMember(request.Member))
        {
            return Automation.LateBinding.KnowsItsClass(request.Member) ? (ExecutionTarget.Of(request, out var known), known) : default;
        }

        return _targets.GetOrAdd((object?)request.Creates ?? request.Member, static (_, call) => (ExecutionTarget.Of(call, out var also), also), request);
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

    // the reason a moniker of no known class is refused where a rule is stricter than the category's.
    private const string UnknownClass = "the execution policy of this environment has a stricter rule, and the class this moniker names is not known";

    // the reason a refused call gives, which its error's verbose names: by the key of the rule of a library or member that refused it, where one did.
    internal static string ReasonFor(ExecutionCategory category, string? key)
        => key is null ? ReasonFor(category) : $"the execution policy's rule '{key}' of {category} refuses it in this environment";

    // the reason a call its category's rule refuses gives.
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
        ExecutionCategory.Clipboard => "the clipboard is disabled for this environment",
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
