using RDCore.SDK.Model.Symbols.Operators;
using RDCore.SDK.Runtime.Abstract.Execution;
﻿using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Semantics.Flags;
using RDCore.Runtime.LanguageCore.Static.Abstract;
using RDCore.Runtime.LanguageCore.Static.Expressions;
using RDCore.Runtime.LanguageCore.Static.Operators;
using System.Collections.Immutable;
using RDCore.Runtime.LanguageCore.Services;
using RDCore.SDK.Semantics;
using RDCore.SDK;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.Runtime.LanguageCore.Binding;

namespace RDCore.Runtime.LanguageCore.Static;

public static class ExpressionStaticSemanticsEvaluator
{
    // a node kind with no rule defers to VBUnknownType, which is no error: a kind left unmodeled is not code that is wrong.
    public static StaticSemanticsEvaluationResult Evaluate(StaticEvaluationContext context, ExpressionNode expression)
    {
        // the evaluation of a tree keeps what each of its expressions evaluated to, so that a check that looks at an operand again does not evaluate it again.
        var evaluations = context.Evaluations;
        if (evaluations is null)
        {
            evaluations = new ExpressionEvaluations();
            context = context with { Evaluations = evaluations };
        }
        else if (evaluations.TryGet(context, expression, out var evaluated))
        {
            return evaluated;
        }

        var result = EvaluateCore(context, expression);
        if (context.Facts is { } facts)
        {
            // children are evaluated first, so what is known of an operand is known when the expression that has it is described.
            facts.Record(ExpressionFactDescriber.Describe(context, facts, expression, result));
        }

        // so are its bindings, so that the plan of an operation is made for the declared types of its operands.
        context.Bindings?.Record(context, expression, result);

        evaluations.Add(context, expression, result);
        return result;
    }

    // the object a With block is about, a Print prints on or a graphics statement draws on, whose default member an argument list or a `!` is given to, or an
    // operand of Is. The base class's name is one, where it is no value anywhere else:
    // the object is the current instance, declared as its base class (RD-VBAL §5.4.2.21).
    public static StaticSemanticsEvaluationResult EvaluateReceiver(StaticEvaluationContext context, ExpressionNode receiver)
    {
        if (receiver is not SimpleNameExpressionNode || context.NamespaceOf(receiver) is not VBClassModuleSymbol baseClass)
        {
            return Evaluate(context, receiver);
        }

        DescribeQualifier(context, receiver, baseClass);
        return StaticSemanticsEvaluationResult.Success(VBClassType.Of(baseClass));
    }

    private static StaticSemanticsEvaluationResult EvaluateCore(StaticEvaluationContext context, ExpressionNode expression)
        => expression switch
        {
            LiteralExpressionNode => LiteralExpressionStaticSemantics.Instance.DetermineDeclaredType(context, expression),
            SimpleNameExpressionNode => SimpleNameExpressionStaticSemantics.Instance.DetermineDeclaredType(context, expression),
            InstanceExpressionNode => InstanceExpressionStaticSemantics.Instance.DetermineDeclaredType(context, expression),
            // TypeExpression names a type, not a value - nothing to recurse into as an expression.
            NewExpressionNode => NewExpressionStaticSemantics.Instance.DetermineDeclaredType(context, expression),
            MemberAccessExpressionNode memberAccess => EvaluateMemberAccess(context, expression, memberAccess),
            IndexExpressionNode indexExpression => EvaluateIndexExpression(context, expression, indexExpression),
            DictionaryAccessExpressionNode dictionaryAccess => EvaluateDictionaryAccess(context, expression, dictionaryAccess),
            // TypeExpression names a type, not a value - nothing to recurse into as an expression.
            TypeOfIsExpressionNode typeOfIs => EvaluateTypeOfIs(context, expression, typeOfIs),
            ArrayBoundExpressionNode arrayBound => EvaluateArrayBound(context, arrayBound),
            ArrayExpressionNode array => EvaluateArray(context, array),
            VBBinaryOperatorExpressionNode binaryOperator => EvaluateBinaryOperator(context, expression, binaryOperator),
            VBUnaryOperatorExpressionNode unaryOperator => EvaluateUnaryOperator(context, expression, unaryOperator),
            // ByVal flags how an argument is passed; the argument is the expression it is written before.
            ByValArgumentExpressionNode byVal => Evaluate(context, byVal.Operand),
            // a name says which parameter an argument is for; the argument is the expression it names, a call statement's as an index expression's.
            NamedArgumentNode named => Evaluate(context, named.Value),
            AddressOfExpressionNode addressOf => EvaluateAddressOf(context, addressOf),
            // what is printed is an expression like any other, which can be wrong in its own right; an item of an output list has no type of its own.
            PrintOutputItemNode item => EvaluatePrintItem(context, item),
            PrintSpcClauseNode spc => EvaluateOperands(context, spc.Count),
            PrintTabClauseNode tab => EvaluateOperands(context, tab.Column),
            ObjectPrintExpressionNode print => EvaluateReceiver(context, print.Owner) is { IsError: true } error ? error
                : EvaluateOperands(context, [.. print.Items]),
            // MS-VBAL §3.3.5.3: an intrinsic type is no value, wherever an expression is written with one (MS-VBA: "Syntax error", Excel-verified).
            BuiltInTypeExpressionNode builtInType => StaticSemanticsEvaluationResult.Error(VBCompileErrorInfo.For(VBCompileErrorId.SyntaxError,
                builtInType.SourceLocation,
                string.Format(Exceptions.VBCompileError_BuiltInTypeIsNoValue_Verbose, builtInType.TypeName))),
            _ => StaticSemanticsEvaluationResult.Success(VBUnknownType.TypeInfo),
        };

    // an item of an output list is printed, which a subroutine has no value to be (MS-VBAL §5.6.2.1; MS-VBA: "Expected Function or variable",
    // Excel-verified).
    private static StaticSemanticsEvaluationResult EvaluatePrintItem(StaticEvaluationContext context, PrintOutputItemNode item)
    {
        if (item.Value is { } value && Evaluate(context, value) is { IsSuccess: true, Result: VBVoidType })
        {
            return StaticSemanticsEvaluationResult.Error(VBCompileErrorInfo.For(VBCompileErrorId.ExpectedFunctionOrVariable, value.SourceLocation,
                value switch { SimpleNameExpressionNode name => name.IdentifierName, MemberAccessExpressionNode access => access.Member.IdentifierName, _ => string.Empty }));
        }

        return EvaluateOperands(context, item.Value);
    }

