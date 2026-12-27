using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Semantics.Flags;
using RDCore.Runtime.LanguageCore.Refactoring;
using RDCore.Runtime.LanguageCore.Static.Abstract;
using RDCore.SDK.Semantics;
using RDCore.SDK.Workspace.Forms;

namespace RDCore.Runtime.LanguageCore.Static;

// MS-VBAL §5.6.1
internal static class ExpressionFactDescriber
{
    public static ExpressionFact Describe(
        StaticEvaluationContext context, IExpressionFactSink facts, ExpressionNode expression, StaticSemanticsEvaluationResult result)
        => MemberFacts.WithDefaultMember(context, DescribeExpression(context, facts, expression, result));

    private static ExpressionFact DescribeExpression(
        StaticEvaluationContext context, IExpressionFactSink facts, ExpressionNode expression, StaticSemanticsEvaluationResult result)
    {
        var type = result.IsError ? null : result.Result;
        var error = result.IsError ? result.ErrorInfo : null;

        switch (expression)
        {
            case LiteralExpressionNode:
                return new(expression.Identity, expression.SourceLocation, type, ExpressionClassification.Value, null, ValueExpressionSemanticFlags.Literal,
                    error);

            case SimpleNameExpressionNode name:
            {
                var symbol = context.Resolver.ResolveValue(name, ScopeKind.Local, context.Scope.Uri).Symbol;
                return symbol is null
                    ? new(expression.Identity, expression.SourceLocation, type, ExpressionClassification.Unknown, null, 0, error)
                    : MemberFacts.WithAccessors(context, facts, expression, new(expression.Identity, expression.SourceLocation, type, ClassificationOf(symbol),
                        symbol.SemanticId, FlagsOf(symbol, name.IdentifierName) | BindingFlagsOf(symbol), error)
                    {
                        ConstantValue = ConstantBindings.Of(context, symbol),
                        StringForm = symbol.GetProperty(SymbolProperties.StringForm),
                    }, symbol);
            }

            case NewExpressionNode:
            {
                var created = BoundClassOf(type);
                return new(expression.Identity, expression.SourceLocation, type, ExpressionClassification.Value, created?.SemanticId, BindingFlagsOf(created),
                    error);
            }

            case MemberAccessExpressionNode access:
                return DescribeMember(context, facts, access.Owner, access.Member, type, expression, 0, error);

            case DictionaryAccessExpressionNode dictionary:
                return DescribeMember(
                    context, facts, dictionary.Owner, dictionary.Member, type, expression, ValueExpressionSemanticFlags.DictionaryAccess, error);

            case IndexExpressionNode index:
                return DescribeIndex(context, facts, index, type, error);

            default:
                return new(expression.Identity, expression.SourceLocation, type, ExpressionClassification.Value, null, 0, error);
        }
    }

    private static ExpressionFact DescribeIndex(
        StaticEvaluationContext context, IExpressionFactSink facts, IndexExpressionNode index, VBType? type, VBCompileErrorInfo? error)
    {
        ExpressionFact Fact(Symbol? binding, ValueExpressionSemanticFlags flags)
            => new(index.Identity, index.SourceLocation, type, ExpressionClassification.Value, binding?.SemanticId, flags | BindingFlagsOf(binding), error);

        if (ExpressionStaticSemanticsEvaluator.ProcedureNamedBy(context, index.Callee) is { } procedure)
        {
            return Fact(procedure, ValueExpressionSemanticFlags.ProcedureCall) with
            {
                Creates = ObjectCreationFacts.Of(context, index, procedure),
            };
        }

        // an object that is indexed is a call of its default member, and an object of no particular class has one that is found out when it runs.
        if (facts.TryGet(index.Callee.Identity, out var callee) && callee.DeclaredType is { } calleeType)
        {
            if (calleeType is VBClassType declaredClass && CurrentTypes.Of(context.Resolver, declaredClass) is { } classType)
            {
                if (classType.DefaultMember is { } defaultMember)
                {
                    return Fact(defaultMember, ValueExpressionSemanticFlags.DefaultMember | ValueExpressionSemanticFlags.ProcedureCall);
                }

                // a default property that has no Property Get is called by the Let that assigns it, and by nothing else.
                if (ReferenceEquals(context.LetTarget, index) && MemberFacts.DefaultLetOf(context, classType) is { } defaultLet)
                {
                    return Fact(defaultLet, ValueExpressionSemanticFlags.DefaultMember | ValueExpressionSemanticFlags.ProcedureCall) with
                    {
                        Accessors = PropertyAccessors.Let,
                    };
                }
            }

            if (calleeType is VBVariantType or VBObjectType)
            {
                return Fact(null, ValueExpressionSemanticFlags.LateBound | ValueExpressionSemanticFlags.ProcedureCall);
            }
        }

        return Fact(null, 0);
    }

