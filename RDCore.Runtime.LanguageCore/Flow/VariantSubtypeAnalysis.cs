using RDCore.Runtime.LanguageCore.Instructions;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Semantics;
using RDCore.SDK.Semantics.Flow;
using System.Collections.Immutable;

namespace RDCore.Runtime.LanguageCore.Flow;

/// <summary>
/// Finds the subtypes the <c>Variant</c> automatic locals of a procedure may hold (<see cref="VariantSubtypes"/>): at each read, those of the definitions that
/// reach it (<see cref="VariantReadFact"/>), and over the procedure, those its writes give each variable.
/// </summary>
/// <remarks>
/// The subtype of a definition is the declared type of the value an assignment gives (<c>v = 1</c> is an <c>Integer</c>), and <c>Empty</c> for the variable's
/// initial value. Any other definition - a value whose declared type is a <c>Variant</c>, a loop's control variable, an argument a call may assign, a file
/// statement's input - gives a subtype that is not known. Nothing is stated when the pass could not see every expression of the body, or when the graph
/// approximates a path (<see cref="ControlFlowImprecision"/>).
/// </remarks>
public static class VariantSubtypeAnalysis
{
    /// <summary>
    /// What the analysis of a procedure found: each read's subtypes, the subtype an evaluation in written order is to take a read to have, and each
    /// variable's subtypes.
    /// </summary>
    /// <param name="Reads">The reads, in the order they are written in.</param>
    /// <param name="ReadSubtypes">
    /// By the read's expression, the subtype of each read where an evaluation in written order holds a value that may not be the one reaching it: the one
    /// subtype that reaches it, or <c>Variant</c> when that is not known. A read it does not name holds the value that reaches it.
    /// </param>
    /// <param name="Assigned">The subtypes the writes of each variable give it.</param>
    public sealed record class Result(
        ImmutableArray<VariantReadFact> Reads,
        ImmutableDictionary<SyntaxNodeId, VBType> ReadSubtypes,
        ImmutableDictionary<SemanticId, VariantSubtypes> Assigned)
    {
        /// <summary>
        /// What is found of a procedure the pass could not follow: nothing.
        /// </summary>
        public static Result None { get; } = new([], ImmutableDictionary<SyntaxNodeId, VBType>.Empty, ImmutableDictionary<SemanticId, VariantSubtypes>.Empty);
    }

    /// <summary>
    /// Finds the subtypes of the procedure's <c>Variant</c> automatic locals.
    /// </summary>
    /// <param name="model">What the static pass found out about the body.</param>
    /// <param name="instructions">The lowered body.</param>
    /// <param name="scopes">The scopes of the workspace, which tell what kind of variable each binding is.</param>
    /// <param name="variantLocals">The automatic local variables of the procedure that are declared <c>Variant</c>, and are not arrays.</param>
    /// <returns>What was found; <see cref="Result.None"/> when nothing could be established.</returns>
    public static Result Of(ProcedureSemanticModel model, InstructionList instructions, ScopeTree scopes, IReadOnlySet<SemanticId> variantLocals)
    {
        if (!model.IsFullyAnalyzed || variantLocals.Count == 0)
        {
            return Result.None;
        }

        var graph = ControlFlowGraph.Of(instructions);
        if (graph.Imprecision != ControlFlowImprecision.None)
        {
            return Result.None;
        }

        var accesses = DefinitionsAndUses.Of(instructions, model, scopes);
        var reaching = ReachingDefinitions.Of(graph, accesses, ErrorHandlingStates.Of(graph));
        var items = accesses.Instructions.Items;

        VBType? SubtypeOf(VariableDefinition definition) => definition switch
        {
            { Kind: VariableDefinitionKind.Entry } => VBEmptyType.TypeInfo,
            { Kind: VariableDefinitionKind.Assignment, IsComplete: true }
                when items[definition.Offset].Node is AssignmentStatementNode { Value: var value }
                && model.Expressions.TryGetValue(value.Identity, out var fact)
                && fact.DeclaredType is { } type and not (VBVariantType or VBUnknownType) => type,
            _ => null,
        };

        var reads = new List<VariantReadFact>();
        var readSubtypes = ImmutableDictionary.CreateBuilder<SyntaxNodeId, VBType>();
        foreach (var use in accesses.Uses.Where(use => variantLocals.Contains(use.Variable) && graph.IsReachable(use.Offset)))
        {
            // a write to a part of the variable reads the rest of it, and passing it by reference may be how it is given a value: neither reads its subtype.
            if (use.Expression is not SimpleNameExpressionNode name
                || accesses.DefinitionsAt(use.Offset).Any(definition => definition.Variable == use.Variable && !definition.IsComplete))
            {
                continue;
            }

            var reachingDefinitions = reaching.ReachingBefore(use.Offset, use.Variable)
                .Where(definition => definition.Kind is VariableDefinitionKind.Entry || graph.IsReachable(definition.Offset))
                .ToList();
            var subtypes = reachingDefinitions.Select(SubtypeOf).ToList();
            var read = Subtypes(subtypes);
            reads.Add(new VariantReadFact(use.Variable.Uri, name.IdentifierName, name.SourceLocation, read));

            // an evaluation in written order holds, at the read, what the last definition written before it left: right when that one alone reaches it.
            var lastWritten = accesses.Definitions
                .Where(definition => definition.Variable == use.Variable && definition.Offset < use.Offset)
                .MaxBy(definition => definition.Offset);
            if (reachingDefinitions is [var only] && only == lastWritten)
            {
                continue;
            }

            readSubtypes[name.Identity] = read.OnlySubtype is not null ? OneOf(subtypes) : VBVariantType.TypeInfo;
        }

        var assigned = accesses.Definitions
            .Where(definition => variantLocals.Contains(definition.Variable)
                && definition.Kind is not VariableDefinitionKind.Entry && graph.IsReachable(definition.Offset))
            .GroupBy(definition => definition.Variable)
            .ToImmutableDictionary(writes => writes.Key, writes => Subtypes([.. writes.Select(SubtypeOf)]));

        return new Result(
            [.. reads.DistinctBy(read => read.Location.Range).OrderBy(read => read.Location.Range.Start)], readSubtypes.ToImmutable(), assigned);
    }

    // MS-VBAL §2.2: of the one type under its two names, the one that says LongPtr, whichever is written first.
    private static VBType OneOf(IReadOnlyList<VBType?> subtypes)
        => subtypes.FirstOrDefault(type => DeclaredTypeKinds.IsLongPtr(type) == true && type!.Equals(subtypes[0])) ?? subtypes[0]!;

    private static VariantSubtypes Subtypes(IReadOnlyList<VBType?> subtypes) => VariantSubtypes.OfTypes(subtypes);
}
