using RDCore.Runtime.Execution.Frames;
using RDCore.Runtime.Execution.Memory;
using RDCore.Runtime.Semantics.Literals;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.Runtime.LanguageCore.Binding;
using RDCore.SDK.Semantics.Flags;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.Runtime.LanguageCore.Static.Abstract;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Runtime.Semantics;

// The evaluation of bound trees: what an expression binds to is decided once, the first time it is evaluated, and the bound tree
// is what is evaluated from then on. A node is evaluated by the run-time semantics of what it is - only what the binding decided is not decided again. What
// resolves only when it is evaluated (BoundLate), and the run-time counterpart of a compile error (BoundError), are evaluated late-bound (EvaluateLate).
public sealed partial class RuntimeExpressionEvaluator
{
    // a bound tree, and the scopes it was bound in: what a name is bound to is true of these scopes, and of no other.
    private sealed record class BoundRoot(ScopeTree Scopes, BoundNode Node);

    // keyed by the very expression - a node is a record, whose equality would compare trees - which a module that is loaded again parses anew. The table
    // holds what it binds for as long as the evaluator lives, which is one execution: a pipeline is composed for each run, evaluation and load, and goes
    // with it. That is also why it is not a ConditionalWeakTable, whose lookup costs as much as what binding saves a read.
    private readonly ConcurrentDictionary<ExpressionNode, BoundRoot> _boundRoots = new(ReferenceEqualityComparer.Instance);

    // how many expressions the evaluator keeps the bound tree of.
    internal int BoundExpressions => _boundRoots.Count;

    // the bound tree of an expression, bound now when it is not bound yet, or was bound in scopes that are no longer the session's.
    private BoundNode BoundTreeOf(IRuntimeSession session, ExpressionNode expression, RuntimeEvaluationContext context)
    {
        var scopes = session.Symbols.Scopes;
        if (_boundRoots.TryGetValue(expression, out var root) && ReferenceEquals(root.Scopes, scopes))
        {
            return root.Node;
        }

        var node = Bind(session, scopes, expression, context);
        _boundRoots[expression] = new BoundRoot(scopes, node);
        return node;
    }

    // the binding is the static evaluation of the expression, in the scope the evaluation resolves its names from. An expression written where the session
    // defines no scope - a procedure it does not know, whose names its resolver finds all the same - is bound in an empty scope of that procedure, as the
    // static pass types an owner it has no scope for. Its variables are bound to the slots of the procedure it is written in, when that is the procedure the
    // current activation is of (a Uri's equality ignores its fragment, which is what tells two procedures of a module apart).
    private BoundNode Bind(IRuntimeSession session, ScopeTree scopes, ExpressionNode expression, RuntimeEvaluationContext context)
    {
        if (!scopes.TryGetScope(context.Scope, out var scope))
        {
            scope = new LexicalScope(context.Scope, LexicalScopeKind.Procedure, null, []);
        }

        var frame = session.CallStack.Current is CallStackFrame { Procedure: { } procedure } && procedure.Uri.AbsoluteUri == context.Scope.AbsoluteUri
            ? FrameLayout.For(procedure)
            : null;

        return ExpressionBinder.Bind(StaticContextOf(session, scope, context), expression, frame).NodeOf(expression)
            ?? new BoundLate(expression);
    }

    /// <summary>
    /// The bound tree of an expression written in the body of <paramref name="procedure"/>, its variables bound to the slots of the procedure's layout: what
    /// compiled code is emitted from, whatever activation is current. In a <c>With</c> block, <paramref name="withTargets"/> are the expressions of the
    /// blocks it is written in, outermost first: a member written with no object before the dot is a member of the innermost block's, which is typed in the
    /// blocks around it, as the static pass types it (<c>ReferenceQuery.MayBePassedByRef</c>).
    /// </summary>
    internal BoundNode BindInProcedure(IRuntimeSession session, ExpressionNode expression, Symbol procedure, ImmutableArray<ExpressionNode> withTargets)
    {
        var context = new RuntimeEvaluationContext(procedure.Uri);
        if (!session.Symbols.Scopes.TryGetScope(context.Scope, out var scope))
        {
            scope = new LexicalScope(context.Scope, LexicalScopeKind.Procedure, null, []);
        }

        var inBlocks = InBlocks(StaticContextIn(session, scope), withTargets.AsSpan(), null);
        return ExpressionBinder.Bind(inBlocks, expression, FrameLayout.For(procedure)).NodeOf(expression) ?? new BoundLate(expression);
    }

    // a member written with no object before the dot is a member of the target of the enclosing With block, typed as the static pass types it: by the
    // declared type of the block's expression, which is typed in the blocks around it (InBlocks), or for a block of a record, by the record's
    // (RecordBlockTypeOf).
    private static StaticEvaluationContext StaticContextOf(IRuntimeSession session, LexicalScope scope, RuntimeEvaluationContext context)
    {
        var staticContext = StaticContextIn(session, scope);
        var blocks = context.EnclosingWithExpressions;
        if (blocks.IsDefaultOrEmpty && context.EnclosingWithTargetExpression is { } innermost)
        {
            blocks = [innermost];
        }

        return blocks.IsDefaultOrEmpty ? staticContext : InBlocks(staticContext, blocks.AsSpan(), RecordBlockTypeOf(context));
    }

    private static StaticEvaluationContext StaticContextIn(IRuntimeSession session, LexicalScope scope)
        => new(session.Symbols.Resolver, scope, Environment: new StaticEnvironment(session.Environment.Is64Bit));

    // the context of the innermost of the With blocks, outermost first: each block's expression (.P) is a member of the block around it, so it is typed in
    // that one. The innermost type is given when it is already known, which a block of a record is (RecordBlockTypeOf).
    private static StaticEvaluationContext InBlocks(StaticEvaluationContext context, ReadOnlySpan<ExpressionNode> blocks, VBType? innermostType)
    {
        for (var block = 0; block < blocks.Length; block++)
        {
            var type = block == blocks.Length - 1 && innermostType is not null
                ? innermostType
                : ExpressionStaticSemanticsEvaluator.EvaluateReceiver(context with { Facts = null, Bindings = null }, blocks[block]).Result;
            context = context with { EnclosingWithTargetType = type };
        }

        return context;
    }

    /// <summary>
    /// The declared type of an expression, as the static pass types it in the scope it is written in: what an assignment to it let-coerces to.
    /// </summary>
    /// <returns><see langword="null"/> when the session defines no scope there, or the expression has no declared type.</returns>
    internal VBType? DeclaredTypeOf(IRuntimeSession session, ExpressionNode expression, RuntimeEvaluationContext context)
        => session.Symbols.Scopes.TryGetScope(context.Scope, out var scope) ? DeclaredTypeIn(StaticContextOf(session, scope, context), expression, context) : null;

    // the block's own expression is written in the blocks around it, and StaticContextOf has typed it so; any other expression is typed in the block.
    private static VBType? DeclaredTypeIn(StaticEvaluationContext inBlocks, ExpressionNode expression, RuntimeEvaluationContext context)
        => ReferenceEquals(expression, context.EnclosingWithTargetExpression)
            ? inBlocks.EnclosingWithTargetType
            : ExpressionStaticSemanticsEvaluator.EvaluateReceiver(inBlocks with { Facts = null, Bindings = null }, expression).Result;

