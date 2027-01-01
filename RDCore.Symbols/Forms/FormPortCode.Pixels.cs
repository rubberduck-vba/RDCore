using RDCore.Forms.Porting;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;

namespace RDCore.Symbols;

// the code of a VB6 form in a project whose Screen is in pixels (RD-VBAL §6.5). The form's lengths, the screen's and a mouse handler's X and Y are all in
// pixels then, where the code was written for twips: an expression made of them alone, such as (Screen.Width - Me.Width) / 2, stands as it is written. One that
// also holds a variable, a call or a number that is no length is still in twips, so each length in it is converted, as in a project in twips.
internal sealed partial class FormPortCode
{
    private const string Screen = "Screen";

    private readonly FormPortUnit _unit;

    // the reads of a mouse handler's X and Y that the port converts.
    private IReadOnlyDictionary<SyntaxNode, FormCodeEdit> _positions = HandlerMoves.None.Reads;

    private bool IsInPixels => _unit.Unit == ProjectScreenUnit.Pixels;

    // whether the module's code reads the screen in twips, and gets it in pixels once the form is ported: the VB6 form that is, and, where the port is what
    // changes the unit, each other module but a VB6 form, whose own port does it.
    private bool IsGivenTheScreenInPixels => IsInPixels && (_isForm && _map.Library == FormsPortMap.VB6.Library
        || _unit.IsNew && (_isForm || _module.Designer is not { Kind: FormDesignerKind.VisualBasic6 }));

    // Width, Height, TwipsPerPixelX or TwipsPerPixelY of VB's Screen, which is converted where the expression it is in does not stand.
    private FormCodeUse? ScreenLengthUse(MemberAccessExpressionNode access)
        => !IsALengthOfTheScreen(access) ? null
            : Use(access.Member, access.Member.IdentifierName, Stands(access) ? [] : [FormLengths.Read(LegacyUnit.Twips, access.SourceLocation)]);

    private bool IsALengthOfTheScreen(ExpressionNode node)
        => IsGivenTheScreenInPixels && node is MemberAccessExpressionNode access && HasAUnitOfTheScreen(access.Member.IdentifierName)
            && ReceiverOf(access) is { } screen
            && ((screen is SimpleNameExpressionNode name && IsAScreenWithNoVB(name, name.IdentifierName))
                || (_bindings.Value(access) is { } binding
                    && _described[binding].Any(each => each.Class.Name == Screen && IsOf(FormsPortMap.VB6.Library, each.Class))));

    // a number beside a length, in a sum or a comparison that stands, is a length in twips too.
    private FormCodeUse? NumberUse(LiteralExpressionNode number)
    {
        if (!IsInPixels || FormLengths.InPixels(number) is not { } written || _parents[number] is not VBBinaryOperatorExpressionNode beside
            || !(beside.Token is Tokens.AdditionOp or Tokens.SubtractionOp || IsAComparison(beside))
            || written == "0" || DegreeOf(ReferenceEquals(beside.Left, number) ? beside.Right : beside.Left) != 1 || !Stands(number))
        {
            return null;
        }

        var (place, range) = (number.SourceLocation.Uri, number.SourceLocation.Range);
        return Use(number, number.StaticValue.ToString() ?? string.Empty, [new(place, range, "", "", written)]);
    }

    // whether the largest sum, difference, product or quotient the node is a part of has the value it had, in the unit it is now read in: one that is a
    // length and is given to a length, one that is compared with a length, and a length divided by another, as TwipsPerPixelX is one.
    private bool Stands(ExpressionNode node)
    {
        if (!IsInPixels)
        {
            return false;
        }

        while (true)
        {
            if (node is VBBinaryOperatorExpressionNode { Token: Tokens.DivisionOp, Right: var divisor } && DegreeOf(divisor) == 1 && DegreeOf(node) == 0)
            {
                return true;
            }

            switch (_parents[node])
            {
                case VBUnaryOperatorExpressionNode outer when IsSigned(outer) || !ReferenceEquals(outer.WithoutParentheses(), outer):
                    node = outer;
                    break;

                case VBBinaryOperatorExpressionNode { Token: Tokens.AdditionOp or Tokens.SubtractionOp or Tokens.MultiplicationOp or Tokens.DivisionOp } outer:
                    node = outer;
                    break;

                case VBBinaryOperatorExpressionNode comparison when IsAComparison(comparison):
                    return CommonDegreeOf(comparison) == 1;

                case AssignmentStatementNode { Kind: AssignmentKind.ImplicitLet or AssignmentKind.ExplicitLet } let when ReferenceEquals(let.Value, node):
                    return IsAConvertedLength(let.Target) && DegreeOf(node) == 1;

                case NamedArgumentNode named:
                    return IsGivenToMove(named) && DegreeOf(node) == 1;

                default:
                    return IsGivenToMove(node) && DegreeOf(node) == 1;
            }
        }
    }

