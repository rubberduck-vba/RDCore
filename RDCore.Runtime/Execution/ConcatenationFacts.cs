using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Semantics.Facts;
using RDCore.SDK.Semantics.Runtime.Operators;
using System.Collections.Immutable;

namespace RDCore.Runtime.Execution;

// RD-VBAL §5.6.9.3.2: an addition of two Strings, or of a String and Empty, concatenates. The sweep evaluates each instruction once and follows no path, so the
// operands it holds may not be those the code gives the operation: which additions concatenate is found from the code's paths (VariantSubtypeAnalysis).
internal static class ConcatenationFacts
{
    private const ArithmeticOperatorSemanticFlags Concatenates = ArithmeticOperatorSemanticFlags.VBStringEffectiveType;

    // the facts of a procedure, with the effective type String for each addition that concatenates on every path, whether or not the sweep got to it, and for no
    // other of those that are known about.
    public static RuntimeFacts Fill(
        RuntimeFacts facts, IReadOnlyDictionary<SyntaxNodeId, bool> concatenations, Lazy<IReadOnlyDictionary<SyntaxNodeId, SyntaxNode>> nodes)
    {
        var stated = new HashSet<SyntaxNodeId>();
        var operations = ImmutableArray.CreateBuilder<OperatorFact>(facts.Operations.Length);
        foreach (var operation in facts.Operations)
        {
            if (operation is not ArithmeticOperatorFact addition || !concatenations.TryGetValue(addition.Node, out var concatenates))
            {
                operations.Add(operation);
                continue;
            }

            stated.Add(addition.Node);
            operations.Add(concatenates == addition.Flags.HasFlag(Concatenates) ? addition
                : concatenates ? addition with { EffectiveType = VBStringType.TypeInfo, IsValueKnown = false, Error = null, Flags = Concatenates }
                : addition with { EffectiveType = null, IsValueKnown = false, Error = null, Flags = addition.Flags & ~Concatenates });
        }

        foreach (var node in concatenations.Where(each => each.Value && !stated.Contains(each.Key)).Select(each => each.Key))
        {
            if (nodes.Value.TryGetValue(node, out var expression) && expression is VBBinaryOperatorExpressionNode addition)
            {
                operations.Add(new ArithmeticOperatorFact(
                    node, addition.SourceLocation, addition.Token, VBStringType.TypeInfo, IsValueKnown: false, Error: null, Concatenates)
                {
                    OperatorLocation = addition.OperatorLocation,
                });
            }
        }

        return facts with { Operations = operations.ToImmutable() };
    }
}
