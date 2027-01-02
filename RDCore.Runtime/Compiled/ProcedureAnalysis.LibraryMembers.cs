using RDCore.Runtime.Execution;
using RDCore.Runtime.LanguageCore.Binding;
using RDCore.Runtime.LanguageCore.StdLib.Abstract;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.StdLib;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Runtime.StdLib;
using RDCore.SDK.Semantics;
using System.Collections.Immutable;

namespace RDCore.Runtime.Compiled;

// what compiled code does of a call of a member of a class of the standard library on an object it reaches: the member called as the interpreter calls it
// (CompiledActivation.CallLibraryMember), on the object of an object variable of the activation, of an object field of one of its records, of an
// element of an array, or of the enclosing With block.
internal sealed partial class ProcedureAnalysis
{
    // the members of the standard library's classes compiled code calls on an object, each pure: what it returns is computed from the object and the
    // arguments, and the call changes nothing, so compiled code may give the interpreter the instruction before any other call of it and have the member
    // called again. After another call, the object may have changed, and the interpreter is given what the member returned. Count and Item of a Collection
    // (MS-VBAL §6.1.3.1.1.1, §6.1.3.1.1.2).
    private static readonly ImmutableHashSet<string> CompiledLibraryMembers = ImmutableHashSet.Create(StringComparer.Ordinal,
        Target<IStdCollectionClass>(nameof(IStdCollectionClass.Count), 0),
        Target<IStdCollectionClass>(nameof(IStdCollectionClass.Item)));

    // whether symbol is a member of a class of the standard library compiled code calls on an object.
    private static bool IsCompiledLibraryMember(Symbol? symbol)
        => symbol is VBFunctionMemberSymbol or VBPropertyGetMemberSymbol && symbol.GetProperty(SymbolProperties.ExternalTarget) is { } target
            && CompiledLibraryMembers.Contains(target) && StandardLibrary.IsLibraryMember(symbol);

    // a call of such a member, as the binder binds it: named (`C.Count`, `C.Item(1)`, `.Count` in a With block), or the default member of an object an
    // object variable, a record's object field or an element of an array holds, given the arguments that index it (`C(1)`, `this.Values(this.Index)`, `a(i)(1)`,
    // MS-VBAL §5.6.13), or the name after a bang (`C!Key`, MS-VBAL §5.6.14). The member, its arguments, and the object it is called on; none for anything else.
    private (VBTypeMemberSymbol Member, ImmutableArray<BoundArgument> Arguments, int? Receiver, int? With, FieldPath? Held)? LibraryMemberCallOf(BoundNode node)
    {
        switch (node)
        {
            case BoundMember { IsLateBound: false, DeclaredClass: not null, Member: var member } named when IsCompiledLibraryMember(member)
                && ReceiverOf(named) is { } receiver:
                return named.Arguments is null ? (member!, [], receiver.Slot, receiver.WithAt, receiver.Field)
                    : named.BoundArguments is { } bound ? (member!, bound, receiver.Slot, receiver.WithAt, receiver.Field)
                    : null;

            case BoundIndex { Callee: BoundVariable variable, Index: var index }
                when ObjectSlotOf(variable, receiver: true) is { } slot
                    && variable.Variable is ITypedSymbol { ResolvedType: VBClassType { Symbol: var declared } }
                    && DefaultLibraryMemberOf(declared) is { } member && ArgumentsOf(member, index.Arguments) is { } indexing:
                return (member, indexing, slot, null, null);

            // MS-VBAL §5.6.14: `C!Key` is the index expression `C("Key")`, the default member given the name as a String (AccessedNameOf). One with no
            // object before the bang (in a With block), of what an object field or an element holds, of an Object or a Variant, or assigned, is the
            // interpreter's (AccessThroughDictionary).
            case BoundDictionaryAccess { Owner: BoundVariable variable, DictionaryAccess: var access }
                when ObjectSlotOf(variable, receiver: true) is { } slot
                    && variable.Variable is ITypedSymbol { ResolvedType: VBClassType { Symbol: var declared } }
                    && DefaultLibraryMemberOf(declared) is { } member && ArgumentsOf(member, _evaluator.AccessedNameOf(access)) is { } named:
                return (member, named, slot, null, null);

            case BoundMember or BoundIndex
                when IndexedObjectOf(node) is var (path, declared, index)
                    && DefaultLibraryMemberOf(declared) is { } member && ArgumentsOf(member, index.Arguments) is { } fieldIndexing:
                return (member, fieldIndexing, null, null, path);

            default:
                return null;
        }
    }

