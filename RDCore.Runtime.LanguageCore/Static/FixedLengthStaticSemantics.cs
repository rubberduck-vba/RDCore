using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Semantics;
using RDCore.Runtime.LanguageCore.Static.Abstract;

namespace RDCore.Runtime.LanguageCore.Static;

// MS-VBAL §5.2.3.1.4: the length of a String * n can be the name of a constant, which the tree keeps as text. The fact of the reference is recorded under the
// identity of the As clause that names it, so that the constant is counted as read, and the code around it as analyzed. What is wrong with a length is
// DeclaredSizeStaticSemantics' to report.
public static class FixedLengthStaticSemantics
{
    // the model of a procedure, with the constants its lengths name: only a valid one that is not fully analyzed can lack one.
    public static ProcedureSemanticModel WithLengths(
        ProcedureSemanticModel model, StatementBlock body, StaticEvaluationContext? context, StaticSemanticsOptions options)
    {
        if (model.IsFullyAnalyzed || !model.IsValid || context is not { } resolved)
        {
            return model;
        }

        var facts = new ExpressionFactCollector();
        foreach (var fact in model.Expressions.Values)
        {
            facts.Record(fact);
        }

        Record(body.Children, resolved with { Facts = facts }, options);
        return model with { Expressions = facts.ToImmutable(), IsFullyAnalyzed = ExpressionCoverage.IsCovered(body, options, facts) };
    }

    // context.Facts is given the fact of each name.
    internal static void Record(IEnumerable<SyntaxNode> code, StaticEvaluationContext context, StaticSemanticsOptions options)
    {
        foreach (var asType in code.SelectMany(node => node.Descendants()).OfType<AsTypeExpressionNode>().Where(asType => !options.IsDead(asType.SourceLocation)))
        {
            if (NameOf(asType) is { } name)
            {
                // the length ends the clause.
                var (uri, end) = (asType.SourceLocation.Uri, asType.SourceLocation.Range.End);
                var written = new SourceLocation(uri, new SourceRange(end.Line, end.Character - name.Length, end.Line, end.Character));
                _ = ExpressionStaticSemanticsEvaluator.Evaluate(context, new SimpleNameExpressionNode(asType.Identity, written, name));
            }
        }
    }

    internal static string? NameOf(AsTypeExpressionNode asType) => asType.FixedLength is [not ('&' or (>= '0' and <= '9')), ..] name ? name : null;
}