    // the operands of an expression that has no declared type of its own: the first of them that is an error, or nothing known of the expression itself.
    private static StaticSemanticsEvaluationResult EvaluateOperands(StaticEvaluationContext context, params ExpressionNode?[] operands)
    {
        foreach (var operand in operands.OfType<ExpressionNode>())
        {
            var result = Evaluate(context, operand);
            if (result.IsError)
            {
                return result;
            }
        }

        return StaticSemanticsEvaluationResult.Success(VBUnknownType.TypeInfo);
    }

    private static StaticSemanticsEvaluationResult EvaluateMemberAccess(
        StaticEvaluationContext context, ExpressionNode expression, MemberAccessExpressionNode memberAccess)
    {
        // MS-VBAL §5.6.12: an owner that names a project or a procedural module (`Strings.LenB`, `VBA.LenB`) is a
        // namespace, not a value: it has no declared type to look the member up in, and the member is resolved in
        // the namespace instead.
        if (memberAccess.Owner is { } namespaceExpression
            && context.NamespaceOf(namespaceExpression) is { } qualifier)
        {
            DescribeQualifier(context, namespaceExpression, qualifier);
            return EvaluateNamespaceMember(context, expression, qualifier, memberAccess);
        }

        VBType ownerType;
        if (memberAccess.Owner is { } enumeration && NameClassificationStaticSemantics.EnumerationOf(context, enumeration) is { } enumerationType)
        {
            if (IsTakenByAProcedureOfItsClass(context, enumerationType))
            {
                return StaticSemanticsEvaluationResult.Error(VBCompileErrorInfo.For(VBCompileErrorId.InvalidQualifier, expression.SourceLocation,
                    memberAccess.Member.IdentifierName));
            }

            // an enumeration qualifies the names of its members (`Color.Red`, `Globals.Color.Red`): as the owner of one it is the type, which by itself
            // it is no value of.
            DescribeQualifier(context, enumeration, enumerationType.Symbol, enumerationType);
            ownerType = enumerationType;
        }
        else if (memberAccess.Owner is { } owner)
        {
            var ownerResult = Evaluate(context, owner);
            if (ownerResult.IsError)
            {
                return ownerResult;
            }
            ownerType = ownerResult.Result!;

            // a value of an enumeration is a number, which has no members: only the enumeration's name qualifies them. In `Property Get PlayerType() As
            // PlayerType`, `PlayerType.ComputerControlled` is the Get's result, or the Get, and is an invalid qualifier (observed in Excel).
            if (ownerType is VBEnumType)
            {
                return StaticSemanticsEvaluationResult.Error(VBCompileErrorInfo.For(VBCompileErrorId.InvalidQualifier, expression.SourceLocation,
                    memberAccess.Member.IdentifierName));
            }
        }
        else if (context.EnclosingWithTargetType is { } withTargetType)
        {
            // a With-relative access (.Member) resolves against the innermost enclosing With block's
            // target type (MS-VBAL 5.6.15) - only known here when a statement walker threaded it in.
            ownerType = withTargetType;
        }
        else
        {
            // MS-VBAL 5.6.15: "If there is no enclosing With block, the with-expression is invalid."
            return StaticSemanticsEvaluationResult.Error(VBCompileErrorInfo.For(VBCompileErrorId.WithExpressionOutsideWithBlock,
                expression.SourceLocation, $"'.{memberAccess.Member.IdentifierName}' has no enclosing With block."));
        }

        return MemberAccessExpressionStaticSemantics.Instance.DetermineDeclaredType(context, expression, ownerType);
    }

    // the project, the module or the enumeration that qualifies a member is no value, and is not evaluated: what it names is a fact all the same, of every
    // part of it (`VBA.Strings` and `VBA`), so that the expression the member is written in is analyzed whole - written in another case than it is declared
    // in, too. An enumeration has a type, which its members are found in.
    private static void DescribeQualifier(StaticEvaluationContext context, ExpressionNode qualifierExpression, Symbol qualifier, VBEnumType? type = null)
    {
        if (context.Facts is not { } facts)
        {
            return;
        }

        var written = qualifierExpression switch
        {
            SimpleNameExpressionNode name => name.IdentifierName,
            MemberAccessExpressionNode access => access.Member.IdentifierName,
            _ => qualifier.Name,
        };
        var flags = (string.Equals(qualifier.Name, written, StringComparison.Ordinal) ? 0 : ValueExpressionSemanticFlags.CaseMismatch)
            | ExpressionFactDescriber.BindingFlagsOf(qualifier);
        facts.Record(new ExpressionFact(qualifierExpression.Identity, qualifierExpression.SourceLocation, type, ExpressionFactDescriber.ClassificationOf(qualifier),
            qualifier.SemanticId, flags));
        if (qualifierExpression is MemberAccessExpressionNode { Owner: { } outer } && context.NamespaceOf(outer) is { } outerQualifier)
        {
            DescribeQualifier(context, outer, outerQualifier);
        }
    }

