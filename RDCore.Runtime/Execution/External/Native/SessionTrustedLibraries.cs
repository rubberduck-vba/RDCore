using RDCore.Runtime.LanguageCore.Flow;
using RDCore.Runtime.LanguageCore.Instructions;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.Runtime.LanguageCore.Static.Abstract;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Semantics;
using System.Runtime.CompilerServices;

namespace RDCore.Runtime.Execution.External.Native;

// what a session's trusted libraries may do. Native code in the process that runs the program shares no addresses with the session's memory, so the
// session's trusted libraries run there only when it never gave the program an address of its own: decided once, at its first trusted call, from what
// its code binds to (SessionAddressSites) and from whether a run of it gave one out before then, and only when the settings trust every library it
// declares (ChainOf). What a session cannot use is said once.
internal sealed class SessionTrustedLibraries
{
    private static readonly ConditionalWeakTable<IRuntimeSession, SessionTrustedLibraries> Sessions = [];

    private readonly HashSet<string> _noticed = new(StringComparer.Ordinal);
    private string? _givenBy;
    private string? _reason;
    private IReadOnlyList<string>? _chain;
    private bool _decided;

    public static SessionTrustedLibraries Of(IRuntimeSession session) => Sessions.GetValue(session, _ => new SessionTrustedLibraries());

    // VarPtr, StrPtr, ObjPtr or AddressOf returned an address, or an LSet copied the address of an object's interface: by names which.
    public static void AddressGiven(IRuntimeSession session, string by)
    {
        var libraries = Of(session);
        lock (libraries._noticed)
        {
            libraries._givenBy ??= by;
        }
    }

    // what keeps the session's trusted libraries in the external host: what its code uses that gives an address, or none. Decided once and kept, so that
    // no library of the session is loaded in two processes.
    public string? ReasonForTheExternalHost(IRuntimeSession session, IReadOnlyDictionary<SemanticId, InstructionList> bodies)
    {
        lock (_noticed)
        {
            if (!_decided)
            {
                _reason = _givenBy ?? FirstSiteIn(session, bodies);
                _decided = true;
            }

            return _reason;
        }
    }

    // what the session declares and the settings do not trust, which keeps every trusted library of it in the external host: a handle one library gives
    // out is valid only in the process that loaded it, and another library may be given it. Read at the session's first trusted call that gives no
    // address, and kept with the decision; none when every library the session declares is trusted.
    public string? UntrustedIn(IRuntimeSession session, IReadOnlyDictionary<SemanticId, InstructionList> bodies)
    {
        lock (_noticed)
        {
            _chain ??= ChainOf(session, bodies.Keys);
            return _chain.Count == 0 ? null : string.Join(", ", _chain);
        }
    }

    // what of the session's Declares the settings do not trust, each once: a library, or a Declare of a trusted one whose trust they withdraw or that the
    // policy refuses, as "Name (library)"; a refused call raises error 70 where it is made. A module's Declares are read from its scope, which a member of
    // it the project sees, or a procedure of it, leads to: a module with neither cannot be called.
    public static IReadOnlyList<string> ChainOf(IRuntimeSession session, IEnumerable<SemanticId> procedures)
    {
        var policy = session.Environment.ExecutionPolicy;
        var scopes = session.Symbols.Scopes;
        var modules = new HashSet<LexicalScope>(ReferenceEqualityComparer.Instance);
        foreach (var uri in scopes.Projects.SelectMany(project => project.Declarations).Select(member => member.ParentUri)
            .Concat(procedures.Select(procedure => procedure.Uri)))
        {
            if (scopes.TryGetScope(uri, out var scope)
                && (scope.Kind is LexicalScopeKind.Module ? scope : scope.Parent) is { Kind: LexicalScopeKind.Module } module)
            {
                modules.Add(module);
            }
        }

        var untrusted = new List<string>();
        foreach (var declared in modules.SelectMany(module => module.Declarations.OfType<VBTypeMemberSymbol>()))
        {
            if (ExecutionTarget.Of(declared) is { } target
                && (!policy.Trusts(target) || policy.RuleFor(ExecutionCategory.LibraryImports, target).Mode is not ExecutionPolicyMode.Allow)
                && (policy.Trusts(target with { Member = null }) ? $"{declared.Name} ({target.Library})" : target.Library) is var name
                && !untrusted.Contains(name))
            {
                untrusted.Add(name);
            }
        }

        return untrusted;
    }

