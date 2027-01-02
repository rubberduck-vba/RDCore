using RDCore.Runtime.Execution;
using RDCore.Runtime.Semantics.LetCoercion;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Semantics;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.Runtime.LanguageCore.Symbols;

namespace RDCore.Runtime.Semantics.Statements;

/// <summary>
/// <strong>MS-VBAL §5.4.3.3-4</strong> the <c>ReDim</c> and <c>Erase</c> statements — the two that change an
/// array's shape rather than its elements.
/// </summary>
/// <remarks>
/// A pair because they are each other's opposite: <c>ReDim</c> gives a resizable array dimensions, and
/// <c>Erase</c> takes them away again — "removes the dimensions and data of a resizable array (setting it
/// back to its initial state)". On a <em>fixed-size</em> array <c>Erase</c> keeps the dimensions and resets
/// the elements instead, which is the one thing the two spellings of it do differently.
/// <para>
/// The array is what a variable holds, and what the statement acts on is where that variable is: a name that resolves to a symbol, or a member access
/// (<c>obj.Buffer</c>) or an element (<c>a(1)</c>) that is an expression. The array is read from it, and the new one is written back through it
/// the way an assignment to it is.
/// </para>
/// </remarks>
/// <param name="Expressions">Evaluates the bound expressions, which are ordinary run-time expressions, and the targets that are expressions.</param>
/// <param name="LetCoercion">Let-coerces each bound to <c>Integer</c>, the type a subscript is.</param>
/// <param name="Assignments">Writes the new array back through a target that is an expression.</param>
public sealed record class ArrayStatementRuntimeSemantics(
    RuntimeExpressionEvaluator Expressions,
    ILetCoercionRuntimeSemanticsProvider LetCoercion,
    LetAssignmentEvaluator Assignments)
{
    private readonly ArrayBoundEvaluator _bounds = new(Expressions, LetCoercion);

    // what a statement acts on: the symbol a simple name resolves to, or the expression that a member access or an index is, the type it is
    // declared as when that is known, and the value it holds now. A Variant reference parameter given a variable of another type is declared as that
    // variable is (IsReferenced). An expression's subscripts are evaluated once for the statement (Place, LetAssignmentEvaluator.EvaluatePlace).
    private readonly record struct Target(Symbol? Symbol, ExpressionNode? Expression, VBType? Declared, VBTypedValue? Current, bool IsReferenced = false,
        List<RuntimeExpressionEvaluator.EvaluatedSubscripts>? Place = null);

    /// <summary>
    /// Executes a <c>ReDim</c> statement (<strong>MS-VBAL §5.4.3.3</strong>).
    /// </summary>
    /// <remarks>
    /// The bounds are evaluated here, at the statement, which is the whole reason a <c>ReDim</c> is a
    /// statement: <c>ReDim Grid(1 To n)</c> cannot be known before it runs.
    /// </remarks>
    /// <param name="session">The session whose storage the array is re-allocated in.</param>
    /// <param name="context">The evaluation context of the statement.</param>
    /// <param name="redim">The statement — one node per comma-separated target.</param>
    public RuntimeExecutionOutcome ExecuteRedim(
        IRuntimeSession session, RuntimeEvaluationContext context, RedimDeclarationNode redim)
    {
        // MS-VBA evaluates every bound before it looks at the target, a simple name too (observed in Excel): a call in a bound runs before the target's
        // subscripts and before error 10 of a locked array, and what it does to the array is what the ReDim then acts on. Inverted bounds are acted on
        // below, as what they do depends on the target.
        var hasBounds = TryEvaluateBounds(session, context, redim, out var bounds, out var boundsKnown, out var inverted, out var oneBelow, out var failure);
        if (!hasBounds && !inverted)
        {
            return failure;
        }

        // a simple name is the symbol it resolves to; anything else - a member access - is an expression.
        if (!TryResolveTarget(session, context, redim.IsSimpleName ? null : redim.Target, redim.Name, out var target, out var targetFailure))
        {
            return targetFailure;
        }

        // a Variant reference parameter given a variable that is no array - a Long, a String, an object - can't make it one, and one given an array of
        // another element type than the As clause states can't change the type it is declared with: MS-VBA raises 13 and the variable keeps what it
        // held, with Preserve too (observed in Excel).
        if (target.IsReferenced && (target.Declared is not (null or VBArrayType or VBVariantType)
            || target.Declared is VBArrayType { ItemType: var item } && ClauseTypeOf(session, context, redim) is { } clause && !IsSameType(item, clause)))
        {
            return Failed(redim, VBRuntimeErrorId.TypeMismatch, $"{redim.Name} is a variable of the type {target.Declared?.Name}");
        }

        // "If the redimensioned variable is currently locked by a ByRef formal parameter runtime Error 10 is raised" - which MS-VBA reads as an
        // element of it passed by reference, or a For Each over it (ICallStackFrame.LocksArray).
        if (IsLocked(session, target))
        {
            return Failed(redim, VBRuntimeErrorId.ThisArrayIsFixedOrTemporarilyLocked, $"{redim.Name} is locked");
        }

        // a resizable array parameter bound to a fixed-size array (a ReDim of the array itself is a compile error) can't resize it: MS-VBA raises 10, the
        // array keeping its bounds - with Preserve too (observed in Excel). A Variant that holds a copy of one is resized.
        if (target.Current is VBFixedSizeArrayValue)
        {
            return Failed(redim, VBRuntimeErrorId.ThisArrayIsFixedOrTemporarilyLocked, $"{redim.Name} is fixed");
        }

        if (!hasBounds)
        {
            // bounds whose upper is below their lower (MS-VBA, observed in Excel):
            // - a ReDim Preserve raises 9 and keeps the array, or 13 first for a Variant that holds no array;
            // - a ReDim of a variable declared as an array raises 9, and the array loses its dimensions;
            // - a ReDim of a Variant one below raises 9 and keeps what it held; further below, 7, and it is left Empty
            //   (vb6.exe too);
            // - a ReDim of a Variant parameter given a variable declared as an array is a Variant's, read from the parameter and not from the array it
            //   shares: one below raises 9 and the array keeps its bounds and elements, further below raises 7 and the array loses its dimensions, as it
            //   can't be left Empty. A parameter declared as an array is the array's.
            if (inverted && redim.IsPreserve && target.Declared is not VBArrayType && Unwrapped(target.Current) is not VBArrayValue)
            {
                return Failed(redim, VBRuntimeErrorId.TypeMismatch, $"{redim.Name} is not an array");
            }

            if (inverted && !redim.IsPreserve && !IsAMemberOfAnObject(session, context, target.Expression))
            {
                if (target.Declared is VBArrayType && !target.IsReferenced)
                {
                    var erased = Discard(session, context, redim, target);
                    return erased == RuntimeExecutionOutcome.Next ? failure : erased;
                }

                if ((target.Declared is VBVariantType || target.IsReferenced) && !oneBelow)
                {
                    var emptied = Discard(session, context, redim, target);
                    return emptied == RuntimeExecutionOutcome.Next ? Failed(redim, VBRuntimeErrorId.OutOfMemory, $"{redim.Name}: an upper bound below its lower bound") : emptied;
                }
            }

            return failure;
        }

        var stated = StatedItemTypeOf(session, context, redim, target);
        var array = Unwrapped(target.Current) as VBArrayValue;
        // an array that was never dimensioned has no bounds for Preserve to keep, nor an element: MS-VBA dimensions it (observed in Excel),
        // the first ReDim Preserve of a list that grows as it is added to.
        var keepsElements = redim.IsPreserve && array is { IsInitialized: true };
        var itemType = array is null ? stated ?? ItemTypeOf(target.Current)
            : keepsElements ? array.ItemType
            : stated ?? (array.IsInitialized ? array.ItemType : DeclaredItemType(target, array.ItemType));

        // an array of more elements than one of its type holds is out of memory, as is one whose elements there is no memory for: MS-VBA (64-bit) allocates
        // the 2,147,483,648 bytes of `ReDim b(2147483647) As Byte` and a billion Longs (observed in Excel). A ReDim that is out of memory has let go of what
        // the variable held, as MS-VBA's does: a variable declared as an array loses its dimensions, and a Variant is left Empty. A ReDim Preserve keeps it.
        RuntimeExecutionOutcome OutOfMemory(string detail)
        {
            var outOfMemory = Failed(redim, VBRuntimeErrorId.OutOfMemory, $"{redim.Name}: {detail}");
            if (redim.IsPreserve || IsAMemberOfAnObject(session, context, target.Expression))
            {
                return outOfMemory;
            }

            var discarded = Discard(session, context, redim, target);
            return discarded == RuntimeExecutionOutcome.Next ? outOfMemory : discarded;
        }

        var most = VBArrayValue.MaximumLengthOf(itemType);
        if (VBArrayValue.LengthOf(bounds) > most)
        {
            return OutOfMemory($"more than {most} elements");
        }

        // the array a ReDim makes is known - whatever the variable held before, and so whether it was known - unless its bounds are not: then
        // it has the shape its type assumes, and nothing that is read from it is known. (Its elements are the declared defaults either way.)
        VBArrayValue Redimensioned(VBArrayValue made) => boundsKnown ? made : (VBArrayValue)made.AsIndeterminate();

        if (array is null && redim.IsPreserve && target.Declared is not VBArrayType)
        {
            // "Runtime Error 13 is raised if the declared type of a redimensioned variable is Variant and its
            // value type is not an array" - which MS-VBA reads as a ReDim Preserve, the one that has the elements of an array to keep: a plain
            // ReDim makes the Variant an array whatever it held, a number, a String, an object or Null (observed in Excel),
            // and a ReDim Preserve of a Variant that holds no array raises 13, the Empty it starts as too, and leaves what it held.
            // A variable declared as an array that holds nothing yet is dimensioned.
            return Failed(redim, VBRuntimeErrorId.TypeMismatch, $"{redim.Name} is not an array");
        }

        if (keepsElements)
        {
            return Preserved(session, context, redim, target, array!, bounds, boundsKnown);
        }

        var resized = Resized(session, bounds, itemType);
        return ArrayMemory.TryReserve(session, resized)
            ? Store(session, context, redim, target, Redimensioned(resized))
            : OutOfMemory(NoMemory);
    }

    private const string NoMemory = "no memory for the elements";

    // what a ReDim that fails has let go of: a variable declared as an array, or a Variant parameter given one, is left with no dimensions, and a Variant
    // is left Empty.
    private RuntimeExecutionOutcome Discard(IRuntimeSession session, RuntimeEvaluationContext context, RedimDeclarationNode redim, Target target)
        => target.Declared is VBArrayType
            ? Store(session, context, redim, target,
                new VBResizableArrayValue([], DeclaredItemType(target, (Unwrapped(target.Current) as VBArrayValue)?.ItemType ?? VBVariantType.TypeInfo)))
            : StoreValue(session, context, redim, target, new VBVariantValue(VBEmptyValue.Empty));

    // an array of the new bounds, each element its default data value: a record's as a declared variable of it starts, in the cell the runtime keeps an
    // element of its type in (IVariableDefaults). A record's type is the one the session has now (DeclaredVariableDefaults.CurrentRecordOf).
    private static VBResizableArrayValue Resized(IRuntimeSession session, (int LBound, int UBound)[] bounds, VBType itemType)
    {
        var item = (session.Symbols.Defaults as DeclaredVariableDefaults)?.CurrentItemOf(itemType) ?? itemType;
        return new(bounds, item, session.Symbols.Defaults?.ElementDefaultOf(item), session.Symbols.Defaults?.ElementCellOf(item));
    }

    // MS-VBAL 5.4.3.3: a <redim-untyped-dcl> "has the same static semantics as if the text of its elements were parsed as an <untyped-variable-dcl>",
    // and a <redim-typed-variable-dcl> as a <typed-variable-dcl>: the As clause, or the type character, is the type of the elements. A variable declared
    // as a resizable array has that type already, which the clause can only repeat; a Variant is given the array the clause describes, so that
    // `ReDim v(1) As Long` makes it hold a Long(). Null when the statement states no type, or the target is not a Variant.
    private static VBType? StatedItemTypeOf(IRuntimeSession session, RuntimeEvaluationContext context, RedimDeclarationNode redim, Target target)
    {
        return target.Declared is VBArrayType ? null : ClauseTypeOf(session, context, redim);
    }

    // the same declared type, as a declaration states it: an enumeration is the declared type Long (MS-VBAL §5.2.3.4), and a LongPtr is equal to the type
    // it is an alias of (§2.2).
    private static bool IsSameType(VBType declared, VBType stated)
        => VBEnumType.AsDeclaredType(declared).Equals(VBEnumType.AsDeclaredType(stated))
            || string.Equals(VBEnumType.AsDeclaredType(declared).Name, VBEnumType.AsDeclaredType(stated).Name, StringComparison.OrdinalIgnoreCase);

    // the type the As clause or the type character of a ReDim states; null when it states none.
    private static VBType? ClauseTypeOf(IRuntimeSession session, RuntimeEvaluationContext context, RedimDeclarationNode redim)
    {
        if (redim.Children.OfType<AsTypeExpressionNode>().FirstOrDefault() is not { } asType)
        {
            return redim.TypeHint is { } hint && IntrinsicVBTypes.TryResolveTypeHint(hint, out var hinted) ? hinted : null;
        }

        // a name that resolves to no type is a compile error the static semantics report; the array is then what it would be without the clause.
        var typeName = asType.QualifierName is { } qualifier ? $"{qualifier}.{asType.TypeName}" : asType.TypeName;
        var type = DeclaredTypes.Resolve(session.Symbols.Resolver, typeName, context.Scope, session.Environment.Is64Bit,
            ProjectVisibility.Instance, ProjectVisibility.ProjectOf(session.Symbols, context.Scope));

        // MS-VBAL 5.2.3.1.4: `String * n` is the type String*n, its length a number or the name of a constant. One that is not a length is a compile error
        // (DeclaredSizeStaticSemantics).
        return asType.FixedLength is { } length && type is VBStringType && LengthOf(session.Symbols.Resolver, length, context.Scope) is { } characters
            && VBFixedStringType.IsValidLength(characters)
                ? new VBFixedStringType((int)characters)
                : type;
    }

    private static long? LengthOf(ISymbolResolver resolver, string length, Uri scope)
        => VBFixedStringType.TryParseLengthLiteral(length, out var written)
            ? written
            : ConstantBindings.LengthOf(resolver, resolver.ResolveValue(length, ScopeKind.Local, scope).Symbol);

    // a variable that an activation on the call stack has a ByRef parameter for is that parameter's for as long as the activation is: the array it holds is
    // what the callee may be reading, so another name for it cannot take its dimensions away. Re-dimensioning through the parameter itself is the
    // one way that is allowed - it is the very purpose of passing an array by reference.
    // what the target holds is an array some activation locks: one of its elements is passed by reference, or a For Each over it is running.
    private static bool IsLocked(IRuntimeSession session, Target target)
        => Unwrapped(target.Current) is VBArrayValue array && Execution.Frames.RuntimeCallStack.IsLocked(session.CallStack, array);

    // an array with no dimensions yet is every uninitialized array's own default, which knows nothing of the element type its
    // variable was declared with: `Dim a() As Long` is an array of Long, and so is what a ReDim of it makes.
    private static VBType DeclaredItemType(Target target, VBType fallback)
        => (target.Declared ?? target.Current?.TypeInfo) is VBArrayType { ItemType: var item } ? item : fallback;

    /// <summary>
    /// Executes an <c>Erase</c> statement (<strong>MS-VBAL §5.4.3.4</strong>).
    /// </summary>
    /// <remarks>
    /// "Reinitializes the elements of a fixed-size array to their default values, and removes the dimensions
    /// and data of a resizable array" — one statement with two behaviours, chosen by which kind of array it
    /// was given, because a fixed-size array has no dimensions it is allowed to lose.
    /// </remarks>
    /// <param name="session">The session whose storage the arrays live in.</param>
    /// <param name="context">The evaluation context of the statement.</param>
    /// <param name="statement">The statement, whose inputs are the <c>erase-list</c>.</param>
    public RuntimeExecutionOutcome ExecuteErase(
        IRuntimeSession session, RuntimeEvaluationContext context, KeywordStatementNode statement)
    {
        foreach (var input in statement.Inputs.OfType<ExpressionNode>())
        {
            // `Erase f()` erases the array `f()` is, which is `f` (MS-VBAL §5.6.13.1; MS-VBA, observed in Excel).
            var element = RuntimeExpressionEvaluator.TheArrayItself(session, context, input);

            // §5.4.3.4 allows any l-expression classified as a variable, property, function or unbound member: a simple name is a symbol, and
            // the rest - a member access, an element - are expressions.
            var name = element is SimpleNameExpressionNode simpleName ? simpleName.IdentifierName : element.ToString() ?? string.Empty;

            // a function named outside its own body - a property of a module too - is called, and what it returns is erased: an array it returns is a copy
            // nothing else holds, and anything else is error 13 (MS-VBA, observed in Excel). What cannot return an array is a compile error.
            if (NamesAFunction(session, context, element))
            {
                var returned = Expressions.Evaluate(session, element, context);
                if (!returned.IsSuccess)
                {
                    return returned.IsInternalError ? RuntimeExecutionOutcome.InternalError : RuntimeExecutionOutcome.Error(returned.ErrorInfo!);
                }

                if (Unwrapped(returned.Result) is not VBArrayValue)
                {
                    return Failed(statement, VBRuntimeErrorId.TypeMismatch, $"{name} returned no array");
                }

                continue;
            }

            if (!TryResolveTarget(session, context, element is SimpleNameExpressionNode ? null : element, name, out var target, out var targetFailure))
            {
                return targetFailure;
            }

            if (Unwrapped(target.Current) is not VBArrayValue array)
            {
                // "Runtime error 13 (Type mismatch) is raised if the declared type of an <erase-element> is
                // Variant and its value type is not an array."
                return Failed(statement, VBRuntimeErrorId.TypeMismatch, $"{name} is not an array");
            }

            // a locked array is not erased either (MS-VBA, recorded in Excel), whatever kind of array it is.
            if (IsLocked(session, target))
            {
                return Failed(statement, VBRuntimeErrorId.ThisArrayIsFixedOrTemporarilyLocked, $"{name} is locked");
            }

            // a member of an object is read as a value of its own, as a property is: what is erased is that value, and the member is as it was
            // (MS-VBA, recorded in Excel - `Erase obj.Loose` leaves the array it holds). A class exposes no array of its own (VBC09337).
            if (IsAMemberOfAnObject(session, context, target.Expression))
            {
                continue;
            }

            // "If the declared type is fixed size array every dependent variable ... is reset to standard
            // initial value of the declared array element type" - the dimensions stay, since a fixed-size
            // array's bounds are part of its declaration and nothing at run time may change them.
            // A Variant that holds a copy of one holds no fixed-size array, as for a ReDim of it (ExecuteRedim): what is one is the variable itself, or
            // what a Variant reference parameter was given (MS-VBA, observed in Excel).
            var outcome = target.Current is VBFixedSizeArrayValue fixedSize
                ? Wiped(session, context, statement, target, fixedSize)
                // "this data value is set to be an empty array with the same element type" - dimensions gone.
                : Store(session, context, statement, target, new VBResizableArrayValue([], array.ItemType));

            if (outcome.Kind is not RuntimeExecutionOutcomeKind.Next)
            {
                return outcome;
            }
        }

        return RuntimeExecutionOutcome.Next;
    }

    // a function, by its name or qualified by its module, that is not the procedure being run - or a property of a module.
    private bool NamesAFunction(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode element)
    {
        var symbol = element switch
        {
            SimpleNameExpressionNode name => session.Symbols.Resolver.ResolveValue(name, ScopeKind.Local, context.Scope).Symbol,
            MemberAccessExpressionNode access => Expressions.ResolveNamespaceQualified(session, context, access),
            _ => null,
        };

        return symbol is SDK.Model.Symbols.VBProject.VBFunctionMemberSymbol or SDK.Model.Symbols.VBProject.VBPropertyGetMemberSymbol
            && symbol.Uri.AbsoluteUri != context.Scope.AbsoluteUri
            && MemberParameters.Of((VBTypeMemberSymbol)symbol) is not [{ IsImplicitMe: true }, ..];
    }

    // classified by the type the owner is declared as, without evaluating it again. A Variant owner is one too: what it holds is an object by the time the
    // member is read, which the read raises 424 for if it is not - a member of a declared class or of an Object is not re-dimensioned at all (a compile
    // error, StatementStaticSemanticsEvaluator), but is erased as a value.
    private static bool IsAMemberOfAnObject(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode? expression)
        => expression is MemberAccessExpressionNode { Owner: { } owner }
            && RuntimeExpressionEvaluator.DeclaredTypeOfOwner(session, context, owner) is VBClassType or VBObjectType or VBVariantType;

    // the symbol a simple name resolves to, or the expression a member access or an element is - and what it holds, which is the array.
    private bool TryResolveTarget(
        IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode? expression, string name,
        out Target target, out RuntimeExecutionOutcome failure)
    {
        target = default;
        failure = RuntimeExecutionOutcome.Next;

        // `Mod2.Items` is the variable its bare name is, named through its module (MS-VBAL §5.6.12): a symbol, and not a member of a value.
        var qualified = expression is MemberAccessExpressionNode access ? Expressions.ResolveNamespaceQualified(session, context, access) : null;
        if (expression is not null && qualified is null)
        {
            if (Assignments.EvaluatePlace(session, context, expression, out var place) is { } unresolved)
            {
                failure = unresolved;
                return false;
            }

            var evaluated = Assignments.EvaluateResolved(session, context, expression, place);
            if (!evaluated.IsSuccess)
            {
                failure = evaluated.IsInternalError ? RuntimeExecutionOutcome.InternalError : RuntimeExecutionOutcome.Error(evaluated.ErrorInfo!);
                return false;
            }

            target = new(null, expression, DeclaredTypeAt(session, context, expression, place), evaluated.Result, Place: place);
            return true;
        }

        if ((qualified ?? session.Symbols.Resolver.ResolveValue(name, ScopeKind.Local, context.Scope).Symbol) is not { } symbol)
        {
            failure = RuntimeExecutionOutcome.InternalError;
            return false;
        }

        // MS-VBAL §5.3.1.11: a Variant reference parameter given a variable of another type is that variable - `Grow arr` of `Grow(a As Variant)` with
        // `Dim arr() As Long` re-dimensions arr, which stays a Long() (MS-VBA, observed in Excel), and raises 10 for a fixed-size one.
        VBType? referenced = null;
        var isReferenced = session.CallStack.Current is { } frame && frame.TryGetReferencedType(symbol, out referenced);
        var declared = isReferenced ? referenced : (symbol as ITypedSymbol)?.ResolvedType;

        // the result variable of the function the statement is in is its activation's, and no symbol's storage (MS-VBAL §5.3.1).
        var current = LetAssignmentEvaluator.ResultFrameOf(session, context, symbol) is { } resultFrame
            ? resultFrame.ReturnValue
            : declared?.CreateValue(session.Symbols.Resolver.GetValue(symbol).ForReading());

        target = new(symbol, null, declared, current, isReferenced);
        return true;
    }

    // the type a target that is an expression is declared as, which the owner it is read from says. A member of an object is not written back (StoreValue):
    // its type decides nothing, and its owner, which can be a call, is not evaluated again for it.
    private VBType? DeclaredTypeAt(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode expression,
        List<RuntimeExpressionEvaluator.EvaluatedSubscripts>? place)
        => IsAMemberOfAnObject(session, context, expression)
            ? null
            : Assignments.AtPlace(place, uses: 1, () => Assignments.TryGetDeclaredType(session, context, expression, out var declared) ? declared : null);

    // "Each element in the array is reset to the default value for its data type" - in place, the array
    // itself keeping the identity and the bounds its declaration gave it.
    private RuntimeExecutionOutcome Wiped(
        IRuntimeSession session, RuntimeEvaluationContext context, StatementNode statement, Target target, VBFixedSizeArrayValue array)
    {
        // what the elements held is let go of; each is given a cell of its own holding the default - the type's default value is one value every
        // caller shares, and an element written in place through its handle would write the default of every other. A record element is reset where
        // it is, field by field: its fixed-size array fields keep the bounds its declaration gave them, and an element never made is made as a
        // declared variable of the type starts (IVariableDefaults.ElementDefaultOf). The bytes of elements held as bytes are cleared.
        var held = ObjectReferences.HeldBy(InvalidBindingHandle.Default, array);
        if (array.ItemType is VBUserDefinedType || array.ElementEncoding is not RecordFieldEncoding.None)
        {
            array.ResetElements();
        }
        else
        {
            var initial = array.ItemType.DefaultValue;
            var elementCell = session.Symbols.Defaults?.ElementCellOf(array.ItemType);
            for (var flat = 0; flat < array.Length; flat++)
            {
                array.TrySetElementAt(flat, elementCell?.Invoke()
                    ?? (initial.Handle is ValueBindingHandle ? BindingKnowledge.NewCell(initial.RuntimeValue, isKnown: true) : initial.Handle));
            }
        }

        ObjectReferences.Release(session, held);

        // what the array holds no longer depends on what it held, so it is known again, which an array that was read as not known has to be told.
        return array.IsIndeterminate
            ? Store(session, context, statement, target, (VBArrayValue)array.AsKnown())
            : RuntimeExecutionOutcome.Next;
    }

    // "If the Preserve keyword is present, a <redim-statement> can only change the upper bound of the last
    // dimension of an array and the number of dimensions might not be changed. Attempting to change the lower
    // bound of any dimension, the upper bound of any dimension other than the last dimension or the number of
    // dimensions will result in Error 9."
    private RuntimeExecutionOutcome Preserved(
        IRuntimeSession session, RuntimeEvaluationContext context, RedimDeclarationNode redim, Target target,
        VBArrayValue array, (int LBound, int UBound)[] bounds, bool boundsKnown)
    {
        // what is preserved is what the array held, and its shape is what the rules below are about: neither is known if the array was read as not
        // known, nor are the bounds it is given if they are not - and an error that is raised because of a shape that is only assumed is not known to happen.
        var isKnown = boundsKnown && !array.IsIndeterminate;

        if (isKnown && array.Rank != bounds.Length)
        {
            return Failed(redim, VBRuntimeErrorId.SubscriptOutOfRange, "Preserve cannot change the number of dimensions");
        }

        for (var dimension = 0; isKnown && dimension < bounds.Length; dimension++)
        {
            var changedLower = array.Dimensions[dimension].LowerBound != bounds[dimension].LBound;
            var changedUpper = array.Dimensions[dimension].UpperBound != bounds[dimension].UBound;

            if (changedLower || (changedUpper && dimension != bounds.Length - 1))
            {
                return Failed(redim, VBRuntimeErrorId.SubscriptOutOfRange,
                    "Preserve can only change the upper bound of the last dimension");
            }
        }

        var resized = Resized(session, bounds, array.ItemType);
        if (!ArrayMemory.TryReserve(session, resized))
        {
            return Failed(redim, VBRuntimeErrorId.OutOfMemory, $"{redim.Name}: {NoMemory}");
        }

        // "If a <redim-statement> containing the keyword Preserve results in more elements in a dimension,
        // each of the extra elements is set to its default data value" - which they already are; and an element
        // now outside the bounds is simply not copied, its data value discarded. Of a shape that is only assumed, nothing may be kept: the array made is
        // not known.
        _ = resized.TryPreserveFrom(array);

        return Store(session, context, redim, target, isKnown ? resized : (VBArrayValue)resized.AsIndeterminate());
    }

    // TODO raise error 10 ("This array is fixed or temporarily locked") when the variable is currently
    // aliased by a ByRef parameter, which MS-VBAL §5.4.3.3 requires. Nothing models that lock yet.
    private RuntimeExecutionOutcome Store(
        IRuntimeSession session, RuntimeEvaluationContext context, StatementNode statement, Target target, VBArrayValue array)
    {
        // a Variant-declared variable stores a Variant, whatever it holds: its declared type is what reads
        // the value back, and VBVariantType can only read a Variant. Storing the bare array would make the
        // very next read of the variable throw.
        var variant = target.Declared is VBVariantType || target.Current is VBVariantValue;
        return StoreValue(session, context, statement, target, variant ? new VBVariantValue(array) : array);
    }

    // what the variable is given: the array a ReDim made, or the Empty a Variant is left as.
    private RuntimeExecutionOutcome StoreValue(
        IRuntimeSession session, RuntimeEvaluationContext context, StatementNode statement, Target target, VBTypedValue stored)
    {
        // a member of an object is read as a value of its own, and what is made of it is not written back (MS-VBA, recorded in Excel: `ReDim v.Loose(3)`
        // with an object in v leaves the member as it was).
        if (IsAMemberOfAnObject(session, context, target.Expression))
        {
            return RuntimeExecutionOutcome.Next;
        }

        // a target that is an expression is written the way an assignment to it is: through the field of the record, or the element of the array.
        if (target.Expression is { } expression)
        {
            return Assignments.AssignResolved(session, context, statement, expression, target.Place, expression, stored);
        }

        if (LetAssignmentEvaluator.ResultFrameOf(session, context, target.Symbol!) is Execution.Frames.CallStackFrame resultFrame)
        {
            resultFrame.ReturnValue = ObjectReferences.AssignResult(session, resultFrame.ResultCell, stored);
            return RuntimeExecutionOutcome.Next;
        }

        // the elements the variable held are let go of, and the ones it holds now - kept by Preserve - are held by it (MS-VBAL §5.3.1.10).
        var resolver = session.Symbols.Resolver;

        // a variable that has storage keeps it: the new array is written where the variable is, which is where a parameter that is another name for
        // it reads it too - a whole array passed by reference is not locked (ICallStackFrame.LocksArray), and sees what a ReDim of the variable gives it.
        if (resolver.TryGetAddress(target.Symbol!, out _) && resolver.GetValue(target.Symbol!) is { } existing
            && existing.BindingCapabilities.HasFlag(BindingCapabilities.SetValue))
        {
            var held = ObjectReferences.HeldIn(session, existing);
            existing.Store(resolver, SymbolAddressTable.BoxedValue(stored), !stored.IsIndeterminate);
            ObjectReferences.Rebind(session, existing, held);
            return RuntimeExecutionOutcome.Next;
        }

        var before = resolver.TryGetAddress(target.Symbol!, out _) ? ObjectReferences.HeldIn(session, resolver.GetValue(target.Symbol!)) : ObjectReferences.Held.None;
        if (!resolver.TryAllocate(target.Symbol!, stored, out _))
        {
            return RuntimeExecutionOutcome.InternalError;
        }

        ObjectReferences.Rebind(session, resolver.GetValue(target.Symbol!), before);
        return RuntimeExecutionOutcome.Next;
    }

    private bool TryEvaluateBounds(
        IRuntimeSession session, RuntimeEvaluationContext context, RedimDeclarationNode redim,
        out (int LBound, int UBound)[] bounds, out bool isKnown, out bool inverted, out bool oneBelow, out RuntimeExecutionOutcome failure)
    {
        bounds = [];
        isKnown = true;
        inverted = false;
        oneBelow = false;
        failure = RuntimeExecutionOutcome.Next;

        if (redim.Bounds is not { Dimensions.IsDefaultOrEmpty: false } declared)
        {
            // `ReDim a()` gives no dimensions at all, which leaves the array uninitialized - the same state
            // Erase puts a resizable one back into.
            return true;
        }

        // an omitted lower bound is the module's own Option Base (MS-VBAL §5.2.1.2), which rides on the
        // executing frame's directives along with the other module dials.
        var optionBase = session.CallStack.Current?.Directives.Base ?? 0;

        var evaluated = new (int, int)[declared.Dimensions.Length];
        var invertedFailure = RuntimeExecutionOutcome.Next;
        for (var dimension = 0; dimension < declared.Dimensions.Length; dimension++)
        {
            var spec = declared.Dimensions[dimension];

            var lower = optionBase;
            var dimensionKnown = true;
            if (spec.LowerBound is { } lowerBound)
            {
                if (!TryEvaluateSubscript(session, context, lowerBound, out lower, out var lowerKnown, out failure))
                {
                    return false;
                }

                dimensionKnown &= lowerKnown;
            }

            if (!TryEvaluateSubscript(session, context, spec.UpperBound, out var upper, out var upperKnown, out failure))
            {
                return false;
            }

            dimensionKnown &= upperKnown;
            isKnown &= dimensionKnown;

            if (upper < lower)
            {
                // inverted bounds are error 9 - unless a bound is not known: the one it assumes may be what inverts them. The array then has
                // the one element its lower bound gives it, which nothing read from it relies on. An upper bound one below the lower gives the
                // dimension no element, which a Variant is told apart by: any dimension of it, the second deciding (observed in Excel):
                // every bound is evaluated, then the first inverted dimension's error raised. A bound after an inverted dimension is evaluated too, its
                // side effects with it, and one that is no number raises 13, or 6 when it overflows, rather than the 9.
                if (dimensionKnown)
                {
                    oneBelow |= upper == lower - 1;
                    if (!inverted)
                    {
                        inverted = true;
                        invertedFailure = Failed(redim, VBRuntimeErrorId.SubscriptOutOfRange, $"{lower} To {upper}");
                    }

                    continue;
                }

                upper = lower;
            }

            evaluated[dimension] = (lower, upper);
        }

        if (inverted)
        {
            failure = invertedFailure;
            return false;
        }

        bounds = evaluated;
        return true;
    }

    private bool TryEvaluateSubscript(
        IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode expression,
        out int value, out bool isKnown, out RuntimeExecutionOutcome failure)
        => _bounds.TryEvaluate(session, context, expression, out value, out isKnown, out failure);

    // a ReDim of a Variant that held nothing keeps Variant elements, which is what a Variant array is.
    private static VBType ItemTypeOf(VBTypedValue? current)
        => Unwrapped(current) is VBArrayValue array ? array.ItemType : VBVariantType.TypeInfo;

    private static VBTypedValue? Unwrapped(VBTypedValue? value)
    {
        while (value is VBVariantValue { TypedValue: { } wrapped })
        {
            value = wrapped;
        }

        return value;
    }

    private static RuntimeExecutionOutcome Failed(StatementNode statement, VBRuntimeErrorId error, string detail)
        => RuntimeExecutionOutcome.Error(VBRuntimeErrorInfo.For(error, statement.SourceLocation, detail));
}
