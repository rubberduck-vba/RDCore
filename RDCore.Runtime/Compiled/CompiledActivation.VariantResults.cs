using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.Frames;
using RDCore.Runtime.Semantics.Statements;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;

namespace RDCore.Runtime.Compiled;

// what compiled code does of a function result of the Variant type, or of the String type: its own, assigned (and a Variant read) where its frame holds
// it; and what a call returned, which the statement that made the call assigns, then lets go of.
public sealed partial class CompiledActivation
{
    /// <summary>
    /// Assigns the function result variable, of the <c>Variant</c> type, the payload <paramref name="value"/>, of its own subtype (MS-VBAL §5.3.1,
    /// §5.5.1.2.12): as the interpreter assigns it, converted by the plan of its let-coercion, in the frame's result cell
    /// (<c>ObjectReferences.AssignResult</c>), which holds it until the function returns it; or held by the activation while it has no frame, which then
    /// holds no object.
    /// </summary>
    /// <param name="value">The payload assigned.</param>
    /// <returns>
    /// <see langword="false"/> when the interpreter runs the statement: the result held an object that letting go of would destroy, whose <c>Terminate</c>
    /// is the interpreter's to run (MS-VBAL §5.3.1.10), or the value is not one the plan converts.
    /// </returns>
    public bool TryAssignResultVariant(VariantPayload value)
    {
        if (FailsAccessAtRandom())
        {
            return false;
        }

        if (_frame is null)
        {
            (_result, _hasResult) = (value.Value, true);
            return true;
        }

        if (_frame is not { Procedure: ITypedSymbol function } frame || VariantOf(value.Value, function.ResolvedType) is not { } converted
            || Destroys(ObjectReferences.HeldIn(_session, frame.ResultCell)))
        {
            return false;
        }

        frame.ReturnValue = ObjectReferences.AssignResult(_session, frame.ResultCell, converted);
        return true;
    }

    // the payload as the function result variable of type holds it, converted by the plan of its let-coercion, as the interpreter assigns it; none when the
    // plan does not convert it.
    private VBTypedValue? VariantOf(ScalarPayload payload, SDK.Model.Types.Abstract.VBType type)
        => _executor.Expressions.TryConvertUnobserved(payload.Type.CreateValue(new ValueBindingHandle(payload.Box())), type, out var converted)
            ? converted
            : null;

    // the Variant the function result variable holds while the activation has no frame: the payload it was last assigned, or Empty before it is first
    // assigned, as the invoker seeds a frame's (MS-VBAL §5.3.1).
    private VBTypedValue HeldResultVariant()
    {
        var type = ((VBReturningMemberSymbol)(_entered ?? _procedure)!).ResolvedType;
        return _hasResult && VariantOf(_result, type) is { } held ? held : type.DefaultValue;
    }

    /// <summary>
    /// Assigns the function result variable, of the <c>String</c> type, the text <paramref name="text"/> as it is (MS-VBAL §5.3.1, §5.4.3.8): as the
    /// interpreter assigns it, where the frame holds it, or the activation while it has none, until the function returns it.
    /// </summary>
    /// <param name="text">The text assigned; <see langword="null"/> for <c>vbNullString</c>.</param>
    /// <returns><see langword="false"/> when the interpreter runs the statement: only under the random failed accesses.</returns>
    public bool TryAssignResultText(string? text)
    {
        if (FailsAccessAtRandom())
        {
            return false;
        }

        if (_frame is { } frame)
        {
            frame.ReturnValue = ObjectReferences.AssignResult(_session, frame.ResultCell, TextValue(text));
        }
        else
        {
            (_resultText, _hasResult) = (text, true);
        }

        return true;
    }

