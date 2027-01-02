using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.External;
using RDCore.Runtime.Execution.Frames;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.Runtime.Semantics.Statements;
using RDCore.Runtime.StdLib;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using System.Diagnostics.CodeAnalysis;

namespace RDCore.Runtime.Compiled;

// a call of a function of the standard library inside an expression, made by compiled code as the interpreter makes it.
public sealed partial class CompiledActivation
{
    /// <summary>
    /// Calls the function of the standard library numbered <paramref name="library"/> of the body (<see cref="CompiledBody.Libraries"/>), given the first
    /// <paramref name="count"/> of <paramref name="first"/>, <paramref name="second"/> and <paramref name="third"/>, for what it returns of a scalar type: as
    /// the interpreter calls it, through the function's binding, each argument held in a <c>Variant</c> of its own subtype or, for a parameter of a scalar
    /// type, the value compiled code let-coerced to that type (MS-VBAL §5.3.1.11), and a parameter given none given what an omitted argument is. The
    /// function runs with the session's locale, as it does when the interpreter calls it. The instruction at <paramref name="pc"/> is the one that
    /// makes the call, which the frame says while the function runs.
    /// </summary>
    /// <param name="pc">The offset of the instruction that makes the call.</param>
    /// <param name="library">The number of the call among the body's libraries.</param>
    /// <param name="count">How many arguments the call is given.</param>
    /// <param name="first">The first argument, when it is given one.</param>
    /// <param name="second">The second argument, when it is given two.</param>
    /// <param name="third">The third argument, when it is given three.</param>
    /// <param name="firstValue">
    /// What the Variant variable given as the first argument holds (<see cref="VariantOperations.ValueOf"/>), given in place of <paramref name="first"/>;
    /// <see langword="null"/> when the argument is <paramref name="first"/>.
    /// </param>
    /// <param name="secondValue">The same, for the second argument.</param>
    /// <param name="thirdValue">The same, for the third argument.</param>
    /// <param name="kind">The kind of what the function returns.</param>
    /// <param name="integral">What the function returned, when <paramref name="kind"/> is integral.</param>
    /// <param name="floating">What the function returned, when <paramref name="kind"/> is floating-point.</param>
    /// <returns>
    /// Whether the call returned a payload of <paramref name="kind"/>. When not, the interpreter is given the call (<see cref="AfterFailedCall"/>), with the
    /// error the function raised, or to make it as it always does.
    /// </returns>
    public bool CallLibrary(int pc, int library, int count, VariantPayload first, VariantPayload second, VariantPayload third,
        IRuntimeValue? firstValue, IRuntimeValue? secondValue, IRuntimeValue? thirdValue, ScalarKind kind,
        out long integral, out double floating)
    {
        (integral, floating) = (0, 0);
        if (!TryCallLibrary(pc, library, receiver: null, count, first, second, third, firstValue, secondValue, thirdValue, out var payload)
            || ScalarKinds.Of(payload.Type) is var returned && returned != kind
                // the size of a variable, which the library returns as a Long, and the call is an Integer of (RuntimeExpressionEvaluator.OfResultType).
                && !(kind is ScalarKind.Integer && returned is ScalarKind.Long && payload.Integral is >= short.MinValue and <= short.MaxValue))
        {
            return false;
        }

        (integral, floating) = (payload.Integral, payload.Floating);
        return true;
    }

    /// <summary>
    /// Calls the function of the standard library numbered <paramref name="library"/> of the body for the <c>Variant</c> it returns, as
    /// <see cref="CallLibrary"/> calls one: <paramref name="value"/> is the payload the <c>Variant</c> holds, of its own subtype.
    /// </summary>
    /// <param name="pc">The offset of the instruction that makes the call.</param>
    /// <param name="library">The number of the call among the body's libraries.</param>
    /// <param name="count">How many arguments the call is given.</param>
    /// <param name="first">The first argument, when it is given one.</param>
    /// <param name="second">The second argument, when it is given two.</param>
    /// <param name="third">The third argument, when it is given three.</param>
    /// <param name="firstValue">
    /// What the Variant variable given as the first argument holds (<see cref="VariantOperations.ValueOf"/>), given in place of <paramref name="first"/>;
    /// <see langword="null"/> when the argument is <paramref name="first"/>.
    /// </param>
    /// <param name="secondValue">The same, for the second argument.</param>
    /// <param name="thirdValue">The same, for the third argument.</param>
    /// <param name="value">What the <c>Variant</c> the function returned holds, when it holds a value of a scalar type.</param>
    /// <returns>
    /// Whether the <c>Variant</c> holds a value of a scalar type. When not, the interpreter is given the call (<see cref="AfterFailedCall"/>), with the error
    /// the function raised, or to make it as it always does.
    /// </returns>
    public bool CallLibraryVariant(int pc, int library, int count, VariantPayload first, VariantPayload second, VariantPayload third,
        IRuntimeValue? firstValue, IRuntimeValue? secondValue, IRuntimeValue? thirdValue, out VariantPayload value)
    {
        value = default;
        if (!TryCallLibrary(pc, library, receiver: null, count, first, second, third, firstValue, secondValue, thirdValue, out var payload))
        {
            return false;
        }

        value = new VariantPayload(payload);
        return true;
    }

