using RDCore.SDK.Model;
using RDCore.SDK.Semantics;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.Operators;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.Runtime.LanguageCore.Static.Abstract;
using System.Collections.Immutable;
using RDCore.SDK;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Runtime.LanguageCore.Static;

// MS-VBAL §5.6.13.1, §5.3.1.11, §5.6.13
internal static class ArgumentListStaticSemantics
{
    public static VBCompileErrorInfo? Error(
        StaticEvaluationContext context, ExpressionNode call, VBTypeMemberSymbol procedure, ImmutableArray<VBParameterSymbol> parameters,
        ImmutableArray<ExpressionNode> arguments)
    {
        var own = MemberParameters.WithoutMe(parameters);

        // `F()` is written with an empty argument list, which is not an argument: it is the call itself.
        var written = arguments.IsDefault || arguments is [MissingArgumentNode] ? [] : arguments;
        if (own.IsEmpty && !written.IsEmpty && procedure is VBReturningMemberSymbol { ResolvedType: VBVariantType or VBObjectType or VBClassType or VBUnknownType })
        {
            return null;
        }

        var hasParamArray = own.Any(parameter => parameter is ParamArrayParameterSymbol);
        var given = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var position = 0;
        foreach (var argument in written)
        {
            if (SubroutineGiven(context, argument is NamedArgumentNode { Value: var value } ? value : argument) is { } subroutine)
            {
                return subroutine;
            }

            if (argument is NamedArgumentNode named)
            {
                if (own.IsEmpty)
                {
                    return VBCompileErrorInfo.For(VBCompileErrorId.WrongNumberOfArgumentsOrInvalidPropertyAssignment, named.SourceLocation, procedure.Name);
                }

                var parameter = own.FirstOrDefault(candidate => candidate is not ParamArrayParameterSymbol
                    && string.Equals(candidate.Name, named.Name, StringComparison.OrdinalIgnoreCase));
                if (parameter is null)
                {
                    return VBCompileErrorInfo.For(VBCompileErrorId.NamedArgumentNotFound, named.SourceLocation, named.Name);
                }

                if (!given.Add(parameter.Name))
                {
                    return VBCompileErrorInfo.For(VBCompileErrorId.NamedArgumentAlreadySpecified, named.SourceLocation, named.Name);
                }

                if ((AnyError(context, procedure, parameter, named.Value) ?? RecordError(context, procedure, parameter, named.Value)
                    ?? ArrayError(context, procedure, parameter, named.Value) ?? ByRefError(context, procedure, parameter, named.Value)
                    ?? ValueError(context, procedure, parameter, named.Value)) is { } namedByRef)
                {
                    return namedByRef;
                }

                RecordClassArgument(context, procedure, parameter, named.Value);
                continue;
            }

            if (position >= own.Length || own[position] is ParamArrayParameterSymbol)
            {
                // what a ParamArray collects is any number of arguments.
                if (!hasParamArray)
                {
                    return VBCompileErrorInfo.For(VBCompileErrorId.WrongNumberOfArgumentsOrInvalidPropertyAssignment, argument.SourceLocation, procedure.Name);
                }

                if (RecordError(context, procedure, own[^1], argument) is { } collected)
                {
                    return collected;
                }

                continue;
            }

            // an argument left out (`F(, 2)`) gives its parameter nothing.
            if (argument is not MissingArgumentNode)
            {
                given.Add(own[position].Name);
                if ((AnyError(context, procedure, own[position], argument) ?? RecordError(context, procedure, own[position], argument)
                    ?? ArrayError(context, procedure, own[position], argument) ?? ByRefError(context, procedure, own[position], argument)
                    ?? ValueError(context, procedure, own[position], argument)) is { } byRef)
                {
                    return byRef;
                }

                RecordClassArgument(context, procedure, own[position], argument);
            }

            position++;
        }

        return own.FirstOrDefault(parameter => !parameter.IsOptional && parameter is not ParamArrayParameterSymbol && !given.Contains(parameter.Name)) is { } missing
            ? VBCompileErrorInfo.For(VBCompileErrorId.ArgumentNotOptional, call.SourceLocation, missing.Name)
            : null;
    }

