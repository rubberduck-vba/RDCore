using RDCore.Runtime.LanguageCore.Flow;
using RDCore.Runtime.LanguageCore.Refactoring;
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
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Semantics;
using System.Collections.Immutable;

namespace RDCore.LanguageServer.Services.Refactoring.DeclareAsClass;

/// <summary>
/// Why a local is not declared as the class of its objects.
/// </summary>
internal enum DeclareAsClassRefusalKind
{
    /// <summary>
    /// Its <c>Set</c> statements give objects of more than one class.
    /// </summary>
    SeveralClasses,

    /// <summary>
    /// A <c>Set</c> statement gives an object whose class is not known.
    /// </summary>
    UnknownClass,

    /// <summary>
    /// It is passed by reference, or to a procedure known only when the code runs, which may <c>Set</c> it to an object of another class.
    /// </summary>
    PassedByReference,

    /// <summary>
    /// It is the control variable of a <c>For Each</c> loop, which <c>Set</c>s it to each element.
    /// </summary>
    ForEachControl,

    /// <summary>
    /// A <c>Variant</c> that a statement other than <c>Set</c> writes: it may hold a value that is not an object.
    /// </summary>
    NotAnObjectWrite,

    /// <summary>
    /// A <c>Variant</c> that a read may find <c>Empty</c>, which a variable of a class never holds.
    /// </summary>
    ReadsEmpty,

    /// <summary>
    /// A <c>Variant</c> whose values are not all known: a <c>Static</c> one, or one of a procedure the analysis could not follow.
    /// </summary>
    NotKnown,
}

/// <summary>
/// Why a local is not declared as the class of its objects, and where.
/// </summary>
/// <param name="Kind">Why.</param>
/// <param name="Line">The line of the statement it is about, from 1; <see langword="null"/> when it is about none.</param>
/// <param name="Classes">The classes, for <see cref="DeclareAsClassRefusalKind.SeveralClasses"/>; empty otherwise.</param>
internal sealed record class DeclareAsClassRefusal(DeclareAsClassRefusalKind Kind, int? Line = null, ImmutableArray<string> Classes = default);

/// <summary>
/// The declaration of a local as the class of its objects: the local, the class, the edits, or why it is refused.
/// </summary>
/// <param name="Variable">The name of the local, as it is declared.</param>
/// <param name="ClassName">
/// The class, written with the name of its library (<c>Scripting.Dictionary</c>); <see langword="null"/> when it is not one class.
/// </param>
/// <param name="Edits">The edits, in the text of the module; empty when it is refused.</param>
/// <param name="Refusal">Why it is refused; <see langword="null"/> when it is not.</param>
internal sealed record class DeclareAsClassPlan(string Variable, string? ClassName, IReadOnlyList<RefactorTextEdit> Edits, DeclareAsClassRefusal? Refusal);

