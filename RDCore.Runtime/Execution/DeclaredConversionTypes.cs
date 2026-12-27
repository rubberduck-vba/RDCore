using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols.Operators;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Semantics;
using RDCore.SDK.Semantics.Facts;

namespace RDCore.Runtime.Execution;

// MS-VBAL §2.2: LongPtr is an alias of LongLong or Long, and a value is of the type it is an alias of, whatever the variable that holds it is declared as. A
// conversion fact is made from the value, so the LongPtr of the code is put back in it here, from what the static pass found the converted expression
// declared as, or, for a read of a Variant local, from the one subtype it may find (VariantReadFact). The types stay equal: nothing but the name changes, and
// a procedure that has no LongPtr in it costs nothing.
internal sealed class DeclaredConversionTypes(Lazy<IReadOnlyDictionary<SyntaxNodeId, SyntaxNode>> nodes)
{
    private readonly Lazy<Related> _related = new(() => Related.Of(nodes.Value.Values));
    private Dictionary<SyntaxNodeId, VBType> _pointers = [];
    private Dictionary<SourceRange, VBType> _variantReads = [];
    private ProcedureSemanticModel? _procedure;

    // the procedure whose conversions are asked about from now on.
    public void Enter(ProcedureSemanticModel? procedure)
    {
        _procedure = procedure;
        _pointers = procedure is null ? [] : procedure.Expressions.Values
            .Where(fact => fact.DeclaredType is { } type && (type is VBArrayType { ItemType: var item } ? item : type).IsLongPtr)
            .ToDictionary(fact => fact.Node, fact => fact.DeclaredType!);
        // the bitness is stated of subtypes that have a LongPtr among them alone (VariantSubtypes.Is64Bit).
        _variantReads = [];
        foreach (var read in procedure?.VariantReads ?? [])
        {
            if (read.Subtypes is { OnlySubtype: VBTypeNames.VBLongPtr, Is64Bit: { } is64Bit })
            {
                _variantReads[read.Location.Range] = IntrinsicVBTypes.LongPtrOf(is64Bit);
            }
        }
    }

    // what is found depends on the node, the site, the operand and the destination of the fact alone, so two facts that were equal still are.
    public ConversionFact Of(ConversionFact fact)
    {
        if (_pointers.Count == 0 || !nodes.Value.TryGetValue(fact.Node, out var node))
        {
            return fact;
        }

        if (SourceOf(fact, node) is { } source && source.Equals(fact.Source))
        {
            fact = fact with { Source = source };

            // MS-VBAL §5.6.6: parentheses convert what they enclose to its own type. A conversion of their value, at another site, is to the type it is given to.
            if (fact.Site is ConversionSite.OperatorOperand && !ReferenceEquals(Enclosed(node), node) && source.Equals(fact.Destination))
            {
                return fact with { Destination = source };
            }
        }

        // the value of a clause is converted to the declared type of the selector.
        return fact.Site is ConversionSite.CaseTest && _related.Value.Selectors.TryGetValue(fact.Node, out var selector)
            && _pointers.TryGetValue(selector.Identity, out var compared) && compared.Equals(fact.Destination)
            ? fact with { Destination = compared }
            : fact;
    }

    private VBType? SourceOf(ConversionFact fact, SyntaxNode node)
    {
        // a For Each assigns its control variable at the variable's own expression: what is converted is an element of the array.
        if (fact is { Site: ConversionSite.Assignment, Operand: InputIndex.BinaryRightOperand } && _related.Value.Collections.TryGetValue(node.Identity, out var collection))
        {
            return _pointers.GetValueOrDefault(collection.Identity) is VBArrayType { ItemType: var item } ? item : null;
        }

        var source = (fact.Site, node) switch
        {
            // the operands of an operator, and the target and value of an assignment, are its children, in the order of their input index.
            (ConversionSite.OperatorOperand, VBOperatorExpression) or (ConversionSite.Assignment, AssignmentStatementNode)
                => node.Children.ElementAtOrDefault((int)fact.Operand),
            (ConversionSite.OperatorOperand, _) => null,
            // the second operand of what a loop evaluates at its control variable is its end or its step, which was converted at its own expression.
            (ConversionSite.LoopBound, _) when fact.Operand is not InputIndex.CoercionSourceValue => null,
            // a selector declared Variant is itself the first operand of the comparison: its clause's value is not converted before it.
            (ConversionSite.CaseTest, _) when fact.Operand is InputIndex.CoercionSourceValue && VariantSelectorOf(node) is { } selector => selector,
            _ => node,
        };

        return source is null ? null
            : _pointers.GetValueOrDefault(source.Identity)
                ?? (Enclosed(source) is SimpleNameExpressionNode read ? _variantReads.GetValueOrDefault(read.SourceLocation.Range) : null);
    }

    // MS-VBAL §5.6.6: the value of a parenthesized expression is that of the expression it encloses.
    private static SyntaxNode Enclosed(SyntaxNode source)
    {
        while (source is VBUnaryOperatorExpressionNode { Token: OperatorSymbolNames.UnaryArithmeticPrecedenceOp or OperatorSymbolNames.UnaryLetCoerceOp } parentheses)
        {
            source = parentheses.Operand;
        }

        return source;
    }

    private ExpressionNode? VariantSelectorOf(SyntaxNode clauseValue)
        => _related.Value.Selectors.TryGetValue(clauseValue.Identity, out var selector)
            && _procedure!.Expressions.TryGetValue(selector.Identity, out var fact) && fact.DeclaredType is VBVariantType ? selector : null;

    // the selector each value of a Case clause is compared with, and the collection each control variable of a For Each goes through.
    private sealed record Related(
        IReadOnlyDictionary<SyntaxNodeId, ExpressionNode> Selectors, IReadOnlyDictionary<SyntaxNodeId, ExpressionNode> Collections)
    {
        public static Related Of(IEnumerable<SyntaxNode> nodes)
        {
            var selectors = new Dictionary<SyntaxNodeId, ExpressionNode>();
            var collections = new Dictionary<SyntaxNodeId, ExpressionNode>();
            foreach (var node in nodes)
            {
                if (node is ForEachStatementNode loop)
                {
                    collections[loop.ControlExpression.Identity] = loop.CollectionExpression;
                }
                else if (node is SelectCaseStatementNode select)
                {
                    foreach (var value in select.CaseExpressionBlocks.SelectMany(block => block.Children).SelectMany(clause => clause.Children))
                    {
                        selectors[value.Identity] = select.ControlExpression;
                    }
                }
            }

            return new(selectors, collections);
        }
    }
}