    // MS-VBAL §5.6.12, an <l-expression> classified as a project or a procedural module: the member access is the
    // member it resolves to, with that member's own declared type - a variable, property or function's, a value's, or
    // none for a subroutine. A name the namespace does not have is as invalid as a member a value's type does not.
    private static StaticSemanticsEvaluationResult EvaluateNamespaceMember(
        StaticEvaluationContext context, ExpressionNode expression, Symbol qualifier, MemberAccessExpressionNode memberAccess)
    {
        var memberName = memberAccess.Member.IdentifierName;
        // a member written with a type character is looked for as written first: VBA.Left$ is not VBA.Left.
        var resolved = context.Resolver.ResolveMember(qualifier, memberAccess.Member, context.Scope.Uri);

        if (resolved.IsError)
        {
            return StaticSemanticsEvaluationResult.Error(
                SimpleNameExpressionStaticSemantics.GetResolutionErrorInfo(expression, memberName, resolved.ErrorId!.Value, resolved.Candidates));
        }

        if (resolved.Symbol is not { } member)
        {
            return StaticSemanticsEvaluationResult.Error(
                VBCompileErrorInfo.For(VBCompileErrorId.MethodOrDataMemberNotFound, expression.SourceLocation, memberName));
        }

        // a module, a project or an enumeration a namespace declares is no value, qualified as it is not bare (`VBA.Strings`, `Globals.Color`). One that is
        // only the owner of another member access never gets here.
        if (NameClassificationStaticSemantics.NotAValueError(member, expression.SourceLocation, memberName) is { } notAValue)
        {
            return StaticSemanticsEvaluationResult.Error(notAValue);
        }

        return StaticSemanticsEvaluationResult.Success(
            member is ITypedSymbol typed && !NamespaceExpressions.IsNamespace(member) ? typed.ResolvedType : VBUnknownType.TypeInfo);
    }

    private static StaticSemanticsEvaluationResult EvaluateIndexExpression(
        StaticEvaluationContext context, ExpressionNode expression, IndexExpressionNode indexExpression)
    {
        var calleeResult = EvaluateReceiver(context, indexExpression.Callee);
        if (calleeResult.IsError)
        {
            return calleeResult;
        }

        // a function whose name is reserved is written with the arguments it takes, or not at all (MS-VBA: "Syntax error", Excel-verified).
        if (ReservedNameStaticSemantics.CallError(indexExpression) is { } reservedNameError)
        {
            return StaticSemanticsEvaluationResult.Error(reservedNameError);
        }

        // the subscripts of an element of an array - a variable's, a field's: a call of a function that returns one is given arguments (MS-VBA, observed in Excel).
        var indexesAnArray = calleeResult.Result is VBArrayType
            && ProcedureNamedBy(context, indexExpression.Callee) is not (VBFunctionMemberSymbol or VBPropertyGetMemberSymbol);

        // an argument written ByVal is valid where MS-VBA compiles it, and not only before an argument of an external procedure as MS-VBAL §5.6.13.1 says
        // (RD-VBAL §5.6.13.1): only the parameter it is written for says which.
        if (ByValArgumentStaticSemantics.Error(context, indexExpression, calleeResult.Result) is { } byValError)
        {
            return StaticSemanticsEvaluationResult.Error(byValError);
        }

        foreach (var argument in indexExpression.Arguments)
        {
            var argumentResult = EvaluateIndexArgument(context, argument);
            if (argumentResult is { IsError: true })
            {
                return ObjectValueStaticSemantics.NotAValueArgumentError(context, indexExpression.Callee, indexExpression.Arguments, argument,
                    argumentResult.Value.ErrorInfo as VBCompileErrorInfo) is { } variableRequired
                    ? StaticSemanticsEvaluationResult.Error(variableRequired)
                    : argumentResult.Value;
            }

            // a subscript of an element is let-coerced to a Long (RD-VBAL §5.6.13), which MS-VBA refuses a LongLong to at compile time, whatever its value
            // (Excel-verified): not for a call, whose parameters say what they take.
            if (argumentResult is { Result: VBLongLongType } && indexesAnArray)
            {
                return StaticSemanticsEvaluationResult.Error(VBCompileErrorInfo.For(VBCompileErrorId.TypeMismatch, argument.SourceLocation,
                    Exceptions.VBIndex_LongLongSubscript_Verbose));
            }
        }

        // an index of an array is no argument: any other callee may take what is written in its argument list by reference.
        if (!indexesAnArray)
        {
            MarkPassedAsArguments(context, indexExpression.Callee, indexExpression.Arguments);
        }

        // a ParamArray is no variable a ByRef parameter can be bound to (MS-VBAL §5.3.1.11), and an object given to a parameter that expects a value of it
        // must have one (MS-VBAL §5.5.1.1).
        if (!indexesAnArray && ObjectValueStaticSemantics.MemberOfCallee(context, indexExpression.Callee) is { } calledMember
            && ObjectValueStaticSemantics.ParametersOfCallee(context, indexExpression.Callee) is { } parameters
            && (ArgumentListStaticSemantics.Error(context, indexExpression, calledMember, parameters, indexExpression.Arguments)
                ?? ParamArrayStaticSemantics.ArgumentsError(context, calledMember, parameters, indexExpression.Arguments)
                ?? ObjectValueStaticSemantics.ArgumentsError(context, parameters, indexExpression.Arguments)) is { } argumentError)
        {
            return StaticSemanticsEvaluationResult.Error(argumentError);
        }

        // a late-bound member takes no ParamArray, a property being assigned included.
        if (!indexesAnArray
            && ParamArrayStaticSemantics.LateBoundArgumentsError(context, indexExpression.Callee, indexExpression.Arguments) is { } lateBoundError)
        {
            return StaticSemanticsEvaluationResult.Error(lateBoundError);
        }

        // MS-VBAL §5.6.13: the arguments are those of a call when the callee is a procedure, and the result of the call has the type the procedure
        // returns - however that type is shaped: `Whole()` of a function that returns Long() is no element of an array. A procedure that declares no
        // parameters, and returns a Variant or an object, is not given the arguments written after it: it is called, and they index what it returns.
        if (ProcedureNamedBy(context, indexExpression.Callee) is { } procedure)
        {
            // Abs, Int and Fix of a number are of its declared type, as MS-VBA types them (ArgumentTypedFunctions).
            if (indexExpression.Arguments is [var only] && ArgumentTypedFunctions.IsTypedByItsArgument(procedure)
                && ArgumentTypedFunctions.DeclaredTypeOfCall(procedure, EvaluateIndexArgument(context, only)?.Result) is { } typed)
            {
                return StaticSemanticsEvaluationResult.Success(typed);
            }

            var indexesResult = procedure.Parameters.All(parameter => parameter.IsImplicitMe)
                && indexExpression.Arguments is not ([] or [MissingArgumentNode]);
            return indexesResult
                ? IndexExpressionStaticSemantics.Instance.DetermineDeclaredType(context, expression, calleeResult.Result!)
                : calleeResult;
        }

        // a variable of an intrinsic type other than Variant has no element (MS-VBA: "Expected array"), and an array declared with fixed dimensions has an
        // element for as many subscripts as it has dimensions (MS-VBA: "Wrong number of dimensions") - Excel-verified.
        if (indexExpression.Callee is SimpleNameExpressionNode name
            && context.Resolver.ResolveValue(name, ScopeKind.Local, context.Scope.Uri).Symbol is { } variable && !IsProcedure(variable))
        {
            if (calleeResult.Result is VBNumericType or VBStringType or VBBooleanType or VBDateType)
            {
                return StaticSemanticsEvaluationResult.Error(VBCompileErrorInfo.For(VBCompileErrorId.ExpectedArray, indexExpression.Callee.SourceLocation,
                    name.IdentifierName));
            }

            if (variable.TryGetProperty(SymbolProperties.ArrayBounds, out var bounds) && !bounds.IsDefaultOrEmpty
                && indexExpression.Arguments is not ([] or [MissingArgumentNode]) && indexExpression.Arguments.Length != bounds.Length)
            {
                return StaticSemanticsEvaluationResult.Error(VBCompileErrorInfo.For(VBCompileErrorId.WrongNumberOfDimensions, indexExpression.SourceLocation,
                    name.IdentifierName));
            }
        }

        return IndexExpressionStaticSemantics.Instance.DetermineDeclaredType(context, expression, calleeResult.Result!);
    }

