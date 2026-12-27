using System.Runtime.CompilerServices;
using RDCore.Runtime.Compiled;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.Frames;
using RDCore.Runtime.LanguageCore.StdLib;
using RDCore.Runtime.LanguageCore.StdLib.Abstract;
using RDCore.Runtime.Semantics;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Errors.Abstract;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Runtime.StdLib;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Runtime.StdLib;

/// <inheritdoc cref="IStdCollectionClass"/>
/// <remarks>
/// The members of a collection are state of the object, so they are kept with its own instance and last as long as it does. Each is a value with the key it was
/// added with, if it was: a key is a <c>String</c> that is the same key whatever the case of its letters.
/// <para>
/// A member holds the objects in it as a variable does, by a cell of its own (<see cref="ObjectReferences"/>): an object a collection holds is kept alive by
/// it, and let go of when the member is removed or the collection is destroyed.
/// </para>
/// </remarks>
internal sealed class StdCollection : IStdCollectionClass, IStdLibReceiverBound
{
    private const string CollectionClass = "Collection";

    // the value is what the member is; the cell holds it, and is what the objects in it are held by.
    private sealed record Member(string? Key, VBTypedValue Value, IBindingHandle Cell);

    private sealed class Members
    {
        public List<Member> Items { get; } = [];
    }

    private readonly IRuntimeSession session;
    private readonly StdEnumVariant enumerators;
    private readonly ConditionalWeakTable<IObjectInstance, Members> _members = [];

    // the collection compiled code last read, and its members, which are the same ones for as long as it is an object: a loop reads one collection. Forgotten
    // when the collection is destroyed, and when the session is wiped (SessionWipe.End), which destroys no object one by one.
    internal IObjectInstance? LastRead { get; private set; }
    private Members? _readMembers;

    internal void ForgetLastRead() => (LastRead, _readMembers) = (null, null);

    /// <param name="session">The session the collections are objects of.</param>
    /// <param name="enumerators">Makes the object a <c>For Each</c> over a collection is driven by.</param>
    public StdCollection(IRuntimeSession session, StdEnumVariant enumerators)
    {
        this.session = session;
        this.enumerators = enumerators;
        SessionObjects.OnDestroyingLibraryObject(session.Objects, ReleaseMembersOf);
    }

    // MS-VBAL §5.3.1.10: a collection that is destroyed lets go of what its members hold, which can be what destroys those in turn.
    private void ReleaseMembersOf(VBRuntimeObjectId destroyed)
    {
        if (LastRead?.ObjectId == destroyed)
        {
            ForgetLastRead();
        }

        if (!session.Symbols.TryGetInstance(destroyed, out var instance) || !_members.TryGetValue(instance, out var members))
        {
            return;
        }

        var released = members.Items.ToArray();
        members.Items.Clear();
        foreach (var member in released)
        {
            ObjectReferences.Release(session, member.Cell);
        }
    }

    /// <inheritdoc/>
    public VBRuntimeObjectId? Receiver { get; set; }

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBLongValue> Count()
        => TryGetMembers(out var members)
            ? RuntimeSemanticsEvaluationResult<VBLongValue>.Success(new VBLongValue(members.Items.Count))
            : RuntimeSemanticsEvaluationResult<VBLongValue>.InternalError();

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBVariantValue> Item(VBVariantValue index)
    {
        if (!TryGetMembers(out var members))
        {
            return RuntimeSemanticsEvaluationResult<VBVariantValue>.InternalError();
        }

        return Locate(members, index, out var position) is { } error
            ? RuntimeSemanticsEvaluationResult<VBVariantValue>.Error(error)
            : RuntimeSemanticsEvaluationResult<VBVariantValue>.Success(new VBVariantValue(members.Items[position].Value));
    }

