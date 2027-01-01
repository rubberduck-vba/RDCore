using RDCore.Runtime.Execution;
using RDCore.SDK.Model.Values.Bindings;
using System.Reflection.Emit;

namespace RDCore.Runtime.Compiled;

internal sealed partial class ProcedureEmitter
{
    // the String slots, each by the local the cell its frame holds it in is held in.
    private readonly Dictionary<int, LocalBuilder> _texts = [];

    // the String fields, each by the local the cell the interpreter holds it in is held in.
    private readonly Dictionary<int, LocalBuilder> _textFields = [];

    // the Strings a Let appends to or a Mid statement changes, each by the local its appender is held in: null until its first append or Mid statement.
    private readonly Dictionary<int, LocalBuilder> _appenders = [];
    private static readonly Type Strings = typeof(StringOperations);

    // the two forms of StringOperations.TryRead: of the cell of a String variable, held in a local typed as it; of the cell of an array's element, an object.
    private static readonly Type[] TryReadCell = [typeof(ValueBindingHandle), typeof(string).MakeByRefType()];
    private static readonly Type[] TryReadObject = [typeof(object), typeof(string).MakeByRefType()];

    private void DeclareTextCells()
    {
        foreach (var slot in _analysis.TextSlots)
        {
            _texts[slot] = _il.DeclareLocal(typeof(ValueBindingHandle));
        }

        foreach (var slot in _analysis.TextFieldSlots)
        {
            _textFields[slot] = _il.DeclareLocal(typeof(ValueBindingHandle));
        }

        foreach (var slot in _analysis.AppendedTextSlots)
        {
            _appenders[slot] = _il.DeclareLocal(typeof(TextAppender));
        }
    }

    // the cell of the String in slot: its frame's, or a String field's, found where the interpreter finds it.
    private LocalBuilder TextCellOf(int slot) => _texts.TryGetValue(slot, out var cell) ? cell : _textFields[slot];

