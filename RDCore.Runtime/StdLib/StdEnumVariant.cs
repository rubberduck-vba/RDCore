using System.Runtime.CompilerServices;
using RDCore.Runtime.Execution;
using RDCore.Runtime.LanguageCore.StdLib.Abstract;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Values;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Runtime.StdLib;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Runtime.StdLib;

/// <inheritdoc cref="IStdEnumVariantClass"/>
/// <remarks>
/// An enumerator is a position in a snapshot of the members of what it enumerates, which it is given when it is made
/// (<see cref="Create"/>). The state belongs to the enumerator's own instance, so it lasts exactly as long as the object does - and the snapshot
/// holds the objects in it as a collection's members do, each by a cell of its own (<see cref="ObjectReferences.Keep"/>): an object the loop is
/// still to reach is kept alive by the enumerator, whatever became of the collection it came from, and let go of when the enumerator is destroyed.
/// <para>
/// One made over a <c>Collection</c>, a <c>Dictionary</c> or the loaded forms lets go of them earlier when a jump leaves its loop
/// (<see cref="LetGoOfMembers"/>): the loop goes on when the program comes back, and from then on the members live only as long as something else holds
/// them. The others keep theirs: some are the only holder of objects made for them.
/// </para>
/// </remarks>
internal sealed class StdEnumVariant : IStdEnumVariantClass, IStdLibReceiverBound
{
    private sealed class Position(IReadOnlyList<VBTypedValue> members, IReadOnlyList<IBindingHandle> cells, VBRuntimeObjectId? source)
    {
        // the object whose members they are (a Collection, a Dictionary, Forms, UserForms); none when the enumerator may be their only holder.
        public VBRuntimeObjectId? Source { get; } = source;

        // false once LetGoOfMembers has released the cells.
        public bool HoldsMembers { get; set; } = true;

        public IReadOnlyList<VBTypedValue> Members { get; } = members;

        // what holds each member's objects.
        public IReadOnlyList<IBindingHandle> Cells { get; } = cells;

        // before the first member.
        public int Index { get; set; } = -1;
    }

    private readonly IRuntimeSession session;
    private readonly ConditionalWeakTable<IObjectInstance, Position> _positions = [];

    /// <param name="session">The session the enumerators are objects of.</param>
    public StdEnumVariant(IRuntimeSession session)
    {
        this.session = session;
        SessionObjects.OnDestroyingLibraryObject(session.Objects, ReleaseMembersOf);
    }

    // MS-VBAL §5.3.1.10: an enumerator that is destroyed lets go of what it was to enumerate.
    private void ReleaseMembersOf(VBRuntimeObjectId destroyed)
    {
        if (!session.Symbols.TryGetInstance(destroyed, out var instance) || !_positions.TryGetValue(instance, out var position))
        {
            return;
        }

        _positions.Remove(instance);
        foreach (var cell in position.Cells)
        {
            ObjectReferences.Release(session, cell);
        }
    }

    /// <inheritdoc/>
    public VBRuntimeObjectId? Receiver { get; set; }

    /// <summary>
    /// Makes an enumerator over <paramref name="members"/>: an object of the <c>IEnumVARIANT</c> class, positioned before the first of them.
    /// </summary>
    /// <param name="members">What it enumerates, as it is now: later changes to whatever they came from are not its.</param>
    /// <param name="source">
    /// The <c>Collection</c>, <c>Dictionary</c> or forms collection whose members they are, for an enumerator that may let go of them
    /// (<see cref="LetGoOfMembers"/>): <see langword="null"/> for any other, which holds them until it is destroyed.
    /// </param>
    /// <returns>The enumerator, or <see langword="null"/> when the library has no such class.</returns>
    public VBObjectValue? Create(IReadOnlyList<VBTypedValue> members, VBRuntimeObjectId? source = null)
    {
        // the standard library's class, named by its library: stdole declares an IEnumVARIANT too (Next, Skip, Reset, Clone), and a project that references it - or
        // MSForms, which depends on it - would otherwise make every enumerator one of stdole's, with no MoveNext to call.
        if (VBProjectSymbol.ResolveQualifiedType(session.Symbols.Resolver, StandardLibrary.LibraryName, "IEnumVARIANT", StaticSymbol.GlobalUri).Symbol
            is not VBClassModuleSymbol enumerator)
        {
            return null;
        }

        var objectId = session.Objects.CreateObject();
        var instance = session.Symbols.CreateInstance(objectId, enumerator);
        var kept = members.Select(member => ObjectReferences.Keep(session, member)).ToArray();
        _positions.Add(instance, new Position([.. kept.Select(member => member.Value)], [.. kept.Select(member => (IBindingHandle)member.Cell)], source));
        return new VBObjectValue(objectId);
    }

