using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Platform;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Semantics;
using System.Collections.Immutable;
using RDCore.Runtime.Execution.Frames;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Runtime.Semantics.Precompiler;

/// <summary>
/// What evaluating the conditional compilation of a module found out.
/// </summary>
/// <param name="DeadBranches">
/// The location of every branch that is not live, in no particular order: its file and its range.
/// </param>
/// <param name="Errors">The compile errors of the directives: a <c>#Const</c> declared twice, a condition that is not a number or a <c>Boolean</c>.</param>
public readonly record struct PrecompilerEvaluation(ImmutableArray<SourceLocation> DeadBranches, ImmutableArray<VBCompileErrorInfo> Errors);

/// <summary>
/// Evaluates every <c>#If</c>/<c>#ElseIf</c>/<c>#Else</c> block a module's
/// <c>ModuleParseResult.PrecompilerTrivia</c> carries, yielding the source ranges of every branch that
/// is <em>not</em> live (<strong>MS-VBAL §3.4.2</strong>). A body statement whose own
/// <see cref="StatementNode.SourceLocation"/> falls inside one of these ranges did not actually compile
/// — <c>InstructionListLowering</c> skips it, the same way the real MS-VBA preprocessor "logically
/// removes" an excluded block before the rest of the language ever sees it.
/// </summary>
/// <remarks>
/// <strong>Why ranges, not nodes.</strong> The parser blanks only the <c>#</c>-prefixed directive lines
/// before its main pass (<c>ModuleParser</c>) — both branches' statements survive into the ordinary body
/// AST as plain siblings, with no link back to which <c>#If</c>/branch they came from.
/// <c>ModuleParseResult.PrecompilerTrivia</c> is a completely separate array, built by a second,
/// independent parse of the same source text. The only thing the two passes still agree on is source
/// position, so that is what correlates a branch to the statements inside it.
/// <para>
/// A <c>#If</c>/<c>#ElseIf</c> condition is evaluated through the same <see cref="RuntimeExpressionEvaluator"/>
/// every other expression is — a conditional-compilation constant is an ordinary
/// <see cref="PrecompilerNameExpressionNode"/> that evaluator resolves against the module's own <c>#Const</c> directives and then the project's, and
/// every comparison/logical/arithmetic operator a condition can use already has real runtime semantics
/// there. A condition that cannot be evaluated is a compile error (<see cref="PrecompilerEvaluation.Errors"/>), and this reports no dead range for that whole
/// <c>#If</c>/<c>#ElseIf</c>/<c>#Else</c> chain: an earlier unresolved header could have been the one that mattered, so nothing after it can be trusted either.
/// </para>
/// <para>
/// <strong>MS-VBAL §3.4.1</strong>: every <c>#Const</c> of the module is processed - those in an excluded block too - and binds a constant that every
/// <c>cc-expression</c> of the module can name, wherever in the module it is written, and that shadows a project-level constant of the same name.
/// </para>
/// </remarks>
public static class PrecompilerLiveBranchEvaluator
{
    /// <summary>
    /// Evaluates every <c>#If</c> block found (directly, or nested inside a live branch) in
    /// <paramref name="precompilerTrivia"/>.
    /// </summary>
    /// <param name="session">The runtime session <paramref name="evaluator"/> resolves conditional-compilation constants against.</param>
    /// <param name="evaluator">Evaluates a condition's expression tree.</param>
    /// <param name="context">The scope a condition's constants resolve from.</param>
    /// <param name="precompilerTrivia">A module's <c>ModuleParseResult.PrecompilerTrivia</c>.</param>
    /// <returns>The location of every branch that is not live, in no particular order.</returns>
    public static ImmutableArray<SourceLocation> GetDeadRanges(
        IRuntimeSession session, RuntimeExpressionEvaluator evaluator, RuntimeEvaluationContext context, ImmutableArray<SyntaxNode> precompilerTrivia)
        => Evaluate(session, evaluator, context, precompilerTrivia).DeadBranches;

