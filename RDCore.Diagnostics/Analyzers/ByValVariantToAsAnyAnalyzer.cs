using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics.Model;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Semantics;

namespace RDCore.Diagnostics.Analyzers;

/// <summary>
/// <c>RDC11061</c>: a <c>Variant</c> written <c>ByVal</c> for an <c>As Any</c> parameter of a <c>Declare</c> (<c>F ByVal v</c>). MS-VBA gives the library the
/// <c>Variant</c>'s type number there, and RD-VBA gives its value (RD-VBAL §5.2.3.5).
/// </summary>
/// <remarks>
/// A hint, once per call, on the first such argument. It is reported for a variable, an element, a field or a function result whose declared type is
/// <c>Variant</c>, and not for one that surely holds an object: a <c>Variant</c> local whose every reaching value is an object or <c>Nothing</c>
/// (<c>ProcedureSemanticsDto.VariantReads</c>). Of any other <c>Variant</c>, what it holds is not known.
/// </remarks>
internal sealed class ByValVariantToAsAnyAnalyzer : IModuleAnalyzer
{
    public IReadOnlyList<RDCoreDiagnosticCode> Codes => [RDCoreDiagnosticId.ByValVariantGivenToAsAny.ToCode()];

    public IEnumerable<AnalyzerFinding> Analyze(ModuleAnalysisContext context)
    {
        if (context.ParseResult.SyntaxTree is not { } module || context.Semantics is not { } semantics)
        {
            yield break;
        }

        // the arguments given to a Declare's As Any parameter, whose type has the name of the unknown type. A module that has none is done here.
        var asAny = semantics.Procedures.SelectMany(procedure => procedure.Arguments ?? [])
            .Where(argument => argument.IsExternal && string.Equals(argument.ParameterType, VBTypeNames.VBUnknown, StringComparison.OrdinalIgnoreCase))
            .Select(argument => argument.Argument)
            .ToHashSet();
        if (asAny.Count == 0)
        {
            yield break;
        }

        var facts = semantics.Procedures.SelectMany(procedure => procedure.Expressions).DistinctBy(fact => fact.Node).ToDictionary(fact => fact.Node);
        var reads = semantics.Procedures.SelectMany(procedure => procedure.VariantReads ?? []).DistinctBy(read => read.Location.Range)
            .ToDictionary(read => read.Location.Range);

        // the subtypes that are objects: Object (which Nothing is too), and the classes the module's expressions are declared as.
        var objects = facts.Values.Where(fact => fact.TypeKind is DeclaredTypeKind.Class or DeclaredTypeKind.Object)
            .Select(fact => fact.DeclaredType)
            .OfType<string>()
            .Append(VBTypeNames.VBObject)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var call in module.Descendants())
        {
            var arguments = call switch
            {
                IndexExpressionNode index => index.Arguments,
                CallStatementNode statement => statement.Arguments,
                _ => [],
            };

            var reported = arguments
                .Select(argument => argument is NamedArgumentNode named ? named.Value : argument)
                .OfType<ByValArgumentExpressionNode>()
                .FirstOrDefault(byVal => asAny.Contains(byVal.Identity) && IsVariant(byVal.Operand));
            if (reported is not null && ExpressionWriter.Write(reported.Operand) is { } written)
            {
                yield return new AnalyzerFinding(
                    RDCoreDiagnosticId.ByValVariantGivenToAsAny.ToCode(), reported.SourceLocation.Range, DiagnosticSeverity.Hint,
                    AnalyzerMessages.Format(RDCoreDiagnosticsResources.ByValVariantGivenToAsAny_Message, written));
            }
        }

        // a variable, an element, a field or a function result declared Variant; not a constant, an operation or a value in parentheses.
        bool IsVariant(ExpressionNode operand)
            => operand is SimpleNameExpressionNode or MemberAccessExpressionNode or IndexExpressionNode or DictionaryAccessExpressionNode
                && facts.TryGetValue(operand.Identity, out var fact)
                && fact is { Error: null, DeclaredType: VBTypeNames.VBVariant, IsArray: false }
                && fact.Classification != ExpressionClassification.Constant
                && !SurelyHoldsAnObject(operand.SourceLocation.Range);

        bool SurelyHoldsAnObject(SourceRange operand)
            => reads.TryGetValue(operand, out var read)
                && read.Subtypes is { IsComplete: true, Subtypes.Length: > 0 }
                && read.Subtypes.Subtypes.All(objects.Contains);
    }
}
