using RDCore.Runtime.LanguageCore.Binding;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;

namespace RDCore.Runtime.Compiled;

// an element of an array given to a parameter passed by reference (MS-VBAL §5.3.1.11). The parameter is a second name for the element: while the callee
// runs, what it writes is what the element holds, and what is written to the element another way is what it reads. A callee that has no other way to
// reach the element - it calls nothing, reads no array, object or Variant, takes no address - cannot tell the element from a cell that holds a copy of it,
// written back to the element when the callee is done, which is what compiled code gives it (ElementReferenceNode). Any other callee is given the element
// where it is, by the interpreter.
internal sealed partial class ProcedureAnalysis
{
    /// <summary>
    /// Whether the body cannot tell a parameter passed by reference that is a second name for an element of an array from one that is a cell holding a copy of
    /// it: it is compiled, and every instruction of it is an assignment, a branch, a loop or an exit of operations on the payloads of scalars, which read and
    /// write variables and nothing an array, an object, a call or an address reaches.
    /// </summary>
    public bool CopyIsEnough => _reasons.Count == 0 && Steps.All(static step => Within(step).All(IsSeenThroughItsVariablesAlone));

    private static bool IsSeenThroughItsVariablesAlone(object part) => part is
        LetStep or BranchStep or LoopBackStep or JumpStep or ForOpenStep or ForNextStep or ExitStep or SelectStep or CaseStep or CaseClause
        or ConstantNode or SlotNode or ConvertNode or IntegralNode or LogicalNode or PowerNode or CompareNode or NotNode or NegateNode
        or StoreNode or ExtendedCompareNode or ExtendedSignNode or WidenNode or ExtendedOperationNode or ExtendedNegateNode or ExtendedApplyNode;

    // whether the callee the compiler says is the procedure, compiled, cannot tell a copy of an element from the element (CopyIsEnough).
    private Func<VBTypeMemberSymbol, bool>? _calleeCopyIsEnough;

    // the element an argument given by reference is, for a parameter of kind: the element of an array of the parameter's own type, found once as its
    // subscripts are evaluated, which call nothing, given to a callee that cannot tell a copy from it. Any other element is the interpreter's to pass.
    private ElementReferenceNode? ElementArgumentOf(BoundArgument argument, ScalarKind kind, VBTypeMemberSymbol procedure)
    {
        if (argument is not { Passing: ArgumentPassing.Reference, Value: { } given } || ElementOf(given) is not { Callee: BoundVariable { Variable: ITypedSymbol
                { ResolvedType: VBArrayType { ItemType: var item } } } } index
            || !ScalarKinds.TypeOf(kind).Equals(argument.Parameter.ResolvedType) || !item.Equals(argument.Parameter.ResolvedType)
            || _calleeCopyIsEnough?.Invoke(procedure) is not true || index.Arguments.Any(Calls))
        {
            return null;
        }

        return Element(index) is ElementNode { Kind: var found } element && found == kind ? new ElementReferenceNode(element) : null;
    }
}