    /// <summary>
    /// Evaluates the conditional compilation of a module: its <c>#Const</c> directives, then its <c>#If</c> blocks.
    /// </summary>
    /// <param name="session">The runtime session <paramref name="evaluator"/> resolves the project's conditional-compilation constants against.</param>
    /// <param name="evaluator">Evaluates a condition's expression tree.</param>
    /// <param name="context">The scope a condition's constants resolve from.</param>
    /// <param name="precompilerTrivia">A module's <c>ModuleParseResult.PrecompilerTrivia</c>.</param>
    /// <param name="directives">The <c>Option</c> directives of the module, for a caller that has them and may run before the module is defined.
    /// <see langword="null"/> takes those of the module the session has at <paramref name="context"/>'s scope, or none.</param>
    /// <remarks>
    /// Strings compare under the module's <c>Option Compare</c> (<strong>MS-VBAL §5.2.1.1</strong>), whatever runs while the condition is evaluated.
    /// <para>
    /// A condition is evaluated a call for each level of its expression: the module's conditions are evaluated on a large-stack thread, one for the module
    /// (<see cref="LargeStackThread"/>).
    /// </para>
    /// </remarks>
    public static PrecompilerEvaluation Evaluate(IRuntimeSession session, RuntimeExpressionEvaluator evaluator, RuntimeEvaluationContext context, ImmutableArray<SyntaxNode> precompilerTrivia,
        ModuleDirectives? directives = null)
        => EvaluateUnder(session, evaluator, context, precompilerTrivia, platform: null, directives).Evaluation;

    /// <summary>
    /// Evaluates the conditional compilation of a module of a project the session's project references, before the module is defined in the session: with the
    /// module's own <c>#Const</c> directives, then the constants of that project (<see cref="ProjectConditionalConstants"/>), and never the session's.
    /// </summary>
    /// <param name="session">The runtime session, composed with the constants of the referenced project.</param>
    /// <param name="evaluator">Evaluates a condition's expression tree.</param>
    /// <param name="context">The scope a condition is evaluated in.</param>
    /// <param name="precompilerTrivia">A module's <c>ModuleParseResult.PrecompilerTrivia</c>.</param>
    /// <param name="project">The name of the referenced project.</param>
    /// <param name="directives">The <c>Option</c> directives of the module, as the other overload takes them.</param>
    public static PrecompilerEvaluation Evaluate(IRuntimeSession session, RuntimeExpressionEvaluator evaluator, RuntimeEvaluationContext context, ImmutableArray<SyntaxNode> precompilerTrivia, string project,
        ModuleDirectives? directives = null)
        => EvaluateUnder(session, evaluator, context, precompilerTrivia,
            name => ProjectConditionalConstants.ValueOf(session, project, name) ?? new VBIntegerValue(0), directives).Evaluation;

    /// <summary>
    /// The platforms each position of a module is compiled on (<see cref="CompiledPlatforms"/>): the module's <c>#If</c> blocks evaluated once for each
    /// platform of <see cref="CompiledPlatformProfiles.Each"/>, with that platform's predefined constants and every other constant as the session has it.
    /// </summary>
    /// <param name="session">The runtime session <paramref name="evaluator"/> resolves the project's conditional-compilation constants against.</param>
    /// <param name="evaluator">Evaluates a condition's expression tree.</param>
    /// <param name="context">The scope a condition's constants resolve from.</param>
    /// <param name="precompilerTrivia">A module's <c>ModuleParseResult.PrecompilerTrivia</c>.</param>
    /// <remarks>
    /// A predefined constant the project defines (<see cref="ProjectConditionalConstants"/>), or the module, has that value on every platform. A position in
    /// a chain whose conditions cannot all be evaluated on some platform has no platforms to state.
    /// </remarks>
    public static ModulePlatforms CompiledPlatformsOf(
        IRuntimeSession session, RuntimeExpressionEvaluator evaluator, RuntimeEvaluationContext context, ImmutableArray<SyntaxNode> precompilerTrivia)
    {
        if (precompilerTrivia.IsDefaultOrEmpty || !precompilerTrivia.Any(node => node.Descendants().Prepend(node).Any(each => each is PrecompilerIfBlockStatementNode)))
        {
            return ModulePlatforms.Everywhere;
        }

        var projects = ProjectConditionalConstants.Of(session, context.Scope);
        var environment = session.Environment;
        var each = ImmutableArray.CreateBuilder<(CompiledPlatforms, ImmutableArray<SourceLocation>, ImmutableArray<SourceLocation>)>();
        foreach (var (platform, operatingSystem, is64Bit) in CompiledPlatformProfiles.Each)
        {
            var predefined = PredefinedConditionalConstants.Of(environment with { OperatingSystem = operatingSystem, Is64Bit = is64Bit })
                .Where(constant => !projects.Contains(constant.Name))
                .ToDictionary(constant => constant.Name, constant => (VBTypedValue)new VBIntegerValue(constant.Value), StringComparer.OrdinalIgnoreCase);
            var (evaluation, undecided) = EvaluateUnder(session, evaluator, context, precompilerTrivia, name => predefined.GetValueOrDefault(name));
            each.Add((platform, evaluation.DeadBranches, undecided));
        }

        return new ModulePlatforms(each.ToImmutable());
    }

