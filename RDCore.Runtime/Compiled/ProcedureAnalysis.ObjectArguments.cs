using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.Runtime.LanguageCore.Binding;

namespace RDCore.Runtime.Compiled;

// what compiled code gives an object parameter of a procedure it calls.
internal sealed partial class ProcedureAnalysis
{
    // the argument of an object parameter, as the interpreter gives it (MS-VBAL §5.3.1.11): an object variable of the activation of the parameter's very
    // type, given by reference, is given its address, which the parameter is a second name for; one given by value, or to a parameter passed by value, is
    // given the object it holds, Set-coerced to the parameter's type when the call is made (CompiledActivation.SetObject). A call that returns an object, in
    // an instruction that calls inside an expression, gives what it returns (ObjectCallOf); a New gives the object it makes, made as the interpreter makes
    // it and held by the statement's temporaries, as what a call returns is (NewOf). An object field of a record or an element of an array of objects, given
    // by value, gives the object it holds (ObjectFieldOf). Any other argument (one of these given by reference, a WithEvents variable, a member) is the
    // interpreter's to give, which makes the call. An optional parameter the call leaves out is given Nothing, the default value of its type, with no argument
    // to Set-coerce (RuntimeExpressionEvaluator.OmittedArgument).
    private PayloadNode? ObjectArgumentOf(BoundArgument argument)
    {
        switch (argument)
        {
            case { Passing: ArgumentPassing.Omitted }:
                return new ObjectArgumentNode(null);
            case { Passing: ArgumentPassing.Value, Value: { } called } when ObjectCallOf(called) is { } returned:
                return new ObjectArgumentNode(null) { Call = returned };
            case { Passing: ArgumentPassing.Value, Value: BoundNew created } when !_withoutObjectCalls && NewOf(created) is { } made:
                return new ObjectArgumentNode(null) { New = made };
            case { Passing: ArgumentPassing.Reference, Value: BoundVariable variable }
                when variable is { IsAutoInstantiated: false, Slot: { } slot } && ReferenceEquals(slot.Layout, _layout) && _objectSlots.Contains(slot.Index)
                    && !variable.Variable.GetProperty(SymbolProperties.WithEvents)
                    && variable.Variable is ITypedSymbol { ResolvedType: { } declared } && declared.Equals(argument.Parameter.ResolvedType):
                return new ObjectReferenceNode(slot.Index);
            case { Passing: ArgumentPassing.Value, Value: { } given } when TryHeldObject(given, out var held):
                return new ObjectArgumentNode(held);
            case { Passing: ArgumentPassing.Value, Value: { } kept } when ObjectFieldOf(kept) is { } place:
                return new ObjectArgumentNode(null) { Held = place };
            default:
                return null;
        }
    }

    // what an object argument given by value or a Set's value holds that compiled code reads: an object variable of the activation or an object field it
    // reaches, Me, or Nothing (no slot).
    private bool TryHeldObject(BoundNode given, out int? slot)
    {
        slot = given is BoundVariable variable ? ObjectSlotOf(variable) : MeSlotOf(given);
        return slot is not null || given is BoundLiteral { Literal.StaticValue: VBObjectValue nothing } && nothing.IsNothing();
    }
}
