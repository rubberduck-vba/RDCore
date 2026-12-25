using RDCore.Runtime.Execution.Frames;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Semantics.Statements;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Semantics;

namespace RDCore.Runtime.Execution.External;

/// <summary>
/// What a call that an interceptor answered (<see cref="ExternalCallDecision.Answered"/>) yields at its call site, as though the member had run: the arguments
/// passed by reference that the answer names are written, then its error is raised, or its result is returned as the member's declared type.
/// </summary>
internal static class AnsweredCalls
{
    /// <summary>
    /// Writes the arguments <paramref name="answer"/> names, and gives what the call returns or raises.
    /// </summary>
    /// <param name="session">The session the call is made in.</param>
    /// <param name="expressions">What coerces the values of the answer; <see langword="null"/> for a pipeline that runs no program, which gives them as they are.</param>
    /// <param name="request">The call.</param>
    /// <param name="answer">The interceptor's answer.</param>
    /// <param name="resolver">The session's symbols and their storage.</param>
    /// <returns>
    /// The result or the error of the answer; the error raised when a value cannot be coerced to the type of the argument, or of the member.
    /// </returns>
    public static RuntimeSemanticsEvaluationResult Yield(IRuntimeSession session, RuntimeExpressionEvaluator? expressions, ExternalCallRequest request,
        ExternalCallAnswer answer, IRuntimeSymbolResolver resolver)
    {
        foreach (var assignment in answer.Assignments)
        {
            if (Assign(session, expressions, request, assignment, resolver) is { } failed)
            {
                return failed;
            }
        }

        if (answer.Error is { } error)
        {
            return RuntimeSemanticsEvaluationResult.Error(error);
        }

        // what obtains an object by name returns the object, and a creation, a Sub and a property assigned return nothing.
        var type = request.Obtains is not null ? VBObjectType.TypeInfo
            : request.IsCreation ? null
            : (request.Member as VBReturningMemberSymbol)?.ResolvedType;
        if (type is null or VBVoidType)
        {
            return RuntimeSemanticsEvaluationResult.Success(VBVoidValue.Void);
        }

        return answer.Result is null or VBVoidValue
            ? RuntimeSemanticsEvaluationResult.Success(type.DefaultValue)
            : Coerced(session, expressions, answer.Result, type, request.CallSite);
    }

    // an argument the answer names, written: the variable, the element or the field it was passed by reference. An argument passed by value, or that is an
    // expression, names nothing the caller can see written. Null when the call goes on, or the error it ends with.
    private static RuntimeSemanticsEvaluationResult? Assign(IRuntimeSession session, RuntimeExpressionEvaluator? expressions, ExternalCallRequest request,
        ExternalCallAssignment assignment, IRuntimeSymbolResolver resolver)
    {
        var parameters = MemberParameters.Of(request.Member);
        if (assignment.ArgumentIndex < 0 || assignment.ArgumentIndex >= Math.Min(request.Arguments.Length, parameters.Length))
        {
            return RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.InternalError, request.CallSite,
                $"{request.Describe()} was answered with a value for its argument {assignment.ArgumentIndex}, and it has {request.Arguments.Length}."));
        }

        // a Declare is given the variable of a ByVal String argument too: the function writes the characters it holds (MS-VBAL §5.2.3.5).
        var parameter = parameters[assignment.ArgumentIndex];
        if (!RuntimeProcedureInvoker.IsByRef(parameter.ParameterKind) && !request.IsLibraryImport)
        {
            return null;
        }

        IBindingHandle? variable = null;
        VBType? declared = null;
        VBArrayElementLocation? element = null;
        var argument = request.Arguments[assignment.ArgumentIndex];
        if (argument is CellReference shared)
        {
            (variable, declared, argument) = (shared.Cell, shared.ReferencedType, shared.Cell.Value);
        }

        while (argument is VBRuntimeReference reference && resolver.TryRead(reference, parameter.ResolvedType, out var cell))
        {
            (variable, element, argument) = (cell, reference.Element, cell.Value);
            declared ??= reference.DeclaredType;
        }

        if (variable is null)
        {
            return null;
        }

        // MS-VBAL §5.3.1.11: a variable passed to a Variant parameter, or to As Any, keeps its own type.
        var coerced = Coerced(session, expressions, assignment.Value, declared ?? parameter.ResolvedType, request.CallSite);
        if (!coerced.IsSuccess)
        {
            return coerced;
        }

        var written = coerced.Result!;
        if (element is not null)
        {
            LetAssignmentEvaluator.StoreElement(session, element.Array, element.Subscripts, written);
            return null;
        }

        // the variable lets go of the objects it held, and holds the ones it is given (ObjectReferences).
        var before = ObjectReferences.HeldIn(session, variable);
        if (!SymbolAddressTable.TryLetRecordInPlace(variable, written))
        {
            variable.Store(resolver, ObjectReferences.Boxed(written), !written.IsIndeterminate);
        }

        ObjectReferences.Rebind(session, variable, before);
        return null;
    }

    // a value of an answer as a type, and a copy of it: an interceptor may give the same array or record to every call.
    private static RuntimeSemanticsEvaluationResult Coerced(IRuntimeSession session, RuntimeExpressionEvaluator? expressions, VBTypedValue value, VBType type,
        SourceLocation site)
    {
        var coerced = expressions is null || type is VBUnknownType
            ? RuntimeSemanticsEvaluationResult.Success(value)
            : expressions.CoerceGiven(session, value, type, site);
        return coerced.IsSuccess ? RuntimeSemanticsEvaluationResult.Success(DataValues.Copy(coerced.Result!)) : coerced;
    }
}