    /// <summary>
    /// Calls the function of the standard library numbered <paramref name="library"/> of the body for the <c>String</c> it returns, given its arguments as
    /// <see cref="CallLibrary"/> calls one.
    /// </summary>
    /// <param name="pc">The offset of the instruction that makes the call.</param>
    /// <param name="library">The number of the call among the body's libraries.</param>
    /// <param name="count">How many arguments the call is given.</param>
    /// <param name="first">The first argument, when it is given one.</param>
    /// <param name="second">The second argument, when it is given two.</param>
    /// <param name="third">The third argument, when it is given three.</param>
    /// <param name="firstValue">
    /// What is given in place of <paramref name="first"/>: what a Variant variable holds (<see cref="VariantOperations.ValueOf"/>), or a <c>Variant</c>
    /// holding a String (<see cref="TextArgument"/>); <see langword="null"/> when the argument is <paramref name="first"/>.
    /// </param>
    /// <param name="secondValue">The same, for the second argument.</param>
    /// <param name="thirdValue">The same, for the third argument.</param>
    /// <param name="text">The text the function returned; of a whole number (<c>IIf</c>), its digits, as the let-coercion writes it.</param>
    /// <returns>
    /// Whether the function returned a String compiled code holds, or a whole number. When not, the interpreter is given the call
    /// (<see cref="AfterFailedCall"/>), with the error the function raised, or to make it as it always does.
    /// </returns>
    public bool TryCallLibraryVariantText(int pc, int library, int count, VariantPayload first, VariantPayload second, VariantPayload third,
        IRuntimeValue? firstValue, IRuntimeValue? secondValue, IRuntimeValue? thirdValue, out string? text)
    {
        text = null;
        if (!TryCallLibraryValue(pc, library, receiver: null, count, first, second, third, firstValue, secondValue, thirdValue, out var value)
            || value is VBStringValue { TrailingByte: not null })
        {
            return false;
        }

        if (value is VBStringValue returned)
        {
            text = returned.Value;
            return true;
        }

        return ScalarKinds.Of(value.TypeInfo) is not null && ScalarPayload.TryOf(value.TypeInfo, value.RuntimeValue, out var payload)
            && VariantOperations.TryWriteWhole(payload, out text);
    }

    /// <summary>
    /// A <c>Variant</c> holding <paramref name="text"/>, as the interpreter gives a <c>String</c> to a <c>Variant</c> parameter passed by value
    /// (MS-VBAL §5.5.1.2.12): what a call of a function of the standard library is given in place of an argument's payload.
    /// </summary>
    /// <param name="text">The text of the argument; <see langword="null"/> for a null String.</param>
    /// <returns>The <c>Variant</c>'s runtime value.</returns>
    public static IRuntimeValue TextArgument(string? text)
        => VariantCell.Holding(VBStringType.TypeInfo, (text is null ? VBStringValue.VBNullString : new VBStringValue(text)).RuntimeValue);

    /// <summary>
    /// <paramref name="text"/>, as the interpreter gives a <c>String</c> to a <c>String</c> parameter passed by value: what a call of a function of the
    /// standard library is given in place of an argument's payload.
    /// </summary>
    /// <param name="text">The text of the argument; <see langword="null"/> for a null String.</param>
    /// <returns>The String's runtime value.</returns>
    public static IRuntimeValue StringArgument(string? text) => (text is null ? VBStringValue.VBNullString : new VBStringValue(text)).RuntimeValue;

