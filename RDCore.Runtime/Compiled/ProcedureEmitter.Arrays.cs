using System.Reflection.Emit;
using RDCore.SDK.Model.Values.Runtime;

namespace RDCore.Runtime.Compiled;

// arrays. Each array parameter or variable compiled code reads is a local holding the cell its frame holds it in, fetched at the entry
// and again wherever every variable is read back (EmitReload); an element is found in the array that cell holds (kept from one access to the next while
// nothing can give the variable another array: KeepsArrays), and one that is not found (a subscript outside its dimension) is the interpreter's, at the
// instruction, which raises error 9.
internal sealed partial class ProcedureEmitter
{
    private static readonly Type ArraySupport = typeof(ArrayOperations);

    // the array slots, each by the local the cell its frame holds it in is held in.
    private readonly Dictionary<int, LocalBuilder> _arrays = [];

    // the array each array slot, and each Variant that holds one, holds, as compiled code keeps it with its shape (KeptArray): none until an element is
    // found in it, and none again after anything that may give the holder another array (KeepsArrays) and wherever every variable is read back. An array
    // field of a record is found through its record each time.
    private readonly Dictionary<int, LocalBuilder> _knownArrays = [];

    private void DeclareArrays()
    {
        foreach (var array in _analysis.Arrays)
        {
            _arrays[array.Slot] = _il.DeclareLocal(typeof(object));
            _knownArrays[array.Slot] = _il.DeclareLocal(typeof(KeptArray));
        }

        for (var i = 0; i < _analysis.HeldArrays.Count; i++)
        {
            if (_analysis.HeldArrays[i].Variant is not null)
            {
                _knownArrays[~i] = _il.DeclareLocal(typeof(KeptArray));
            }
        }
    }

    // whether the step being emitted keeps the arrays it finds (KeepsArrays).
    private bool _keepsArrays = true;

    // each operation of ArrayOperations that finds an array in its holder, and its twin that finds the array compiled code keeps.
    private static readonly Dictionary<string, string> KeptOperations = new(StringComparer.Ordinal)
    {
        [nameof(ArrayOperations.ScalarElement)] = nameof(ArrayOperations.KeptScalarElement),
        [nameof(ArrayOperations.VariantElement)] = nameof(ArrayOperations.KeptVariantElement),
        [nameof(ArrayOperations.ElementCell)] = nameof(ArrayOperations.KeptElementCell),
        [nameof(ArrayOperations.HeldElement)] = nameof(ArrayOperations.KeptHeldElement),
        [nameof(ArrayOperations.Bound)] = nameof(ArrayOperations.KeptBound),
    };

    // what an element is found in, onto the stack, for the operation of ArrayOperations named: the array compiled code keeps (by reference) and its holder,
    // for the operation's twin that finds it there (KeptOperations); or the holder alone. A step that may give a holder another array finds each in its
    // holder. The name of the operation to call is returned.
    private string LoadArrayFor(int array, string operation, Label failure)
    {
        if (!_keepsArrays || !_knownArrays.TryGetValue(array, out var known))
        {
            LoadArrayHolder(array, failure);
            return operation;
        }

        _il.Emit(OpCodes.Ldloca, known);
        LoadArrayHolder(array, failure);
        return KeptOperations[operation];
    }

    // every array compiled code keeps, let go of: each is found in its holder again.
    private void EmitForgetArrays()
    {
        foreach (var known in _knownArrays.Values)
        {
            _il.Emit(OpCodes.Ldloca, known);
            _il.Emit(OpCodes.Initobj, typeof(KeptArray));
        }
    }

    // whether nothing a step does can give an array slot or a Variant another array: a Let of a scalar, a String, an element or a field of a record of one of
    // these types, or of a whole record of a type that holds no object (letting go of one can run Class_Terminate, which can ReDim a module's array), a
    // condition, a jump that leaves no For Each, a For and its Next, an Err.Clear, the With and the End With of a block of a record, none of which calls anything; or a call
    // that gives an element by reference to a callee that calls nothing (KeepsArraysAcross). Such a step keeps the arrays kept before it, and the ones it
    // finds. What fails in one, the interpreter runs; then, as after a call the program waited in, every variable is read back (EmitReload) and no array is
    // kept.
    private bool KeepsArrays(CompiledStep step) => step switch
    {
        LetStep or TextLetStep or TextAppendStep or ElementLetStep or VariantElementLetStep or TextElementLetStep or VariantElementTextLetStep or FieldLetStep
            or VariantFieldLetStep or FieldTextLetStep or RecordLetStep { Counts: false } or BranchStep or AssertStep or LoopBackStep or ForOpenStep
                => !ProcedureAnalysis.MakesACall(step),
        JumpStep jump => !_analysis.LeavesForEach(jump.Offset, jump.Target),
        ForNextStep or ErrClearStep => true,
        CallStep call => KeepsArraysAcross(call),

        // the block of a record holds nothing to let go of; the End With of an object's can run Class_Terminate.
        WithStep with => with.Element is not null || with.Record is { IsBlock: false },
        EndWithStep end => _deferredBlocks.ContainsKey(end.Opener),
        _ => false,
    };