    /// <summary>
    /// Assigns the function result variable, of the <c>Variant</c> type, what the Variant held in <paramref name="source"/> holds, when that is a
    /// <c>String</c> or <c>Null</c>: a copy of it (MS-VBAL §5.3.1, §5.5.1.2.12), as the interpreter assigns it, in the frame's result cell, which holds it
    /// until the function returns it. A value of a scalar type is assigned as a payload (<see cref="TryAssignResultVariant"/>).
    /// </summary>
    /// <param name="source">The cell of the Variant read; <see langword="null"/> when its frame holds it in no Variant's cell.</param>
    /// <returns>
    /// <see langword="false"/> when the interpreter runs the statement: the source holds anything else, or a value compiled code does not read
    /// (<see cref="VariantOperations.CopyTextOrNull"/>); an analysis observes the evaluation; or the result held an object that letting go of would destroy,
    /// whose <c>Terminate</c> is the interpreter's to run (MS-VBAL §5.3.1.10).
    /// </returns>
    public bool TryAssignResultTextOrNull(object? source)
    {
        if (!VariantOperations.TextOrNullOf(source, out var text, out var isNull) || FailsAccessAtRandom()
            || _executor.Expressions is { Observation: not null } or { AssumesVariables: true }
            || Frame is not { Procedure: ITypedSymbol { ResolvedType: SDK.Model.Types.VBVariantType } } frame
            || Destroys(ObjectReferences.HeldIn(_session, frame.ResultCell)))
        {
            return false;
        }

        // the copy is the Variant's value as it is, which its let-coercion to the Variant type leaves as it is (MS-VBAL §5.5.1.2.12).
        VBTypedValue value = isNull ? VBNullValue.Null : new VBStringValue(new ValueBindingHandle(new VBRuntimeValue<string>(text!)));
        frame.ReturnValue = ObjectReferences.AssignResult(_session, frame.ResultCell, new VBVariantValue(value));
        return true;
    }

    /// <summary>
    /// The text the function result variable, of the <c>String</c> type, holds, read where the function names it in its own body (MS-VBAL §5.3.1): the
    /// zero-length string of its type's default before it is first assigned, then the text it was last assigned.
    /// </summary>
    /// <param name="text">The text read; <see langword="null"/> for <c>vbNullString</c>.</param>
    /// <returns><see langword="false"/> when the interpreter reads it: the frame holds no known text.</returns>
    public bool TryReadResultText(out string? text)
    {
        text = null;
        if (FailsAccessAtRandom()
            || (_frame is { } frame ? frame.ReturnValue : HeldResultText())
                is not VBStringValue { IsIndeterminate: false, RuntimeValue: VBRuntimeValue<string> held })
        {
            return false;
        }

        text = held.StoredValue;
        return true;
    }

    // the String the function result variable holds while the activation has no frame: the text it was last assigned, or its type's default before it is
    // first assigned, as the invoker seeds a frame's (MS-VBAL §5.3.1).
    private VBTypedValue HeldResultText()
        => _hasResult ? TextValue(_resultText) : ((VBReturningMemberSymbol)(_entered ?? _procedure)!).ResolvedType.DefaultValue;

    private static VBStringValue TextValue(string? text) => new(new ValueBindingHandle(new VBRuntimeValue<string>(text!)));

    /// <summary>
    /// The payload the function result variable, of the <c>Variant</c> type, holds, when it holds one: a known value of a scalar type. When it holds
    /// anything else (<c>Empty</c> before it is first assigned, <c>Null</c>, a <c>String</c>, an object, an array), the interpreter reads it. While the
    /// activation has no frame, it holds the payload it was last assigned, or nothing before it is first assigned.
    /// </summary>
    /// <param name="value">The payload read.</param>
    /// <returns>Whether the result holds a payload compiled code reads.</returns>
    public bool TryReadResultVariant(out VariantPayload value)
    {
        value = default;
        if (FailsAccessAtRandom())
        {
            return false;
        }

        if (_frame is null)
        {
            value = new VariantPayload(_result);
            return _hasResult;
        }

        if (_frame.ReturnValue is not { IsIndeterminate: false } held)
        {
            return false;
        }

        var inner = held is VBVariantValue { TypedValue: var wrapped } ? wrapped : held;
        // an array is no payload, and the empty one an Erase makes has no value to read.
        if (inner is VBVariantValue or VBArrayValue || !ScalarPayload.TryOf(inner.TypeInfo, inner.RuntimeValue, out var payload))
        {
            return false;
        }

        value = new VariantPayload(payload);
        return true;
    }

    // the temporaries of the session when the statement compiled code is running began (BeginStatement): what its calls return is held from then until
    // the statement is over (ObjectReferences.HoldTemporarily), as the interpreter holds it.
    private int _statementTemporaries;

    /// <summary>
    /// Begins a statement whose calls return what the session holds as its temporaries (<see cref="CompiledCallee.HoldsWhatItReturns"/>), before its
    /// first call: what they return is held until <see cref="EndStatement"/>, as the interpreter holds a statement's temporaries.
    /// </summary>
    public void BeginStatement() => (_statementTemporaries, _inStatement) = (_session.Objects.TemporaryCount, true);