    /// <summary>
    /// What the <c>Variant</c> parameter or variable in <paramref name="slot"/> holds when the frame holds it in no Variant's cell
    /// (<see cref="VariantCellOf"/>): a parameter passed an object, an array or a record by value; or a parameter passed by reference a variable of another
    /// type (<c>CallStackFrame.TryGetReferencedType</c>), a <c>String</c> of variable length or a variable of a scalar type, which reads as a <c>Variant</c>
    /// holding what that variable holds, as the interpreter reads it (MS-VBAL §5.3.1.11).
    /// </summary>
    /// <param name="slot">The slot of the parameter or variable.</param>
    /// <returns>
    /// <see langword="null"/> when the frame holds no <c>Variant</c> there, or one whose value is unknown or holds an array or a record, or the parameter
    /// is a second name for a variable of any other type: the interpreter is then given the call.
    /// </returns>
    public IRuntimeValue? VariantValueOf(int slot)
    {
        var frame = Frame;
        var symbol = _body.SlotSymbols[slot];
        if (!(frame.TryGetSlotCell(slot, out var cell) || frame.TryResolve(symbol, out cell)))
        {
            return null;
        }

        if (cell is VariantCell)
        {
            return VariantOperations.ValueOf(cell);
        }

        if (cell is IKnowledgeBinding { IsKnown: false })
        {
            return null;
        }

        if (frame.TryGetReferencedType(symbol, out var referenced))
        {
            return referenced is VBStringType and not VBFixedStringType || ScalarPayload.IsScalar(referenced) ? VariantCell.Holding(referenced, cell.Value) : null;
        }

        return cell.Value is VBRuntimeVariantValue { WrappedValue.TypeInfo: not (VBArrayType or VBUserDefinedType) } held ? held : null;
    }

    // the call made, and what it returned: a Variant is what it holds, a value of a scalar type a payload of its subtype; anything else (Null, Empty, a
    // String, an object, an array, a record) is the interpreter's, which assigns it as the statement says. Only the value of a scalar is read: an array
    // and a record have no binding of one value to read.
    private bool TryCallLibrary(int pc, int library, IObjectInstance? receiver, int count, VariantPayload first, VariantPayload second, VariantPayload third,
        IRuntimeValue? firstValue, IRuntimeValue? secondValue, IRuntimeValue? thirdValue, out ScalarPayload payload)
    {
        payload = default;
        return TryCallLibraryValue(pc, library, receiver, count, first, second, third, firstValue, secondValue, thirdValue, out var value)
            && ScalarKinds.Of(value.TypeInfo) is not null && ScalarPayload.TryOf(value.TypeInfo, value.RuntimeValue, out payload);
    }

    // the call made, and what it returned (for a Variant, what it holds); none when the call failed, or returned nothing. A member of a class is called on
    // the receiver, given before the arguments as the interpreter gives it (InvokeProcedureFrom), and is the member of the receiver's class (MemberOn); a
    // receiver with none makes the call the interpreter's.
    private bool TryCallLibraryValue(int pc, int library, IObjectInstance? receiver, int count, VariantPayload first, VariantPayload second,
        VariantPayload third, IRuntimeValue? firstValue, IRuntimeValue? secondValue, IRuntimeValue? thirdValue, [NotNullWhen(true)] out VBTypedValue? value)
        => TryCallLibraryValue(pc, library, receiver, count, first, second, third, firstValue, secondValue, thirdValue, out value, out _);

    // what a library's call that failed did: the error of one that keeps something, which is not made again. The error of any other is the interpreter's to
    // raise, which runs the instruction again: it writes the items of a Debug.Print before the one that fails (MS-VBAL §5.4.5.8), and decides what Abs of the
    // least value of a type is by how the call is written (AbsOfTheLeast).
    private void FailToCall(CompiledLibraryCall called, RuntimeSemanticsEvaluationResult failed)
    {
        if (called.KeepsSomething)
        {
            Fail(failed);
        }
    }

    // the same, and what the call returned as it returned it (returned): a Variant, not what it holds.
    private bool TryCallLibraryValue(int pc, int library, IObjectInstance? receiver, int count, VariantPayload first, VariantPayload second,
        VariantPayload third, IRuntimeValue? firstValue, IRuntimeValue? secondValue, IRuntimeValue? thirdValue, [NotNullWhen(true)] out VBTypedValue? value,
        out VBTypedValue? returned)
    {
        (value, returned) = (null, null);
        if (MadeLibraryCall(pc, library, receiver, count, first, second, third, firstValue, secondValue, thirdValue) is not { } result)
        {
            return false;
        }

        if (!result.IsSuccess)
        {
            FailToCall(_body.Libraries[library], result);
            return false;
        }

        returned = result.Result;
        value = result.Result is VBVariantValue { TypedValue: { } inner } ? inner : result.Result;
        return value is not null;
    }

