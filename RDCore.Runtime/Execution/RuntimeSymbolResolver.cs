using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using System.Diagnostics.CodeAnalysis;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Runtime.Execution;

/// <summary>
/// The runtime <see cref="ISymbolResolver"/>: layers real, live value bindings over an inner
/// (compile-time) resolver's name resolution, backed by a session's <see cref="ISessionStorage"/>.
/// </summary>
/// <remarks>
/// 👉 This class owns only the declaration-site mapping from a symbol to the address reserved for
/// it — the address's actual <c>IBindingHandle</c> is <see cref="ISessionStorage"/>'s concern, not
/// this resolver's. <see cref="GetValue"/> and <see cref="TryRead"/> both resolve through it.
/// </remarks>
/// <param name="names">The compile-time resolver <see cref="ResolveValue"/> delegates to.</param>
/// <param name="storage">The session's value storage.</param>
public sealed class RuntimeSymbolResolver(ISymbolResolver names, ISessionStorage storage) : IRuntimeSymbolResolver
{
    private readonly SymbolAddressTable _addresses = new(storage);

    /// <inheritdoc/>
    public SymbolResolutionResult ResolveValue(string name, ScopeKind scope, Uri handle) => names.ResolveValue(name, scope, handle);

    /// <inheritdoc/>
    public SymbolResolutionResult ResolveValueWithout(Symbol declared, Uri handle) => names.ResolveValueWithout(declared, handle);

    /// <inheritdoc/>
    public SymbolResolutionResult ResolveType(string name, ScopeKind scope, Uri handle) => names.ResolveType(name, scope, handle);

    /// <inheritdoc/>
    public SymbolResolutionResult ResolveQualifier(string name, ScopeKind scope, Uri handle) => names.ResolveQualifier(name, scope, handle);

    /// <inheritdoc/>
    public SymbolResolutionResult ResolveProjectType(VBProjectSymbol project, string name) => names.ResolveProjectType(project, name);

    /// <inheritdoc/>
    public SymbolResolutionResult ResolveProjectType(VBProjectSymbol project, string name, Uri handle) => names.ResolveProjectType(project, name, handle);

    /// <inheritdoc/>
    public SymbolResolutionResult ResolveConditionalConstant(string name, ScopeKind scope, Uri handle)
        => names.ResolveConditionalConstant(name, scope, handle);

    /// <inheritdoc/>
    public SymbolResolutionResult ResolveMember(Symbol owner, string name, Uri handle) => names.ResolveMember(owner, name, handle);

    /// <inheritdoc/>
    public IBindingHandle GetValue(Symbol symbol) => _addresses.GetValue(symbol);

    /// <inheritdoc/>
    public bool TryRead(MemoryAddress address, [NotNullWhen(true)][MaybeNullWhen(false)] out IBindingHandle? value)
        => storage.TryRead(address, out value);

    /// <inheritdoc/>
    public bool TryRead(MemoryAddress address, VBType? type, [NotNullWhen(true)][MaybeNullWhen(false)] out IBindingHandle? value)
        => storage.TryRead(address, type, out value);

    /// <inheritdoc/>
    public bool TryGetAddress(Symbol symbol, out MemoryAddress address) => _addresses.TryGetAddress(symbol, out address);

    /// <inheritdoc cref="ISymbolResolver.TryAllocate"/>
    /// <remarks>
    /// Reachable afterwards through both <see cref="GetValue"/> (by symbol) and <see cref="TryRead"/>
    /// (by <paramref name="address"/>). A symbol already allocated has its previous storage freed
    /// first, so re-allocating never leaks the old block or leaves it readable with a stale handle.
    /// </remarks>
    /// <returns>
    /// <c>false</c> if the session's memory space is exhausted; the caller is responsible for reporting
    /// this as a coded <c>VBRuntimeErrorId.OutOfMemory</c> runtime error once it has a source location
    /// to attach to it.
    /// </returns>
    public bool TryAllocate(Symbol symbol, VBTypedValue value, out MemoryAddress address)
        => _addresses.TryAllocate(symbol, value, out address);

    /// <summary>
    /// Frees the storage bound to <paramref name="symbol"/> and removes the address mapping.
    /// </summary>
    /// <returns><c>true</c> if a binding for <paramref name="symbol"/> existed and was released.</returns>
    public bool TryDeallocate(Symbol symbol) => _addresses.TryDeallocate(symbol);
}