/// <summary>
/// Declare As Class (<see cref="SDK.Semantics.Refactoring.RefactoringKinds.DeclareAsClass"/>, RD-VBAL §2.4.4): a local declared <c>Object</c> or
/// <c>Variant</c> that the code only <c>Set</c>s to objects of one class, declared as that class. On a <c>CreateObject</c> call of a class of a library the
/// project references, the call is also written as <c>New</c>.
/// </summary>
/// <remarks>
/// What the program does with the local is the same: every <c>Set</c> gives an object of the class, or <c>Nothing</c>; no call may <c>Set</c> it to
/// another; and a <c>Variant</c> holds nothing but those objects, from its first read on. What the class has of the members the code uses is the compiler's
/// to say, which the service checks of the edited module.
/// </remarks>
internal static class DeclareAsClassPlanner
{
    /// <summary>
    /// The plan of the local at a position: on its declaration, or on a <c>CreateObject</c> call a <c>Set</c> statement assigns it.
    /// </summary>
    /// <param name="context">The workspace, bound.</param>
    /// <param name="source">The module.</param>
    /// <param name="position">The position, in the text of the module.</param>
    /// <returns>
    /// The plan; <see langword="null"/> where no local declared <c>Object</c> or <c>Variant</c> is, or where none of its objects has a known class.
    /// </returns>
    public static DeclareAsClassPlan? Plan(RenameContext context, RenameModule source, SourcePosition position)
    {
        if (source.Syntax.Children.OfType<MemberDeclarationNode>()
                .FirstOrDefault(member => member is not ExternalMemberDeclarationNode && Contains(member.SourceLocation.Range, position)) is not { } procedure)
        {
            return null;
        }

        var scope = NameOccurrences.ScopeOf(context, source, position);
        var evaluation = new StaticEvaluationContext(context.Resolver, scope, Environment: context.Environment);
        var sets = procedure.Descendants().OfType<AssignmentStatementNode>().ToList();

        // on a call, the local is the one its Set statement assigns; on a declaration, its name or its As clause, the one it declares.
        var call = sets.FirstOrDefault(set => set is { Kind: AssignmentKind.Set, Target: SimpleNameExpressionNode }
            && Contains(set.Value.SourceLocation.Range, position) && CreatesOf(evaluation, set.Value) is { Source: ObjectClassSource.ReferencedLibrary });
        var declarations = procedure.Descendants().OfType<VariableDeclarationNode>().ToList();
        var at = call is { Target: SimpleNameExpressionNode target }
            ? target.SourceLocation.Range.Start
            : declarations.LastOrDefault(declaration => Contains(declaration.SourceLocation.Range, position)
                || declaration.Children.OfType<AsTypeExpressionNode>().Any(clause => Contains(clause.SourceLocation.Range, position))) is { } written
                ? (written.NameRange ?? written.SourceLocation.Range).Start
                : (SourcePosition?)null;
        if (at is not { } named
            || RenameBinding.SymbolAt(context, source.Module, named, source.Document)?.Symbol is not VBLocalVariableSymbol local
            || local is VBParameterSymbol || local.ResolvedType is not (VBObjectType or VBVariantType)
            || declarations.FirstOrDefault(declaration => IsDeclarationOf(context, source, declaration, local)) is not { } declared
            || declared.Children.OfType<AsTypeExpressionNode>().FirstOrDefault() is not { AsAutoObject: false, IsArrayDef: false } asType
            || declared.Children.OfType<ArrayBoundsNode>().Any())
        {
            return null;
        }

        bool IsLocal(ExpressionNode name) => name is SimpleNameExpressionNode simple
            && context.Resolver.ResolveValue(simple, ScopeKind.Local, scope.Uri).Symbol?.SemanticId == local.SemanticId;

        // every Set gives an object of one class, or Nothing.
        var classes = new List<VBClassType>();
        DeclareAsClassRefusal? refusal = null;
        foreach (var set in sets.Where(set => set.Kind == AssignmentKind.Set && IsLocal(set.Target)))
        {
            if (set.Value is LiteralExpressionNode { StaticValue: VBNothingValue })
            {
                continue;
            }

            if (ObjectClassInference.CandidateClassesOf(evaluation, set.Value, context.ScopeTree, Project(context), described: null) is [var one])
            {
                classes.Add(one);
            }
            else
            {
                refusal ??= new(DeclareAsClassRefusalKind.UnknownClass, LineOf(set));
            }
        }

        var distinct = classes.DistinctBy(each => each.Symbol.SemanticId).ToList();
        if (distinct.Count == 0)
        {
            return null;
        }

        var name = declared.Name;
        if (distinct.Count > 1)
        {
            return new(name, null, [], new(DeclareAsClassRefusalKind.SeveralClasses, Classes: [.. distinct.Select(NameCandidates.ClassNameOf)]));
        }

        var className = NameCandidates.ClassNameOf(distinct[0]);
        refusal ??= WrittenOtherwise(procedure, local, IsLocal, context, source, scope);
        if (refusal is not null)
        {
            return new(name, className, [], refusal);
        }

        // the node is the whole As clause.
        var edits = new List<RefactorTextEdit> { new() { Range = asType.SourceLocation.Range, NewText = $"As {className}" } };
        if (call is not null)
        {
            edits.Add(new RefactorTextEdit { Range = call.Value.SourceLocation.Range, NewText = $"New {className}" });
        }

        return new(name, className, edits, null);
    }

