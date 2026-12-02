using System.Runtime.CompilerServices;
using RDCore.Runtime.Semantics.LetCoercion;
using RDCore.Runtime.Semantics.Operators;
using RDCore.SDK.Extensibility.Libraries;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Runtime.Execution.External.Extensions;

// the providers of the extensions' libraries in one session, made the first time a pipeline of the session is composed: what a provider keeps lasts as long
// as its session, from one run to the next. Each pipeline gives the providers' runtimes its own operators and Let-coercion as it is composed.
internal sealed class SessionExtensionLibraries
{
    private static readonly ConditionalWeakTable<IRuntimeSession, SessionExtensionLibraries> Sessions = [];

    private readonly ExtensionRuntime[] _runtimes;
    private readonly HashSet<string> _names;

    private SessionExtensionLibraries(IRuntimeSession session, IReadOnlyList<LoadedExtensionLibrary> libraries)
    {
        _names = new(libraries.Select(library => library.Library.Name), StringComparer.OrdinalIgnoreCase);
        _runtimes = [.. libraries.Select(library => new ExtensionRuntime(session, library.Library.Name))];
        Providers = [.. libraries.Select((library, index) => new ExtensionLibraryCallProvider(session, library, _runtimes[index]))];
    }

    // in the order the host gives the libraries, which is the order they are asked.
    public IReadOnlyList<IExternalCallProvider> Providers { get; }

    public static IReadOnlyList<IExternalCallProvider> For(
        IRuntimeSession session, IReadOnlyList<LoadedExtensionLibrary> libraries, IOperatorRuntimeSemanticsProvider operators,
        ILetCoercionRuntimeSemanticsProvider letCoercion)
    {
        if (libraries.Count == 0)
        {
            return [];
        }

        var kept = Sessions.GetValue(session, each => new SessionExtensionLibraries(each, libraries));
        foreach (var runtime in kept._runtimes)
        {
            runtime.Use(operators, letCoercion);
        }

        return kept.Providers;
    }

    // whether the library of that name is one of an extension in the session: its objects are the provider's, which answers their members.
    public static bool Provides(IRuntimeSession session, string? library)
        => library is not null && Sessions.TryGetValue(session, out var kept) && kept._names.Contains(library);
}