    // a variable of the current activation is read through its slot; any other - a Static variable, a field, a variable of an activation the slot is not
    // of - is looked up, as a name that is not bound is.
    private RuntimeSemanticsEvaluationResult ReadBoundVariable(IRuntimeSession session, BoundVariable variable, bool boundsOnly = false)
    {
        var (handle, referenced) = BindingOf(session, variable);
        var read = ReadVariable(session, (ITypedSymbol)variable.Variable, handle, referenced, variable.IsAutoInstantiated, boundsOnly);
        return boundsOnly || referenced is not null ? read : WithReadSubtype(read, variable);
    }

    /// <summary>
    /// The subtype a read of a <c>Variant</c> variable is taken to have, when an evaluation that follows no path is told what reaches each read
    /// (<see cref="ReadSubtypes"/>): what the variable holds is what the last write evaluated left, which need not be what reaches the read.
    /// </summary>
    /// <remarks>
    /// <c>If c Then v = 1 Else v = "a"</c> leaves <c>v</c> holding <c>"a"</c> in written order, and the read after it may find either: its subtype is not
    /// known. A read that one subtype reaches has that subtype, whatever write was evaluated last. The map names, by the read's expression, the reads whose
    /// held value may not be the one reaching them, with <c>Variant</c> for a subtype that is not known; any other read keeps what the variable holds.
    /// </remarks>
    public IReadOnlyDictionary<SyntaxNodeId, VBType>? ReadSubtypes { get; set; }

    private RuntimeSemanticsEvaluationResult WithReadSubtype(RuntimeSemanticsEvaluationResult read, BoundVariable variable)
    {
        if (ReadSubtypes is null || !read.IsSuccess || read.Result is not VBVariantValue held
            || variable.Variable is not ITypedSymbol { ResolvedType: VBVariantType } || !ReadSubtypes.TryGetValue(variable.Name.Identity, out var subtype))
        {
            return read;
        }

        if (subtype is VBVariantType)
        {
            return RuntimeSemanticsEvaluationResult.Success(VBVariantValue.OfUnknownSubtype());
        }

        // an object is held as an object reference, of whatever class: its class is the object's, which the reference does not say.
        return held.TypedValue.TypeInfo == subtype || (held.TypedValue is VBObjectValue && subtype is VBObjectType or VBClassType)
            ? read
            : RuntimeSemanticsEvaluationResult.Success(new VBVariantValue(subtype.CreateIndeterminateValue()).AsIndeterminate());
    }

    /// <summary>
    /// Evaluates what an index expression indexes, or an assignment to one of its elements: a variable declared a fixed-size array is read for its bounds,
    /// which its declaration makes certain, when an evaluation <see cref="AssumesVariables">assumes</see> what variables hold.
    /// </summary>
    /// <param name="session">The session the expression is evaluated in.</param>
    /// <param name="callee">The callee of the index expression.</param>
    /// <param name="context">The scope it is written in.</param>
    internal RuntimeSemanticsEvaluationResult EvaluateIndexed(IRuntimeSession session, ExpressionNode callee, RuntimeEvaluationContext context)
        => AssumesVariables && BoundVariableOf(session, callee, context) is { } variable
            ? ReadBoundVariable(session, variable, boundsOnly: true)
            : Evaluate(session, callee, context);

    /// <summary>
    /// The variable a statement's target names, bound: what a <c>Set</c>, an <c>LSet</c> or an <c>RSet</c> writes to, found once.
    /// </summary>
    /// <param name="session">The session the statement runs in.</param>
    /// <param name="target">The target.</param>
    /// <param name="context">The scope the target is written in.</param>
    /// <returns>The bound variable; <see langword="null"/> for a target that is not a simple name, or names no variable - a function's result, which
    /// is the activation's.</returns>
    internal BoundVariable? BoundVariableOf(IRuntimeSession session, ExpressionNode target, RuntimeEvaluationContext context)
        => target is SimpleNameExpressionNode ? BoundTreeOf(session, target, context) as BoundVariable : null;

    /// <summary>
    /// The binding of a bound variable in the current activation - through its slot, when it has one - and the declared type of the variable a
    /// <c>Variant</c> reference parameter is bound to, if it is one (<strong>MS-VBAL §5.3.1.11</strong>).
    /// </summary>
    /// <param name="session">The session the variable lives in.</param>
    /// <param name="variable">The bound variable.</param>
    internal (IBindingHandle Handle, VBType? ReferencedType) BindingOf(IRuntimeSession session, BoundVariable variable)
    {
        if (variable.Slot is { } slot && session.CallStack.Current is CallStackFrame frame
            && frame.TryReadSlot(slot, variable.Variable, out var handle, out var referenced))
        {
            return (handle, referenced);
        }

        // a variable of the session - of a module, global, or a Static local - is the same cell from wherever it is read, for as long as nothing is
        // allocated, freed or rebound in storage: resolved once for each place it is named, rather than looked up by its symbol each time.
        if (IsSessionVariable(variable.Variable, session.CallStack.Current) && session.Storage is SessionStorage storage)
        {
            if (_sessionCells.TryGetValue(variable, out var known) && ReferenceEquals(known.Storage, storage) && known.Generation == storage.Generation)
            {
                return (known.Cell, null);
            }

            var cell = session.Symbols.Resolver.GetValue(variable.Variable);
            _sessionCells[variable] = new SessionCell(storage, storage.Generation, cell);
            return (cell, null);
        }

        return (session.Symbols.Resolver.GetValue(variable.Variable),
            session.CallStack.Current is { } current && current.TryGetReferencedType(variable.Variable, out var type) ? type : null);
    }

    // a variable whose storage is the session's, which no activation and no object holds: one of a module, a global, a Static local of a procedure that
    // is a call on no object - one of a member of a class is the object's, a cell for each object.
    private static bool IsSessionVariable(Symbol variable, ICallStackFrame? frame)
        => variable.ScopeKind is ScopeKind.Module or ScopeKind.Global || variable is VBLocalVariableSymbol { IsStatic: true } && frame?.Target is null;

    private sealed record class SessionCell(SessionStorage Storage, int Generation, IBindingHandle Cell);

    private readonly ConcurrentDictionary<BoundVariable, SessionCell> _sessionCells = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Let-coerces a value by the plan of its coercion (<see cref="Plans.PlanExecutor.TryConvert"/>), when nothing observes the evaluation and the value and
    /// the destination are ones the plan can be executed for: what an argument passed to a <c>ByVal</c> parameter, and the value assigned to a function's
    /// result, are let-coerced by.
    /// </summary>
    /// <param name="value">The value.</param>
    /// <param name="destination">The declared type it is let-coerced to.</param>
    /// <param name="converted">The let-coerced value.</param>
    /// <returns><see langword="false"/> when the coercion is to be evaluated by its strategy: an analysis observes it, the plan does not take the value, or
    /// the coercion fails - which the strategy raises.</returns>
    internal bool TryConvertUnobserved(VBTypedValue value, VBType destination, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out VBTypedValue? converted)
    {
        converted = null;
        return IsUnobserved && Plans.PlanExecutor.IsPlannedDestination(destination) && Plans.PlanExecutor.TryConvert(value, destination, out converted);
    }

    // a known record let to a target of its own type, when nothing observes the evaluation: the target's record is let the record itself, and takes a copy
    // of it (VBUserDefinedTypeValue.TryLetFrom), which is what the record's let-coercion would make of it first (MS-VBAL §5.5.1.2.8).
    internal bool LetsRecordUncoerced(
        VBTypedValue value, VBType destination, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out VBUserDefinedTypeValue? record)
    {
        record = IsUnobserved && value is VBUserDefinedTypeValue { IsIndeterminate: false } known && Equals(known.TypeInfo, destination) ? known : null;
        return record is not null;
    }