    // MS-VBAL §5.3.1.11: an argument the procedure called may take by reference. One given to a parameter declared ByVal is passed by value, as one written
    // ByVal is. Where the procedure is known, the parameter each argument is given is recorded, for a count of what the argument names to follow.
    internal static void MarkPassedAsArguments(StaticEvaluationContext context, ExpressionNode callee, IReadOnlyList<ExpressionNode> arguments)
    {
        var member = ObjectValueStaticSemantics.MemberOfCallee(context, callee);
        MarkPassedAsArguments(context, member is null ? null : ObjectValueStaticSemantics.ParametersOfCallee(context, callee), arguments,
            recordsParameters: member is not null && CallsItsOwnProcedure(context, callee, member),
            isExternal: member is VBExternalFunctionMemberSymbol or VBExternalSubMemberSymbol,
            isLibrary: member is not (null or VBExternalFunctionMemberSymbol or VBExternalSubMemberSymbol) && member.GetProperty(SymbolProperties.ExternalTarget) is not null);
    }

    // a procedure of the module the call is written in, called by its name or through Me: the procedure that runs is the one the module declares. A call
    // through a variable of a class may run the procedure of another class that implements it, and a Declare runs code outside the project.
    private static bool CallsItsOwnProcedure(StaticEvaluationContext context, ExpressionNode callee, VBTypeMemberSymbol member)
        => callee is SimpleNameExpressionNode or MemberAccessExpressionNode { Owner: InstanceExpressionNode }
            && member.GetProperty(SymbolProperties.ExternalTarget) is null
            && context.Scope.SelfAndAncestors().FirstOrDefault(scope => scope.Kind == LexicalScopeKind.Module)?.Uri is { } module
            && member.ParentUri.AbsoluteUri == module.AbsoluteUri;

    // the handlers of an event are the procedures a RaiseEvent calls, which no parameter of the event stands for: what it is given is followed no further.
    internal static void MarkPassedAsArguments(
        StaticEvaluationContext context, ImmutableArray<VBParameterSymbol>? parameters, IReadOnlyList<ExpressionNode> arguments, bool recordsParameters,
        bool isExternal = false, bool isLibrary = false)
    {
        if (context.Facts is not { } facts)
        {
            return;
        }

        ImmutableArray<VBParameterSymbol>? own = parameters is { } declared
            ? MemberParameters.WithoutMe(declared)
            : null;
        for (var index = 0; index < arguments.Count; index++)
        {
            var (name, passed) = arguments[index] is NamedArgumentNode named ? (named.Name, named.Value) : ((string?)null, arguments[index]);
            if (passed is MissingArgumentNode)
            {
                continue;
            }

            var parameter = own is { } ownParameters ? ObjectVariableArgumentStaticSemantics.ParameterOf(ownParameters, index, name) : null;
            if (parameter is not null)
            {
                context.ArgumentFacts?.Record(ArgumentFactOf(context, passed, parameter, isExternal, isLibrary));
                if (isExternal && FilledBuffer(facts, parameter, passed) is { } filled)
                {
                    context.Arguments?.FilledByDeclares.Add(filled.SourceLocation.Range);
                }
            }

            if (passed is ByValArgumentExpressionNode or AddressOfExpressionNode)
            {
                continue;
            }

            if (parameter is { ParameterKind: ParameterKind.ExplicitByVal } || !facts.TryGet(passed.Identity, out var fact))
            {
                continue;
            }

            facts.Record(fact with { Flags = fact.Flags | ValueExpressionSemanticFlags.PassedAsArgument });
            if (recordsParameters && parameter is not null and not ParamArrayParameterSymbol)
            {
                context.Arguments?.Record(passed.Identity, parameter.SemanticId);
            }

            // an element of an array is passed by reference as the variable it is, which belongs to the array: the procedure may assign the array through it.
            if (passed is IndexExpressionNode { Callee: var array } && facts.TryGet(array.Identity, out var arrayFact)
                && arrayFact is { Classification: ExpressionClassification.Variable, DeclaredType: VBArrayType })
            {
                facts.Record(arrayFact with { Flags = arrayFact.Flags | ValueExpressionSemanticFlags.PassedAsArgument });
                if (recordsParameters && parameter is not null and not ParamArrayParameterSymbol)
                {
                    context.Arguments?.Record(array.Identity, parameter.SemanticId);
                }
            }
        }
    }