    // the keys the reader stamps on the library's Count and Item (SymbolProperties.ExternalTarget).
    internal static readonly string CountKey = StdLibSymbolReader.ExternalTargetOf(typeof(IStdCollectionClass), nameof(IStdCollectionClass.Count));
    internal static readonly string ItemKey = StdLibSymbolReader.ExternalTargetOf(typeof(IStdCollectionClass), nameof(IStdCollectionClass.Item));

    // Count and Item as compiled code calls them without the dispatcher (CompiledActivation.CallLibraryMember): the same members, given the object they are
    // on and what the call is given, where the dispatcher marshals the arguments as values and tells the implementation which object is its Receiver. None
    // says why it found nothing: a position that is not there, or a key that is not, is the error (5 or 9) of the call the interpreter makes next, as
    // Locate gives it.
    internal int CountOf(IObjectInstance collection)
        => MembersOf(collection)?.Items.Count ?? 0;

    // the members of a collection; none for one that has had none yet, and for any other object.
    private Members? MembersOf(IObjectInstance collection)
    {
        if (ReferenceEquals(collection, LastRead))
        {
            return _readMembers;
        }

        if (!_members.TryGetValue(collection, out var members))
        {
            return null;
        }

        (LastRead, _readMembers) = (collection, members);
        return members;
    }

    // the member at the position a number of an integer or floating-point type is, as Locate reads it; a Boolean, a Currency and a Date are numbers Locate
    // reads by their own value, which this leaves to it (not handled). Nothing for a position that is not there.
    internal VBTypedValue? ItemAt(IObjectInstance collection, ScalarPayload number, out bool handled)
    {
        handled = number.Kind is ScalarKind.Byte or ScalarKind.Integer or ScalarKind.Long or ScalarKind.LongLong or ScalarKind.Single or ScalarKind.Double;
        if (!handled || MembersOf(collection) is not { } members)
        {
            return null;
        }

        var ordinal = number.IsIntegral ? number.Integral : (long)Math.Round(number.Floating, MidpointRounding.ToEven);
        return ordinal >= 1 && ordinal <= members.Items.Count ? members.Items[(int)(ordinal - 1)].Value : null;
    }

    // the member a Variant names, when it holds a String (its key) or a number ItemAt handles; any other is not handled, and is Locate's.
    internal VBTypedValue? ItemOf(IObjectInstance collection, IRuntimeValue given, out bool handled)
    {
        handled = false;
        if (given is not VBRuntimeVariantValue { WrappedValue: { IsIndeterminate: false } held })
        {
            return null;
        }

        if (held is VBStringValue text)
        {
            var item = ItemByKey(collection, text.Value, out _);
            handled = true;
            return item;
        }

        return ScalarPayload.IsScalar(held.TypeInfo) && ScalarPayload.TryOf(held.TypeInfo, held.RuntimeValue, out var number)
            ? ItemAt(collection, number, out handled)
            : null;
    }