    private bool IsUnobserved => Observation is null && !AssumesVariables;

    /// <summary>
    /// Let-assigns a value to the variable a name is bound to: through its slot, by the plan of its let-coercion
    /// (<see cref="Plans.PlanExecutor.TryConvert"/>), if the target and the value are ones the plan can be executed for.
    /// </summary>
    /// <param name="session">The session the assignment is evaluated in.</param>
    /// <param name="target">The expression assigned to.</param>
    /// <param name="value">The value assigned.</param>
    /// <param name="context">The scope the target is written in.</param>
    /// <returns>
    /// The value as it was let-coerced and stored; or <see langword="null"/> when the assignment is to be evaluated the way it always is - which is also how
    /// a coercion that fails raises its error, and what an analysis observes. A target that is not a variable (a function's result, a property, a member,
    /// an element), a variable of an object type (whose default member is assigned), and a Variant reference parameter bound to a variable of another type
    /// (which is assigned as that type) are not assigned here.
    /// </returns>
    internal RuntimeSemanticsEvaluationResult? TryAssignBound(IRuntimeSession session, ExpressionNode target, VBTypedValue value, RuntimeEvaluationContext context)
    {
        // a target whose type no plan converts to - a Variant, an object, an array, a user-defined type, a fixed-length string - is declined before anything
        // is looked up for it, which the assignment that is evaluated instead would look up again.
        if (Observation is not null || AssumesVariables || target is not SimpleNameExpressionNode
            || BoundTreeOf(session, target, context) is not BoundVariable { Variable: ITypedSymbol { ResolvedType: var declared } typed } variable
            || !Plans.PlanExecutor.IsPlannedDestination(declared)
            || !Plans.PlanExecutor.TryConvert(value, declared, out var coerced))
        {
            return null;
        }

        var (handle, referenced) = BindingOf(session, variable);
        if (referenced is not null || !handle.BindingCapabilities.HasFlag(BindingCapabilities.SetValue))
        {
            return null;
        }

        // a Variant may hold an object it was Set to, which it lets go of now that it holds a number (MS-VBAL §5.3.1.10); no other type a plan
        // converts to can hold one.
        var before = declared is VBVariantType ? Execution.ObjectReferences.HeldIn(session, handle) : Execution.ObjectReferences.Held.None;

        // what the plan converts to is a number, a Boolean, a date or a String, known: no array to store boxed, and nothing assumed.
        handle.Store(session.Symbols.Resolver, coerced.RuntimeValue, isKnown: true);
        if (declared is VBVariantType)
        {
            Execution.ObjectReferences.Rebind(session, handle, before);
        }

        return RuntimeSemanticsEvaluationResult.Success(coerced);
    }

    // what compiled code evaluated of the instruction the activation runs, before it handed it to the interpreter in the middle of it: a call it made is not
    // made again, and a variable it read before the call is what it read. A call made meanwhile is the current activation while it runs, so the procedure's
    // own expressions, in the activation of a recursive call, are evaluated anew.
    private static bool TryKnown(IRuntimeSession session, BoundNode node, out ScalarPayload known)
    {
        known = default;
        return session.CallStack.Current is CallStackFrame { Known: { } operands } && operands.TryGet(node.Expression, out known);
    }

    // the object a call compiled code made returned, before it handed the instruction over: the statement's temporaries hold it, as they hold what a call the
    // interpreter makes returns, until the instruction is over.
    private static bool TryKnownObject(IRuntimeSession session, BoundNode node, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out VBTypedValue? known)
    {
        known = null;
        if (session.CallStack.Current is not CallStackFrame { Known: { } operands } || !operands.TryGetObject(node.Expression, out known))
        {
            return false;
        }

        System.Diagnostics.Debug.Assert(known is not VBObjectValue held || held.IsNothing() || session.Symbols.TryGetInstance(held.Value, out _),
            "a known object outlived the temporary that held it");
        return true;
    }

    private RuntimeSemanticsEvaluationResult EvaluateBoundNode(IRuntimeSession session, BoundNode node, RuntimeEvaluationContext context) => node switch
    {
        _ when KnownOperands.AnyHeld && TryKnown(session, node, out var known) => RuntimeSemanticsEvaluationResult.Success(known.Type.CreateValue(new ValueBindingHandle(known.Box()))),
        _ when KnownOperands.AnyHeld && TryKnownObject(session, node, out var knownObject) => RuntimeSemanticsEvaluationResult.Success(knownObject),
        BoundLiteral literal => LiteralExpressionRuntimeSemantics.Instance.Evaluate(session, new(), literal.Literal),
        BoundVariable variable => ReadBoundVariable(session, variable),
        BoundName name => ReadSymbol(session, context, name.Symbol, nameOfEnclosingFunctionIsItsResult: true, call: name.Name),
        BoundBinary binary => EvaluateBoundBinary(session, binary, context),
        BoundUnary unary => EvaluateBoundUnary(session, unary, context),
        BoundCall call => EvaluateBoundCall(session, call, context),
        BoundMember member => member.IsLateBound ? AsVariant(EvaluateBoundMember(session, member, context)) : EvaluateBoundMember(session, member, context),
        BoundNew created => CreateObject(session, created.New, created.Class),
        BoundTypeOf typeOf => EvaluateBoundTypeOf(session, typeOf, context),
        BoundIndex index => EvaluateBoundIndex(session, index, context),
        BoundInstance instance => ReadInstance(session, instance),
        BoundArrayBound arrayBound => EvaluateBoundArrayBound(session, arrayBound, context),
        BoundArray array => EvaluateBoundArray(session, array, context),
        BoundDictionaryAccess dictionary => EvaluateBoundDictionaryAccess(session, dictionary, context),
        BoundQualifiedName qualified => ReadSymbol(session, context, qualified.Member, nameOfEnclosingFunctionIsItsResult: false, call: qualified.Access),
        BoundPrecompilerName precompilerName => EvaluatePrecompilerConstant(session, context, precompilerName.Name),
        // a compile error evaluates to its run-time counterpart: the expression, late-bound.
        BoundError error => EvaluateBoundNode(session, error.Late, context),
        BoundLate late => EvaluateLate(session, late.Expression, context),
        _ => RuntimeSemanticsEvaluationResult.InternalError(),
    };

    /// <summary>
    /// Evaluates a place as <see cref="Evaluate"/> does, and says which block of memory it is in.
    /// </summary>
    /// <param name="session">The session the expression is evaluated in.</param>
    /// <param name="place">The expression.</param>
    /// <param name="context">The scope the expression resolves from.</param>
    /// <param name="block">
    /// The block the place is in: the innermost resizable array its expression subscripts, whose elements are a block of their own, else the record or the
    /// array the variable at its root holds, or for a place named from a <c>With</c> block of a record, the block that record is in
    /// (<see cref="RuntimeEvaluationContext.EnclosingWithBlock"/>). <see langword="null"/> for what no variable holds: a function's result, a member of an
    /// object.
    /// </param>
    /// <param name="arrays">
    /// With <paramref name="block"/>, the arrays the place's own expression subscripts, outermost first; for a place named from a <c>With</c> block, those
    /// after the dot. Empty with no block.
    /// </param>
    /// <returns>What <see cref="Evaluate"/> returns.</returns>
    internal RuntimeSemanticsEvaluationResult EvaluatePlace(IRuntimeSession session, ExpressionNode place, RuntimeEvaluationContext context, out object? block,
        out ImmutableArray<VBArrayValue> arrays)
    {
        var node = BoundTreeOf(session, place, context);
        if (node is not (BoundIndex or BoundMember { IsLateBound: false, DeclaredClass: null }))
        {
            var value = EvaluateBoundNode(session, node, context);
            (block, arrays) = (node is BoundVariable ? BlockOfVariable(value) : null, []);
            return value;
        }

        var traced = new PlaceTrace();
        var result = EvaluateBoundPlace(session, node, context, traced);
        (block, arrays) = (traced.Block, traced.Arrays);
        return result;
    }

