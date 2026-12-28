using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.Operators;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.Runtime.LanguageCore.Symbols;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Semantics.Flags;
using RDCore.Runtime.LanguageCore.Static.Abstract;
using RDCore.Runtime.LanguageCore.Static.Expressions;
using System.Collections.Immutable;
using RDCore.SDK.Semantics;
using RDCore.SDK;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Runtime.LanguageCore.Static;

// MS-VBAL §5.5.1.2.13, §5.5.1.1; RD-VBAL §5.5.1.1
public static class ObjectValueStaticSemantics
{
    public static StaticSemanticsEvaluationResult ValueOf(StaticEvaluationContext context, ExpressionNode expression, VBType declaredType, ValueDestination destination)
    {
        if (destination is ValueDestination.TypedValue)
        {
            MarkLetCoerced(context.Facts, expression);
        }

        if (IsNothingLiteral(expression))
        {
            return StaticSemanticsEvaluationResult.Error(VBCompileErrorInfo.For(VBCompileErrorId.InvalidUseOfObject, expression.SourceLocation,
                Exceptions.VBCompileError_NothingIsNotAValue_Verbose));
        }

        // MS-VBAL §5.6.2.1: a subroutine has no value to evaluate to (MS-VBA: "Expected Function or variable", Excel-verified).
        if (declaredType is VBVoidType)
        {
            return StaticSemanticsEvaluationResult.Error(VBCompileErrorInfo.For(VBCompileErrorId.ExpectedFunctionOrVariable, expression.SourceLocation,
                NameOf(expression) ?? string.Empty));
        }

        if (declaredType is not VBClassType declaredClass)
        {
            return StaticSemanticsEvaluationResult.Success(declaredType);
        }

        var classType = CurrentTypes.Of(context.Resolver, declaredClass);
        if (classType.DefaultMember is not { } defaultMember)
        {
            // MS-VBAL 5.5.1.1 makes it statically invalid; MS-VBA compiles it, and raises 438 when it runs - 91 when the object is Nothing (RD-VBAL 5.5.1.1).
            // The object is read for a value when it runs, as a late-bound one is.
            return StaticSemanticsEvaluationResult.Success(VBObjectType.TypeInfo);
        }

        if (MemberParameters.WithoutMe(MemberParameters.Of(defaultMember))
            .Any(parameter => !parameter.IsOptional && parameter is not ParamArrayParameterSymbol))
        {
            return StaticSemanticsEvaluationResult.Error(VBCompileErrorInfo.For(VBCompileErrorId.ArgumentNotOptional, expression.SourceLocation,
                string.Format(Exceptions.VBCompileError_DefaultMemberTakesArguments_Verbose, classType.Name, defaultMember.Name)));
        }

        if (defaultMember.ResolvedType is VBClassType or VBObjectType)
        {
            return destination switch
            {
                ValueDestination.TypedValue => StaticSemanticsEvaluationResult.Error(VBCompileErrorInfo.For(VBCompileErrorId.TypeMismatch,
                    expression.SourceLocation,
                    string.Format(Exceptions.VBCompileError_DefaultMemberReturnsAnObject_Verbose, classType.Name, defaultMember.Name))),
                // parentheses read the default member once: what it returns is the object it is declared as.
                ValueDestination.SimpleDataValue => StaticSemanticsEvaluationResult.Success(defaultMember.ResolvedType),
                _ => StaticSemanticsEvaluationResult.Success(VBObjectType.TypeInfo),
            };
        }

        return StaticSemanticsEvaluationResult.Success(defaultMember.ResolvedType);
    }

    // MS-VBAL §5.5.1.1: the expression's value is taken and Let-coerced to a declared type.
    public static void MarkLetCoerced(IExpressionFactSink? facts, ExpressionNode expression)
    {
        if (facts is not null && facts.TryGet(expression.Identity, out var fact) && !fact.IsLetCoerced)
        {
            facts.Record(fact with { IsLetCoerced = true });
        }
    }

    public static ValueDestination? DestinationOf(VBParameterSymbol parameter)
    {
        if (parameter is ParamArrayParameterSymbol)
        {
            return null;
        }

        if (parameter.TryGetProperty(SymbolProperties.ValueDestination, out var destination))
        {
            return destination;
        }

        return IsValueType(parameter.ResolvedType) ? ValueDestination.TypedValue : null;
    }

    public static bool IsValueType(VBType type) => type is INumericType or VBStringType or VBBooleanType or VBDateType or VBEnumType
        || ExpressionStaticSemanticsEvaluator.AsOperand(type) is INumericType;

