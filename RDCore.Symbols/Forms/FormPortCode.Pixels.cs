using RDCore.Forms.Libraries;
using RDCore.Forms.Porting;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using System.Collections.Immutable;
using Units = RDCore.Forms.Model.Units;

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
        || _unit.IsNew && !IsNotPorted);

    // the code of a VB6 form that is not ported: all of it is still written for twips, and its own port converts it.
    private bool IsNotPorted => !_isForm && _module.Designer is { Kind: FormDesignerKind.VisualBasic6 };

    // what keeps the forms of the projects that list a document from being all in the unit of their Screen once the port is made, if anything does.
    private readonly Func<Uri, string?> _mixedBy;

    // the statements that have their warning about the screen: one each.
    private readonly HashSet<SyntaxNode> _told = new(ReferenceEqualityComparer.Instance);

    // Width, Height, TwipsPerPixelX or TwipsPerPixelY of VB's Screen, which is converted where the expression it is in does not stand.
    private FormCodeUse? ScreenLengthUse(MemberAccessExpressionNode access)
    {
        if (!IsInPixels || !IsALengthOfAScreen(access))
        {
            return null;
        }

        var (name, written) = (access.Member, $"{Screen}.{access.Member.IdentifierName}");
        if (WithAnyFormIn(access) is { } mixed)
        {
            return Use(name, name.IdentifierName, [], _mixedBy(_module.Document) is { } by && IsToldFirst(access)
                ? new(FormCodeEffect.AnotherResult, FormCodeWarning.MixedWithTheScreen, written, WrittenAs(LengthsOfAnyFormIn(mixed).First()), by)
                : null);
        }

        if (IsNotPorted)
        {
            // a quotient of two lengths of the screen is the number it was.
            return _unit.IsNew && StandsIn(access, withAnyForm: true) is null && IsToldFirst(access)
                ? Use(name, name.IdentifierName, [], new(FormCodeEffect.AnotherResult, "ScreenOfAFormNotPorted", written,
                    name.IdentifierName.StartsWith("Twips", StringComparison.OrdinalIgnoreCase) ? "15" : $"{written} / {Screen}.TwipsPerPixelX * 15")
                    { IsOfAnUnknownObject = true })
                : null;
        }

        return IsALengthOfTheScreen(access)
            ? Use(name, name.IdentifierName, Stands(access) ? [] : [FormLengths.Read(LegacyUnit.Twips, access.SourceLocation)])
            : null;
    }

    private bool IsToldFirst(SyntaxNode node)
    {
        while (node is not StatementNode && _parents.TryGetValue(node, out var outer))
        {
            node = outer;
        }

        return _told.Add(node);
    }

    private static string WrittenAs(MemberAccessExpressionNode access)
        => (access.Owner is SimpleNameExpressionNode owner ? owner.IdentifierName : string.Empty) + $".{access.Member.IdentifierName}";

    // a length of the screen that the code reads in twips, and the port converts.
    private bool IsALengthOfTheScreen(ExpressionNode node) => IsGivenTheScreenInPixels && IsALengthOfAScreen(node, isVBs: true);

    // isVBs leaves out RDForms' Screen, which the code of a form that is ported already names, and is in pixels too.
    private bool IsALengthOfAScreen(ExpressionNode node, bool isVBs = false)
        => node is MemberAccessExpressionNode access && HasAUnitOfTheScreen(access.Member.IdentifierName) && ReceiverOf(access) is { } screen
            && ((screen is SimpleNameExpressionNode name && IsAScreenWithNoVB(name, name.IdentifierName))
                || (_bindings.Value(access) is { } binding && _described[binding].Any(each => each.Class.Name == Screen
                    && (IsOf(FormsPortMap.VB6.Library, each.Class) || (!isVBs && IsOf(RDFormsLibraries.RDForms, each.Class))))));

    // a length of a form or of a control that the code does not name, as f.Width is where f is declared As Form: in pixels where the form is ported, and in
    // twips where it is not.
    private bool IsALengthOfAnyForm(ExpressionNode node)
        => _map.LegacyUnit == LegacyUnit.Twips && node is MemberAccessExpressionNode { Member.IdentifierName: var name } access
            && _bindings.Value(node) is { } binding && _described.Contains(binding) && ReceiverOf(access) is { } receiver
            && IsPortedMember(node, name, receiver) && PlacedOf(receiver) == Placed.Unknown && IsALength(node, name, receiver)
            && (_scale.Value == FormScale.Twips || PortedClassesOf(binding, name).All(of => of == FormClass));

    private IEnumerable<MemberAccessExpressionNode> LengthsOfAnyFormIn(SyntaxNode written)
        => written.WrittenDescendants().OfType<MemberAccessExpressionNode>().Where(IsALengthOfAnyForm);

    // the statement or the expression that a length is in, where it is made of lengths of the screen and of a form the code does not name, and of nothing
    // else, such as f.Left = (Screen.Width - f.Width) / 2. As it is written, it is right for each form that is ported, and nothing written instead would be
    // right for the others too: it stands.
    private SyntaxNode? WithAnyFormIn(ExpressionNode length)
    {
        if (!IsInPixels)
        {
            return null;
        }

        // a length that is given a value, or a Move, is in what its value stands in.
        var target = _parents[length] is AssignmentStatementNode let && ReferenceEquals(let.Target, length) || ArgumentsOf(length) is not null ? _parents[length] : null;
        var values = target is AssignmentStatementNode given ? [given.Value] : ArgumentsOf(length) is { } arguments ? arguments.Select(GivenBy) : [length];
        return values.Select(value => StandsIn(value, withAnyForm: true)).FirstOrDefault(found => found is not null && (target is null || found == target)) is { } holder
            && holder.WrittenDescendants().OfType<ExpressionNode>().Any(node => IsALengthOfAScreen(node)) && LengthsOfAnyFormIn(holder).Any()
            ? holder
            : null;
    }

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
        => IsInPixels && (StandsIn(node, withAnyForm: false) is not null || WithAnyFormIn(node) is not null);

    // the quotient, the comparison, the assignment or the call of Move a node is a part of, where the node stands in it. withAnyForm also counts the lengths of
    // a form the code does not name and of each Screen; a number is no length then, as none is written again.
    private SyntaxNode? StandsIn(ExpressionNode node, bool withAnyForm)
    {
        while (true)
        {
            if (node is VBBinaryOperatorExpressionNode { Token: Tokens.DivisionOp, Right: var divisor }
                && DegreeOf(divisor, withAnyForm) == 1 && DegreeOf(node, withAnyForm) == 0)
            {
                return node;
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
                    return CommonDegreeOf(comparison, withAnyForm) == 1 ? comparison : null;

                case AssignmentStatementNode { Kind: AssignmentKind.ImplicitLet or AssignmentKind.ExplicitLet } let when ReferenceEquals(let.Value, node):
                    return IsPlaced(let.Target, withAnyForm) && DegreeOf(node, withAnyForm) == 1 ? let : null;

                case NamedArgumentNode named:
                    return IsGivenToMove(named, withAnyForm) && DegreeOf(node, withAnyForm) == 1 ? _parents[named] : null;

                case var call:
                    return IsGivenToMove(node, withAnyForm) && DegreeOf(node, withAnyForm) == 1 ? call : null;
            }
        }
    }

    // how many lengths an expression is the product of: 1 for a length, 0 for a number, a variable or a call, whose value is the one it had, and none for a
    // sum of the two. An expression of degree 1 that was a number of twips is that length in pixels.
    private int? DegreeOf(ExpressionNode expression, bool withAnyForm = false) => expression.WithoutParentheses() switch
    {
        VBUnaryOperatorExpressionNode signed when IsSigned(signed) => DegreeOf(signed.Operand, withAnyForm),
        VBBinaryOperatorExpressionNode { Token: Tokens.AdditionOp or Tokens.SubtractionOp } sum => CommonDegreeOf(sum, withAnyForm),
        // Screen.Width * 15 is how code reads the screen in twips, in a project that was in pixels already.
        VBBinaryOperatorExpressionNode { Token: Tokens.MultiplicationOp } product when withAnyForm && (IsTwipsPerPixel(product.Left) || IsTwipsPerPixel(product.Right))
            => null,
        VBBinaryOperatorExpressionNode { Token: Tokens.MultiplicationOp } product
            => DegreeOf(product.Left, withAnyForm) + DegreeOf(product.Right, withAnyForm),
        VBBinaryOperatorExpressionNode { Token: Tokens.DivisionOp } quotient
            => DegreeOf(quotient.Left, withAnyForm) - DegreeOf(quotient.Right, withAnyForm),
        var read => (_map.LegacyUnit == LegacyUnit.Twips && _positions.ContainsKey(read))
            || (withAnyForm ? IsALengthOfAScreen(read) : IsALengthOfTheScreen(read)) || IsPlaced(read, withAnyForm) ? 1 : 0,
    };

    private static bool IsTwipsPerPixel(ExpressionNode factor) => FormLengths.WholeOf(factor.WithoutParentheses()) == (decimal)Units.TwipsPerDip;

    // a length of a form in pixels: the ported one's, but where the code around it stays in twips, or that of a form the code does not name.
    private bool IsPlaced(ExpressionNode node, bool withAnyForm)
        => withAnyForm ? IsALengthOfAnyForm(node) || (!IsNotPorted && IsAConvertedLength(node)) : IsAConvertedLength(node);

    // the degree of both sides of a sum or of a comparison, a number that can be written in pixels being a length beside one.
    private int? CommonDegreeOf(VBBinaryOperatorExpressionNode beside, bool withAnyForm = false)
    {
        return (DegreeOf(beside.Left, withAnyForm), DegreeOf(beside.Right, withAnyForm)) switch
        {
            (var left, var right) when left == right => left,
            (1, 0) when IsANumberOfPixels(beside.Right) => 1,
            (0, 1) when IsANumberOfPixels(beside.Left) => 1,
            _ => null,
        };

        bool IsANumberOfPixels(ExpressionNode number) => withAnyForm ? IsZero(number) : FormLengths.InPixels(number) is not null;
    }

    private static bool IsZero(ExpressionNode number) => FormLengths.InPixels(number) == "0";

    private static bool IsSigned(VBUnaryOperatorExpressionNode operation) => operation.Token == Tokens.NegationOp;

    private static bool IsAComparison(VBBinaryOperatorExpressionNode operation)
        => operation.Token is Tokens.CompareEqualOp or Tokens.CompareNotEqualOp or Tokens.CompareLessThanOp or Tokens.CompareLessThanOrEqualOp
            or Tokens.CompareGreaterThanOp or Tokens.CompareGreaterThanOrEqualOp;

    // a length of the form or of a control of it, which the port converts from twips, or their Move.
    private bool IsAConvertedLength(ExpressionNode node)
        => _map.LegacyUnit == LegacyUnit.Twips && MemberNameOf(node) is ({ IdentifierName: var name }, var receiver) && IsPortedMember(node, name, receiver)
            && PlacedOf(receiver) is var placed and not Placed.Unknown && IsALength(node, name, receiver)
            && (placed == Placed.Form || _ends.Contains(name) || _scale.Value == FormScale.Twips);

    private bool IsGivenToMove(ExpressionNode argument, bool withAnyForm)
        => _parents[argument] switch
        {
            CallStatementNode call => call.Arguments.Contains(argument, ReferenceEqualityComparer.Instance) && IsAMove(call.Callee, call.Arguments, withAnyForm),
            IndexExpressionNode call => call.Arguments.Contains(argument, ReferenceEqualityComparer.Instance) && IsAMove(call.Callee, call.Arguments, withAnyForm),
            _ => false,
        };

    // the Move of a form the code does not name has one warning for all it is given, which are then lengths each.
    private bool IsAMove(ExpressionNode callee, ImmutableArray<ExpressionNode> arguments, bool withAnyForm)
        => string.Equals(MemberNameOf(callee).Name?.IdentifierName, MoveMethod, StringComparison.OrdinalIgnoreCase) && IsPlaced(callee, withAnyForm)
            && (IsAConvertedLength(callee)
                || arguments.Select(GivenBy).All(given => given is MissingArgumentNode || IsZero(given) || DegreeOf(given, withAnyForm) == 1));
}
