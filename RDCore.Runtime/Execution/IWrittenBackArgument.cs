using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.Values.Bindings;

namespace RDCore.Runtime.Execution;

/// <summary>
/// An argument whose variable is assigned when the call returns, the parameter being no second name for it (<strong>MS-VBAL §5.3.1.11</strong>).
/// </summary>
internal interface IWrittenBackArgument : IBindingHandle
{
    /// <summary>
    /// The argument, as written. The arguments of a call are written back in the order they are written in, named ones too, whatever order they were
    /// evaluated in (observed in Excel): of two that are the same variable, the last one's text or object stays.
    /// </summary>
    ExpressionNode Argument { get; }
}
