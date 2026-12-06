using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Runtime.Abstract;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Semantics.Builders;
using RDCore.SDK.Semantics.Context;
using RDCore.SDK.Semantics.Context.Abstract;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Runtime.Semantics.Abstract;

/// <summary>
/// The class at the base of the runtime semantics type hierarchy that implements all the runtime semantic rules defined in MS-VBAL.
/// </summary>
/// <typeparam name="TContext">The semantic context <c>Analyze</c> builds for an operation and <c>Evaluate</c> runs it in.</typeparam>
/// <typeparam name="TFlags">The semantic flags that describe the operation.</typeparam>
public abstract record class RuntimeSemantics<TContext, TFlags>()
    where TContext : SemanticContext<TFlags>, new()
    where TFlags : struct, Enum
{
    /// <summary>
    /// Analyzes the specified <c>SyntaxNode</c> in the specified execution context, using the specified inputs.
    /// </summary>
    /// <param name="session">The current execution session: its <c>Symbols.Resolver</c> is the read face over the current execution context.</param>
    /// <param name="conversionContext">The semantic context of the data type conversions of the inputs.</param>
    /// <param name="builder">A <em>semantic flags builder</em> specifically for the operation defined by the <c>node</c> under scrutiny.</param>
    /// <param name="node">The bound node to analyze.</param>
    /// <param name="inputs">The inputs of the bound node.</param>
    /// <returns>
    /// Returns its <c>builder</c> parameter.
    /// </returns>
    public abstract ISemanticFlagsAccumulator<TFlags> Analyze(
        IRuntimeSession session,
        ConversionOperationSemanticContext conversionContext,
        ISemanticFlagsAccumulator<TFlags> builder,
        SyntaxNode node,
        params VBTypedValue[] inputs);

    /// <summary>
    /// Evaluates the specified <c>SyntaxNode</c> in the specified execution context, using the specified inputs.
    /// </summary>
    /// <remarks>
    /// ⚠️ <strong>Does not throw</strong> any run-time errors; instead it packages the error metadata in the result.
    /// </remarks>
    /// <param name="session">
    /// The current execution session: its <c>Symbols.Resolver</c> is the read face over the current execution context, and its <c>Objects</c> and
    /// <c>CallStack</c> serve the runtime semantics that create an object or push or pop an activation.
    /// </param>
    /// <param name="context">The semantic context of this operation, built by <c>Analyze</c>.</param>
    /// <param name="node">The bound node to be evaluated.</param>
    /// <param name="inputs">The inputs of the bound node.</param>
    public abstract RuntimeSemanticsEvaluationResult Evaluate(
        IRuntimeSession session,
        TContext context,
        SyntaxNode node,
        params VBTypedValue[] inputs);

    /// <summary>
    /// Evaluates the specified <c>expression</c> in the specified execution context, using the specified inputs and returning a <em>semantic result</em> for analysis.
    /// </summary>
    /// <remarks>
    /// ⚠️ <strong>Must not throw, nor implicate any side-effecting run-time calls.</strong> Base implementation invokes the base <c>abstract Evaluate</c> templated method.
    /// </remarks>
    /// <param name="session">The current execution session: its <c>Symbols.Resolver</c> is the read face over the current execution context.</param>
    /// <param name="context">The semantic context of this operation, built by <c>Analyze</c>.</param>
    /// <param name="node">The <em>bound node</em> to be evaluated.</param>
    /// <param name="effectiveType">The <em>effective type</em> of the operation.</param>
    /// <param name="inputs">The inputs of the expression.</param>
    protected virtual RuntimeSemanticsEvaluationResult EvaluateSemanticResult(IRuntimeSession session, TContext context, SyntaxNode node, VBType effectiveType, params VBTypedValue[] inputs)
        => Evaluate(session, context, node, inputs);

    /// <summary>
    /// A helper method to get a <c>VBRuntimeErrorInfo</c> error metadata from derived types as needed.
    /// </summary>
    protected static VBRuntimeErrorInfo OnRuntimeError(VBRuntimeErrorId errorId, SyntaxNode node, string verbose)
        => OnRuntimeError(errorId, node.SourceLocation, verbose);

    /// <summary>
    /// A helper method to get a <c>VBRuntimeErrorInfo</c> error metadata from derived types as needed.
    /// </summary>
    protected static VBRuntimeErrorInfo OnRuntimeError(VBRuntimeErrorId errorId, SourceLocation location, string verbose)
        => VBRuntimeErrorInfo.For(errorId, location, verbose);
}