    // the default member of a class of the standard library, when it is one compiled code calls: the member the class marks with VB_UserMemId = 0, which
    // the interpreter finds of the object (TryResolveDefaultMember).
    private VBTypeMemberSymbol? DefaultLibraryMemberOf(VBClassModuleSymbol declared)
        => (VBProjectSymbol.ResolveClass(_session.Symbols.Resolver, declared) ?? declared).DefaultInterfaceMembers.FirstOrDefault(candidate =>
            candidate is VBPropertyGetMemberSymbol or VBFunctionMemberSymbol
            && candidate.TryGetProperty(SymbolProperties.UserMemId, out var userMemId) && userMemId == WellKnownDispIds.Value) is { } member
            && IsCompiledLibraryMember(member) ? member : null;

    // the arguments of an index expression, given to the parameters of a default member after its implicit Me, each positional and passed by value:
    // a named or an omitted one is the interpreter's, and so are more than the member has.
    private ImmutableArray<BoundArgument>? ArgumentsOf(VBTypeMemberSymbol member, ImmutableArray<ExpressionNode> arguments)
    {
        var parameters = MemberParameters.Of(member).RemoveAt(0);
        if (arguments.Length > parameters.Length || arguments.Any(argument => argument is NamedArgumentNode or MissingArgumentNode))
        {
            return null;
        }

        return [.. arguments.Select((argument, i)
            => new BoundArgument(parameters[i], ArgumentPassing.Value, argument, Bind(argument), Plan: null, Elements: []))];
    }

    // whether node is a call compiled code makes of a member of a class of the standard library (LibraryMemberCallOf), which returns a Variant.
    private bool IsLibraryMemberVariant(BoundNode node)
        => node is BoundMember or BoundIndex or BoundDictionaryAccess && LibraryMemberCallOf(node) is { Member: var member }
            && ReturnedType(member) is SDK.Model.Types.VBVariantType;

    // the call, its arguments given as a function's of the standard library are (LibraryArgumentsOf): what it returns is a Variant of its own subtype,
    // a value of a scalar type the member returns held in one.
    private LibraryMemberNode? LibraryMemberOf(BoundNode node)
    {
        if (LibraryMemberCallOf(node) is not var (member, arguments, receiver, with, held))
        {
            return null;
        }

        var parameters = MemberParameters.Of(member).RemoveAt(0);
        var syntax = KnownAt(node);
        if (_nesting is not null && syntax < 0 || LibraryArgumentsOf(parameters, arguments) is not { } values
            || LibraryOf(new CompiledLibraryCall(member, parameters, node.Expression.SourceLocation) { OnAnObject = true }, arguments, values) is not { } library)
        {
            Unsupported(node);
            return null;
        }

        return new LibraryMemberNode(library, receiver, values, syntax) { WithAt = with, ReceiverField = held };
    }

    // whether symbol is the Add or the Remove of a Collection (MS-VBAL §6.1.3.1.2), which change the object they are called on.
    internal static bool ChangesACollection(Symbol symbol)
        => symbol.GetProperty(SymbolProperties.ExternalTarget) is { } target && (target == StdCollection.AddKey || target == StdCollection.RemoveKey)
            && StandardLibrary.IsLibraryMember(symbol);

    // a call statement of the Add or the Remove of a Collection, bound early, on an object compiled code reaches (ReceiverOf). Each argument is given as a
    // function of the standard library is given one (LibraryArgumentsOf); the item added can be an object too, as a Set is given one, and is not read for its
    // default member. None inside an instruction that calls inside an expression (an item New makes, or a function returns), nor for an argument compiled
    // code does not give: the statement is then a support call.
    private CollectionCallStep? CollectionCallOf(int offset, BoundMember call)
    {
        if (_nesting is not null || call is not { IsLateBound: false, DeclaredClass: not null, Member: { } member, BoundArguments: { } arguments }
            || !ChangesACollection(member) || ReceiverOf(call) is not { } receiver)
        {
            return null;
        }

        var parameters = MemberParameters.Of(member).RemoveAt(0);
        var given = new VariantNode?[parameters.Length];
        for (var i = 0; i < arguments.Length; i++)
        {
            var argument = arguments[i];
            if (argument.Passing is ArgumentPassing.Omitted)
            {
                continue;
            }

            if (i == 0 && argument is { Passing: ArgumentPassing.Value, Value: { } item } && ObjectGivenBy(item) is { } held)
            {
                given[i] = held;
                continue;
            }

            if (LibraryArgumentsOf([parameters[i]], [argument]) is not [var value])
            {
                return null;
            }

            given[i] = value;
        }

        Libraries.Add(new CompiledLibraryCall(member, parameters, call.Expression.SourceLocation) { OnAnObject = true });
        return new CollectionCallStep(offset, Libraries.Count - 1, given, receiver.Slot, receiver.WithAt, receiver.Field);
    }

    private VariantObjectNode? ObjectGivenBy(BoundNode value)
        => ObjectFieldOf(value) is { } place ? new VariantObjectNode(new ObjectFieldNode(place))
            : TryHeldObject(value, out var slot) ? new VariantObjectNode(slot is { } held ? new ObjectSlotOperand(held) : null)
            : null;
}
