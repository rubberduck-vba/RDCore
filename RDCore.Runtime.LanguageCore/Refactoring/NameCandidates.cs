using RDCore.Runtime.LanguageCore.Flow;
using RDCore.Runtime.LanguageCore.Instructions;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.Runtime.LanguageCore.Static.Abstract;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Semantics;
using System.Collections.Immutable;

namespace RDCore.Runtime.LanguageCore.Refactoring;

/// <summary>
/// The types a name written in a procedure may hold a value of, where its declaration does not say: what a hover says of it.
/// </summary>
/// <param name="Name">The name, as it is written there.</param>
/// <param name="Range">Where it is written.</param>
/// <param name="Candidates">The names of the types, each once, in the order they are found: a class of a library by its library's name and its own.</param>
/// <param name="IsComplete">Whether every value the code gives the name has a known type; when it is not, the name may hold others.</param>
/// <param name="IsInferred">
/// Whether the types are inferred from how the code uses the name: classes from what it is <c>Set</c> to, or what an undeclared name is used as; the
/// subtypes a <c>Variant</c> local's writes give it are not.
/// </param>
public sealed record class NameCandidate(string Name, SourceRange Range, ImmutableArray<string> Candidates, bool IsComplete, bool IsInferred);

/// <summary>
/// The candidate types of the name at a position of a procedure: the subtypes of a <c>Variant</c> local (<see cref="VariantSubtypeAnalysis"/>), the classes
/// of an object the code <c>Set</c>s (<see cref="ObjectClassInference"/>), and the types an undeclared name's uses give it (<see cref="DeferredSymbolFact"/>).
/// </summary>
/// <remarks>
/// A local's subtypes are those of the values that reach the read at the position, or those of all its writes elsewhere in the procedure. Its subtype
/// <c>Object</c> is the classes it is <c>Set</c> to, when they are known. A name declared as a type that is neither <c>Variant</c> nor <c>Object</c> has none.
/// </remarks>
public static class NameCandidates
{
    private const string ObjectSubtype = "Object";

