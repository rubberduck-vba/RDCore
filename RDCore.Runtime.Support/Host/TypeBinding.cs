using System.Runtime.CompilerServices;
using RDCore.Runtime.Execution;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Runtime.Support.Host;

/// <summary>
/// Binds the fields of every <c>Type</c> of a session (<strong>MS-VBAL §5.2.3.3</strong>) once the types of all its modules are declared, and before a
/// variable or a procedure of any of them is defined.
/// </summary>
/// <remarks>
/// A declaration of a <c>Type</c> has the fields the <c>Type</c> had when the declaration was read. A module's types are declared before those of the
/// modules listed after it, so a field may name a type that was not declared yet, or one whose own fields were not bound.
/// </remarks>
internal static class TypeBinding
{
    // the sessions that types were declared in since their fields were last bound.
    private static readonly ConditionalWeakTable<IRuntimeSession, object> Declared = new();

    /// <summary>
    /// Types were declared in the session: <see cref="Bind"/> has something to do.
    /// </summary>
    /// <param name="session">The session.</param>
    public static void TypesDeclared(IRuntimeSession session) => Declared.AddOrUpdate(session, Declared);

    /// <summary>
    /// Binds the fields of every <c>Type</c> of the session, if types were declared since it was last done: the first module whose declarations are defined
    /// does it for all of them.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="resolverOf">Resolves a type name as seen from the module at an address.</param>
    public static void Bind(IRuntimeSession session, Func<Uri, Func<string, VBType?>> resolverOf)
    {
        // the Types a program in progress holds values of stay as it has them, and one that was not edited is not to be taken for one that was: the types are
        // bound with the first module defined once the program is over.
        if (session.Symbols is not SessionSymbols symbols || symbols.HoldsStoredValues || !Declared.Remove(session))
        {
            return;
        }

        // everything is read before anything is defined: the names are resolved among the symbols as they are, whose tree is built once.
        var declared = symbols.Table.All().OfType<VBUserDefinedTypeMemberSymbol>().Where(type => !SymbolProperties.IsOfALibraryProject(type)).ToList();
        var bound = declared.ToDictionary(type => type.SemanticId);
        var visited = new HashSet<SemanticId>();
        foreach (var type in declared)
        {
            _ = Bound(type.SemanticId);
        }

        foreach (var type in declared)
        {
            var now = bound[type.SemanticId];
            if (ReferenceEquals(now, type))
            {
                continue;
            }

            _ = symbols.TryRedefine(now, now.ScopeKind);

            // a field is a symbol of its own too, which may say more than the one the Type has: the project it is of.
            for (var index = 0; index < now.Members.Length; index++)
            {
                if (!ReferenceEquals(now.Members[index], type.Members[index]) && now.Members[index] is VBUserDefinedTypeFieldSymbol field
                    && symbols.Table.TryGet(field, field.ScopeKind, out var existing) && existing is VBUserDefinedTypeFieldSymbol own)
                {
                    _ = symbols.TryRedefine(own with { ResolvedType = field.ResolvedType }, own.ScopeKind);
                }
            }
        }

        // the Types its fields name are bound first. One that contains itself, in an array, is met again on the way down, and is as it was declared there.
        VBUserDefinedTypeMemberSymbol Bound(SemanticId id)
        {
            var type = bound[id];
            if (!visited.Add(id))
            {
                return type;
            }

            var resolve = resolverOf(type.ParentUri);
            var members = type.Members;
            for (var index = 0; index < members.Length; index++)
            {
                if (members[index] is VBUserDefinedTypeFieldSymbol field && Current(field.ResolvedType, resolve) is var now
                    && !ReferenceEquals(now, field.ResolvedType))
                {
                    members = members.SetItem(index, field with { ResolvedType = now });
                }
            }

            return bound[id] = members == type.Members ? type : type with { Members = members };
        }

        // the type a field has now; the same instance when it is the type it was. A name that still resolves to nothing stays unresolved.
        VBType Current(VBType type, Func<string, VBType?> resolve)
        {
            switch (type)
            {
                case VBUnresolvedType { DeclaredName: var name }:
                    return resolve(name) is { } resolved ? Current(resolved, resolve) : type;

                case VBUserDefinedType record when bound.ContainsKey(record.Symbol.SemanticId):
                    var symbol = Bound(record.Symbol.SemanticId);
                    var current = new VBUserDefinedType(symbol, symbol.Members);
                    return SessionSymbols.IsSameType(record, current) ? type : current;

                case VBArrayType array when Current(array.ItemType, resolve) is var item && !ReferenceEquals(item, array.ItemType):
                    return array is VBFixedSizeArrayType ? new VBFixedSizeArrayType(item) : VBResizableArrayType.Of(item);

                default:
                    return type;
            }
        }
    }
}
