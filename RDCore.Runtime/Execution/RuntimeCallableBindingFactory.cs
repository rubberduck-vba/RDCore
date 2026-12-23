using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace RDCore.Runtime.Execution;

/// <inheritdoc cref="ICallableBindingFactory"/>
/// <remarks>
/// One fact decides it: a member of the workspace has an instruction list somewhere, a member of anything
/// else has a <see cref="SymbolProperties.ExternalTarget"/>. Only whoever contributed the symbol could know
/// which, so the symbol carries it and this reads it — no name matching, no probing, no ordering.
/// <para>
/// A workspace procedure whose body is missing is still bound to the invoker, and still reports the internal
/// error it did before: a missing body there is a real gap in the platform, not a member that lives
/// elsewhere.
/// </para>
/// </remarks>
/// <param name="Invoker">Runs the workspace's own procedures.</param>
/// <param name="External">
/// Reaches everything else. <see langword="null"/> for a session composed without a standard library, where
/// an external member binds to nothing and says so when called rather than looking like a missing procedure.
/// </param>
public sealed record class RuntimeCallableBindingFactory(
    IProcedureInvoker Invoker,
    IExternalDispatcher? External = null) : ICallableBindingFactory
{
    /// <inheritdoc/>
    public ICallableBinding ForMember(
        VBTypeMemberSymbol member, IRuntimeValue? receiver = null, SourceLocation callSite = default)
    {
        // a procedure of a standard module, or of a library's, is bound to nothing but itself: one handle for every call of it.
        var library = IsLibraryMember(member);
        if (receiver is null && callSite == default
            && (library ? _libraryMembers.TryGetValue(member, out var binding) : _procedures.TryGetValue(member, out binding)))
        {
            return binding;
        }

        if ((library || IsDeclare(member)) && External is not null)
        {
            if (receiver is not null || callSite != default)
            {
                return new ExternalBindingHandle(member, External, receiver, callSite);
            }

            return library
                ? _libraryMembers.GetOrAdd(member, procedure => new ExternalBindingHandle(procedure, External))
                : _procedures.GetValue(member, procedure => new ExternalBindingHandle(procedure, External));
        }

        return receiver is null
            ? _procedures.GetValue(member, procedure => new CallableBindingHandle(procedure, Invoker))
            : new CallableBindingHandle(member, Invoker, receiver);
    }

    // the workspace's procedures and Declares, keyed by the symbols the session defines: a module defined again lets go of its procedures' handles with them.
    private readonly ConditionalWeakTable<VBTypeMemberSymbol, ICallableBinding> _procedures = new();

    // a library's members, owned by the factory: their symbols can be shared by every session composed over the same workspace, and live as long as the
    // library's symbols are held, so a weak table keyed by them would keep each handle, and the invoker and the session it reaches, as long as the library is.
    private readonly ConcurrentDictionary<VBTypeMemberSymbol, ICallableBinding> _libraryMembers = new(ReferenceEqualityComparer.Instance);

    // a member of a library the platform describes: never a symbol the session defines, so never defined again.
    // The standard library's members and a referenced library's all are, which SymbolProperties.IsOfALibraryProject says of the latter only.
    internal static bool IsLibraryMember(VBTypeMemberSymbol member) => member.GetProperty(SymbolProperties.ExternalTarget) is { Length: > 0 };

    // a Declare names a native library: it has no body in the workspace and no target the standard library knows, and what it is is in its type.
    private static bool IsDeclare(VBTypeMemberSymbol member) => member is VBExternalFunctionMemberSymbol or VBExternalSubMemberSymbol;
}