    // RD-VBAL §5.2.3.5: the fixed-length String (or the array of the element) a Declare fills though it is given it by value: for a ByVal String, in parentheses
    // or not, or written ByVal for As Any. Null for any other argument.
    private static ExpressionNode? FilledBuffer(IExpressionFactSink facts, VBParameterSymbol parameter, ExpressionNode passed)
    {
        var given = passed is ByValArgumentExpressionNode byVal ? parameter.ResolvedType is VBUnknownType ? byVal.Operand : null
            : DeclareStringArgument.IsGivenBack(parameter) ? passed : null;
        return given?.WithoutParentheses() is { } buffer && facts.TryGet(buffer.Identity, out var fact) && fact.DeclaredType is VBFixedStringType
            ? buffer is IndexExpressionNode { Callee: var array } ? array : buffer : null;
    }

    // what the procedure called declares of the parameter an argument is mapped to. A library's procedure takes an argument by reference where its type
    // library declares the parameter so (SymbolProperties.TypeLibraryByRef), and by value otherwise, whatever keyword the declaration it is read from has.
    // A parameter its library marks constant-only (SymbolProperties.ConstantOnly) is given whether the argument is a constant expression (MS-VBAL
    // §5.6.16.1), which is decided for no other.
    private static ArgumentFact ArgumentFactOf(
        StaticEvaluationContext context, ExpressionNode argument, VBParameterSymbol parameter, bool isExternal, bool isLibrary)
    {
        var constantOnly = parameter.GetProperty(SymbolProperties.ConstantOnly);
        return new(argument.Identity, parameter.Uri,
            !isLibrary ? parameter.ParameterKind
                : parameter.GetProperty(SymbolProperties.TypeLibraryByRef) ? ParameterKind.ExplicitByRef : ParameterKind.ExplicitByVal,
            parameter.ResolvedType.Name, parameter.IsOptional, parameter.DefaultValue is not null, parameter is ParamArrayParameterSymbol, isExternal, isLibrary)
        {
            IsConstantOnly = constantOnly,
            IsConstantExpression = constantOnly && ConstantExpressionStaticSemantics.IsConstantExpression(context.Resolver, context.Scope.Uri, argument),
            ParameterDeclaredType = DeclaredTypeKinds.NameOf(parameter.ResolvedType),
            // a parameter declared As Any, or of a type that did not resolve, is not known to be an array or not.
            ParameterIsArray = DeclaredTypeKinds.Of(parameter.ResolvedType) is { Kind: null, IsArray: false } ? null : parameter.ResolvedType is VBArrayType,
            ParameterIsLongPtr = DeclaredTypeKinds.IsLongPtr(parameter.ResolvedType),
        };
    }

    // the Function or Property Get a callee names, by its bare name, qualified by the project or module that declares it, or as a member of an object
    // of a class; null for anything that is not one (an array, a variable that holds an object, a Sub).
    internal static VBReturningMemberSymbol? ProcedureNamedBy(StaticEvaluationContext context, ExpressionNode callee)
    {
        Symbol? symbol = callee switch
        {
            SimpleNameExpressionNode name => context.Resolver.ResolveValue(name, ScopeKind.Local, context.Scope.Uri).Symbol,
            MemberAccessExpressionNode { Owner: { } owner } access when context.NamespaceOf(owner) is { } qualifier
                => context.Resolver.ResolveMember(qualifier, access.Member, context.Scope.Uri).Symbol,
            // the class as the composition has it now: a type a class's own member returns (`Function Append() As SB` of SB) was built before the class had
            // its members, and a call on what such a member returns (`SB.Append("a").Append("b")`) is a call all the same.
            MemberAccessExpressionNode { Owner: { } owner } access when Evaluate(context, owner) is { IsSuccess: true, Result: VBClassType classType }
                => ReturningMemberOf(context, classType, access),
            // a member of the innermost With block's target (MS-VBAL §5.6.15): `With .LabelFor("x")` calls LabelFor, and does not index what it returns.
            MemberAccessExpressionNode { Owner: null } access when context.EnclosingWithTargetType is VBClassType withTarget
                => ReturningMemberOf(context, withTarget, access),
            _ => null,
        };

        return symbol is VBFunctionMemberSymbol or VBPropertyGetMemberSymbol ? (VBReturningMemberSymbol)symbol : null;
    }

    // a symbol that is called: a Sub, a Function or a Property Get, as opposed to the variables, constants and fields that also return a value.
    internal static bool IsProcedure(object? symbol) => symbol is VBProcedureMemberSymbol or VBFunctionMemberSymbol or VBPropertyGetMemberSymbol;

    private static Symbol? ReturningMemberOf(StaticEvaluationContext context, VBClassType owner, MemberAccessExpressionNode access)
        => Expressions.MemberAccessExpressionStaticSemantics.ValueMemberOf(context, owner, access.Member.IdentifierName)
            is (VBFunctionMemberSymbol or VBPropertyGetMemberSymbol) and var returning ? returning : null;

    // MissingArgumentNode is a placeholder, not a value - nothing to evaluate. NamedArgumentNode and
    // AddressOfExpressionNode wrap the expression actually worth checking for errors; neither has a
    // declared type IndexExpressionStaticSemantics needs, so only the callee's type feeds it.
    private static StaticSemanticsEvaluationResult? EvaluateIndexArgument(StaticEvaluationContext context, ExpressionNode argument)
        => argument switch
        {
            MissingArgumentNode => null,
            NamedArgumentNode named => EvaluateIndexArgument(context, named.Value),
            ByValArgumentExpressionNode byVal => Evaluate(context, byVal.Operand),
            _ => Evaluate(context, argument),
        };

