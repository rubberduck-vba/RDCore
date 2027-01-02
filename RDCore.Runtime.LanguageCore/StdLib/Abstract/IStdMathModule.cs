using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Model.Symbols;

namespace RDCore.Runtime.LanguageCore.StdLib.Abstract;

/// <summary>
/// <strong>MS-VBAL 6.1.2.10 Math Module</strong>
/// </summary>
/// <remarks>
/// Formalizes the public interface of the standard library <c>VBA.Math</c> module.
/// </remarks>
[StdLibModule]
[StdLibCompiled]
public interface IStdMathModule
{
    #region 6.1.2.10.1 StdMath: Public Functions

    /// <summary>
    /// <strong>MS-VBAL 6.1.2.10.1 Abs</strong>
    /// </summary>
    /// <remarks>
    /// Gets the <em>absolute value</em> of a numeric value.
    /// </remarks>
    /// <param name="Number">Any <em>data value</em></param>
    /// <returns>A <see cref="RuntimeSemanticsEvaluationResult"/> object encapsulating the result of the successful operation, or the error metadata otherwise.</returns>
    [StdLibInline]
    RuntimeSemanticsEvaluationResult<VBVariantValue> Abs([StdLibValue(ValueDestination.AnyValue)] VBVariantValue Number);

    /// <summary>
    /// <strong>MS-VBAL 6.1.2.10.2 Atn</strong>
    /// </summary>
    /// <remarks>
    /// Gets the <em>arctangent</em> of a numeric value.
    /// </remarks>
    /// <param name="Number">Any <see cref="VBDoubleValue"/> containing a valid numeric value (i.e. not <c>NaN</c>).</param>
    /// <returns>A <see cref="RuntimeSemanticsEvaluationResult"/> object encapsulating the result of the successful operation, or the error metadata otherwise.</returns>
    RuntimeSemanticsEvaluationResult<VBDoubleValue> Atn(VBDoubleValue Number);

    /// <summary>
    /// <strong>MS-VBAL 6.1.2.10.3 Cos</strong>
    /// </summary>
    /// <remarks>
    /// Gets the <em>cosine</em> of a numeric value.
    /// </remarks>
    /// <param name="Number">Any <see cref="VBDoubleValue"/> containing a valid numeric value (i.e. not <c>NaN</c>) <em>representing an angle in radians</em>.</param>
    /// <returns>A <see cref="RuntimeSemanticsEvaluationResult"/> object encapsulating the result of the successful operation, or the error metadata otherwise.</returns>
    RuntimeSemanticsEvaluationResult<VBDoubleValue> Cos(VBDoubleValue Number);

    /// <summary>
    /// <strong>MS-VBAL 6.1.2.10.4 Exp</strong>
    /// </summary>
    /// <remarks>
    /// Gets the value of <c>e</c> (the base of natural logarithms, ~<c>2.718282</c>) raised to a specified <em>power</em>.
    /// </remarks>
    /// <param name="Number">Any <see cref="VBDoubleValue"/> containing a valid numeric value (i.e. not <c>NaN</c>) representing the <em>power</em> to raise <c>e</c> by.</param>
    /// <returns>A <see cref="RuntimeSemanticsEvaluationResult"/> object encapsulating the result of the successful operation, or the error metadata otherwise.</returns>
    RuntimeSemanticsEvaluationResult<VBDoubleValue> Exp(VBDoubleValue Number);

    /// <summary>
    /// <strong>MS-VBAL 6.1.2.10.5 Log</strong>
    /// </summary>
    /// <remarks>
    /// Gets the <em>natural logarithm</em> of a numeric value.
    /// </remarks>
    /// <param name="Number">Any <see cref="VBDoubleValue"/> containing a valid numeric value (i.e. not <c>NaN</c>) <em>greater than zero</em>.</param>
    /// <returns>A <see cref="RuntimeSemanticsEvaluationResult"/> object encapsulating the result of the successful operation, or the error metadata otherwise.</returns>
    RuntimeSemanticsEvaluationResult<VBDoubleValue> Log(VBDoubleValue Number);

    /// <summary>
    /// <strong>MS-VBAL 6.1.2.10.6 Rnd</strong>
    /// </summary>
    /// <remarks>
    /// Gets a <see cref="VBSingleValue"/> representing a <em>pseudo-random</em> numeric value <strong>less than</strong> <c>1</c> but <strong>greater than or equal to</strong> <c>0</c>.<br/><br/>
    /// 👉 The <see cref="Randomize(VBVariantValue?)"/> procedure should be invoked before this function is invoked, to initialize a <em>seed</em> based on the <em>system timer</em>.<br/> 
    /// The behavior of this function is <em>implementation-defined</em> (unspecified) otherwise.
    /// </remarks>
    /// <param name="Number">Any <see cref="VBSingleValue"/> containing a valid numeric value (i.e. not <c>NaN</c>) specifying the <em>runtime semantics</em> of the function.<br/>
    /// <strong>Optional</strong>: a <see cref="VBMissingValue"/> parameter behaves as if an integer value greater than zero was supplied.<br/>
    /// 👉 If the value is:
    /// <list type="bullet">
    /// <item><strong>less than</strong> <c>0</c>, function returns the value determined by using its input as a <em>seed</em>.</item>
    /// <item><strong>equal to</strong> <c>0</c>, function returns the most recently generated <em>pseudo-random</em> value in the sequence determined by the current <em>seed</em>.</item>
    /// <item><strong>omitted</strong> or <strong>greater than</strong> <c>0</c>, function returns the next <em>pseudo-random</em> value in the sequence determined by the current <em>seed</em>.</item>
    /// </list>
    /// </param>
    /// <returns>A <see cref="RuntimeSemanticsEvaluationResult"/> object encapsulating the result of the successful operation, or the error metadata otherwise.</returns>
    [StdLibCompiled(StdLibResult.DrawnOnce)]
    RuntimeSemanticsEvaluationResult<VBSingleValue> Rnd(VBVariantValue? Number = default);

