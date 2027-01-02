using System.Runtime.CompilerServices;
using RDCore.Runtime.Execution;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Runtime.Support.Host;

/// <summary>
/// Tells a definition of a module that changes nothing: the request the session's last definition was made from, with no symbol of the session changed since, or
/// none but those of the module, which was unloaded. The module then has the symbols it had, and what was loaded and compiled against them stays.
/// </summary>
/// <remarks>
/// <para>
/// A client that runs a module defines it before each run, and a shell's <c>RUN</c> unloads it first, which clears its variables. New symbols, equal to the
/// ones they replace, would have every procedure the program calls compiled again, those of the other modules too.
/// </para>
/// <para>
/// Nothing is compared but the requests, all of each, and the version of the session's symbols, which every change raises. The code is not part of the
/// definition: the run compares it (<see cref="ModuleLoader.LoadUnlessLoaded"/>).
/// </para>
/// </remarks>
internal static class RepeatedDefinitions
{
    private static readonly ConditionalWeakTable<IRuntimeSession, StrongBox<Definition?>> LastBySession = new();

    // the last definition made in a session, and the version of the symbols after it. FromNothing: nothing was defined under the module before it, so the same
    // request made once the module is unloaded defines what it did. Unloaded: the module as it was unloaded since.
    private sealed record class Definition(DefineSymbolsParams Request, DefineSymbolsResult Result, int Version, bool FromNothing, UnloadedModule? Unloaded = null);

    /// <summary>
    /// Defines a module's symbols, unless the request changes nothing.
    /// </summary>
    /// <param name="session">The session the module is defined in.</param>
    /// <param name="image">The code of the session.</param>
    /// <param name="request">The request.</param>
    /// <param name="define">Makes the definition.</param>
    /// <returns>What the definition did, or what the one it repeats did.</returns>
    public static DefineSymbolsResult Define(IRuntimeSession session, ProgramImage image, DefineSymbolsParams request, Func<DefineSymbolsResult> define)
    {
        var box = LastBySession.GetOrCreateValue(session);
        var last = box.Value;
        box.Value = null;

        if (session.Symbols is not SessionSymbols symbols || request is not { Replace: true, Library: null, ModuleUri: { } module }
            || request.DeclareTypesOnly || request.CodeOnly || request.ParseResultJson.Length > 0)
        {
            return define();
        }

        if (last is not null && IsSame(last.Request, request))
        {
            if (last.Unloaded is { } unloaded)
            {
                if (new ModuleUnloader(session, image).TryRestore(unloaded, symbols))
                {
                    box.Value = last with { Version = symbols.Version, Unloaded = null };
                    return last.Result;
                }
            }
            else if (symbols.Version == last.Version)
            {
                box.Value = last;
                return last.Result with { Defined = 0, Replaced = last.Result.Defined + last.Result.Replaced };
            }
        }

        var fromNothing = image.DefinedIn(module).IsEmpty;
        var result = define();
        box.Value = new Definition(request, result, symbols.Version, fromNothing);
        return result;
    }

    /// <summary>
    /// Unloads a module (<see cref="ModuleUnloader.Unload(Uri)"/>), and keeps what puts it back for the request that defined it.
    /// </summary>
    /// <param name="session">The session the module is defined in.</param>
    /// <param name="image">The code of the session.</param>
    /// <param name="module">The address of the module.</param>
    /// <returns>The number of symbols that were undefined.</returns>
    public static int Unload(IRuntimeSession session, ProgramImage image, Uri module)
    {
        var box = LastBySession.GetOrCreateValue(session);
        var last = box.Value;
        box.Value = null;
        var unloader = new ModuleUnloader(session, image);

        // a class is unloaded as any module is: its default instance isn't among the symbols of its module, and would not be put back.
        if (session.Symbols is not SessionSymbols { HoldsStoredValues: false } symbols || last is not { FromNothing: true, Unloaded: null } || last.Version != symbols.Version
            || last.Request.ModuleUri?.AbsoluteUri != module.AbsoluteUri || !symbols.TryGetModule(module, out var defined) || defined is VBClassModuleSymbol)
        {
            return unloader.Unload(module);
        }

        var (undefined, unloaded) = unloader.UnloadToRestore(module, symbols);
        box.Value = last with { Unloaded = unloaded };
        return undefined;
    }

    // everything of the requests, as it travels; of two modules, the names differ.
    private static bool IsSame(DefineSymbolsParams one, DefineSymbolsParams other)
        => string.Equals(one.ModuleName, other.ModuleName, StringComparison.Ordinal)
            && string.Equals(PlatformJson.Serialize(one), PlatformJson.Serialize(other), StringComparison.Ordinal);
}