    // what EvaluatePlace keeps of a place as its bound tree is evaluated: the block it is in, and the arrays its expression subscripts on the way.
    private sealed class PlaceTrace
    {
        public object? Block;
        public ImmutableArray<VBArrayValue> Arrays = [];

        // a place in what was indexed (BlockOfElements): an array is one the place subscripts.
        public void Indexed(RuntimeSemanticsEvaluationResult indexed)
        {
            Block = BlockOfElements(Block, indexed);
            Arrays = Block is not null && HeldIn(indexed) is VBArrayValue array ? Arrays.Add(array) : [];
        }

        // a place no variable holds, as a member of an object or a function's result is: no block, and nothing subscripted on the way is the program's.
        public void Leaves() => (Block, Arrays) = (null, []);
    }

    // an element of an array, or what the arguments of an index expression do to anything else its callee evaluates to, the subscripts of an array's
    // element evaluated before the array is read (EvaluateSubscriptsFirst).
    private RuntimeSemanticsEvaluationResult EvaluateBoundIndex(IRuntimeSession session, BoundIndex index, RuntimeEvaluationContext context)
    {
        using var first = EvaluateSubscriptsFirst(session, context, index.Index.Callee, index.Index.Arguments, index.Arguments, out var failure);
        if (failure is { } failed)
        {
            return failed;
        }

        return IndexValue(session, context, index.Index, index.Index,
            AssumesVariables && index.Callee is BoundVariable indexed ? ReadBoundVariable(session, indexed, boundsOnly: true) : EvaluateBoundNode(session, index.Callee, context));
    }

    // what EvaluateBoundNode evaluates a node to, the block of the place it is and the arrays it subscripts (EvaluatePlace) kept in place.
    private RuntimeSemanticsEvaluationResult EvaluateBoundPlace(IRuntimeSession session, BoundNode node, RuntimeEvaluationContext context, PlaceTrace place)
    {
        switch (node)
        {
            case BoundIndex index when !IsKnown(session, node) && !(AssumesVariables && index.Callee is BoundVariable):
                using (EvaluateSubscriptsFirst(session, context, index.Index.Callee, index.Index.Arguments, index.Arguments, out var failure))
                {
                    if (failure is { } failed)
                    {
                        return failed;
                    }

                    var callee = EvaluateBoundPlace(session, index.Callee, context, place);
                    place.Indexed(callee);
                    return IndexValue(session, context, index.Index, index.Index, callee);
                }

            case BoundMember { IsLateBound: false } member when !IsKnown(session, node):
                return EvaluateBoundMember(session, member, context, place);

            default:
                var value = EvaluateBoundNode(session, node, context);
                (place.Block, place.Arrays) = (node is BoundVariable ? BlockOfVariable(value) : null, []);
                return value;
        }
    }

    // whether EvaluateBoundNode gives what compiled code evaluated of a node (TryKnown, TryKnownObject).
    private bool IsKnown(IRuntimeSession session, BoundNode node)
        => KnownOperands.AnyHeld && (TryKnown(session, node, out _) || TryKnownObject(session, node, out _));

    // the block a variable is: the record or the array it holds.
    private static object? BlockOfVariable(RuntimeSemanticsEvaluationResult read)
        => HeldIn(read) is { } held and (VBUserDefinedTypeValue or VBArrayValue) ? held : null;

    // the block the elements of what was indexed are in: those of a resizable array in a block of the array's own, those of a fixed-size array where the array
    // is (inBlock), and what an object's default member gives, in none.
    private static object? BlockOfElements(object? inBlock, RuntimeSemanticsEvaluationResult indexed) => HeldIn(indexed) switch
    {
        VBFixedSizeArrayValue => inBlock,
        VBArrayValue array => array,
        _ => null,
    };

    // what an evaluation's result holds, a Variant unwrapped; null when it failed.
    private static VBTypedValue? HeldIn(RuntimeSemanticsEvaluationResult result)
    {
        var held = result.IsSuccess ? result.Result : null;
        while (held is VBVariantValue { TypedValue: var wrapped })
        {
            held = wrapped;
        }

        return held;
    }

    // what EvaluateArrayBound does, its operands evaluated through their nodes.
    private RuntimeSemanticsEvaluationResult EvaluateBoundArrayBound(IRuntimeSession session, BoundArrayBound arrayBound, RuntimeEvaluationContext context)
    {
        var array = EvaluateBoundNode(session, arrayBound.Array, context);
        if (!array.IsSuccess)
        {
            return array;
        }

        VBTypedValue? dimension = null;
        if (arrayBound.Dimension is { } dimensionNode)
        {
            var evaluated = EvaluateBoundNode(session, dimensionNode, context);
            if (!evaluated.IsSuccess)
            {
                return evaluated;
            }

            dimension = evaluated.Result;
        }

        return ArrayBoundOf(session, arrayBound.ArrayBound, array.Result!, dimension);
    }

    // RD-VBAL §6.1.2.13, the Array keyword: its elements evaluated through their nodes, left to right. Before an element that runs code, as MS-VBA has it
    // (observed in Excel): a variable that is not an array is read once every argument is evaluated - its element refers to it until then, as a param array's
    // does - and so is a whole array reached by names alone; a variable declared as a class (not As Object), a fixed-length String and anything that is not a
    // variable are read where they are written. So is an element whose subscripts and array both make calls: the subscripts' are made first. The array holds copies
    // only.
    private RuntimeSemanticsEvaluationResult EvaluateBoundArray(IRuntimeSession session, BoundArray array, RuntimeEvaluationContext context)
    {
        var lower = session.CallStack.Current?.Directives.Base ?? 0;
        var value = new VBResizableArrayValue([(lower, lower + array.Elements.Length - 1)], VBVariantType.TypeInfo);
        var lastToRunCode = AssumesVariables ? -1 : array.LastToRunCode;

        // the addresses an element of an array or a field is given (TryReferenceVariable): the list the last call left, as a call borrows it.
        var borrowed = lastToRunCode > 0 ? Interlocked.Exchange(ref _spareBorrowed, null) ?? [] : null;
        try
        {
            var anyReferred = false;
            var anyWholeArray = false;
            for (var index = 0; index < array.Elements.Length; index++)
            {
                var node = array.Elements[index];
                RuntimeSemanticsEvaluationResult? evaluated = null;
                if (index < lastToRunCode)
                {
                    if (IsWholeArrayReachedByNames(session, context, node))
                    {
                        anyWholeArray = true;
                        continue;
                    }

                    if (!SubscriptsAndArrayMayCall(session, context, node.Expression)
                        && TryReferenceVariable(session, context, node.Expression, node, ArrayKeywordArguments, borrowed!, out var variable, out evaluated))
                    {
                        value.TrySetElement(variable, lower + index);
                        if (variable is VariantReferenceBindingHandle { DeclaredType: (VBClassType or VBFixedStringType or VBArrayType) and var declared })
                        {
                            SetArrayElement(value, lower + index, value.ElementAt(index)!);
                            if (declared is VBClassType)
                            {
                                // the later call can let go of every other reference to the object: the statement holds it until the array is assigned. What
                                // is held is the element's copy, which the call does not change: held as a view of the variable, it would let go of another.
                                Execution.ObjectReferences.HoldTemporarily(session, value.ElementAt(index)!);
                            }
                        }
                        else
                        {
                            anyReferred = true;
                        }

                        continue;
                    }
                }

                var element = evaluated ?? EvaluateBoundNode(session, node, context);
                if (!element.IsSuccess)
                {
                    return element;
                }

                SetArrayElement(value, lower + index, element.Result!);
            }

            if (anyWholeArray)
            {
                for (var index = 0; index < lastToRunCode; index++)
                {
                    if (!IsWholeArrayReachedByNames(session, context, array.Elements[index]))
                    {
                        continue;
                    }

                    var element = EvaluateBoundNode(session, array.Elements[index], context);
                    if (!element.IsSuccess)
                    {
                        return element;
                    }

                    SetArrayElement(value, lower + index, element.Result!);
                }
            }

            // each element that refers to a variable is given a copy of what the variable holds now.
            if (anyReferred)
            {
                foreach (var (flatIndex, cell) in value.MadeCells)
                {
                    if (cell is VariantReferenceBindingHandle)
                    {
                        SetArrayElement(value, lower + flatIndex, value.ElementAt(flatIndex)!);
                    }
                }
            }

            return RuntimeSemanticsEvaluationResult.Success(new VBVariantValue(value));
        }
        finally
        {
            if (borrowed is not null)
            {
                GiveBack(session, borrowed, returned: true);
                Volatile.Write(ref _spareBorrowed, borrowed);
            }
        }
    }