    // how many lengths an expression is the product of: 1 for a length, 0 for a number, a variable or a call, whose value is the one it had, and none for a
    // sum of the two. An expression of degree 1 that was a number of twips is that length in pixels.
    private int? DegreeOf(ExpressionNode expression) => expression.WithoutParentheses() switch
    {
        VBUnaryOperatorExpressionNode signed when IsSigned(signed) => DegreeOf(signed.Operand),
        VBBinaryOperatorExpressionNode { Token: Tokens.AdditionOp or Tokens.SubtractionOp } sum => CommonDegreeOf(sum),
        VBBinaryOperatorExpressionNode { Token: Tokens.MultiplicationOp } product => DegreeOf(product.Left) + DegreeOf(product.Right),
        VBBinaryOperatorExpressionNode { Token: Tokens.DivisionOp } quotient => DegreeOf(quotient.Left) - DegreeOf(quotient.Right),
        var read => (_map.LegacyUnit == LegacyUnit.Twips && _positions.ContainsKey(read)) || IsALengthOfTheScreen(read) || IsAConvertedLength(read) ? 1 : 0,
    };

    // the degree of both sides of a sum or of a comparison, a number that can be written in pixels being a length beside one.
    private int? CommonDegreeOf(VBBinaryOperatorExpressionNode beside)
        => (DegreeOf(beside.Left), DegreeOf(beside.Right)) switch
        {
            (var left, var right) when left == right => left,
            (1, 0) when FormLengths.InPixels(beside.Right) is not null => 1,
            (0, 1) when FormLengths.InPixels(beside.Left) is not null => 1,
            _ => null,
        };

    private static bool IsSigned(VBUnaryOperatorExpressionNode operation) => operation.Token == Tokens.NegationOp;

    private static bool IsAComparison(VBBinaryOperatorExpressionNode operation)
        => operation.Token is Tokens.CompareEqualOp or Tokens.CompareNotEqualOp or Tokens.CompareLessThanOp or Tokens.CompareLessThanOrEqualOp
            or Tokens.CompareGreaterThanOp or Tokens.CompareGreaterThanOrEqualOp;

    // a length of the form or of a control of it, which the port converts from twips, or their Move.
    private bool IsAConvertedLength(ExpressionNode node)
        => _map.LegacyUnit == LegacyUnit.Twips && MemberNameOf(node) is ({ IdentifierName: var name }, var receiver) && IsPortedMember(node, name, receiver)
            && PlacedOf(receiver) is var placed and not Placed.Unknown && IsALength(node, name, receiver)
            && (placed == Placed.Form || _ends.Contains(name) || _scale.Value == FormScale.Twips);

    private bool IsGivenToMove(ExpressionNode argument)
        => _parents[argument] switch
        {
            CallStatementNode call => call.Arguments.Contains(argument, ReferenceEqualityComparer.Instance) && IsAMove(call.Callee),
            IndexExpressionNode call => call.Arguments.Contains(argument, ReferenceEqualityComparer.Instance) && IsAMove(call.Callee),
            _ => false,
        };

    private bool IsAMove(ExpressionNode callee)
        => string.Equals(MemberNameOf(callee).Name?.IdentifierName, MoveMethod, StringComparison.OrdinalIgnoreCase) && IsAConvertedLength(callee);
}