    // MS-VBAL §5.6.16.8: what AddressOf names is a subroutine, a function or a property with a Property Get (MS-VBA: "Expected Sub, Function, or Property"),
    // and not one of a class module (MS-VBA: "Invalid use of AddressOf operator", of an object's member too) - both Excel-verified. Its declared type is
    // implementation-defined: MS-VBA's is the LongPtr of the environment, as a LongLong is refused by a Long parameter in 64-bit (Excel-verified).
    private static StaticSemanticsEvaluationResult EvaluateAddressOf(StaticEvaluationContext context, AddressOfExpressionNode addressOf)
    {
        var target = addressOf.Target;
        var referenced = target switch
        {
            SimpleNameExpressionNode name => context.Resolver.ResolveValue(name, ScopeKind.Local, context.Scope.Uri).Symbol,
            MemberAccessExpressionNode { Owner: { } owner } access when context.NamespaceOf(owner) is { } qualifier
                => context.Resolver.ResolveMember(qualifier, access.Member, context.Scope.Uri).Symbol,
            _ => null,
        };

        // a member of what is no namespace - a class module, an object - has no address; an owner that names nothing is that name's error.
        if (referenced is null && target is MemberAccessExpressionNode { Owner: { } other } member && context.NamespaceOf(other) is null
            && (other is not SimpleNameExpressionNode ownerName || context.Resolver.ResolveValue(ownerName, ScopeKind.Local, context.Scope.Uri).Symbol is not null
                || context.Resolver.ResolveQualifier(ownerName.IdentifierName, ScopeKind.Global, context.Scope.Uri).Symbol is VBClassModuleSymbol))
        {
            return StaticSemanticsEvaluationResult.Error(VBCompileErrorInfo.For(VBCompileErrorId.InvalidUseOfAddressOf, target.SourceLocation,
                member.Member.IdentifierName));
        }

        return referenced switch
        {
            // what MS-VBA makes of the address of a Declare is not known.
            VBExternalFunctionMemberSymbol or VBExternalSubMemberSymbol => Evaluate(context, target),
            VBProcedureMemberSymbol or VBFunctionMemberSymbol or VBPropertyGetMemberSymbol
                => StaticSemanticsEvaluationResult.Success(context.Environment?.PointerType ?? VBUnknownType.TypeInfo),
            ITypedSymbol
                =>StaticSemanticsEvaluationResult.Error(VBCompileErrorInfo.For(VBCompileErrorId.ExpectedSubFunctionOrProperty, target.SourceLocation,
                    target switch { SimpleNameExpressionNode simple => simple.IdentifierName, MemberAccessExpressionNode access => access.Member.IdentifierName, _ => string.Empty })),
            _ => Evaluate(context, target),
        };
    }

    // an Enum of a class module that declares a procedure of the Enum's name qualifies no member of it, from any module: the procedure takes the name in a
    // value, and `PlayerType.ComputerControlled` beside `Property Get PlayerType() As PlayerType` is an invalid qualifier in another module as in the class
    // (observed in Excel; the same without the Get). The Enum is still the type of `Dim t As PlayerType`. A class of a referenced source project is VBA code
    // (MS-VBAL §4.1), as the project's own is.
    private static bool IsTakenByAProcedureOfItsClass(StaticEvaluationContext context, VBEnumType enumeration)
        => !SymbolProperties.IsOfALibraryProject(enumeration.Symbol)
            && context.Resolver.ResolveQualifier(SymbolUri.ModuleNameOf(enumeration.Symbol.Uri), ScopeKind.Global, context.Scope.Uri).Symbol is VBClassModuleSymbol module
            && module.Uri.AbsoluteUri == enumeration.Symbol.ParentUri.AbsoluteUri
            && module.Members.Any(member => ScopeTreeSymbolResolver.IsProcedure(member) && string.Equals(member.Name, enumeration.Symbol.Name, StringComparison.OrdinalIgnoreCase));

    private static StaticSemanticsEvaluationResult EvaluateDictionaryAccess(
        StaticEvaluationContext context, ExpressionNode expression, DictionaryAccessExpressionNode dictionaryAccess)
    {
        VBType ownerType;
        if (dictionaryAccess.Owner is { } owner)
        {
            var ownerResult = EvaluateReceiver(context, owner);
            if (ownerResult.IsError)
            {
                return ownerResult;
            }
            ownerType = ownerResult.Result!;
        }
        else if (context.EnclosingWithTargetType is { } withTargetType)
        {
            // a With-relative access (!member) resolves against the innermost enclosing With block's
            // target type (MS-VBAL 5.6.15) - only known here when a statement walker threaded it in.
            ownerType = withTargetType;
        }
        else
        {
            // MS-VBAL 5.6.15: "If there is no enclosing With block, the with-expression is invalid."
            return StaticSemanticsEvaluationResult.Error(VBCompileErrorInfo.For(VBCompileErrorId.WithExpressionOutsideWithBlock,
                expression.SourceLocation, $"'!{dictionaryAccess.Member.IdentifierName}' has no enclosing With block."));
        }

        return DictionaryAccessExpressionStaticSemantics.Instance.DetermineDeclaredType(context, expression, ownerType);
    }

    // MS-VBAL 3.3.5.2: LBound and UBound yield a Long whatever the array, so the result type needs nothing of the
    // operands - but an operand is an expression like any other and can be wrong in its own right, which is the
    // first rule to fail here.
    // 🚧 TODO the array operand's declared type must be an array, or a Variant or Object that may hold one: MS-VBA
    // refuses anything else when it compiles the expression. Nothing says that yet, so a non-array operand is only
    // found out when the expression runs.
    private static StaticSemanticsEvaluationResult EvaluateArrayBound(StaticEvaluationContext context, ArrayBoundExpressionNode arrayBound)
    {
        foreach (var operand in arrayBound.Inputs.OfType<ExpressionNode>())
        {
            // LBound and UBound are parsed with their operands, which are never written ByVal (MS-VBA: "Syntax error", recorded in Excel).
            if (operand is ByValArgumentExpressionNode byVal)
            {
                return StaticSemanticsEvaluationResult.Error(VBCompileErrorInfo.For(VBCompileErrorId.SyntaxError, byVal.SourceLocation,
                    string.Format(Exceptions.VBArgument_ByValInlineFunction_Verbose, arrayBound.Kind is ArrayBoundKind.Lower ? Tokens.LBound : Tokens.UBound)));
            }

            var isArray = ReferenceEquals(operand, arrayBound.Array);

            // what the bounds are asked of is written as a name, a member or a call: a literal, an operator's result and anything in parentheses are a
            // syntax error (MS-VBA, observed in Excel).
            if (isArray && operand is LiteralExpressionNode or VBUnaryOperatorExpressionNode or VBBinaryOperatorExpressionNode or TypeOfIsExpressionNode)
            {
                return StaticSemanticsEvaluationResult.Error(VBCompileErrorInfo.For(VBCompileErrorId.SyntaxError, operand.SourceLocation,
                    arrayBound.Kind is ArrayBoundKind.Lower ? Tokens.LBound : Tokens.UBound));
            }

            var result = Evaluate(context, operand);
            if (isArray && NameClassificationStaticSemantics.IsNotAValue(operand, result.ErrorInfo as VBCompileErrorInfo))
            {
                // a project, a module or an enumeration is no array either (MS-VBA: "Expected array", observed in Excel).
                return StaticSemanticsEvaluationResult.Error(VBCompileErrorInfo.For(VBCompileErrorId.ExpectedArray, operand.SourceLocation,
                    result.ErrorInfo!.Verbose));
            }

            if (result.IsError)
            {
                return result;
            }

            // MS-VBAL §3.3.5.2: what the bounds are asked of is an array; one declared as an intrinsic type other than Variant, an object, a class or a
            // user-defined type never holds one (MS-VBA: "Expected array", observed in Excel). A Variant may, when it runs.
            if (isArray && result.Result is VBNumericType or VBStringType or VBBooleanType or VBDateType or VBObjectType or VBClassType or VBUserDefinedType)
            {
                return StaticSemanticsEvaluationResult.Error(VBCompileErrorInfo.For(VBCompileErrorId.ExpectedArray, operand.SourceLocation,
                    string.Format(Exceptions.VBCompileError_ExpectedArray_Verbose, result.Result.Name)));
            }
        }

        return StaticSemanticsEvaluationResult.Success(VBLongType.TypeInfo);
    }