    // an `As Any` parameter - of a Declare, or of a library member (VarPtr) - takes a variable of any type but an array; an element of one it takes. A
    // parameter of another procedure that has no declared type is one whose type is not resolved, and is not this. `a()` is the array itself, as `a` is
    // (MS-VBAL §5.6.13.1; MS-VBA: "Type mismatch" for both). To a Declare, MS-VBA refuses an array however it is given (observed in Excel): see
    // ArrayToDeclareError. A library member is refused one by its bare name only.
    private static VBCompileErrorInfo? AnyError(StaticEvaluationContext context, VBTypeMemberSymbol procedure, VBParameterSymbol parameter, ExpressionNode argument)
    {
        if (parameter.ResolvedType is not VBUnknownType || parameter is ParamArrayParameterSymbol)
        {
            return null;
        }

        if (procedure is VBExternalFunctionMemberSymbol or VBExternalSubMemberSymbol)
        {
            return ArrayToDeclareError(context, argument);
        }

        if (argument is IndexExpressionNode { Callee: SimpleNameExpressionNode } emptyList && IndexExpressionNode.IsEmptyArgumentList(emptyList.Arguments))
        {
            argument = emptyList.Callee;
        }

        if (procedure.GetProperty(SymbolProperties.ExternalTarget) is null
            || argument is not SimpleNameExpressionNode name
            || context.Resolver.ResolveValue(name, ScopeKind.Local, context.Scope.Uri).Symbol is not ITypedSymbol { ResolvedType: VBArrayType } variable
            || ExpressionStaticSemanticsEvaluator.IsProcedure(variable))
        {
            return null;
        }

        return ArrayGivenToAsAny(argument, name.IdentifierName);
    }

    // what is declared an array, however it is written: a name, a member of a module, of a record or of the With target, what a function returns, any of
    // these in parentheses or written ByVal. What a Variant holds is declared a Variant, and so is taken (`v`, `v()`, `v(0)`).
    private static VBCompileErrorInfo? ArrayToDeclareError(StaticEvaluationContext context, ExpressionNode argument)
    {
        var given = argument;
        while (given is ByValArgumentExpressionNode or VBUnaryOperatorExpressionNode { Token: OperatorSymbolNames.UnaryArithmeticPrecedenceOp or OperatorSymbolNames.UnaryLetCoerceOp })
        {
            given = given is ByValArgumentExpressionNode byVal ? byVal.Operand : ((VBUnaryOperatorExpressionNode)given).Operand;
        }

        // a function's own name in its own body, with no argument list, is its result variable and no call: it is left as it is.
        if (given is SimpleNameExpressionNode own
            && context.Resolver.ResolveValue(own, ScopeKind.Local, context.Scope.Uri).Symbol is { } symbol
            && symbol.Uri.AbsoluteUri == context.Scope.Uri.AbsoluteUri)
        {
            return null;
        }

        if (ExpressionStaticSemanticsEvaluator.Evaluate(context with { Facts = null, Bindings = null }, argument) is not { IsSuccess: true, Result: VBArrayType })
        {
            return null;
        }

        // `F()` and `r.A()` are named by what is called or indexed.
        while (given is IndexExpressionNode call)
        {
            given = call.Callee;
        }

        return ArrayGivenToAsAny(given, NameOf(given));
    }

    private static VBCompileErrorInfo ArrayGivenToAsAny(ExpressionNode argument, string name)
        => VBCompileErrorInfo.For(VBCompileErrorId.TypeMismatch, argument.SourceLocation, string.Format(Exceptions.VBArgument_ArrayToAsAny_Verbose, name));

