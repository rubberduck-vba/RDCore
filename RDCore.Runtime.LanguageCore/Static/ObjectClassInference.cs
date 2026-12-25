using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols.Completion;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.Runtime.LanguageCore.Static.Abstract;
using System.Collections.Immutable;
using RDCore.SDK.Semantics;

namespace RDCore.Runtime.LanguageCore.Static;

// MS-VBAL §5.6.12, §6.1.2.8.1.4
// a fact for tooling, never a declaration: the runtime never reads it.
public static class ObjectClassInference
{
    // the classes the object an expression declared Object or Variant is may be of, from what the project's code Sets it to, by bindings only: a variable - a
    // local, a field, a name nothing declares - is every class its Set statements give it; a function is the classes of its Set statements of its own name
    // when every one of them gives one; a parameter is also the class every call of its procedure passes it, when they all pass the same one; a value is
    // the class New or CreateObject gives it. A hint for tooling: which class the object is, is the run's to say.
    public static ImmutableArray<VBClassType> CandidateClassesOf(
        StaticEvaluationContext context, ExpressionNode receiver, ScopeTree tree, IReadOnlyList<(Uri Uri, ModuleNode Module)> project,
        Func<string, IReadOnlyList<Symbol>>? described)
        => [.. new CandidateClasses(context, tree, project, described).OfValue(receiver, context.Scope) ?? []];

    // the members of the object an expression declared Object or Variant is, from its candidate classes (CandidateClassesOf), each name once (the first
    // class's where several declare it), and marked as inferred: what completion lists after the '.', and what a hover over one of them says.
    public static IReadOnlyList<CompletionCandidate> InferredMembersOf(
        StaticEvaluationContext context, ExpressionNode receiver, ScopeTree tree, IReadOnlyList<(Uri Uri, ModuleNode Module)> project,
        Func<string, IReadOnlyList<Symbol>>? described)
        => [.. CandidateClassesOf(context, receiver, tree, project, described)
            .SelectMany(CompletionCandidates.MembersOf)
            .DistinctBy(candidate => candidate.Label, StringComparer.OrdinalIgnoreCase)
            .Select(candidate => candidate with { IsInferred = true })];