    /// <summary>
    /// Makes the call statement of the procedure of an extension's library numbered <paramref name="library"/> of the body (MS-VBAL §5.4.2.1), given its
    /// arguments as <see cref="CallLibrary"/> gives them: what it returns, whatever it is, is let go of, and the call is not made again.
    /// </summary>
    /// <param name="pc">The offset of the statement.</param>
    /// <param name="library">The number of the call among the body's libraries.</param>
    /// <param name="count">How many arguments the call is given.</param>
    /// <param name="first">The first argument, when it is given one.</param>
    /// <param name="second">The second argument, when it is given two.</param>
    /// <param name="third">The third argument, when it is given three.</param>
    /// <param name="firstValue">What the Variant variable given as the first argument holds, given in place of <paramref name="first"/>.</param>
    /// <param name="secondValue">The same, for the second argument.</param>
    /// <param name="thirdValue">The same, for the third argument.</param>
    /// <returns>
    /// Whether the call was made and succeeded. When not, the error it raised is the activation's handler's (<see cref="AfterFailedCall"/>); a call that was
    /// not made is the interpreter's.
    /// </returns>
    public bool CallLibraryStatement(int pc, int library, int count, VariantPayload first, VariantPayload second, VariantPayload third,
        IRuntimeValue? firstValue, IRuntimeValue? secondValue, IRuntimeValue? thirdValue)
    {
        if (MadeLibraryCall(pc, library, receiver: null, count, first, second, third, firstValue, secondValue, thirdValue) is not { } result)
        {
            return false;
        }

        if (!result.IsSuccess)
        {
            Fail(result);
            return false;
        }

        return true;
    }

    // the call made, given its arguments as the interpreter gives them, and what came of it; none when it was not made: a receiver with no such member makes
    // the call the interpreter's, and an omitted argument that failed is the call's failure (Fail).
    private RuntimeSemanticsEvaluationResult? MadeLibraryCall(int pc, int library, IObjectInstance? receiver, int count, VariantPayload first,
        VariantPayload second, VariantPayload third, IRuntimeValue? firstValue, IRuntimeValue? secondValue, IRuntimeValue? thirdValue)
    {
        SetLibraryCall(pc, library);
        (_failed, _suspensionsBeforeCall) = (null, Suspensions);
        var called = _body.Libraries[library];
        if ((called.OnAnObject ? MemberOn(called, receiver) : called.Function) is not { } function)
        {
            return null;
        }

        var before = called.OnAnObject ? 1 : 0;
        var arguments = new IRuntimeValue[before + called.Parameters.Length];
        if (called.OnAnObject)
        {
            arguments[0] = new VBObjectValue(receiver!.ObjectId).RuntimeValue;
        }

        for (var i = 0; i < called.Parameters.Length; i++)
        {
            // a Variant variable given to a Variant parameter is given what it held when the argument was evaluated.
            if (i < count)
            {
                arguments[before + i] = i switch
                {
                    0 => firstValue ?? Given(called, i, first),
                    1 => secondValue ?? Given(called, i, second),
                    2 => thirdValue ?? Given(called, i, third),
                    _ => _argumentsPastThree![i],
                };
                continue;
            }

            var omitted = _executor.Expressions.OmittedArgument(_session, called.Parameters[i]);
            if (!omitted.IsSuccess)
            {
                FailToCall(called, omitted);
                return null;
            }

            arguments[before + i] = omitted.Result!.RuntimeValue;
        }

        return _executor.Expressions.Bindings is { } bindings ? LibraryCall(bindings, called, function, arguments) : null;
    }

    // a parameter of a scalar type is given the value compiled code let-coerced to it, as the interpreter gives it; a Variant one, a Variant.
    private static IRuntimeValue Given(CompiledLibraryCall called, int parameter, VariantPayload argument)
    {
        var given = argument.Value;
        return called.Parameters[parameter].ResolvedType is VBVariantType ? VariantCell.Holding(given.Type, given.Box()) : given.Box();
    }

    // the arguments past the third of the call of a library compiled code is about to make, by the number of their parameter.
    private IRuntimeValue[]? _argumentsPastThree;

    /// <summary>
    /// Gives an argument past the third to the call of a function of the standard library that compiled code makes next (<see cref="CallLibrary"/> and the
    /// calls given their arguments as it is), once every argument is evaluated.
    /// </summary>
    /// <param name="library">The number of the call among the body's libraries.</param>
    /// <param name="parameter">The position of the argument's parameter, from 3.</param>
    /// <param name="argument">The argument.</param>
    /// <param name="value">What is given in place of <paramref name="argument"/>, as <see cref="CallLibrary"/> is given it.</param>
    public void GiveLibraryArgument(int library, int parameter, VariantPayload argument, IRuntimeValue? value)
    {
        var called = _body.Libraries[library];
        if (_argumentsPastThree is not { } given || given.Length < called.Parameters.Length)
        {
            _argumentsPastThree = given = new IRuntimeValue[called.Parameters.Length];
        }

        given[parameter] = value ?? Given(called, parameter, argument);
    }

