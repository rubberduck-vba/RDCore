using System.Diagnostics;
using RDCore.Runtime.Execution.Frames;
using RDCore.Runtime.LanguageCore.Instructions;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;

namespace RDCore.Runtime.Compiled;

public sealed partial class CompiledActivation
{
    // what compiled code evaluated of the instruction it hands the activation to the interpreter in the middle of, each by where it is in its statement.
    private List<(int Index, ScalarPayload Value)>? _knowns;

    // the objects calls of the instruction returned, each by where the call is in its statement: held by the statement's temporaries, not by these.
    private List<(int Index, VBTypedValue Value)>? _knownObjects;

    /// <summary>
    /// Keeps what compiled code evaluated of an instruction that calls inside an expression, for the interpreter it hands the activation to after the call.
    /// </summary>
    /// <param name="syntax">Where the call, or the variable read, is in the instruction's statement (<c>KnownOperands.IndexOf</c>).</param>
    /// <param name="kind">The kind of what it evaluated to.</param>
    /// <param name="integral">The payload, of an integral kind.</param>
    /// <param name="floating">The payload, of a floating-point kind.</param>
    public void Know(int syntax, ScalarKind kind, long integral, double floating)
        => (_knowns ??= []).Add((syntax, new ScalarPayload(ScalarKinds.TypeOf(kind), integral, floating)));

    /// <summary>
    /// Keeps what a function or a member of the standard library with a scalar return type returned in an instruction that calls inside an expression, as
    /// <see cref="Know"/> keeps a payload: a call made after it may change what it read.
    /// </summary>
    /// <param name="syntax">Where the call is in the instruction's statement (<c>KnownOperands.IndexOf</c>).</param>
    /// <param name="value">What it returned.</param>
    public void KnowPayload(int syntax, VariantPayload value) => (_knowns ??= []).Add((syntax, value.Value));

    /// <summary>
    /// Keeps the text of a <c>String</c> argument compiled code evaluated in an instruction that calls inside an expression, for the interpreter it hands the
    /// activation to after a call, which may have changed what the text was read from.
    /// </summary>
    /// <param name="syntax">Where the argument is in the instruction's statement (<c>KnownOperands.IndexOf</c>).</param>
    /// <param name="text">The text; <see langword="null"/> for <c>vbNullString</c>.</param>
    public void KnowText(int syntax, string? text)
        => (_knownObjects ??= []).Add((syntax, text is null ? VBStringValue.VBNullString : new VBStringValue(text)));

    /// <summary>
    /// Keeps the object a call of an instruction returned (<see cref="TakeReturnedObject"/>) for the interpreter it hands the activation to after the call,
    /// as <see cref="Know"/> keeps a payload: the interpreter does not make the call again. The statement's temporaries hold an object until the
    /// instruction is over.
    /// </summary>
    /// <param name="syntax">Where the call is in the instruction's statement (<c>KnownOperands.IndexOf</c>).</param>
    /// <param name="returned">The object, or the reference to it, as <see cref="TakeReturnedObject"/> took it.</param>
    public void KnowObject(int syntax, object? returned)
    {
        if ((returned is IRuntimeValue reference ? ObjectOperations.ValueOf(reference) : returned as VBTypedValue) is { } value)
        {
            (_knownObjects ??= []).Add((syntax, value));
        }
    }

    /// <summary>
    /// Keeps what a call of an instruction returned of the <c>Variant</c> type (<see cref="TakeReturnedPayload"/>), for the interpreter it hands the
    /// activation to after the call, as <see cref="KnowObject"/> keeps it: the value as the call returned it, or, of a call made directly that returned a
    /// payload, a <c>Variant</c> holding the payload, made for it.
    /// </summary>
    /// <param name="syntax">Where the call is in the instruction's statement (<c>KnownOperands.IndexOf</c>).</param>
    /// <param name="returned">The value, as <see cref="TakeReturnedPayload"/> took it; <see langword="null"/> when the call returned a payload.</param>
    /// <param name="value">The payload, as <see cref="TakeReturnedPayload"/> took it.</param>
    public void KnowReturned(int syntax, object? returned, VariantPayload value)
        => KnowObject(syntax, returned ?? VariantOf(value.Value, VBVariantType.TypeInfo));