    // the member whose key is the text given, a null String being the empty one: none when no member has it. An object that has no members here (MembersOf) is
    // not handled.
    internal VBTypedValue? ItemByKey(IObjectInstance collection, string? key, out bool handled)
    {
        var members = MembersOf(collection);
        handled = members is not null;
        return members is not null && PositionOf(members, key ?? string.Empty) is var position and >= 0 ? members.Items[position].Value : null;
    }

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult Add(VBVariantValue item, VBVariantValue? key = default, VBVariantValue? before = default, VBVariantValue? after = default)
    {
        if (!TryGetMembers(out var members))
        {
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        var value = Unwrapped(item);
        if (value is VBUserDefinedTypeValue)
        {
            // "Only user-defined types defined in public object modules can be coerced to or from a variant": the one case of a member that is no value.
            return Fail(VBRuntimeErrorId.TypeMismatch, "A user-defined type cannot be a member of a collection.");
        }

        string? keyText = null;
        if (Given(key) is { } given)
        {
            if (given is not VBStringValue text)
            {
                return Fail(VBRuntimeErrorId.TypeMismatch, "The key of a member is a String.");
            }

            keyText = text.Value;
            if (PositionOf(members, keyText) >= 0)
            {
                return Fail(VBRuntimeErrorId.KeyAlreadyAssociatedWithAnElementOfCollection, $"The key '{keyText}' is already in use.");
            }
        }

        // "Either a Before position or an After position can be specified, but not both."
        if (Given(before) is not null && Given(after) is not null)
        {
            return Fail(VBRuntimeErrorId.InvalidProcedureCallOrArgument, "Before and After cannot both be given.");
        }

        var insertAt = members.Items.Count;
        if (Given(before) is not null)
        {
            if (Locate(members, before!, out insertAt) is { } error)
            {
                return RuntimeSemanticsEvaluationResult.Error(error);
            }
        }
        else if (Given(after) is not null)
        {
            if (Locate(members, after!, out insertAt) is { } error)
            {
                return RuntimeSemanticsEvaluationResult.Error(error);
            }

            insertAt++;
        }

        // a member is the collection's own copy of what it was given, held in a cell of its own as an element is (an array is stored boxed).
        var (copied, cell) = ObjectReferences.Keep(session, value);
        members.Items.Insert(insertAt, new Member(keyText, copied, cell));
        return RuntimeSemanticsEvaluationResult.Success(VBVoidValue.Void);
    }

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult Remove(VBVariantValue index)
    {
        if (!TryGetMembers(out var members))
        {
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        if (Locate(members, index, out var position) is { } error)
        {
            return RuntimeSemanticsEvaluationResult.Error(error);
        }

        var removed = members.Items[position];
        members.Items.RemoveAt(position);
        ObjectReferences.Release(session, removed.Cell);
        return RuntimeSemanticsEvaluationResult.Success(VBVoidValue.Void);
    }

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBObjectValue> NewEnum()
    {
        if (!TryGetMembers(out var members))
        {
            return RuntimeSemanticsEvaluationResult<VBObjectValue>.InternalError();
        }

        return enumerators.Create([.. members.Items.Select(member => member.Value)], Receiver) is { } enumerator
            ? RuntimeSemanticsEvaluationResult<VBObjectValue>.Success(enumerator)
            : RuntimeSemanticsEvaluationResult<VBObjectValue>.InternalError();
    }

    // "If a numeric expression, Index MUST be a number from 1 to the value of the collection's Count property. If a string expression, Index MUST
    // correspond to the Key argument specified when the member referred to was added to the collection." A position that is not there is a subscript out
    // of range, as it is for an array; a key that is not there is not a subscript at all, and is an invalid argument. A collection with no member has no
    // position at all, and any is an invalid argument, as MS-VBA has it: c(1), c.Item(1), c(0) and c.Remove 1 of an empty one raise 5, where a position
    // past the end of one that has members raises 9 (observed in Excel). An object is the value of its default member: c(Range("A1")) is the fifth member
    // where the cell holds 5 (observed in Excel). Nothing, and an object with no default member, are neither a position nor a key.
    private IVBRaisableError? Locate(Members members, VBVariantValue index, out int position)
    {
        position = -1;
        var given = Unwrapped(index);
        if (given is VBObjectValue reference && ObjectDefaultMember.Call(session, reference) is { } called)
        {
            var read = called is { IsSuccess: true, Result: { } returned } ? ObjectDefaultMember.ValueOf(session, returned) : called;
            if (read is not { IsSuccess: true, Result: { } value })
            {
                return read.ErrorInfo ?? Error(VBRuntimeErrorId.InternalError, "The default member of the index gave no answer.");
            }

            given = value;
        }

        switch (given)
        {
            case VBStringValue text:
                var key = text.Value;
                position = PositionOf(members, key);
                return position >= 0 ? null : Error(VBRuntimeErrorId.InvalidProcedureCallOrArgument, $"There is no member with the key '{key}'.");

            case VBNumericTypedValue number:
                var ordinal = (long)Math.Round(number.AsDouble, MidpointRounding.ToEven);
                position = (int)(ordinal - 1);
                return ordinal >= 1 && ordinal <= members.Items.Count
                    ? null
                    : members.Items.Count == 0
                        ? Error(VBRuntimeErrorId.InvalidProcedureCallOrArgument, $"There is no member at position {ordinal}: the collection has none.")
                        : Error(VBRuntimeErrorId.SubscriptOutOfRange, $"There is no member at position {ordinal}, in a collection of {members.Items.Count}.");

            // observed in Excel: Null is a type mismatch where members exist, and Empty is position 0, so a subscript out of range; a collection with none
            // has no position at all and raises 5 for both (vb6.exe agrees for e(Null) and e(Empty) of an empty collection).
            case VBNullValue when members.Items.Count > 0:
                return Error(VBRuntimeErrorId.TypeMismatch, "Null is neither a position nor a key.");

            case VBNullValue or VBEmptyValue:
                return members.Items.Count == 0
                    ? Error(VBRuntimeErrorId.InvalidProcedureCallOrArgument, "There is no member: the collection has none.")
                    : Error(VBRuntimeErrorId.SubscriptOutOfRange, "There is no member at position 0.");

            default:
                return Error(VBRuntimeErrorId.TypeMismatch, "A member is reached by its position, or by its key.");
        }
    }

    // the position of the member that has the key, or -1: keys are the same key when StrComp(a, b, vbTextCompare) is 0, whatever the module's Option Compare.
    // Add takes no key that is the same as one there, and the session's culture is one for its whole life, so a member whose key has the very characters of
    // the one looked for is the only member that has it: it is looked for first, which compares no text by the culture.
    private int PositionOf(Members members, string key)
    {
        var items = members.Items;
        for (var position = 0; position < items.Count; position++)
        {
            if (string.Equals(items[position].Key, key, StringComparison.Ordinal))
            {
                return position;
            }
        }

        var rules = session.StringComparisonIn(OptionCompare.Text);
        for (var position = 0; position < items.Count; position++)
        {
            if (items[position].Key is { } own && rules.Compare(own, key) == 0)
            {
                return position;
            }
        }

        return -1;
    }

    // an optional argument that is not there arrives as nothing (the dispatcher turns Missing into nothing); an Empty that was passed is given, as it is
    // in Excel, where Before:=Empty is position 0 and a key of Empty is not a String.
    private static VBTypedValue? Given(VBVariantValue? argument)
        => argument is null ? null : Unwrapped(argument);

    private static VBTypedValue Unwrapped(VBTypedValue value)
    {
        while (value is VBVariantValue { TypedValue: { } wrapped })
        {
            value = wrapped;
        }

        return value;
    }

    // whether an object of classModule is a Collection: the library's class of that name.
    internal static bool IsCollection(VBClassModuleSymbol classModule)
        => classModule.GetProperty(SymbolProperties.Library) == StandardLibrary.LibraryName
            && classModule.Name.Equals(CollectionClass, StringComparison.OrdinalIgnoreCase);

    // the values of the members of a collection, in order: none for one that nothing was added to.
    internal IReadOnlyList<VBTypedValue> ValuesOf(IObjectInstance collection)
        => _members.TryGetValue(collection, out var members) ? [.. members.Items.Select(member => member.Value)] : [];

    private bool TryGetMembers(out Members members)
    {
        members = null!;
        return Receiver is { } receiver
            && session.Symbols.TryGetInstance(receiver, out var instance)
            && (_members.TryGetValue(instance, out members!) || TryCreate(instance, out members));
    }

    private bool TryCreate(IObjectInstance instance, out Members members)
    {
        members = _members.GetValue(instance, _ => new Members());
        return true;
    }

    private static RuntimeSemanticsEvaluationResult Fail(VBRuntimeErrorId id, string verbose)
        => RuntimeSemanticsEvaluationResult.Error(Error(id, verbose));

    private static VBRuntimeErrorInfo Error(VBRuntimeErrorId id, string verbose) => VBRuntimeErrorInfo.For(id, default, verbose);
}
