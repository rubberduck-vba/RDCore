using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.Runtime.LanguageCore.Static.Abstract;
using System.Collections.Immutable;
using RDCore.SDK.Semantics;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.Runtime.LanguageCore.Symbols;

namespace RDCore.Runtime.LanguageCore.Static.Expressions;

// MS-VBAL §5.6
public sealed record class MemberAccessExpressionStaticSemantics : IStaticSemantics
{
    private static readonly Lazy<MemberAccessExpressionStaticSemantics> _instance = new(() => new(), LazyThreadSafetyMode.PublicationOnly);

    public static MemberAccessExpressionStaticSemantics Instance => _instance.Value;

    // MS-VBAL §5.6.15
    // members are read from the declaration by identity, not from the type's snapshot: a class typed after itself cannot carry a complete one.
    public StaticSemanticsEvaluationResult DetermineDeclaredType(StaticEvaluationContext context, ExpressionNode expression, params VBType[] operandDeclaredTypes)
    {
        if (expression is not MemberAccessExpressionNode memberAccess)
        {
            throw new ArgumentException($"Expected a {nameof(MemberAccessExpressionNode)}.", nameof(expression));
        }

        var owner = operandDeclaredTypes[(int)InputIndex.MemberAccessOwner];
        if (owner is VBVariantType or VBObjectType)
        {
            // late-bound: static semantics cannot know what the run-time object actually supports.
            // Recording that fact is a semantic-analysis concern (RD-VBAL §5.0.3), not this result.
            return StaticSemanticsEvaluationResult.Success(VBVariantType.TypeInfo);
        }

        if (owner is not IVBMemberOwnerType ownerType)
        {
            // a number, a String, a Boolean or a Date has no members, nor does an array, fixed-size or resizable, read or assigned: MS-VBA refuses a member of one at
            // compile time (observed in Excel). Any other type that is not known to own members is deferred, not an error.
            return owner is VBNumericType or VBStringType or VBBooleanType or VBDateType or VBArrayType
                ? StaticSemanticsEvaluationResult.Error(VBCompileErrorInfo.For(VBCompileErrorId.InvalidQualifier, expression.SourceLocation,
                    memberAccess.Member.IdentifierName))
                : StaticSemanticsEvaluationResult.Success(VBUnknownType.TypeInfo);
        }

        var memberName = memberAccess.Member.IdentifierName;
        var found = ValueMemberOf(context, ownerType, memberName);
        if (found is not null)
        {
            return StaticSemanticsEvaluationResult.Success(found.ResolvedType);
        }

        // an extensible class can have members its declaration does not: a library's, whose host adds members to its objects (`Excel.Application.XLookup`,
        // and MS-VBA compiles `Err.Nope` and `c.Nope` of a Collection, raising 438 at run time), or a class module with Attribute VB_Extensible. Any other
        // class module of the workspace is a closed set of members the declaration pass saw in full, as a UDT or an Enum is, and MS-VBA rejects an unknown
        // member of it at compile time (Excel-verified). A document module extends its host's class (VB_Extensible, MS-VBAL §4.2.1) but adds nothing at
        // run time: when the project references the host's library, its own members and that class's are a closed set too, and MS-VBA rejects `Me.Stack` in
        // a worksheet's or a workbook's module at compile time (Excel-verified). Without that library, the host's members are not known, and none is refused.
        return owner is VBClassType classType && IsExtensible(context, classType)
            ? StaticSemanticsEvaluationResult.Success(VBUnknownType.TypeInfo)
            : StaticSemanticsEvaluationResult.Error(VBCompileErrorInfo.For(VBCompileErrorId.MethodOrDataMemberNotFound, expression.SourceLocation, memberName));
    }

    // MS-VBAL §5.6.2.1: the member a member access is evaluated as a data value through.
    internal static VBTypeMemberSymbol? ValueMemberOf(StaticEvaluationContext context, IVBMemberOwnerType ownerType, string memberName)
        => PropertyBinding.Bind(MembersNamed(context, ownerType, memberName), PropertyUse.Read);

    // the members of the owner's type that a name stands for. In a With block of the module's base class, where the class has none, it is the member its
    // name qualifies: a control of the module's designer.
    internal static IEnumerable<VBTypeMemberSymbol> MembersNamed(StaticEvaluationContext context, IVBMemberOwnerType ownerType, string memberName)
    {
        VBTypeMemberSymbol[] named = [.. CurrentMembersOf(context, ownerType)
            .Where(candidate => string.Equals(candidate.Name, memberName, StringComparison.OrdinalIgnoreCase))];
        return named.Length == 0 && ownerType is VBClassType classType
            && context.Resolver.ResolveMember(classType.Symbol, memberName, context.Scope.Uri).Symbol is VBTypeMemberSymbol control
                ? [control]
                : named;
    }

    // whether a class can have members its declaration does not, as its declaration is now: one that says it is extensible (SymbolProperties.Extensible),
    // but a document module only while its host's class is not known.
    private static bool IsExtensible(StaticEvaluationContext context, VBClassType classType)
    {
        var current = VBProjectSymbol.ResolveClass(context.Resolver, classType.Symbol) ?? classType.Symbol;
        return current.IsDocument
            ? VBProjectSymbol.ResolveHostClass(context.Resolver, current) is null
            : current.GetProperty(SymbolProperties.Extensible);
    }

    // A declared type carries the members its declaration had when the type was built, and a class whose
    // member is typed as the class itself - or two classes typed after each other - cannot be built by
    // value at all: some members of that snapshot hold types that were not bound yet. The declaration is
    // the source of truth, so the members are read from it, by the type's own identity, through the
    // resolver; the snapshot is what remains only when the declaration cannot be found. A document module's
    // members are its host's class's too (VBProjectSymbol.InterfaceMembersOf). A Friend member is not among those code of another project sees.
    internal static ImmutableArray<VBTypeMemberSymbol> CurrentMembersOf(StaticEvaluationContext context, IVBMemberOwnerType ownerType)
        => ownerType switch
        {
            VBClassType classType when VBProjectSymbol.ResolveClass(context.Resolver, classType.Symbol) is { } current
                => [.. ProjectVisibility.MembersSeenFrom(
                    current.HostClass is null ? current.DefaultInterfaceMembers : VBProjectSymbol.InterfaceMembersOf(context.Resolver, current),
                    current, context.Scope)],
            VBClassType { Symbol: { } snapshot, Members.IsDefault: false } classType
                => [.. ProjectVisibility.MembersSeenFrom(classType.Members, snapshot, context.Scope)],
            VBUserDefinedType udtType when context.Resolver.ResolveType(udtType.Symbol.Name, ScopeKind.Global, udtType.Symbol.ParentUri).Symbol
                is VBUserDefinedTypeMemberSymbol current => current.Members,
            _ => ownerType.Members,
        };
}
