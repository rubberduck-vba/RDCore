using RDCore.Runtime.LanguageCore.Errors;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Semantics;
using System.Collections.Immutable;
using static RDCore.Runtime.LanguageCore.Static.DeferredUses;

namespace RDCore.Runtime.LanguageCore.Static;

// MS-VBAL §5.6.10: a name nothing declares is a compile error under Option Explicit, and the implicit Variant local otherwise. Either way, what the code does
// with it is a fact for tooling (RD-VBA addition), never a declaration: the runtime never reads it. Candidates come from the static pass's declared types only,
// since a procedure with a compile error is never evaluated.
public static class DeferredSymbolAnalysis
{
    public static ImmutableArray<DeferredSymbolFact> Of(
        StatementBlock block, IReadOnlyDictionary<SyntaxNodeId, ExpressionFact> facts, IReadOnlyList<ArgumentFact> arguments, LexicalScope? scope,
        bool is64Bit)
    {
        var implicitLocals = ImplicitLocalsOf(scope);
        var parameterTypes = ParameterTypesOf(arguments, is64Bit);
        var roles = RolesOf(block, facts);

        var names = new Dictionary<string, Builder>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in Walk(block).OfType<SimpleNameExpressionNode>())
        {
            var role = roles.GetValueOrDefault(name.Identity) ?? new Role(DeferredUseKind.Read);
            if (role.Skip || !facts.TryGetValue(name.Identity, out var fact) || !IsUndeclared(fact, role.Kind, implicitLocals, out var local))
            {
                continue;
            }

            if (!names.TryGetValue(name.IdentifierName, out var builder))
            {
                names[name.IdentifierName] = builder = new Builder(name.WrittenName, name.SourceLocation, local);
            }

            builder.Uses.Add(Use(role, name.SourceLocation, builder.Candidates, parameterTypes, name.Identity, facts));
        }

        return [.. names.Values.OrderBy(builder => builder.Location.Range.Start).Select(builder => builder.ToFact())];
    }

    // the compile errors of a procedure, with Variable not defined once per name: MS-VBA stops at the first error, and a name it does not know is one
    // mistake, however often the procedure writes it.
    public static ImmutableArray<VBCompileErrorInfo> OncePerName(ImmutableArray<VBCompileErrorInfo> errors, ImmutableArray<DeferredSymbolFact> symbols)
    {
        var later = symbols.SelectMany(symbol => symbol.Uses.Skip(1)).Select(use => use.Location).ToHashSet();
        return later.Count == 0
            ? errors
            : [.. errors.Where(error => error.ErrorId != (int)VBCompileErrorId.VariableNotDefined || !later.Contains(error.Location))];
    }

    internal static Dictionary<SemanticId, VBLocalVariableSymbol> ImplicitLocalsOf(LexicalScope? scope)
        => scope?.Declarations.OfType<VBLocalVariableSymbol>()
            .Where(local => local.DeclaredBy is LocalDeclarationKind.Implicit)
            // two procedures of one name (a compile error of its own) share a scope, so declare the one implicit local twice: the first answers for both.
            .DistinctBy(local => local.SemanticId)
            .ToDictionary(local => local.SemanticId)
            ?? [];

    internal static Dictionary<SyntaxNodeId, VBType?> ParameterTypesOf(IReadOnlyList<ArgumentFact> arguments, bool is64Bit)
        => arguments.GroupBy(argument => argument.Argument).ToDictionary(group => group.Key, group => ParameterTypeOf(group.First(), is64Bit));

    internal static bool IsUndeclared(
        ExpressionFact fact, DeferredUseKind kind, IReadOnlyDictionary<SemanticId, VBLocalVariableSymbol> implicitLocals, out VBLocalVariableSymbol? local)
    {
        local = null;
        if (fact.Binding is { } binding)
        {
            return implicitLocals.TryGetValue(binding, out local);
        }

        // a callee nothing declares is unbound with no error of its own: the call it is the callee of has the error.
        return fact.Error?.ErrorId is (int)VBCompileErrorId.VariableNotDefined or (int)VBCompileErrorId.SubOrFunctionNotDefined
            || (fact.Error is null && fact.DeclaredType is VBUnknownType && kind is DeferredUseKind.Call);
    }

    private sealed class Builder(string name, SourceLocation location, VBLocalVariableSymbol? local)
    {
        public SourceLocation Location { get; } = location;

        public List<DeferredUseFact> Uses { get; } = [];

        public Candidates Candidates { get; } = new(name);

        public DeferredSymbolFact ToFact() => new(name, Location, [.. Uses], Candidates.Names)
        {
            Variable = local?.Uri,
            Resolved = Candidates.Resolved,
            CandidateTypes = Candidates.Types,
        };
    }
}