    // a record is passed by reference, to a parameter of its type. MS-VBA refuses one given to a Variant - ByVal, ByRef, untyped, a ParamArray, a library's
    // (`c.Add t1` of a Collection) - and one given in parentheses, which is a value and no variable to pass, `F (t1)` (observed in Excel).
    // A record of a referenced library's public type is one a Variant holds (VBExternalUserDefinedType); a Declare's parameters are its own;
    // and Len and LenB take "any valid variable name" (MS-VBAL §6.1.2.11.1.22), a record's for its length.
    private static VBCompileErrorInfo? RecordError(StaticEvaluationContext context, VBTypeMemberSymbol procedure, VBParameterSymbol parameter, ExpressionNode argument)
    {
        var toVariant = parameter is ParamArrayParameterSymbol || parameter.ResolvedType is VBVariantType;
        if (procedure is VBExternalFunctionMemberSymbol or VBExternalSubMemberSymbol || argument is MissingArgumentNode or AddressOfExpressionNode
            || IsLength(procedure)
            || !toVariant && parameter.ResolvedType is not VBUserDefinedType
            || ExpressionStaticSemanticsEvaluator.Evaluate(context with { Facts = null, Bindings = null }, argument)
                is not { IsSuccess: true, Result: { } given } || LetCoercionStaticSemantics.RecordOf(given) is not { } record)
        {
            return null;
        }

        // an array of records is refused a Variant too; given to a record parameter it is the ByRef mismatch ByRefError reports.
        return toVariant
            ? VBCompileErrorInfo.For(VBCompileErrorId.UserDefinedTypeNotCoercibleToVariant, argument.SourceLocation,
                string.Format(Exceptions.VBCompileError_UserDefinedTypeNotCoercibleToVariant_Verbose, record))
            : given is VBUserDefinedType && argument is VBUnaryOperatorExpressionNode { Token: OperatorSymbolNames.UnaryLetCoerceOp }
                ? VBCompileErrorInfo.For(VBCompileErrorId.VariableRequired, argument.SourceLocation, record)
                : null;
    }

    // MS-VBAL §5.3.1.11: an argument given to a parameter declared as a class is Set-assigned to it: ByVal, and ByRef where the argument is not a variable
    // of the parameter's own declared type, which is passed by reference. The relation of the two classes is stated on the argument (SetCoercionFacts).
    private static void RecordClassArgument(StaticEvaluationContext context, VBTypeMemberSymbol procedure, VBParameterSymbol parameter, ExpressionNode argument)
    {
        if (parameter.ResolvedType is not VBClassType destination || parameter is ParamArrayParameterSymbol
            || procedure is VBExternalFunctionMemberSymbol or VBExternalSubMemberSymbol
            || context.Facts is not { } facts || !facts.TryGet(argument.Identity, out var fact) || fact.DeclaredType is not VBClassType source
            || parameter.ParameterKind is ParameterKind.ImplicitByRef or ParameterKind.ExplicitByRef
                && fact.Classification == SDK.Semantics.ExpressionClassification.Variable && ParameterLists.SameType(destination, source))
        {
            return;
        }

        SetCoercionFacts.Record(context, argument, source, destination);
    }

    private static bool IsLength(VBTypeMemberSymbol procedure)
        => procedure is VBFunctionMemberSymbol { Name: var name } && RDCore.SDK.Runtime.StdLib.StandardLibrary.IsLibraryMember(procedure)
            && (string.Equals(name, "Len", StringComparison.OrdinalIgnoreCase) || string.Equals(name, "LenB", StringComparison.OrdinalIgnoreCase));

