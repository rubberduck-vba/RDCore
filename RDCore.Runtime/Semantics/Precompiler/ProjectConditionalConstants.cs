using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Values;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Semantics;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;

namespace RDCore.Runtime.Semantics.Precompiler;

/// <summary>
/// The conditional-compilation constants each project of a session defines (a <c>.rdproj</c> <c>#Const</c>), as the session was composed with them, and the
/// one lookup that says which a module's <c>#If</c> reads.
/// </summary>
/// <remarks>
/// <strong>MS-VBAL §3.4.1</strong>: each project compiles its modules with its own conditional-compilation arguments. The constants of the session's own
/// project are bound in the session, over the predefined ones of the environment, and are those of every module of that project. A project the session's
/// project references (<see cref="SetReferenced"/>) has its own, which its modules read instead of the session's: its own constants, then the predefined
/// ones, then <c>0</c>. What a <c>#If</c> means on another platform (<see cref="PrecompilerLiveBranchEvaluator.CompiledPlatformsOf"/>) takes the value the
/// project gives a predefined constant on every platform, and that of the platform otherwise, which the names alone do not say.
/// </remarks>
public static class ProjectConditionalConstants
{
    private static readonly ConditionalWeakTable<IRuntimeSession, IReadOnlySet<string>> Defined = new();

    private static readonly ConditionalWeakTable<IRuntimeSession, Dictionary<string, IReadOnlyDictionary<string, VBTypedValue>>> Referenced = new();

    private static readonly IReadOnlySet<string> None = new HashSet<string>();

    /// <summary>
    /// Records the names of the constants the project of <paramref name="session"/> defines.
    /// </summary>
    /// <param name="session">A session, as it is composed.</param>
    /// <param name="names">The names of the project's constants.</param>
    public static void Set(IRuntimeSession session, IEnumerable<string> names)
        => Defined.AddOrUpdate(session, new HashSet<string>(names, StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Records the constants a project that the session's project references defines, which the modules of that project read in place of the session's.
    /// </summary>
    /// <param name="session">A session, as it is composed.</param>
    /// <param name="project">The name of the project, as the session's project's reference gives it.</param>
    /// <param name="constants">The project's constants, each a name and the source of its value; one that is not a constant expression is not bound.</param>
    public static void SetReferenced(IRuntimeSession session, string project, IEnumerable<KeyValuePair<string, string>> constants)
    {
        var values = new Dictionary<string, VBTypedValue>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, source) in constants)
        {
            if (PrecompilerConstantExpression.TryParse(source, out var value))
            {
                values[name] = value;
            }
        }

        Referenced.GetOrCreateValue(session)[project] = values;
    }

    /// <summary>
    /// The names of the constants the project of a module defines: none for a session composed without a project.
    /// </summary>
    /// <param name="session">A session.</param>
    /// <param name="module">The address of the module, or the global address for the session's own project.</param>
    /// <returns>The names, compared without regard to case.</returns>
    public static IReadOnlySet<string> Of(IRuntimeSession session, Uri module)
        => OwnOf(session, module) is { } own ? own.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase)
            : Defined.TryGetValue(session, out var names) ? names : None;

    /// <summary>
    /// The value a <c>cc-expression</c> of a module reads a name as, when the project of the module binds it.
    /// </summary>
    /// <param name="session">A session.</param>
    /// <param name="module">The address of the module, or the global address for the session's own project.</param>
    /// <param name="name">The name of a conditional-compilation constant.</param>
    /// <returns>
    /// For a module of the session's own project, the value the session binds the name to, its constants over the predefined ones; for a module of a project
    /// it references, that project's value, or else the predefined one. <see langword="null"/> when nothing binds it, which is <c>0</c> where it is read.
    /// </returns>
    public static VBTypedValue? ValueOf(IRuntimeSession session, Uri module, string name) => ValueOf(session, OwnOf(session, module), name);

    /// <summary>
    /// The value a <c>cc-expression</c> of a module of a project reads a name as, for a module that is not defined in the session yet.
    /// </summary>
    /// <param name="session">A session.</param>
    /// <param name="project">The name of a project the session's project references, as <see cref="SetReferenced"/> was given it.</param>
    /// <param name="name">The name of a conditional-compilation constant.</param>
    /// <returns>What <see cref="ValueOf(IRuntimeSession, Uri, string)"/> answers for a module of the project.</returns>
    public static VBTypedValue? ValueOf(IRuntimeSession session, string project, string name) => ValueOf(session, OwnOf(session, project), name);

    private static VBTypedValue? ValueOf(IRuntimeSession session, IReadOnlyDictionary<string, VBTypedValue>? referenced, string name)
    {
        if (referenced is not { } own)
        {
            var bound = session.Symbols.Resolver.ResolveConditionalConstant(name, ScopeKind.Global, StaticSymbol.GlobalUri);
            return bound.Symbol is PrecompilerConstantSymbol constant ? constant.Value : null;
        }

        if (own.TryGetValue(name, out var value))
        {
            return value;
        }

        foreach (var (predefined, number) in PredefinedConditionalConstants.Of(session.Environment))
        {
            if (string.Equals(predefined, name, StringComparison.OrdinalIgnoreCase))
            {
                return new VBIntegerValue(number);
            }
        }

        return null;
    }

    /// <summary>
    /// The constants the project of a module defines, each with the value it is bound to, in the order of their names.
    /// </summary>
    /// <param name="session">A session.</param>
    /// <param name="module">The address of the module, or the global address for the session's own project.</param>
    /// <returns>The facts the host states of them to the analyzers; none for a session composed without a project.</returns>
    public static ImmutableArray<ConditionalConstantFact> FactsOf(IRuntimeSession session, Uri module)
        =>
        [
            .. Of(session, module).Order(StringComparer.OrdinalIgnoreCase)
                .Select(name => (name, value: ValueOf(session, module, name)))
                .Where(each => each.value is not null)
                .Select(each => new ConditionalConstantFact(each.name, each.value!)),
        ];

    // the constants of the project of a module that the session's project references, or null for a module of the session's own project.
    private static IReadOnlyDictionary<string, VBTypedValue>? OwnOf(IRuntimeSession session, Uri module)
        => Referenced.TryGetValue(session, out var projects) && projects.Count > 0
            && session.Symbols.TryGetModule(module, out var found)
            && found.GetProperty(SymbolProperties.Library) is { } project
                ? OwnOf(session, project)
                : null;

    private static IReadOnlyDictionary<string, VBTypedValue>? OwnOf(IRuntimeSession session, string project)
        => Referenced.TryGetValue(session, out var projects) ? projects.GetValueOrDefault(project) : null;
}