    // the Array keyword yields a Variant whatever its elements, which are expressions like any other and can be wrong in their own right. Its elements are
    // a ParamArray's, which takes none written ByVal (MS-VBA: "Type mismatch", recorded in Excel; RD-VBAL §5.6.13.1).
    private static StaticSemanticsEvaluationResult EvaluateArray(StaticEvaluationContext context, ArrayExpressionNode array)
    {
        foreach (var element in array.Elements)
        {
            if (element is ByValArgumentExpressionNode byVal)
            {
                return StaticSemanticsEvaluationResult.Error(VBCompileErrorInfo.For(VBCompileErrorId.TypeMismatch, byVal.SourceLocation,
                    string.Format(Exceptions.VBArgument_ByValParamArray_Verbose, "Array")));
            }

            var result = Evaluate(context, element);
            if (result.IsError)
            {
                return result;
            }
        }

        return StaticSemanticsEvaluationResult.Success(VBVariantType.TypeInfo);
    }

    private static StaticSemanticsEvaluationResult EvaluateTypeOfIs(
        StaticEvaluationContext context, ExpressionNode expression, TypeOfIsExpressionNode typeOfIs)
    {
        // what TypeOf tests is an object, written as it is: MS-VBA refuses one in parentheses, which would be its default member's value (MS-VBA: "Syntax
        // error", Excel-verified).
        if (typeOfIs.Operand is VBUnaryOperatorExpressionNode { Token: OperatorSymbolNames.UnaryArithmeticPrecedenceOp or OperatorSymbolNames.UnaryLetCoerceOp } parenthesized)
        {
            return StaticSemanticsEvaluationResult.Error(VBCompileErrorInfo.For(VBCompileErrorId.SyntaxError, parenthesized.SourceLocation,
                string.Format(Exceptions.VBCompileError_TypeOfParenthesizedOperand_Verbose, Tokens.TypeOf)));
        }

        var operandResult = Evaluate(context, typeOfIs.Operand);
        if (operandResult.IsError)
        {
            return operandResult;
        }

        return TypeOfIsExpressionStaticSemantics.Instance.DetermineDeclaredType(context, expression, operandResult.Result!);
    }

    // a project, a module or an enumeration as the operand of a binary operator is a type mismatch, as MS-VBA has it (observed in Excel), and
    // not its classification: that is what the operand of a unary operator is.
    private static StaticSemanticsEvaluationResult NoOperand(ExpressionNode operand, StaticSemanticsEvaluationResult result)
        => NameClassificationStaticSemantics.IsNotAValue(operand, result.ErrorInfo as VBCompileErrorInfo)
            ? StaticSemanticsEvaluationResult.Error(VBCompileErrorInfo.For(VBCompileErrorId.TypeMismatch, operand.SourceLocation,
                string.Format(Exceptions.VBCompileError_NameIsNoOperand_Verbose, NameClassificationStaticSemantics.NameOf(operand), result.ErrorInfo!.Verbose)))
            : result;

    private static StaticSemanticsEvaluationResult EvaluateBinaryOperator(
        StaticEvaluationContext context, ExpressionNode expression, VBBinaryOperatorExpressionNode binaryOperator)
    {
        var isIs = binaryOperator.Token == Tokens.CompareIsOp;
        var leftResult = isIs ? EvaluateReceiver(context, binaryOperator.Left) : Evaluate(context, binaryOperator.Left);
        if (leftResult.IsError)
        {
            return NoOperand(binaryOperator.Left, leftResult);
        }
        var rightResult = isIs ? EvaluateReceiver(context, binaryOperator.Right) : Evaluate(context, binaryOperator.Right);
        if (rightResult.IsError)
        {
            return NoOperand(binaryOperator.Right, rightResult);
        }

        // an operand whose type is not known - a member of a library's class whose type names a class no library declares, a member an extensible class has
        // without declaring it - is not an operand the operator is wrong for: it is late-bound, and the operator is applied to what it turns out to be.
        if (leftResult.Result is VBUnknownType || rightResult.Result is VBUnknownType)
        {
            return StaticSemanticsEvaluationResult.Success(VBUnknownType.TypeInfo);
        }

        // an operand of any operator but Is is a value: an object stands for its default member's (MS-VBAL §5.5.1.1, as MS-VBA compiles it).
        var left = leftResult.Result!;
        var right = rightResult.Result!;
        if (!isIs)
        {
            var leftValue = ObjectValueStaticSemantics.ValueOf(context, binaryOperator.Left, left, ValueDestination.TypedValue);
            if (leftValue.IsError)
            {
                return leftValue;
            }

            var rightValue = ObjectValueStaticSemantics.ValueOf(context, binaryOperator.Right, right, ValueDestination.TypedValue);
            if (rightValue.IsError)
            {
                return rightValue;
            }

            (left, right) = (leftValue.Result!, rightValue.Result!);
        }

        return ResolveBinaryOperatorRule(binaryOperator.Token) is { } rule
            ? rule.DetermineDeclaredType(context, expression, AsOperand(left), AsOperand(right))
            : StaticSemanticsEvaluationResult.Success(VBUnknownType.TypeInfo);
    }