    /// <summary>
    /// The names of the conditional-compilation constants that a module's directives read and nothing defines: no <c>#Const</c> of the module, and no
    /// constant the session binds, of the project, of the command line or predefined. Each is <c>0</c> where it is read.
    /// </summary>
    /// <param name="session">The runtime session the project's constants are bound in.</param>
    /// <param name="module">The address of the module, whose project's constants are the ones that bind.</param>
    /// <param name="precompilerTrivia">A module's <c>ModuleParseResult.PrecompilerTrivia</c>.</param>
    /// <returns>Each name once, as the first directive that reads it writes it, in the order the directives are written.</returns>
    /// <remarks>
    /// <strong>MS-VBAL §3.4.1</strong>: every <c>#Const</c> of the module is processed, those of an excluded block too, so every directive is read, in a
    /// live branch or not.
    /// </remarks>
    public static ImmutableArray<string> UndefinedConstantsOf(IRuntimeSession session, Uri module, ImmutableArray<SyntaxNode> precompilerTrivia)
    {
        if (precompilerTrivia.IsDefaultOrEmpty)
        {
            return [];
        }

        var declared = ConditionalConstantReads.DeclaredBy(precompilerTrivia);
        bool IsBound(string name) => ProjectConditionalConstants.ValueOf(session, module, name) is not null;

        return
        [
            .. ConditionalConstantReads.Of(precompilerTrivia).Select(read => read.Name.Name)
                .Where(name => !declared.Contains(name) && !IsBound(name))
                .Distinct(StringComparer.OrdinalIgnoreCase),
        ];
    }

    private static (PrecompilerEvaluation Evaluation, ImmutableArray<SourceLocation> Undecided) EvaluateUnder(
        IRuntimeSession session, RuntimeExpressionEvaluator evaluator, RuntimeEvaluationContext context, ImmutableArray<SyntaxNode> precompilerTrivia,
        Func<string, VBTypedValue?>? platform, ModuleDirectives? directives = null)
    {
        if (!LargeStackThread.IsCurrent)
        {
            return LargeStackThread.Run(() => EvaluateUnder(session, evaluator, context, precompilerTrivia, platform, directives));
        }

        var state = new Evaluation(session, evaluator, context, platform);
        if (precompilerTrivia.IsDefaultOrEmpty)
        {
            return (new([], []), []);
        }

        // MS-VBAL §5.2.1.1: the module's Option Compare, not the one of a procedure on the stack. The scope is per thread, so it is opened here.
        directives ??= session.Symbols.TryGetModule(context.Scope, out var module) ? module.Directives : ModuleDirectives.None;
        using var declaring = RuntimeCallStack.Under(session.CallStack, directives.Value);

        foreach (var node in precompilerTrivia)
        {
            state.Declare(node);
        }

        foreach (var node in precompilerTrivia)
        {
            Visit(node, state);
        }

        return (new(state.DeadBranches.ToImmutable(), state.Errors.ToImmutable()), state.Undecided.ToImmutable());
    }

    private static void Visit(SyntaxNode node, Evaluation state)
    {
        switch (node)
        {
            case PrecompilerIfBlockStatementNode ifBlock:
                EvaluateIfBlock(ifBlock, state);
                break;
            case PrecompilerTriviaNode trivia:
                // a live branch's own body may itself contain a nested #Const/#If.
                foreach (var child in trivia.Children)
                {
                    Visit(child, state);
                }
                break;
        }
    }