    // MS-VBAL §5.3.1.11: a variable given to a ByRef parameter is aliased to it, and is of its declared type. MS-VBA refuses one of another type
    // (Excel-verified): "ByRef argument type mismatch". An array parameter is ArrayError's; a Variant parameter takes any; a parenthesized argument is a
    // value, which is copied (§5.6.6). A parameter of a class takes no Variant variable; of a parameter of Object, and of a Long variable given to either,
    // the same is refused of a procedure of the workspace, and so is an element of a Variant array, a ParamArray's included, given to either (observed in
    // Excel). A library's object parameter is not held to these.
    private static VBCompileErrorInfo? ByRefError(StaticEvaluationContext context, VBTypeMemberSymbol procedure, VBParameterSymbol parameter, ExpressionNode argument)
    {
        if (parameter.ParameterKind is not (ParameterKind.ImplicitByRef or ParameterKind.ExplicitByRef) || parameter is ParamArrayParameterSymbol
            || procedure is VBExternalFunctionMemberSymbol or VBExternalSubMemberSymbol)
        {
            return null;
        }

        if (argument is IndexExpressionNode { Callee: SimpleNameExpressionNode array } element)
        {
            return parameter.ResolvedType is VBClassType or VBObjectType && IsOfTheWorkspace(procedure)
                && !IndexExpressionNode.IsEmptyArgumentList(element.Arguments)
                && context.Resolver.ResolveValue(array, ScopeKind.Local, context.Scope.Uri).Symbol
                    is ITypedSymbol { ResolvedType: VBArrayType { ItemType: VBVariantType } } held
                && !ExpressionStaticSemanticsEvaluator.IsProcedure(held)
                ? VBCompileErrorInfo.For(VBCompileErrorId.ByRefArgumentTypeMismatch, array.SourceLocation, array.IdentifierName)
                : null;
        }

        if (argument is not SimpleNameExpressionNode name
            || context.Resolver.ResolveValue(name, ScopeKind.Local, context.Scope.Uri).Symbol is not ITypedSymbol { ResolvedType: var argumentType } variable
            || ExpressionStaticSemanticsEvaluator.IsProcedure(variable) || variable is VBConstantMemberSymbol or VBLocalConstantSymbol or VBEnumConstMemberSymbol)
        {
            return null;
        }

        return (parameter.ResolvedType, argumentType) switch
        {
            (VBArrayType, _) => null,
            (var expected, var given) when IsIntrinsic(expected) && (IsIntrinsic(given) || given is VBVariantType) && !ParameterLists.SameType(expected, given)
                => VBCompileErrorInfo.For(VBCompileErrorId.ByRefArgumentTypeMismatch, argument.SourceLocation, name.IdentifierName),
            // a Variant is no variable of a class, whatever it holds; an Object variable is, and a class variable is an Object (Excel-verified).
            (VBClassType, VBVariantType)
                => VBCompileErrorInfo.For(VBCompileErrorId.ByRefArgumentTypeMismatch, argument.SourceLocation, name.IdentifierName),
            (VBObjectType, VBVariantType) or (VBClassType or VBObjectType, VBLongType) when IsOfTheWorkspace(procedure)
                => VBCompileErrorInfo.For(VBCompileErrorId.ByRefArgumentTypeMismatch, argument.SourceLocation, name.IdentifierName),
            _ => null,
        };
    }

    // MS-VBAL §5.3.1.11: an array parameter is a second name for an array of its element type, which it is given. MS-VBA refuses another at compile time,
    // "Type mismatch: array or user-defined type expected" (observed in Excel): an array of another element type -
    // an Integer() to a Long(), a Variant() to a Long(), a Collection() to an Object() - a Variant, whatever it holds (a variable, a parameter, an element
    // of a Variant array, what Array or Split returns, to a Variant() or a String() too), a scalar, and an array in parentheses, which is a value and no
    // array variable, of its element type or not, in a statement's argument list too (`Takes (c)`). What a function or a Property Get returns
    // that is an array of its element type it takes, as an array field of a record; a member of a late-bound object is a Variant.
    // The element types are matched as they are declared, except that every Enum is the same element type: an array of an Enum is no array of Long, nor
    // an array of Long one of an Enum, but it is an array of another Enum; an array of String * N is no array of String.
    // The standard library's array parameters are checked too: IRR given a Variant, or an array in parentheses.
    // ArrayError checks those; ByRefError leaves an array parameter to it. A ParamArray's is not checked here, and of a Declare's only what
    // DeclareArrayError says.
    private static VBCompileErrorInfo? ArrayError(StaticEvaluationContext context, VBTypeMemberSymbol procedure, VBParameterSymbol parameter, ExpressionNode argument)
    {
        if (parameter.ResolvedType is not VBArrayType { ItemType: var expected } || parameter is ParamArrayParameterSymbol
            || argument is MissingArgumentNode or ByValArgumentExpressionNode)
        {
            return null;
        }

        if (procedure is VBExternalFunctionMemberSymbol or VBExternalSubMemberSymbol)
        {
            return DeclareArrayError(context, expected, argument);
        }

        if (ExpressionStaticSemanticsEvaluator.Evaluate(context with { Facts = null, Bindings = null }, argument) is not { IsSuccess: true, Result: { } given })
        {
            return null;
        }

        var mismatched = given switch
        {
            VBArrayType when argument is VBUnaryOperatorExpressionNode { Token: OperatorSymbolNames.UnaryLetCoerceOp } => true,
            VBArrayType { ItemType: var item } => !VBArrayType.SameElementType(expected, item),
            VBVariantType => true,
            _ => IsIntrinsic(given),
        };
        return mismatched ? VBCompileErrorInfo.For(VBCompileErrorId.TypeMismatchArrayOrUserDefinedTypeExpected, argument.SourceLocation,
            NameOf(argument)) : null;
    }