    // what else may give the local a value: a call it is passed to, a For Each loop; and, for a Variant, a write other than Set, or a read before any write.
    private static DeclareAsClassRefusal? WrittenOtherwise(
        MemberDeclarationNode procedure, VBLocalVariableSymbol local, Func<ExpressionNode, bool> isLocal, RenameContext context, RenameModule source,
        LexicalScope scope)
    {
        if (procedure.Descendants().OfType<ForEachStatementNode>().FirstOrDefault(loop => isLocal(loop.ControlExpression)) is { } control)
        {
            return new(DeclareAsClassRefusalKind.ForEachControl, control.SourceLocation.Range.Start.Line + 1);
        }

        // an argument a procedure takes by reference is the local itself, which the procedure may Set; a call bound when the code runs takes it as it will.
        var (model, instructions) = NameCandidates.Analyze(context, source, procedure, scope);
        var byValue = model.Arguments
            .Where(argument => argument.IsLibrary || argument.Mechanism is ParameterKind.ExplicitByVal or ParameterKind.ImplicitByVal)
            .Select(argument => argument.Argument).ToHashSet();
        if (ArgumentsOf(procedure).FirstOrDefault(argument => isLocal(argument) && !byValue.Contains(argument.Identity)) is { } passed)
        {
            return new(DeclareAsClassRefusalKind.PassedByReference, passed.SourceLocation.Range.Start.Line + 1);
        }

        if (local.ResolvedType is not VBVariantType)
        {
            return null;
        }

        if (procedure.Descendants().OfType<AssignmentStatementNode>().FirstOrDefault(write => write.Kind != AssignmentKind.Set && isLocal(write.Target)) is
            { } let)
        {
            return new(DeclareAsClassRefusalKind.NotAnObjectWrite, LineOf(let));
        }

        if (local.IsStatic)
        {
            return new(DeclareAsClassRefusalKind.NotKnown);
        }

        var variants = VariantSubtypeAnalysis.Of(model, instructions, context.ScopeTree, new HashSet<SemanticId> { local.SemanticId });
        if (variants.Assigned.GetValueOrDefault(local.SemanticId) is not { IsComplete: true })
        {
            return new(DeclareAsClassRefusalKind.NotKnown);
        }

        return variants.Reads.Where(read => read.Variable == local.SemanticId.Uri)
            .FirstOrDefault(read => !read.Subtypes.IsComplete || read.Subtypes.Subtypes.Contains(VBTypeNames.VBEmpty, StringComparer.OrdinalIgnoreCase)) is
            { } empty
            ? new(DeclareAsClassRefusalKind.ReadsEmpty, empty.Location.Range.Start.Line + 1)
            : null;
    }

    // the arguments of every call of the procedure, as the argument lists write them: a named argument is the value it names.
    private static IEnumerable<ExpressionNode> ArgumentsOf(MemberDeclarationNode procedure)
        => procedure.Descendants()
            .SelectMany(node => node switch
            {
                CallStatementNode call => call.Arguments,
                IndexExpressionNode index => index.Arguments,
                _ => [],
            })
            .Select(argument => argument is NamedArgumentNode named ? named.Value : argument);

    private static ObjectCreationFact? CreatesOf(StaticEvaluationContext evaluation, ExpressionNode value)
    {
        var facts = new ExpressionFactCollector();
        ExpressionStaticSemanticsEvaluator.Evaluate(evaluation with { Facts = facts, Bindings = null }, value);
        return facts.TryGet(value.Identity, out var fact) ? fact.Creates : null;
    }

    private static bool IsDeclarationOf(RenameContext context, RenameModule source, VariableDeclarationNode declaration, VBLocalVariableSymbol local)
        => string.Equals(declaration.Name, local.Name, StringComparison.OrdinalIgnoreCase)
            && RenameBinding.SymbolAt(context, source.Module, (declaration.NameRange ?? declaration.SourceLocation.Range).Start, source.Document)?.Symbol
                is { } declared && declared.SemanticId == local.SemanticId;

    private static IReadOnlyList<(Uri Uri, ModuleNode Module)> Project(RenameContext context)
        => [.. context.Modules.Select(each => (each.Module, each.Syntax))];

    private static int LineOf(SyntaxNode node) => node.SourceLocation.Range.Start.Line + 1;

    private static bool Contains(SourceRange range, SourcePosition position) => range.Start <= position && position <= range.End;
}