    private static void EvaluateIfBlock(PrecompilerIfBlockStatementNode ifBlock, Evaluation state)
    {
        var branches = CollectBranches(ifBlock);
        if (branches.Count == 0)
        {
            return;
        }

        var liveIndex = -1;
        for (var i = 0; i < branches.Count; i++)
        {
            var condition = branches[i].Condition;
            if (condition is null)
            {
                // #Else - reached only once every prior branch is determined false; always live then.
                liveIndex = i;
                break;
            }
            if (!state.TryEvaluateCondition(condition, out var isTrue))
            {
                state.Undecided.AddRange(branches.Where(branch => branch.Body is not null).Select(branch => branch.Body!.SourceLocation));
                return;
            }
            if (isTrue)
            {
                liveIndex = i;
                break;
            }
        }

        for (var i = 0; i < branches.Count; i++)
        {
            if (i == liveIndex)
            {
                continue;
            }
            if (branches[i].Body is { } deadBody)
            {
                state.DeadBranches.Add(deadBody.SourceLocation);
            }
        }

        if (liveIndex >= 0 && branches[liveIndex].Body is { } liveBody)
        {
            foreach (var child in liveBody.Children)
            {
                Visit(child, state);
            }
        }
    }

    // One entry per #If/#ElseIf/#Else branch, in source order; Condition is null for #Else.
    private static List<(ExpressionNode? Condition, PrecompilerTriviaNode? Body)> CollectBranches(PrecompilerIfBlockStatementNode ifBlock)
    {
        var branches = new List<(ExpressionNode?, PrecompilerTriviaNode?)>();

        if (ifBlock.Children is [PrecompilerInlineIfStatementNode header, PrecompilerTriviaNode body, ..])
        {
            branches.Add((GetCondition(header.Children), body));
        }

        foreach (var elseIf in ifBlock.Children.OfType<PrecompilerElseIfBlockStatementNode>())
        {
            branches.Add((GetCondition(elseIf.Children), elseIf.Children.OfType<PrecompilerTriviaNode>().FirstOrDefault()));
        }

        if (ifBlock.Children.OfType<PrecompilerElseBlockStatementNode>().FirstOrDefault() is { } elseBlock)
        {
            branches.Add((null, elseBlock.Children.OfType<PrecompilerTriviaNode>().FirstOrDefault()));
        }

        return branches;
    }

    // The condition is whatever the ccExpression rule produced, directly at position 0.
    private static ExpressionNode? GetCondition(ImmutableArray<SyntaxNode> children)
        => children is [ExpressionNode condition, ..] ? condition : null;

    private sealed class Evaluation
    {
        private readonly IRuntimeSession _session;
        private readonly RuntimeExpressionEvaluator _evaluator;
        private readonly RuntimeEvaluationContext _context;

        // every #Const of the module, wherever it is written: a constant binds in the whole module (§3.4.1), so one is evaluated when something names it.
        private readonly Dictionary<string, ExpressionNode> _declared = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, VBTypedValue> _values = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _evaluating = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _analyzing = new(StringComparer.OrdinalIgnoreCase);

        // the constants the module is evaluated with that are not the session's, of a platform or of a referenced project: after the module's own, before the session's.
        private readonly Func<string, VBTypedValue?>? _platform;

        public Evaluation(IRuntimeSession session, RuntimeExpressionEvaluator evaluator, RuntimeEvaluationContext context, Func<string, VBTypedValue?>? platform)
        {
            _session = session;
            _evaluator = evaluator;
            _platform = platform;
            _context = context with { ConditionalConstant = ConstantOf };
        }

        public ImmutableArray<SourceLocation>.Builder DeadBranches { get; } = ImmutableArray.CreateBuilder<SourceLocation>();

        // the chains whose conditions could not all be evaluated: which of their branches is live is not known.
        public ImmutableArray<SourceLocation>.Builder Undecided { get; } = ImmutableArray.CreateBuilder<SourceLocation>();

        public ImmutableArray<VBCompileErrorInfo>.Builder Errors { get; } = ImmutableArray.CreateBuilder<VBCompileErrorInfo>();

        // §3.4.1: "All <cc-const> directives are processed including those contained in excluded blocks", and the name of each is different.
        public void Declare(SyntaxNode node)
        {
            if (node is PrecompilerConstantDeclarationNode { Children: [PrecompilerNameExpressionNode name, ExpressionNode value, ..] } declaration)
            {
                if (!_declared.TryAdd(name.Name, value))
                {
                    Errors.Add(VBCompileErrorInfo.For(VBCompileErrorId.DuplicateDeclaration, declaration.SourceLocation, $"'{name.Name}' is declared more than once in this module."));
                }

                return;
            }

            // a #Const is a directive of a block; blocks hold blocks.
            if (node is PrecompilerIfBlockStatementNode or PrecompilerTriviaNode or PrecompilerElseIfBlockStatementNode or PrecompilerElseBlockStatementNode)
            {
                foreach (var child in node.Children)
                {
                    Declare(child);
                }
            }
        }