    // MS-VBA refuses at compile time an array of an Enum given to a Declare's array of Long, a variable or a record's field (observed in Excel). `a()` is
    // the array itself, as `a` is (MS-VBAL §5.6.13.1). What a function returns, and a field of it, are not checked (not recorded in Excel).
    private static VBCompileErrorInfo? DeclareArrayError(StaticEvaluationContext context, VBType expected, ExpressionNode argument)
    {
        if (argument is IndexExpressionNode { Callee: SimpleNameExpressionNode } emptyList && IndexExpressionNode.IsEmptyArgumentList(emptyList.Arguments))
        {
            argument = emptyList.Callee;
        }

        // the variable that is given, or whose field is: none for a field reached through a With block.
        var variable = argument is MemberAccessExpressionNode access && IsRecordField(context, argument) ? access.Owner : argument;
        if (expected is not VBLongType
            || variable is not null && (variable is not SimpleNameExpressionNode name
                || context.Resolver.ResolveValue(name, ScopeKind.Local, context.Scope.Uri).Symbol is not ITypedSymbol symbol
                || ExpressionStaticSemanticsEvaluator.IsProcedure(symbol))
            || ExpressionStaticSemanticsEvaluator.Evaluate(context with { Facts = null, Bindings = null }, argument)
                is not { IsSuccess: true, Result: VBArrayType { ItemType: VBEnumType } })
        {
            return null;
        }

        return VBCompileErrorInfo.For(VBCompileErrorId.TypeMismatchArrayOrUserDefinedTypeExpected, argument.SourceLocation, NameOf(argument));
    }

    private static bool IsRecordField(StaticEvaluationContext context, ExpressionNode argument)
        => argument is MemberAccessExpressionNode access
            && (access.Owner is { } owner
                ? ExpressionStaticSemanticsEvaluator.Evaluate(context with { Facts = null, Bindings = null }, owner) is { IsSuccess: true, Result: VBUserDefinedType }
                : context.EnclosingWithTargetType is VBUserDefinedType);

    private static string NameOf(ExpressionNode argument) => argument switch
    {
        SimpleNameExpressionNode name => name.IdentifierName,
        MemberAccessExpressionNode access => access.Member.IdentifierName,
        _ => string.Empty,
    };

    // MS-VBAL §5.3.1.11: a parameter given a value - ByVal, or ByRef and given what is not a variable - takes it by Let-coercion, which can be statically
    // invalid for its declared type (§5.5.1.1; MS-VBA: "Type mismatch" for a LongLong given to a ByVal Long, Excel-verified). An object is given its
    // default member's value, which ObjectValueStaticSemantics checks; a variable given ByRef is ByRefError's. An address (AddressOf) is a LongPtr, given
    // to any parameter - of a Declare too, which is what it is for - and refused by one of a type it cannot be (MS-VBA: a Long, an Integer, an Object; an
    // `As Any` parameter has no declared type, and takes it). A parameter of a class or Object is Set what it is given, which is no Let-coercion:
    // ObjectParameterError.
    private static VBCompileErrorInfo? ValueError(StaticEvaluationContext context, VBTypeMemberSymbol procedure, VBParameterSymbol parameter, ExpressionNode argument)
    {
        if (argument is AddressOfExpressionNode)
        {
            if (parameter is ParamArrayParameterSymbol || parameter.ResolvedType is VBUnknownType or VBVariantType)
            {
                return null;
            }
        }
        else if (parameter is ParamArrayParameterSymbol || procedure is VBExternalFunctionMemberSymbol or VBExternalSubMemberSymbol
            || parameter.ResolvedType is VBUnknownType or VBVariantType
            || argument is MissingArgumentNode or ByValArgumentExpressionNode
            || parameter.ParameterKind is ParameterKind.ImplicitByRef or ParameterKind.ExplicitByRef && argument is SimpleNameExpressionNode)
        {
            return null;
        }

        if (argument is not AddressOfExpressionNode && parameter.ResolvedType is VBClassType or VBObjectType)
        {
            return ObjectParameterError(context, procedure, parameter, argument);
        }

        if (ExpressionStaticSemanticsEvaluator.Evaluate(context with { Facts = null, Bindings = null }, argument) is not { IsSuccess: true, Result: { } given }
            || given is VBUnknownType or VBVoidType or VBClassType or VBObjectType)
        {
            return null;
        }

        var coerced = LetCoercionStaticSemantics.Instance.DetermineDeclaredType(context, argument, given, parameter.ResolvedType);
        return coerced.IsError ? coerced.ErrorInfo as VBCompileErrorInfo : null;
    }