    private static ExpressionFact DescribeMember(
        StaticEvaluationContext context, IExpressionFactSink facts, ExpressionNode? owner, SimpleNameExpressionNode written, VBType? type,
        ExpressionNode expression, ValueExpressionSemanticFlags kind, VBCompileErrorInfo? error)
    {
        var memberName = written.IdentifierName;

        ExpressionFact Fact(ExpressionClassification classification, Symbol? binding, ValueExpressionSemanticFlags flags)
            => MemberFacts.WithAccessors(context, facts, expression,
                new(expression.Identity, expression.SourceLocation, type, classification, binding?.SemanticId, flags | BindingFlagsOf(binding), error)
                {
                    ConstantValue = ConstantBindings.Of(context, binding),
                    StringForm = binding?.GetProperty(SymbolProperties.StringForm),
                }, binding);

        // an access with no owner is relative to the object of the enclosing With block.
        var flags = kind | (owner is null ? ValueExpressionSemanticFlags.WithBlockRelative : 0);
        var isKey = expression is DictionaryAccessExpressionNode;

        // MS-VBAL §5.6.12: the member of a project or of a procedural module is looked up in it.
        if (!isKey && owner is not null && context.NamespaceOf(owner) is { } qualifier)
        {
            // a member written with a type character is looked for as written first: Strings.Left$ is not Strings.Left.
            var member = context.Resolver.ResolveMember(qualifier, written, context.Scope.Uri).Symbol;
            return member is null
                ? Fact(ExpressionClassification.Unknown, null, flags)
                : Fact(ClassificationOf(member), member, flags | FlagsOf(member, memberName));
        }

        var ownerType = owner is null
            ? context.EnclosingWithTargetType
            : facts.TryGet(owner.Identity, out var ownerFact) ? ownerFact.DeclaredType : null;

        // the members of the owner's type as the composition has it now, as the member access itself reads them. A key is no member of the owner
        // (MS-VBAL §5.6.14).
        Symbol? found = isKey ? ControlOf(context, facts, expression, ownerType, memberName)
            : ownerType is IVBMemberOwnerType memberOwner ? Expressions.MemberAccessExpressionStaticSemantics.ValueMemberOf(context, memberOwner, memberName)
            : null;
        if (found is not null)
        {
            return Fact(ClassificationOf(found), found, flags | FlagsOf(found, memberName));
        }

        // a member the declared type of the owner does not say it has: the owner is not known to have it, or is not known at all.
        return ownerType is VBVariantType or VBObjectType or VBUnknownType
            ? Fact(ExpressionClassification.UnboundMember, null, flags | ValueExpressionSemanticFlags.LateBound)
            : Fact(ExpressionClassification.Unknown, null, flags);
    }

    // the control a key names. A library that does not say which member gives a form's controls leaves a form's default member unmarked: a key given to the
    // form itself is its control's name all the same.
    private static Symbol? ControlOf(StaticEvaluationContext context, IExpressionFactSink facts, ExpressionNode key, VBType? ownerType, string name)
    {
        var keys = new ControlKeys(context, expression => facts.TryGet(expression.Identity, out var fact) ? fact : null, _ => null);
        return keys.Of(key).Control
            ?? (ownerType is VBClassType form && CurrentTypes.Of(context.Resolver, form).DefaultMember is var given && (given is null || FormObject.IsDeclaredBy(given))
                ? Expressions.MemberAccessExpressionStaticSemantics.MembersNamed(context, form, name).FirstOrDefault(ControlKeys.IsControl)
                : null);
    }

    private static Symbol? BoundClassOf(VBType? type) => type is VBClassType classType ? classType.Symbol : null;

    // Get, Let and Set are the one property; Function and Sub are what they are written as.
    internal static ExpressionClassification ClassificationOf(Symbol symbol) => symbol switch
    {
        VBPropertyGetMemberSymbol or VBPropertyLetMemberSymbol or VBPropertySetMemberSymbol => ExpressionClassification.Property,
        VBFunctionMemberSymbol or VBExternalFunctionMemberSymbol => ExpressionClassification.Function,
        VBProcedureMemberSymbol or VBExternalSubMemberSymbol => ExpressionClassification.Subroutine,
        VBConstantMemberSymbol or VBLocalConstantSymbol or VBEnumConstMemberSymbol => ExpressionClassification.Constant,
        VBModuleSymbol or VBProjectSymbol => ExpressionClassification.Namespace,
        VBUserDefinedTypeMemberSymbol or VBEnumMemberSymbol => ExpressionClassification.Type,
        ITypedSymbol => ExpressionClassification.Variable,
        _ => ExpressionClassification.Unknown,
    };

    // a name of a procedure written as it is called is a call, whether or not it has an argument list; and a name is written as it is declared, or not.
    private static ValueExpressionSemanticFlags FlagsOf(Symbol symbol, string written)
    {
        var flags = symbol is VBFunctionMemberSymbol or VBPropertyGetMemberSymbol or VBExternalFunctionMemberSymbol
            ? ValueExpressionSemanticFlags.ProcedureCall
            : 0;

        return string.Equals(symbol.Name, written, StringComparison.Ordinal) ? flags : flags | ValueExpressionSemanticFlags.CaseMismatch;
    }

    // MS-VBAL §4.1: what a library the project references declares (the standard library, a type library, another project) is not a module of the project.
    // A form's control is declared by the form's designer, not by its code. An addition is a member RD-VBA adds to a library's class, or to a form of it.
    internal static ValueExpressionSemanticFlags BindingFlagsOf(Symbol? binding)
        => (binding?.GetProperty(SymbolProperties.Library) is not null ? ValueExpressionSemanticFlags.BoundToLibrary : 0)
            | (binding is not null && binding.GetProperty(SymbolProperties.DesignerControl) ? ValueExpressionSemanticFlags.BoundToDesignerControl : 0)
            | (binding is not null && binding.GetProperty(SymbolProperties.LibraryAddition) ? ValueExpressionSemanticFlags.BoundToLibraryAddition : 0);
}
