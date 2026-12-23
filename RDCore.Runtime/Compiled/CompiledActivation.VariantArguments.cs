using RDCore.Runtime.Execution;
using RDCore.SDK.Semantics;
using RDCore.Runtime.Execution.Frames;
using RDCore.Runtime.Semantics;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using System.Runtime.CompilerServices;

namespace RDCore.Runtime.Compiled;

// what compiled code gives a Variant parameter: of a procedure of the workspace it calls, the address of a Variant variable, or the array of Variants a
// ParamArray collects; of a function or a member of the standard library, what a call of the workspace returned.
public sealed partial class CompiledActivation
{
    // the array of the ParamArray of the call compiled code is making, as its elements are given (BeginParamArray); none once the call is given it.
    private VBResizableArrayValue? _collected;

    /// <summary>
    /// Begins the array of the <c>ParamArray</c> of the call compiled code is about to make (MS-VBAL §5.3.1.5): a 0-based array of
    /// <paramref name="count"/> <c>Variant</c>s, of one dimension even when it collects nothing (<c>UBound</c> of it is -1), made as the interpreter makes
    /// it (<c>RuntimeProcedureInvoker.NewParamArray</c>), resizable. Each element is given in order (<see cref="CollectReference"/>,
    /// <see cref="CollectVariantReference"/>, <see cref="CollectText"/>, <see cref="CollectValue"/>), and the call is given the array
    /// (<see cref="SetParamArray"/>).
    /// </summary>
    /// <param name="count">How many arguments it collects.</param>
    /// <returns>
    /// <see langword="false"/> when the interpreter collects them: the session is being analyzed, and the interpreter refers to a variable through its
    /// address rather than its cell.
    /// </returns>
    public bool BeginParamArray(int count)
    {
        if (FailsAccessAtRandom() || _executor.Expressions.Observation is not null || _executor.Expressions.AssumesVariables)
        {
            return false;
        }

        _collected = RuntimeProcedureInvoker.NewParamArray(count);
        return true;
    }

    /// <summary>
    /// Gives the element at <paramref name="at"/> of the <c>ParamArray</c> begun (<see cref="BeginParamArray"/>) a variable of a scalar type of the
    /// activation, passed by reference: the element refers to the variable's cell, as the type it is declared (<c>VariantReferenceBindingHandle</c>), so
    /// that what the callee assigns the element, let-coerced to that type, is what the variable holds after the call.
    /// </summary>
    /// <param name="at">The element's index.</param>
    /// <param name="cell">The cell of the variable, which holds it from the start of the activation.</param>
    /// <param name="slot">The slot of the variable, whose declared type the element knows.</param>
    public void CollectReference(int at, object cell, int slot)
        => _collected!.TrySetElement(new VariantReferenceBindingHandle(Unsafe.As<ScalarCell>(cell), ((ITypedSymbol)_body.SlotSymbols[slot]).ResolvedType), at);

    /// <summary>
    /// Gives the element at <paramref name="at"/> of the <c>ParamArray</c> begun a <c>Variant</c> variable of the activation, passed by reference: the element
    /// refers to the cell its frame holds it in, which compiled code reads it from.
    /// </summary>
    /// <param name="at">The element's index.</param>
    /// <param name="cell">The Variant's cell; <see langword="null"/> when its frame holds it in no Variant's cell.</param>
    /// <returns><see langword="false"/> when there is no cell: the interpreter collects the arguments and makes the call.</returns>
    public bool CollectVariantReference(int at, object? cell)
    {
        if (cell is null)
        {
            return false;
        }

        _collected!.TrySetElement(new VariantReferenceBindingHandle(Unsafe.As<VariantCell>(cell), VBVariantType.TypeInfo), at);
        return true;
    }

    /// <summary>
    /// Gives the element at <paramref name="at"/> of the <c>ParamArray</c> begun a copy of <paramref name="text"/>: a <c>Variant</c> that holds the
    /// <c>String</c>, as a Let of it to a Variant makes it (MS-VBAL §5.5.1.2.12).
    /// </summary>
    /// <param name="at">The element's index.</param>
    /// <param name="text">The text; <see langword="null"/> for <c>vbNullString</c>.</param>
    public void CollectText(int at, string? text)
        => _collected!.TrySetElement(VariantCell.Of(new VBRuntimeVariantValue(VBStringType.TypeInfo.VarType(), new VBStringValue(text!))), at);

    /// <summary>
    /// Gives the element at <paramref name="at"/> of the <c>ParamArray</c> begun a copy of a value of a scalar type: a <c>Variant</c> that holds it as that
    /// type, as a Let of it to a Variant makes it (MS-VBAL §5.5.1.2.12).
    /// </summary>
    /// <param name="at">The element's index.</param>
    /// <param name="kind">The value's kind.</param>
    /// <param name="integral">The value, when <paramref name="kind"/> is integral.</param>
    /// <param name="floating">The value, when <paramref name="kind"/> is floating-point.</param>
    public void CollectValue(int at, ScalarKind kind, long integral, double floating)
        => _collected!.TrySetElement(VariantCell.Of(new ScalarPayload(ScalarKinds.TypeOf(kind), integral, floating)), at);