    // a call given an element is one of a callee that cannot tell it from a copy (ElementArgumentOf): it calls nothing and writes no array, object or Variant.
    // The statement must assign nothing the call returns, which could be assigned to a Variant that holds an array. Its other arguments run no code: a
    // statement that calls in one, or makes one by New, is not compiled when it gives an element (Admits). If such a statement were compiled,
    // it could not keep the arrays.
    private bool KeepsArraysAcross(CallStep call)
        => call.Arguments.Any(static argument => argument is ElementReferenceNode) && _analysis.Callees[call.Callee].Use is not CallUse.Assigned;

    // each array's cell, as the frame holds it: none, for one the frame holds no array in yet, whose elements compiled code then finds none of.
    private void EmitArrayEntry()
    {
        EmitArrayCells(unread: null);
        EmitForgetArrays();
    }

    // each array's cell, at the entry or found again (unread, EmitSlotCell).
    private void EmitArrayCells(Label? unread)
    {
        foreach (var slot in _arrays.Keys)
        {
            EmitArrayCell(slot, unread);
        }
    }

    // the cell of the array in slot, into its local: an array variable's as the frame holds it (ArrayCellOf); an array field's where the interpreter
    // finds it (FieldCellOf, ReloadFieldCell found again), as a field of another kind is. A field held in no cell is none, whose elements compiled code
    // finds none of, as an array variable's.
    private void EmitArrayCell(int slot, Label? unread)
    {
        if (!_fieldNumbers.TryGetValue(slot, out var number))
        {
            EmitSlotCell(slot, _arrays[slot], nameof(CompiledActivation.ArrayCellOf), unread);
            return;
        }

        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldc_I4, number);
        _il.Emit(OpCodes.Call, Activation.GetMethod(unread is null ? nameof(CompiledActivation.FieldCellOf) : nameof(CompiledActivation.ReloadFieldCell))!);
        _il.Emit(OpCodes.Stloc, _arrays[slot]);
    }

    private bool IsHeldByAVariant(int array) => array < 0 && _analysis.HeldArrays[~array].Variant is not null;

    // the cell an array is held in, onto the stack: an array slot's local; the array an array field is, found through its record now, none when there is no
    // record; or the cell of the Variant that holds it. ArrayOperations finds nothing in what holds no array. An array field is loaded with nothing under it
    // on the stack: the subscripts of the element its record may be can go to failure.
    private void LoadArrayHolder(int array, Label failure)
    {
        if (array >= 0)
        {
            _il.Emit(OpCodes.Ldloc, _arrays[array]);
            return;
        }

        switch (_analysis.HeldArrays[~array])
        {
            case { Field: { } field }:
                LoadRecordOf(field, HolderOf(field, failure));
                _il.Emit(OpCodes.Call, Records.GetMethod(nameof(RecordOperations.ArrayField))!);
                break;

            case { Variant: { } variant }:
                _il.Emit(OpCodes.Ldloc, _variants[variant]);
                break;

            default:
                throw new InvalidOperationException("A held array is held somewhere.");
        }
    }

    // the element a Let writes, when its value calls nothing: the element is found first and the value evaluated after it, after the calls of the subscripts,
    // as the interpreter evaluates them, where MS-VBAL §5.4.3.8 evaluates the value first (as EmitElementAndValue does for a value that calls). The same
    // element read in the value, at subscripts that are the same expressions, is then that cell. Nothing in between finds another array: the value calls
    // nothing, so no variable a subscript reads changes, and the holder holds the same array. Subscripts are compared as the nodes they are; one
    // made of a list (an element in a subscript) is never the same, and its element is found again. What the find of an element of the array a Variant
    // holds gives (ArrayOperations.HeldElement), which may be the array, is that find's alone.
    private (int Array, IReadOnlyList<PayloadNode> Subscripts, string Find, LocalBuilder Cell, LocalBuilder? Index)? _found;

    private T EmitFoundIn<T>(int array, IReadOnlyList<PayloadNode> subscripts, string find, LocalBuilder cell, LocalBuilder? index, Func<T> emitValue)
    {
        var outer = _found;
        _found = (array, subscripts, find, cell, index);
        try
        {
            return emitValue();
        }
        finally
        {
            _found = outer;
        }
    }

    // the element a Let writes, found by the operation of ArrayOperations named, and the value it is assigned (MS-VBAL §5.4.3.8). A value that calls is
    // evaluated first, as the interpreter evaluates the value before it finds the element (AssignValue): the subscripts are read as the call left them. A
    // value that calls nothing is evaluated once the element is found (EmitFoundIn). When a subscript calls, only a value that is a variable is: the
    // interpreter reads it as it assigns it, after the calls of the subscripts. Any other it evaluates before them, and one that fails makes none of them -
    // but of an element of the array a Variant holds, whose subscripts come first (ProcedureAnalysis.CallsAsAVariantAccessor), no value here calling the
    // workspace.
    private (LocalBuilder Cell, LocalBuilder? Index, T Value) EmitElementAndValue<T>(int array, IReadOnlyList<PayloadNode> subscripts, string find,
        ScalarKind? kind, Label failure, object value, Func<T> emitValue)
    {
        var calls = ProcedureAnalysis.MakesACall(value);
        if (subscripts.Any(ProcedureAnalysis.MakesACall) ? !IsHeldByAVariant(array) && (calls || !ProcedureAnalysis.IsAVariable(value)) : calls)
        {
            var first = emitValue();
            return (EmitElementOf(array, subscripts, find, kind, failure, orNone: false, out var after), after, first);
        }

        var cell = EmitElementOf(array, subscripts, find, kind, failure, orNone: false, out var index);
        return (cell, index, EmitFoundIn(array, subscripts, find, cell, index, emitValue));
    }

    private void EmitArrayStep(CompiledStep step)
    {
        switch (step)
        {
            // the element found and the value evaluated (EmitElementAndValue), then the value written. A value that reads a Variant declines what compiled code
            // does not evaluate, as a variable's Let does (FailureOf): the interpreter runs the Let.
            case ElementLetStep { Element: var element } let:
            {
                var (array, index, value) = EmitElementAndValue(element.Array, element.Subscripts, nameof(ArrayOperations.ScalarElement), element.Kind,
                    FailureAt(let.Offset), let.Value, () => EmitPayload(let.Value, FailureOf(let.Value, let.Offset)));
                _il.Emit(OpCodes.Ldloc, array);
                _il.Emit(OpCodes.Ldloc, index!);
                _il.Emit(OpCodes.Ldc_I4, (int)element.Kind);
                Load(value, element.Kind);
                var write = ScalarKinds.IsIntegral(element.Kind) ? nameof(ArrayOperations.WriteIntegral) : nameof(ArrayOperations.WriteFloating);
                _il.Emit(OpCodes.Call, ArraySupport.GetMethod(write)!);
                _il.Emit(OpCodes.Brfalse, Fail(FailureAt(let.Offset)));
                break;
            }

            // what the Variant element holds decides what its Let is, as a Variant variable's does (VariantLetStep): one the evaluation on payloads declines
            // (of a String, over an object) the interpreter runs alone, and compiled code goes on after it (ArrayOperations.WriteHeld). Of the array a Variant
            // holds, a Let whose subscripts call, as its value does, is the interpreter's (ProcedureAnalysis.CallsAsAVariantAccessor).
            case VariantElementLetStep { Element: var element } let:
            {
                var failure = RecoverAt(let.Offset);
                var (array, index, value) = EmitElementAndValue(element.Array, element.Subscripts, nameof(ArrayOperations.HeldElement), null, failure,
                    let.Value, () =>
                    {
                        var evaluated = _il.DeclareLocal(typeof(VariantPayload));
                        EmitVariantInto(let.Value, evaluated, failure);
                        return evaluated;
                    });
                _il.Emit(OpCodes.Ldloc, array);
                _il.Emit(OpCodes.Ldloc, index!);
                _il.Emit(OpCodes.Ldloca, value);
                _il.Emit(OpCodes.Call, ArraySupport.GetMethod(nameof(ArrayOperations.WriteHeld))!);
                _il.Emit(OpCodes.Brfalse, Fail(failure));
                break;
            }

            // a copy of the text, into the Variant's cell (VariantOperations.WriteText): an element of the array a Variant holds that is none is the
            // interpreter's, which let-coerces the String to the element's type.
            case VariantElementTextLetStep { Element: var element } let:
            {
                var failure = RecoverAt(let.Offset);
                var (cell, _, text) = EmitElementAndValue(element.Array, element.Subscripts, nameof(ArrayOperations.VariantElement), null, failure,
                    let.Value, () => EmitTextInto(let.Value, failure));
                _il.Emit(OpCodes.Ldloc, cell);
                _il.Emit(OpCodes.Ldloc, text);
                _il.Emit(OpCodes.Call, Variants.GetMethod(nameof(VariantOperations.WriteText))!);
                _il.Emit(OpCodes.Brfalse, Fail(failure));
                break;
            }

            case TextElementLetStep { Element: var element } let:
            {
                var failure = RecoverAt(let.Offset);
                var (cell, _, text) = EmitElementAndValue(element.Array, element.Subscripts, nameof(ArrayOperations.ElementCell), null, failure, let.Value,
                    () => EmitTextInto(let.Value, failure));
                _il.Emit(OpCodes.Ldloc, cell);
                _il.Emit(OpCodes.Ldloc, text);
                _il.Emit(OpCodes.Call, Strings.GetMethod(nameof(StringOperations.Write))!);
                _il.Emit(OpCodes.Brfalse, Fail(failure));
                break;
            }

            // the statement run by the interpreter, every variable written into the frame its bounds are read from; the error it raises is given to the
            // activation's handler as a call's is (CallFailedAt), the statement not run again. The cell of each array is found again after it; after one
            // that may have let go of an object, every variable is read back, as after a call (EmitReadBack), which finds each array's too.
            case ArrayStatementStep statement:
                EmitSpill();
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Ldc_I4, statement.Offset);
                _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.RunStatement))!);
                _il.Emit(OpCodes.Brfalse, CallFailedAfterSpillAt(statement.Offset));
                if (statement.Releases)
                {
                    EmitReadBack(statement.Offset + 1);
                    break;
                }

                foreach (var slot in statement.Arrays)
                {
                    EmitArrayCell(slot, unread: null);
                }

                break;

            default:
                throw new InvalidOperationException($"No IL for {step.GetType().Name}.");
        }
    }

    private Operand EmitArrayPayload(PayloadNode node, Label failure)
    {
        switch (node)
        {
            case ElementNode element:
            {
                var (array, index) = EmitElement(element, failure);
                var read = _il.DeclareLocal(ClrTypeOf(element.Kind));
                _il.Emit(OpCodes.Ldloc, array);
                _il.Emit(OpCodes.Ldloc, index);
                _il.Emit(OpCodes.Ldc_I4, (int)element.Kind);
                _il.Emit(OpCodes.Ldloca, read);
                var reader = ScalarKinds.IsIntegral(element.Kind) ? nameof(ArrayOperations.ReadIntegral) : nameof(ArrayOperations.ReadFloating);
                _il.Emit(OpCodes.Call, ArraySupport.GetMethod(reader)!);
                _il.Emit(OpCodes.Brfalse, Fail(failure));
                return new Operand(read, 0, 0);
            }

            case ArrayBoundNode bound:
            {
                var dimension = bound.Dimension is { } given ? EmitPayload(given, failure) : new Operand(null, 1, 0);
                var result = _il.DeclareLocal(typeof(long));
                var operation = LoadArrayFor(bound.Array, nameof(ArrayOperations.Bound), failure);
                _il.Emit(bound.Upper ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                Load(dimension, ScalarKind.Long);
                _il.Emit(OpCodes.Ldloca, result);
                _il.Emit(OpCodes.Call, ArraySupport.GetMethod(operation)!);
                _il.Emit(OpCodes.Brfalse, Fail(failure));
                return new Operand(result, 0, 0);
            }

            // Is of an element of an array of objects, as IsNode compares variables: an element no object was ever Set to is the interpreter's.
            case ElementIsNode compared:
            {
                var left = compared.Left is { } l ? EmitObjectOperand(l, failure) : null;
                var right = compared.Right is { } r ? EmitObjectOperand(r, failure) : null;
                var same = _il.DeclareLocal(typeof(bool));
                if (left is not null && right is not null)
                {
                    _il.Emit(OpCodes.Ldloc, left);
                    _il.Emit(OpCodes.Ldloc, right);
                    _il.Emit(OpCodes.Ldloca, same);
                    _il.Emit(OpCodes.Call, Objects.GetMethod(nameof(ObjectOperations.Is))!);
                }
                else
                {
                    _il.Emit(OpCodes.Ldloc, left ?? right!);
                    _il.Emit(OpCodes.Ldloca, same);
                    _il.Emit(OpCodes.Call, Objects.GetMethod(nameof(ObjectOperations.IsNothing))!);
                }

                _il.Emit(OpCodes.Brfalse, Fail(failure));
                _il.Emit(OpCodes.Ldloc, same);
                return AsBoolean();
            }

            // TypeOf, as the interpreter tests it; of Nothing, which raises error 91, the interpreter's.
            case ElementTypeOfNode typeOf:
            {
                var cell = EmitObjectOperand(typeOf.Element, failure);
                var isOf = _il.DeclareLocal(typeof(bool));
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Ldloc, cell);
                _il.Emit(OpCodes.Ldc_I4, typeOf.Class);
                _il.Emit(OpCodes.Ldloca, isOf);
                _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.TypeOf))!);
                _il.Emit(OpCodes.Brfalse, failure);
                _il.Emit(OpCodes.Ldloc, isOf);
                return AsBoolean();
            }

            // IsEmpty, IsNull or VarType of a Variant, by the subtype of an element held in place, or in its cell: what the cell does not say is the standard
            // library's, which compiled code calls, or the interpreter.
            case VariantInformationNode information:
            {
                var answer = _il.DeclareLocal(information.Function is VariantInformation.VarType ? typeof(long) : typeof(bool));
                var result = _il.DeclareLocal(typeof(long));
                var called = _il.DefineLabel();
                var done = _il.DefineLabel();
                var subtype = _il.DeclareLocal(typeof(long));
                var inPlace = _il.DefineLabel();
                _il.Emit(OpCodes.Ldloc, EmitVariantCellOf(information.Variant, failure, subtype, inPlace));
                _il.Emit(OpCodes.Ldloca, answer);
                _il.Emit(OpCodes.Call, Variants.GetMethod(information.Function switch
                {
                    VariantInformation.IsEmpty => nameof(VariantOperations.IsEmpty),
                    VariantInformation.IsNull => nameof(VariantOperations.IsNull),
                    _ => nameof(VariantOperations.VarType),
                })!);
                _il.Emit(OpCodes.Brfalse, information.Library is null ? failure : called);
                _il.Emit(OpCodes.Ldloc, answer);
                if (information.Function is not VariantInformation.VarType)
                {
                    _il.Emit(OpCodes.Neg);
                    _il.Emit(OpCodes.Conv_I8);
                }

                _il.Emit(OpCodes.Stloc, result);
                _il.Emit(OpCodes.Br, done);

                // an element held in place: VarType is its subtype; IsEmpty and IsNull, whether it is Empty's or Null's.
                _il.MarkLabel(inPlace);
                _il.Emit(OpCodes.Ldloc, subtype);
                if (information.Function is not VariantInformation.VarType)
                {
                    _il.Emit(OpCodes.Ldc_I8, (long)(information.Function is VariantInformation.IsEmpty ? VBVarType.VBEmpty : VBVarType.VBNull));
                    _il.Emit(OpCodes.Ceq);
                    _il.Emit(OpCodes.Neg);
                    _il.Emit(OpCodes.Conv_I8);
                }

                _il.Emit(OpCodes.Stloc, result);
                _il.Emit(OpCodes.Br, done);
                _il.MarkLabel(called);
                if (information.Library is { } library)
                {
                    Load(EmitLibraryCall(library, failure), information.Kind);
                    _il.Emit(OpCodes.Stloc, result);
                }

                _il.MarkLabel(done);
                return new Operand(result, 0, 0);
            }

            default:
                throw new InvalidOperationException($"No IL for {node.GetType().Name}.");
        }
    }

    private void EmitArrayVariantInto(VariantNode node, LocalBuilder result, Label failure)
    {
        if (node is not VariantElementNode element)
        {
            throw new InvalidOperationException($"No IL for {node.GetType().Name}.");
        }

        var array = EmitElementOf(element.Array, element.Subscripts, nameof(ArrayOperations.HeldElement), null, failure, orNone: false, out var index);
        _il.Emit(OpCodes.Ldloc, array);
        _il.Emit(OpCodes.Ldloc, index!);
        _il.Emit(OpCodes.Ldloca, result);
        _il.Emit(OpCodes.Call, ArraySupport.GetMethod(nameof(ArrayOperations.ReadHeld))!);
        _il.Emit(OpCodes.Brfalse, failure);
    }

    // the cell a Variant compiled code reads the subtype of is held in, in a local: a Variant's of the activation, or an element's of an array of Variants.
    // An element the array holds in place has no cell made for it: its subtype goes in subtype, and the code to inPlace (ArrayOperations.HeldSubtype).
    private LocalBuilder EmitVariantCellOf(VariantNode variant, Label failure, LocalBuilder subtype, Label inPlace)
    {
        if (variant is not VariantElementNode element)
        {
            return _variants[((VariantSlotNode)variant).Slot];
        }

        var array = EmitElementOf(element.Array, element.Subscripts, nameof(ArrayOperations.HeldElement), null, failure, orNone: false, out var index);
        _il.Emit(OpCodes.Ldloc, array);
        _il.Emit(OpCodes.Ldloc, index!);
        _il.Emit(OpCodes.Ldloca, subtype);
        _il.Emit(OpCodes.Call, ArraySupport.GetMethod(nameof(ArrayOperations.HeldSubtype))!);
        _il.Emit(OpCodes.Brtrue, inPlace);

        var cell = _il.DeclareLocal(typeof(object));
        _il.Emit(OpCodes.Ldloc, array);
        _il.Emit(OpCodes.Ldloc, index!);
        _il.Emit(OpCodes.Call, ArraySupport.GetMethod(nameof(ArrayOperations.HeldVariantCell))!);
        _il.Emit(OpCodes.Stloc, cell);
        _il.Emit(OpCodes.Ldloc, cell);
        _il.Emit(OpCodes.Brfalse, Fail(failure));
        return cell;
    }

    // the cell an object operand is held in, in a local: an object variable's, a Variant's, the one of what a call returned or a New made, or a record's
    // field's or an element's, none when there is no record or the element is outside its dimension, which ObjectOperations reads no reference in.
    private LocalBuilder EmitObjectOperand(ObjectOperand operand, Label failure)
    {
        switch (operand)
        {
            case ObjectSlotOperand slot:
                return _objects[slot.Slot];

            case VariantObjectOperand variant:
                return _variants[variant.Slot];

            case ObjectFieldNode field:
                return EmitObjectFieldCell(field.Field, failure);

            case ObjectCallOperand returned:
                return EmitObjectCall(returned.Call, failure);

            case NewOperand created:
                return EmitNew(created.Made);

            default:
                throw new InvalidOperationException($"No IL for {operand.GetType().Name}.");
        }
    }

    // what each element given by reference to a call is held in, by the argument: the array it is found in, its flat index, and the cell of its own the callee
    // is given, which holds what the element held when it was found (ElementReferenceNode).
    private readonly Dictionary<ElementReferenceNode, (LocalBuilder Array, LocalBuilder Index, LocalBuilder Cell)> _elementCells = new(ReferenceEqualityComparer.Instance);

    // the element found once, where the argument is evaluated, and a cell holding what it holds: the callee's parameter. The cell is the call site's, in a local
    // of the activation, made at its first pass (CompiledActivation.ElementCellFor). None found is the interpreter's, which raises error 9.
    private Operand EmitElementReference(ElementReferenceNode reference, Label failure)
    {
        var (array, index) = EmitElement(reference.Element, failure);
        var kind = reference.Kind;
        var read = _il.DeclareLocal(ClrTypeOf(kind));
        _il.Emit(OpCodes.Ldloc, array);
        _il.Emit(OpCodes.Ldloc, index);
        _il.Emit(OpCodes.Ldc_I4, (int)kind);
        _il.Emit(OpCodes.Ldloca, read);
        _il.Emit(OpCodes.Call, ArraySupport.GetMethod(ScalarKinds.IsIntegral(kind) ? nameof(ArrayOperations.ReadIntegral) : nameof(ArrayOperations.ReadFloating))!);
        _il.Emit(OpCodes.Brfalse, Fail(failure));

        var cell = _il.DeclareLocal(typeof(object));
        _il.Emit(OpCodes.Ldloc, cell);
        _il.Emit(OpCodes.Ldc_I4, (int)kind);
        LoadAsBoth(new Operand(read, 0, 0), kind);
        _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.ElementCellFor))!);
        _il.Emit(OpCodes.Stloc, cell);
        _elementCells[reference] = (array, index, cell);
        return new Operand(cell, 0, 0);
    }

    // a call given elements is made with their copies only where nothing could tell (CompiledActivation.CopiesElements), and never given one element twice
    // (ArrayOperations.IsTheSameElement), the parameters of which are second names for each other: the interpreter makes it otherwise.
    private void EmitElementChecks(CallStep call, Label failure)
    {
        var held = call.Arguments.OfType<ElementReferenceNode>().Select(argument => _elementCells[argument]).ToList();
        if (held.Count == 0)
        {
            return;
        }

        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.CopiesElements))!);
        _il.Emit(OpCodes.Brfalse, Fail(failure));
        for (var i = 0; i < held.Count; i++)
        {
            for (var j = i + 1; j < held.Count; j++)
            {
                _il.Emit(OpCodes.Ldloc, held[i].Array);
                _il.Emit(OpCodes.Ldloc, held[i].Index);
                _il.Emit(OpCodes.Ldloc, held[j].Array);
                _il.Emit(OpCodes.Ldloc, held[j].Index);
                _il.Emit(OpCodes.Call, ArraySupport.GetMethod(nameof(ArrayOperations.IsTheSameElement))!);
                _il.Emit(OpCodes.Brtrue, Fail(failure));
            }
        }
    }

    // what each cell given for an element holds once the callee is done, written to the element it was found as, whether the callee returned or failed.
    private void EmitElementWriteBacks(CallStep call)
    {
        foreach (var argument in call.Arguments.OfType<ElementReferenceNode>())
        {
            var (array, index, cell) = _elementCells[argument];
            _il.Emit(OpCodes.Ldloc, array);
            _il.Emit(OpCodes.Ldloc, index);
            _il.Emit(OpCodes.Ldc_I4, (int)argument.Kind);
            _il.Emit(OpCodes.Ldloc, cell);
            _il.Emit(OpCodes.Call, ArraySupport.GetMethod(nameof(ArrayOperations.WriteBack))!);
        }
    }

    // what each element of an array of records given by reference to a call is held in, by the argument: the array it is found in, which the call locks, its
    // flat index there, and its cell, which the callee's parameter is a second name for (ElementAliasNode).
    private readonly Dictionary<ElementAliasNode, (LocalBuilder Array, LocalBuilder Index, LocalBuilder Cell)> _elementAliases = new(ReferenceEqualityComparer.Instance);

    // the element found once, where the argument is evaluated: its array and its flat index, all a call made with no activation is given. None found is the
    // interpreter's, which raises error 9.
    private Operand EmitElementAlias(ElementAliasNode alias, Label failure)
    {
        var array = EmitElementOf(alias.Array, alias.Subscripts, nameof(ArrayOperations.HeldElement), null, failure, orNone: false, out var index);
        _elementAliases[alias] = (array, index!, _il.DeclareLocal(typeof(object)));
        return default;
    }

    // the cells of the elements found for a call that has an activation (CompiledActivation.AliasOfElement). None given is the interpreter's, which makes the
    // call.
    private void EmitElementAliasCells(CallStep call, Label failure)
    {
        foreach (var alias in call.Arguments.OfType<ElementAliasNode>())
        {
            var (array, index, cell) = _elementAliases[alias];
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Ldloc, array);
            _il.Emit(OpCodes.Ldloc, index);
            _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.AliasOfElement))!);
            _il.Emit(OpCodes.Stloc, cell);
            _il.Emit(OpCodes.Ldloc, cell);
            _il.Emit(OpCodes.Brfalse, Fail(failure));
        }
    }

    // whether a step is a call given an element of an array of records by reference, that runs nothing of the program before it is made: a call or a New among
    // its arguments may give a holder another array before the element is found.
    private static bool LendsAnElement(CompiledStep step)
        => step is CallStep call && call.Arguments.Any(static argument => argument is ElementAliasNode) && !ProcedureAnalysis.MakesACall(call)
            && !ProcedureAnalysis.CallsForAnObject(call);

    // after a call that lent elements (LendsAnElement), and the end of its statement: every array kept is let go of, since the callee may have given any holder
    // another one, but each array an element was lent of, while its holder holds it still (ArrayOperations.KeepHeld). The lock alone does not say so: it ends
    // with the callee, before an object the call returned, or one its result replaces, is let go of, whose Class_Terminate can ReDim the array. A call that
    // failed does not come here: every variable is read back after it, and no array is kept (EmitReload).
    private void EmitKeepLent(CallStep call)
    {
        var lent = call.Arguments.OfType<ElementAliasNode>().Select(static alias => alias.Array).ToHashSet();
        foreach (var (array, known) in _knownArrays)
        {
            _il.Emit(OpCodes.Ldloca, known);
            if (lent.Contains(array))
            {
                _il.Emit(OpCodes.Ldloc, _arrays[array]);
                _il.Emit(OpCodes.Call, ArraySupport.GetMethod(nameof(ArrayOperations.KeepHeld))!);
            }
            else
            {
                _il.Emit(OpCodes.Initobj, typeof(KeptArray));
            }
        }
    }

    // the arrays of the elements a call is given by reference locked, just before the callee runs (CompiledActivation.LockArray). The locks of a call made
    // directly end with its activation; those of one made through the invoker, when the invoker returns (CompiledActivation.Call).
    private void EmitArrayLocks(CallStep call)
    {
        foreach (var argument in call.Arguments.OfType<ElementAliasNode>())
        {
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Ldloc, _elementAliases[argument].Array);
            _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.LockArray))!);
        }
    }

    // an element of an array of a scalar kind, in locals: the array, which holds it as bytes, and its flat index; its subscripts evaluated first, none
    // outside a dimension.
    private (LocalBuilder Array, LocalBuilder Index) EmitElement(ElementNode element, Label failure)
    {
        var array = EmitElementOf(element.Array, element.Subscripts, nameof(ArrayOperations.ScalarElement), element.Kind, failure, orNone: false,
            out var index);
        return (array, index!);
    }

    // the cell ArrayOperations' find gives of the element at the subscripts, each evaluated first; none goes to failure, unless orNone keeps it. After a call
    // inside the instruction, the interpreter is given what was evaluated (Fail), and the call is not made again.
    private LocalBuilder EmitElementCellOf(int array, IReadOnlyList<PayloadNode> elementSubscripts, string find, ScalarKind? kind, Label failure, bool orNone = false)
        => EmitElementOf(array, elementSubscripts, find, kind, failure, orNone, out _);

    // what the find gives, as EmitElementCellOf says: of an element of a scalar kind, the array, with the element's flat index in index.
    private LocalBuilder EmitElementOf(int array, IReadOnlyList<PayloadNode> elementSubscripts, string find, ScalarKind? kind, Label failure, bool orNone,
        out LocalBuilder? index)
    {
        var heldFind = find == nameof(ArrayOperations.HeldElement);
        if (_found is { } found && found.Array == array && found.Subscripts.SequenceEqual(elementSubscripts)
            && found.Find == nameof(ArrayOperations.HeldElement) == heldFind)
        {
            index = found.Index;
            return found.Cell;
        }

        var subscripts = new Operand[elementSubscripts.Count];
        for (var i = 0; i < subscripts.Length; i++)
        {
            subscripts[i] = EmitPayload(elementSubscripts[i], failure);
        }

        var cell = _il.DeclareLocal(typeof(object));
        var operation = LoadArrayFor(array, find, failure);
        if (kind is { } scalar)
        {
            _il.Emit(OpCodes.Ldc_I4, (int)scalar);
        }

        _il.Emit(OpCodes.Ldc_I4, subscripts.Length);
        for (var i = 0; i < 3; i++)
        {
            if (i < subscripts.Length)
            {
                Load(subscripts[i], ScalarKind.Long);
            }
            else
            {
                _il.Emit(OpCodes.Ldc_I8, 0L);
            }
        }

        index = kind is null && !heldFind ? null : _il.DeclareLocal(typeof(int));
        if (index is not null)
        {
            _il.Emit(OpCodes.Ldloca, index);
        }

        _il.Emit(OpCodes.Call, ArraySupport.GetMethod(operation)!);
        _il.Emit(OpCodes.Stloc, cell);
        if (!orNone)
        {
            _il.Emit(OpCodes.Ldloc, cell);
            _il.Emit(OpCodes.Brfalse, Fail(failure));
        }

        return cell;
    }
}
