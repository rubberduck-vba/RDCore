using RDCore.External.Protocol;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.External;
using RDCore.Runtime.LanguageCore.Binding;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Semantics;
using System.Collections.Immutable;

namespace RDCore.Runtime.Compiled;

// what compiled code does of a call of a Declare'd procedure (MS-VBAL §5.2.3.5) of a library the execution policy trusts: it calls the function in the
// process that runs the program, with each argument as the native word DeclaredProcedureProvider describes it as (CompiledActivation.CallNative), where
// the session's trusted libraries run there. Any other call of a Declare is the interpreter's, as a support call or a stepped statement.
internal sealed partial class ProcedureAnalysis
{
    /// <summary>
    /// The calls of procedures declared with <c>Declare</c> the body makes itself, by the number its steps know each by (<see cref="NativeCallStep"/>).
    /// </summary>
    public List<CompiledNativeCall> Natives { get; } = [];

    // a call statement of a Declare, or the whole value a scalar variable of the activation (result, its slot) or the function result variable (result -1)
    // is assigned, of the kind the variable is (resultKind): a call compiled code makes when it may be made in the process that runs the program
    // (ExternalCallPipeline.InProcessDeclaresOf: the host allows it, the policy trusts the library and the function and lets its calls through, and nothing
    // else sees them), outside an instruction that calls inside an expression, and when each argument is one it passes (NativeArgumentOf). A Function
    // returns a number, which a statement lets go of. None of anything else: the interpreter makes the call, as it always does.
    private NativeCallStep? NativeCallOf(int offset, BoundNode call, int result, ScalarKind? resultKind)
    {
        var (member, bound) = call switch
        {
            BoundCall { Procedure: VBTypeMemberSymbol called, BoundArguments: { } arguments, ResultType: null } => (called, arguments),
            BoundName { Symbol: VBTypeMemberSymbol named } => (named, ImmutableArray<BoundArgument>.Empty),
            _ => default,
        };
        if (member is null || !IsDeclared(member) || _nesting is not null
            || _evaluator.Bindings is not RuntimeCallableBindingFactory { External: ExternalCallPipeline pipeline } || pipeline.InProcessDeclaresOf(member) is null)
        {
            return null;
        }

        var returned = member is VBExternalFunctionMemberSymbol { ResolvedType: var type } ? type : VBVoidType.TypeInfo;
        var returns = NativeSlotOf(returned);
        var kind = ScalarKinds.Of(returned);
        if (returns is null || returned is not VBVoidType && kind is null || resultKind is { } read && kind != read)
        {
            return null;
        }

        var parameters = MemberParameters.Of(member);
        if (bound.Length != parameters.Length)
        {
            return null;
        }

        // what an argument the interpreter passes found on the way is not the procedure's reason, nor the statement's.
        var mark = _reasons.Count;
        var takes = new NativeSlot[parameters.Length];
        var values = new PayloadNode[parameters.Length];
        for (var i = 0; i < parameters.Length; i++)
        {
            if (NativeArgumentOf(parameters[i], bound[i]) is not var (slot, value))
            {
                ForgetReasonsSince(mark);
                return null;
            }

            (takes[i], values[i]) = (slot, value);
        }

        Natives.Add(new CompiledNativeCall(member, call.Expression.SourceLocation, returns.Value, returned is VBVoidType ? null : kind,
            [.. takes]));
        return new NativeCallStep(offset, Natives.Count - 1, values, result);
    }

