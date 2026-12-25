using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Platform;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.StdLib;
using RDCore.Runtime.LanguageCore.Static.Abstract;
using System.Collections.Immutable;
using RDCore.SDK.Semantics;

namespace RDCore.Runtime.LanguageCore.Static;

// MS-VBAL §5.6.12, §6.1.2.8.1.4
// a fact for tooling, never a declaration: nothing true or not of a class it may hold is a compile error.
// IsComplete: every class of the session's projects that the object may be of is listed. It is said only where it is proven; anything else may be any class.
public sealed record class PossibleClasses(ImmutableArray<SemanticId> Classes, bool IsComplete)
{
    public static PossibleClasses Unknown { get; } = new([], false);

    public bool MayBe(SemanticId classModule) => !IsComplete || Classes.Contains(classModule);

    public static PossibleClasses Combine(IEnumerable<PossibleClasses> answers)
    {
        var classes = ImmutableArray.CreateBuilder<SemanticId>();
        var isComplete = false;
        foreach (var answer in answers)
        {
            classes.AddRange(answer.Classes.Where(candidate => !classes.Contains(candidate)));
            isComplete |= answer.IsComplete;
        }

        return new(classes.ToImmutable(), isComplete);
    }
}

public sealed record class PossibleClassesQuery(StaticEvaluationContext Context, ExpressionNode Expression, ScopeTree ScopeTree, Uri ModuleUri, ModuleNode Module);

// a source says it knows every class only when nothing it does not see can assign the expression: a wrong answer leaves code calling a renamed member by its old name.
// asked on any thread, about several expressions at once: it answers from what it holds, without changing it or waiting on anything.
public interface IPossibleClassesSource
{
    PossibleClasses? ClassesOf(PossibleClassesQuery query);
}

public sealed class AssignedClasses : IPossibleClassesSource
{
    public static AssignedClasses Instance { get; } = new();

    private AssignedClasses()
    {
    }

    public PossibleClasses? ClassesOf(PossibleClassesQuery query)
    {
        // each assigned value is evaluated as deep as it is written.
        if (!LargeStackThread.IsCurrent)
        {
            return LargeStackThread.Run(() => ClassesOf(query));
        }

        if (query.Expression is not SimpleNameExpressionNode name
            || ObjectClassInference.VariableOf(query.Context, name) is not { } variable)
        {
            return null;
        }

        var classes = ImmutableArray.CreateBuilder<SemanticId>();
        var isComplete = IsAssignedInModuleOnly(query.Context.Resolver.ResolveValue(name, ScopeKind.Local, query.Context.Scope.Uri).Symbol)
            && !IsAssignedOtherwise(query, name, variable);
        foreach (var (assignment, scope) in ObjectClassInference.SetAssignmentsOf(query.Context, name, variable, query.ScopeTree, query.ModuleUri, query.Module))
        {
            var assigned = ClassesAssigned(
                query.Context with { Scope = scope, EnclosingWithTargetType = null, Bindings = null }, query.ScopeTree, assignment.Value);
            isComplete &= assigned.IsComplete;
            classes.AddRange(assigned.Classes.Where(candidate => !classes.Contains(candidate)));
        }

        return new(classes.ToImmutable(), isComplete);
    }

    // the classes of the object an assignment assigns: Nothing is known to be of none.
    private static PossibleClasses ClassesAssigned(StaticEvaluationContext context, ScopeTree tree, ExpressionNode value)
    {
        if (value is LiteralExpressionNode { StaticValue: VBNothingValue })
        {
            return new([], true);
        }

        var facts = new ExpressionFactCollector();
        var result = ExpressionStaticSemanticsEvaluator.Evaluate(context with { Facts = facts }, value);
        if (!result.IsSuccess)
        {
            return PossibleClasses.Unknown;
        }

        if (result.Result is VBClassType typed)
        {
            if (IsOfExactlyItsClass(context, value))
            {
                return new([typed.Symbol.SemanticId], true);
            }

            // MS-VBAL §5.3.1.9: what is only declared to be of a class may be of one that implements it.
            var declared = VBProjectSymbol.ResolveClass(context.Resolver, typed.Symbol) ?? typed.Symbol;
            return new([typed.Symbol.SemanticId, .. Implementers.Of(tree, declared.SemanticId)], IsHeldByImplementersOnly(tree, declared));
        }

        // a class of a library the project does not reference is never one the project resolves: what it is, is not said here.
        return facts.TryGet(value.Identity, out var fact) && fact.Creates is { Source: not ObjectClassSource.UnreferencedLibrary } creates
            && VBProjectSymbol.ResolveQualifiedType(context.Resolver, creates.Library, creates.ClassName, context.Scope.Uri).Symbol is VBClassModuleSymbol created
            ? new([created.SemanticId], true)
            : PossibleClasses.Unknown;
    }

    // whether an object declared as the class is of that class or of one that implements it, and of no other: a class of the workspace's projects, and a class
    // of the standard library but for IUnknown. An object of any other library's class is of what its server or its host says when the code runs: a
    // document module and a form are of classes that nothing here declares them to be.
    private static bool IsHeldByImplementersOnly(ScopeTree tree, VBClassModuleSymbol declared)
        => Implementers.ClosuresOf(tree.Global).ContainsKey(declared.Uri.AbsoluteUri)
            || declared.GetProperty(SymbolProperties.Library) == StandardLibrary.LibraryName && !SetCoercionFacts.IsRootInterface(declared);

    // New, Me and the default instance of a class are an object of that class itself.
    private static bool IsOfExactlyItsClass(StaticEvaluationContext context, ExpressionNode value)
        => value is NewExpressionNode or InstanceExpressionNode
            || value is SimpleNameExpressionNode name
                && context.Resolver.ResolveValue(name, ScopeKind.Local, context.Scope.Uri).Symbol is VBPredeclaredInstanceSymbol;

    // a variable that only the code of its own module can assign: a local that is not a parameter, a Private variable of the module.
    private static bool IsAssignedInModuleOnly(Symbol? variable) => variable switch
    {
        VBParameterSymbol => false,
        VBLocalVariableSymbol => true,
        VBModuleFieldVariableMemberSymbol field => field.AccessModifier is AccessModifier.Private or AccessModifier.Implicit,
        VBInstanceFieldVariableMemberSymbol field => field.AccessModifier is AccessModifier.Private or AccessModifier.Implicit,
        _ => false,
    };

    // whether the module assigns the variable other than by a Set statement: as the variable of a For Each loop, or by reference, as a whole argument of a call
    // or of a statement such as RaiseEvent, whose handlers take their arguments by reference.
    private static bool IsAssignedOtherwise(PossibleClassesQuery query, SimpleNameExpressionNode name, SemanticId variable)
    {
        foreach (var node in query.Module.Descendants())
        {
            ImmutableArray<ExpressionNode> written = node switch
            {
                ForEachStatementNode loop => [loop.ControlExpression],
                IndexExpressionNode index => index.Arguments,
                CallStatementNode call => call.Arguments,
                KeywordStatementNode { Token: Tokens.RaiseEvent } raise => [.. raise.Inputs.Skip(1).OfType<ExpressionNode>()],
                KeywordStatementNode keyword => [.. keyword.Inputs.OfType<ExpressionNode>()],
                _ => [],
            };

            foreach (var expression in written)
            {
                var argument = expression is NamedArgumentNode named ? named.Value : expression;
                if (ObjectClassInference.Writes(query.Context, query.ScopeTree, query.ModuleUri, argument, name, variable))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
