using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Types;

namespace RDCore.Runtime.Compiled;

// what compiled code holds a field it reaches as: the kind rule, one case for each kind of field, with its run-time side in CompiledActivation.CellOfKind. Which fields compiled code reaches is ProcedureAnalysis.Fields.cs's.
internal sealed partial class ProcedureAnalysis
{
    // whether compiled code holds field, numbered slot, and how: false leaves it the interpreter's, which runs what reads or writes it.
    private bool TakesFieldOfKind(ITypedSymbol field, int slot)
    {
        // a scalar is held in its cell (CellSlots), which compiled code reads and writes it in, as it does a parameter passed by reference.
        if (ScalarKinds.Of(field.ResolvedType) is { } kind)
        {
            _slots[slot] = kind;
            _ = _cellSlots.Add(slot);
            return true;
        }

        // a record is held by its cell, its holder (RecordSlots), which compiled code finds the record and its fields in each time.
        if (field.ResolvedType is VBUserDefinedType)
        {
            _ = _cellSlots.Add(slot);
            _ = _recordSlots.Add(slot);
            return true;
        }

        // an object is held in its cell (ObjectSlots), whose reference compiled code reads, and which a Set it runs stores in and counts, as the interpreter does.
        if (IsObjectType(field.ResolvedType))
        {
            _ = _objectSlots.Add(slot);
            return true;
        }

        // a String of variable length is held in its cell, whose text compiled code reads and writes at once (TextFieldSlots): other activations reach a field
        // while this one runs, so nothing of it is kept across a call. A fixed-length String pads and truncates what it is assigned: the interpreter's.
        if (IsText(field.ResolvedType))
        {
            _ = _textFieldSlots.Add(slot);
            return true;
        }

        // an array is held in its cell, as an array variable of the activation is (Arrays, which ArrayOf numbers it in by its slot): compiled code finds an
        // element in the array the cell holds each time, and a ReDim the interpreter runs stores the array it makes in the same cell.
        return field.ResolvedType is VBArrayType;
    }
}
