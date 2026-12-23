using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Operators;
using RDCore.SDK.Model.Types;

namespace RDCore.Runtime.LanguageCore.Binding;

/// <summary>
/// What a <c>Declare</c>'s <c>ByVal String</c> parameter gives back (<strong>RD-VBAL §5.2.3.5</strong>): the function writes in a buffer, and the
/// <c>String</c> variable its argument is, in parentheses or not, takes what the function left there, as MS-VBA has it (observed in Excel).
/// </summary>
/// <remarks>
/// MS-VBAL §5.6.6 makes an argument in parentheses a value, which nothing writes to: so it is for every other parameter, of a <c>Declare</c> or not.
/// </remarks>
public static class DeclareStringArgument
{
    /// <summary>
    /// Whether a parameter of a <c>Declare</c> gives back what the function wrote: a <c>String</c> passed by value.
    /// </summary>
    /// <param name="mechanism">How the parameter is declared to take its argument.</param>
    /// <param name="declaredType">The name of the parameter's declared type.</param>
    public static bool IsGivenBack(ParameterKind mechanism, string declaredType)
        => mechanism is not (ParameterKind.ImplicitByRef or ParameterKind.ExplicitByRef)
            && string.Equals(declaredType, VBTypeNames.VBString, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether a parameter of a <c>Declare</c> gives back what the function wrote: a <c>String</c> passed by value.
    /// </summary>
    /// <param name="parameter">The parameter.</param>
    public static bool IsGivenBack(VBParameterSymbol parameter) => IsGivenBack(parameter.ParameterKind, parameter.ResolvedType.Name);

    /// <summary>
    /// The expression whose variable, when it is one, takes what the function wrote: the argument, without the parentheses around it, however many.
    /// </summary>
    /// <param name="argument">The argument given to a parameter that gives back what the function wrote.</param>
    public static ExpressionNode Enclosed(ExpressionNode argument)
    {
        while (argument is VBUnaryOperatorExpressionNode { Token: OperatorSymbolNames.UnaryLetCoerceOp or OperatorSymbolNames.UnaryArithmeticPrecedenceOp } parentheses)
        {
            argument = parentheses.Operand;
        }

        return argument;
    }
}