    // MS-VBAL §5.3.1.11: MS-VBA refuses a number or a String given to a parameter of a class or Object at compile time, "Type mismatch" (observed in Excel):
    // a literal of an Integer, a Long or a String, and a Long variable given ByVal (a Long variable given ByRef is ByRefError's). Empty, Null, Nothing, a
    // Variant, whatever it holds, and an object compile, and are what the call makes of them when it runs. Other numbers, constants and expressions are not
    // recorded, and are accepted.
    private static VBCompileErrorInfo? ObjectParameterError(
        StaticEvaluationContext context, VBTypeMemberSymbol procedure, VBParameterSymbol parameter, ExpressionNode argument)
    {
        var refused = IsOfTheWorkspace(procedure) && argument switch
        {
            LiteralExpressionNode literal => literal.StaticValue is VBIntegerValue or VBLongValue or VBStringValue,
            SimpleNameExpressionNode name => context.Resolver.ResolveValue(name, ScopeKind.Local, context.Scope.Uri).Symbol
                    is ITypedSymbol { ResolvedType: VBLongType } variable
                && !ExpressionStaticSemanticsEvaluator.IsProcedure(variable)
                && variable is not (VBConstantMemberSymbol or VBLocalConstantSymbol or VBEnumConstMemberSymbol),
            _ => false,
        };

        return refused ? VBCompileErrorInfo.For(VBCompileErrorId.TypeMismatch, argument.SourceLocation, parameter.Name) : null;
    }

    // a procedure the workspace declares: no Declare, and no member of a library.
    private static bool IsOfTheWorkspace(VBTypeMemberSymbol procedure)
        => procedure is not (VBExternalFunctionMemberSymbol or VBExternalSubMemberSymbol)
            && procedure.GetProperty(SymbolProperties.ExternalTarget) is null && !SymbolProperties.IsOfALibraryProject(procedure);

    // a number, a String, a Boolean or a Date: what a ByRef parameter's type is compared by. A Variant parameter takes any variable.
    private static bool IsIntrinsic(VBType type) => type is VBNumericType or VBStringType or VBBooleanType or VBDateType;

    // MS-VBAL §5.6.2.1: a subroutine given as an argument has no value to give, whichever parameter takes it.
    private static VBCompileErrorInfo? SubroutineGiven(StaticEvaluationContext context, ExpressionNode argument)
    {
        var passed = argument is ByValArgumentExpressionNode byVal ? byVal.Operand : argument;
        if (passed is MissingArgumentNode)
        {
            return null;
        }

        return ExpressionStaticSemanticsEvaluator.Evaluate(context with { Facts = null, Bindings = null }, passed) is { IsSuccess: true, Result: VBVoidType }
            ? VBCompileErrorInfo.For(VBCompileErrorId.ExpectedFunctionOrVariable, passed.SourceLocation,
                passed switch { SimpleNameExpressionNode name => name.IdentifierName, MemberAccessExpressionNode access => access.Member.IdentifierName, _ => string.Empty })
            : null;
    }
}