    // the call of a function of the standard library compiled code makes: straight to the library when nothing needs to see the call
    // (ExternalCallPipeline.TryCallLibraryDirectly, TryCallLibraryMemberDirectly), through the pipeline otherwise. A procedure of an extension's library is
    // called through the pipeline with where it is written: the interpreter's caller is located at the call (ExtensionLibraryCallProvider.Dispatch), and
    // compiled code may be running with no frame made of it.
    private RuntimeSemanticsEvaluationResult LibraryCall(
        ICallableBindingFactory bindings, CompiledLibraryCall called, VBTypeMemberSymbol function, IRuntimeValue[] arguments)
    {
        _body.CountLibraryCall();
        if (called.IsExtension && bindings is RuntimeCallableBindingFactory { External: { } external })
        {
            return external.Invoke(new ExternalCallRequest(function, arguments, called.Site), _session.Symbols.Resolver);
        }

        return bindings is RuntimeCallableBindingFactory { External: ExternalCallPipeline pipeline }
            && (called.OnAnObject
                ? pipeline.TryCallLibraryMemberDirectly(function, arguments, _session.Symbols.Resolver, out var direct)
                : pipeline.TryCallLibraryDirectly(function, arguments, _session.Symbols.Resolver, out direct))
                ? direct
                : bindings.ForMember(function).Call(_session.Symbols.Resolver, arguments);
    }

    // the member of the receiver's class the interpreter calls for the member compiled code calls, by its name or as the default member (MS-VBAL §5.6.12,
    // §5.6.13): the same member of the library, which its key names, whatever declaration of the class the call was bound through. None for Nothing,
    // which is error 91, and for an object of a class with no such member: the call is then the interpreter's.
    private static VBTypeMemberSymbol? MemberOn(CompiledLibraryCall called, IObjectInstance? receiver)
    {
        if (receiver is null)
        {
            return null;
        }

        var key = called.Function.GetProperty(SymbolProperties.ExternalTarget);
        foreach (var member in receiver.ClassModule.DefaultInterfaceMembers)
        {
            if (ReferenceEquals(member, called.Function)
                || member.GetProperty(SymbolProperties.ExternalTarget) == key && SDK.Runtime.StdLib.StandardLibrary.IsLibraryMember(member))
            {
                return member;
            }
        }

        return null;
    }

    /// <summary>
    /// The object the object variable whose cell is <paramref name="cell"/> refers to, which a member of a class of the standard library is called on
    /// (<see cref="CallLibraryMember"/>), read before the arguments of the call are evaluated, as the interpreter reads it (MS-VBAL §5.6.13.1).
    /// </summary>
    /// <param name="cell">The cell of the object variable, or of the object field of a record.</param>
    /// <returns>
    /// The object; <see langword="null"/> for <c>Nothing</c>, for an object the session has no instance of, and under a debugger that observes member
    /// accesses: the call is then the interpreter's.
    /// </returns>
    public IObjectInstance? LibraryReceiverIn(object? cell) => InstanceIn(cell);

    /// <summary>
    /// The object of the <c>With</c> block opened at <paramref name="opener"/> (MS-VBAL §5.4.2.21), which a member of a class of the standard library is
    /// called on, as <see cref="LibraryReceiverIn"/> reads the object a variable refers to.
    /// </summary>
    /// <param name="opener">The offset of the <c>With</c> statement of the block.</param>
    /// <returns>The object; <see langword="null"/> for a block that holds none, or <c>Nothing</c>.</returns>
    public IObjectInstance? LibraryReceiverOfWith(int opener) => InstanceOfBlock(opener);

    /// <summary>
    /// Calls the member of a class of the standard library numbered <paramref name="library"/> of the body on <paramref name="receiver"/>, for the
    /// <c>Variant</c> it returns, given its arguments as <see cref="CallLibraryVariant"/> gives those of a function: as the interpreter calls it, through
    /// the member's binding with the object as its implicit <c>Me</c>, or straight to the library when nothing needs to see the call. The member is a
    /// pure one: the <c>Item</c> or the <c>Count</c> of a <c>Collection</c> (MS-VBAL §6.1.3.1.1).
    /// </summary>
    /// <param name="pc">The offset of the instruction that makes the call.</param>
    /// <param name="library">The number of the call among the body's libraries.</param>
    /// <param name="receiver">The object the member is called on (<see cref="LibraryReceiverIn"/>, <see cref="LibraryReceiverOfWith"/>).</param>
    /// <param name="count">How many arguments the call is given.</param>
    /// <param name="first">The first argument, when it is given one.</param>
    /// <param name="second">The second argument, when it is given two.</param>
    /// <param name="third">The third argument, when it is given three.</param>
    /// <param name="firstValue">
    /// What the Variant variable given as the first argument holds (<see cref="VariantOperations.ValueOf"/>), given in place of <paramref name="first"/>;
    /// <see langword="null"/> when the argument is <paramref name="first"/>.
    /// </param>
    /// <param name="secondValue">The same, for the second argument.</param>
    /// <param name="thirdValue">The same, for the third argument.</param>
    /// <param name="value">What the <c>Variant</c> the member returned holds, when it holds a value of a scalar type.</param>
    /// <returns>
    /// Whether the <c>Variant</c> holds a value of a scalar type. When not, the interpreter is given the call (<see cref="AfterFailedCall"/>): with the
    /// error the member raised (5 or 9, of an <c>Item</c> no member of the collection answers to), which it raises; or to make the call itself, when the
    /// member returns anything but a value of a scalar type (an object, an array, a <c>String</c>), or when the member is not called on the receiver here.
    /// </returns>
    public bool CallLibraryMember(int pc, int library, IObjectInstance? receiver, int count, VariantPayload first, VariantPayload second,
        VariantPayload third, IRuntimeValue? firstValue, IRuntimeValue? secondValue, IRuntimeValue? thirdValue, out VariantPayload value)
    {
        value = default;
        switch (CollectionMemberDirectly(pc, library, receiver, count, first, firstValue, out var direct))
        {
            case CollectionCall.Made:
                value = direct;
                return true;
            case CollectionCall.Declined:
                return false;
        }

        if (!TryCallLibrary(pc, library, receiver, count, first, second, third, firstValue, secondValue, thirdValue, out var payload))
        {
            return false;
        }

        value = new VariantPayload(payload);
        return true;
    }