    /// <summary>
    /// Lets go of the members of an enumerator of a <c>Collection</c>, a <c>Dictionary</c> or the loaded forms, which goes on over what something else
    /// still holds: a member whose object was destroyed is passed over, and none is left once the collection itself is destroyed. Nothing for any other
    /// enumerator, or an object that is none.
    /// </summary>
    /// <param name="enumerator">The enumerator a jump leaves the loop of.</param>
    public void LetGoOfMembers(VBRuntimeObjectId enumerator)
    {
        if (!session.Symbols.TryGetInstance(enumerator, out var instance) || !_positions.TryGetValue(instance, out var position)
            || position.Source is null || !position.HoldsMembers)
        {
            return;
        }

        // said first: a Terminate that runs as a cell lets go finds an enumerator that holds nothing.
        position.HoldsMembers = false;
        foreach (var cell in position.Cells)
        {
            ObjectReferences.Release(session, cell);
        }
    }

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBBooleanValue> MoveNext()
    {
        if (!TryGetPosition(out var position))
        {
            return RuntimeSemanticsEvaluationResult<VBBooleanValue>.InternalError();
        }

        // once past the last member it stays there, which is what has the loop end, however often it is asked.
        position.Index = Math.Min(position.Index + 1, position.Members.Count);
        if (!position.HoldsMembers)
        {
            PassOverWhatIsGone(position);
        }

        return RuntimeSemanticsEvaluationResult<VBBooleanValue>.Success(new VBBooleanValue(position.Index < position.Members.Count));
    }

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBVariantValue> Current()
    {
        if (!TryGetPosition(out var position))
        {
            return RuntimeSemanticsEvaluationResult<VBVariantValue>.InternalError();
        }

        return position.Index >= 0 && position.Index < position.Members.Count
            ? RuntimeSemanticsEvaluationResult<VBVariantValue>.Success(new VBVariantValue(position.Members[position.Index]))
            : RuntimeSemanticsEvaluationResult<VBVariantValue>.Error(VBRuntimeErrorInfo.For(
                VBRuntimeErrorId.InvalidProcedureCallOrArgument, default, "The enumerator is not at a member."));
    }

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult Reset()
    {
        if (!TryGetPosition(out var position))
        {
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        position.Index = -1;
        return RuntimeSemanticsEvaluationResult.Success(VBVoidValue.Void);
    }

    // an enumerator that holds nothing never gives out a destroyed object, and ends with the collection it is of.
    private void PassOverWhatIsGone(Position position)
    {
        // nothing counts references to a forms collection, which is never destroyed: only an object that is gone as well ends the loop.
        var source = position.Source!.Value;
        if (session.Objects.RefCount(source) == 0 && !session.Symbols.TryGetInstance(source, out _))
        {
            position.Index = position.Members.Count;
        }

        while (position.Index < position.Members.Count && HoldsADestroyedObject(position, position.Index))
        {
            position.Index++;
        }
    }

    private bool HoldsADestroyedObject(Position position, int index)
    {
        foreach (var (_, instance) in ObjectReferences.HeldBy(position.Cells[index], position.Members[index]))
        {
            if (session.Objects.RefCount(instance) == 0)
            {
                return true;
            }
        }

        return false;
    }

    private bool TryGetPosition(out Position position)
    {
        position = null!;
        return Receiver is { } receiver
            && session.Symbols.TryGetInstance(receiver, out var instance)
            && _positions.TryGetValue(instance, out position!);
    }
}
