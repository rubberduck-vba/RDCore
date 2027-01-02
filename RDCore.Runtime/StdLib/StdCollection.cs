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
    private sealed class Member(string? key, VBTypedValue value, IBindingHandle cell)
    {
        public string? Key { get; } = key;
        public VBTypedValue Value { get; } = value;
        public IBindingHandle Cell { get; } = cell;
    }

    // the members in order, and by key. Two keys are the same key when StrComp(a, b, vbTextCompare) is 0, whatever the module's Option Compare. No two members
    // have the same key, and the session's culture is one for its whole life, so a member whose key has the very characters of the one looked for is the only
    // member that has it: it is looked for first, which compares no text by the culture.
    private sealed class Members
    {
        // up to this many members, a key is compared with each in turn.
        private const int MostCompared = 8;

        public List<Member> Items { get; } = [];

        // the members that have a key, by its characters and as text is compared: made when a key is first looked for among more than MostCompared members, and
        // kept in step with the members from then on.
        private Dictionary<string, Member>? _byCharacters;
        private Dictionary<string, Member>? _byText;

        public int PositionOf(Member member) => Items.FindIndex(own => ReferenceEquals(own, member));

        // the member that has the key, or none.
        public Member? Find(string key, IRuntimeSession session)
        {
            if (_byText is null && Items.Count > MostCompared)
            {
                _byCharacters = new(StringComparer.Ordinal);
                _byText = new(session.StringComparisonIn(OptionCompare.Text).Comparer);
                Items.ForEach(AddKey);
            }

            if (_byText is not null)
            {
                return _byCharacters!.GetValueOrDefault(key) ?? _byText.GetValueOrDefault(key);
            }

            foreach (var member in Items)
            {
                if (string.Equals(member.Key, key, StringComparison.Ordinal))
                {
                    return member;
                }
            }

            var rules = session.StringComparisonIn(OptionCompare.Text);
            foreach (var member in Items)
            {
                if (member.Key is { } own && rules.Compare(own, key) == 0)
                {
                    return member;
                }
            }

            return null;
        }

        // the key of the member, if it has one, is no other member's (Find).
        public void Insert(int position, Member member)
        {
            Items.Insert(position, member);
            AddKey(member);
        }

        public void RemoveAt(int position)
        {
            if (_byText is not null && Items[position].Key is { } key)
            {
                _byCharacters!.Remove(key);
                _byText.Remove(key);
            }

            Items.RemoveAt(position);
        }

        public void Clear()
        {
            Items.Clear();
            (_byCharacters, _byText) = (null, null);
        }

        private void AddKey(Member member)
        {
            if (_byText is not null && member.Key is { } key)
            {
                _byCharacters!.Add(key, member);
                _byText.Add(key, member);
            }
        }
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
        members.Clear();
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

        var given = Unwrapped(index);
        if (given is VBStringValue key && members.Find(key.Value, session) is { } keyed)
        {
            return RuntimeSemanticsEvaluationResult<VBVariantValue>.Success(new VBVariantValue(keyed.Value));
        }

        return Locate(members, given, out var position) is { } error
            ? RuntimeSemanticsEvaluationResult<VBVariantValue>.Error(error)
            : RuntimeSemanticsEvaluationResult<VBVariantValue>.Success(new VBVariantValue(members.Items[position].Value));
    }

    // the keys the reader stamps on the members compiled code calls (SymbolProperties.ExternalTarget).
    internal static readonly string CountKey = StdLibSymbolReader.ExternalTargetOf(typeof(IStdCollectionClass), nameof(IStdCollectionClass.Count));
    internal static readonly string ItemKey = StdLibSymbolReader.ExternalTargetOf(typeof(IStdCollectionClass), nameof(IStdCollectionClass.Item));

    internal static readonly string AddKey = StdLibSymbolReader.ExternalTargetOf(typeof(IStdCollectionClass), nameof(IStdCollectionClass.Add));
    internal static readonly string RemoveKey = StdLibSymbolReader.ExternalTargetOf(typeof(IStdCollectionClass), nameof(IStdCollectionClass.Remove));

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
        return members?.Find(key ?? string.Empty, session)?.Value;
    }

    // Add and Remove as compiled code calls them (CompiledActivation.AddToCollection, RemoveFromCollection), given the values of the arguments, null for one
    // left out: whether the call was made. One that raises an error changed nothing, and neither did one that would run code of the program: the interpreter
    // makes it then, whole. An object that is a position or a key is the value of its default member, which is such code; a parameter given a missing argument is
    // the dispatcher's to fill.
    internal bool TryAdd(IObjectInstance collection, VBTypedValue item, VBTypedValue? key, VBTypedValue? before, VBTypedValue? after)
        => IsReadAsItIs(key) && IsReadAsItIs(before) && IsReadAsItIs(after)
            && (MembersOf(collection) ?? MembersMadeFor(collection)) is var members
            && AddTo(members, item, key, before, after) is null;

    // runsCode says whether letting go of what a member holds runs code.
    internal bool TryRemove(IObjectInstance collection, VBTypedValue index, Func<ObjectReferences.Held, bool> runsCode)
    {
        if (!IsReadAsItIs(index) || MembersOf(collection) is not { } members || Locate(members, index, out var position) is not null
            || runsCode(ObjectReferences.HeldIn(session, members.Items[position].Cell)))
        {
            return false;
        }

        RemoveFrom(members, position);
        return true;
    }

    private static bool IsReadAsItIs(VBTypedValue? argument) => argument is not (VBObjectValue or VBMissingValue);

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult Add(VBVariantValue item, VBVariantValue? key = default, VBVariantValue? before = default, VBVariantValue? after = default)
    {
        if (!TryGetMembers(out var members))
        {
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        return AddTo(members, Unwrapped(item), Given(key), Given(before), Given(after)) is { } error
            ? RuntimeSemanticsEvaluationResult.Error(error)
            : RuntimeSemanticsEvaluationResult.Success(VBVoidValue.Void);
    }

    // the member added, or the error that says why it was not, with nothing changed.
    private IVBRaisableError? AddTo(Members members, VBTypedValue value, VBTypedValue? key, VBTypedValue? before, VBTypedValue? after)
    {
        if (value is VBUserDefinedTypeValue)
        {
            // "Only user-defined types defined in public object modules can be coerced to or from a variant": the one case of a member that is no value.
            return Error(VBRuntimeErrorId.TypeMismatch, "A user-defined type cannot be a member of a collection.");
        }

        string? keyText = null;
        if (key is not null)
        {
            if (key is not VBStringValue text)
            {
                return Error(VBRuntimeErrorId.TypeMismatch, "The key of a member is a String.");
            }

            keyText = text.Value;
            if (members.Find(keyText, session) is not null)
            {
                return KeyInUse(keyText);
            }
        }

        // "Either a Before position or an After position can be specified, but not both."
        if (before is not null && after is not null)
        {
            return Error(VBRuntimeErrorId.InvalidProcedureCallOrArgument, "Before and After cannot both be given.");
        }

        var insertAt = members.Items.Count;
        if ((before ?? after) is { } beside)
        {
            if (Locate(members, beside, out insertAt) is { } error)
            {
                return error;
            }

            insertAt += after is null ? 0 : 1;

            // the default member of an object that is the position is code, which may have added a member with the key.
            if (beside is VBObjectValue && keyText is not null && members.Find(keyText, session) is not null)
            {
                return KeyInUse(keyText);
            }
        }

        // a member is the collection's own copy of what it was given, held in a cell of its own as an element is (an array is stored boxed).
        var (copied, cell) = ObjectReferences.Keep(session, value);
        members.Insert(insertAt, new Member(keyText, copied, cell));
        return null;
    }

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult Remove(VBVariantValue index)
    {
        if (!TryGetMembers(out var members))
        {
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        if (Locate(members, Unwrapped(index), out var position) is { } error)
        {
            return RuntimeSemanticsEvaluationResult.Error(error);
        }

        RemoveFrom(members, position);
        return RuntimeSemanticsEvaluationResult.Success(VBVoidValue.Void);
    }

    private void RemoveFrom(Members members, int position)
    {
        var removed = members.Items[position];
        members.RemoveAt(position);
        ObjectReferences.Release(session, removed.Cell);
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
    private IVBRaisableError? Locate(Members members, VBTypedValue given, out int position)
    {
        position = -1;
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
                if (members.Find(key, session) is not { } keyed)
                {
                    return Error(VBRuntimeErrorId.InvalidProcedureCallOrArgument, $"There is no member with the key '{key}'.");
                }

                position = members.PositionOf(keyed);
                return null;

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

    private static VBRuntimeErrorInfo KeyInUse(string key)
        => Error(VBRuntimeErrorId.KeyAlreadyAssociatedWithAnElementOfCollection, $"The key '{key}' is already in use.");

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
            && (members = MembersMadeFor(instance)) is not null;
    }

    private Members MembersMadeFor(IObjectInstance collection) => _members.GetValue(collection, static _ => new Members());

    private static VBRuntimeErrorInfo Error(VBRuntimeErrorId id, string verbose) => VBRuntimeErrorInfo.For(id, default, verbose);
}