    // the payload of a value of a scalar type the last call of a function that returns a Variant returned, made directly, with no frame (CallUse.Value):
    // taken as it is (TakeReturnedPayload), or as a Variant holding it (TakeReturnedValue).
    private ScalarPayload _returnedPayload;
    private bool _returnsPayload;

    // what the last call returned that is taken as a Variant: the payload kept, made a Variant holding it, or what was returned.
    private VBTypedValue? TakeReturnedVariant()
    {
        if (!_returnsPayload)
        {
            return _returnedObject;
        }

        _returnsPayload = false;
        return VariantOf(_returnedPayload, VBVariantType.TypeInfo);
    }

    // what the last call of a function or a Property Get that returns an object returned (CallUse.Object): a value, of a call through the invoker or of one
    // whose activation had a frame; the reference alone, of a call made directly with no frame.
    private VBTypedValue? _returnedObject;
    private IRuntimeValue? _returnedReference;

    /// <summary>
    /// Takes what the call just made returned, of a function or a <c>Property Get</c> that returns an object (<see cref="CallUse.Object"/>):
    /// the statement's temporaries hold it until the statement is over, as they hold what a call the interpreter makes returns (MS-VBAL §5.3.1.10).
    /// </summary>
    /// <param name="site">The number of the call among the body's calls for an object, whose cell is <paramref name="cell"/>.</param>
    /// <param name="cell">A cell that refers to the object, as an object variable's does, which compiled code reads a member of the object through; the
    /// reference is the temporary's, and not counted again. Each site has a cell of its own in the activation, which the site's next call is given again:
    /// what reads it reads its value, and holds it only while the statement runs.</param>
    /// <returns>The object, as the call returned it, or the reference to it, which the interpreter is given when the statement is handed to it
    /// (<see cref="KnowObject"/>).</returns>
    public object? TakeReturnedObject(int site, out object? cell)
    {
        if (_returnedReference is { } reference)
        {
            _returnedReference = null;
            cell = CellAt(ref _returnedCells, site, reference);
            return reference;
        }

        var returned = _returnedObject;
        _returnedObject = null;
        cell = returned is null ? null : CellAt(ref _returnedCells, site, returned.RuntimeValue);
        return returned;
    }

    // the cells of the body's calls for an object, by site (TakeReturnedObject): made as each site is first reached, and kept with the activation.
    private ValueBindingHandle?[]? _returnedCells;

    // the cell of a site among cells, made as the site is first reached and kept with the activation, given value.
    private static ValueBindingHandle CellAt(ref ValueBindingHandle?[]? cells, int site, IRuntimeValue value)
    {
        if (cells is null || site >= cells.Length)
        {
            Array.Resize(ref cells, site + 1);
        }

        if (cells[site] is { } cell)
        {
            cell.Store(value, isKnown: true);
            return cell;
        }

        return cells[site] = new ValueBindingHandle(value);
    }

    /// <summary>
    /// Keeps the <c>String</c> a call of an instruction returned (<see cref="TakeReturnedText"/>), for the interpreter it hands the activation to after the
    /// call, as <see cref="KnowObject"/> keeps it: the value as the call returned it, or, of a call made directly that returned a text, a <c>String</c> of
    /// the text, made for it.
    /// </summary>
    /// <param name="syntax">Where the call is in the instruction's statement (<c>KnownOperands.IndexOf</c>).</param>
    /// <param name="returned">The <c>String</c>, as <see cref="TakeReturnedText"/> took it; <see langword="null"/> when the call returned a text.</param>
    /// <param name="text">The text, as <see cref="TakeReturnedText"/> took it.</param>
    public void KnowReturnedText(int syntax, object? returned, string? text) => KnowObject(syntax, returned ?? TextValue(text));

