using RDCore.Runtime.LanguageCore.Binding;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Runtime.Abstract;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using System.Collections.Immutable;

namespace RDCore.Runtime.Semantics;

public sealed partial class RuntimeExpressionEvaluator
{
    // the arguments of the accessor call an assignment is, evaluated ahead of its target in the activation that runs it, until the target is evaluated.
    private (ICallStackFrame? Frame, ArgumentCalls? Calls) _accessorArguments;

    // MS-VBA evaluates an assignment whose target is a call of an accessor as the accessor's call statement, the value its last argument (observed in
    // Excel): the calls among the target's arguments are made first, then those inside the arguments of its owner's member calls, then the value is
    // evaluated, then the other arguments, right to left, and the owner last (EvaluateArgumentsFirst); an accessor bound late, in the order of a
    // call bound late (ArgumentOrder's remarks). MS-VBAL §5.4.3.8 and §5.4.3.9 do not say. The assignment is made with what they evaluated to known,
    // and failed when one of them raised an error; the temporaries they made are put in their order once the owner is evaluated
    // (SettleAccessorArguments).
    internal TResult WithAccessorArgumentsFirst<TState, TResult>(IRuntimeSession session, RuntimeEvaluationContext context, AccessorCall accessor,
        ExpressionNode value, TState state, Func<TState, RuntimeSemanticsEvaluationResult?, TResult> assign)
    {
        var calls = EvaluateArgumentsFirst(session, context, accessor.Owner is { } owner ? BoundTreeOf(session, owner, context) : null, default,
            accessor.Arguments.Add(value), statement: true, accessor.IsLateBound, read: null, out var error, accessor);
        if (calls is null)
        {
            return assign(state, error);
        }

        var outer = _accessorArguments;
        _accessorArguments = (session.CallStack.Current, calls);
        try
        {
            return assign(state, null);
        }
        finally
        {
            _accessorArguments = outer;
            calls.End();
        }
    }

    // whether an expression is a member reached through an Object or a Variant.
    internal bool IsALateBoundMember(IRuntimeSession session, ExpressionNode expression, RuntimeEvaluationContext context)
        => BoundTreeOf(session, expression, context) is BoundMember { IsLateBound: true };

    // the parameter an argument of an assignment's target is given to; null for the value assigned, and when the parameters are not known.
    private VBParameterSymbol? IndexParameterOf(AccessorCall accessor, ExpressionNode argument)
    {
        var parameters = accessor.IndexParameters;
        if (parameters.IsEmpty || MappedArguments(parameters, accessor.Arguments) is not { Mapped: { } mapped } map)
        {
            return null;
        }

        var written = WrittenValueOf(argument);
        for (var i = 0; i < Math.Min(parameters.Length, mapped.Length); i++)
        {
            if (mapped[i] is { } given && ReferenceEquals(WrittenValueOf(given), written))
            {
                return parameters[i];
            }
        }

        return !map.ParamArrayArguments.IsDefaultOrEmpty && map.ParamArrayArguments.Any(given => ReferenceEquals(WrittenValueOf(given), written))
            ? parameters[^1]
            : null;
    }

    // the owner of an assignment's target is evaluated: the temporaries the arguments of the accessor call it is and the owner made are put in their order,
    // when the activation that evaluated them runs the assignment.
    internal void SettleAccessorArguments(IRuntimeSession session)
    {
        if (_accessorArguments is { Calls: { } calls, Frame: var frame } && ReferenceEquals(frame, session.CallStack.Current))
        {
            calls.Settle();
            _accessorArguments = (frame, null);
        }
    }
}
