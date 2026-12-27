using RDCore.Runtime.LanguageCore.Instructions;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Semantics;

namespace RDCore.Runtime.LanguageCore.Flow;

/// <summary>
/// Tells whether an error raised in a procedure leaves it because no <c>On Error</c> statement of it handles one (<strong>MS-VBAL §5.4.4.1</strong>).
/// </summary>
/// <remarks>
/// <para>
/// <c>On Error GoTo</c> a label or a line number and <c>On Error Resume Next</c> handle an error; <c>On Error GoTo 0</c> and <c>On Error GoTo -1</c> handle
/// none. One such statement anywhere in the body is enough: what runs before it is not looked at.
/// </para>
/// <para>
/// A procedure with nothing that can raise an error leaves none unhandled: no instruction of a kind that can (<see cref="ControlFlowGraph.CanRaiseError"/>),
/// apart from a literal assignment that cannot (<see cref="RaiseFreeAssignments"/>), a copy between two variables of one whole-number type or of
/// <c>Boolean</c>, and a condition that is a <c>Boolean</c> variable, or a comparison of such variables and literals, with <c>Not</c>, <c>And</c> and
/// <c>Or</c>. No graph is built: with no handler to reach, the instructions alone answer.
/// </para>
/// </remarks>
public static class UnhandledErrorsAnalysis
{
    /// <summary>
    /// Tells whether the procedure leaves errors unhandled.
    /// </summary>
    /// <param name="instructions">Its lowered body.</param>
    /// <param name="model">What the static pass found out about it.</param>
    /// <returns><see langword="true"/> when it has no handler and an instruction that can raise an error.</returns>
    public static bool Of(InstructionList instructions, ProcedureSemanticModel model)
    {
        if (instructions.Items.Any(instruction => instruction.Kind is InstructionKind.OnErrorGoTo or InstructionKind.OnErrorResumeNext))
        {
            return false;
        }

        var raiseFree = RaiseFreeAssignments.Of(instructions, model);
        return instructions.Items.Any(instruction => ControlFlowGraph.CanRaiseError(instruction.Kind) && !raiseFree.Contains(instruction.Offset)
                                                     && !CannotRaise(instruction.Node, model));
    }

    private static bool CannotRaise(SyntaxNode? node, ProcedureSemanticModel model)
        => node is AssignmentStatementNode { Kind: AssignmentKind.ImplicitLet or AssignmentKind.ExplicitLet, Target: SimpleNameExpressionNode to, Value: SimpleNameExpressionNode from }
            ? TypeOfVariable(to, model) is { } type && type == TypeOfVariable(from, model)
            : ConstantFlow.ConditionOf(node).Condition is { } condition && IsSafeCondition(condition, model);

    private static bool IsSafeCondition(ExpressionNode condition, ProcedureSemanticModel model) => condition.WithoutParentheses() switch
    {
        SimpleNameExpressionNode name => TypeOfVariable(name, model) is VBBooleanType,
        VBUnaryOperatorExpressionNode { Token: Tokens.LogicalNotOp } not => IsSafeCondition(not.Operand, model),
        VBBinaryOperatorExpressionNode { Token: Tokens.LogicalAndOp or Tokens.LogicalOrOp } both => IsSafeCondition(both.Left, model) && IsSafeCondition(both.Right, model),
        VBBinaryOperatorExpressionNode { Token: Tokens.CompareEqualOp or Tokens.CompareNotEqualOp or Tokens.CompareLessThanOp or Tokens.CompareLessThanOrEqualOp
            or Tokens.CompareGreaterThanOp or Tokens.CompareGreaterThanOrEqualOp } comparison => AreComparable(comparison.Left.WithoutParentheses(), comparison.Right.WithoutParentheses(), model),
        _ => false,
    };

    // two variables of one type, or a variable and a literal of its kind: any whole number for a whole-number variable.
    private static bool AreComparable(ExpressionNode left, ExpressionNode right, ProcedureSemanticModel model)
        => TypeOfVariable(left, model) is { } type
            ? type == TypeOfVariable(right, model) || IsLiteralOf(type, right)
            : TypeOfVariable(right, model) is { } other && IsLiteralOf(other, left);

    private static bool IsLiteralOf(VBType type, ExpressionNode expression)
    {
        var value = expression is VBUnaryOperatorExpressionNode { Token: Tokens.NegationOp } negation && type is not VBBooleanType ? negation.Operand : expression;
        return value is LiteralExpressionNode { StaticValue.TypeInfo: var literal } && (type is VBBooleanType ? literal is VBBooleanType : literal is IIntegralNumericType);
    }

    // the type of a name that is a variable, or a parameter, of a whole-number type or Boolean; null for anything else.
    private static VBType? TypeOfVariable(ExpressionNode expression, ProcedureSemanticModel model)
        => expression is SimpleNameExpressionNode name && model.Expressions.TryGetValue(name.Identity, out var fact)
           && fact is { Error: null, Classification: ExpressionClassification.Variable, DeclaredType: VBByteType or VBIntegerType or VBLongType or VBLongLongType or VBBooleanType }
            ? fact.DeclaredType
            : null;
}