    /// <summary>
    /// Gives the argument at <paramref name="index"/> of the call compiled code is about to make, of its <c>ParamArray</c> parameter: the array its elements
    /// were given to (<see cref="BeginParamArray"/>), as the interpreter gives it.
    /// </summary>
    /// <param name="index">The argument's position in the callee's parameter list.</param>
    public void SetParamArray(int index)
    {
        SetReference(index, new VBRuntimeValue<VBRuntimeArrayValue>(new VBRuntimeArrayValue(_collected!)));
        _collected = null;
    }

    /// <summary>
    /// Gives the argument at <paramref name="index"/> of the call compiled code is about to make, of a <c>Variant</c> parameter passed by reference given a
    /// <c>Variant</c> variable or parameter of the activation: the variable's address, as the interpreter passes it (MS-VBAL §5.3.1.11,
    /// <c>RuntimeExpressionEvaluator.TryReferenceTo</c>), with the type of the variable a reference parameter is bound to. The parameter is a second name for
    /// the variable, so what the callee assigns it is what the variable holds after the call, in the cell compiled code reads it from. The parameter is the
    /// one of the member the call invokes, which <see cref="CanCallMember"/> found for a call of a member of an object.
    /// </summary>
    /// <param name="index">The argument's position in the callee's parameter list, after its <c>Me</c>.</param>
    /// <param name="callee">The number of the call among the body's callees.</param>
    /// <param name="slot">The slot of the variable given.</param>
    /// <returns><see langword="false"/> when the variable cannot be given an address: the interpreter then makes the call.</returns>
    public bool SetVariantReference(int index, int callee, int slot)
    {
        var called = _body.Callees[callee];
        var parameters = MemberParameters.Of(called.Site is not null || called.CallsOwnMember ? _member! : called.Procedure);
        var first = parameters is [{ IsImplicitMe: true }, ..] ? 1 : 0;
        if (FailsAccessAtRandom() || !RuntimeExpressionEvaluator.TryReferenceTo(Frame, _body.SlotSymbols[slot], parameters[first + index], out var reference))
        {
            Array.Clear(_references);
            return false;
        }

        SetReference(index, reference);
        return true;
    }

    /// <summary>
    /// Gives the argument at <paramref name="index"/> of the call of a member of an object compiled code is about to make, of a parameter passed by
    /// reference given a variable of a scalar type of the activation (MS-VBAL §5.3.1.11): its cell, to a member the workspace's invoker runs, which is what
    /// reads a cell reference; its address, to a member of a library or of a server, as the interpreter gives it (<see cref="SetVariantReference"/>).
    /// </summary>
    /// <param name="index">The argument's position in the callee's parameter list, after its <c>Me</c>.</param>
    /// <param name="cell">The cell of the variable.</param>
    /// <param name="callee">The number of the call among the body's callees.</param>
    /// <param name="slot">The slot of the variable given.</param>
    /// <returns><see langword="false"/> when the variable cannot be given an address: the interpreter then makes the call.</returns>
    public bool SetScalarReference(int index, object cell, int callee, int slot)
    {
        if (_executor.Expressions.ScalarInvokerOf(_member!) is null)
        {
            return SetVariantReference(index, callee, slot);
        }

        SetReference(index, cell);
        return true;
    }

    /// <summary>
    /// Takes what the call just made returned, of a function or a <c>Property Get</c> that returns a <c>String</c> or a <c>Variant</c>
    /// (<see cref="CallUse.Value"/>), the argument at <paramref name="index"/> of the function or the member of the standard library numbered
    /// <paramref name="library"/> of the body: given to its <c>Variant</c> parameter, which takes it by value, as the interpreter gives a parameter what its
    /// argument evaluated to (<c>RuntimeExpressionEvaluator.BindArgumentValue</c>). The statement's temporaries hold what the call returned until the
    /// statement is over, as they hold what a call the interpreter makes returns.
    /// </summary>
    /// <param name="pc">The offset of the instruction that makes the calls.</param>
    /// <param name="library">The number of the library's call among the body's libraries.</param>
    /// <param name="index">The argument's position in the library's parameter list, after its implicit <c>Me</c>.</param>
    /// <param name="syntax">Where the call is in the instruction's statement (<c>KnownOperands.IndexOf</c>), where an error giving it is raised.</param>
    /// <param name="argument">What the parameter is given; <see langword="null"/> when giving it raised an error, which the interpreter is given.</param>
    /// <returns>What the call returned, which the interpreter is given known when the instruction is handed to it (<see cref="KnowObject"/>).</returns>
    public object? TakeReturnedValue(int pc, int library, int index, int syntax, out IRuntimeValue? argument)
    {
        argument = null;
        var returned = TakeReturnedVariant();
        _returnedObject = null;
        if (returned is null || _list.Items[pc].Node is not { } statement || KnownOperands.At(statement, syntax) is not ExpressionNode written)
        {
            _failed = RuntimeExecutionOutcome.InternalError;
            return returned;
        }

        if (_executor.Expressions.BindArgumentValue(_session, ContextAt(pc), _body.Libraries[library].Parameters[index], written, returned, out var bound) is { } error)
        {
            Fail(error);
            return returned;
        }

        argument = bound;
        return returned;
    }
}