    // MS-VBAL §5.3.1.11
    public static VBCompileErrorInfo? ArgumentsError(StaticEvaluationContext context, ImmutableArray<VBParameterSymbol> parameters, IEnumerable<ExpressionNode> arguments)
    {
        var own = MemberParameters.WithoutMe(parameters);
        var position = 0;
        foreach (var argument in arguments)
        {
            VBParameterSymbol? parameter;
            ExpressionNode value;
            if (argument is NamedArgumentNode named)
            {
                parameter = own.FirstOrDefault(candidate => string.Equals(candidate.Name, named.Name, StringComparison.OrdinalIgnoreCase));
                value = named.Value;
            }
            else
            {
                parameter = position < own.Length ? own[position] : null;
                value = argument;
                if (parameter is not ParamArrayParameterSymbol)
                {
                    position++;
                }
            }

            if (parameter is null || value is MissingArgumentNode || DestinationOf(parameter) is not { } destination)
            {
                continue;
            }

            // ByVal says how the argument is passed; the argument is the expression it is written before. The call evaluated it already, and recorded what
            // it binds to: this only asks its type again, and records nothing over it.
            var passed = value is ByValArgumentExpressionNode byVal ? byVal.Operand : value;
            var argumentType = ExpressionStaticSemanticsEvaluator.Evaluate(Unrecorded(context), passed);
            if (argumentType is not { IsSuccess: true, Result: { } type })
            {
                continue;
            }

            if (destination is ValueDestination.StringOrVariable)
            {
                if (StringOrVariableError(context, passed, type) is { } notAStringOrAVariable)
                {
                    return notAStringOrAVariable;
                }

                continue;
            }

            // MS-VBAL §5.3.1.11: a variable of the parameter's own type, given to a ByRef parameter, is passed by reference; its value is not taken.
            var byReference = value is not ByValArgumentExpressionNode && parameter.ParameterKind is ParameterKind.ImplicitByRef or ParameterKind.ExplicitByRef
                && passed is not VBUnaryOperatorExpressionNode { Token: OperatorSymbolNames.UnaryLetCoerceOp } && DenotesAVariable(context, passed)
                && (type.Equals(parameter.ResolvedType) || string.Equals(type.Name, parameter.ResolvedType.Name, StringComparison.OrdinalIgnoreCase));
            if (ValueOf(byReference ? context with { Facts = null } : context, passed, type, destination) is { IsError: true } refused)
            {
                return refused.ErrorInfo as VBCompileErrorInfo;
            }
        }

        return null;
    }

    public static VBCompileErrorInfo? NotAValueArgumentError(
        StaticEvaluationContext context, ExpressionNode callee, ImmutableArray<ExpressionNode> arguments, ExpressionNode argument, VBCompileErrorInfo? error)
    {
        var value = argument switch
        {
            NamedArgumentNode named => named.Value,
            ByValArgumentExpressionNode byVal => byVal.Operand,
            _ => argument,
        };

        if (!NameClassificationStaticSemantics.IsNotAValue(value, error) || ParametersOfCallee(context, callee) is not { } parameters)
        {
            return null;
        }

        var own = MemberParameters.WithoutMe(parameters);
        var position = arguments.IndexOf(argument);
        var parameter = argument is NamedArgumentNode { Name: var name }
            ? own.FirstOrDefault(candidate => string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase))
            : position >= 0 && position < own.Length ? own[position] : null;

