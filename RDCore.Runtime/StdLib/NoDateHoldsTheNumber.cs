using RDCore.SDK.Model.Errors;

namespace RDCore.Runtime.StdLib;

// CDate's own overflow, of a number no Date holds. The call that knows the declared type of the argument tells it by this type from an overflow that
// evaluating the argument raised, and gives a plain error back (RuntimeExpressionEvaluator.DateOfAVariant).
internal sealed record class NoDateHoldsTheNumber : VBRuntimeErrorInfo
{
    public NoDateHoldsTheNumber(VBRuntimeErrorInfo error)
        : base(error)
    {
    }
}
