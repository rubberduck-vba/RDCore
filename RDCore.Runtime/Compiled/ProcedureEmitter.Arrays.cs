using System.Reflection.Emit;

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
        [nameof(ArrayOperations.VariantElementToRead)] = nameof(ArrayOperations.KeptVariantElementToRead),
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
    // these types, a condition, a jump that leaves no For Each, a For and its Next, none of which calls anything. Such a step keeps the arrays kept before it,
    // and the ones it finds, until it gives a function what a Variant holds (EmitLibraryArguments). What fails in one, the interpreter runs, after which every
    // variable is read back (EmitReload), and no array is kept.
    private bool KeepsArrays(CompiledStep step) => step switch
    {
        LetStep or TextLetStep or TextAppendStep or ElementLetStep or VariantElementLetStep or TextElementLetStep or VariantElementTextLetStep or FieldLetStep
            or VariantFieldLetStep or FieldTextLetStep or BranchStep or AssertStep or LoopBackStep or ForOpenStep => !ProcedureAnalysis.MakesACall(step),
        JumpStep jump => !_analysis.LeavesForEach(jump.Offset, jump.Target),
        ForNextStep => true,
        _ => false,
    };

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

    // whether an array is the one a Variant holds, whose elements are of a type known only when one is found (ArrayOperations.HeldElement).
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
    // nothing (pure), so no variable a subscript reads changes, and the holder holds the same array. Subscripts are compared as the nodes they are; one
    // made of a list (an element in a subscript) is never the same, and its element is found again. What the find of an element of the array a Variant
    // holds gives (ArrayOperations.HeldElement), which may be the array, is that find's alone.
    private (int Array, IReadOnlyList<PayloadNode> Subscripts, string Find, LocalBuilder Cell, LocalBuilder? Index)? _found;

    private T EmitFoundIn<T>(int array, IReadOnlyList<PayloadNode> subscripts, string find, LocalBuilder cell, LocalBuilder? index, bool pure,
        Func<T> emitValue)
    {
        var outer = _found;
        _found = pure ? (array, subscripts, find, cell, index) : null;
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
    // value that calls nothing is evaluated once the element is found (EmitFoundIn): after the calls of the subscripts, which the interpreter makes before it
    // reads what the value reads. A value that gives a function what a Variant holds may run the default member of an object, which may give the array's
    // holder another array: the element is found again after it, and before it too, so that a subscript outside its dimension gives the interpreter the Let
    // before anything ran. When a subscript may run one too, the element is found only after the value, so that the subscript is evaluated once, and it
    // is found in the array the holder held before the subscripts were evaluated, as the interpreter finds it.
    private (LocalBuilder Cell, LocalBuilder? Index, T Value) EmitElementAndValue<T>(int array, IReadOnlyList<PayloadNode> subscripts, string find,
        ScalarKind? kind, Label failure, object value, Func<T> emitValue)
    {
        var runsCode = ProcedureAnalysis.GivesAVariant(value);
        var subscriptRunsCode = runsCode && subscripts.Any(ProcedureAnalysis.GivesAVariant);
        if (ProcedureAnalysis.MakesACall(value) || subscriptRunsCode)
        {
            var first = emitValue();
            return (EmitElementOf(array, subscripts, find, kind, failure, orNone: false, out var after, arrayFirst: subscriptRunsCode), after, first);
        }

        var cell = EmitElementOf(array, subscripts, find, kind, failure, orNone: false, out var index);
        var evaluated = EmitFoundIn(array, subscripts, find, cell, index, pure: !runsCode, emitValue);
        if (runsCode)
        {
            cell = EmitElementOf(array, subscripts, find, kind, failure, orNone: false, out index);
        }

        return (cell, index, evaluated);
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
            // (of a String, over an object) the interpreter runs alone, and compiled code goes on after it. Of the array a Variant holds, a Let whose
            // subscripts call, as its value does, is the interpreter's (ProcedureAnalysis.CallsAsAVariantAccessor); an element of a scalar kind is assigned
            // the value let-coerced to it (ArrayOperations.WriteHeld).
            case VariantElementLetStep { Element: var element } let:
            {
                var failure = RecoverAt(let.Offset);
                var held = IsHeldByAVariant(element.Array);
                var find = held ? nameof(ArrayOperations.HeldElement) : nameof(ArrayOperations.VariantElement);
                var (cell, index, value) = EmitElementAndValue(element.Array, element.Subscripts, find, null, failure, let.Value, () =>
                {
                    var evaluated = _il.DeclareLocal(typeof(VariantPayload));
                    EmitVariantInto(let.Value, evaluated, failure);
                    return evaluated;
                });
                _il.Emit(OpCodes.Ldloc, cell);
                if (held)
                {
                    _il.Emit(OpCodes.Ldloc, index!);
                }

                _il.Emit(OpCodes.Ldloc, value);
                var write = held ? ArraySupport.GetMethod(nameof(ArrayOperations.WriteHeld)) : Variants.GetMethod(nameof(VariantOperations.Write));
                _il.Emit(OpCodes.Call, write!);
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

            // IsEmpty, IsNull or VarType of a Variant, in its cell: what the cell does not say is the standard library's, which compiled code calls, or the
            // interpreter.
            case VariantInformationNode information:
            {
                var answer = _il.DeclareLocal(information.Function is VariantInformation.VarType ? typeof(long) : typeof(bool));
                var result = _il.DeclareLocal(typeof(long));
                var called = _il.DefineLabel();
                var done = _il.DefineLabel();
                _il.Emit(OpCodes.Ldloc, EmitVariantCellOf(information.Variant, failure));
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

        // an element read as a value is found where its value is, the variable of a scalar type a param array element refers to included; the element an
        // instruction found to write (EmitFoundIn) is a Variant's cell, read as it is. Of the array a Variant holds, one of a scalar kind is read as the
        // Variant that holds its value (ArrayOperations.ReadHeld).
        if (IsHeldByAVariant(element.Array))
        {
            var found = EmitElementOf(element.Array, element.Subscripts, nameof(ArrayOperations.HeldElement), null, failure, orNone: false, out var index);
            _il.Emit(OpCodes.Ldloc, found);
            _il.Emit(OpCodes.Ldloc, index!);
            _il.Emit(OpCodes.Ldloca, result);
            _il.Emit(OpCodes.Call, ArraySupport.GetMethod(nameof(ArrayOperations.ReadHeld))!);
            _il.Emit(OpCodes.Brfalse, failure);
            return;
        }

        var cell = EmitElementCellOf(element.Array, element.Subscripts, nameof(ArrayOperations.VariantElementToRead), null, failure);
        _il.Emit(OpCodes.Ldloc, cell);
        _il.Emit(OpCodes.Ldloca, result);
        _il.Emit(OpCodes.Call, Variants.GetMethod(nameof(VariantOperations.ReadElement))!);
        _il.Emit(OpCodes.Brfalse, failure);
    }

    // the cell a Variant compiled code reads in its cell is held in, in a local: a Variant's of the activation, or an element's of an array of Variants.
    private LocalBuilder EmitVariantCellOf(VariantNode variant, Label failure) => variant is VariantElementNode element
        ? EmitElementCellOf(element.Array, element.Subscripts, nameof(ArrayOperations.VariantElement), null, failure)
        : _variants[((VariantSlotNode)variant).Slot];

    // the cell an object operand of Is or TypeOf is held in, in a local: an object variable's, a Variant's, or an element's, none when it is outside its
    // dimension, which ObjectOperations reads no reference in.
    private LocalBuilder EmitObjectOperand(ObjectOperand operand, Label failure)
    {
        switch (operand)
        {
            case ObjectSlotOperand slot:
                return _objects[slot.Slot];

            case VariantObjectOperand variant:
                return _variants[variant.Slot];

            case ObjectElementNode element:
                return EmitElementCellOf(element.Array, element.Subscripts, nameof(ArrayOperations.ElementCell), null, failure, orNone: true);

            case ObjectFieldNode field:
                return EmitObjectFieldCell(field.Field, failure);

            case ObjectCallOperand returned:
                return EmitObjectCall(returned.Call, failure);

            default:
                throw new InvalidOperationException($"No IL for {operand.GetType().Name}.");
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

    // what the find gives, as EmitElementCellOf says: of an element of a scalar kind, the array, with the element's flat index in index. With arrayFirst, the
    // array its holder holds is read before the subscripts are evaluated, and the element found in it (ArrayOperations.ArrayIn).
    private LocalBuilder EmitElementOf(int array, IReadOnlyList<PayloadNode> elementSubscripts, string find, ScalarKind? kind, Label failure, bool orNone,
        out LocalBuilder? index, bool arrayFirst = false)
    {
        var heldFind = find == nameof(ArrayOperations.HeldElement);
        if (_found is { } found && found.Array == array && found.Subscripts.SequenceEqual(elementSubscripts)
            && found.Find == nameof(ArrayOperations.HeldElement) == heldFind)
        {
            index = found.Index;
            return found.Cell;
        }

        LocalBuilder? before = null;
        if (arrayFirst)
        {
            before = _il.DeclareLocal(typeof(object));
            LoadArrayHolder(array, failure);
            _il.Emit(OpCodes.Call, ArraySupport.GetMethod(nameof(ArrayOperations.ArrayIn))!);
            _il.Emit(OpCodes.Stloc, before);
        }

        var subscripts = new Operand[elementSubscripts.Count];
        for (var i = 0; i < subscripts.Length; i++)
        {
            subscripts[i] = EmitPayload(elementSubscripts[i], failure);
        }

        var cell = _il.DeclareLocal(typeof(object));
        var operation = find;
        if (before is not null)
        {
            _il.Emit(OpCodes.Ldloc, before);
        }
        else
        {
            operation = LoadArrayFor(array, find, failure);
        }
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