    // an argument of a Declare as the function is given it, as DeclaredProcedureProvider.TryDescribe describes it, and the native type it is passed as (by its
    // address: a pointer): a number by value, let-coerced to its parameter's type, or of its own type for an As Any parameter; a number by reference,
    // a variable of the activation of the parameter's very type (of its own, for As Any), whose cell is the copy the function writes in and the variable is
    // given back, or a value in a cell of its own; an element of an array variable whose elements are numbers, passed where it is in a copy of the array's
    // elements, which the array is given back whole (NativeRecords.TryDescribeElements); and a String variable of variable length by value, an ANSI copy of
    // it, which the variable is given back. Anything else (a Variant, a String by reference or of an expression, a record, an object, an argument left out
    // or written ByVal) the interpreter passes.
    private (NativeSlot Slot, PayloadNode Value)? NativeArgumentOf(VBParameterSymbol parameter, BoundArgument argument)
    {
        if (parameter is ParamArrayParameterSymbol || argument is not { Value: { } given, Passing: ArgumentPassing.Value or ArgumentPassing.Reference }
            || argument.Expression is ByValArgumentExpressionNode || Calls(given))
        {
            return null;
        }

        var declared = parameter.ResolvedType;
        var any = declared is VBUnknownType;
        var byReference = BoundArgument.IsByRef(parameter);

        // a String of variable length by value, named as it is: the variable is given back what the function left in its copy, as the interpreter gives a
        // Declare's String parameter the variable (RuntimeExpressionEvaluator.BindArguments); one in parentheses is a value, which is the interpreter's.
        if (!byReference && IsText(declared))
        {
            return argument.Expression is SimpleNameExpressionNode && given is BoundVariable text && TextSlotOf(text) is { } textSlot
                ? (NativeSlot.Pointer, new NativeTextNode(textSlot))
                : null;
        }

        if (!any && ScalarKinds.Of(declared) is null)
        {
            return null;
        }

        if (!byReference)
        {
            return (any ? NumberOf(given) : ScalarKinds.Of(declared) is { } kind ? PayloadAs(given, kind) : null) is { } number
                && NativeSlotOf(any ? ScalarKinds.TypeOf(number.Kind) : declared) is { } slot
                    ? (slot, number)
                    : null;
        }

        // by reference: a variable of the activation of the parameter's type, an element of an array variable (one a Variant holds is numbered below 0),
        // or a value in a cell of its own.
        if (argument.Passing is ArgumentPassing.Reference && given is BoundVariable variable)
        {
            return SlotOf(variable) is { } slot && (any || ScalarKinds.Of(declared) == _slots[slot])
                ? (NativeSlot.Pointer, new NativeReferenceNode(slot, _slots[slot]))
                : null;
        }

        if (argument.Passing is ArgumentPassing.Reference && given is BoundIndex { Callee: BoundVariable })
        {
            return Payload(given) is ElementNode { Array: >= 0 } element && (any || ScalarKinds.Of(declared) == element.Kind)
                ? (NativeSlot.Pointer, new NativeElementNode(element))
                : null;
        }

        // a value, which names no variable; a field, a property or an element of anything else is the interpreter's to pass and give back.
        return argument.Passing is ArgumentPassing.Value
            && (any ? NumberOf(given) : ScalarKinds.Of(declared) is { } taken ? PayloadAs(given, taken) : null) is { } copied
                ? (NativeSlot.Pointer, new TemporaryNode(copied))
                : null;
    }

    // what a value of the type is passed as, natively (NativeValues.Scalar, DeclaredProcedureProvider.SlotOf): a LongPtr as a pointer, a Boolean as a
    // VARIANT_BOOL, a Currency as its scaled 64 bits, a Date as its serial; nothing for a Sub. None of a type that is no number.
    internal static NativeSlot? NativeSlotOf(VBType type) => type switch
    {
        VBVoidType => NativeSlot.Void,
        VBByteType => NativeSlot.Byte,
        VBIntegerType or VBBooleanType => NativeSlot.Int16,
        VBLongType or VBEnumType => NativeSlot.Int32,
        VBLongLongType or VBCurrencyType => NativeSlot.Int64,
        VBLongPtrType_x64 or VBLongPtrType_x86 => NativeSlot.Pointer,
        VBSingleType => NativeSlot.Single,
        VBDoubleType or VBDateType => NativeSlot.Double,
        _ => null,
    };
}

/// <summary>
/// A call of a procedure declared with <c>Declare</c> that compiled code makes itself (<see cref="NativeCallStep"/>), in the process that runs the program.
/// </summary>
/// <param name="Procedure">The procedure, as the call was bound to it.</param>
/// <param name="Site">Where the call is written.</param>
/// <param name="Returns">What the function returns, natively.</param>
/// <param name="Result">The kind of what it returns; <see langword="null"/> for a <c>Sub</c>.</param>
/// <param name="Takes">What each argument is passed as, natively: an address as a pointer.</param>
internal sealed record class CompiledNativeCall(VBTypeMemberSymbol Procedure, SourceLocation Site, NativeSlot Returns, ScalarKind? Result,
    ImmutableArray<NativeSlot> Takes);

/// <summary>
/// A call of a procedure declared with <c>Declare</c> (<see cref="Native"/>, of <see cref="CompiledBody.Natives"/>), given <see cref="Arguments"/>: a call
/// statement (<see cref="Result"/> is <see cref="CallStep.NoResult"/>), or the whole value a scalar variable (its slot) or the function result variable (-1)
/// is assigned. Made in the process that runs the program where the session's trusted libraries run there; the interpreter runs the instruction
/// otherwise.
/// </summary>
internal sealed record class NativeCallStep(int Offset, int Native, IReadOnlyList<PayloadNode> Arguments, int Result) : CompiledStep(Offset);

// the argument of a Declare's parameter passed by reference that is a scalar variable of the activation (Slot), of its Kind: the function is given the
// address of a copy of it, and the variable what the function left there. Only an argument of a NativeCallStep.
internal sealed record class NativeReferenceNode(int Slot, ScalarKind Kind) : PayloadNode(Kind);

// the argument of a Declare's String parameter passed by value that is a String variable of the activation (Slot): the function is given the address of
// an ANSI copy of it, and the variable what the function left there. Only an argument of a NativeCallStep; its Kind is not read.
internal sealed record class NativeTextNode(int Slot) : PayloadNode(default(ScalarKind));

// the argument of a Declare's parameter passed by reference that is an element of an array variable whose elements are numbers held as bytes: the
// function is given the address of the element in a copy of the array's elements, and the array is given back every element. Only an argument of a
// NativeCallStep.
internal sealed record class NativeElementNode(ElementNode Element) : PayloadNode(Element.Kind);
