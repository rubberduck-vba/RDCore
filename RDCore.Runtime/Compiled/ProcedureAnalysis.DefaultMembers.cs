using RDCore.Runtime.Execution;
using RDCore.Runtime.LanguageCore.Binding;
using RDCore.Runtime.Semantics;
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

// what compiled code does of a call of the default member of an object of a class of the workspace, which an index expression makes (MS-VBAL §5.6.13):
// `F(K)` of an object variable of the activation, `this.State(K)` of an object field of one of its records, `a(i)(K)` of an element of an array. The call is
// made as the call of a member by its name is (MemberCallOf), on an object of the class the object is declared as, or on one of a class that implements it as
// an interface, whose member implementing it is called; one of any other class is the interpreter's (CompiledCallee.DefaultOf).
internal sealed partial class ProcedureAnalysis
{
    // the default member an index expression calls, the class the object is declared as, the arguments bound for the member's parameters, and the object
    // it is called on: an object variable of the activation (Receiver), or an object field of a record or an element of an array (Held). None for anything
    // else, nor for a class of the standard library (LibraryMemberCallOf).
    private (VBTypeMemberSymbol Member, VBClassModuleSymbol Declared, ImmutableArray<BoundArgument> Arguments, int? Receiver, FieldPath? Held)? DefaultCallOf(
        BoundNode node)
    {
        switch (node)
        {
            case BoundIndex { Callee: BoundVariable variable, Index: var index }
                when ObjectSlotOf(variable, receiver: true) is { } slot
                    && variable.Variable is ITypedSymbol { ResolvedType: VBClassType { Symbol: var declared } }
                    && DefaultMemberOf(declared) is ({ } member, { } resolved) && BoundArgumentsOf(member, index.Arguments) is { } arguments:
                return (member, resolved, arguments, slot, null);

            // MS-VBAL §5.6.14: `F!Key` is `F("Key")`, the name given to the default member's first parameter. A default member that takes none is given
            // nothing, and the name indexes what it returns: no argument maps then, and that is the interpreter's (AccessThroughDictionary), as is any
            // other bang than one after an object variable (LibraryMemberCallOf).
            case BoundDictionaryAccess { Owner: BoundVariable variable, DictionaryAccess: var access }
                when ObjectSlotOf(variable, receiver: true) is { } slot
                    && variable.Variable is ITypedSymbol { ResolvedType: VBClassType { Symbol: var declared } }
                    && DefaultMemberOf(declared) is ({ } member, { } resolved) && BoundArgumentsOf(member, _evaluator.AccessedNameOf(access)) is { } named:
                return (member, resolved, named, slot, null);

            case BoundMember or BoundIndex
                when IndexedObjectOf(node) is var (path, declared, index)
                    && DefaultMemberOf(declared) is ({ } member, { } resolved) && BoundArgumentsOf(member, index.Arguments) is { } arguments:
                return (member, resolved, arguments, null, path);

            default:
                return null;
        }
    }

    // the object field of a record or the element of an array an index expression is of (`this.State(K)`, `a(i)(K)`, `this.Items(i)(K)`), the class it is
    // declared as, and the index.
    private (FieldPath Place, VBClassModuleSymbol Declared, IndexExpressionNode Index)? IndexedObjectOf(BoundNode node)
    {
        var (indexed, index) = node switch
        {
            BoundMember { IsLateBound: false, DeclaredClass: null, Member: null, Arguments: { } arguments, Access: var access } => (Bind(access), arguments),
            BoundIndex { Callee: BoundIndex or BoundMember } of => (of.Callee, of.Index),
            _ => ((BoundNode?)null, (IndexExpressionNode?)null),
        };

        return indexed is not null && ObjectFieldOf(indexed) is { } place && DeclaredTypeOf(indexed) is VBClassType { Symbol: var declared }
            ? (place, declared, index!)
            : null;
    }

    // the member a class of the workspace marks VB_UserMemId = 0, a function or a Property Get given Me, as the interpreter finds it of the object
    // (TryResolveDefaultMember), and the class as the session resolves it.
    private (VBTypeMemberSymbol Member, VBClassModuleSymbol Class)? DefaultMemberOf(VBClassModuleSymbol declared)
    {
        var resolved = VBProjectSymbol.ResolveClass(_session.Symbols.Resolver, declared) ?? declared;
        return resolved.DefaultInterfaceMembers.FirstOrDefault(candidate => candidate is VBPropertyGetMemberSymbol or VBFunctionMemberSymbol
                && candidate.TryGetProperty(SymbolProperties.UserMemId, out var userMemId) && userMemId == WellKnownDispIds.Value) is VBTypeMemberSymbol member
            && !StandardLibrary.IsLibraryMember(member) && MemberParameters.Of(member) is [{ IsImplicitMe: true }, ..]
                ? (member, resolved)
                : null;
    }

    // the arguments of the index expression, bound for the parameters of the member after Me as the binder binds the arguments of a call of it
    // (MS-VBAL §5.3.1.11).
    private ImmutableArray<BoundArgument>? BoundArgumentsOf(VBTypeMemberSymbol member, ImmutableArray<ExpressionNode> arguments)
        => ArgumentMapping.Bind(MemberParameters.Of(member).RemoveAt(0), arguments, Bind,
            argument => _evaluator.DeclaredTypeOf(_session, argument, new RuntimeEvaluationContext(_procedure.Uri)));

    // the call of the default member, made as MemberCallOf makes the call of a member by its name: on the object of an object variable, or of an object
    // field of a record or an element of an array, found where it is held.
    private CallStep? DefaultMemberCallOf(BoundNode node, int result, int offset, CallUse use, ScalarKind? resultKind)
    {
        if (DefaultCallOf(node) is not ({ } member, { } declared, var arguments, var receiver, var held))
        {
            return null;
        }

        var parameters = MemberParameters.Of(member);
        var made = CallWith(member, parameters.AsSpan()[1..], arguments, result, offset, use, resultKind, site: null, receiver, node.Expression.SourceLocation,
            defaultOf: declared);
        return made is null || held is null ? made : made with { ReceiverField = held };
    }
}