    // what the last call of a function or a Property Get that returns a String returned (CallUse.Text): a value, of a call through the invoker or of one
    // whose activation had a frame; the text alone, of a call made directly with no frame.
    private VBTypedValue? _returnedText;
    private string? _returnedOwnText;
    private bool _returnsOwnText;

    /// <summary>
    /// Takes what the call just made returned, of a function or a <c>Property Get</c> that returns a <c>String</c> (<see cref="CallUse.Text"/>),
    /// inside the text of an expression (MS-VBAL §5.6.9.4): its text, as the interpreter's call returns it.
    /// </summary>
    /// <param name="returned">The <c>String</c>, as the call returned it, which the interpreter is given when the statement is handed to it
    /// (<see cref="KnowReturnedText"/>); <see langword="null"/> when the call returned a text.</param>
    /// <param name="text">Its text; <see langword="null"/> for <c>vbNullString</c>.</param>
    /// <returns>Whether what the call returned holds a text compiled code reads; when not, the interpreter is given it, and goes on with the
    /// statement.</returns>
    public bool TakeReturnedText(out object? returned, out string? text)
    {
        if (_returnsOwnText)
        {
            (returned, text, _returnedOwnText, _returnsOwnText) = (null, _returnedOwnText, null, false);
            return true;
        }

        var value = _returnedText;
        _returnedText = null;
        returned = value;
        if (value?.RuntimeValue is VBRuntimeValue<string> held)
        {
            text = held.StoredValue;
            return true;
        }

        text = null;
        return false;
    }

    /// <summary>
    /// Takes what the call just made returned, of a function or a <c>Property Get</c> of the workspace that returns a <c>Variant</c>
    /// (<see cref="CallUse.Value"/>), inside an expression compiled code evaluates on payloads (<see cref="CallValueNode"/>): the payload of the
    /// value of a scalar type it holds, of its own subtype.
    /// </summary>
    /// <param name="returned">The value, as the call returned it, which the interpreter is given when the statement is handed to it
    /// (<see cref="KnowObject"/>).</param>
    /// <param name="value">The payload of the value; the default when it is of no scalar type.</param>
    /// <returns>Whether what the call returned holds a value of a scalar type; when not (a <c>String</c>, <c>Empty</c>, <c>Null</c>, an object, an array),
    /// the interpreter is given it, and goes on with the statement.</returns>
    public bool TakeReturnedPayload(out object? returned, out VariantPayload value)
    {
        if (_returnsPayload)
        {
            (returned, value, _returnsPayload) = (null, new VariantPayload(_returnedPayload), false);
            return true;
        }

        var held = _returnedObject;
        _returnedObject = null;
        returned = held;
        value = default;
        var inner = held is VBVariantValue { TypedValue: var wrapped } ? wrapped : held;
        if (inner is null or VBVariantValue || !ScalarPayload.TryOf(inner, out var payload))
        {
            return false;
        }

        value = new VariantPayload(payload);
        return true;
    }

    // the frame given what compiled code evaluated of the instruction at pc, which the interpreter runs from the middle (inside); nothing, when it runs the
    // instruction from its start (with the error of a call), which the activation's handler is given. False when what was evaluated names nothing of the
    // instruction: the interpreter would evaluate it again, and make its calls a second time.
    private bool HandKnowns(CallStackFrame frame, InstructionList list, int pc, bool inside)
    {
        if (!HasKnowns)
        {
            return true;
        }

        try
        {
            if (!inside)
            {
                return true;
            }

            if (pc < list.Items.Length && list.Items[pc].Node is { } statement
                && KnownOperands.Of(statement, (IReadOnlyList<(int, ScalarPayload)>?)_knowns ?? [], _knownObjects) is { } operands)
            {
                frame.Know(operands);
                return true;
            }

            Debug.Fail($"what compiled code evaluated of the instruction at {pc} names nothing of it");
            return false;
        }
        finally
        {
            _knowns?.Clear();
            _knownObjects?.Clear();
        }
    }

    private bool HasKnowns => _knowns is { Count: > 0 } || _knownObjects is { Count: > 0 };
}