    // a module's model with each Declare of it whose library the policy trusts, and whose calls a program run in its own process would make in the external
    // host all the same, with the reason (RDC01027): the profile's bitness, an address the project's code gives, or what of the project's Declares the
    // settings do not trust. As the session's code reads now: an address a run gave out before then is not known here.
    public static ModuleSemanticModel WithTrustedDeclaresKeptExternal(
        IRuntimeSession session, IReadOnlyDictionary<SemanticId, InstructionList> image, IEnumerable<VBTypeMemberSymbol> members, ModuleSemanticModel model)
    {
        var policy = session.Environment.ExecutionPolicy;
        // a function the policy refuses never runs, in process or not: it is said by the chain of the others.
        List<TrustedDeclareFact> trusted = [.. members
            .Select(member => ExecutionTarget.Of(member) is { } target && policy.Trusts(target)
                && policy.RuleFor(ExecutionCategory.LibraryImports, target).Mode is ExecutionPolicyMode.Allow
                ? new TrustedDeclareFact(member.Uri, target.Library, default)
                : null)
            .OfType<TrustedDeclareFact>()];
        if (trusted.Count == 0)
        {
            return model;
        }

        TrustedDeclareHostReason reason;
        string? detail = null;
        if (session.Environment.Is64Bit != Environment.Is64BitProcess)
        {
            reason = TrustedDeclareHostReason.OtherBitness;
        }
        else if (FirstSiteIn(session, image) is { } site)
        {
            (reason, detail) = (TrustedDeclareHostReason.GivesAnAddress, site);
        }
        else if (ChainOf(session, image.Keys) is { Count: > 0 } untrusted)
        {
            (reason, detail) = (TrustedDeclareHostReason.UntrustedLibraryDeclared, string.Join(", ", untrusted));
        }
        else
        {
            return model;
        }

        return model with { TrustedDeclaresKeptExternal = [.. trusted.Select(fact => fact with { Reason = reason, Detail = detail })] };
    }

    // whether the session's trusted libraries were decided to run in the process that runs the program: code added to the session after that must give no
    // address, and declare nothing the settings do not trust (ProgramExecution, ProgramEdits).
    public static bool RunInProcess(IRuntimeSession session)
    {
        if (!Sessions.TryGetValue(session, out var libraries))
        {
            return false;
        }

        lock (libraries._noticed)
        {
            return libraries._decided && libraries._reason is null && libraries._chain is { Count: 0 };
        }
    }

    // whether the notice is to be said: this answers true once for each, which names its library, or what the settings do not trust.
    public bool IsFirstNotice(string about)
    {
        lock (_noticed)
        {
            return _noticed.Add(about);
        }
    }

    // the first place of the bodies that gives an address (SessionAddressSites), each read in its procedure's scope, or by name where it has none.
    public static string? FirstSiteIn(IRuntimeSession session, IEnumerable<KeyValuePair<SemanticId, InstructionList>> bodies)
    {
        foreach (var (procedure, body) in bodies)
        {
            if (SessionAddressSites.FirstIn(body, ContextOf(session, procedure.Uri)) is { } site)
            {
                return site;
            }
        }

        return null;
    }

    // the first place of an expression evaluated in a procedure's scope that gives an address, such as a breakpoint's condition.
    public static string? FirstSiteIn(IRuntimeSession session, ExpressionNode expression, Uri procedure)
        => SessionAddressSites.FirstIn(expression, ContextOf(session, procedure));

    // the scope of a procedure as the static pass evaluates in it; none for a procedure the session has no scope of.
    public static StaticEvaluationContext? ContextOf(IRuntimeSession session, Uri procedure)
        => session.Symbols.Scopes.TryGetScope(procedure, out var scope)
            ? new StaticEvaluationContext(session.Symbols.Resolver, scope,
                Environment: new StaticEnvironment(session.Environment.Is64Bit) { Libraries = session.Libraries })
            : null;
}