    // the cell of each String field (CompiledActivation.FieldCellOf; ReloadFieldCell found again, after the interpreter ran an instruction or the program
    // waited), cast once, here, as the frame's: none, for a field held otherwise, which compiled code then reads and writes nothing of.
    private void EmitTextFieldCells(bool found)
    {
        foreach (var (slot, cell) in _textFields)
        {
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Ldc_I4, _fieldNumbers[slot]);
            _il.Emit(OpCodes.Call, Activation.GetMethod(found ? nameof(CompiledActivation.ReloadFieldCell) : nameof(CompiledActivation.FieldCellOf))!);
            _il.Emit(OpCodes.Isinst, typeof(ValueBindingHandle));
            _il.Emit(OpCodes.Stloc, cell);
        }
    }

    // what the appender of a String holds, written into its cell before anything else reads it: compiled code, a callee given it by reference, the
    // interpreter, a debugger (StringOperations.WriteAppended).
    private void EmitWriteAppended(int slot)
    {
        if (_appenders.TryGetValue(slot, out var appender))
        {
            _il.Emit(OpCodes.Ldloc, appender);
            _il.Emit(OpCodes.Ldloc, _texts[slot]);
            _il.Emit(OpCodes.Call, Strings.GetMethod(nameof(StringOperations.WriteAppended))!);
        }
    }

    private void EmitWriteAppended()
    {
        foreach (var slot in _appenders.Keys)
        {
            EmitWriteAppended(slot);
        }
    }

    // the texts appended, each evaluated before any is appended, so that the interpreter, given the statement when one fails, finds the String as it was;
    // then joined, and appended at once (StringOperations.TryAppend).
    private void EmitTextAppend(TextAppendStep append)
    {
        var failure = RecoverAt(append.Offset);
        var ahead = EmitAhead(append.Ahead, failure);
        var texts = append.Appended.Select(appended => EmitTextInto(appended, failure)).ToList();
        ForgetAhead(ahead);
        var text = texts[0];
        foreach (var next in texts.Skip(1))
        {
            var joined = _il.DeclareLocal(typeof(string));
            _il.Emit(OpCodes.Ldloc, text);
            _il.Emit(OpCodes.Ldloc, next);
            _il.Emit(OpCodes.Call, Strings.GetMethod(nameof(StringOperations.Concat))!);
            _il.Emit(OpCodes.Stloc, joined);
            text = joined;
        }

        _il.Emit(OpCodes.Ldloca, _appenders[append.Slot]);
        _il.Emit(OpCodes.Ldloc, _texts[append.Slot]);
        _il.Emit(OpCodes.Ldloc, text);
        _il.Emit(OpCodes.Call, Strings.GetMethod(nameof(StringOperations.TryAppend))!);
        _il.Emit(OpCodes.Brfalse, failure);
    }

    // the text written into the String's cell as it is; one compiled code reads or writes nothing of, the interpreter's.
    private void EmitTextLet(TextLetStep textLet)
    {
        var failure = RecoverAt(textLet.Offset);
        var text = EmitTextInto(textLet.Value, failure);
        _il.Emit(OpCodes.Ldloc, TextCellOf(textLet.Slot));
        _il.Emit(OpCodes.Ldloc, text);
        _il.Emit(OpCodes.Call, Strings.GetMethod(nameof(StringOperations.Write))!);
        _il.Emit(OpCodes.Brfalse, Fail(failure));
    }

    // the Mid statement of a variable in its appender, made of its cell when it does not hold it (CompiledActivation.TryMid); of a parameter by reference,
    // in its cell (TryMidInCell). The start, the length and the value are evaluated before it is changed; one the statement declines is the
    // interpreter's, given what the appender holds (EmitSpill).
    private void EmitMid(MidStep mid)
    {
        var failure = RecoverAt(mid.Offset);
        var start = EmitPayload(mid.Start, failure);
        var length = mid.Length is { } given ? EmitPayload(given, failure) : default(Operand?);
        var value = EmitTextInto(mid.Value, failure);
        var buffered = _appenders.TryGetValue(mid.Slot, out var appender);
        _il.Emit(OpCodes.Ldarg_0);
        if (buffered)
        {
            _il.Emit(OpCodes.Ldloca, appender!);
        }

        _il.Emit(OpCodes.Ldloc, _texts[mid.Slot]);
        Load(start, mid.Start.Kind);
        if (length is { } counted)
        {
            Load(counted, mid.Length!.Kind);
            _il.Emit(OpCodes.Ldc_I4_1);
        }
        else
        {
            _il.Emit(OpCodes.Ldc_I8, 0L);
            _il.Emit(OpCodes.Ldc_I4_0);
        }

        _il.Emit(OpCodes.Ldloc, value);
        _il.Emit(OpCodes.Call, Activation.GetMethod(buffered ? nameof(CompiledActivation.TryMid) : nameof(CompiledActivation.TryMidInCell))!);
        _il.Emit(OpCodes.Brfalse, Fail(failure));
    }

    // the text assigned to the function result variable where its frame holds it (CompiledActivation.TryAssignResultText).
    private void EmitTextResultLet(TextResultLetStep resultLet)
    {
        var failure = RecoverAt(resultLet.Offset);
        var text = EmitTextInto(resultLet.Value, failure);
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldloc, text);
        _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.TryAssignResultText))!);
        _il.Emit(OpCodes.Brfalse, Fail(failure));
    }

    // the bool of two texts compared, on the stack (CompiledActivation.CompareText): their characters, a part of a text Mid$, Left$ or Right$ takes being
    // compared where the text holds it (EmitCharactersInto).
    private void EmitTextCompare(TextCompareNode compared, Label failure)
    {
        var ahead = EmitAhead(compared.Ahead, failure);
        var left = EmitCharactersInto(compared.Left, failure);
        var right = EmitCharactersInto(compared.Right, failure);
        ForgetAhead(ahead);
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldc_I4, (int)compared.Operator);
        _il.Emit(OpCodes.Ldloc, left);
        _il.Emit(OpCodes.Ldloc, right);
        _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.CompareText))!);
    }

    // the text an expression of Strings is, in a local of its own; a String whose cell holds no text compiled code reads goes to failure, with nothing on the
    // stack, and given what was evaluated before it when a call inside the statement was made (Fail).
    private LocalBuilder EmitTextInto(TextNode node, Label failure)
    {
        if (_ahead.TryGetValue(node, out var made))
        {
            return (LocalBuilder)made;
        }

        var text = _il.DeclareLocal(typeof(string));
        switch (node)
        {
            case TextConstantNode { Text: { } constant }:
                _il.Emit(OpCodes.Ldstr, constant);
                _il.Emit(OpCodes.Stloc, text);
                break;

            case TextConstantNode:
                _il.Emit(OpCodes.Ldnull);
                _il.Emit(OpCodes.Stloc, text);
                break;

            case TextSlotNode slot:
                EmitWriteAppended(slot.Slot);
                _il.Emit(OpCodes.Ldloc, TextCellOf(slot.Slot));
                _il.Emit(OpCodes.Ldloca, text);
                _il.Emit(OpCodes.Call, Strings.GetMethod(nameof(StringOperations.TryRead), TryReadCell)!);
                _il.Emit(OpCodes.Brfalse, Fail(failure));
                break;

            case TextResultNode:
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Ldloca, text);
                _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.TryReadResultText))!);
                _il.Emit(OpCodes.Brfalse, Fail(failure));
                break;

            // a Variant the frame holds in no Variant's cell (a parameter passed a String, an error, an object or nothing) is read from the frame.
            case VariantSlotTextNode variant:
                var uncelled = _il.DefineLabel();
                var read = _il.DefineLabel();
                _il.Emit(OpCodes.Ldloc, _variants[variant.Slot]);
                _il.Emit(OpCodes.Brfalse, uncelled);
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Ldloc, _variants[variant.Slot]);
                _il.Emit(OpCodes.Ldloca, text);
                _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.VariantText))!);
                _il.Emit(OpCodes.Br, read);
                _il.MarkLabel(uncelled);
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Ldc_I4, variant.Slot);
                _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.VariantValueOf))!);
                _il.Emit(OpCodes.Ldloca, text);
                _il.Emit(OpCodes.Call, Variants.GetMethod(nameof(VariantOperations.TextOf))!);
                _il.MarkLabel(read);
                _il.Emit(OpCodes.Brfalse, Fail(failure));
                break;

            case VariantElementTextNode { Element: var variantElement }:
                var array = EmitElementOf(variantElement.Array, variantElement.Subscripts, nameof(ArrayOperations.HeldElement), null, failure, orNone: false,
                    out var index);
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Ldloc, array);
                _il.Emit(OpCodes.Ldloc, index!);
                _il.Emit(OpCodes.Ldloca, text);
                _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.HeldText))!);
                _il.Emit(OpCodes.Brfalse, Fail(failure));
                break;

            case FieldTextNode field:
                EmitFieldText(field, text, failure);
                break;

            case TextElementNode element:
                _il.Emit(OpCodes.Ldloc, EmitElementCellOf(element.Array, element.Subscripts, nameof(ArrayOperations.ElementCell), null, failure));
                _il.Emit(OpCodes.Ldloca, text);
                _il.Emit(OpCodes.Call, Strings.GetMethod(nameof(StringOperations.TryRead), TryReadObject)!);
                _il.Emit(OpCodes.Brfalse, Fail(failure));
                break;

            case MemberTextNode member:
                EmitMemberText(member, text, failure);
                break;

            case TextSelectorNode selector:
                _il.Emit(OpCodes.Ldloc, _selects[selector.Select].Selector);
                _il.Emit(OpCodes.Stloc, text);
                break;

            case ErrTextNode err:
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(err.Source ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Ldloca, text);
                _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.TryReadErrText))!);
                _il.Emit(OpCodes.Brfalse, Fail(failure));
                break;

            case ConcatNode concat:
                var ahead = EmitAhead(concat.Ahead, failure);
                var left = EmitTextInto(concat.Left, failure);
                var right = EmitTextInto(concat.Right, failure);
                ForgetAhead(ahead);
                _il.Emit(OpCodes.Ldloc, left);
                _il.Emit(OpCodes.Ldloc, right);
                _il.Emit(OpCodes.Call, Strings.GetMethod(nameof(StringOperations.Concat))!);
                _il.Emit(OpCodes.Stloc, text);
                break;

            case ChrTextNode chr:
                var code = EmitPayload(chr.Code, failure);
                _il.Emit(OpCodes.Ldarg_0);
                Load(code, chr.Code.Kind);
                _il.Emit(OpCodes.Ldloca, text);
                _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.TryChr))!);
                _il.Emit(OpCodes.Brfalse, Fail(failure));
                break;

            case WholeTextNode whole:
                Load(EmitPayload(whole.Value, failure), whole.Value.Kind);
                _il.Emit(OpCodes.Call, Strings.GetMethod(nameof(StringOperations.OfWhole))!);
                EmitPrinted(whole.Printed);
                _il.Emit(OpCodes.Stloc, text);
                break;

            case FloatingTextNode floating:
                var number = EmitPayload(floating.Value, failure);
                _il.Emit(OpCodes.Ldarg_0);
                Load(number, floating.Value.Kind);
                _il.Emit(floating.Value.Kind is ScalarKind.Single ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.FloatingText))!);
                EmitPrinted(floating.Printed);
                _il.Emit(OpCodes.Stloc, text);
                break;

            case TypeNameTextNode typeName:
                EmitTypeName(typeName.Library, typeName.Slot is { } held ? _objects[held] : null, text);
                break;

            case FieldTypeNameTextNode fieldTypeName:
                EmitTypeName(fieldTypeName.Library, EmitObjectFieldCell(fieldTypeName.Field, failure), text);
                break;

            // TypeName of a Variant, by the subtype of an element held in place, or in its cell: what the cell does not say is the standard library's, which
            // compiled code calls.
            case VariantTypeNameTextNode variantTypeName:
                var named = _il.DefineLabel();
                var subtype = _il.DeclareLocal(typeof(long));
                var inPlace = _il.DefineLabel();
                _il.Emit(OpCodes.Ldloc, EmitVariantCellOf(variantTypeName.Variant, failure, subtype, inPlace));
                _il.Emit(OpCodes.Ldloca, text);
                _il.Emit(OpCodes.Call, Variants.GetMethod(nameof(VariantOperations.TypeName))!);
                _il.Emit(OpCodes.Brtrue, named);
                EmitLibraryVariantText(variantTypeName.Library, text, failure);
                _il.Emit(OpCodes.Br, named);
                _il.MarkLabel(inPlace);
                _il.Emit(OpCodes.Ldloc, subtype);
                _il.Emit(OpCodes.Call, ArraySupport.GetMethod(nameof(ArrayOperations.HeldTypeName))!);
                _il.Emit(OpCodes.Stloc, text);
                _il.MarkLabel(named);
                break;

            case IntrinsicTextNode typed:
                EmitIntrinsicText(typed, text, failure);
                break;

            case LibraryTextNode library:
                EmitLibraryText(library, text, failure);
                break;

            case LibraryVariantTextNode converting:
                EmitLibraryVariantText(converting, text, failure);
                break;

            case TextCallNode call:
                EmitTextCall(call, text, failure);
                break;
        }

        return text;
    }

    // the text of a number on the stack, made the output string Debug.Print writes of it when it is printed (PrintOutputEvaluator.OutputStringOfNumber).
    private void EmitPrinted(bool printed)
    {
        if (printed)
        {
            _il.Emit(OpCodes.Call, typeof(PrintOutputEvaluator).GetMethod(nameof(PrintOutputEvaluator.OutputStringOfNumber))!);
        }
    }

    // the text of every item, evaluated before any is written, so that the interpreter, given the statement when one fails, writes none twice; then each
    // written, and the line ended (CompiledActivation.Print, PrintLine).
    private void EmitPrint(PrintStep print)
    {
        var failure = RecoverAt(print.Offset);
        var texts = new LocalBuilder[print.Items.Count];
        for (var i = 0; i < texts.Length; i++)
        {
            texts[i] = EmitTextInto(print.Items[i], failure);
        }

        foreach (var text in texts)
        {
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Ldloc, text);
            _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.Print))!);
        }

        if (print.EndsLine)
        {
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.PrintLine))!);
        }

        // a break asked for while the output was written is answered before the next instruction, as the interpreter answers it.
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Call, Activation.GetProperty(nameof(CompiledActivation.WantsInterpreterAfterCall))!.GetMethod!);
        _il.Emit(OpCodes.Brtrue, WalkBackAt(print.Offset + 1));
    }

    // TypeName of the object a cell holds (of an object slot, or of an object field of a record), or of Nothing when there is no cell
    // (CompiledActivation.TryTypeNameOf); a call the function fails, or a cell that holds no object compiled code reads, gives the interpreter the call.
    private void EmitTypeName(int library, LocalBuilder? cell, LocalBuilder text)
    {
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldc_I4, _knowingAt);
        _il.Emit(OpCodes.Ldc_I4, library);
        if (cell is not null)
        {
            _il.Emit(OpCodes.Ldloc, cell);
            _il.Emit(OpCodes.Ldc_I4_0);
        }
        else
        {
            _il.Emit(OpCodes.Ldnull);
            _il.Emit(OpCodes.Ldc_I4_1);
        }

        _il.Emit(OpCodes.Ldloca, text);
        _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.TryTypeNameOf))!);
        _il.Emit(OpCodes.Brfalse, Fail(CallFailedAt(_knowingAt)));
    }

    // the texts of the arguments, each evaluated into a local before anything is called; then the call (CompiledActivation.TryCallLibraryText), of which an
    // error, or what is no String compiled code holds, gives the interpreter the call.
    private void EmitLibraryText(LibraryTextNode node, LocalBuilder text, Label failure)
    {
        var arguments = new LocalBuilder[node.Arguments.Count];
        for (var i = 0; i < arguments.Length; i++)
        {
            arguments[i] = EmitTextInto(node.Arguments[i], failure);
        }

        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldc_I4, _knowingAt);
        _il.Emit(OpCodes.Ldc_I4, node.Library);
        _il.Emit(OpCodes.Ldc_I4, arguments.Length);
        for (var i = 0; i < 3; i++)
        {
            if (i < arguments.Length)
            {
                _il.Emit(OpCodes.Ldloc, arguments[i]);
            }
            else
            {
                _il.Emit(OpCodes.Ldnull);
            }
        }

        _il.Emit(OpCodes.Ldloca, text);
        _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.TryCallLibraryText),
            [typeof(int), typeof(int), typeof(int), typeof(string), typeof(string), typeof(string), typeof(string).MakeByRefType()])!);
        _il.Emit(OpCodes.Brfalse, Fail(CallFailedAt(_knowingAt)));
    }

    // the arguments evaluated as a call of a function that returns a Variant evaluates them (EmitLibraryArguments); then the call
    // (CompiledActivation.TryCallLibraryVariantText). An error, or a result other than a String compiled code holds, gives the interpreter the call.
    private void EmitLibraryVariantText(LibraryVariantTextNode node, LocalBuilder text, Label failure)
    {
        var offset = _knowingAt;
        var (payloads, values) = EmitLibraryArguments(node.Library, node.Arguments, failure);
        LoadLibraryArguments(offset, node.Library, payloads, values);
        _il.Emit(OpCodes.Ldloca, text);
        _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.TryCallLibraryVariantText))!);
        _il.Emit(OpCodes.Brfalse, Fail(CallFailedAt(offset)));
    }
}
