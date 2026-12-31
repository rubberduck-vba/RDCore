using System.Collections.Immutable;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.Frames;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Semantics.LetCoercion;
using RDCore.Runtime.Semantics.Operators;
using RDCore.SDK;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.Operators;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Meta;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Semantics;
using RDCore.SDK.Semantics.Facts;
using RDCore.SDK.Semantics.Flags;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.Runtime.LanguageCore.Symbols;

namespace RDCore.Runtime.Semantics.Statements;

/// <summary>
/// Let-assigns a value that has already been evaluated into a variable expression
/// (<strong>MS-VBAL 5.4.3.8</strong>).
/// </summary>
/// <remarks>
/// An assignment statement is not the only thing that Let-assigns. <c>Line Input #</c> Let-assigns the line
/// it read, <c>Input #</c> Let-assigns each value in its list, and <c>Get</c> Let-assigns the record it read
/// (MS-VBAL 5.4.5.6, .10 and .12, each saying so in those words) - so the target side of an assignment is
/// factored out here rather than restated by each of them, and the function-result-variable rule below is
/// honoured by all of them for free.
/// </remarks>
/// <param name="coercions">The Let-coercion rules the assignment applies to its source value.</param>
/// <param name="operators">The let-assignment operator a variable is assigned through.</param>
/// <param name="expressions">Evaluates the owner of a member-access target, which has to be in hand before
/// the field being assigned can be.</param>
public sealed class LetAssignmentEvaluator(
    ILetCoercionRuntimeSemanticsProvider coercions,
    IOperatorRuntimeSemanticsProvider operators,
    RuntimeExpressionEvaluator expressions)
{

    /// <summary>
    /// Resolves the symbol <paramref name="target"/> names, when it is a name.
    /// </summary>
    /// <remarks>
    /// Separate from <see cref="Assign(IRuntimeSession, RuntimeEvaluationContext, StatementNode, Symbol, ExpressionNode, ExpressionNode, VBTypedValue)"/>,
    /// which assigns the variable a symbol is. Any other target (an element, a field) has no symbol of its own.
    /// </remarks>
    /// <param name="session">The session whose symbols the target is resolved against.</param>
    /// <param name="context">The evaluation context, whose scope the target is resolved in.</param>
    /// <param name="target">The variable expression.</param>
    /// <param name="symbol">The symbol it names.</param>
    /// <returns><c>false</c> when the expression is not a shape this can resolve, or names nothing.</returns>
    internal bool TryResolveTarget(
        IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode target, out Symbol? symbol)
    {
        symbol = target is SimpleNameExpressionNode simpleName
            ? session.Symbols.Resolver.ResolveValue(simpleName, ScopeKind.Local, context.Scope).Symbol
            : null;

        return symbol is not null;
    }

    // the declared type of a variable expression, which a statement that reads into one needs before it has a value for it: it says how much of a file
    // to read (MS-VBAL §5.4.5.10, §5.4.5.12). Nothing is evaluated.
    internal VBType DeclaredTypeOfTarget(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode target)
        => expressions.DeclaredTypeOf(session, target, context) ?? VBVariantType.TypeInfo;

    // `d("k")`, where the Variant variable d holds an object, is not a variable a file statement can read into (MS-VBAL §5.4.5.6, .10, .12). MS-VBA reads
    // the item by the object's default member, reads the file into the temporary that gives, and drops it (observed in Excel): a Dictionary's missing
    // key is made, and nothing is stored. True when the target is such an item, which has then been read; failure is the error of that read.
    internal bool TryReadAnItemOfAnObject(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode target,
        out RuntimeExecutionOutcome? failure)
    {
        failure = null;
        if (!IsAnItemOfAnObject(session, context, target))
        {
            return false;
        }

        var read = expressions.Evaluate(session, target, context);
        if (!read.IsSuccess)
        {
            failure = Failed(read);
        }

        return true;
    }

    // what is indexed is a Variant variable - by its name or through its module, or a field of a record, reached through no index - that holds an object.
    // Reading a variable runs no code; a function that returns the record is called here, and again when the item is read.
    private bool IsAnItemOfAnObject(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode target)
    {
        if (target is not IndexExpressionNode index || IndexExpressionNode.IsEmptyArgumentList(index.Arguments))
        {
            return false;
        }

        for (var node = index.Callee; node is not null; node = (node as MemberAccessExpressionNode)?.Owner)
        {
            if (node is IndexExpressionNode)
            {
                return false;
            }
        }

        var isAVariable = index.Callee switch
        {
            SimpleNameExpressionNode or MemberAccessExpressionNode { Owner: null } => expressions.DenotesAVariable(session, context, index.Callee),
            MemberAccessExpressionNode access => expressions.ResolveNamespaceQualified(session, context, access) is { } qualified
                ? RuntimeExpressionEvaluator.IsAVariable(qualified)
                : RuntimeExpressionEvaluator.DeclaredTypeOfOwner(session, context, access.Owner) is VBUserDefinedType,
            _ => false,
        };

        return isAVariable
            && expressions.DeclaredTypeOf(session, index.Callee, context) is VBVariantType
            && expressions.EvaluateIndexed(session, index.Callee, context) is { IsSuccess: true } held
            && Held(held.Result) is VBObjectValue;
    }

    // Input # resolves every target before it reads the first item (MS-VBA, observed in Excel: `Input #1, i, a(i)` stores into the element that the `i`
    // of before the statement selects). What is kept of a target is what its subscripts evaluated to: the path to it is navigated from its variable when
    // it is assigned, so nothing held goes stale when an earlier item changes what that variable holds. The element is read here for its error 9, which
    // then comes before anything is read from the file.
    internal RuntimeExecutionOutcome? ResolveTarget(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode target,
        out List<RuntimeExpressionEvaluator.EvaluatedSubscripts>? place)
    {
        place = null;
        if (target is SimpleNameExpressionNode || PathOf(session, context, target).Lists is not { IsEmpty: false } lists)
        {
            return null;
        }

        if (EvaluateIndexLists(session, context, lists, out place) is { } failure)
        {
            return failure;
        }

        var read = EvaluateResolved(session, context, target, place);
        return read.IsSuccess ? null : Failed(read);
    }

    // the subscripts of a target, evaluated once for a statement that reads the target and then writes it (ReDim, Erase, Mid, LSet, RSet, a For): place is
    // what they evaluated to, given to each navigation of the target (AtPlace), which finds the element of the array the variable holds then. It is null,
    // and nothing is evaluated, for a target with no subscript, and for one whose arguments are given to a call: a function's, or an object's member's.
    internal RuntimeExecutionOutcome? EvaluatePlace(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode target,
        out List<RuntimeExpressionEvaluator.EvaluatedSubscripts>? place)
    {
        place = null;
        if (target is SimpleNameExpressionNode)
        {
            return null;
        }

        var path = PathOf(session, context, target);
        return path.IsAPlace && (!path.IsThroughVariant || IsAnElementOfAVariantsArray(session, context, target))
            ? EvaluateIndexLists(session, context, path.Lists, out place)
            : null;
    }

    // `v(i)` of a Variant variable that holds an array: an element of it. Of a Variant that holds an object, it is a call of its default member.
    private bool IsAnElementOfAVariantsArray(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode target)
        => target is IndexExpressionNode { Callee: SimpleNameExpressionNode name } && expressions.BoundVariableOf(session, name, context) is not null
            && expressions.EvaluateIndexed(session, name, context) is { IsSuccess: true } read && Held(read.Result) is VBArrayValue;

    // runs step, which navigates a target `uses` times, with the subscripts the target was resolved with. What else the statement evaluates is evaluated
    // outside of it: a call that runs the statement again evaluates the subscripts of its own.
    internal T AtPlace<T>(List<RuntimeExpressionEvaluator.EvaluatedSubscripts>? place, int uses, Func<T> step)
    {
        if (place is null)
        {
            return step();
        }

        // each is removed when it is taken: the place is left as it is, for the next step.
        var given = new List<RuntimeExpressionEvaluator.EvaluatedSubscripts>(place.Count * uses);
        for (var use = 0; use < uses; use++)
        {
            given.AddRange(place);
        }

        return expressions.WithEvaluatedSubscripts(given, step);
    }

    // what a target holds, read at the subscripts it was resolved with. One with no place is read as it is written, and makes no closure for it.
    internal RuntimeSemanticsEvaluationResult EvaluateResolved(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode target,
        List<RuntimeExpressionEvaluator.EvaluatedSubscripts>? place)
        => place is null ? expressions.Evaluate(session, target, context) : EvaluateAt(session, context, target, place);

    private RuntimeSemanticsEvaluationResult EvaluateAt(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode target,
        List<RuntimeExpressionEvaluator.EvaluatedSubscripts> place)
        => AtPlace(place, uses: 1, () => expressions.Evaluate(session, target, context));

    // Let-assigns value to a target, at the subscripts it was resolved with.
    internal RuntimeExecutionOutcome AssignResolved(IRuntimeSession session, RuntimeEvaluationContext context, StatementNode statement, ExpressionNode target,
        List<RuntimeExpressionEvaluator.EvaluatedSubscripts>? place, ExpressionNode source, VBTypedValue value)
        => place is null
            ? Assign(session, context, statement, target, source, value)
            : AssignAt(session, context, statement, target, place, source, value);

    private RuntimeExecutionOutcome AssignAt(IRuntimeSession session, RuntimeEvaluationContext context, StatementNode statement, ExpressionNode target,
        List<RuntimeExpressionEvaluator.EvaluatedSubscripts> place, ExpressionNode source, VBTypedValue value)
        => AtPlace(place, uses: 1, () => Assign(session, context, statement, target, source, value));

    // runs step, which evaluates target `uses` times, with the subscripts of the target evaluated once for it; failed makes step's result of the error a
    // subscript raised.
    internal T AtPlace<T>(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode target, int uses, Func<T> step,
        Func<RuntimeExecutionOutcome, T> failed)
        => EvaluatePlace(session, context, target, out var place) is { } failure ? failed(failure) : AtPlace(place, uses, step);

    /// <summary>
    /// Let-assigns <paramref name="value"/> into <paramref name="target"/>.
    /// </summary>
    /// <param name="session">The session whose symbols the target is resolved against.</param>
    /// <param name="context">The evaluation context, whose scope the target is resolved in.</param>
    /// <param name="statement">The statement doing the assigning, whose identity and location the
    /// synthetic assignment operator takes.</param>
    /// <param name="target">The variable expression being assigned into.</param>
    /// <param name="source">The expression the value came from, for the location of a coercion error. The
    /// <paramref name="target"/> itself when the value came from somewhere that is not an expression.</param>
    /// <param name="value">The value to assign, already evaluated.</param>
    public RuntimeExecutionOutcome Assign(
        IRuntimeSession session,
        RuntimeEvaluationContext context,
        StatementNode statement,
        ExpressionNode target,
        ExpressionNode source,
        VBTypedValue value)
    {
        target = TheArrayAssigned(session, context, target);
        if (IndexListsOfARecordPath(session, context, target) is { } lists)
        {
            return AssignRecordPath(session, context, statement, target, source, value, lists, isSet: false);
        }

        using var first = SubscriptsOfItsElement(session, context, target, out var failure);
        return failure is { } failed ? Failed(failed) : AssignTarget(session, context, statement, target, source, value);
    }

    /// <summary>
    /// Set-assigns <paramref name="value"/> to a member of an object, or to an element of an array a record holds (<strong>MS-VBAL §5.4.3.9</strong>):
    /// what <see cref="AssignObjectMember(IRuntimeSession, RuntimeEvaluationContext, StatementNode, ExpressionNode, ExpressionNode, VBTypedValue, bool)"/>
    /// does, the index lists of a path through records evaluated as a Let of it evaluates them.
    /// </summary>
    /// <param name="session">The session the object lives in.</param>
    /// <param name="context">The scope of the assignment.</param>
    /// <param name="statement">The statement doing the assigning.</param>
    /// <param name="target">The member access, or the index expression on one.</param>
    /// <param name="source">The expression the value came from, for the location of an error.</param>
    /// <param name="value">The value to assign, already evaluated.</param>
    public RuntimeExecutionOutcome SetMember(
        IRuntimeSession session, RuntimeEvaluationContext context, StatementNode statement, ExpressionNode target, ExpressionNode source, VBTypedValue value)
    {
        if (IndexListsOfARecordPath(session, context, target) is { } lists)
        {
            return AssignRecordPath(session, context, statement, target, source, value, lists, isSet: true);
        }

        using var first = SubscriptsOfItsElement(session, context, target, out var failure);
        return failure is { } failed ? Failed(failed) : AssignObjectMember(session, context, statement, target, source, value, isSet: true);
    }

    // the subscripts of the one element of an array a target is reached through (`a(i) = v`, `a(i).X = v`, `Set a(i).O = o`), evaluated before the target is
    // navigated: the element is the one of the array the variable holds after them (RuntimeExpressionEvaluator.EvaluateSubscriptsFirst). A path through more
    // than one element is AssignRecordPath's.
    private RuntimeExpressionEvaluator.SubscriptsEvaluatedFirst SubscriptsOfItsElement(IRuntimeSession session, RuntimeEvaluationContext context,
        ExpressionNode target, out RuntimeSemanticsEvaluationResult? failure)
    {
        var node = target;
        while (node is MemberAccessExpressionNode { Owner: { } owner })
        {
            node = owner;
        }

        failure = null;
        return node is IndexExpressionNode element
            ? expressions.EvaluateSubscriptsFirst(session, context, element.Callee, element.Arguments, default, out failure)
            : default;
    }

    // MS-VBAL §5.6.13.1: `a()`, of a variable declared as an array, is `a` as a target too. A call that returns an array is left as it is written.
    private ExpressionNode TheArrayAssigned(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode target)
    {
        var array = RuntimeExpressionEvaluator.TheArrayItself(session, context, target);
        return !ReferenceEquals(array, target) && expressions.DenotesAVariable(session, context, array) ? array : target;
    }

    private static RuntimeExecutionOutcome Failed(RuntimeSemanticsEvaluationResult failed)
        => failed.IsInternalError ? RuntimeExecutionOutcome.InternalError : RuntimeExecutionOutcome.Error(failed.ErrorInfo!);

    // MS-VBA evaluates the index lists of a target that is a path through records, `rs(i).Items(j) = v`, `r.Kids(k).Items(j) = v`, from the last back to
    // the first, each left to right, after the value and before the path is navigated: `v j i`, `v j k` (observed in Excel). MS-VBAL §5.4.3.8 does not
    // say. The path is then navigated as any other target is, each list given what it evaluated to.
    private RuntimeExecutionOutcome AssignRecordPath(
        IRuntimeSession session, RuntimeEvaluationContext context, StatementNode statement, ExpressionNode target, ExpressionNode source, VBTypedValue value,
        System.Collections.Immutable.ImmutableArray<System.Collections.Immutable.ImmutableArray<ExpressionNode>> lists, bool isSet)
    {
        if (EvaluateIndexLists(session, context, lists, out var evaluated) is { } failure)
        {
            return failure;
        }

        return expressions.WithEvaluatedSubscripts(evaluated, () => isSet
            ? AssignObjectMember(session, context, statement, target, source, value, isSet: true)
            : AssignTarget(session, context, statement, target, source, value));
    }

    // the index lists evaluated in the order above, each given to what navigates the path (RuntimeExpressionEvaluator.WithEvaluatedSubscripts).
    private RuntimeExecutionOutcome? EvaluateIndexLists(IRuntimeSession session, RuntimeEvaluationContext context,
        ImmutableArray<ImmutableArray<ExpressionNode>> lists, out List<RuntimeExpressionEvaluator.EvaluatedSubscripts> evaluated)
    {
        evaluated = new List<RuntimeExpressionEvaluator.EvaluatedSubscripts>(lists.Length);
        foreach (var list in lists)
        {
            if (expressions.EvaluateSubscripts(session, context, list, out var subscripts, out var isKnown) is { } failure)
            {
                return failure.IsInternalError ? RuntimeExecutionOutcome.InternalError : RuntimeExecutionOutcome.Error(failure.ErrorInfo!);
            }

            evaluated.Add(new(list, subscripts, isKnown));
        }

        return null;
    }

    // the index lists of a target that is an element of an array a record holds, reached from a variable through elements of arrays of records and
    // fields of records, the last list first: null for any other target, and for one written with a single list, which is evaluated where it is. A
    // target reached through an object or a Variant is a call of what it is reached through, and is evaluated as one. A target's declared types do not
    // change, so its lists are found once for each target.
    private System.Collections.Immutable.ImmutableArray<System.Collections.Immutable.ImmutableArray<ExpressionNode>>? IndexListsOfARecordPath(
        IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode target)
    {
        if (!IsWrittenWithMoreThanOneIndexList(target))
        {
            return null;
        }

        return PathOf(session, context, target) is { IsARecordPath: true } path ? path.Lists : null;
    }

    // how a target is reached, found once for each target.
    private TargetPath PathOf(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode target)
    {
        if (!_paths.TryGetValue(target, out var path))
        {
            path = FindPathOf(session, context, target);
            _paths.AddOrUpdate(target, path);
        }

        return path;
    }

    private TargetPath FindPathOf(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode target)
    {
        var lists = ImmutableArray.CreateBuilder<ImmutableArray<ExpressionNode>>();
        var root = target;
        var (isThroughVariant, isAPlace) = (false, true);
        while (true)
        {
            root = TheArrayAssigned(session, context, root);
            if (root is IndexExpressionNode index && expressions.DeclaredTypeOf(session, index.Callee, context) is (VBArrayType or VBVariantType) and var indexed)
            {
                lists.Add(index.Arguments);
                isThroughVariant |= indexed is VBVariantType;
                isAPlace &= !IndexExpressionNode.IsEmptyArgumentList(index.Arguments) && !GivesItsArgumentsToACall(session, context, index);
                root = index.Callee;
            }
            else if (root is MemberAccessExpressionNode { Owner: { } owner } && expressions.DeclaredTypeOf(session, owner, context) is VBUserDefinedType)
            {
                root = owner;
            }
            else
            {
                break;
            }
        }

        return new(lists.ToImmutable(), isThroughVariant, isAPlace && lists.Count > 0,
            lists.Count > 1 && !isThroughVariant && IsTheRootOfARecordPath(session, context, root));
    }

    // whether the arguments of an index expression are those of a function or a property that takes some, or of a member of an object, and no subscripts.
    private bool GivesItsArgumentsToACall(IRuntimeSession session, RuntimeEvaluationContext context, IndexExpressionNode index)
        => CalleeOf(session, context, index) is (VBFunctionMemberSymbol or IVBPropertyMemberSymbol) and VBTypeMemberSymbol called && OwnParameterCount(called) > 0
            || index.Callee is MemberAccessExpressionNode member && IsAMemberOfAnObject(session, context, member);

    // a variable, by its name or named through its module (`Module1.Records(i)`), or a field of the record a With block's target is (`.Kids(k)`).
    private bool IsTheRootOfARecordPath(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode node) => node switch
    {
        SimpleNameExpressionNode => expressions.BoundVariableOf(session, node, context) is not null,
        MemberAccessExpressionNode { Owner: null } => context.EnclosingWithTargetExpression is { } withTarget
            && expressions.DeclaredTypeOf(session, withTarget, context) is VBUserDefinedType,
        MemberAccessExpressionNode access => RuntimeExpressionEvaluator.IsAVariable(expressions.ResolveNamespaceQualified(session, context, access)),
        _ => false,
    };

    private static bool IsWrittenWithMoreThanOneIndexList(ExpressionNode target)
    {
        var count = 0;
        for (var node = target; node is not null;)
        {
            (node, count) = node switch
            {
                IndexExpressionNode index => (index.Callee, count + 1),
                MemberAccessExpressionNode access => (access.Owner, count),
                _ => (null, count),
            };
        }

        return count > 1;
    }

    // the index lists of the elements of arrays a target is reached through, the last list first; whether one of the arrays is what a Variant holds, if it
    // holds one; whether every list is one of subscripts (EvaluatePlace); and whether the target is a path through records (IndexListsOfARecordPath).
    private sealed record class TargetPath(ImmutableArray<ImmutableArray<ExpressionNode>> Lists, bool IsThroughVariant, bool IsAPlace, bool IsARecordPath);

    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<ExpressionNode, TargetPath> _paths = [];

    private RuntimeExecutionOutcome AssignTarget(
        IRuntimeSession session, RuntimeEvaluationContext context, StatementNode statement, ExpressionNode target, ExpressionNode source, VBTypedValue value)
        // an array that is locked is not assigned another (MS-VBA, recorded in Excel): error 10, as a ReDim of it is.
        => IsALockedArray(session, context, target, value)
            ? RuntimeExecutionOutcome.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.ThisArrayIsFixedOrTemporarilyLocked, target.SourceLocation,
                $"{target} is locked"))
            // `Module1.Count = 5` is a variable of the module, assigned as its bare name is (MS-VBAL §5.6.12): not a member of a value.
            : target is MemberAccessExpressionNode qualifiedAccess && expressions.ResolveNamespaceQualified(session, context, qualifiedAccess) is { } qualified
            ? Assign(session, context, statement, qualified, target, source, value)
            : target is MemberAccessExpressionNode memberAccess
            ? AssignField(session, context, statement, memberAccess, source, value)
            // `G() = 6`, `Left("ab", 1) = "x"`: a call of a function, given its arguments, assigned through what it returns.
            : IsACallOfAFunction(session, context, target)
            ? AssignThroughFunction(session, context, statement, target, source, value, isSet: false)
            // `Scaled(2) = 5`, `Module1.Scaled(2) = 5`: the Property Let of a module, given the target's arguments and then the value (MS-VBAL §5.4.3.8).
            : target is IndexExpressionNode indexed && IndexedPropertyOf(session, context, target, isSet: false) is { } indexedProperty
            ? AssignProperty(session, context, statement, indexedProperty, target, source, value, indexed.Arguments, isSet: false)
            : IsMemberOfObject(target) && !IsElementOfAQualifiedArray(session, context, target)
                ? AssignObjectMember(session, context, statement, target, source, value, isSet: false)
                : target is IndexExpressionNode element
                    ? AssignArrayElement(session, context, statement, element.Callee, element.Arguments, source, value, isSet: false)
                // `d!Key = 5` is `d("Key") = 5` (MS-VBAL §5.6.14).
                : target is DictionaryAccessExpressionNode dictionary
                    ? AssignDictionaryAccess(session, context, statement, dictionary, source, value, isSet: false)
                // MS-VBAL §5.4.3.8: `Me = value` is a value of the class's type, let-assigned through the default member of the object, as a variable of a class is.
                : target is InstanceExpressionNode
                    ? AssignDefaultMember(session, context, statement, target, source, value)
                    // a variable is assigned through the slot it is bound to, by the plan of its coercion, when it can be.
                    : expressions.TryAssignBound(session, target, value, context) is { } assigned
                        ? assigned.IsInternalError ? RuntimeExecutionOutcome.InternalError : RuntimeExecutionOutcome.Next
                        : TryResolveTarget(session, context, target, out var symbol)
                            ? Assign(session, context, statement, symbol!, target, source, value)
                            : RuntimeExecutionOutcome.InternalError;

    // a variable, named or named through its module, that holds an array some activation locks (ICallStackFrame.LocksArray), assigned an array. Only
    // asked when what is assigned is an array: anything else is a type mismatch, or the coercion's to say.
    private bool IsALockedArray(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode target, VBTypedValue value)
    {
        if (Held(value) is not VBArrayValue)
        {
            return false;
        }

        var symbol = SymbolNamed(session, context, target);

        // a Variant reference parameter given a variable of another type holds what that variable is declared as (MS-VBAL §5.3.1.11).
        return symbol is ITypedSymbol { ResolvedType: var own }
            && session.Symbols.Resolver.TryGetAddress(symbol, out _)
            && (session.CallStack.Current is { } frame && frame.TryGetReferencedType(symbol, out var referenced) ? referenced : own) is var declared
            && Held(declared.CreateValue(session.Symbols.Resolver.GetValue(symbol).ForReading())) is VBArrayValue array
            && RuntimeCallStack.IsLocked(session.CallStack, array);
    }

    private static VBTypedValue? Held(VBTypedValue? value)
    {
        while (value is VBVariantValue { TypedValue: var wrapped })
        {
            value = wrapped;
        }

        return value;
    }

    /// <summary>
    /// Whether <paramref name="target"/> is a call of a function, given arguments - by its name, or qualified by its module - outside the function's own body:
    /// what an assignment to it assigns through is what it returns (<see cref="AssignThroughFunction"/>). Arguments given to a function that declares none are
    /// not the call's: they index what it returns (<strong>MS-VBAL §5.6.13</strong>), so <c>GetO(1) = 5</c> assigns element 1 of what <c>GetO</c> returns.
    /// </summary>
    public bool IsACallOfAFunction(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode target)
        => CalleeOf(session, context, target) is VBFunctionMemberSymbol function && function.Uri.AbsoluteUri != context.Scope.AbsoluteUri
            && !(target is IndexExpressionNode index && RuntimeExpressionEvaluator.ReturnsToBeIndexed(function, index.Arguments));

    // what the callee of an index expression names, by its name or qualified by its module.
    private Symbol? CalleeOf(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode target) => target switch
    {
        IndexExpressionNode { Callee: SimpleNameExpressionNode name } => session.Symbols.Resolver.ResolveValue(name, ScopeKind.Local, context.Scope).Symbol,
        IndexExpressionNode { Callee: MemberAccessExpressionNode access } => expressions.ResolveNamespaceQualified(session, context, access),
        _ => null,
    };

    /// <summary>
    /// Assigns through the property a module declares that an index expression names, when its Property Let (its Property Set for a <c>Set</c>) takes
    /// arguments besides the value: the target calls it with them, then the value (MS-VBAL §5.4.3.8, §5.4.3.9). A Property Let that takes only the value
    /// leaves the arguments to what the property's Get returns.
    /// </summary>
    /// <returns>The property, to assign with <see cref="AssignProperty"/>; <see langword="null"/> when <paramref name="target"/> names none.</returns>
    internal VBTypeMemberSymbol? IndexedPropertyOf(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode target, bool isSet)
        => CalleeOf(session, context, target) is IVBPropertyMemberSymbol and VBTypeMemberSymbol property
            && AccessorOf(session, property, isSet) is { } accessor && OwnParameterCount(accessor) > 1
            ? property
            : null;

    // the accessor of the module that declares the property which an assignment invokes: for a Let or, with isSet, a Set assignment. The members of a library's
    // class, which code names alone or through the class where it is its module's base class, are on the class: the session defines none by itself.
    internal static VBTypeMemberSymbol? AccessorOf(IRuntimeSession session, VBTypeMemberSymbol property, bool isSet)
        => PropertyBinding.Bind((session.Symbols.TryGetModule(property.ParentUri, out var module) && module is VBClassModuleSymbol declaring
                && SymbolProperties.IsOfALibraryProject(declaring)
                    ? declaring.DefaultInterfaceMembers
                    : session.Symbols.MembersOf(property.ParentUri))
            .Where(candidate => candidate is IVBPropertyMemberSymbol && string.Equals(candidate.Name, property.Name, StringComparison.OrdinalIgnoreCase))
            .Prepend(property),
                isSet ? PropertyUse.SetTarget : PropertyUse.LetTarget) is (VBPropertyLetMemberSymbol or VBPropertySetMemberSymbol) and var accessor
            ? accessor
            : null;

    // `owner.Property(index) = value`: an index expression whose callee is a member access.
    private static bool IsMemberOfObject(ExpressionNode target) => target is IndexExpressionNode { Callee: MemberAccessExpressionNode };

    // `Module1.Items(1) = value` is an element of the module's array, which the bare name's element is (MS-VBAL §5.6.12): not a member of a value.
    private bool IsElementOfAQualifiedArray(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode target)
        => target is IndexExpressionNode { Callee: MemberAccessExpressionNode callee } && expressions.ResolveNamespaceQualified(session, context, callee) is not null;

    // whether a target is a call of an accessor, which an assignment to it calls with the value as its last argument (WithAccessorArgumentsFirst): a member
    // of an object, of a Variant or of the object of the enclosing With block, given arguments or none; what an object or a Variant is given arguments, its
    // default member or an element of the array it holds. A variable, an element of an array, a field of a record, what is named through its module, and a
    // function assigned through what it returns, are none. A target is of one statement, a Let or a Set, and its declared types do not change while the
    // scopes do not, so it is found once for each target.
    internal AccessorCall? AccessorCallOf(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode target, bool isSet)
    {
        if (target is not (MemberAccessExpressionNode or IndexExpressionNode))
        {
            return null;
        }

        var scopes = session.Symbols.Scopes;
        if (!_accessorCalls.TryGetValue(target, out var call) || !ReferenceEquals(call.Scopes, scopes))
        {
            call = FindAccessorCall(session, context, scopes, target, isSet);
            _accessorCalls.AddOrUpdate(target, call);
        }

        return call.IsCall ? call : null;
    }

    private AccessorCall FindAccessorCall(
        IRuntimeSession session, RuntimeEvaluationContext context, ScopeTree scopes, ExpressionNode target, bool isSet)
    {
        var (isCall, owner, arguments) = target switch
        {
            IndexExpressionNode { Callee: MemberAccessExpressionNode member } index
                => (IsAMemberOfAnObject(session, context, member), member.Owner, index.Arguments),
            IndexExpressionNode index
                => (!IsACallOfAFunction(session, context, target) && IsAnObject(session, context, index.Callee), index.Callee, index.Arguments),
            MemberAccessExpressionNode member => (IsAMemberOfAnObject(session, context, member), member.Owner, ImmutableArray<ExpressionNode>.Empty),
            _ => (false, null, ImmutableArray<ExpressionNode>.Empty),
        };

        var (named, parameters, isLateBound) = isCall ? CalledBy(session, context, target, isSet) : (null, [], false);
        return new AccessorCall(scopes, isCall, owner, arguments, named, parameters, isLateBound);
    }

    // what the index of a target is given to, asked in the order the assignment asks it (AssignTarget): the property the target names by its bare name, when
    // it takes the arguments; the member it names, reached late or of the class its owner is declared as; and, when neither takes any, the default member of
    // the class what is indexed is declared as (MS-VBAL §5.6.13), or of whatever object an Object holds, which is called late. What a Variant holds can be an
    // array, which nothing tells before the Variant is evaluated. For a property that has no such accessor, the index is taken to be its Property Get's, but
    // in its own body, where its name is its result. The member is the one of the owner's class, when it is given the arguments, or when there are none.
    private (VBTypeMemberSymbol? Member, ImmutableArray<VBParameterSymbol> Parameters, bool IsLateBound) CalledBy(
        IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode target, bool isSet)
    {
        var named = IndexedPropertyOf(session, context, target, isSet) is { } property ? AccessorOf(session, property, isSet)
            : CalleeOf(session, context, target) is VBPropertyGetMemberSymbol get && get.Uri.AbsoluteUri != context.Scope.AbsoluteUri ? get
            : null;
        if (IndexParametersOf(named) is { IsEmpty: false } own)
        {
            return (null, own, false);
        }

        if (expressions.IsALateBoundMember(session, target, context))
        {
            return (null, [], true);
        }

        var use = isSet ? PropertyUse.SetTarget : PropertyUse.LetTarget;
        if (target is not IndexExpressionNode { Callee: var callee })
        {
            return (target is MemberAccessExpressionNode whole ? expressions.MemberOfTheObject(session, context, whole, use) : null, [], false);
        }

        if (callee is MemberAccessExpressionNode access && expressions.MemberOfTheObject(session, context, access, use) is { } member
            && IndexParametersOf(member) is { IsEmpty: false } ofTheMember)
        {
            return (member, ofTheMember, false);
        }

        return expressions.ClassOf(session, context, callee) is { } indexedClass
            ? (null, Execution.ObjectDefaultMember.Of(indexedClass, Assigned(isSet))?.Name is { } name
                ? IndexParametersOf(RuntimeExpressionEvaluator.MemberOf(session, context, indexedClass, name, use)) : [], false)
            : (null, [], expressions.DeclaredTypeOf(session, callee, context) is VBObjectType);
    }

    // the parameters of a member the index of a target is given to: the ones before the value's of a Property Let or a Property Set, all of any other's.
    private static ImmutableArray<VBParameterSymbol> IndexParametersOf(VBTypeMemberSymbol? member)
    {
        if (member is not (VBProcedureMemberSymbol or VBReturningMemberSymbol))
        {
            return [];
        }

        var parameters = MemberParameters.WithoutMe(MemberParameters.Of(member));
        return member is VBPropertyLetMemberSymbol or VBPropertySetMemberSymbol && !parameters.IsEmpty ? parameters.RemoveAt(parameters.Length - 1) : parameters;
    }

    private bool IsAMemberOfAnObject(IRuntimeSession session, RuntimeEvaluationContext context, MemberAccessExpressionNode member)
        => expressions.ResolveNamespaceQualified(session, context, member) is null
            && (member.Owner ?? context.EnclosingWithTargetExpression) is { } owner && IsAnObject(session, context, owner);

    // an expression declared as a class, Object or Variant: what it is given is an object's, or what the Variant holds.
    private bool IsAnObject(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode expression)
        => expressions.DeclaredTypeOf(session, expression, context) is VBClassType or VBObjectType or VBVariantType;

    // MS-VBAL §5.4.3.8: whether the target is where the value let to it is stored: a variable, an element of an array, a field of a record, or the result of
    // the running function or Property Get. A member of an object is not, and nor is a property named alone: a Let of one is the call of its accessor.
    internal bool IsAssignedInPlace(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode target)
        => AccessorCallOf(session, context, target, isSet: false) is null
            && (expressions.DenotesAVariable(session, context, target)
                || SymbolNamed(session, context, target) is { } named && ResultFrameOf(session, context, named) is not null);

    // what a target that is a name, or a name qualified by its module, names.
    private Symbol? SymbolNamed(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode target) => target switch
    {
        SimpleNameExpressionNode name => session.Symbols.Resolver.ResolveValue(name, ScopeKind.Local, context.Scope).Symbol,
        MemberAccessExpressionNode access => expressions.ResolveNamespaceQualified(session, context, access),
        _ => null,
    };

    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<ExpressionNode, AccessorCall> _accessorCalls = [];

    /// <summary>
    /// Assigns <paramref name="value"/> to an element of an array: <c>a(1, 2) = value</c>, or <c>owner.Items(1) = value</c> when the
    /// array is what a variable of an object holds (<strong>MS-VBAL §5.4.3.8</strong>, <strong>§5.4.3.9</strong>).
    /// </summary>
    /// <remarks>
    /// The value is Let-coerced to the element type of the array - Set-coerced for a <c>Set</c> assignment, which also lets go of the
    /// object the element held and takes a reference to the one it is given. A subscript outside the bounds of the array is
    /// error 9.
    /// <para>
    /// What is indexed can be an object instead, whose default member the arguments are given to: <c>c(1) = value</c> assigns <c>c.Item(1)</c>, as a
    /// read of it reads it (<strong>MS-VBAL §5.6.13</strong>).
    /// </para>
    /// </remarks>
    /// <param name="session">The session the array lives in.</param>
    /// <param name="context">The scope of the assignment.</param>
    /// <param name="statement">The statement doing the assigning.</param>
    /// <param name="arrayExpression">The expression the array is the value of: the callee of the index expression.</param>
    /// <param name="subscripts">The subscript expressions, one for each dimension.</param>
    /// <param name="source">The expression the value came from, for the location of an error.</param>
    /// <param name="value">The value to assign, already evaluated.</param>
    /// <param name="isSet">Whether it is a <c>Set</c> assignment.</param>
    public RuntimeExecutionOutcome AssignArrayElement(
        IRuntimeSession session, RuntimeEvaluationContext context, StatementNode statement, ExpressionNode arrayExpression,
        System.Collections.Immutable.ImmutableArray<ExpressionNode> subscripts, ExpressionNode source, VBTypedValue value, bool isSet)
    {
        using var first = expressions.EvaluateSubscriptsFirst(session, context, arrayExpression, subscripts, default, out var failure);
        if (failure is { } failed)
        {
            return Failed(failed);
        }

        var evaluated = expressions.EvaluateIndexed(session, arrayExpression, context);
        expressions.SettleAccessorArguments(session);
        if (!evaluated.IsSuccess)
        {
            return evaluated.IsInternalError ? RuntimeExecutionOutcome.InternalError : RuntimeExecutionOutcome.Error(evaluated.ErrorInfo!);
        }

        return AssignElementOf(session, context, statement, evaluated.Result, arrayExpression, subscripts, source, value, isSet);
    }

    /// <summary>
    /// Assigns <paramref name="value"/> through a dictionary access, <c>d!Key = value</c>: the default member of the object is assigned, given the name
    /// after the bang as its argument, as <c>d("Key") = value</c> does (<strong>MS-VBAL §5.6.14</strong>).
    /// </summary>
    /// <remarks>
    /// As when it is read: a value that isn't an object is error 424, <c>Nothing</c> is error 91, and an object with no default member to assign is error 438.
    /// </remarks>
    /// <param name="session">The session the object lives in.</param>
    /// <param name="context">The scope of the assignment, and the object of the <c>With</c> block an access written with no owner is of.</param>
    /// <param name="statement">The statement doing the assigning.</param>
    /// <param name="target">The dictionary access being assigned.</param>
    /// <param name="source">The expression the value came from, for the location of an error.</param>
    /// <param name="value">The value to assign, already evaluated.</param>
    /// <param name="isSet">Whether it is a <c>Set</c> assignment.</param>
    public RuntimeExecutionOutcome AssignDictionaryAccess(
        IRuntimeSession session, RuntimeEvaluationContext context, StatementNode statement, DictionaryAccessExpressionNode target, ExpressionNode source,
        VBTypedValue value, bool isSet)
    {
        var held = context.EnclosingWithTarget;
        if (target.Owner is { } owner)
        {
            var evaluated = expressions.EvaluateIndexed(session, owner, context);
            expressions.SettleAccessorArguments(session);
            if (!evaluated.IsSuccess)
            {
                return Failed(evaluated);
            }

            held = evaluated.Result;
        }

        while (held is VBVariantValue { TypedValue: { } wrapped })
        {
            held = wrapped;
        }

        if (held is not VBObjectValue accessed)
        {
            // what is not known is not judged.
            return held is { IsIndeterminate: false }
                ? RuntimeExecutionOutcome.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.ObjectRequired, target.SourceLocation,
                    "A dictionary access is a call of the default member of an object."))
                : RuntimeExecutionOutcome.InternalError;
        }

        var assumedBefore = expressions.AssumedSoFar;
        var outcome = AssignThroughDefaultMember(session, context, statement, target.Owner ?? context.EnclosingWithTargetExpression ?? target,
            expressions.AccessedNameOf(target), accessed, source, value, isSet);
        return ObservedAccess(session, context, target, target.Owner, accessed, memberName: null, assumedBefore, outcome,
            MemberAccessOperationSemanticFlags.Implicit | MemberAccessOperationSemanticFlags.DefaultMember | MemberAccessOperationSemanticFlags.DictionaryAccess);
    }

    // the array is in hand - what the callee evaluated to, or the field of a record already evaluated - and is assigned an element in place.
    private RuntimeExecutionOutcome AssignElementOf(
        IRuntimeSession session, RuntimeEvaluationContext context, StatementNode statement, VBTypedValue? held, ExpressionNode arrayExpression,
        System.Collections.Immutable.ImmutableArray<ExpressionNode> subscripts, ExpressionNode source, VBTypedValue value, bool isSet)
    {
        while (held is VBVariantValue { TypedValue: { } wrapped })
        {
            held = wrapped;
        }

        // an object that is indexed is a call of its default member, and so is one that is assigned: `c(1) = 5` is `c.Item(1) = 5`. The access is the
        // code's, an implicit one given the argument list, stated where the code writes it, as a read of `c(1)` is.
        if (held is VBObjectValue indexed)
        {
            var assumedBefore = expressions.AssumedSoFar;
            var outcome = AssignThroughDefaultMember(session, context, statement, arrayExpression, subscripts, indexed, source, value, isSet);
            return ObservedAccess(session, context, ElementOf(statement, arrayExpression, subscripts), arrayExpression, indexed, memberName: null,
                assumedBefore, outcome, MemberAccessOperationSemanticFlags.Implicit | MemberAccessOperationSemanticFlags.DefaultMember
                    | MemberAccessOperationSemanticFlags.ArgumentList);
        }

        if (held is not VBArrayValue array)
        {
            // what is not known is not judged; what is known not to be an array or an object has nothing to assign an element of.
            return held is { IsIndeterminate: false }
                ? RuntimeExecutionOutcome.Error(RuntimeExpressionEvaluator.NothingToIndex(arrayExpression, held))
                : RuntimeExecutionOutcome.InternalError;
        }

        if (expressions.EvaluateSubscripts(session, context, subscripts, out var indices, out var indicesKnown) is { } failure)
        {
            return failure.IsInternalError ? RuntimeExecutionOutcome.InternalError : RuntimeExecutionOutcome.Error(failure.ErrorInfo!);
        }

        // a subscript outside the bounds is error 9 - unless it, or the array, is not known: the error is not known to happen, and there is
        // no element to assign. A fixed-size array's bounds are its declaration's, known whatever it holds. An element held as bytes keeps no cell, and is of
        // the array's element type: its subscripts are checked without making one.
        var bytes = array.ElementEncoding != RecordFieldEncoding.None;
        var elementCell = indicesKnown && !bytes ? array.GetElementHandle(indices) : null;
        var isElement = elementCell is not null || indicesKnown && bytes && array.IndexOf(indices) >= 0;
        if (indicesKnown && !isElement && (!array.IsIndeterminate || array is VBFixedSizeArrayValue { IsInitialized: true }))
        {
            return RuntimeExecutionOutcome.Error(VBRuntimeErrorInfo.For(
                VBRuntimeErrorId.SubscriptOutOfRange, arrayExpression.SourceLocation, string.Join(", ", indices)));
        }

        // an element of a param array given a variable is the variable, assigned as it is declared (MS-VBAL §5.3.1.5; VariantReferenceBindingHandle).
        var elementType = VariantReferenceBindingHandle.DeclaredTypeOf(elementCell, array.ItemType);

        if (isElement && elementType is VBArrayType && RefusalOfAWholeArray(array[indices], value, isSet) is { } refusal)
        {
            return RuntimeExecutionOutcome.Error(VBRuntimeErrorInfo.For(refusal, arrayExpression.SourceLocation, elementType.Name));
        }

        // MS-VBAL §5.4.3.8: a value let to an element of a class or Object is let to the default property of the object the element holds. When the element is
        // not known, because a subscript or the array is not, neither is its object or what that object's default property is given, and nothing is assigned.
        if (!isSet && elementType is VBClassType or VBObjectType)
        {
            return isElement
                ? AssignDefaultMemberOfHeld(session, context, statement, ElementOf(statement, arrayExpression, subscripts), elementType,
                    expressions.ReadElement(session, context, array, arrayExpression, indices), source, value)
                : RuntimeExecutionOutcome.Next;
        }
        if (isSet)
        {
            if (expressions.SetCoercion is not { } setCoercion)
            {
                return RuntimeExecutionOutcome.InternalError;
            }

            var setResult = setCoercion.EvaluateSetCoercion(session, source, value, elementType);
            if (!setResult.IsSuccess)
            {
                return RuntimeExecutionOutcome.Error(setResult.ErrorInfo!);
            }

            if (!isElement)
            {
                // which element is assigned is not known: each could now hold the object, or what it held.
                if (!indicesKnown)
                {
                    array.ForgetElements();
                }

                return RuntimeExecutionOutcome.Next;
            }

            StoreElement(session, array, indices, setResult.Result!);
            return RuntimeExecutionOutcome.Next;
        }

        // a record let to an element of its type that holds one is the element's record let the record itself, which takes a copy of it.
        if (isElement && expressions.LetsRecordUncoerced(value, elementType, out var record) && TryLetElementRecord(session, array, indices, record))
        {
            return RuntimeExecutionOutcome.Next;
        }

        var frame = new LetCoercionStackFrame(source.Identity, InputIndex.CoercionSourceValue, value, new VBTypeDescValue(elementType), ConversionSite.Assignment);
        var coerced = coercions.EvaluateLetCoercionSemantics(session.Symbols.Resolver, source, frame);
        if (!coerced.IsApplicable)
        {
            return RuntimeExecutionOutcome.InternalError;
        }

        if (!coerced.IsSuccess)
        {
            // an array of another element type, assigned to an array of the caller's.
            return RuntimeExecutionOutcome.Error(elementType is VBArrayType && coerced.ErrorInfo!.ErrorId == (int)VBRuntimeErrorId.TypeMismatch
                ? VBRuntimeErrorInfo.For(VBRuntimeErrorId.VariableUsesAutomationTypeNotSupported, arrayExpression.SourceLocation, elementType.Name)
                : coerced.ErrorInfo!);
        }

        if (!isElement)
        {
            // which element is assigned is not known: each could now hold the value, or what it held - the same, if it held the value already.
            if (!indicesKnown)
            {
                array.ForgetElements(coerced.Result!.IsIndeterminate ? null : coerced.Result.RuntimeValue);
            }

            return RuntimeExecutionOutcome.Next;
        }

        StoreElement(session, array, indices, coerced.Result!);
        return RuntimeExecutionOutcome.Next;
    }

    // the error of an assignment to an element of a param array that is held, an array of the caller's: a Set is a type mismatch, and a value that is no
    // array, nor a Variant that holds one, error 458 (MS-VBA, observed in Excel). An array with fixed bounds is not replaced: 458 too (RD-VBAL §5.3.1.11).
    private static VBRuntimeErrorId? RefusalOfAWholeArray(VBTypedValue? held, VBTypedValue value, bool isSet)
    {
        if (isSet)
        {
            return VBRuntimeErrorId.TypeMismatch;
        }

        var hasFixedBounds = held is not null && RuntimeExpressionEvaluator.UnwrappedOwner(held) is VBFixedSizeArrayValue;
        var isNoArray = !value.IsIndeterminate && RuntimeExpressionEvaluator.UnwrappedOwner(value) is not VBArrayValue;
        return hasFixedBounds || isNoArray ? VBRuntimeErrorId.VariableUsesAutomationTypeNotSupported : null;
    }

    // the record of an element let a record in place, what it holds counted as StoreElement counts it: false when the element holds no record to let.
    private static bool TryLetElementRecord(IRuntimeSession session, VBArrayValue array, int[] indices, VBUserDefinedTypeValue record)
    {
        var cell = array.GetElementHandle(indices)!;
        if (!cell.BindingCapabilities.HasFlag(BindingCapabilities.SetValue))
        {
            return false;
        }

        var before = ObjectReferences.HeldIn(session, cell);
        if (!SymbolAddressTable.TryLetRecordInPlace(cell, record))
        {
            return false;
        }

        ObjectReferences.Rebind(session, cell, before);
        return true;
    }

    // An element is written where it is: its cell is the storage, and the one the objects it holds are held by, which is what
    // lets them be released when the element is assigned again (ObjectReferences) - whether it is Set to an object, or Let a
    // Variant, an array or a record that holds some. Only a cell that cannot be written - the inert one an element of a class,
    // user-defined type or Object type starts with - is given a binding that can. An array or a record is stored boxed, as a
    // variable stores one.
    internal static IBindingHandle StoreElement(IRuntimeSession session, VBArrayValue array, int[] indices, VBTypedValue source)
    {
        var cell = array.GetElementHandle(indices)!;
        var before = ObjectReferences.HeldIn(session, cell);
        if (cell.BindingCapabilities.HasFlag(BindingCapabilities.SetValue))
        {
            // a record let to an element that holds one is written where the element's record is: a field given by reference is the field.
            if (!SymbolAddressTable.TryLetRecordInPlace(cell, source))
            {
                cell.Store(session.Symbols.Resolver, ObjectReferences.Boxed(source), !source.IsIndeterminate);
            }

            ObjectReferences.Rebind(session, cell, before);
            return cell;
        }

        array.TrySetElement(BindingKnowledge.NewCell(ObjectReferences.Boxed(source), !source.IsIndeterminate), indices);
        var stored = array.GetElementHandle(indices)!;
        ObjectReferences.Rebind(session, stored, before);
        return stored;
    }

    /// <summary>
    /// Assigns <paramref name="value"/> to a member of an object (<strong>MS-VBAL §5.4.3.8</strong>, <strong>§5.4.3.9</strong>):
    /// a public variable of its class, which is its storage, or a property, which the assignment invokes - its
    /// <c>Property Let</c>, or its <c>Property Set</c> in a <c>Set</c> assignment.
    /// </summary>
    /// <remarks>
    /// The target is <c>owner.Member</c>, or <c>owner.Member(index, ...)</c> for a property that is indexed. The member is
    /// looked up the way a read of it would be: through the interface the owner is declared as, when it is declared as
    /// one the object's class implements (<strong>§5.3.1.9</strong>). A <c>Set</c> of a variable also lets go of the
    /// object it held and takes a reference to the one it is given, and attaches the handlers of a <c>WithEvents</c>
    /// variable to it, as a <c>Set</c> of a variable of the code's own does.
    /// <para>
    /// An index on a public variable is an element of the array it holds, <c>owner.Items(1) = value</c>
    /// (<see cref="AssignArrayElement"/>).
    /// </para>
    /// </remarks>
    /// <param name="session">The session the object lives in.</param>
    /// <param name="context">The scope of the assignment.</param>
    /// <param name="statement">The statement doing the assigning.</param>
    /// <param name="target">The member access, or the index expression on one.</param>
    /// <param name="source">The expression the value came from, for the location of an error.</param>
    /// <param name="value">The value to assign, already evaluated.</param>
    /// <param name="isSet">Whether it is a <c>Set</c> assignment.</param>
    public RuntimeExecutionOutcome AssignObjectMember(
        IRuntimeSession session, RuntimeEvaluationContext context, StatementNode statement, ExpressionNode target,
        ExpressionNode source, VBTypedValue value, bool isSet)
    {
        var (memberAccess, indexArguments) = target switch
        {
            MemberAccessExpressionNode access => (access, []),
            IndexExpressionNode { Callee: MemberAccessExpressionNode access } index => (access, index.Arguments),
            _ => (null, System.Collections.Immutable.ImmutableArray<ExpressionNode>.Empty),
        };

        if (memberAccess is null)
        {
            return RuntimeExecutionOutcome.InternalError;
        }

        if (!TryEvaluateOwner(session, context, memberAccess, out var owner, out var failure))
        {
            return failure;
        }

        return owner switch
        {
            VBObjectValue objectOwner => AssignObjectMember(session, context, statement, memberAccess, indexArguments, objectOwner, source, value, isSet),
            VBUserDefinedTypeValue record when isSet && indexArguments.IsEmpty => SetField(session, memberAccess, record, source, value),
            // `r.Values(1) = value`: an element of the array a field of the record holds, which is written where it is.
            VBUserDefinedTypeValue record when !indexArguments.IsEmpty && record[memberAccess.Member.IdentifierName] is { } field
                => AssignElementOf(session, context, statement, field, memberAccess, indexArguments, source, value, isSet),
            VBUserDefinedTypeValue => RuntimeExecutionOutcome.InternalError,
            // a Variant that holds neither an object nor a record - an array, a number - has no member to assign, indexed or Set: 424 (MS-VBA, observed in
            // Excel), as AssignField raises for `v.Foo = 1`.
            _ => RuntimeExecutionOutcome.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.ObjectRequired, memberAccess.SourceLocation,
                memberAccess.Member.IdentifierName)),
        };
    }

    // how an assignment reaches the default member it assigns: on a late-bound object, what answers to DISPID_VALUE for a Let, or for a Set.
    private static RDCore.External.Automation.AutomationInvocation Assigned(bool isSet)
        => isSet ? RDCore.External.Automation.AutomationInvocation.Set : RDCore.External.Automation.AutomationInvocation.Let;

    // `c(1) = value`, `Set c(1) = value`: the arguments are given to the default member of the object what is indexed is the value of (MS-VBAL §5.6.13), and
    // the assignment is the default member's, as `c.Item(1) = value` is. An object that is Nothing is error 91, one of a class with no default member 438. A
    // late-bound object's default member is whatever answers to DISPID_VALUE.
    private RuntimeExecutionOutcome AssignThroughDefaultMember(
        IRuntimeSession session, RuntimeEvaluationContext context, StatementNode statement, ExpressionNode indexed,
        System.Collections.Immutable.ImmutableArray<ExpressionNode> arguments, VBObjectValue owner, ExpressionNode source, VBTypedValue value, bool isSet)
    {
        if (owner.IsNothing())
        {
            return RuntimeExecutionOutcome.Error(VBRuntimeErrorInfo.For(
                VBRuntimeErrorId.ObjectVariableOrWithBlockVariableNotSet, indexed.SourceLocation, Exceptions.VBMemberAccess_ObjectVariableNotSet_Verbose));
        }

        var name = session.Symbols.TryGetInstance(owner.Value, out var instance)
            ? Execution.ObjectDefaultMember.Of(instance.ClassModule, Assigned(isSet))?.Name
            : null;
        if (name is null)
        {
            return RuntimeExecutionOutcome.Error(VBRuntimeErrorInfo.For(
                VBRuntimeErrorId.ObjectDoesntSupportThisPropertyOrMethod, indexed.SourceLocation, Exceptions.VBMemberAssignment_NotAssignable_Verbose));
        }

        return AssignMemberOf(session, context, statement, DefaultMemberAccess(indexed, name), arguments, owner, source, value, isSet, throughDefaultMember: true);
    }

    // MS-VBAL §5.4.3.9 with a <member-access-expression> target whose owner is a UDT: the field is Set-coerced to its declared type and holds the
    // object. Like Let (AssignField) the field lives on the value, and not in storage of its own, so the object the field held is let go of
    // through the field's cell.
    private RuntimeExecutionOutcome SetField(
        IRuntimeSession session, MemberAccessExpressionNode memberAccess, VBUserDefinedTypeValue record, ExpressionNode source, VBTypedValue value)
    {
        var name = memberAccess.Member.IdentifierName;
        if (record.Fields.FirstOrDefault(field => field.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is not { ResolvedType: { } fieldType } declared
            || record.GetFieldHandle(declared.Name) is not { } handle
            || expressions.SetCoercion is not { } setCoercion)
        {
            return RuntimeExecutionOutcome.InternalError;
        }

        var setResult = setCoercion.EvaluateSetCoercion(session, source, value, fieldType);
        if (!setResult.IsSuccess)
        {
            return RuntimeExecutionOutcome.Error(setResult.ErrorInfo!);
        }

        // a Variant field is not read from its cell: the record holds the value, so the field is replaced by a Variant that holds the object, as a Let of it is.
        if (fieldType is VBVariantType)
        {
            var index = record.Fields.IndexOf(declared);
            var held = ObjectReferences.HeldInField(record, index);
            var assigned = setResult.Result is VBVariantValue variant ? variant : new VBVariantValue(setResult.Result!);
            if (!record.TryLetFieldAt(index, assigned))
            {
                return RuntimeExecutionOutcome.InternalError;
            }

            ObjectReferences.RebindField(session, record, index, held);
            return RuntimeExecutionOutcome.Next;
        }

        var before = ObjectReferences.HeldIn(session, handle);
        handle.Store(session.Symbols.Resolver, setResult.Result!);
        ObjectReferences.Rebind(session, handle, before);
        return RuntimeExecutionOutcome.Next;
    }

    private RuntimeExecutionOutcome AssignObjectMember(
        IRuntimeSession session, RuntimeEvaluationContext context, StatementNode statement, MemberAccessExpressionNode memberAccess,
        System.Collections.Immutable.ImmutableArray<ExpressionNode> indexArguments, VBObjectValue owner, ExpressionNode source,
        VBTypedValue value, bool isSet, MemberAccessOperationSemanticFlags kind = MemberAccessOperationSemanticFlags.Explicit)
    {
        var assumedBefore = expressions.AssumedSoFar;
        var outcome = AssignMemberOf(session, context, statement, memberAccess, indexArguments, owner, source, value, isSet);
        var given = !indexArguments.IsDefaultOrEmpty && TakesArguments(session, context, owner, memberAccess)
            ? MemberAccessOperationSemanticFlags.ArgumentList
            : 0;
        return ObservedAccess(session, context, memberAccess, owner, assumedBefore, outcome, kind | given);
    }

    // whether the member of that name takes the arguments an assignment's target writes for it: the member that reads it (a Property Get, a Function)
    // declares parameters, or, where none reads it, the one that assigns it declares some besides the value. A public variable is indexed by them instead,
    // and a Property Get that declares none returns what they apply to.
    private static bool TakesArguments(IRuntimeSession session, RuntimeEvaluationContext context, VBObjectValue owner, MemberAccessExpressionNode memberAccess)
    {
        if (ClassReached(session, context, owner, memberAccess) is not { } classModule)
        {
            return false;
        }

        var name = memberAccess.Member.IdentifierName;
        var named = classModule.DefaultInterfaceMembers.Where(member => string.Equals(member.Name, name, StringComparison.OrdinalIgnoreCase)).ToArray();
        return PropertyBinding.Bind(named, PropertyUse.Read) switch
        {
            (VBPropertyGetMemberSymbol or VBFunctionMemberSymbol) and var reader => OwnParameterCount(reader) > 0,
            (VBPropertyLetMemberSymbol or VBPropertySetMemberSymbol) and var writer => OwnParameterCount(writer) > 1,
            _ => false,
        };
    }

    private static int OwnParameterCount(VBTypeMemberSymbol member) => MemberParameters.Of(member).Count(parameter => !parameter.IsImplicitMe);

    // the member of an object or of a record that an assignment writes is a member the code accesses, and is stated as one (MemberAccessFact): one the code
    // names is explicit, and the default member that takes a value assigned to the object itself (`h = 5`) is implicit.
    private RuntimeExecutionOutcome ObservedAccess(
        IRuntimeSession session, RuntimeEvaluationContext context, MemberAccessExpressionNode memberAccess, VBTypedValue owner, long assumedBefore,
        RuntimeExecutionOutcome outcome, MemberAccessOperationSemanticFlags kind = MemberAccessOperationSemanticFlags.Explicit)
        => ObservedAccess(session, context, memberAccess, memberAccess.Owner, owner, memberAccess.Member.IdentifierName, assumedBefore, outcome, kind);

    // the access stated at the expression the code writes for it, of the object ownerExpression evaluated to: a member the code does not name is the default
    // member of the object.
    private RuntimeExecutionOutcome ObservedAccess(
        IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode access, ExpressionNode? ownerExpression, VBTypedValue owner, string? memberName,
        long assumedBefore, RuntimeExecutionOutcome outcome, MemberAccessOperationSemanticFlags kind)
    {
        if (expressions.Observation is not null)
        {
            // what the access raises is that there is no object, or no such member on it: the error of the conversion of the value, or of the Property Let that
            // is invoked, is not the access's, and is a fact of its own.
            var result = outcome switch
            {
                { Kind: RuntimeExecutionOutcomeKind.Error, ErrorInfo: { ErrorId: (int)VBRuntimeErrorId.ObjectVariableOrWithBlockVariableNotSet
                    or (int)VBRuntimeErrorId.ObjectDoesntSupportThisPropertyOrMethod } error } => RuntimeSemanticsEvaluationResult.Error(error),
                { Kind: RuntimeExecutionOutcomeKind.InternalError } => RuntimeSemanticsEvaluationResult.InternalError(),
                _ => RuntimeSemanticsEvaluationResult.Success(VBVoidValue.Void),
            };

            expressions.ObserveMemberAccess(session, context, access, Tokens.MemberAccess, ownerExpression, owner, memberName, kind, assumedBefore, result);
        }

        return outcome;
    }

    private RuntimeExecutionOutcome AssignMemberOf(
        IRuntimeSession session, RuntimeEvaluationContext context, StatementNode statement, MemberAccessExpressionNode memberAccess,
        System.Collections.Immutable.ImmutableArray<ExpressionNode> indexArguments, VBObjectValue owner, ExpressionNode source,
        VBTypedValue value, bool isSet, bool throughDefaultMember = false)
    {
        // an object variable that holds no object has no member to assign: error 91.
        if (owner.IsNothing())
        {
            return RuntimeExecutionOutcome.Error(VBRuntimeErrorInfo.For(
                VBRuntimeErrorId.ObjectVariableOrWithBlockVariableNotSet, memberAccess.SourceLocation, Exceptions.VBMemberAccess_ObjectVariableNotSet_Verbose));
        }

        if (expressions.ResolveAssignableMember(session, context, memberAccess, owner, isSet) is not { } member)
        {
            if (DispatchedClassOf(session, context, memberAccess, owner) is { } dispatched)
            {
                return AssignThroughDispatch(session, context, statement, memberAccess, indexArguments, owner, dispatched, source, value, isSet, throughDefaultMember);
            }

            // MS-VBAL §5.4.3.8, §5.4.3.9: a function of the object, or a Property Get that declares no parameter (given arguments that index what it
            // returns, or let a value when it is declared a class, Object or Variant), is called, and what it returns is assigned through its default
            // member: error 424 when it is no object (MS-VBA, Excel-verified: `c(1) = 5` of a Collection holding a number, `Set c.Item(1) = …`, `o.V = 5`
            // of a Variant function of a class).
            if (IsCalledToBeAssignedThrough(session, context, owner, memberAccess, indexArguments, isSet))
            {
                if (!indexArguments.IsEmpty && ParameterlessReaderOf(session, context, owner, memberAccess) is { } reader)
                {
                    return AssignThroughWhatItReturns(session, context, statement, memberAccess, reader, indexArguments, owner, source, value, isSet);
                }

                var call = indexArguments.IsEmpty ? null : CallOf(memberAccess, indexArguments);
                var returned = expressions.EvaluateMemberOf(session, context, memberAccess, call, owner);

                // what a Property Get reached late returned has the errors of CallByName's VbLet, and not a function's (MS-VBA, observed in Excel).
                if (!isSet && returned is { IsSuccess: true, Result: { } result }
                    && Execution.ObjectDefaultMember.LetErrorThrough(result) is { } refused
                    && GetOfALateBoundLet(session, context, owner, memberAccess, indexArguments) is not null)
                {
                    return RuntimeExecutionOutcome.Error(VBRuntimeErrorInfo.For(refused, memberAccess.SourceLocation,
                        string.Format(Exceptions.VBMemberAssignment_ReadOnlyProperty_Verbose, memberAccess.Member.IdentifierName)));
                }

                return AssignThroughReturned(session, context, statement, (ExpressionNode?)call ?? memberAccess, returned, source, value, isSet);
            }

            // a property that has only the other assignment's accessor is error 450, and 424 for a Set of what is not an object. One the object can read and
            // not assign - a Property Get, and no Property Let or Set - is error 451 for a Let of one that returns no object, and 450 for a Set. No member of
            // the name at all is 438 (MS-VBA, Excel-verified).
            var name = memberAccess.Member.IdentifierName;
            if (HasOnlyTheOtherAssignmentAccessor(session, context, owner, memberAccess, isSet))
            {
                return RuntimeExecutionOutcome.Error(isSet && Held(value) is not VBObjectValue
                    ? VBRuntimeErrorInfo.For(VBRuntimeErrorId.ObjectRequired, memberAccess.SourceLocation,
                        string.Format(Exceptions.VBMemberAssignment_SetOfNoObject_Verbose, name))
                    : VBRuntimeErrorInfo.For(VBRuntimeErrorId.WrongNumberOfArgumentsOrInvalidPropertyAssignment, memberAccess.SourceLocation,
                        string.Format(Exceptions.VBMemberAssignment_OtherAccessorOnly_Verbose, name)));
            }

            // late-bound, the Property Get runs before the 451, and what it raises is the statement's error (MS-VBA, observed in Excel: the Get runs).
            if (!isSet && GetOfALateBoundLet(session, context, owner, memberAccess, indexArguments) is { } get
                && expressions.InvokeOn(session, context, owner, get, indexArguments, RuntimeExpressionEvaluator.ReachedThrough(memberAccess, context))
                    is { IsSuccess: false } failed)
            {
                return Failed(failed);
            }

            return RuntimeExecutionOutcome.Error(
                isSet && HasPropertyGet(session, context, owner, memberAccess, returningAValueOnly: false)
                    ? VBRuntimeErrorInfo.For(VBRuntimeErrorId.WrongNumberOfArgumentsOrInvalidPropertyAssignment, memberAccess.SourceLocation,
                        string.Format(Exceptions.VBMemberAssignment_ReadOnlyProperty_Verbose, name))
                : !isSet && HasPropertyGet(session, context, owner, memberAccess, returningAValueOnly: true)
                    ? VBRuntimeErrorInfo.For(VBRuntimeErrorId.PropertyLetNotDefinedPropertyGetDidNotReturnObject, memberAccess.SourceLocation,
                        string.Format(Exceptions.VBMemberAssignment_ReadOnlyProperty_Verbose, name))
                : VBRuntimeErrorInfo.For(VBRuntimeErrorId.ObjectDoesntSupportThisPropertyOrMethod, memberAccess.SourceLocation,
                    Exceptions.VBMemberAssignment_NotAssignable_Verbose));
        }

        if (member.Accessor is { } accessor)
        {
            var invocation = expressions.InvokeAssignment(session, context, accessor, member.Receiver!, indexArguments, value, source, isSet,
                memberAccess.Owner ?? context.EnclosingWithTargetExpression);
            return invocation.IsSuccess ? RuntimeExecutionOutcome.Next
                : invocation.IsInternalError ? RuntimeExecutionOutcome.InternalError
                : RuntimeExecutionOutcome.Error(invocation.ErrorInfo!);
        }

        if (member.Field is null || member.Instance is null)
        {
            return RuntimeExecutionOutcome.InternalError;
        }

        var field = member.Field;
        var instance = member.Instance;

        // a public variable is the storage of the object it is a variable of; an index on it is an element of what it holds, read from the object in hand:
        // the owner, which can be a call, is not evaluated again.
        if (!indexArguments.IsEmpty)
        {
            using var first = expressions.EvaluateSubscriptsFirst(session, context, memberAccess, indexArguments, default, out var subscriptFailure);
            if (subscriptFailure is { } failed)
            {
                return Failed(failed);
            }

            var indexed = expressions.ReadField(session, field, instance.GetValue(field));
            return indexed.IsSuccess
                ? AssignElementOf(session, context, statement, indexed.Result, memberAccess, indexArguments, source, value, isSet)
                : Failed(indexed);
        }

        var handle = instance.GetValue(field);
        if (!isSet)
        {
            // MS-VBAL §5.4.3.8: a value let to a variable of a class or Object is let to the default property of the object it holds.
            if (field.ResolvedType is VBClassType or VBObjectType)
            {
                // a public variable of an object refuses some values before its object is asked; a plain variable goes to AssignDefaultMemberOf without it.
                var read = expressions.ReadField(session, field, handle);
                if (read is { IsSuccess: true, Result: VBObjectValue holder } && !holder.IsNothing()
                    && HeldObjectRefusal(session, context, memberAccess, holder, field.ResolvedType, value) is { } refusal)
                {
                    return RuntimeExecutionOutcome.Error(VBRuntimeErrorInfo.For(refusal, memberAccess.SourceLocation,
                        string.Format(Exceptions.VBMemberAssignment_HeldObjectRefuses_Verbose, field.Name)));
                }

                return AssignDefaultMemberOfHeld(session, context, statement, memberAccess, field.ResolvedType, read, source, value);
            }

            if (!TryLetCoerce(session, statement, source, value, field.ResolvedType, out var coerced, out var coercionFailure))
            {
                return coercionFailure;
            }

            // an array, a record and a Variant are held as the value that identifies them by where it is, which is what every allocation boxes them
            // in: the value's own runtime value is not one for them, and a whole array assigned to a variable of an object would have none.
            var heldBefore = ObjectReferences.HeldIn(session, handle);
            handle.Store(session.Symbols.Resolver, SymbolAddressTable.BoxedValue(coerced), !coerced.IsIndeterminate);
            ObjectReferences.Rebind(session, handle, heldBefore);
            return RuntimeExecutionOutcome.Next;
        }

        if (expressions.SetCoercion is not { } setCoercion)
        {
            return RuntimeExecutionOutcome.InternalError;
        }

        var setResult = setCoercion.EvaluateSetCoercion(session, source, value, field.ResolvedType);
        if (!setResult.IsSuccess)
        {
            return RuntimeExecutionOutcome.Error(setResult.ErrorInfo!);
        }

        // a value is a view of its handle, which is about to be written to: what the variable held is its object's identity as of now.
        var previous = field.ResolvedType.CreateValue(handle) is VBObjectValue held ? new VBObjectValue(held.Value) : null;
        var withEvents = field.GetProperty(SymbolProperties.WithEvents);
        if (withEvents)
        {
            EventAttachments.Detach(session, owner.Value, field, previous);
        }

        var before = ObjectReferences.HeldIn(session, handle);
        handle.Store(session.Symbols.Resolver, setResult.Result!);
        ObjectReferences.Rebind(session, handle, before);
        if (withEvents)
        {
            EventAttachments.Attach(session, owner.Value, field, setResult.Result as VBObjectValue);
        }

        return RuntimeExecutionOutcome.Next;
    }

    // the error of the value of a Let to a public variable of an object that holds one which cannot take it (ObjectDefaultMember.LetRefusal): none where the
    // variable is declared Object or Variant, and its object is assigned late-bound, through a default Property Let the code does not see.
    private static VBRuntimeErrorId? HeldObjectRefusal(IRuntimeSession session, RuntimeEvaluationContext context, MemberAccessExpressionNode variable,
        VBObjectValue held, VBType heldAs, VBTypedValue value)
        => Execution.ObjectDefaultMember.LetRefusal(session, held, heldAs, value, lateBoundFrom: null) is { } refusal
            && (Execution.ObjectDefaultMember.LetRefusal(session, held, heldAs, value, ProjectVisibility.ProjectOf(session.Symbols, context.Scope)) is not null
                || !RuntimeExpressionEvaluator.IsLateBound(session, context, variable))
                    ? refusal
                    : null;

    // the class of an object of the standard library that an assignment reaches late-bound - through an expression declared Object or Variant - which MS-VBA
    // assigns through the object's IDispatch (AssignThroughDispatch); null for an object of the workspace's, or one reached through its class.
    private static VBClassModuleSymbol? DispatchedClassOf(
        IRuntimeSession session, RuntimeEvaluationContext context, MemberAccessExpressionNode memberAccess, VBObjectValue owner)
        => session.Symbols.TryGetInstance(owner.Value, out var instance)
            && instance.ClassModule.GetProperty(SymbolProperties.Library) == SDK.Runtime.StdLib.StandardLibrary.LibraryName
            && RuntimeExpressionEvaluator.DeclaredTypeOfOwner(session, context, memberAccess.Owner ?? context.EnclosingWithTargetExpression) is VBObjectType or VBVariantType
                ? instance.ClassModule
                : null;

    /// <summary>
    /// Assigns a member of an object of the standard library that has no <c>Property Let</c> (no <c>Property Set</c>, for a <c>Set</c>), reached late-bound,
    /// as MS-VBA's call of the object's <c>IDispatch</c> does.
    /// </summary>
    /// <remarks>
    /// Written with arguments - <c>c.Item(1) = 5</c>, <c>r.Test("a") = True</c> - the member is invoked with them and the default member of the object it
    /// returns is assigned, as <strong>MS-VBAL §5.4.3.8</strong> has it for a property or function of an object: what is no object is error 451, and an error
    /// the call raises is the assignment's (<c>e.Raise(5) = 1</c> is error 5). With none, the property's object, when it returns one, has its default
    /// member assigned, and any other property is error 450; a method, and a member that takes arguments it is not given, are error 438. A <c>Set</c> is
    /// error 450 for a property, 438 for a method, and 438 for a property with no argument that returns an object. Observed in Excel for <c>Collection</c>, <c>ErrObject</c>, <c>RegExp</c>, <c>MatchCollection</c>, <c>Match</c> and <c>SubMatches</c>, as
    /// for Scripting's <c>Dictionary</c>.
    /// <para>
    /// The default member of an object that a <c>Variant</c> holds, given arguments - <c>v(1) = 5</c> - is not invoked to have what it returns assigned: a
    /// property is error 450 once its arguments are converted (a <c>Null</c> one is 13), and a method, or a member given arguments it does not take, 438.
    /// </para>
    /// </remarks>
    private RuntimeExecutionOutcome AssignThroughDispatch(
        IRuntimeSession session, RuntimeEvaluationContext context, StatementNode statement, MemberAccessExpressionNode memberAccess,
        System.Collections.Immutable.ImmutableArray<ExpressionNode> indexArguments, VBObjectValue owner, VBClassModuleSymbol classModule,
        ExpressionNode source, VBTypedValue value, bool isSet, bool throughDefaultMember)
    {
        var name = memberAccess.Member.IdentifierName;
        var read = PropertyBinding.Invoked(
            classModule.DefaultInterfaceMembers.Where(candidate => string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase)));

        var isProperty = read is VBPropertyGetMemberSymbol;
        var returnsAnObject = read is VBPropertyGetMemberSymbol { ResolvedType: VBClassType or VBObjectType };
        var parameters = read is null ? [] : MemberParameters.WithoutMe(MemberParameters.Of(read)).ToArray();
        var required = parameters.Count(parameter => parameter is not ParamArrayParameterSymbol && !parameter.IsOptional);
        var reachedThrough = memberAccess.Owner ?? context.EnclosingWithTargetExpression;
        var tooMany = !parameters.OfType<ParamArrayParameterSymbol>().Any() && indexArguments.Length > parameters.Length;

        // a property that takes no argument and returns an object, given some, is read with none, and what it returns is what they index, as a read of it
        // is: `m(0).SubMatches(0) = "x"` assigns the default member of the SubMatches.
        if (returnsAnObject && parameters.Length == 0 && !indexArguments.IsEmpty)
        {
            var indexed = expressions.InvokeOn(session, context, owner, read!, [], reachedThrough);
            if (!indexed.IsSuccess)
            {
                return indexed.IsInternalError ? RuntimeExecutionOutcome.InternalError : RuntimeExecutionOutcome.Error(indexed.ErrorInfo!);
            }

            if (Held(indexed.Result) is VBObjectValue indexedObject)
            {
                return AssignThroughDefaultMember(session, context, statement, memberAccess, indexArguments, indexedObject, source, value, isSet);
            }
        }

        // what a variable declared Variant holds is assigned its default member as the variable is, and not as a late-bound call of the member is.
        var throughAVariant = throughDefaultMember && !indexArguments.IsEmpty && reachedThrough is not null
            && expressions.DenotesAVariable(session, context, reachedThrough)
            && RuntimeExpressionEvaluator.DeclaredTypeOfOwner(session, context, reachedThrough) is VBVariantType;

        // a property or a function that takes no argument, declared to return neither an object nor a `Variant`, given some, is error 451: there is nothing to
        // give them to (`c.Count(1) = 5` of a Collection, whose Count is a function; recorded in Excel).
        if (read is VBReturningMemberSymbol { ResolvedType: not (VBClassType or VBObjectType or VBVariantType) }
                and (VBPropertyGetMemberSymbol or VBFunctionMemberSymbol)
            && parameters.Length == 0 && !indexArguments.IsEmpty && !isSet && !throughAVariant)
        {
            return RuntimeExecutionOutcome.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.PropertyLetNotDefinedPropertyGetDidNotReturnObject,
                memberAccess.SourceLocation, string.Format(Exceptions.VBMemberAccess_TakesNoArguments_Verbose, name)));
        }

        if (read is null || indexArguments.Length < required || !isProperty && (isSet || indexArguments.IsEmpty || throughAVariant)
            || isSet && indexArguments.IsEmpty && returnsAnObject || throughAVariant && tooMany)
        {
            return RuntimeExecutionOutcome.Error(VBRuntimeErrorInfo.For(
                VBRuntimeErrorId.ObjectDoesntSupportThisPropertyOrMethod, memberAccess.SourceLocation, Exceptions.VBMemberAssignment_NotAssignable_Verbose));
        }

        // the property is read for its arguments to be converted, and is not assigned what it returns.
        if (throughAVariant && !isSet
            && expressions.InvokeOn(session, context, owner, read!, indexArguments, reachedThrough) is { IsSuccess: false } converted)
        {
            return converted.IsInternalError ? RuntimeExecutionOutcome.InternalError : RuntimeExecutionOutcome.Error(converted.ErrorInfo!);
        }

        if (isSet || throughAVariant || indexArguments.IsEmpty && !returnsAnObject)
        {
            return RuntimeExecutionOutcome.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.WrongNumberOfArgumentsOrInvalidPropertyAssignment,
                memberAccess.SourceLocation,
                string.Format(Exceptions.VBMemberAssignment_ReadOnlyProperty_Verbose, name)));
        }

        var returned = expressions.InvokeOn(session, context, owner, read!, indexArguments, reachedThrough);
        if (!returned.IsSuccess)
        {
            return returned.IsInternalError ? RuntimeExecutionOutcome.InternalError : RuntimeExecutionOutcome.Error(returned.ErrorInfo!);
        }

        var held = Held(returned.Result);
        return held is VBObjectValue result
            ? AssignDefaultMemberOf(session, context, statement, memberAccess, result, source, value)
            : RuntimeExecutionOutcome.Error(indexArguments.IsEmpty
                ? VBRuntimeErrorInfo.For(VBRuntimeErrorId.WrongNumberOfArgumentsOrInvalidPropertyAssignment, memberAccess.SourceLocation,
                    string.Format(Exceptions.VBMemberAssignment_ReadOnlyProperty_Verbose, name))
                : VBRuntimeErrorInfo.For(VBRuntimeErrorId.PropertyLetNotDefinedPropertyGetDidNotReturnObject, memberAccess.SourceLocation,
                    string.Format(Exceptions.VBMemberAssignment_ReadOnlyProperty_Verbose, name)));
    }

    // whether the member of the name is called when it is assigned, for what it returns to be assigned through: a function; a Property Get that declares no
    // parameter and is given arguments, which index what it returns; and, for a Let, a Property Get declared a class, Object or Variant, which is invoked with
    // the arguments it is given (MS-VBAL §5.4.3.8: `c.Item(1) = 5`, where Item(i) returns an object, assigns that object's default member; MS-VBA, recorded
    // in Excel). Asked where the assignment has no accessor to call (ResolveAssignableMember).
    private static bool IsCalledToBeAssignedThrough(IRuntimeSession session, RuntimeEvaluationContext context, VBObjectValue owner,
        MemberAccessExpressionNode memberAccess, System.Collections.Immutable.ImmutableArray<ExpressionNode> arguments, bool isSet)
        => ReaderOf(session, context, owner, memberAccess) switch
        {
            VBFunctionMemberSymbol => true,
            VBPropertyGetMemberSymbol get => !isSet && get.ResolvedType is VBClassType or VBObjectType or VBVariantType
                || MemberParameters.Of(get) is [] or [{ IsImplicitMe: true }] && !arguments.IsEmpty,
            _ => false,
        };

    // the class whose members the access names, of the object it is made on; null when the session has no such object.
    private static VBClassModuleSymbol? ClassReached(
        IRuntimeSession session, RuntimeEvaluationContext context, VBObjectValue owner, MemberAccessExpressionNode memberAccess)
        => session.Symbols.TryGetInstance(owner.Value, out var instance)
            ? RuntimeExpressionEvaluator.ClassReachedThrough(
                session, context, RuntimeExpressionEvaluator.ReachedThrough(memberAccess, context), instance.ClassModule, memberAccess.Member.IdentifierName)
            : null;

    // the Function, Sub or Property Get of the name that a read of the member through the same expression invokes.
    private static VBTypeMemberSymbol? ReaderOf(
        IRuntimeSession session, RuntimeEvaluationContext context, VBObjectValue owner, MemberAccessExpressionNode memberAccess)
        => ClassReached(session, context, owner, memberAccess) is { } classModule
            ? RuntimeExpressionEvaluator.InvocableMemberOf(session, context, classModule, memberAccess.Member.IdentifierName,
                RuntimeExpressionEvaluator.ReachedThrough(memberAccess, context))
            : null;

    // the Function or Property Get of the name that declares no parameter, which arguments given to it do not call (MS-VBAL §5.6.13).
    private static VBTypeMemberSymbol? ParameterlessReaderOf(
        IRuntimeSession session, RuntimeEvaluationContext context, VBObjectValue owner, MemberAccessExpressionNode memberAccess)
        => ReaderOf(session, context, owner, memberAccess) is (VBFunctionMemberSymbol or VBPropertyGetMemberSymbol) and var reader
            && MemberParameters.Of(reader) is [] or [{ IsImplicitMe: true }]
                ? reader
                : null;

    // MS-VBAL §5.6.13: arguments given to a member that declares no parameter apply to what it returns, called with none. An object it returns has its default
    // member assigned with them, as `o.Inner.Item("k") = 5` would. An array has the element they select let, as `a(0) = 5` would be (recorded in Excel), and
    // Set through the object it holds. Called late, on an Object or a Variant, a Set is error 450: IDispatch is asked to Set the default member given the
    // arguments, which is not a property that can be Set (recorded in Excel); a Let is assigned through an object it returns, and is error 451 of anything
    // else, as a read is. What returns neither an object nor an array is error 424.
    private RuntimeExecutionOutcome AssignThroughWhatItReturns(
        IRuntimeSession session, RuntimeEvaluationContext context, StatementNode statement, MemberAccessExpressionNode memberAccess, VBTypeMemberSymbol reader,
        System.Collections.Immutable.ImmutableArray<ExpressionNode> indexArguments, VBObjectValue owner, ExpressionNode source, VBTypedValue value, bool isSet)
    {
        var reachedThrough = memberAccess.Owner ?? context.EnclosingWithTargetExpression;
        if (isSet && reachedThrough is not null && RuntimeExpressionEvaluator.DeclaredTypeOfOwner(session, context, reachedThrough) is VBObjectType or VBVariantType)
        {
            return RuntimeExecutionOutcome.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.WrongNumberOfArgumentsOrInvalidPropertyAssignment,
                memberAccess.SourceLocation,
                string.Format(Exceptions.VBMemberAssignment_ReadOnlyProperty_Verbose, memberAccess.Member.IdentifierName)));
        }

        var returned = expressions.InvokeOn(session, context, owner, reader, [], reachedThrough);
        if (!returned.IsSuccess)
        {
            return returned.IsInternalError ? RuntimeExecutionOutcome.InternalError : RuntimeExecutionOutcome.Error(returned.ErrorInfo!);
        }

        if (Held(returned.Result) is not VBObjectValue && reachedThrough is not null
            && RuntimeExpressionEvaluator.DeclaredTypeOfOwner(session, context, reachedThrough) is VBObjectType or VBVariantType)
        {
            return RuntimeExecutionOutcome.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.PropertyLetNotDefinedPropertyGetDidNotReturnObject,
                memberAccess.SourceLocation, string.Format(Exceptions.VBMemberAccess_TakesNoArguments_Verbose, memberAccess.Member.IdentifierName)));
        }

        switch (Held(returned.Result))
        {
            case VBObjectValue returnedObject:
                // the arguments go to the default member of what the member returns, an implicit access stated where the code writes it, as that of `c(1) = 5`
                // is: given the empty list of `o.Inner() = 5`, the access takes no argument.
                var assumedBefore = expressions.AssumedSoFar;
                var outcome = AssignThroughDefaultMember(session, context, statement, memberAccess, indexArguments, returnedObject, source, value, isSet);
                return ObservedAccess(session, context, ElementOf(statement, memberAccess, indexArguments), memberAccess, returnedObject, memberName: null,
                    assumedBefore, outcome, MemberAccessOperationSemanticFlags.Implicit | MemberAccessOperationSemanticFlags.DefaultMember
                        | (IndexExpressionNode.IsEmptyArgumentList(indexArguments) ? 0 : MemberAccessOperationSemanticFlags.ArgumentList));
            case VBArrayValue array when !isSet:
                // the element they select is let as any array's is, of the array returned: a copy, assigned and dropped, and not the member's own.
                return AssignElementOf(session, context, statement, array, memberAccess, indexArguments, source, value, isSet);
            case VBArrayValue array:
                if (expressions.EvaluateSubscripts(session, context, indexArguments, out var subscripts) is { } failure)
                {
                    return failure.IsInternalError ? RuntimeExecutionOutcome.InternalError : RuntimeExecutionOutcome.Error(failure.ErrorInfo!);
                }

                var element = expressions.ReadElement(session, context, array, memberAccess, subscripts);
                if (!element.IsSuccess)
                {
                    return element.IsInternalError ? RuntimeExecutionOutcome.InternalError : RuntimeExecutionOutcome.Error(element.ErrorInfo!);
                }

                if (Held(element.Result) is VBObjectValue held)
                {
                    return AssignDefaultMemberOf(session, context, statement, memberAccess, held, source, value, isSet);
                }

                break;
        }

        return RuntimeExecutionOutcome.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.ObjectRequired, memberAccess.SourceLocation,
            "The function returned no object to assign through."));
    }

    // the call of a member with the arguments an assignment's target gives it: one for each access, as the bound tree of an expression is the expression's.
    private IndexExpressionNode CallOf(MemberAccessExpressionNode access, System.Collections.Immutable.ImmutableArray<ExpressionNode> arguments)
        => _memberCalls.TryGetValue(access, out var call) && call.Arguments == arguments
            ? call
            : _memberCalls[access] = new IndexExpressionNode(access.Identity, access.SourceLocation, access, arguments);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<MemberAccessExpressionNode, IndexExpressionNode> _memberCalls =
        new(ReferenceEqualityComparer.Instance);

    // the element of an array an assignment's target names, as an expression whose default member an assignment of a value to it writes through: the target
    // itself when it indexes the array, so the access is stated where the code writes it, subscripts included. An element the target does not name as it is,
    // such as one of an array a default member holds (`c(1) = 5`), is kept for each array expression and its subscripts, so it is the same node each time, as
    // DefaultMemberAccess keeps its access for each expression.
    private IndexExpressionNode ElementOf(StatementNode statement, ExpressionNode arrayExpression, System.Collections.Immutable.ImmutableArray<ExpressionNode> subscripts)
        => statement is AssignmentStatementNode { Target: IndexExpressionNode target } && ReferenceEquals(target.Callee, arrayExpression) && target.Arguments == subscripts
            ? target
            : _elements.TryGetValue(arrayExpression, out var element) && element.Arguments == subscripts
            ? element
            : _elements[arrayExpression] = new IndexExpressionNode(arrayExpression.Identity, arrayExpression.SourceLocation, arrayExpression, subscripts);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<ExpressionNode, IndexExpressionNode> _elements = new(ReferenceEqualityComparer.Instance);

    // the object a field or an element declared heldAs holds, read as a reference to it reads it, assigned a value through its default member as an object
    // variable is: Nothing is error 91, an object of a class with no default member 438. An element of a param array given an object variable holds the
    // object in a Variant.
    private RuntimeExecutionOutcome AssignDefaultMemberOfHeld(
        IRuntimeSession session, RuntimeEvaluationContext context, StatementNode statement, ExpressionNode target, VBType heldAs,
        RuntimeSemanticsEvaluationResult held, ExpressionNode source, VBTypedValue value)
        => !held.IsSuccess
            ? held.IsInternalError ? RuntimeExecutionOutcome.InternalError : RuntimeExecutionOutcome.Error(held.ErrorInfo!)
            : held.Result is { } read && RuntimeExpressionEvaluator.UnwrappedOwner(read) is VBObjectValue owner
                ? AssignDefaultMemberOf(session, context, statement, target, owner, source, value, heldAs: heldAs)
                : RuntimeExecutionOutcome.InternalError;

    // whether the name is a property of the object that has only the accessor of the other assignment, and no Property Get.
    private static bool HasOnlyTheOtherAssignmentAccessor(
        IRuntimeSession session, RuntimeEvaluationContext context, VBObjectValue owner, MemberAccessExpressionNode memberAccess, bool isSet)
        => ClassReached(session, context, owner, memberAccess) is { } classModule
            && PropertyBinding.HasOnlyTheOtherAccessor(
                RuntimeExpressionEvaluator.MembersReached(session, context, classModule, memberAccess.Member.IdentifierName,
                    RuntimeExpressionEvaluator.ReachedThrough(memberAccess, context)),
                isSet ? PropertyUse.SetTarget : PropertyUse.LetTarget);

    // whether the class of the object has a Property Get of the name - for a Let, one declared as a type that holds no object: one that does is the default
    // member of the object it returns that MS-VBAL §5.4.3.8 assigns, which is not this.
    private static bool HasPropertyGet(
        IRuntimeSession session, RuntimeEvaluationContext context, VBObjectValue owner, MemberAccessExpressionNode memberAccess, bool returningAValueOnly)
        => ReaderOf(session, context, owner, memberAccess) is VBPropertyGetMemberSymbol { ResolvedType: var type }
            && (!returningAValueOnly || type is not (VBClassType or VBObjectType or VBVariantType));

    // the Property Get that a late-bound Let of a property with no Property Let runs, as CallByName's VbLet does (StdInteraction.LetThroughGet): null for an
    // early-bound one, and for a member of a library's class, which keeps its own answers there too.
    private static VBPropertyGetMemberSymbol? GetOfALateBoundLet(IRuntimeSession session, RuntimeEvaluationContext context, VBObjectValue owner,
        MemberAccessExpressionNode memberAccess, System.Collections.Immutable.ImmutableArray<ExpressionNode> indexArguments)
        => ReaderOf(session, context, owner, memberAccess) is VBPropertyGetMemberSymbol get
            && session.Symbols.TryGetInstance(owner.Value, out var instance) && !SymbolProperties.IsOfALibraryProject(instance.ClassModule)
            && Execution.ObjectDefaultMember.RunsBeforeALet(get, indexArguments.Length)
            && RuntimeExpressionEvaluator.IsLateBound(session, context, RuntimeExpressionEvaluator.ReachedThrough(memberAccess, context))
                ? get
                : null;

    // MS-VBAL §5.4.3.8 with a <member-access-expression> target whose owner is a UDT. A UDT field is not an
    // addressable Symbol the way a variable is - it lives on the value, which is what makes it reachable at
    // all - so the assignment is the coercion plus a write to the cell, rather than the "__let_op" operator
    // every Symbol-targeted assignment goes through. A class instance's field is still the operator's, since
    // it does have real storage; this only takes the UDT case.
    private RuntimeExecutionOutcome AssignField(
        IRuntimeSession session,
        RuntimeEvaluationContext context,
        StatementNode statement,
        MemberAccessExpressionNode memberAccess,
        ExpressionNode source,
        VBTypedValue value)
    {
        if (!TryEvaluateOwner(session, context, memberAccess, out var owner, out var failure))
        {
            return failure;
        }

        if (owner is not VBUserDefinedTypeValue udt)
        {
            // a public variable of an object, or a Property Let of it. A Variant that holds neither an object nor a record - an array, a number - has no
            // member to assign: 424 (MS-VBA, observed in Excel); a variable declared as one is a compile error, Invalid qualifier.
            return owner is VBObjectValue objectOwner
                ? AssignObjectMember(session, context, statement, memberAccess, [], objectOwner, source, value, isSet: false)
                : RuntimeExecutionOutcome.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.ObjectRequired, memberAccess.SourceLocation,
                    memberAccess.Member.IdentifierName));
        }

        var name = memberAccess.Member.IdentifierName;
        if (udt.Fields.FirstOrDefault(field => field.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            is not { ResolvedType: { } fieldType } declared)
        {
            return RuntimeExecutionOutcome.InternalError;
        }

        // the field of a record is there to be written, whatever is written to it.
        ObservedAccess(session, context, memberAccess, owner, expressions.AssumedSoFar, RuntimeExecutionOutcome.Next);

        // MS-VBAL §5.4.3.8: a value let to a field of a class or Object is let to the default property of the object the field holds.
        if (fieldType is VBClassType or VBObjectType)
        {
            return udt.GetFieldHandle(name) is { } fieldHandle
                ? AssignDefaultMemberOfHeld(session, context, statement, memberAccess, fieldType, expressions.ReadField(session, declared, fieldHandle),
                    source, value)
                : RuntimeExecutionOutcome.InternalError;
        }

        // "the source is Let-coerced to the target's declared type" - a field's declared type is its own, and
        // the coercion is the same one an assignment to a variable of that type would apply. A record let to a field of its type is the field's
        // record let the record itself, which takes a copy of it.
        VBTypedValue? coerced;
        if (expressions.LetsRecordUncoerced(value, fieldType, out var record))
        {
            coerced = record;
        }
        else if (!TryLetCoerce(session, statement, source, value, fieldType, out coerced, out var coercionFailure))
        {
            return coercionFailure;
        }

        var index = udt.Fields.IndexOf(declared);
        var before = ObjectReferences.HeldInField(udt, index);
        // a scalar field is written in its cell, which a ByRef parameter given the field is bound to (MS-VBAL §5.3.1.11).
        if (!udt.TryLetFieldAt(index, coerced))
        {
            return RuntimeExecutionOutcome.InternalError;
        }

        // a field that can hold an object holds what it was given in a cell of its own now, which is what holds the objects in it.
        ObjectReferences.RebindField(session, udt, index, before);
        return RuntimeExecutionOutcome.Next;
    }

    // a value let-coerced to the declared type of a field it is assigned to: by the plan of the coercion when nothing observes it, as
    // a variable's is (RuntimeExpressionEvaluator.TryAssignBound), or by its strategy - which is also how a coercion that fails raises its error.
    private bool TryLetCoerce(
        IRuntimeSession session, StatementNode statement, ExpressionNode source, VBTypedValue value, SDK.Model.Types.Abstract.VBType destination,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out VBTypedValue? coerced, out RuntimeExecutionOutcome failure)
    {
        failure = RuntimeExecutionOutcome.Next;
        if (expressions.TryConvertUnobserved(value, destination, out coerced))
        {
            return true;
        }

        var frame = new LetCoercionStackFrame(statement.Identity, InputIndex.CoercionSourceValue, value, new VBTypeDescValue(destination), ConversionSite.Assignment);
        var result = coercions.EvaluateLetCoercionSemantics(session.Symbols.Resolver, source, frame);
        coerced = result.Result;
        failure = result.IsSuccess ? (coerced is null ? RuntimeExecutionOutcome.InternalError : RuntimeExecutionOutcome.Next)
            : result.IsApplicable ? RuntimeExecutionOutcome.Error(result.ErrorInfo!)
            : RuntimeExecutionOutcome.InternalError;
        return result.IsSuccess && coerced is not null;
    }

    /// <summary>
    /// The type a member-access <paramref name="target"/> is declared as: the type of the public variable of the object, or of the field of the user-defined type, that it is.
    /// </summary>
    /// <remarks>
    /// What a statement that makes a value for the target - an array that <c>ReDim</c> gives dimensions to - needs to know of it, because the value it holds before
    /// says only what it is, and an array that has no dimensions yet does not say what it holds. A property has no declared type of its own that
    /// an assignment writes to, and says <see langword="false"/> here.
    /// </remarks>
    /// <param name="session">The session the object lives in.</param>
    /// <param name="context">The scope of the target.</param>
    /// <param name="target">The expression the value is written through.</param>
    /// <param name="declared">The declared type.</param>
    /// <returns><see langword="false"/> when the target is not a member access, or does not name a variable that has a declared type.</returns>
    public bool TryGetDeclaredType(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode target, out SDK.Model.Types.Abstract.VBType? declared)
    {
        declared = null;
        if (target is not MemberAccessExpressionNode memberAccess || !TryEvaluateOwner(session, context, memberAccess, out var owner, out _))
        {
            return false;
        }

        var name = memberAccess.Member.IdentifierName;
        declared = owner switch
        {
            VBObjectValue objectOwner when expressions.ResolveAssignableMember(session, context, memberAccess, objectOwner, isSet: false)
                is { Field: ITypedSymbol { ResolvedType: { } fieldType } } => fieldType,
            VBUserDefinedTypeValue udt => udt.Fields.FirstOrDefault(field => field.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.ResolvedType,
            _ => null,
        };

        return declared is not null;
    }

    /// <summary>
    /// The address of the storage a member-access <paramref name="target"/> is: the one a <c>ByRef</c> argument that names it is aliased to.
    /// </summary>
    /// <param name="session">The session the object lives in.</param>
    /// <param name="context">The scope of the target.</param>
    /// <param name="target">The expression the value is written through.</param>
    /// <param name="address">The address.</param>
    /// <returns><see langword="false"/> when the target is not a public variable of an object, which is the one that has an address of its own.</returns>
    public bool TryGetAddress(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode target, out MemoryAddress address)
    {
        address = default;
        return target is MemberAccessExpressionNode memberAccess
            && TryEvaluateOwner(session, context, memberAccess, out var owner, out _)
            && owner is VBObjectValue objectOwner
            && expressions.ResolveAssignableMember(session, context, memberAccess, objectOwner, isSet: false)
                is { Field: { } field, Instance: { } instance }
            && instance.TryGetAddress(field, out address);
    }

    // the owner of a member-access target, which is an expression in its own right: `a.b.c = 1` assigns a
    // field of whatever `a.b` is, so the owner is evaluated rather than resolved.
    private bool TryEvaluateOwner(
        IRuntimeSession session, RuntimeEvaluationContext context, MemberAccessExpressionNode memberAccess,
        out VBTypedValue? owner, out RuntimeExecutionOutcome failure)
    {
        owner = null;
        failure = RuntimeExecutionOutcome.Next;

        if (memberAccess.Owner is null)
        {
            // the With-relative form, whose owner is the enclosing With block's target.
            owner = context.EnclosingWithTarget;
            return owner is not null;
        }

        var evaluated = expressions.Evaluate(session, memberAccess.Owner, context);
        expressions.SettleAccessorArguments(session);
        if (!evaluated.IsSuccess)
        {
            failure = evaluated.IsInternalError
                ? RuntimeExecutionOutcome.InternalError
                : RuntimeExecutionOutcome.Error(evaluated.ErrorInfo!);
            return false;
        }

        owner = evaluated.Result;
        while (owner is VBVariantValue { TypedValue: { } wrapped })
        {
            owner = wrapped;
        }

        return owner is not null;
    }

    /// <summary>
    /// The frame whose function result variable <paramref name="symbol"/> is, when it names the function or the <c>Property Get</c> whose body the statement
    /// is in (<strong>MS-VBAL §5.3.1</strong>): what the frame holds, not the symbol table. <see langword="null"/> for any other symbol.
    /// </summary>
    /// <param name="session">The session whose call stack holds the frame.</param>
    /// <param name="context">The evaluation context, whose scope is the procedure the statement is in.</param>
    /// <param name="symbol">The symbol the target names.</param>
    public static ICallStackFrame? ResultFrameOf(IRuntimeSession session, RuntimeEvaluationContext context, Symbol symbol)
        => symbol is VBFunctionMemberSymbol or VBPropertyGetMemberSymbol && symbol.Uri.AbsoluteUri == context.Scope.AbsoluteUri
            ? session.CallStack.Current
            : null;

    /// <inheritdoc cref="Assign(IRuntimeSession, RuntimeEvaluationContext, StatementNode, ExpressionNode, ExpressionNode, VBTypedValue)"/>
    /// <param name="session">The session whose call stack a function result variable is assigned on.</param>
    /// <param name="context">The evaluation context, whose scope decides whether the target is the enclosing
    /// procedure's own result variable.</param>
    /// <param name="statement">The statement doing the assigning.</param>
    /// <param name="symbol">The already-resolved symbol <paramref name="target"/> names.</param>
    /// <param name="target">The variable expression being assigned into.</param>
    /// <param name="source">The expression the value came from, for the location of a coercion error.</param>
    /// <param name="value">The value to assign, already evaluated.</param>
    public RuntimeExecutionOutcome Assign(
        IRuntimeSession session,
        RuntimeEvaluationContext context,
        StatementNode statement,
        Symbol symbol,
        ExpressionNode target,
        ExpressionNode source,
        VBTypedValue value)
    {

        if (ResultFrameOf(session, context, symbol) is { } enclosing)
        {
            // MS-VBAL 5.3.1: "Foo = value" inside Foo's own body Let-assigns its function result
            // variable, not the general symbol table - the read-side mirror of this check is
            // RuntimeExpressionEvaluator.EvaluateSimpleName's own self-reference check. The function
            // result variable isn't a real addressable Symbol, so this can't go through the same
            // "__let_op" operator every other target does (it needs a real IBindingHandle) - Let-coerce
            // directly instead, the same lower-level call ByVal/ByRef-fallback parameter passing already
            // makes for the identical reason - by its plan, when it can be.
            // the function result variable holds what it is assigned as a variable does (ObjectReferences.AssignResult).
            var resultFrame = (CallStackFrame)enclosing;

            // MS-VBAL §5.4.3.8: a result variable of a class or Object type is let-assigned through the default member of the object it holds, as any
            // variable of that type is (`GetO = 27` after `Set GetO = New C`), and the function returns the object. A Variant result is replaced
            // by the Let, as a Variant variable is (observed in Excel, 64-bit).
            if (((ITypedSymbol)symbol).ResolvedType is VBClassType or VBObjectType)
            {
                return AssignDefaultMember(session, context, statement, target, source, value);
            }

            if (expressions.TryConvertUnobserved(value, ((ITypedSymbol)symbol).ResolvedType, out var planned))
            {
                resultFrame.ReturnValue = ObjectReferences.AssignResult(session, resultFrame.ResultCell, planned);
                return RuntimeExecutionOutcome.Next;
            }

            var returnCoercionFrame = new LetCoercionStackFrame(statement.Identity, InputIndex.CoercionSourceValue,
                value, new VBTypeDescValue(((ITypedSymbol)symbol).ResolvedType), ConversionSite.Return);
            var returnCoercionResult = coercions.EvaluateLetCoercionSemantics(session.Symbols.Resolver, source, returnCoercionFrame);
            if (!returnCoercionResult.IsApplicable)
            {
                return RuntimeExecutionOutcome.InternalError;
            }

            if (!returnCoercionResult.IsSuccess)
            {
                return RuntimeExecutionOutcome.Error(returnCoercionResult.ErrorInfo!);
            }

            resultFrame.ReturnValue = ObjectReferences.AssignResult(session, resultFrame.ResultCell, returnCoercionResult.Result!);
            return RuntimeExecutionOutcome.Next;
        }

        // MS-VBAL §5.4.3.8: a function named outside its own body is called, and what it returns is assigned through (AssignThroughFunction).
        if (symbol is VBFunctionMemberSymbol)
        {
            return AssignThroughFunction(session, context, statement, target, source, value, isSet: false);
        }

        // MS-VBAL §5.4.3.8: a property is assigned by invoking its Property Let with the value - a property of a module, the workspace's or the library's
        // (Calendar, Time), as much as one of an object. It has no storage of its own for the value to be written to.
        if (symbol is VBPropertyGetMemberSymbol or VBPropertyLetMemberSymbol or VBPropertySetMemberSymbol)
        {
            return AssignProperty(session, context, statement, (VBTypeMemberSymbol)symbol, target, source, value);
        }

        // MS-VBAL §5.3.1.11: a Variant reference parameter bound to a variable of another type is assigned "as having the declared type of the argument's
        // referenced variable".
        var referenced = session.CallStack.Current is { } frame && frame.TryGetReferencedType(symbol, out var declared) ? declared : null;

        // MS-VBAL §5.4.3.8: a value let-assigned to a variable of a class or Object is let-assigned to the default property of the object it holds.
        if ((referenced ?? (symbol as ITypedSymbol)?.ResolvedType) is VBClassType or VBObjectType)
        {
            return AssignDefaultMember(session, context, statement, target, source, value);
        }

        // the reserved synthetic "__let_op" binary operator - the same shape its own test suite
        // exercises it with: a node carrying this statement's own identity/location and kept with it, operands
        // passed directly rather than read back off the node's Children.
        var syntheticOperator = LetOperatorSites.Of(statement, statement.Identity, statement.SourceLocation, target, source);

        // a Variant, a record or an array can hold objects, and what the variable held is let go of when it is assigned something else: `V = 5`
        // destroys the object V was Set to, if it was the last thing to hold it (MS-VBAL §5.3.1.10).
        var holder = ObjectReferences.CanHoldAnObject(referenced ?? (symbol as ITypedSymbol)?.ResolvedType) ? session.Symbols.Resolver.GetValue(symbol) : null;
        var before = holder is null ? ObjectReferences.Held.None : ObjectReferences.HeldIn(session, holder);

        var result = operators.EvaluateBinaryOperator(session, syntheticOperator, new VBSymbolDescValue(symbol, referenced), value);
        if (holder is not null && result.IsSuccess)
        {
            ObjectReferences.Rebind(session, holder, before);
        }

        return result.IsSuccess ? RuntimeExecutionOutcome.Next
            : result.IsInternalError ? RuntimeExecutionOutcome.InternalError
            : RuntimeExecutionOutcome.Error(result.ErrorInfo!);
    }

    // the Property Let of the name, of the module that declares the property: invoked on the object whose code this is when the module is a class, and on
    // nothing when it is a standard module. A property with no Let whose Get returns an object assigns the default member of that object (MS-VBAL §5.4.3.8),
    // and one whose Get does not is error 451.
    internal RuntimeExecutionOutcome AssignProperty(
        IRuntimeSession session, RuntimeEvaluationContext context, StatementNode statement, VBTypeMemberSymbol property,
        ExpressionNode target, ExpressionNode source, VBTypedValue value, ImmutableArray<ExpressionNode> arguments = default,
        bool isSet = false)
    {
        var accessor = AccessorOf(session, property, isSet);

        if (accessor is null)
        {
            // a property of a module is called as a function is, and what it returns that is no object is error 424 (MS-VBA, observed in Excel: `Now = 5`); a
            // class's own, invoked on the object, is error 451.
            if (property is VBPropertyGetMemberSymbol && MemberParameters.Of(property) is not [{ IsImplicitMe: true }, ..])
            {
                return AssignThroughFunction(session, context, statement, target, source, value, isSet: false);
            }

            return property is VBPropertyGetMemberSymbol { ResolvedType: VBClassType or VBObjectType or VBVariantType }
                ? AssignDefaultMember(session, context, statement, target, source, value)
                : RuntimeExecutionOutcome.Error(VBRuntimeErrorInfo.For(
                    VBRuntimeErrorId.PropertyLetNotDefinedPropertyGetDidNotReturnObject, target.SourceLocation, $"'{property.Name}' has no Property Let."));
        }

        IRuntimeValue? receiver = null;
        if (MemberParameters.Of(accessor) is [{ IsImplicitMe: true }, ..])
        {
            var me = RuntimeExpressionEvaluator.EvaluateInstance(session, context, target);
            if (!me.IsSuccess)
            {
                return me.IsInternalError ? RuntimeExecutionOutcome.InternalError : RuntimeExecutionOutcome.Error(me.ErrorInfo!);
            }

            receiver = me.Result!.RuntimeValue;
        }

        var invocation = expressions.InvokeAssignment(session, context, accessor, receiver, arguments.IsDefault ? [] : arguments, value, source, isSet);
        return invocation.IsSuccess ? RuntimeExecutionOutcome.Next
            : invocation.IsInternalError ? RuntimeExecutionOutcome.InternalError
            : RuntimeExecutionOutcome.Error(invocation.ErrorInfo!);
    }

    // the object the target holds is assigned the way `target.Default = value` would be: an object of a class with no default member is error 438.
    private RuntimeExecutionOutcome AssignDefaultMember(
        IRuntimeSession session, RuntimeEvaluationContext context, StatementNode statement, ExpressionNode target, ExpressionNode source, VBTypedValue value)
    {
        var evaluated = expressions.Evaluate(session, target, context);
        if (!evaluated.IsSuccess)
        {
            return evaluated.IsInternalError ? RuntimeExecutionOutcome.InternalError : RuntimeExecutionOutcome.Error(evaluated.ErrorInfo!);
        }

        // a Variant reference parameter bound to an object variable reads as a Variant that holds the object.
        var held = evaluated.Result;
        while (held is VBVariantValue { TypedValue: { } wrapped })
        {
            held = wrapped;
        }

        // a variable of a class always holds an object, or Nothing: what does not is the value of a Property Get that has no Let to be assigned with.
        if (held is not VBObjectValue owner)
        {
            return RuntimeExecutionOutcome.Error(VBRuntimeErrorInfo.For(
                VBRuntimeErrorId.PropertyLetNotDefinedPropertyGetDidNotReturnObject, target.SourceLocation,
                    "The property has no Property Let, and its Property Get returned no object."));
        }

        return AssignDefaultMemberOf(session, context, statement, target, owner, source, value);
    }

    // the object is assigned the way `reachedThrough.Default = value` would be, where reachedThrough is the expression the object is the value of: one that is
    // Nothing is error 91, and an object of a class with no default member is error 438. The default member assigned is an access the code makes without
    // naming it, and is stated as an implicit access at reachedThrough, whatever holds the object: a variable, a field, an element, or what a member returns.
    // An object held as an interface class is assigned through that class's default member (MS-VBAL §5.3.1.9). heldAs is the declared type of the field or the
    // element that holds it, which its expression does not tell when it is reached late; null, it is the type of the expression.
    private RuntimeExecutionOutcome AssignDefaultMemberOf(
        IRuntimeSession session, RuntimeEvaluationContext context, StatementNode statement, ExpressionNode reachedThrough, VBObjectValue owner,
        ExpressionNode source, VBTypedValue value, bool isSet = false, VBType? heldAs = null)
    {
        // an object the analysis assumed (what a call it does not make returns) is not an object the session has: what the code accesses of it is the
        // default member of the class it is declared as, and nothing is assigned.
        if (owner.IsIndeterminate && !session.Symbols.TryGetInstance(owner.Value, out _))
        {
            return expressions.DeclaredTypeOf(session, reachedThrough, context) is VBClassType declared
                && CurrentTypes.Of(session.Symbols.Resolver, declared).DefaultMember is { } assumed && (isSet || assumed is not VBFunctionMemberSymbol)
                    ? ObservedAccess(session, context, DefaultMemberAccess(reachedThrough, assumed.Name), owner, expressions.AssumedSoFar,
                        RuntimeExecutionOutcome.Next, MemberAccessOperationSemanticFlags.Implicit)
                    : RuntimeExecutionOutcome.Next;
        }

        if (owner.IsNothing())
        {
            return RuntimeExecutionOutcome.Error(VBRuntimeErrorInfo.For(
                VBRuntimeErrorId.ObjectVariableOrWithBlockVariableNotSet, reachedThrough.SourceLocation,
                    Exceptions.VBMemberAccess_ObjectVariableNotSet_Verbose));
        }

        if (session.Symbols.TryGetInstance(owner.Value, out var instance)
            && !isSet && LetOfTheInterface(session, context, reachedThrough, heldAs, instance.ClassModule) is { } interfaceLet)
        {
            var assumedBefore = expressions.AssumedSoFar;
            var invocation = expressions.InvokeAssignment(session, context, interfaceLet.Implementation, owner.RuntimeValue, [], value, source, isSet: false,
                reachedThrough);
            return ObservedAccess(session, context, DefaultMemberAccess(reachedThrough, interfaceLet.Name), owner, assumedBefore,
                invocation.IsSuccess ? RuntimeExecutionOutcome.Next : Failed(invocation), MemberAccessOperationSemanticFlags.Implicit);
        }

        if (instance is null || Execution.ObjectDefaultMember.Of(instance.ClassModule, Assigned(isSet)) is not { } defaultMember)
        {
            return RuntimeExecutionOutcome.Error(VBRuntimeErrorInfo.For(
                VBRuntimeErrorId.ObjectDoesntSupportThisPropertyOrMethod, reachedThrough.SourceLocation, Exceptions.VBMemberAssignment_NotAssignable_Verbose));
        }

        // MS-VBAL §5.4.3.8 let-assigns the default property of the object, and a function is not a property: error 438. MS-VBA refuses the statement at
        // compile time where the expression is declared a class, and raises 450 where it runs it late-bound, through an Object or a Variant (observed in
        // Excel). A function that takes an argument, given none, is 438 late-bound as well: it is left to the assignment of the object's member below, which
        // raises it.
        if (!isSet && defaultMember is VBFunctionMemberSymbol function
            && MemberParameters.Of(function).All(parameter
                => parameter.IsImplicitMe || parameter is ParamArrayParameterSymbol || parameter.IsOptional))
        {
            return RuntimeExecutionOutcome.Error(VBRuntimeErrorInfo.For(
                expressions.DeclaredTypeOf(session, reachedThrough, context) is VBClassType
                    ? VBRuntimeErrorId.ObjectDoesntSupportThisPropertyOrMethod
                    : VBRuntimeErrorId.WrongNumberOfArgumentsOrInvalidPropertyAssignment,
                reachedThrough.SourceLocation, Exceptions.VBMemberAssignment_NotAssignable_Verbose));
        }

        var access = DefaultMemberAccess(reachedThrough, defaultMember.Name);
        return AssignObjectMember(session, context, statement, access, [], owner, source, value, isSet, MemberAccessOperationSemanticFlags.Implicit);
    }

    // the Property Let that a Let to an object held as an interface class runs (ObjectDefaultMember.LetOfTheInterface), found once for each expression and
    // class it meets, as the member of an access is (ResolveAssignableMember). An object of a class that implements no interface costs one test.
    private Execution.ObjectDefaultMember.InterfaceDefaultLet? LetOfTheInterface(
        IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode reachedThrough, VBType? heldAs, VBClassModuleSymbol actual)
    {
        if (!Execution.ObjectDefaultMember.ImplementsAnInterface(actual))
        {
            return null;
        }

        var scopes = session.Symbols.Scopes;
        if (_interfaceLets.TryGetValue(reachedThrough, out var site)
            && ReferenceEquals(site.Class, actual) && ReferenceEquals(site.HeldAs, heldAs) && ReferenceEquals(site.Scopes, scopes))
        {
            return site.Let;
        }

        var let = Execution.ObjectDefaultMember.LetOfTheInterface(actual, heldAs ?? expressions.DeclaredTypeOf(session, reachedThrough, context));
        _interfaceLets[reachedThrough] = new InterfaceLetSite(scopes, actual, heldAs, let);
        return let;
    }

    private sealed record class InterfaceLetSite(
        ScopeTree Scopes, VBClassModuleSymbol Class, VBType? HeldAs, Execution.ObjectDefaultMember.InterfaceDefaultLet? Let);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<ExpressionNode, InterfaceLetSite> _interfaceLets = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Assigns <paramref name="value"/> through what a function returns, called with no argument: the target of an assignment that names a function outside
    /// its own body (<strong>MS-VBAL §5.4.3.8</strong>, <strong>§5.4.3.9</strong>).
    /// </summary>
    /// <remarks>
    /// What the function returns is assigned through its default member, as an object variable assigned a value is (<c>Err = 5</c> assigns <c>Err.Number</c>).
    /// What returns no object has nothing to assign through: error <c>424</c>, as MS-VBA has it (observed in Excel: <c>Command = "x"</c>, a
    /// <c>Variant</c> function of the workspace assigned or Set from another procedure). What cannot be called so is a compile error the static pass reports.
    /// </remarks>
    /// <param name="session">The session the function is called in.</param>
    /// <param name="context">The scope of the assignment.</param>
    /// <param name="statement">The assignment.</param>
    /// <param name="target">The target, which names the function.</param>
    /// <param name="source">The expression the value came from, for the location of a coercion error.</param>
    /// <param name="value">The value, already evaluated - and Set-coerced, for a <c>Set</c>.</param>
    /// <param name="isSet">Whether it is a <c>Set</c> assignment.</param>
    public RuntimeExecutionOutcome AssignThroughFunction(
        IRuntimeSession session, RuntimeEvaluationContext context, StatementNode statement, ExpressionNode target, ExpressionNode source, VBTypedValue value, bool isSet)
        => AssignThroughReturned(session, context, statement, target, expressions.Evaluate(session, target, context), source, value, isSet);

    // what the function or the member target names returned, assigned through its default member.
    private RuntimeExecutionOutcome AssignThroughReturned(IRuntimeSession session, RuntimeEvaluationContext context, StatementNode statement,
        ExpressionNode target, RuntimeSemanticsEvaluationResult called, ExpressionNode source, VBTypedValue value, bool isSet)
    {
        if (!called.IsSuccess)
        {
            return Failed(called);
        }

        var returned = called.Result;
        while (returned is VBVariantValue { TypedValue: { } wrapped })
        {
            returned = wrapped;
        }

        return returned is VBObjectValue owner
            ? AssignDefaultMemberOf(session, context, statement, target, owner, source, value, isSet)
            : RuntimeExecutionOutcome.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.ObjectRequired, target.SourceLocation,
                "The function returned no object to assign through."));
    }

    // the access of the default member of the object an expression is the value of, which an assignment to it writes through: one for each expression and
    // name of the member, because the member each access was last assigned through is remembered by the access (ResolveAssignableMember).
    private MemberAccessExpressionNode DefaultMemberAccess(ExpressionNode reachedThrough, string name)
        => _defaultMemberAccesses.TryGetValue(reachedThrough, out var access) && string.Equals(access.Member.IdentifierName, name, StringComparison.OrdinalIgnoreCase)
            ? access
            : _defaultMemberAccesses[reachedThrough] = new MemberAccessExpressionNode(reachedThrough.Identity, reachedThrough.SourceLocation, reachedThrough,
                new SimpleNameExpressionNode(reachedThrough.Identity, reachedThrough.SourceLocation, name));

    private readonly System.Collections.Concurrent.ConcurrentDictionary<ExpressionNode, MemberAccessExpressionNode> _defaultMemberAccesses =
        new(ReferenceEqualityComparer.Instance);
}
