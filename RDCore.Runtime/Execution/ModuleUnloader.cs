using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Runtime.Execution;

/// <summary>
/// Takes a module out of a session: what it declared, what it held, and the code and the model that were made of it.
/// </summary>
/// <remarks>
/// <para>
/// A module defined again declares what its text now says: what it no longer declares is taken out the same way, and the rest is as it was. The module of a
/// shell's program is the exception, as a program's variables outlive the program: a shell that clears it (<c>NEW</c>, <c>LOAD</c>, and <c>RUN</c>, which in
/// BASIC clears the variables) asks for the module to be unloaded. While a program is in progress, a name that a new definition leaves out stays until the
/// program is over.
/// </para>
/// <para>
/// The module's own symbol stays. It is declared by the project, not by the code, and is what the module is defined under again.
/// </para>
/// </remarks>
/// <param name="session">The session the module is defined in.</param>
/// <param name="image">The code of the session.</param>
public sealed class ModuleUnloader(IRuntimeSession session, ProgramImage image)
{
    /// <summary>
    /// Undefines everything the module declares, releases the storage and the objects it held, and forgets its code and its semantic model.
    /// </summary>
    /// <param name="moduleUri">The <see cref="Symbol.Uri"/> of the module symbol.</param>
    /// <returns>The number of symbols that were undefined.</returns>
    public int Unload(Uri moduleUri)
    {
        var undefined = Undefine(session.Symbols.DeclaredIn(moduleUri), null);
        image.Unload(moduleUri);
        image.Semantics.Remove(moduleUri);
        return undefined;
    }

    /// <summary>
    /// Unloads the module as <see cref="Unload(Uri)"/> does, and says what puts it back as it was (<see cref="TryRestore"/>).
    /// </summary>
    /// <param name="moduleUri">The <see cref="Symbol.Uri"/> of the symbol of a standard module.</param>
    /// <param name="symbols">The symbols of the session.</param>
    internal (int Undefined, UnloadedModule Unloaded) UnloadToRestore(Uri moduleUri, SessionSymbols symbols)
    {
        // put back, a variable is given its storage as soon as it is defined, laid out by the Type its name finds then: the Types and Enums are
        // put back first, as a definition defines them.
        Symbol[] declared = [.. symbols.DeclaredIn(moduleUri).OrderBy(symbol => IsOfAType(symbol) ? 0 : 1)];
        var scopes = symbols.Scopes;
        // the code is put back with the model of it: code still being evaluated is loaded, and evaluated, again.
        var model = image.Semantics.EvaluatedOf(moduleUri);
        var code = image.CodeOf(moduleUri, symbols.Version);
        var undefined = Unload(moduleUri);
        return (undefined, new UnloadedModule(moduleUri, declared, scopes, model is null ? code with { Request = null } : code, model, symbols.Version));
    }

    /// <summary>
    /// Defines again the very symbols a module had when it was unloaded, with the scopes, the code and the model it had, when no symbol of the session has changed
    /// since. Its variables start as newly defined ones do.
    /// </summary>
    /// <returns><see langword="false"/> when a symbol changed: nothing was done.</returns>
    internal bool TryRestore(UnloadedModule module, SessionSymbols symbols)
    {
        if (symbols.Version != module.Version)
        {
            return false;
        }

        foreach (var symbol in module.Symbols)
        {
            _ = symbols.TryDefine(symbol, symbol.ScopeKind);
        }

        symbols.Table.Restore(module.Scopes);
        image.Restore(module.Module, module.Code, symbols.Version);
        if (module.Code.Request is not null)
        {
            image.Semantics.Restore(module.Model!);
        }

        return true;
    }

    /// <summary>
    /// Undefines what the earlier definitions of the module declared and its newest one does not, and keeps what is defined for the next.
    /// </summary>
    /// <param name="moduleUri">The <see cref="Symbol.Uri"/> of the module symbol.</param>
    /// <param name="declared">What the newest definition declares: its types alone, when it is of those alone.</param>
    /// <param name="typesOnly">Whether the definition is of the module's types alone, and says nothing of its other declarations.</param>
    /// <param name="undefines">Whether what is gone is undefined: when it is not, it is left to the next definition.</param>
    /// <returns>Whether anything the newest definition does not declare is still defined.</returns>
    internal bool UndefineGone(Uri moduleUri, IReadOnlyDictionary<SymbolTable.SymbolIdentity, Symbol> declared, bool typesOnly, bool undefines)
    {
        var others = image.DefinedIn(moduleUri).Where(symbol => !declared.ContainsKey(SymbolTable.SymbolIdentity.Of(symbol))).ToList();
        var gone = undefines ? others.Where(symbol => !typesOnly || IsOfAType(symbol)).ToList() : [];

        // kept before anything is undefined: were that to fail, the next definition finds all of it again.
        image.Define(moduleUri, [.. declared.Values, .. others]);
        if (gone.Count > 0)
        {
            _ = Undefine(gone, declared);
            others = [.. others.Except(gone, ReferenceEqualityComparer.Instance).Cast<Symbol>()];
            image.Define(moduleUri, [.. declared.Values, .. others]);
        }

        return others.Count > 0;
    }

    private static bool IsOfAType(Symbol symbol)
        => symbol is VBUserDefinedTypeMemberSymbol or VBUserDefinedTypeFieldSymbol or VBEnumMemberSymbol or VBEnumConstMemberSymbol;

    // current: what the module declares now; none when it is unloaded.
    private int Undefine(IReadOnlyList<Symbol> declared, IReadOnlyDictionary<SymbolTable.SymbolIdentity, Symbol>? current)
    {
        // an object a variable holds is let go of while everything is still defined: the Terminate that runs when it was the last reference
        // is the code of a class, which may well name a variable of the module that is going.
        foreach (var symbol in declared)
        {
            ReleaseObjectHeldBy(symbol);
        }

        var symbols = session.Symbols as SessionSymbols;
        var undefined = 0;
        foreach (var symbol in declared)
        {
            // a Static is not a symbol of the session: its storage goes with its procedure, unless the procedure is one of another kind now, and declares it.
            if (symbol is VBTypeMemberSymbol procedure)
            {
                symbols?.RetireStatics(procedure, current?.Values.OfType<VBTypeMemberSymbol>().FirstOrDefault(member => member.SemanticId == symbol.SemanticId));
            }

            if (session.Symbols.TryUndefine(symbol, symbol.ScopeKind))
            {
                undefined++;
            }
        }

        symbols?.ForgetSizes(declared);
        return undefined;
    }

    private void ReleaseObjectHeldBy(Symbol symbol)
    {
        var resolver = session.Symbols.Resolver;
        if (symbol is not ITypedSymbol || !resolver.TryGetAddress(symbol, out _))
        {
            return;
        }

        // whatever the variable holds: an object, or the objects a Variant, an array or a record of it holds.
        ObjectReferences.Release(session, resolver.GetValue(symbol));
    }
}
