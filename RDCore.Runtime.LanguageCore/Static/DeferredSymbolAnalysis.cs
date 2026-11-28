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
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Semantics;
using System.Collections.Immutable;

namespace RDCore.Runtime.LanguageCore.Static;

// MS-VBAL §5.6.10: a name nothing declares is a compile error under Option Explicit, and the implicit Variant local otherwise. Either way, what the code does
// with it is a fact for tooling (RD-VBA addition), never a declaration: the runtime never reads it. Candidates come from the static pass's declared types only,
// since a procedure with a compile error is never evaluated.
public static class DeferredSymbolAnalysis
{
    public static ImmutableArray<DeferredSymbolFact> Of(
        StatementBlock block, IReadOnlyDictionary<SyntaxNodeId, ExpressionFact> facts, IReadOnlyList<ArgumentFact> arguments, LexicalScope? scope)
    {
        var implicitLocals = scope?.Declarations.OfType<VBLocalVariableSymbol>()
            .Where(local => local.DeclaredBy is LocalDeclarationKind.Implicit)
            .ToDictionary(local => local.SemanticId)
            ?? [];

        var parameterTypes = arguments.GroupBy(argument => argument.Argument).ToDictionary(group => group.Key, group => group.First().ParameterType);
        var roles = RolesOf(block, facts);

        var names = new Dictionary<string, Builder>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in Walk(block).OfType<SimpleNameExpressionNode>())
        {
            if (!roles.TryGetValue(name.Identity, out var role))
            {
                role = new Role(DeferredUseKind.Read);
            }

            if (role.Skip || !facts.TryGetValue(name.Identity, out var fact) || !IsUndeclared(fact, role.Kind, implicitLocals, out var local))
            {
                continue;
            }

            if (!names.TryGetValue(name.IdentifierName, out var builder))
            {
                names[name.IdentifierName] = builder = new Builder(name.WrittenName, name.Location, local);
            }

            builder.Uses.Add(new DeferredUseFact(role.Kind, name.Location) { ArgumentTypes = role.ArgumentTypes });
            builder.Add(role.Candidate);
            if (role.Kind is DeferredUseKind.Read && parameterTypes.TryGetValue(name.Identity, out var parameterType))
            {
                builder.Add(TypeNamed(parameterType));
            }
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

    private static bool IsUndeclared(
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

    private sealed record class Role(DeferredUseKind Kind, VBType? Candidate = null, bool Skip = false)
    {
        public ImmutableArray<string> ArgumentTypes { get; init; } = [];
    }

    // what each name the statements are made of is to them, where it is anything but a read; a read is also given the type of what it is assigned to.
    private static Dictionary<SyntaxNodeId, Role> RolesOf(StatementBlock block, IReadOnlyDictionary<SyntaxNodeId, ExpressionFact> facts)
    {
        VBType? TypeOf(ExpressionNode? expression)
            => expression is not null && facts.TryGetValue(expression.Identity, out var fact) && fact.DeclaredType is { } type
                and not (VBVariantType or VBUnknownType)
                ? type
                : null;

        ImmutableArray<string> TypesOf(IEnumerable<ExpressionNode> arguments)
            => [.. arguments.Select(argument => (TypeOf(argument) ?? VBUnknownType.TypeInfo).Name)];

        var roles = new Dictionary<SyntaxNodeId, Role>();
        foreach (var node in Walk(block))
        {
            switch (node)
            {
                case AssignmentStatementNode { Target: SimpleNameExpressionNode target } assignment:
                    var kind = assignment.Kind is AssignmentKind.Set ? DeferredUseKind.Set : DeferredUseKind.Let;
                    roles[target.Identity] = new Role(kind, TypeOf(assignment.Value));
                    if (assignment.Value is SimpleNameExpressionNode read)
                    {
                        roles[read.Identity] = new Role(DeferredUseKind.Read, TypeOf(target));
                    }

                    break;
                case AssignmentStatementNode { Value: SimpleNameExpressionNode value } assignment:
                    roles[value.Identity] = new Role(DeferredUseKind.Read, TypeOf(assignment.Target));
                    break;
                case ForStatementNode loop:
                    if (loop.ControlExpression is SimpleNameExpressionNode control)
                    {
                        roles[control.Identity] = new Role(DeferredUseKind.Let, TypeOf(loop.StartExpression));
                    }

                    // the Next of a loop names its control variable again, and is no use of its own.
                    if (loop.NextExpression is SimpleNameExpressionNode next)
                    {
                        roles[next.Identity] = new Role(DeferredUseKind.Read, Skip: true);
                    }

                    break;
                case ForEachStatementNode loop:
                    if (loop.ControlExpression is SimpleNameExpressionNode element)
                    {
                        roles[element.Identity] = new Role(DeferredUseKind.Let);
                    }

                    if (loop.NextExpression is SimpleNameExpressionNode nextElement)
                    {
                        roles[nextElement.Identity] = new Role(DeferredUseKind.Read, Skip: true);
                    }

                    break;
                case CallStatementNode { Callee: SimpleNameExpressionNode callee } call:
                    roles[callee.Identity] = new Role(DeferredUseKind.Call) { ArgumentTypes = TypesOf(call.Arguments) };
                    break;
                case IndexExpressionNode { Callee: SimpleNameExpressionNode callee } index when !roles.ContainsKey(callee.Identity):
                    roles[callee.Identity] = new Role(DeferredUseKind.Call) { ArgumentTypes = TypesOf(index.Arguments) };
                    break;
                case MemberAccessExpressionNode { Owner: SimpleNameExpressionNode owner }:
                    roles[owner.Identity] = new Role(DeferredUseKind.MemberAccess);
                    break;
            }
        }

        return roles;
    }

    // every node of the block, statements of nested blocks included, in the order they are written.
    private static IEnumerable<SyntaxNode> Walk(StatementBlock block)
        => block.Children.SelectMany(child => (IEnumerable<SyntaxNode>)[child, .. child.Descendants()]);

    private static VBType? TypeNamed(string name)
        => IntrinsicVBTypes.TryResolve(name, out var type) && type is not (VBVariantType or VBUnknownType) ? type : null;

    private sealed class Builder(string name, SourceLocation location, VBLocalVariableSymbol? local)
    {
        private IVBInferableType _candidates = new VBDeferredModuleType(name, new Uri($"rdcore://deferred/{Uri.EscapeDataString(name)}"));

        public SourceLocation Location { get; } = location;

        public List<DeferredUseFact> Uses { get; } = [];

        public void Add(VBType? candidate)
        {
            if (candidate is not null)
            {
                _candidates = _candidates.WithCandidateType(candidate);
            }
        }

        public DeferredSymbolFact ToFact()
            => new(name, Location, [.. Uses], [.. _candidates.CandidateTypes.Select(type => type.Name).Distinct().Order(StringComparer.Ordinal)])
        {
            Variable = local?.Uri,
            Resolved = _candidates.Resolve()?.Name,
        };
    }
}
