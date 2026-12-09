using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.Runtime.Semantics.Abstract;

namespace RDCore.Runtime.Semantics.SetCoercion;

// MS-VBAL §5.5.2.2: Set-coercion of a value to an object reference of a declared type (a class, Object or Variant). One entry point covers the whole
// run-time table, with no strategy per destination type (MS-VBAL §5.5.2.1 asks only that both sides be objects). The session resolves a live object's
// class, which its value's type does not name.
public interface ISetCoercionRuntimeSemantics
{
    RuntimeSemanticsEvaluationResult EvaluateSetCoercion(IRuntimeSession session, ExpressionNode expression, VBTypedValue source, VBType destinationType);

    // whether a reference Set-coerces to the declared type, which leaves it the reference it is: what EvaluateSetCoercion asks of one before it gives it
    // back, for a caller that holds the reference itself and needs no value of it.
    bool SetCoerces(IRuntimeSession session, VBRuntimeObjectId source, VBType destinationType);
}
