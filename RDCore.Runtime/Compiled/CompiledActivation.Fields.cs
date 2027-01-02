using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.Memory;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Runtime.Compiled;

// where compiled code finds the cell of a field it reaches, and how long it keeps it: the scope rule. What a cell found is - which cells compiled code takes
// for a field of a kind - is CompiledActivation.FieldKinds.cs's.
public sealed partial class CompiledActivation
{
    /// <summary>
    /// The cell of the field numbered <paramref name="number"/>: the one the interpreter resolves the variable to, which compiled
    /// code reads and writes it in: the object's, for a variable of <c>Me</c>'s class or a <c>Static</c> variable of a member of it, and the session's, for
    /// a variable of a standard module or a <c>Static</c> variable of a procedure of one.
    /// </summary>
    /// <param name="number">The number the body knows the field by.</param>
    /// <returns><see langword="null"/> when it is held in no cell compiled code takes for its kind: the activation is then the interpreter's.</returns>
    public object? FieldCellOf(int number)
    {
        var field = _body.Fields[number];
        return field.Scope is FieldScope.Object ? ObjectFieldCellOf(number, field) : SessionFieldCellOf(number, field);
    }

    /// <summary>
    /// The cell of a field (<see cref="FieldCellOf"/>), found again after the interpreter ran an instruction or the program waited.
    /// </summary>
    /// <param name="number">The number the body knows the field by.</param>
    /// <returns><see langword="null"/> when the frame cannot be read, or the field is held in no cell compiled code takes for its kind.</returns>
    public object? ReloadFieldCell(int number) => FailsAccessAtRandom() ? null : FieldCellOf(number);

    // Me is the object the activation was entered on (EnterMemberDirectly), or the one its frame is a call on, which the interpreter resolves a field on.
    private object? ObjectFieldCellOf(int number, CompiledField field)
    {
        var instance = _instance ?? (Frame.Target is { } target && _session.Symbols.TryGetInstance(target, out var on) ? on : null);
        if (instance is null)
        {
            return null;
        }

        // what this activation found last for the field, while the object's slot still holds what it held then (_fieldCells).
        if (instance is ObjectInstance holder && _fieldCells?[number] is { Held: { } kept } found && holder.StillHolds(found.Index, kept))
        {
            return found.Cell;
        }

        // the field by its index in the fields the object holds, found once for the list it indexes (CompiledBody.ObjectFieldIndices); a Static local, which
        // no such list holds, by its symbol.
        // a record's bytes, or the cell the object's slot holds: read there, as the binding would find it, without asking for the binding.
        var index = IndicesOn(_body, instance)[number];
        if (index >= 0 && instance is ObjectInstance live && live.HeldCellOf(index) is { } held)
        {
            var cell = held is IBindingHandle binding ? CellOfKind(field, binding) : held;
            (_fieldCells ??= new FieldCell[_body.Fields.Count])[number] = new FieldCell(index, held, cell);
            return cell;
        }

        return (index < 0 ? instance.TryResolve(field.Symbol, out var bound) : instance.TryResolve(index, out bound)) ? CellOfKind(field, bound) : null;
    }

    // the cell of each field of Me the activation found last, by the number the body knows it by, with what the object's slot held as it was found
    // (ObjectInstance.HeldCellOf): the field's cell for as long as the slot holds that. What a slot holds is the object's own, which no other object's slot
    // holds; and a field given an address since, or a record whose binding was asked for since, is held otherwise. Kept while the activation is a spare of
    // its place of the stack, so a loop that calls the member on one object finds each cell once; the object itself is not kept: it goes once nothing
    // else holds it.
    private FieldCell[]? _fieldCells;

    private readonly record struct FieldCell(int Index, object Held, object? Cell);

    // the index of each field of Me body reaches in the fields instance holds (IndicesIn), found once for each list of them.
    private static int[] IndicesOn(CompiledBody body, IObjectInstance instance)
    {
        var fields = instance.Fields;
        var known = body.ObjectFieldIndices;
        if (known is null || !ReferenceEquals(known.Fields, fields))
        {
            known = new FieldIndices(fields, IndicesIn(body, fields));
            body.ObjectFieldIndices = known;
        }

        return known.Indices;
    }

    // the index of each field of Me the body reaches in fields, by the number the body knows it by; -1 for any other.
    private static int[] IndicesIn(CompiledBody body, IReadOnlyList<SDK.Model.Symbols.Abstract.Symbol> fields)
    {
        var indices = new int[body.Fields.Count];
        for (var number = 0; number < indices.Length; number++)
        {
            indices[number] = -1;
            if (body.Fields[number] is { Scope: FieldScope.Object, Symbol: var symbol })
            {
                for (var index = 0; index < fields.Count; index++)
                {
                    if (fields[index].SemanticId == symbol.SemanticId)
                    {
                        indices[number] = index;
                        break;
                    }
                }
            }
        }

        return indices;
    }

    // the session's cell, found as the interpreter finds a variable of the session (RuntimeExpressionEvaluator.BindingOf): where the session holds it, and
    // not on the object of whichever activation is current.
    private object? SessionFieldCellOf(int number, CompiledField field)
    {
        if (_session.Storage is not SessionStorage storage)
        {
            return null;
        }

        // the cells the body found last in the same storage, while nothing was allocated, freed or rebound since (CompiledBody.SessionFields).
        var known = _body.SessionFields;
        if (known is null || known.Generation != storage.Generation || !known.Storage.TryGetTarget(out var was) || !ReferenceEquals(was, storage))
        {
            known = new SessionFieldCells(new WeakReference<SessionStorage>(storage), storage.Generation, new object?[_body.Fields.Count]);
            _body.SessionFields = known;
        }

        if (known.Cells[number] is { } cached)
        {
            return cached;
        }

        var found = _session.Symbols is SessionSymbols symbols && symbols.TryGetSessionCell(field.Symbol, out var held) ? CellOfKind(field, held) : null;
        known.Cells[number] = found;
        return found;
    }
}