    /// <summary>
    /// The candidate types of the name at a position.
    /// </summary>
    /// <param name="context">The workspace, bound.</param>
    /// <param name="module">The module.</param>
    /// <param name="position">The position.</param>
    /// <param name="document">The document of the module's part the position is in; <see langword="null"/> for the first part at the address.</param>
    /// <param name="described">The symbols a library's description declares, by the library's name, which name the classes <c>CreateObject</c> creates.</param>
    /// <returns>The candidates; <see langword="null"/> where no name of a procedure is written, or where nothing is known of it.</returns>
    public static NameCandidate? At(
        RenameContext context, Uri module, SourcePosition position, Uri? document, Func<string, IReadOnlyList<Symbol>>? described)
    {
        if (context.Modules.FirstOrDefault(candidate => candidate.Is(module, document)) is not { } source
            || source.Syntax.Children.OfType<MemberDeclarationNode>()
                .FirstOrDefault(member => member is not ExternalMemberDeclarationNode && Contains(member.SourceLocation.Range, position)) is not { } procedure
            || procedure.Descendants().OfType<SimpleNameExpressionNode>().LastOrDefault(name => Contains(name.SourceLocation.Range, position)) is not { } name
            || StatementStaticSemanticsEvaluator.RaisedNamesIn(procedure.Descendants()).Contains(name))
        {
            return null;
        }

        var scope = NameOccurrences.ScopeOf(context, source, position);
        var evaluation = new StaticEvaluationContext(context.Resolver, scope, Environment: context.Environment);
        var symbol = RenameBinding.SymbolAt(context, module, position, document)?.Symbol;
        var range = name.SourceLocation.Range;
        var written = name.IdentifierName;
        switch (symbol)
        {
            case VBLocalVariableSymbol { IsStatic: false, ResolvedType: VBVariantType } local when local is not VBParameterSymbol:
            {
                var (model, instructions) = Analyze(context, source, procedure, scope);
                var variants = VariantSubtypeAnalysis.Of(model, instructions, context.ScopeTree, new HashSet<SemanticId> { local.SemanticId });
                var subtypes = variants.Reads.FirstOrDefault(read => Contains(read.Location.Range, position))?.Subtypes
                    ?? variants.Assigned.GetValueOrDefault(local.SemanticId);
                var classes = ClassesOf(context, evaluation, name, described);
                if (subtypes is not { Subtypes.Length: > 0 })
                {
                    return classes.Length == 0 ? null : new NameCandidate(written, range, classes, IsComplete: true, IsInferred: true);
                }

                // a write of an object gives the subtype Object; the classes it is Set to say which.
                var replaced = classes.Length > 0 && subtypes.Subtypes.Contains(ObjectSubtype, StringComparer.OrdinalIgnoreCase);
                ImmutableArray<string> found = replaced
                    ? [.. subtypes.Subtypes.Where(subtype => !subtype.Equals(ObjectSubtype, StringComparison.OrdinalIgnoreCase)).Concat(classes)]
                    : subtypes.Subtypes;
                return new NameCandidate(written, range, [.. found.Distinct(StringComparer.OrdinalIgnoreCase)], subtypes.IsComplete, replaced);
            }

            case ITypedSymbol { ResolvedType: VBObjectType or VBVariantType }:
            {
                var classes = ClassesOf(context, evaluation, name, described);
                return classes.Length == 0 ? null : new NameCandidate(written, range, classes, IsComplete: true, IsInferred: true);
            }

            case null:
            {
                // a name nothing declares is what its uses make it, and the classes it is Set to.
                var (model, _) = Analyze(context, source, procedure, scope);
                var uses = model.DeferredSymbols.FirstOrDefault(fact => fact.Name.Equals(written, StringComparison.OrdinalIgnoreCase))?.Candidates ?? [];
                var classes = ClassesOf(context, evaluation, name, described);
                ImmutableArray<string> found = [.. uses.Where(use => classes.Length == 0 || !use.Equals(ObjectSubtype, StringComparison.OrdinalIgnoreCase))
                    .Concat(classes).Distinct(StringComparer.OrdinalIgnoreCase)];
                return found.Length == 0 ? null : new NameCandidate(written, range, found, IsComplete: true, IsInferred: true);
            }

            default:
                return null;
        }
    }

    // the classes of the objects the project Sets the name to, as a declaration names each.
    private static ImmutableArray<string> ClassesOf(
        RenameContext context, StaticEvaluationContext evaluation, SimpleNameExpressionNode name, Func<string, IReadOnlyList<Symbol>>? described)
        => [.. ObjectClassInference
            .CandidateClassesOf(evaluation, name, context.ScopeTree, [.. context.Modules.Select(each => (each.Module, each.Syntax))], described)
            .Select(ClassNameOf)
            .Distinct(StringComparer.OrdinalIgnoreCase)];

    // a class of a type library by its library's name and its own: Scripting.Dictionary.
    internal static string ClassNameOf(VBClassType type)
        => type.Symbol.GetProperty(SymbolProperties.Library) is { Length: > 0 } library ? $"{library}.{type.Name}" : type.Name;

    // the static pass and the lowered body of a procedure, which the flow analyses read.
    internal static (ProcedureSemanticModel Model, InstructionList Instructions) Analyze(
        RenameContext context, RenameModule source, MemberDeclarationNode procedure, LexicalScope scope)
    {
        var block = new StatementBlock([.. procedure.Children]);
        var options = new InstructionLoweringOptions(Language: context.Language, DrawsOnMe: GraphicsStatementStaticSemantics.DrawsOnMe(source.Designer));
        var model = StatementStaticSemanticsEvaluator.Analyze(new SemanticId(scope.Uri), block, options.StaticSemantics(), procedure.MemberKind,
            new StaticEvaluationContext(context.Resolver, scope, Environment: context.Environment));
        return (model, InstructionListLowering.Lower(block, options, procedure.MemberKind).InstructionList);
    }

    private static bool Contains(SourceRange range, SourcePosition position) => range.Start <= position && position <= range.End;
}