    // what the direct call of a member of a Collection came to: not made (the call is made as any other is), made and returned a value of a scalar
    // type, or made and returned anything else, or nothing where the position or the key is not (the call is the interpreter's, which makes it again).
    private enum CollectionCall
    {
        NotMade,
        Made,
        Declined,
    }

    private StdCollection? _collections;

    private StdCollection Collections => _collections ??= SessionLibraryObjects.Of(_session).Collections;

    /// <summary>
    /// Makes the call numbered <paramref name="library"/> among the body's libraries, the <c>Item</c> of a <c>Collection</c> given a key
    /// (MS-VBAL §6.1.3.1.1.2), on <paramref name="receiver"/>, as <see cref="CallLibraryMember"/> makes it given a <c>Variant</c> that holds the key. When
    /// nothing needs to see the call and the collection has had members, it is asked for the text itself, and no <c>Variant</c> is made of the key unless the
    /// call is the interpreter's.
    /// </summary>
    /// <param name="pc">The offset of the instruction that makes the call.</param>
    /// <param name="library">The number of the call among the body's libraries.</param>
    /// <param name="receiver">The object the member is called on (<see cref="LibraryReceiverIn"/>, <see cref="LibraryReceiverOfWith"/>).</param>
    /// <param name="key">The key; <see langword="null"/> for a null String.</param>
    /// <param name="value">What the <c>Variant</c> the member returned holds, when it holds a value of a scalar type.</param>
    /// <returns>Whether the <c>Variant</c> holds a value of a scalar type, as <see cref="CallLibraryMember"/> returns it.</returns>
    public bool CallLibraryMemberByKey(int pc, int library, IObjectInstance? receiver, string? key, out VariantPayload value)
    {
        if (receiver is not null && IsGivenToTheLibrary(_body.Libraries[library], receiver))
        {
            var item = Collections.ItemByKey(receiver, key, out var handled);
            if (handled)
            {
                return MadeOfItem(pc, library, item, out value) is CollectionCall.Made;
            }
        }

        return CallLibraryMember(pc, library, receiver, count: 1, default, default, default, TextArgument(key), null, null, out value);
    }

    // whether the pipeline would give the library the call itself (CanCallLibraryMemberDirectly): no interceptor is to see it, nor is the object another's.
    private bool IsGivenToTheLibrary(CompiledLibraryCall called, IObjectInstance receiver)
        => _executor.Expressions.Bindings is RuntimeCallableBindingFactory { External: ExternalCallPipeline pipeline }
            && pipeline.CanCallLibraryMemberDirectly(called.Function, receiver.ObjectId);

    // the bookkeeping of a call made of a member of a Collection, as MadeLibraryCall's.
    private void SetCollectionCall(int pc, int library)
    {
        SetLibraryCall(pc, library);
        (_failed, _suspensionsBeforeCall) = (null, Suspensions);
        _body.CountLibraryCall();
    }

    // the call of an Item that found item, or nothing: what it returned.
    private CollectionCall MadeOfItem(int pc, int library, VBTypedValue? item, out VariantPayload value)
    {
        value = default;
        SetCollectionCall(pc, library);
        if (item is null || ScalarKinds.Of(item.TypeInfo) is null || !ScalarPayload.TryOf(item.TypeInfo, item.RuntimeValue, out var payload))
        {
            return CollectionCall.Declined;
        }

        value = new VariantPayload(payload);
        return CollectionCall.Made;
    }

