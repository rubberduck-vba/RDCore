using RDCore.Runtime.LanguageCore.Flow;
using RDCore.Runtime.LanguageCore.Instructions;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.Runtime.LanguageCore.Static.Abstract;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using System.Runtime.CompilerServices;

namespace RDCore.Runtime.Execution.External.Native;

// what a session's trusted libraries may do. Native code in the process that runs the program shares no addresses with the session's memory, so the
// session's trusted libraries run there only when it never gave the program an address of its own: decided once, at its first trusted call, from what
// its code binds to (SessionAddressSites) and from whether a run of it gave one out before then. What a session cannot use is said once for each library.
internal sealed class SessionTrustedLibraries
{
    private static readonly ConditionalWeakTable<IRuntimeSession, SessionTrustedLibraries> Sessions = [];

    private readonly HashSet<string> _noticed = new(StringComparer.Ordinal);
    private string? _givenBy;
    private string? _reason;
    private Dictionary<string, string>? _withdrawn;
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

    // the function of a trusted library that the session declares and the policy withdraws, which keeps the whole library in the external host: its
    // handles and state live in one process. Read at the session's first trusted call that gives no address, and kept with the decision; none for a
    // library the session can call in process.
    public string? WithdrawnFunctionOf(IRuntimeSession session, IReadOnlyDictionary<SemanticId, InstructionList> bodies, string library)
    {
        lock (_noticed)
        {
            _withdrawn ??= WithdrawnIn(session, bodies.Keys);
            return _withdrawn.GetValueOrDefault(library);
        }
    }

    // the trusted libraries a function of which the session declares and the policy withdraws, each with the first such function. A module's Declares are
    // read from its scope, which a member of it the project sees, or a procedure of it, leads to: a module with neither can't be called.
    private static Dictionary<string, string> WithdrawnIn(IRuntimeSession session, IEnumerable<SemanticId> procedures)
    {
        var policy = session.Environment.ExecutionPolicy;
        var withdrawn = new Dictionary<string, string>(StringComparer.Ordinal);
        var scopes = session.Symbols.Scopes;
        var modules = new HashSet<LexicalScope>(ReferenceEqualityComparer.Instance);
        foreach (var uri in scopes.Projects.SelectMany(project => project.Declarations).Select(member => member.ParentUri)
            .Concat(procedures.Select(procedure => procedure.Uri)))
        {
            if (scopes.TryGetScope(uri, out var scope) && (scope.Kind is LexicalScopeKind.Module ? scope : scope.Parent) is { Kind: LexicalScopeKind.Module } module)
            {
                modules.Add(module);
            }
        }

        foreach (var module in modules)
        {
            foreach (var declared in module.Declarations.OfType<VBTypeMemberSymbol>())
            {
                if (ExecutionTarget.Of(declared) is { } target && !policy.Trusts(target) && policy.Trusts(target with { Member = null }))
                {
                    withdrawn.TryAdd(target.Library, declared.Name);
                }
            }
        }

        return withdrawn;
    }

    // whether the session's trusted libraries were decided to run in the process that runs the program: code added to the session after that must give no
    // address (ProgramExecution, ProgramEdits).
    public static bool RunInProcess(IRuntimeSession session)
    {
        if (!Sessions.TryGetValue(session, out var libraries))
        {
            return false;
        }

        lock (libraries._noticed)
        {
            return libraries._decided && libraries._reason is null;
        }
    }

    // whether the library, by its canonical name, is to be said: this answers true once for each library.
    public bool IsFirstNotice(string library)
    {
        lock (_noticed)
        {
            return _noticed.Add(library);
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