        // the platform's value, or null, when the module declares no such constant: the name is then the project's to bind (or is nothing, which is 0).
        private VBTypedValue? ConstantOf(string name)
        {
            if (_values.TryGetValue(name, out var known))
            {
                return known;
            }

            // a constant that names itself, directly or through others, has nothing to be but what the name means without it.
            if (!_declared.TryGetValue(name, out var expression) || !_evaluating.Add(name))
            {
                return _platform?.Invoke(name);
            }

            try
            {
                return _values[name] = TryEvaluate(expression, out var value) ? value : new VBIntegerValue(0);
            }
            finally
            {
                _evaluating.Remove(name);
            }
        }

        public bool TryEvaluateCondition(ExpressionNode condition, out bool isTrue)
        {
            isTrue = false;
            if (!IsAnalyzed(condition) || !TryEvaluate(condition, out var value))
            {
                return false;
            }

            if (TryCoerceBoolean(value, out isTrue))
            {
                return true;
            }

            // a condition that is Null has an error of its own, as in MS-VBA.
            Errors.Add(VBCompileErrorInfo.For(value is VBNullValue ? VBCompileErrorId.InvalidUseOfNull : VBCompileErrorId.TypeMismatch, condition.SourceLocation,
                "A conditional-compilation condition is a number or a Boolean."));
            return false;
        }

        // whether an expression has a value to evaluate: not if it, or a #Const it names, holds an expression kept as text (VBC00060, RD-VBAL 2.6.1), which
        // is not analyzed. Its value is not known, so neither is any branch it decides, and it is no error of the program's but the one the parser reported.
        private bool IsAnalyzed(ExpressionNode expression)
        {
            foreach (var node in expression.Descendants().Prepend(expression))
            {
                if (node is UnbuiltExpressionTriviaNode)
                {
                    return false;
                }

                if (node is PrecompilerNameExpressionNode name && _declared.TryGetValue(name.Name, out var value) && _analyzing.Add(name.Name))
                {
                    try
                    {
                        if (!IsAnalyzed(value))
                        {
                            return false;
                        }
                    }
                    finally
                    {
                        _analyzing.Remove(name.Name);
                    }
                }
            }

            return true;
        }

        // The value of a cc-expression; or why it has none, as a compile error. An expression the interpreter cannot answer is not an error of the
        // program's, and is not reported as one.
        private bool TryEvaluate(ExpressionNode expression, out VBTypedValue value)
        {
            value = new VBIntegerValue(0);
            var result = _evaluator.Evaluate(_session, expression, _context);
            if (!result.IsSuccess)
            {
                if (result.ErrorInfo is { } error)
                {
                    Errors.Add(VBCompileErrorInfo.For(VBCompileErrorId.TypeMismatch, expression.SourceLocation, error.Description));
                }

                return false;
            }

            if (result.Result is VBObjectValue)
            {
                // Nothing is an object, and a conditional-compilation expression has none to be.
                Errors.Add(VBCompileErrorInfo.For(VBCompileErrorId.InvalidUseOfObject, expression.SourceLocation,
                    "A conditional-compilation expression is not an object."));
                return false;
            }

            value = result.Result!;
            return true;
        }
    }

    private static bool TryCoerceBoolean(VBTypedValue value, out bool result)
    {
        if (value is VBBooleanValue boolean)
        {
            result = boolean.Value.StoredValue != 0;
            return true;
        }

        if (TryGetDouble(value, out var number))
        {
            result = number != 0;
            return true;
        }

        result = false;
        return false;
    }

    private static bool TryGetDouble(VBTypedValue value, out double result)
    {
        switch (value)
        {
            case VBBooleanValue boolean: result = boolean.Value.StoredValue != 0 ? -1 : 0; return true;
            case VBIntegerValue integer: result = integer.Value; return true;
            case VBLongValue longValue: result = longValue.Value; return true;
            case VBLongLongValue longLong: result = longLong.Value; return true;
            case VBSingleValue single: result = single.Value; return true;
            case VBDoubleValue @double: result = @double.Value; return true;
            default: result = 0; return false;
        }
    }
}