    // Count and Item of a Collection, given what compiled code evaluated, without the arguments array, the Variant of the result and the dispatcher: the
    // call as the dispatcher makes it (StdCollection.CountOf, ItemAt, ItemOf), when the pipeline would give the library the call itself (IsGivenToTheLibrary)
    // and the receiver's class has the member (MemberOn). A key or position the collection has no member for, and a member that is not a value of a scalar
    // type, are the interpreter's: it makes the call again and raises what Locate raises (5, 9 or 13), or assigns the value.
    private CollectionCall CollectionMemberDirectly(
        int pc, int library, IObjectInstance? receiver, int count, VariantPayload first, IRuntimeValue? firstValue, out VariantPayload value)
    {
        value = default;
        var called = _body.Libraries[library];
        if (receiver is null || !called.OnAnObject || called.IsExtension
            || called.Function.GetProperty(SymbolProperties.ExternalTarget) is not { } key
            || !(count == 0 && key == StdCollection.CountKey || count == 1 && key == StdCollection.ItemKey)
            || MemberOn(called, receiver) is null
            || !IsGivenToTheLibrary(called, receiver))
        {
            return CollectionCall.NotMade;
        }

        if (count == 0)
        {
            SetCollectionCall(pc, library);
            value = VariantPayload.Of(ScalarKind.Long, Collections.CountOf(receiver), 0);
            return CollectionCall.Made;
        }

        var item = firstValue is null ? Collections.ItemAt(receiver, first.Value, out var handled) : Collections.ItemOf(receiver, firstValue, out handled);
        return handled ? MadeOfItem(pc, library, item, out value) : CollectionCall.NotMade;
    }

    /// <summary>
    /// Adds <paramref name="item"/> to the <c>Collection</c> <paramref name="receiver"/> is (MS-VBAL §6.1.3.1.2.1), as the call numbered
    /// <paramref name="library"/> among the body's libraries does: when nothing needs to see the call, and it runs no code of the program.
    /// </summary>
    /// <param name="library">The number of the call among the body's libraries.</param>
    /// <param name="receiver">The object the member is called on (<see cref="LibraryReceiverIn"/>, <see cref="LibraryReceiverOfWith"/>).</param>
    /// <param name="item">The member to add.</param>
    /// <param name="key">Its key; <see langword="null"/> when none is given.</param>
    /// <param name="before">The position or the key of the member it is added before; <see langword="null"/> when none is given.</param>
    /// <param name="after">The position or the key of the member it is added after; <see langword="null"/> when none is given.</param>
    /// <returns>
    /// Whether the member was added. When not, nothing was changed, and the interpreter runs the statement: it raises the error the call has (5, 9, 13, 91 or
    /// 457), or makes the call as it always does.
    /// </returns>
    public bool AddToCollection(int library, IObjectInstance? receiver, VBTypedValue item, VBTypedValue? key, VBTypedValue? before, VBTypedValue? after)
        => ChangesDirectly(library, receiver) && Collections.TryAdd(receiver, item, key, before, after);

    /// <summary>
    /// Removes a member from the <c>Collection</c> <paramref name="receiver"/> is (MS-VBAL §6.1.3.1.2.2), as <see cref="AddToCollection"/> adds one. A member
    /// that holds more than one object, or the last reference to an object whose end may run code, is the interpreter's to remove (MS-VBAL §5.3.1.10).
    /// </summary>
    /// <param name="library">The number of the call among the body's libraries.</param>
    /// <param name="receiver">The object the member is called on.</param>
    /// <param name="index">The position or the key of the member.</param>
    /// <returns>Whether the member was removed, as <see cref="AddToCollection"/> returns it.</returns>
    public bool RemoveFromCollection(int library, IObjectInstance? receiver, VBTypedValue index)
        => ChangesDirectly(library, receiver) && Collections.TryRemove(receiver, index, _runsCode ??= RunsCode);

    private Func<ObjectReferences.Held, bool>? _runsCode;

    // whether letting go of what a member of a collection holds may run code: one that holds several objects, an array's, is taken to, since one of them can
    // be held by two of its elements and by nothing else.
    private bool RunsCode(ObjectReferences.Held held) => held.Count > 1 || Destroys(held);

    // whether the call of a member that changes a Collection is made here, as one that reads it is (CollectionMemberDirectly).
    private bool ChangesDirectly(int library, [NotNullWhen(true)] IObjectInstance? receiver)
    {
        var called = _body.Libraries[library];
        if (FailsAccessAtRandom() || MemberOn(called, receiver) is null || !IsGivenToTheLibrary(called, receiver!))
        {
            return false;
        }

        _body.CountLibraryCall();
        return true;
    }

    /// <summary>
    /// What a <c>Variant</c> given the object held in <paramref name="cell"/> holds: the reference to it, as it is now.
    /// </summary>
    /// <param name="cell">The cell of the object (<see cref="ObjectOperations"/>).</param>
    /// <returns><see langword="null"/> when the cell holds no reference compiled code reads.</returns>
    public static VBTypedValue? GivenObject(object? cell) => ObjectOperations.ReferenceIn(cell) is { } reference ? ObjectOperations.ValueOf(reference) : null;