    // a class of an unreferenced library is read from its description: it is never a name the code can use, and the workspace is not composed with it.
    public static VBClassType? ClassOf(ObjectCreationFact candidate, ISymbolResolver resolver, Uri origin, Func<string, IReadOnlyList<Symbol>>? described)
    {
        var classModule = candidate.Source == ObjectClassSource.UnreferencedLibrary
            ? described?.Invoke(candidate.Library).OfType<VBClassModuleSymbol>().FirstOrDefault(symbol =>
                string.Equals(symbol.Name, candidate.ClassName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(symbol.GetProperty(SymbolProperties.Library), candidate.Library, StringComparison.OrdinalIgnoreCase))
            : VBProjectSymbol.ResolveQualifiedType(resolver, candidate.Library, candidate.ClassName, origin).Symbol as VBClassModuleSymbol;

        return classModule is null ? null : VBClassType.FromClassModule(classModule);
    }

    // the variable a name is, when it is one declared Object or Variant.
    internal static SemanticId? VariableOf(StaticEvaluationContext context, SimpleNameExpressionNode name)
    {
        var facts = new ExpressionFactCollector();
        var result = ExpressionStaticSemanticsEvaluator.Evaluate(context with { Facts = facts, Bindings = null }, name);
        return result.IsSuccess && result.Result is VBObjectType or VBVariantType
            && facts.TryGet(name.Identity, out var fact) && fact is { Classification: ExpressionClassification.Variable, Binding: { } variable }
            ? variable
            : null;
    }

    // every Set statement of the module that assigns the variable, and the scope it is written in.
    internal static IEnumerable<(AssignmentStatementNode Assignment, LexicalScope Scope)> SetAssignmentsOf(
        StaticEvaluationContext context, SimpleNameExpressionNode name, SemanticId variable, ScopeTree tree, Uri moduleUri, ModuleNode module)
    {
        foreach (var assignment in module.Descendants().OfType<AssignmentStatementNode>())
        {
            if (assignment.Kind == AssignmentKind.Set && Writes(context, tree, moduleUri, assignment.Target, name, variable))
            {
                yield return (assignment, ScopeOf(tree, moduleUri, assignment.Target));
            }
        }
    }

    // MS-VBAL §5.6.10, §5.6.12: whether an expression written in the module is the variable, by its name alone or through the name of its module.
    internal static bool Writes(
        StaticEvaluationContext context, ScopeTree tree, Uri moduleUri, ExpressionNode written, SimpleNameExpressionNode name, SemanticId variable)
    {
        // the name is compared first: what an expression binds to is asked only of one that may be the variable.
        var named = written as SimpleNameExpressionNode ?? (written as MemberAccessExpressionNode)?.Member;
        if (named is null || !string.Equals(named.IdentifierName, name.IdentifierName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (written is SimpleNameExpressionNode simple)
        {
            return Binds(context, tree, moduleUri, simple, variable);
        }

        var facts = new ExpressionFactCollector();
        ExpressionStaticSemanticsEvaluator.Evaluate(
            context with { Scope = ScopeOf(tree, moduleUri, written), EnclosingWithTargetType = null, Facts = facts, Bindings = null }, written);
        return facts.TryGet(written.Identity, out var fact) && fact.Binding == variable;
    }

    // whether a name written in the module is the variable: a name is resolved in the scope it is written in, and a local of another procedure of the same name
    // is another variable.
    internal static bool Binds(StaticEvaluationContext context, ScopeTree tree, Uri moduleUri, SimpleNameExpressionNode name, SemanticId variable)
        => context.Resolver.ResolveValue(name, ScopeKind.Local, ScopeOf(tree, moduleUri, name).Uri).Symbol?.SemanticId == variable;

    private static LexicalScope ScopeOf(ScopeTree tree, Uri moduleUri, ExpressionNode name)
        => tree.ScopeFor(CompletionCandidates.OriginAt(tree, moduleUri, name.SourceLocation.Range.Start, name.SourceLocation.Uri));

    private sealed class CandidateClasses(
        StaticEvaluationContext context, ScopeTree tree, IReadOnlyList<(Uri Uri, ModuleNode Module)> project, Func<string, IReadOnlyList<Symbol>>? described)
    {
        // the symbols being asked: a variable Set to what a function returns that is Set to the variable is not asked again inside itself.
        private readonly HashSet<SemanticId> _asking = [];

        // the classes of a value: none, for Nothing; null when what it is, is not known.
        public IReadOnlyList<VBClassType>? OfValue(ExpressionNode value, LexicalScope scope)
        {
            if (value is LiteralExpressionNode { StaticValue: VBNothingValue })
            {
                return [];
            }

            // a name nothing declares is not one the static semantics give a type: it is every Set of the name in the procedure.
            if (value is SimpleNameExpressionNode undeclared && context.Resolver.ResolveValue(undeclared, ScopeKind.Local, scope.Uri).Symbol is null)
            {
                return OfUndeclared(undeclared, scope);
            }

            var facts = new ExpressionFactCollector();
            var result = ExpressionStaticSemanticsEvaluator.Evaluate(
                context with { Scope = scope, EnclosingWithTargetType = null, Facts = facts, Bindings = null }, value);
            if (!result.IsSuccess)
            {
                return null;
            }

            if (result.Result is VBClassType typed)
            {
                return [typed];
            }

            facts.TryGet(value.Identity, out var fact);
            if (fact?.Creates is { } creates)
            {
                return ClassOf(creates, context.Resolver, scope.Uri, described) is { } created ? [created] : null;
            }

            if (result.Result is not (VBObjectType or VBVariantType) || SymbolOf(value, scope, facts) is not { } symbol || !_asking.Add(symbol.SemanticId))
            {
                return null;
            }

            try
            {
                return symbol switch
                {
                    VBParameterSymbol parameter => OfParameter(parameter),
                    // a field is a returning member of the model, and a variable all the same.
                    VBModuleFieldVariableMemberSymbol or VBInstanceFieldVariableMemberSymbol or VBLocalVariableSymbol
                        => Distinct(SetsOf(symbol.SemanticId, symbol.Name)),
                    VBReturningMemberSymbol function => OfFunction(function),
                    _ when fact is { Classification: ExpressionClassification.Variable } => Distinct(SetsOf(symbol.SemanticId, symbol.Name)),
                    _ => null,
                };
            }
            finally
            {
                _asking.Remove(symbol.SemanticId);
            }
        }

        // a name, or a call of a function by its name, is what the name binds to; a member, or a call of one, is the member its expression binds to.
        private Symbol? SymbolOf(ExpressionNode value, LexicalScope scope, ExpressionFactCollector facts) => value switch
        {
            SimpleNameExpressionNode name => context.Resolver.ResolveValue(name, ScopeKind.Local, scope.Uri).Symbol,
            IndexExpressionNode { Callee: SimpleNameExpressionNode callee }
                => context.Resolver.ResolveValue(callee, ScopeKind.Local, scope.Uri).Symbol as VBReturningMemberSymbol,
            IndexExpressionNode { Callee: MemberAccessExpressionNode callee } => BoundMember(facts, callee) as VBReturningMemberSymbol,
            MemberAccessExpressionNode member => BoundMember(facts, member),
            _ => null,
        };

        private Symbol? BoundMember(ExpressionFactCollector facts, ExpressionNode expression)
            => facts.TryGet(expression.Identity, out var fact) && fact.Binding is { } binding ? DeclaredMember(binding) : null;

        // a member of a module of the project, as the module declares it: a procedure, which has a scope of its own, or a variable.
        private Symbol? DeclaredMember(SemanticId member)
            => tree.TryGetScope(member.Uri, out var own) && own.Parent?.Declarations.FirstOrDefault(declared => declared.SemanticId == member) is { } procedure
                ? procedure
                : project.Select(each => tree.TryGetScope(each.Uri, out var module) ? module : null)
                    .SelectMany(module => module?.Declarations ?? []).FirstOrDefault(declared => declared.SemanticId == member);

        // the classes of every value the project's Set statements assign the variable, each where it is written.
        private IEnumerable<VBClassType> SetsOf(SemanticId variable, string name)
        {
            foreach (var (uri, module) in project)
            {
                foreach (var assignment in module.Descendants().OfType<AssignmentStatementNode>())
                {
                    if (assignment is { Kind: AssignmentKind.Set, Target: SimpleNameExpressionNode target }
                        && string.Equals(target.IdentifierName, name, StringComparison.OrdinalIgnoreCase) && Binds(context, tree, uri, target, variable))
                    {
                        foreach (var assigned in OfValue(assignment.Value, ScopeOf(tree, uri, target)) ?? [])
                        {
                            yield return assigned;
                        }
                    }
                }
            }
        }

        // a name nothing declares is a variable of the procedure it is written in, whose Set statements bind to nothing either.
        private IReadOnlyList<VBClassType>? OfUndeclared(SimpleNameExpressionNode name, LexicalScope scope)
        {
            IEnumerable<VBClassType> Assigned()
            {
                foreach (var (uri, module) in project)
                {
                    foreach (var assignment in module.Descendants().OfType<AssignmentStatementNode>())
                    {
                        if (assignment is { Kind: AssignmentKind.Set, Target: SimpleNameExpressionNode target }
                            && string.Equals(target.IdentifierName, name.IdentifierName, StringComparison.OrdinalIgnoreCase)
                            && ScopeOf(tree, uri, target) is var written && written.Uri.AbsoluteUri == scope.Uri.AbsoluteUri
                            && context.Resolver.ResolveValue(target, ScopeKind.Local, written.Uri).Symbol is null)
                        {
                            foreach (var assigned in OfValue(assignment.Value, written) ?? [])
                            {
                                yield return assigned;
                            }
                        }
                    }
                }
            }

            return Distinct(Assigned());
        }

        // a function is the classes of its Set statements of its own name, when every one of them is of a class or Nothing.
        private IReadOnlyList<VBClassType>? OfFunction(VBReturningMemberSymbol function)
        {
            if (project.FirstOrDefault(each => each.Uri.AbsoluteUri == function.ParentUri.AbsoluteUri) is not ({ } uri, { } module))
            {
                return null;
            }

            var classes = new List<VBClassType>();
            var isSet = false;
            foreach (var assignment in module.Descendants().OfType<AssignmentStatementNode>())
            {
                if (assignment is not { Kind: AssignmentKind.Set, Target: SimpleNameExpressionNode target }
                    || !string.Equals(target.IdentifierName, function.Name, StringComparison.OrdinalIgnoreCase)
                    || !Contains(function.Range, target.SourceLocation.Range.Start))
                {
                    continue;
                }

                if (OfValue(assignment.Value, ScopeOf(tree, uri, target)) is not { } assigned)
                {
                    return null;
                }

                isSet = true;
                classes.AddRange(assigned);
            }

            return isSet ? Distinct(classes) : null;
        }

        // a parameter is the classes its procedure Sets it to, and the class every call of the procedure passes it, when they all pass the same one.
        private IReadOnlyList<VBClassType>? OfParameter(VBParameterSymbol parameter)
            => Distinct(SetsOf(parameter.SemanticId, parameter.Name).Concat(PassedTo(parameter) is { } passed ? [passed] : []));

        private VBClassType? PassedTo(VBParameterSymbol parameter)
        {
            var procedureId = new SemanticId(parameter.ParentUri);
            if (!tree.TryGetScope(parameter.ParentUri, out _) || DeclaredMember(procedureId) is not VBTypeMemberSymbol procedure)
            {
                return null;
            }

            var position = MemberParameters.WithoutMe(MemberParameters.Of(procedure))
                .Select(each => each.SemanticId).ToList().IndexOf(parameter.SemanticId);
            VBClassType? passed = null;
            foreach (var (uri, module) in project)
            {
                foreach (var node in module.Descendants())
                {
                    (ExpressionNode? callee, ImmutableArray<ExpressionNode> arguments) = node switch
                    {
                        CallStatementNode call => (call.Callee, call.Arguments),
                        IndexExpressionNode index => (index.Callee, index.Arguments),
                        _ => ((ExpressionNode?)null, ImmutableArray<ExpressionNode>.Empty),
                    };
                    if (callee is null || !Calls(uri, callee, procedure))
                    {
                        continue;
                    }

                    // a call that passes the parameter nothing, or what is not one class, leaves what it is unknown.
                    if (ObjectCreationFacts.ArgumentFor(arguments, position, parameter.Name) is not { } argument
                        || OfValue(argument, ScopeOf(tree, uri, callee)) is not [var single]
                        || passed is not null && passed.Symbol.SemanticId != single.Symbol.SemanticId)
                    {
                        return null;
                    }

                    passed = single;
                }
            }

            return passed;
        }

        // whether an expression written in a module names the procedure it is the callee of.
        private bool Calls(Uri uri, ExpressionNode callee, Symbol procedure)
        {
            if ((callee as SimpleNameExpressionNode ?? (callee as MemberAccessExpressionNode)?.Member) is not { } name
                || !string.Equals(name.IdentifierName, procedure.Name, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var scope = ScopeOf(tree, uri, callee);
            if (callee is SimpleNameExpressionNode simple)
            {
                return context.Resolver.ResolveValue(simple, ScopeKind.Local, scope.Uri).Symbol?.SemanticId == procedure.SemanticId;
            }

            var facts = new ExpressionFactCollector();
            ExpressionStaticSemanticsEvaluator.Evaluate(
                context with { Scope = scope, EnclosingWithTargetType = null, Facts = facts, Bindings = null }, callee);
            return facts.TryGet(callee.Identity, out var fact) && fact.Binding == procedure.SemanticId;
        }

        private static bool Contains(SourceRange range, SourcePosition position)
            => (position.Line, position.Character).CompareTo((range.Start.Line, range.Start.Character)) >= 0
            && (position.Line, position.Character).CompareTo((range.End.Line, range.End.Character)) <= 0;

        // `Scripting.Dictionary` and `scripting.dictionary` are one class; none known is not known.
        private static IReadOnlyList<VBClassType>? Distinct(IEnumerable<VBClassType> classes)
            => classes.DistinctBy(each => each.Symbol.SemanticId).ToList() is { Count: > 0 } distinct ? distinct : null;
    }
}