    /// <summary>
    /// <strong>MS-VBAL 6.1.2.10.7 Round</strong>
    /// </summary>
    /// <remarks>
    /// Gets a numeric value <em>rounded</em> to a specified number of <em>decimal places</em>.<br/>
    /// </remarks>
    /// <param name="Number">Any <see cref="VBVariantValue"/> containing the numeric value to be rounded.</param>
    /// <param name="NumDigitsAfterDecimal">Any <see cref="VBLongValue"/> containing representing the <em>number of decimal places</em> to the <em>right</em> of the <em>decimal separator</em> are included in the rounded result.<br/><strong>Optional</strong>: <see cref="VBLongType.DefaultValue"/> if omitted.</param>
    /// <returns>A <see cref="RuntimeSemanticsEvaluationResult"/> object encapsulating the result of the successful operation, or the error metadata otherwise.</returns>
    RuntimeSemanticsEvaluationResult<VBVariantValue> Round(VBVariantValue Number, VBLongValue? NumDigitsAfterDecimal = default);

    /// <summary>
    /// <strong>MS-VBAL 6.1.2.10.8 Sgn</strong>
    /// </summary>
    /// <remarks>
    /// Gets an integer value representing the <em>sign</em> of a specified number. If that number is:
    /// <list type="bullet">
    /// <item><em>equal to zero</em>, the function returns <c>0</c>;</item>
    /// <item><em>greater than zero</em>, the function returns <c>1</c>;</item>
    /// <item><em>less than zero</em>, the function returns <c>-1</c>.</item>
    /// </list>
    /// </remarks>
    /// <param name="Number">Any <see cref="VBVariantValue"/> containing a valid numeric value (i.e. not <c>NaN</c>).</param>
    /// <returns>A <see cref="RuntimeSemanticsEvaluationResult"/> object encapsulating the result of the successful operation, or the error metadata otherwise.</returns>
    [StdLibInline]
    RuntimeSemanticsEvaluationResult<VBVariantValue> Sgn([StdLibValue] VBVariantValue Number);

    /// <summary>
    /// <strong>MS-VBAL 6.1.2.10.9 Sin</strong>
    /// </summary>
    /// <remarks>
    /// Gets the <em>sine</em> of a numeric value.
    /// </remarks>
    /// <param name="Number">Any <see cref="VBDoubleValue"/> containing a valid numeric value (i.e. not <c>NaN</c>) <em>representing an angle in radians</em>.</param>
    /// <returns>A <see cref="RuntimeSemanticsEvaluationResult"/> object encapsulating the result of the successful operation, or the error metadata otherwise.</returns>
    RuntimeSemanticsEvaluationResult<VBDoubleValue> Sin(VBDoubleValue Number);

    /// <summary>
    /// <strong>MS-VBAL 6.1.2.10.10 Sqr</strong>
    /// </summary>
    /// <remarks>
    /// Gets the <em>square root</em> of a numeric value.
    /// </remarks>
    /// <param name="Number">Any <see cref="VBDoubleValue"/> containing a valid numeric value (i.e. not <c>NaN</c>) <em>greater than or equal to</em> <c>0</c>.</param>
    /// <returns>A <see cref="RuntimeSemanticsEvaluationResult"/> object encapsulating the result of the successful operation, or the error metadata otherwise.</returns>
    RuntimeSemanticsEvaluationResult<VBDoubleValue> Sqr(VBDoubleValue Number);

    /// <summary>
    /// <strong>MS-VBAL 6.1.2.10.11 Tan</strong>
    /// </summary>
    /// <remarks>
    /// Gets the <em>tangent</em> of a numeric value.
    /// </remarks>
    /// <param name="Number">Any <see cref="VBDoubleValue"/> containing a valid numeric value (i.e. not <c>NaN</c>) <em>representing an angle in radians</em>.</param>
    /// <returns>A <see cref="RuntimeSemanticsEvaluationResult"/> object encapsulating the result of the successful operation, or the error metadata otherwise.</returns>
    RuntimeSemanticsEvaluationResult<VBDoubleValue> Tan(VBDoubleValue Number);

    #endregion

    #region 6.1.2.10.2 StdMath: Public Subroutines

    /// <summary>
    /// <strong>MS-VBAL 6.1.2.10.2.1 Randomize</strong>
    /// </summary>
    /// <remarks>
    /// Initializes the session's <em>pseudo-random</em> number generator (<see cref="Execution.ISessionRandomNumberGenerator"/>).
    /// </remarks>
    /// <param name="Number">A <see cref="VBNumericTypedValue"/> representing a <em>seed value</em>, Let-coerced to <c>Double</c>.<br/><strong>Optional</strong>: <see cref="VBMissingValue"/> seeds the generator from the session's clock (<c>Timer</c>).<br/>
    /// 👉 The specification seeds from the timer for <see cref="VBEmptyValue"/> too; MS-VBA Let-coerces an <c>Empty</c> like any other argument, to <c>0</c>, and so does RD-VBA.</param>
    /// <returns>A <see cref="RuntimeSemanticsEvaluationResult"/> object encapsulating the result of the successful operation, or the error metadata otherwise.</returns>
    RuntimeSemanticsEvaluationResult Randomize(VBVariantValue? Number = default);

    #endregion
}