    // whether an element on the way to what the expression reads makes a call among its subscripts, and another to reach the array: f().Items(g()).
    private bool SubscriptsAndArrayMayCall(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode expression)
    {
        for (var at = expression; at is not null; at = ReachedThrough(at))
        {
            if (at is IndexExpressionNode element && SubscriptsMayCall(session, context, element) && MayCall(session, context, element.Callee))
            {
                return true;
            }
        }

        return false;
    }

    // RD-VBAL §6.1.2.13: an array variable, or an array field of a record, reached by names alone, with or without empty parentheses: nothing is evaluated to
    // find it, so it can be read after the calls.
    private static bool IsWholeArrayReachedByNames(IRuntimeSession session, RuntimeEvaluationContext context, BoundNode node) => node switch
    {
        BoundIndex whole when IndexExpressionNode.IsEmptyArgumentList(whole.Index.Arguments) => IsWholeArrayReachedByNames(session, context, whole.Callee),
        BoundVariable or BoundQualifiedName => IsReachedByNames(node) && PlaceTypeOf(session, context, node) is VBArrayType,

        // the type of a field written with parentheses is its element's: it is asked of the field without them.
        BoundMember field when field.Arguments is null || IndexExpressionNode.IsEmptyArgumentList(field.Arguments.Arguments) => IsReachedByNames(field.Owner)
            && PlaceTypeOf(session, context, field.Arguments is null ? field : field with { Arguments = null }) is VBArrayType,
        _ => false,
    };

    // a variable by its name, or by its module's and its own, or a field of what is so reached.
    private static bool IsReachedByNames(BoundNode? node) => node switch
    {
        BoundVariable => true,
        BoundQualifiedName qualified => ExpressionBindings.IsVariable(qualified.Member),
        BoundMember { Arguments: null } field => IsReachedByNames(field.Owner),
        _ => false,
    };

    // what EvaluateDictionaryAccess does, its owner evaluated through its node - or the target of the enclosing With block, for one written with none.
    private RuntimeSemanticsEvaluationResult EvaluateBoundDictionaryAccess(IRuntimeSession session, BoundDictionaryAccess dictionary, RuntimeEvaluationContext context)
    {
        var owner = dictionary.Owner is { } ownerNode
            ? EvaluateBoundNode(session, ownerNode, context)
            : context.EnclosingWithTarget is { } withTarget
                ? RuntimeSemanticsEvaluationResult.Success(withTarget)
                : RuntimeSemanticsEvaluationResult.InternalError();
        return owner.IsSuccess ? AccessThroughDictionary(session, context, dictionary.DictionaryAccess, owner.Result!) : owner;
    }

    // Me is the object the activation was invoked on: what its parameter holds, read through its slot.
    private static RuntimeSemanticsEvaluationResult ReadInstance(IRuntimeSession session, BoundInstance instance)
        => RuntimeSemanticsEvaluationResult.Success(new VBObjectValue(
            instance.Slot is { } slot && session.CallStack.Current is CallStackFrame frame && frame.TryReadSlot(slot, instance.Me, out var handle, out _)
                ? handle
                : session.Symbols.Resolver.GetValue(instance.Me)));

    // what EvaluateMemberAccess and EvaluateIndex do with a member of an object declared as a class, the member resolved once: the owner is evaluated
    // once, and the member the object's class invokes for it is found once for each class the expression meets. Anything else - no object, an object the
    // session has no instance of, a member the class does not have - is what the late-bound evaluation does with the owner it was given.
    private RuntimeSemanticsEvaluationResult EvaluateBoundMember(IRuntimeSession session, BoundMember bound, RuntimeEvaluationContext context,
        PlaceTrace? place = null)
    {
        // the target of a member call is evaluated after its arguments; the target of the enclosing With block, which is no owner, was evaluated when
        // the block began: its member's arguments are ordered where they are bound (OrderOf), but for one in parentheses given to a call bound late
        // (EvaluateArgument).
        if (bound is not { Arguments: { } written }
            || bound.Owner is null && !(bound.IsLateBound && written.Arguments.Any(static argument => IsWrittenInParentheses(argument))))
        {
            return EvaluateBoundMemberOf(session, bound, context, place: place);
        }

        var statement = _statementCallNodes.ContainsKey(written);
        var first = EvaluateArgumentsFirst(session, context, bound.Owner, bound.BoundArguments ?? default, written.Arguments, statement,
            bound.IsLateBound, bound.Access, out var error);
        if (error is not null)
        {
            return error.Value;
        }

        if (first is null)
        {
            return EvaluateBoundMemberOf(session, bound, context, place: place);
        }

        try
        {
            return EvaluateBoundMemberOf(session, bound, context, first, place);
        }
        finally
        {
            first.End();
        }
    }