    /// <summary>
    /// Ends the statement <see cref="BeginStatement"/> began, once it assigned what it assigns: what its calls returned is let go of, as the interpreter
    /// lets go of a statement's temporaries before the next instruction, which is where an object only they held is destroyed.
    /// </summary>
    /// <param name="next">The offset of the next instruction, where the activation is located meanwhile.</param>
    public void EndStatement(int next)
    {
        _inStatement = false;
        LetGoBefore(next, _statementTemporaries);
    }

    // the temporaries above mark let go of before the instruction at next: a Class_Terminate that runs sees the activation there
    // (CallStackFrame.LetsGoBefore).
    private void LetGoBefore(int next, int mark)
    {
        if (_session.Objects.TemporaryCount <= mark)
        {
            return;
        }

        LocateBefore(next);
        try
        {
            ObjectReferences.ReleaseTemporaries(_session, mark);
        }
        finally
        {
            LocateBefore(null);
        }
    }

    // the frame says it, or says it once the activation has one (MakeFrame).
    private void LocateBefore(int? next)
    {
        _letsGoBefore = next;
        if (_frame is { } frame)
        {
            frame.LetsGoBefore = next;
        }
    }

    private int? _letsGoBefore;

    // whether a statement compiled code began is not over: one handed to the interpreter is the interpreter's to end.
    private bool _inStatement;

    // the temporaries the statement compiled code hands to the interpreter holds (ProcedureExecutor.Run), which the interpreter lets go of when it is over;
    // none of a statement that was not begun, or is over.
    private int? HandStatement()
    {
        var held = _inStatement ? _statementTemporaries : (int?)null;
        _inStatement = false;
        return held;
    }

    // the statement of a call that raised an error, or whose result's assignment did, ends as the interpreter ends it (ProcedureExecutor.RunInstructions):
    // what it held is let go of before the error is handled - unless the program stopped, which lets go of nothing.
    private void EndStatementAfter(CompiledCallee called, RuntimeExecutionOutcome failed)
    {
        if (called.HoldsWhatItReturns && failed.Kind is not (RuntimeExecutionOutcomeKind.Break or RuntimeExecutionOutcomeKind.Halt))
        {
            _inStatement = false;
            ObjectReferences.ReleaseTemporaries(_session, _statementTemporaries);
        }
    }

    // what a call returned, assigned when its statement assigns it (CallUse.Assigned), as the interpreter assigns the value of a statement's
    // expression (StatementRuntimeSemanticsProvider.AssignValue) - to a Variant, whatever it holds, or to a member of an object - before the statement
    // ends, in the context the interpreter evaluates the statement in (ContextAt). An error the assignment raises is the statement's, which the interpreter
    // is given at the call (AfterFailedCall): the call is not made again.
    private bool AssignReturned(CompiledCallee called, VBTypedValue? returned)
    {
        if (called.Use is not CallUse.Assigned)
        {
            return true;
        }

        var pc = _frame?.Pc ?? _pc;
        var outcome = returned is not null && _executor.Statements is StatementRuntimeSemanticsProvider statements
            && _list.Items[pc].Node is AssignmentStatementNode assignment
                ? statements.AssignValue(_session, ContextAt(pc), assignment, returned)
                : RuntimeExecutionOutcome.InternalError;
        if (outcome.Kind is RuntimeExecutionOutcomeKind.Next)
        {
            return true;
        }

        EndStatementAfter(called, outcome);
        _failed = outcome;
        return false;
    }

    // what an activation a call entered directly returned (ReturnedDirectly): the frame's function result, or what the activation holds while it has none.
    private static VBTypedValue? ReturnedBy(CompiledActivation callee) => callee._frame is { } frame ? frame.ReturnValue : callee.HeldResult();

    // the function result variable of an activation without a frame: the object its own result cell holds (OwnResult), its text, its Variant, or its
    // payload; none when it holds no payload, or the procedure is not a function.
    private VBTypedValue? HeldResult()
        => _body.ResultIsObject ? OwnResult()
            : _body.ResultIsText ? HeldResultText()
            : _body.ResultIsVariant ? HeldResultVariant()
            : TryReadResult(out var payload) ? payload.Typed()
            : null;
}