    // MS-VBAL §5.2.3.4: the members of an enumeration are Longs, and an operand declared as the enumeration is a Long to the operator; MS-VBAL §2.2:
    // LongPtr is an alias, of LongLong in a 64-bit environment and of Long in a 32-bit one, and an operand declared LongPtr is what it is an alias of.
    internal static VBType AsOperand(VBType declared) => declared switch
    {
        VBEnumType => VBLongType.TypeInfo,
        _ => IntrinsicVBTypes.AliasedTypeOf(declared),
    };

    private static StaticSemanticsEvaluationResult EvaluateUnaryOperator(
        StaticEvaluationContext context, ExpressionNode expression, VBUnaryOperatorExpressionNode unaryOperator)
    {
        var operandResult = Evaluate(context, unaryOperator.Operand);
        if (operandResult.IsError)
        {
            return operandResult;
        }

        // see EvaluateBinaryOperator: an operand that is not known is late-bound, not wrong.
        if (operandResult.Result is VBUnknownType)
        {
            return StaticSemanticsEvaluationResult.Success(VBUnknownType.TypeInfo);
        }

        // see EvaluateBinaryOperator: an operand is a value. The parentheses around an argument (`Foo (x)`) are no operator of the program's: what they
        // coerce to is the parameter's to say. The parentheses around an operand of an operator are its simple data value (MS-VBAL §5.6.6) - an object's
        // default member, even where the operator takes an object: `(o) Is Nothing` tests what o's default member returns, and `((o))` reads it twice
        // (MS-VBA, Excel-verified).
        var operand = operandResult.Result!;
        if (unaryOperator.Token != OperatorSymbolNames.UnaryLetCoerceOp)
        {
            // the simple data value of what parentheses enclose is of whatever type it is - an object, when the default member returns one; an operand of
            // any other unary operator is a value of a declared type.
            var destination = unaryOperator.Token == OperatorSymbolNames.UnaryArithmeticPrecedenceOp ? ValueDestination.SimpleDataValue : ValueDestination.TypedValue;
            var value = ObjectValueStaticSemantics.ValueOf(context, unaryOperator.Operand, operand, destination);
            if (value.IsError)
            {
                return value;
            }

            operand = value.Result!;
        }

        // MS-VBAL §5.6.6: "the declared type of a parenthesized expression is that of the enclosed expression": LongPtr is not replaced with what it is an
        // alias of, as it is for an operator that has a table of types.
        var keepsLongPtr = operand.IsLongPtr && unaryOperator.Token is OperatorSymbolNames.UnaryLetCoerceOp or OperatorSymbolNames.UnaryArithmeticPrecedenceOp;
        return ResolveUnaryOperatorRule(unaryOperator.Token) is { } rule
            ? rule.DetermineDeclaredType(context, expression, keepsLongPtr ? operand : AsOperand(operand))
            : StaticSemanticsEvaluationResult.Success(VBUnknownType.TypeInfo);
    }

    // One rule instance per call; every operator rule is a small record or a shared Lazy singleton, so this never allocates anything meaningful. An
    // operator with no rule falls through to null, deferred by the caller like any other unmapped case.
    internal static IStaticSemantics? ResolveBinaryOperatorRule(string token) => token switch
    {
        Tokens.AdditionOp => new BinaryAdditionOperatorStaticSemantics(),
        Tokens.SubtractionOp => new BinarySubtractionOperatorStaticSemantics(),
        Tokens.MultiplicationOp => new BinaryMultiplicationOperatorStaticSemantics(),
        Tokens.DivisionOp => new BinaryDivisionOperatorStaticSemantics(),
        Tokens.IntegerDivisionOp => new BinaryIntegerDivisionOperatorStaticSematics(),
        Tokens.ModuloOp => new BinaryModuloOperatorStaticSemantics(),
        Tokens.PowerOp => new BinaryExponentOperatorStaticSemantics(),
        Tokens.ConcatOp => new BinaryConcatOperatorStaticSemantics(),
        Tokens.CompareIsOp => new BinaryIsRefEqOperatorStaticSemantics(),
        Tokens.CompareEqualOp or Tokens.CompareNotEqualOp or Tokens.CompareGreaterThanOp
            or Tokens.CompareGreaterThanOrEqualOp or Tokens.CompareLessThanOp
            or Tokens.CompareLessThanOrEqualOp or Tokens.CompareLikeOp => new BinaryRelationalOperatorStaticSemantics(),
        Tokens.LogicalAndOp or Tokens.LogicalOrOp or Tokens.LogicalXOrOp
            or Tokens.LogicalEqvOp or Tokens.LogicalImpOp => new BinaryLogicalOperatorStaticSemantics(token),
        _ => null,
    };

    internal static IStaticSemantics? ResolveUnaryOperatorRule(string token) => token switch
    {
        Tokens.NegationOp => new UnaryNegationOperatorStaticSemantics(),
        Tokens.LogicalNotOp => new UnaryLogicalOperatorStaticSemantics(),
        // MS-VBAL 5.6.6: a pair of parentheses is an operator - around an operand of an operator, the precedence one; anywhere else, the let-coercion one
        // (RD-VBAL §5.6.6) - and either leaves the declared type alone.
        // Without a rule it falls through to the VBUnknownType above, which would lose the type of
        // everything anyone ever wrote parentheses around.
        OperatorSymbolNames.UnaryLetCoerceOp => new UnaryLetCoerceOperatorStaticSemantics(),
        OperatorSymbolNames.UnaryArithmeticPrecedenceOp => new UnaryPrecedenceOperatorStaticSemantics(),
        _ => null,
    };
}