    // first: what the arguments made, evaluated ahead of the target, which is settled once the target is evaluated. place: the block the member is in and the
    // arrays it subscripts, when it is a place (EvaluatePlace). owner: what its owner evaluated to, when it was evaluated already.
    private RuntimeSemanticsEvaluationResult EvaluateBoundMemberOf(IRuntimeSession session, BoundMember bound, RuntimeEvaluationContext context,
        ArgumentCalls? first = null, PlaceTrace? place = null, RuntimeSemanticsEvaluationResult? owner = null)
    {
        // no owner: the object is the target of the enclosing With block, and a record there is in the block the With block found it in.
        var ownerResult = owner is { } known ? known
            : bound.Owner is { } ownerNode
            ? place is null ? EvaluateBoundNode(session, ownerNode, context) : EvaluateBoundPlace(session, ownerNode, context, place)
            : EvaluateOwner(session, context, bound.Access);
        if (place is not null && bound.Owner is null)
        {
            place.Block = context.EnclosingWithBlock;
        }

        if (first is not null)
        {
            first.Gives(ownerResult.Result);
            first.Settle();
        }

        if (!ownerResult.IsSuccess)
        {
            return ownerResult;
        }

        var target = ownerResult.Result!;
        var memberName = bound.Access.Member.IdentifierName;
        var assumedBefore = AssumedSoFar;

        RuntimeSemanticsEvaluationResult result;
        var isCall = true;
        if (bound.DeclaredClass is not null
            && UnwrappedOwner(target) is VBObjectValue objectValue && !objectValue.IsNothing()
            && session.Symbols.TryGetInstance(objectValue.Value, out var instance)
            && ImplementationOf(bound, instance.ClassModule) is { } member)
        {
            // a public variable of the object is read, as EvaluateInstanceField reads it - and what follows it in parentheses indexes it.
            if (member.Kind is SymbolKindExt.Field or SymbolKindExt.Variable)
            {
                result = ReadVariable(session, member, instance.GetValue(member), referenced: null, member.GetProperty(SymbolProperties.AutoInstantiated));
                isCall = false;
            }
            else
            {
                // the arguments are bound for the member of the class the object is declared as: the member implementing it has parameters of its own.
                result = InvokeProcedure(session, context, member, bound.Arguments?.Arguments ?? [], objectValue.RuntimeValue,
                    ReferenceEquals(member, bound.Member) ? bound.BoundArguments : null, call: (SyntaxNode?)bound.Arguments ?? bound.Access);
            }
        }
        else if (bound.Arguments is { } call)
        {
            (result, isCall) = CallMember(session, context, call, bound.Access, target);
        }
        else
        {
            result = AccessMember(session, context, bound.Access, target, memberName);
        }

        ObserveMemberAccess(session, context, bound.Access, Tokens.MemberAccess, bound.Access.Owner, target, memberName,
            MemberAccessOperationSemanticFlags.Explicit | (isCall && bound.Arguments is not null ? MemberAccessOperationSemanticFlags.ArgumentList : 0), assumedBefore, result);

        // a field of a record is in the block the record is in, and an element of an array field in the array's, when it is resizable; what a member of an
        // object is, no variable holds.
        if (place is not null && UnwrappedOwner(target) is not VBUserDefinedTypeValue)
        {
            place.Leaves();
        }
        else if (place is not null && !isCall && bound.Arguments is not null)
        {
            place.Indexed(result);
        }

        // a public variable of the object, given arguments, is what they index.
        return isCall || bound.Arguments is not { } index ? result : IndexValue(session, context, index, index, result);
    }

