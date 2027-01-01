using RDCore.Runtime.LanguageCore.Flow;
using RDCore.Runtime.LanguageCore.Instructions;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.Runtime.LanguageCore.Static.Abstract;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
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
    private HashSet<long>? _addresses;
    private (TrustedDeclareHostReason Reason, string? Detail)? _why;
    private bool _decided;
    private (object Scopes, object Bodies)? _asked;
    private bool _declaresForTheExternalHost;

    public static SessionTrustedLibraries Of(IRuntimeSession session) => Sessions.GetValue(session, _ => new SessionTrustedLibraries());

    // VarPtr, StrPtr, ObjPtr or AddressOf returned an address, or an LSet copied the address of an object's interface: by names which. VarPtr and StrPtr
    // also give the number they returned (not 0), which is kept for the life of the session (WasGiven).
    public static void AddressGiven(IRuntimeSession session, string by, long address = 0)
    {
        var libraries = Of(session);
        lock (libraries._noticed)
        {
            libraries._givenBy ??= by;
            if (address != 0)
            {
                (libraries._addresses ??= []).Add(address);
            }
        }
    }

    // whether VarPtr or StrPtr of the session returned this number: an address that means nothing to a library in another process.
    public bool WasGiven(long address)
    {
        lock (_noticed)
        {
            return _addresses?.Contains(address) == true;
        }
    }

    // why the session's trusted libraries run in the external host, decided at its first trusted call and kept, so that no library of the session is loaded
    // in two processes; none when they run in the process that runs the program (WhyExternal).
    public (TrustedDeclareHostReason Reason, string? Detail)? Decide(IRuntimeSession session, IReadOnlyDictionary<SemanticId, InstructionList> bodies)
    {
        lock (_noticed)
        {
            if (!_decided)
            {
                _why = WhyExternal(session, bodies, _givenBy);
                _decided = true;
            }

            return _why;
        }
    }

    // whether the program, as its code reads now, declares a function that a call of it reaches in the external host, asked as a run starts: one the policy
    // does not refuse, whose call DeclaredProcedureProvider makes there. Kept until a declaration or a body of the session changes, for a host that runs
    // the same program many times. An address the program is given while it runs can still send a trusted library there, which is not foreseen here: the
    // call then starts the host itself.
    public bool DeclaresForTheExternalHost(IRuntimeSession session, ProgramImage image, bool librariesInProcess)
    {
        var (scopes, bodies) = (session.Symbols.Scopes, image.Procedures);
        lock (_noticed)
        {
            if (_asked is not { } asked || !ReferenceEquals(asked.Scopes, scopes) || !ReferenceEquals(asked.Bodies, bodies))
            {
                _declaresForTheExternalHost = FindDeclareForTheExternalHost(session, image, bodies, librariesInProcess);
                _asked = (scopes, bodies);
            }

            return _declaresForTheExternalHost;
        }
    }

    private bool FindDeclareForTheExternalHost(
        IRuntimeSession session, ProgramImage image, IReadOnlyDictionary<SemanticId, InstructionList> bodies, bool librariesInProcess)
    {
        var policy = session.Environment.ExecutionPolicy;
        var trusted = false;
        foreach (var (declared, _) in DeclaresOf(session, bodies.Keys))
        {
            var target = ExecutionTarget.Of(declared);
            if (!image.Declares(declared) || policy.RuleFor(ExecutionCategory.LibraryImports, target).Refuses)
            {
                continue;
            }

            if (!librariesInProcess || target is not { } named || !policy.Trusts(named))
            {
                return true;
            }

            trusted = true;
        }

        return trusted && (_decided ? _why : WhyExternal(session, bodies, _givenBy)) is not null;
    }

    // why a session's trusted libraries run in the external host, in this order: the profile is of the other bitness (a program written for it declares its
    // handles another width); its code gives an address of its own, which native code in the program's process could not read (what gave it, or
    // what of the code gives one); or it declares what the settings do not trust or the policy refuses, whose handles would cross between two processes
    // (ChainOf). None when they may run in the program's process.
    public static (TrustedDeclareHostReason Reason, string? Detail)? WhyExternal(
        IRuntimeSession session, IReadOnlyDictionary<SemanticId, InstructionList> bodies, string? givenBy = null)
        => session.Environment.Is64Bit != Environment.Is64BitProcess ? (TrustedDeclareHostReason.OtherBitness, null)
            : (givenBy ?? FirstSiteIn(session, bodies)) is { } site ? (TrustedDeclareHostReason.GivesAnAddress, site)
            : ChainOf(session, bodies.Keys) is { Count: > 0 } untrusted ? (TrustedDeclareHostReason.UntrustedLibraryDeclared, string.Join(", ", untrusted))
            : null;

    // whether a session gives addresses of the process's own memory (address mode, SessionStorage.GivesProcessAddresses): its code takes an address, and
    // its trusted libraries run in the process that runs the program, where the host allows them, so that they can use what the addresses point at.
    // Decided when the program's pipeline is made, before any of its values is; RuntimeExecutionPipeline.RunProgram pins the blocks it makes. A session
    // whose trusted libraries WhyExternal keeps in the external host, as an address the code takes does, is not in address mode.
    // A program that takes the address of what address mode keeps no image of (FirstUnimagedSiteIn) is not in it either.
    public static bool GivesProcessAddresses(
        IRuntimeSession session, IReadOnlyDictionary<SemanticId, InstructionList> bodies, bool librariesInProcess)
        => librariesInProcess && FirstSiteIn(session, bodies) is not null && FirstUnimagedSiteIn(session, bodies) is null
            && WhyExternal(session, bodies) is null;

    // whether a call of the target may run in the program's process: the settings trust it, and the policy does not refuse it.
    private static bool MayRunInProcess(ExecutionPolicy policy, ExecutionTarget target)
        => policy.Trusts(target) && !policy.RuleFor(ExecutionCategory.LibraryImports, target).Refuses;

    // what of the session's Declares the settings do not trust, each once: a library, or a Declare of a trusted one whose trust they withdraw or that the
    // policy refuses, as "Name (library)"; a refused call raises error 70 where it is made. A Declare whose Lib names no file is loaded by its Lib as
    // written, which nothing here can trust: it is named by it.
    public static IReadOnlyList<string> ChainOf(IRuntimeSession session, IEnumerable<SemanticId> procedures)
    {
        var policy = session.Environment.ExecutionPolicy;
        var untrusted = new List<string>();
        foreach (var (declared, lib) in DeclaresOf(session, procedures))
        {
            var name = ExecutionTarget.Of(declared) is not { } target ? lib
                : MayRunInProcess(policy, target) ? null
                : policy.Trusts(target with { Member = null }) ? $"{declared.Name} ({target.Library})"
                : target.Library;
            if (name is not null && !untrusted.Contains(name))
            {
                untrusted.Add(name);
            }
        }

        return untrusted;
    }

    // the Declares of the session's modules, each with its Lib. A module's are read from its scope, which a member of it the project sees, or a procedure
    // of it, leads to: a module with neither cannot be called. A Declare that loads no library is none of them (GivesArrayAddress).
    private static IEnumerable<(VBTypeMemberSymbol Declared, string Lib)> DeclaresOf(IRuntimeSession session, IEnumerable<SemanticId> procedures)
    {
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

        foreach (var declared in modules.SelectMany(module => module.Declarations.OfType<VBTypeMemberSymbol>()))
        {
            var lib = declared switch
            {
                VBExternalFunctionMemberSymbol function => function.Lib,
                VBExternalSubMemberSymbol sub => sub.Lib,
                _ => null,
            };
            if (lib is not null && !SessionAddressSites.GivesArrayAddress(declared))
            {
                yield return (declared, lib);
            }
        }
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
            .Select(member => ExecutionTarget.Of(member) is { } target && MayRunInProcess(policy, target) && !SessionAddressSites.GivesArrayAddress(member)
                ? new TrustedDeclareFact(member.Uri, target.Library, default)
                : null)
            .OfType<TrustedDeclareFact>()];
        return trusted.Count == 0 || WhyExternal(session, image) is not (var reason, var detail) ? model
            : model with { TrustedDeclaresKeptExternal = [.. trusted.Select(fact => fact with { Reason = reason, Detail = detail })] };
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
            return libraries._decided && libraries._why is null;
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
        => FirstSiteIn(session, bodies, SessionAddressSites.FirstIn);

    // the first place of the bodies that gives the address of what address mode keeps no image of (SessionAddressSites.FirstUnimagedIn).
    public static string? FirstUnimagedSiteIn(IRuntimeSession session, IEnumerable<KeyValuePair<SemanticId, InstructionList>> bodies)
        => FirstSiteIn(session, bodies, SessionAddressSites.FirstUnimagedIn);

    private static string? FirstSiteIn(
        IRuntimeSession session, IEnumerable<KeyValuePair<SemanticId, InstructionList>> bodies, Func<InstructionList, StaticEvaluationContext?, string?> first)
    {
        foreach (var (procedure, body) in bodies)
        {
            if (first(body, ContextOf(session, procedure.Uri)) is { } site)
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