        return parameter is not null && DestinationOf(parameter) is ValueDestination.StringOrVariable
            ? VBCompileErrorInfo.For(VBCompileErrorId.VariableRequired, value.SourceLocation,
                string.Format(Exceptions.VBCompileError_NameIsNoVariable_Verbose, NameClassificationStaticSemantics.NameOf(value), error!.Verbose))
            : null;
    }

    // Len and LenB: "any valid string expression, or any valid variable name" (MS-VBAL §6.1.2.11.1.22). A value that is a String or a Variant is a string
    // expression, and so is one MS-VBA reads as one when it runs (an object, a record); a value of any other declared type must be a variable, whose size is
    // measured. An object stands for its default member's value, which is no variable: MS-VBA refuses it unless that value is a String or a Variant.
    private static VBCompileErrorInfo? StringOrVariableError(StaticEvaluationContext context, ExpressionNode expression, VBType type)
    {
        if (ValueOf(context, expression, type, ValueDestination.AnyValue) is { IsError: true } refused)
        {
            return refused.ErrorInfo as VBCompileErrorInfo;
        }

        // vb6.exe reads an object as its default member's value, taken as a Variant: Len(o) of a default Long 42 is 2 (RD-VBAL: "VB6 differs from MS-VBA").
        // MS-VBA refuses it, as Excel reports. A default that returns an object is refused by MS-VBA too, and in a VB6 project, which has no vb6.exe
        // measurement that differs.
        if (type is VBClassType declaredClass
            && CurrentTypes.Of(context.Resolver, declaredClass) is { DefaultMember: { } defaultMember } classType)
        {
            var returnsAnObject = defaultMember.ResolvedType is VBClassType or VBObjectType;
            return !returnsAnObject && (IsReadAsAString(defaultMember.ResolvedType) || context.IsVB6)
                ? null
                : VBCompileErrorInfo.For(VBCompileErrorId.VariableRequired, expression.SourceLocation,
                    string.Format(Exceptions.VBCompileError_LenOfADefaultMemberValue_Verbose, classType.Name, defaultMember.Name, defaultMember.ResolvedType.Name));
        }

        return type is VBClassType || IsReadAsAString(type) || DenotesAVariable(context, expression)
            ? null
            : VBCompileErrorInfo.For(VBCompileErrorId.VariableRequired, expression.SourceLocation,
                string.Format(Exceptions.VBCompileError_LenOfAValue_Verbose, type.Name));
    }

    // what Len reads as a string expression when it runs, as MS-VBA has it (recorded in Excel): a String, a Variant, a late-bound object, a record.
    private static bool IsReadAsAString(VBType type)
        => type is VBStringType or VBFixedStringType or VBVariantType or VBObjectType or VBUserDefinedType or VBUnknownType or VBNullType or VBEmptyType;

    // MS-VBAL §5.6: an expression classified as a variable - a variable or a parameter by its name, qualified by its module or not, a field of a record or a
    // public variable of a class, an element of an array. A constant, a call, a property, a literal and an operator's result are values. MS-VBA takes a
    // variable in parentheses as the variable, for Len (recorded in Excel).
    private static bool DenotesAVariable(StaticEvaluationContext context, ExpressionNode expression) => expression switch
    {
        VBUnaryOperatorExpressionNode { Token: OperatorSymbolNames.UnaryLetCoerceOp } parenthesized => DenotesAVariable(context, parenthesized.Operand),
        SimpleNameExpressionNode name => IsAVariable(context.Resolver.ResolveValue(name, ScopeKind.Local, context.Scope.Uri).Symbol),
        MemberAccessExpressionNode { Owner: { } owner } access when context.NamespaceOf(owner) is { } qualifier
            => IsAVariable(context.Resolver.ResolveMember(qualifier, access.Member, context.Scope.Uri).Symbol),
        MemberAccessExpressionNode { Owner: { } owner } access => ExpressionStaticSemanticsEvaluator.Evaluate(Unrecorded(context), owner) switch
        {
            { IsSuccess: true, Result: VBUserDefinedType } => true,
            { IsSuccess: true, Result: VBClassType declared } => CurrentTypes.Of(context.Resolver, declared).Members.FirstOrDefault(member
                => member.Name.Equals(access.Member.IdentifierName, StringComparison.OrdinalIgnoreCase)) is { Kind: SymbolKindExt.Variable or SymbolKindExt.Field },
            _ => false,
        },
        IndexExpressionNode { Callee: var callee } => ExpressionStaticSemanticsEvaluator.Evaluate(Unrecorded(context), callee) is { IsSuccess: true, Result: VBArrayType },
        _ => false,
    };

    internal static bool IsAVariable(Symbol? symbol) => symbol is { Kind: SymbolKindExt.Variable or SymbolKindExt.Field } or VBParameterSymbol;

    public static ImmutableArray<VBParameterSymbol>? ParametersOfCallee(StaticEvaluationContext context, ExpressionNode callee)
        => MemberOfCallee(context, callee) is { } member ? MemberParameters.Of(member) : null;

    public static VBTypeMemberSymbol? MemberOfCallee(StaticEvaluationContext context, ExpressionNode callee)
    {
        var symbol = callee switch
        {
            SimpleNameExpressionNode name => context.Resolver.ResolveValue(name, ScopeKind.Local, context.Scope.Uri).Symbol,
            MemberAccessExpressionNode { Owner: { } owner } access when context.NamespaceOf(owner) is { } qualifier
                => context.Resolver.ResolveMember(qualifier, access.Member, context.Scope.Uri).Symbol,
            MemberAccessExpressionNode { Owner: { } owner } access when ExpressionStaticSemanticsEvaluator.Evaluate(Unrecorded(context), owner) is { IsSuccess: true, Result: VBClassType classType }
                => CalledMemberOf(context, classType, access),
            // a member of the target of the enclosing With block (MS-VBAL §5.6.15).
            MemberAccessExpressionNode { Owner: null } access when context.EnclosingWithTargetType is VBClassType classType => CalledMemberOf(context, classType, access),
            _ => null,
        };

        // a name bound in a module or a procedure is called only when it is a procedure; a variable, field or constant of it is indexed. A member of an
        // object is asked for its arguments whatever it is (MS-VBA: "Wrong number of arguments or invalid property assignment", Excel-verified). A Property
        // Let or Set is not called: an assignment invokes it, with the value as its last argument (MS-VBAL §5.4.3.8), as CalledMemberOf has it of a class's.
        return symbol is (VBReturningMemberSymbol or VBProcedureMemberSymbol) and not (VBPropertyLetMemberSymbol or VBPropertySetMemberSymbol)
            && (callee is MemberAccessExpressionNode || ExpressionStaticSemanticsEvaluator.IsProcedure(symbol))
            ? (VBTypeMemberSymbol)symbol : null;
    }

    public static VBTypeMemberSymbol? DesignerControlOf(StaticEvaluationContext context, ExpressionNode target)
    {
        var symbol = target switch
        {
            SimpleNameExpressionNode name => context.Resolver.ResolveValue(name, ScopeKind.Local, context.Scope.Uri).Symbol,
            MemberAccessExpressionNode { Owner: { } owner } access when context.NamespaceOf(owner) is { } qualifier
                => context.Resolver.ResolveMember(qualifier, access.Member, context.Scope.Uri).Symbol,
            MemberAccessExpressionNode { Owner: { } owner } access when ExpressionStaticSemanticsEvaluator.Evaluate(Unrecorded(context), owner) is { IsSuccess: true, Result: VBClassType classType }
                => MemberNamed(classType, access),
            MemberAccessExpressionNode { Owner: null } access when context.EnclosingWithTargetType is VBClassType classType => MemberNamed(classType, access),
            _ => null,
        };

        VBTypeMemberSymbol? MemberNamed(VBClassType classType, MemberAccessExpressionNode access)
            => (VBProjectSymbol.ResolveClass(context.Resolver, classType.Symbol) ?? classType.Symbol).DefaultInterfaceMembers.FirstOrDefault(member
                => string.Equals(member.Name, access.Member.IdentifierName, StringComparison.OrdinalIgnoreCase));

        return symbol is VBTypeMemberSymbol member && member.GetProperty(SymbolProperties.DesignerControl) ? member : null;
    }

    // the member of a class a call or a read of the name invokes, as the class is declared now: a Sub, a Function or a Property Get - not a Property Let or
    // Set of the same name, which an assignment invokes. The members are those a read of the name is typed by, a document module's host's class's among them.
    private static VBTypeMemberSymbol? CalledMemberOf(StaticEvaluationContext context, VBClassType classType, MemberAccessExpressionNode access)
        => MemberAccessExpressionStaticSemantics.ValueMemberOf(context, classType, access.Member.IdentifierName)
            is (VBReturningMemberSymbol or VBProcedureMemberSymbol) and not (VBPropertyLetMemberSymbol or VBPropertySetMemberSymbol) and var called
            ? called
            : null;

    // MS-VBAL §5.6.13: a Function or Property Get that declares no parameters, which an argument list does not call: it is called with none, and the
    // arguments apply to what it returns.
    public static bool ReturnsWhatArgumentsApplyTo(VBTypeMemberSymbol member)
        => member is VBFunctionMemberSymbol or VBPropertyGetMemberSymbol && MemberParameters.WithoutMe(MemberParameters.Of(member)).IsEmpty;

    // the parameters the arguments of a call of a member are given to, in order: its own, without the implicit Me of a member of a class.
    internal static IReadOnlyList<VBParameterSymbol> ArgumentParametersOf(VBTypeMemberSymbol member)
        => MemberParameters.WithoutMe(MemberParameters.Of(member));

    // the name a subroutine is written by, for the message of the error.
    private static string? NameOf(ExpressionNode expression) => expression switch
    {
        SimpleNameExpressionNode name => name.IdentifierName,
        MemberAccessExpressionNode access => access.Member.IdentifierName,
        IndexExpressionNode index => NameOf(index.Callee),
        _ => null,
    };

    // the same context, with nothing recording what an expression evaluated again binds to.
    private static StaticEvaluationContext Unrecorded(StaticEvaluationContext context) => context with { Facts = null, Bindings = null };

    private static bool IsNothingLiteral(ExpressionNode expression)
        => expression is LiteralExpressionNode { StaticValue: VBNothingValue };
}