    // a public variable of a class by name, which a member that is no procedure of the class reads (EvaluateInstanceField).
    private static VBTypeMemberSymbol? FieldOf(VBClassModuleSymbol actual, string name)
        => actual.DefaultInterfaceMembers.FirstOrDefault(candidate => string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase)) is
            { Kind: SymbolKindExt.Field or SymbolKindExt.Variable } field ? field : null;

    // what EvaluateTypeOfIs does, the class tested against resolved once.
    private RuntimeSemanticsEvaluationResult EvaluateBoundTypeOf(IRuntimeSession session, BoundTypeOf typeOf, RuntimeEvaluationContext context)
    {
        var operand = EvaluateBoundNode(session, typeOf.Operand, context);
        return operand.IsSuccess ? IsOfClass(session, operand, typeOf.Class, typeOf.TypeOf) : operand;
    }

    // the member each bound member expression invoked last, and the class of the object it was invoked on: an expression meets objects of one class, nearly
    // always, so the member is found once.
    private readonly ConcurrentDictionary<BoundMember, (VBClassModuleSymbol Class, VBTypeMemberSymbol? Member)> _memberSites = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// The member an object of <paramref name="actual"/> invokes for the member <paramref name="bound"/> was bound to, an expression of an object declared as a
    /// class, as this evaluation finds it (MS-VBAL §5.3.1.9): what compiled code calls for it. A field of the object is the member too.
    /// </summary>
    /// <param name="bound">The member access, as it was bound.</param>
    /// <param name="actual">The class of the object the member is invoked on.</param>
    /// <returns>The member invoked; <see langword="null"/> when the class invokes none for it.</returns>
    internal VBTypeMemberSymbol? MemberOf(BoundMember bound, VBClassModuleSymbol actual) => ImplementationOf(bound, actual);

    // the member an object of `actual` invokes for a member of the class the expression is declared as (MS-VBAL §5.3.1.9): the member itself, of an object of
    // that class; the one implementing it, of a class that implements it as an interface; or the class's own member by that name, as it is found
    // late-bound. A late-bound object reached through an expression declared as a library's class is reached through that class, as MS-VBA binds it early: the
    // expression's declared type decides, not what holds the object (one declared Object reaches the same object late).
    private VBTypeMemberSymbol? ImplementationOf(BoundMember bound, VBClassModuleSymbol actual)
        => _memberSites.TryGetValue(bound, out var site) && ReferenceEquals(site.Class, actual) ? site.Member : ImplementationFound(bound, actual);

    // the member found for the access, and kept for it. It is a method of its own so that ImplementationOf, where the member is kept already, captures
    // nothing and allocates nothing.
    private VBTypeMemberSymbol? ImplementationFound(BoundMember bound, VBClassModuleSymbol actual)
    {
        // only a member of an object declared as a class is resolved here (EvaluateBoundMember asks of no other).
        var name = bound.Access.Member.IdentifierName;
        var declared = bound.DeclaredClass!.Uri.AbsoluteUri;
        var member = ReferenceEquals(actual, bound.DeclaredClass) || IsReachedThroughLibraryClass(actual, bound.DeclaredClass)
            ? bound.Member
            : (actual.ImplementedInterfaces.FirstOrDefault(implemented => implemented.Uri.AbsoluteUri == declared) is { } implementedInterface
                ? ImplementationIn(actual, implementedInterface, name)
                : null) ?? InvocableMemberOf(actual, name) ?? FieldOf(actual, name);

        _memberSites[bound] = (actual, member);
        return member;
    }

    // whether an object of `actual`, reached through an expression declared as `declared`, is reached through the members of that class, and not those its own
    // class has by their names: a late-bound object's library class, and the base class of the module (With UserControl), which its class is no instance of.
    internal static bool IsReachedThroughLibraryClass(VBClassModuleSymbol actual, VBClassModuleSymbol declared)
        => SymbolProperties.IsOfALibraryProject(declared) && (Execution.External.Automation.LateBinding.IsLateBound(actual)
            ? !Execution.External.Automation.LateBinding.IsLateBound(declared)
            : actual.BaseClass is { } baseClass && string.Equals(baseClass.Name, declared.Name, StringComparison.OrdinalIgnoreCase)
                && string.Equals(baseClass.Library, declared.GetProperty(SymbolProperties.Library), StringComparison.OrdinalIgnoreCase));

    private RuntimeSemanticsEvaluationResult EvaluateBoundBinary(IRuntimeSession session, BoundBinary binary, RuntimeEvaluationContext context)
    {
        // MS-VBAL §5.6.9.3: a Single, Double or Date operation of operands of declared types is computed in the extended format (ExtendedIntermediates),
        // and so is an operand of an operation that is not one.
        if (IsWide(binary))
        {
            return EvaluateStored(session, binary, context);
        }

        if (PlanOf(binary) is { IsDeferred: false } plan && (IsWide(binary.Left) || IsWide(binary.Right)))
        {
            return EvaluateWithWideOperand(session, binary, plan, context);
        }

        if (ReadsLeftLast(binary))
        {
            var right = EvaluateBoundNode(session, binary.Right, context);
            if (!right.IsSuccess)
            {
                return Unvalued(right);
            }

            var left = EvaluateBoundNode(session, binary.Left, context);
            return left.IsSuccess ? OperateBinary(session, binary, left.Result!, right.Result!, context) : Unvalued(left);
        }

        // an operand that raised an error raises it with no value: a Variant operation of it assigns nothing (MS-VBA: e = s * 10 + v leaves e - observed in Excel).
        var leftResult = EvaluateBoundNode(session, binary.Left, context);
        if (!leftResult.IsSuccess)
        {
            return Unvalued(leftResult);
        }

        if (binary is { Left: BoundVariable or BoundMember or BoundIndex or BoundUnary, Right: not (BoundVariable or BoundLiteral) })
        {
            leftResult = ReadWhereWritten(leftResult, binary.Left);
        }

        var rightResult = EvaluateBoundNode(session, binary.Right, context);
        if (!rightResult.IsSuccess)
        {
            return Unvalued(rightResult);
        }

        return OperateBinary(session, binary, leftResult.Result!, rightResult.Result!, context);
    }

    // Is compares its operands as the references they are: every other operator reads the value of an object.
    private RuntimeSemanticsEvaluationResult OperateBinary(
        IRuntimeSession session, BoundBinary binary, VBTypedValue left, VBTypedValue right, RuntimeEvaluationContext context)
        => binary.Operation.Token == Tokens.CompareIsOp
            ? OperatorProvider.EvaluateBinaryOperator(session, binary.Operation, left, right)
            : OperatorProvider.EvaluateBinaryOperator(session, binary.Operation,
                AsReached(session, binary.Left.Expression, left, context), AsReached(session, binary.Right.Expression, right, context));

    /// <summary>
    /// An object that is about to be read for its value, as it is reached: in a <c>Variant</c> when it is reached late, through an expression that is not
    /// declared as a class, so that what its default member returns is a <c>Variant</c>'s (<see cref="Execution.ObjectDefaultMember.SimpleDataValueOf"/>).
    /// The <c>Variant</c> says when the expression is declared <c>Object</c> (<see cref="VBVariantValue.ReferencedType"/>), whose errors are not all a
    /// <c>Variant</c>'s.
    /// </summary>
    /// <remarks>
    /// An analysis is given the object as it is: it states the conversion of an object operand, which a <c>Variant</c> that holds one is not.
    /// </remarks>
    /// <param name="session">The session the object lives in.</param>
    /// <param name="expression">The expression that was evaluated.</param>
    /// <param name="value">What it evaluated to: anything but an object is returned as it is.</param>
    /// <param name="context">The context it was evaluated in.</param>
    internal VBTypedValue AsReached(IRuntimeSession session, ExpressionNode expression, VBTypedValue value, RuntimeEvaluationContext context)
        => value is VBObjectValue && Observation is null && DeclaredTypeOf(session, expression, context) is var declared and not VBClassType
            ? new VBVariantValue(value) { ReferencedType = declared as VBObjectType }
            : value;

    // a variable, a field of a record or an element of an array is read through a view of where it is held, which an operation takes the value of when it
    // is computed - after its right operand, which may call a procedure that changes it. MS-VBA reads an operand of an integral type or Currency where it is
    // written, before such a call; one of another type, when the operation is computed (RD-VBAL §5.6.9.2).
    // MS-VBA reads an operand of a floating-point type, a Date, a String or a Variant when its operation is computed, after its right operand, which may
    // call a procedure that changes it (RD-VBAL §5.6.9.2): a variable of one, or an element of an array of one indexed by variables and literals, in
    // parentheses or not, which reading changes nothing of, is read after its right operand - its index too.
    private static bool ReadsLeftLast(BoundBinary binary) => binary.Right is not (BoundVariable or BoundLiteral) && IsReadLate(binary.Left);

    private static bool IsReadLate(BoundNode node) => node switch
    {
        BoundVariable { Variable: ITypedSymbol { ResolvedType: var type } } => IsOfLateType(type),
        BoundIndex { Callee: BoundVariable { Variable: ITypedSymbol { ResolvedType: VBArrayType { ItemType: var item } } }, Arguments: var indexes }
            => IsOfLateType(item) && indexes.All(index => index is BoundVariable or BoundLiteral),
        BoundUnary { Plan: null, Operation.Token: SDK.Model.Symbols.Operators.OperatorSymbolNames.UnaryArithmeticPrecedenceOp, Operand: var enclosed }
            => IsReadLate(enclosed),
        _ => false,
    };

    // the declared type of a variable, of an element of an array variable, or of a field of a record variable, also in parentheses; null for anything else.
    private static VBType? DeclaredTypeOf(BoundNode node) => node switch
    {
        BoundVariable { Variable: ITypedSymbol { ResolvedType: var type } } => type,
        BoundIndex { Callee: var callee } => DeclaredTypeOf(callee) switch
        {
            VBArrayType { ItemType: var item } => item,
            VBVariantType variant => variant,
            _ => null,
        },
        BoundMember { Member: { ResolvedType: var type } } => type,
        BoundMember { Owner: { } owner, Access: var access }
            => DeclaredTypeOf(owner) is VBUserDefinedType record ? record.Field(access.Member.IdentifierName)?.ResolvedType : null,
        BoundUnary { Plan: null, Operation.Token: SDK.Model.Symbols.Operators.OperatorSymbolNames.UnaryArithmeticPrecedenceOp, Operand: var enclosed }
            => DeclaredTypeOf(enclosed),
        _ => null,
    };

    private static bool IsOfLateType(VBType type) => type is VBSingleType or VBDoubleType or VBDateType or VBVariantType or (VBStringType and not VBFixedStringType);

    // a fixed-length String is read where it is written too: s & Pre(s) is the characters s held before the call (MS-VBA, observed in Excel). Its value
    // reads the characters from the variable itself, which the call then changes, so the operand is given a String copy of them.
    private static RuntimeSemanticsEvaluationResult ReadWhereWritten(RuntimeSemanticsEvaluationResult read, BoundNode operand)
    {
        if (read.Result is VBStringValue { Value: var text } held && DeclaredTypeOf(operand) is VBFixedStringType)
        {
            VBTypedValue characters = new VBStringValue(text);
            return RuntimeSemanticsEvaluationResult.Success(held.IsIndeterminate ? characters.AsIndeterminate() : characters);
        }

        if (read.Result is not { TypeInfo: VBByteType or VBBooleanType or VBIntegerType or VBLongType or VBLongLongType or VBCurrencyType } value
            || !ScalarPayload.TryOf(value.TypeInfo, value.RuntimeValue, out var payload))
        {
            return read;
        }

        var copy = value.TypeInfo.CreateValue(new ValueBindingHandle(payload.Box()));
        return RuntimeSemanticsEvaluationResult.Success(value.IsIndeterminate ? copy.AsIndeterminate() : copy);
    }

    // what EvaluateIndex does with a callee that resolves to a procedure, its callee resolved once: a function that declares no parameter is not given what
    // follows it in parentheses, which indexes what it returns - and that is evaluated late-bound.
    // Abs, Int, Fix, CSng and CDbl of an extended intermediate are computed on it, CByte to CBool convert it, and Sgn takes its sign, none storing it first
    // (ExtendedIntermediates).
    private RuntimeSemanticsEvaluationResult EvaluateBoundCall(IRuntimeSession session, BoundCall call, RuntimeEvaluationContext context)
        => IsWide(call) ? EvaluateStored(session, call, context)
            : EvaluateWideConversion(session, call, context) is { } converted ? converted
            : call.Procedure is VBTypeMemberSymbol procedure && !ReturnsToBeIndexed(procedure, call.Call.Arguments)
                ? OfResultType(call, DateOfAVariant(session, call, context, AbsOfTheLeast(call,
                    InvokeProcedure(session, context, procedure, call.Call.Arguments, boundArguments: call.BoundArguments, call: call.Call))))
                : EvaluateLate(session, call.Expression, context);

    // the absolute value of the least value of a type is no value of it, which the standard library's Abs raises as an overflow: as MS-VBA does for a
    // variable of a numeric type (observed in Excel). Of the least Long, the call decides two others. MS-VBA evaluates a constant
    // expression when it compiles the code, and Abs of the least Long in one is that Long, as its negation is (BoundUnary.NegatesAConstantExpression).
    // A Variant's absolute value that its type does not hold is of the next wider one, as the Variant's arithmetic is (MS-VBAL §5.6.9.3): Abs of a Variant
    // holding the least Long is the Double 2147483648, of one holding the least Integer the Long 32768, and of one holding the least LongLong the Double
    // 9.22337203685478E+18 (observed in Excel, 64-bit). The library returns the argument with the overflow, and it is not evaluated again (MS-VBAL
    // §5.3.1.11). Whether it was a Variant is the call's to say (BoundCall.IsGivenAVariant): the library is given one either way.
    private RuntimeSemanticsEvaluationResult AbsOfTheLeast(BoundCall call, RuntimeSemanticsEvaluationResult returned)
    {
        if (returned is not { IsSuccess: false, ErrorInfo.ErrorId: (int)VBRuntimeErrorId.Overflow, Result: VBVariantValue { TypedValue: var given } }
            || call.Procedure is not VBFunctionMemberSymbol { Name: var name } function || !string.Equals(name, "Abs", StringComparison.OrdinalIgnoreCase)
            || !SDK.Runtime.StdLib.StandardLibrary.IsLibraryMember(function)
            // an overflow an interceptor answered the call with is the call's.
            || InterceptedCalls is { AnsweredError: { } answered } && ReferenceEquals(answered, returned.ErrorInfo))
        {
            return returned;
        }

        return given switch
        {
            VBLongValue { Value: int.MinValue } least when !call.IsGivenAVariant && call.IsAConstantExpression
                => RuntimeSemanticsEvaluationResult.Success(least),
            VBLongValue { Value: int.MinValue } when call.IsGivenAVariant
                => RuntimeSemanticsEvaluationResult.Success(new VBVariantValue(new VBDoubleValue(2147483648d))),
            VBIntegerValue { Value: short.MinValue } when call.IsGivenAVariant
                => RuntimeSemanticsEvaluationResult.Success(new VBVariantValue(new VBLongValue(32768))),
            VBLongLongValue { Value: long.MinValue } when call.IsGivenAVariant
                => RuntimeSemanticsEvaluationResult.Success(new VBVariantValue(new VBDoubleValue(9223372036854775808d))),
            _ => Unvalued(returned),
        };
    }

    // CDate of a number no Date holds is an overflow, and a type mismatch when the number is a Variant's, as Let-coercing it to a Date is (observed in Excel):
    // CDate is given a Variant whatever it is called with, and the argument's declared type is the call's to say. A plain error is given back either way,
    // so that the call of CDate it goes through next - CDate(IIf(a, CDate(d), b)) - doesn't take it for its own.
    private RuntimeSemanticsEvaluationResult DateOfAVariant(IRuntimeSession session, BoundCall call, RuntimeEvaluationContext context,
        RuntimeSemanticsEvaluationResult returned)
    {
        if (returned.ErrorInfo is not StdLib.NoDateHoldsTheNumber overflow
            || call.Procedure is not VBFunctionMemberSymbol { Name: var name } function
            || !(string.Equals(name, "CDate", StringComparison.OrdinalIgnoreCase) || string.Equals(name, "CVDate", StringComparison.OrdinalIgnoreCase))
            || !SDK.Runtime.StdLib.StandardLibrary.IsLibraryMember(function)
            || call.Call.Arguments is not [var argument])
        {
            return returned;
        }

        var ofAVariant = GivesAVariant(session, argument is NamedArgumentNode { Value: var named } ? named : argument, context);
        return RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(
            ofAVariant ? VBRuntimeErrorId.TypeMismatch : VBRuntimeErrorId.Overflow, overflow.Location, overflow.Verbose));
    }

    // whether the value of an expression is a Variant's: it is declared Variant, or it is an object whose value is (ObjectDefaultMember.SimpleDataValueOf).
    private bool GivesAVariant(IRuntimeSession session, ExpressionNode expression, RuntimeEvaluationContext context)
    {
        var type = DeclaredTypeOf(session, expression, context);
        for (var depth = 0; depth < Execution.ObjectDefaultMember.DeepestDefaultMember && type is VBClassType { Symbol: var declared }; depth++)
        {
            var current = VBProjectSymbol.ResolveClass(session.Symbols.Resolver, declared) ?? declared;
            type = Execution.ObjectDefaultMember.TryFind(current, out var member) ? member.ResolvedType : null;
        }

        return type is VBVariantType or VBObjectType;
    }

    // what a member reached late-bound returns is a Variant (BoundMember.IsLateBound): a scalar it returns is held by one. An object, an array, a record,
    // and a Variant already, are what they are.
    private static RuntimeSemanticsEvaluationResult AsVariant(RuntimeSemanticsEvaluationResult evaluated)
        => evaluated is { IsSuccess: true, Result: { } value } && value is not (VBVariantValue or VBObjectValue or VBArrayValue or VBUserDefinedTypeValue or SDK.Model.Values.VBVoidValue)
            ? RuntimeSemanticsEvaluationResult.Success(value.IsIndeterminate ? new VBVariantValue(value).AsIndeterminate() : new VBVariantValue(value))
            : evaluated;

    // a call of a declared type its procedure does not declare - Abs, Int, Fix of a number (ArgumentTypedFunctions) - returns a value of it: the Variant the
    // procedure returns holds one, which is what an operation of the call operates on, as MS-VBA has it (observed in Excel: `Fix(n) * 7000` overflows).
    private static RuntimeSemanticsEvaluationResult OfResultType(BoundCall call, RuntimeSemanticsEvaluationResult returned)
        => call.ResultType is { } typed && returned is { IsSuccess: true, Result: VBVariantValue { TypedValue: var held } } && held.TypeInfo.Equals(typed)
            ? RuntimeSemanticsEvaluationResult.Success(held)
            : returned;

    private RuntimeSemanticsEvaluationResult EvaluateBoundUnary(IRuntimeSession session, BoundUnary unary, RuntimeEvaluationContext context)
    {
        if (IsWide(unary))
        {
            return EvaluateStored(session, unary, context);
        }

        // Not of an extended intermediate: converted to the type it is coerced to, from its 80 bits.
        if (PlanOf(unary) is { IsDeferred: false } plan && IsWide(unary.Operand))
        {
            var converted = EvaluateOperandOf(session, unary.Operand, plan.OperandDestination, context);
            return converted.IsSuccess ? OperatorProvider.EvaluateUnaryOperator(session, unary.Operation, converted.Result!) : converted;
        }

        var operandResult = EvaluateBoundNode(session, unary.Operand, context);
        if (unary.NegatesAConstantExpression && operandResult is { IsSuccess: true, Result: VBLongValue { Value: int.MinValue } least })
        {
            return RuntimeSemanticsEvaluationResult.Success(least);
        }

        return operandResult.IsSuccess
            ? OperatorProvider.EvaluateUnaryOperator(session, unary.Operation, unary.Operation.Token is Tokens.NegationOp or Tokens.LogicalNotOp
                ? AsReached(session, unary.Operand.Expression, operandResult.Result!, context)
                : operandResult.Result!)
            : operandResult;
    }
}
