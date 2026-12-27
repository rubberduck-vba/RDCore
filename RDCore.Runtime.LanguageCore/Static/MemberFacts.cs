using RDCore.Runtime.LanguageCore.Static.Abstract;
using RDCore.Runtime.LanguageCore.Symbols;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Semantics;

namespace RDCore.Runtime.LanguageCore.Static;

// MS-VBAL §5.3.1.7: the accessors of a property are the Property Get, Let and Set its module or its class declares of one name. MS-VBAL §5.6.2.3: the default
// member of a class is what a value of an expression of the class is read or assigned through.
internal static class MemberFacts
{
    // the accessors of the property a name or a member access is bound to, and the type its Property Let is given.
    public static ExpressionFact WithAccessors(StaticEvaluationContext context, IExpressionFactSink facts, ExpressionNode expression, ExpressionFact fact, Symbol? bound)
    {
        if (bound is not (VBTypeMemberSymbol property and IVBPropertyMemberSymbol))
        {
            return fact;
        }

        var accessors = AccessorsOf(context, facts, expression, property);
        return fact with
        {
            Accessors = Of(accessors),
            LetValueType = PropertyBinding.Bind(accessors, PropertyUse.LetTarget) is VBPropertyLetMemberSymbol { Parameters: [.., var value] }
                ? value.ResolvedType
                : null,
        };
    }

    // the default member of the class an expression is of, as the class's current composition has it (CurrentTypes): the one that is read or, where the class
    // has none, the one a Let assigns.
    public static ExpressionFact WithDefaultMember(StaticEvaluationContext context, ExpressionFact fact)
    {
        if (fact.DeclaredType is not VBClassType declaredClass || CurrentTypes.Of(context.Resolver, declaredClass) is not { } classType
            || (classType.DefaultMember ?? DefaultLetOf(context, classType)) is not { } member)
        {
            return fact;
        }

        return fact with { DefaultMember = DefaultMemberOf(context.Resolver, classType, member) };
    }

    // MS-VBAL §5.4.3.8: the Property Let of a default property that has no Property Get, where the code of the scope can reach it; null for a class whose
    // default member is read, and for one that has none.
    public static VBPropertyLetMemberSymbol? DefaultLetOf(StaticEvaluationContext context, VBClassType classType)
        => classType.DefaultMember is null && context.Scope is { } scope
            ? PropertyBinding.Assigned(ProjectVisibility.MembersSeenFrom(classType.DefaultAccessors, classType.Symbol, scope), PropertyUse.LetTarget)
                as VBPropertyLetMemberSymbol
            : null;

    // the default member of a class: what it is, the accessors of a property, the arguments a call of it must be given, and the members a library's hidden
    // one stands for, which the library states (Excel's Range._Default is Item given arguments, Value given none).
    public static DefaultMemberFact DefaultMemberOf(ISymbolResolver resolver, VBClassType classType, VBTypeMemberSymbol member)
    {
        var accessors = member is IVBPropertyMemberSymbol ? MembersOf(resolver, classType.Symbol, member.Name) : [];

        // what a value is read as through it: a property's Property Get's, whichever of its accessors stands for the property.
        var type = accessors.OfType<VBPropertyGetMemberSymbol>().FirstOrDefault()?.ResolvedType ?? member.ResolvedType;
        var (kind, isArray) = DeclaredTypeKinds.Of(type);
        return new(member.Name, ClassificationOf(member), Of(accessors), RequiredParametersOf(member))
        {
            WrittenAs = member.GetProperty(SymbolProperties.WrittenAs),
            DeclaredType = kind is null ? null : DeclaredTypeKinds.NameOf(type),
            TypeKind = kind,
            IsArray = kind is null ? null : isArray,
            IsLongPtr = DeclaredTypeKinds.IsLongPtr(type),
        };
    }

    // a member of an object is its class's, by its name; a name is what its module declares of it.
    private static Symbol[] AccessorsOf(StaticEvaluationContext context, IExpressionFactSink facts, ExpressionNode expression, VBTypeMemberSymbol property)
    {
        var ownerType = expression switch
        {
            MemberAccessExpressionNode { Owner: { } owner } => facts.TryGet(owner.Identity, out var ownerFact) ? ownerFact.DeclaredType : null,
            MemberAccessExpressionNode => context.EnclosingWithTargetType,
            _ => null,
        };

        return ownerType is VBClassType { Symbol: { } owned }
            ? MembersOf(context.Resolver, owned, property.Name)
            : [.. context.Scope.SelfAndAncestors().SelectMany(scope => scope.DeclaredAs(property.Name))
                .Where(member => member.ParentUri.AbsoluteUri == property.ParentUri.AbsoluteUri)];
    }

    private static Symbol[] MembersOf(ISymbolResolver resolver, VBClassModuleSymbol snapshot, string name)
        => [.. (VBProjectSymbol.ResolveClass(resolver, snapshot) ?? snapshot).DefaultInterfaceMembers
            .Where(member => string.Equals(member.Name, name, StringComparison.OrdinalIgnoreCase))];

    private static PropertyAccessors Of(IEnumerable<Symbol> accessors) => accessors.Aggregate(PropertyAccessors.None, (found, accessor) => found | accessor switch
    {
        VBPropertyGetMemberSymbol => PropertyAccessors.Get,
        VBPropertyLetMemberSymbol => PropertyAccessors.Let,
        VBPropertySetMemberSymbol => PropertyAccessors.Set,
        _ => PropertyAccessors.None,
    });

    private static ExpressionClassification ClassificationOf(Symbol member) => member switch
    {
        IVBPropertyMemberSymbol => ExpressionClassification.Property,
        VBFunctionMemberSymbol or VBExternalFunctionMemberSymbol => ExpressionClassification.Function,
        VBProcedureMemberSymbol or VBExternalSubMemberSymbol => ExpressionClassification.Subroutine,
        _ => ExpressionClassification.Variable,
    };

    // the parameters a call must be given, leaving out Me, the implicit first parameter of a member of a class, and the last parameter of a Property Let,
    // which is the value and no argument.
    private static int RequiredParametersOf(VBTypeMemberSymbol member)
        => MemberParameters.Of(member).Count(parameter => !parameter.IsImplicitMe
            && !parameter.IsOptional && parameter is not ParamArrayParameterSymbol) - (member is VBPropertyLetMemberSymbol ? 1 : 0);
}