    /// <summary>
    /// What a <c>Variant</c> given a <c>String</c> holds.
    /// </summary>
    /// <param name="text">The text; <see langword="null"/> for a null String.</param>
    /// <returns>The String.</returns>
    public static VBTypedValue GivenText(string? text) => text is null ? VBStringValue.VBNullString : new VBStringValue(text);

    /// <summary>
    /// What <paramref name="variant"/>, the value of a <c>Variant</c> (<see cref="VariantOperations.ValueOf"/>), holds.
    /// </summary>
    /// <param name="variant">The value of the <c>Variant</c>.</param>
    /// <returns><see langword="null"/> when it is no <c>Variant</c>'s, or holds a value that is not known.</returns>
    public static VBTypedValue? GivenVariant(IRuntimeValue variant)
        => variant is VBRuntimeVariantValue { WrappedValue: { IsIndeterminate: false } held } ? held : null;

    /// <summary>
    /// What a <c>Variant</c> given <paramref name="payload"/> holds, of the payload's own type.
    /// </summary>
    /// <param name="payload">The payload.</param>
    /// <returns>The value.</returns>
    public static VBTypedValue GivenPayload(VariantPayload payload) => VariantCell.Holding(payload.Value.Type, payload.Value.Box()).WrappedValue;

    /// <summary>
    /// Calls the member of a class of the standard library numbered <paramref name="library"/> of the body on <paramref name="receiver"/>, as
    /// <see cref="CallLibraryMember"/> calls it, for the <c>Let</c> of a <c>Variant</c> the call is the whole value of (MS-VBAL §5.4.3.8): what it returns,
    /// when it is a value of a scalar type, is given back for compiled code to write; an array, a <c>String</c>, <c>Empty</c> or <c>Null</c> is assigned as
    /// the interpreter assigns the value of a statement's expression (<c>StatementRuntimeSemanticsProvider.AssignValue</c>); an object is the interpreter's.
    /// A function of the library is called so too, on no object, and for the <c>Let</c> of an array.
    /// </summary>
    /// <param name="pc">The offset of the <c>Let</c>.</param>
    /// <param name="library">The number of the call among the body's libraries.</param>
    /// <param name="receiver">The object the member is called on (<see cref="LibraryReceiverIn"/>, <see cref="LibraryReceiverOfWith"/>).</param>
    /// <param name="count">How many arguments the call is given.</param>
    /// <param name="first">The first argument, when it is given one.</param>
    /// <param name="second">The second argument, when it is given two.</param>
    /// <param name="third">The third argument, when it is given three.</param>
    /// <param name="firstValue">What is given in place of <paramref name="first"/>, as <see cref="CallLibraryMember"/> is given it.</param>
    /// <param name="secondValue">The same, for the second argument.</param>
    /// <param name="thirdValue">The same, for the third argument.</param>
    /// <param name="value">What the member returned, when it is a value of a scalar type.</param>
    /// <returns>
    /// 1 when <paramref name="value"/> is for compiled code to write; 2 when the <c>Let</c> is done; 0 when the interpreter is given the call
    /// (<see cref="AfterFailedCall"/>), with the error the member or the assignment raised, or to make it itself.
    /// </returns>
    public int CallLibraryMemberForLet(int pc, int library, IObjectInstance? receiver, int count, VariantPayload first, VariantPayload second,
        VariantPayload third, IRuntimeValue? firstValue, IRuntimeValue? secondValue, IRuntimeValue? thirdValue, out VariantPayload value)
    {
        value = default;
        if (!TryCallLibraryValue(pc, library, receiver, count, first, second, third, firstValue, secondValue, thirdValue, out var held, out var returned))
        {
            return 0;
        }

        // only the value of a scalar is a payload: an array and a record have no binding of one value to read.
        if (ScalarKinds.Of(held.TypeInfo) is not null && ScalarPayload.TryOf(held.TypeInfo, held.RuntimeValue, out var payload))
        {
            value = new VariantPayload(payload);
            return 1;
        }

        // an object, whose Let is of its default member's value, is the interpreter's to evaluate.
        if (held is VBObjectValue)
        {
            return 0;
        }

        var outcome = _executor.Statements is StatementRuntimeSemanticsProvider statements && _list.Items[pc].Node is AssignmentStatementNode assignment
            ? statements.AssignValue(_session, ContextAt(pc), assignment, returned!)
            : RuntimeExecutionOutcome.InternalError;
        if (outcome.Kind is RuntimeExecutionOutcomeKind.Next)
        {
            return 2;
        }

        _failed = outcome;
        return 0;
    }
}
