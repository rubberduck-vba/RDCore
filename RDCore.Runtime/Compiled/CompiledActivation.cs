using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.Frames;
using RDCore.Runtime.LanguageCore.Instructions;
using RDCore.Runtime.Semantics;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Semantics;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace RDCore.Runtime.Compiled;

/// <summary>
/// An activation of a procedure that runs compiled: what its compiled code is given, and everything it calls besides the payload
/// operations - reading its parameters, polling for what stops a program, and handing the activation to the interpreter.
/// </summary>
/// <remarks>
/// <para>
/// The activation's frame is laid out, its parameters given and its variables declared, as for an activation the interpreter runs, unless its body holds
/// every variable of its own (<see cref="CompiledBody.NeedsFrame"/>). The activation is then on the stack without a frame, however the call was made, and
/// is given the frame only when something is to see it. Compiled code reads its parameters from their cells, or from what the activation was given, when it
/// starts, and keeps its variables in its own locals from then on: the cells are written again only when the activation is handed to the interpreter.
/// </para>
/// <para>
/// It is handed to the interpreter - <em>walked back</em> - at an instruction boundary: when an operation declines or raises an error, which the
/// interpreter then evaluates as it always does, with the message and the location it always gives; and when the program is to stop, which the interpreter
/// stops it for. Compiled code writes its variables into their cells and the state of each <c>For</c> loop it is in into the frame, and the interpreter runs
/// the rest of the activation from that instruction.
/// </para>
/// </remarks>
public sealed partial class CompiledActivation : ILightActivation
{
    private readonly IRuntimeSession _session;
    private readonly InstructionList _list;
    private readonly ProcedureExecutor _executor;
    private RuntimeEvaluationContext _context;
    private readonly CompiledBody _body;
    private readonly ISessionHalt _halt;

    // what made the activation, which makes the activations of the calls it makes through their callees' typed entries, and ends them (EnterDirectly): the
    // session's own, never one the body was compiled with - a body is shared by every session composed over the same scopes.
    private readonly RuntimeProcedureInvoker _invoker;

    // the activation's frame; none for one of a call compiled code made directly, until something is to see it: it is then made
    // (RuntimeCallStack.MaterializeLights), and the activation is held in it from then on.
    private CallStackFrame? _frame;

    // what an activation without a frame holds in place of one: the procedure it is of, the stack it is on, the instruction of the call it is making and the
    // number of that call among the body's callees (-1 when it is making none), or of the call of a function of the standard library among the body's
    // libraries (-1 when it is making none), and its function result variable: a payload, or the text of a String (CompiledBody.ResultIsText).
    private readonly VBTypeMemberSymbol? _procedure;
    private readonly RuntimeCallStack? _stack;
    private int _pc;
    private int _call = -1;
    private int _library = -1;
    private ScalarPayload _result;
    private string? _resultText;
    private bool _hasResult;

    // the error handling policy its On Error statements set, which its frame is given when the frame is made: an error compiled code fails at is handed to
    // the interpreter, which makes the frame, so an activation without a frame never has an error to handle.
    private ErrorHandlerState _errorHandler = ErrorHandlerState.Disabled;

    // whether an On Error statement set _errorHandler since the activation began.
    private bool _errorHandlerSet;

    // the cell of each slot held in one (CompiledBody.CellSlots), by its number: what compiled code reads and writes the variable in, and what the frame
    // holds, given it as soon as there is one (TakeReference).
    private readonly object?[] _cells;

    // whether each numbered cell is the activation's own although its slot is a parameter passed by reference: the cell of a value (TakeReference).
    private readonly bool[] _ownsCell;

    // the cell of each String of the activation (CompiledBody.TextSlots), by its number, which its frame is given: when it is made (MakeFrame), or as the
    // entry finds the cell (StringCellOf); and whether each is the caller's variable, which a parameter passed by reference is a second name for
    // (TakeTextReference).
    private readonly TextCell?[] _texts;
    private readonly bool[] _textAliases;

    // whether a frame was given a cell of _texts: they are then the frame's too, and the next call is given cells of its own, as those of _objects are.
    private bool _textsGiven;

    // the cell of each object parameter and variable of an activation without a frame (CompiledBody.ObjectSlots), by its number: made as compiled code
    // first finds it (ObjectCellOf), and given to the frame when it is made (MakeFrame). Cells no frame was given are the activation's alone: what they held
    // is let go of when it returns (ReturnedDirectly), and they hold Nothing for its next call, made in it again (Begin).
    private readonly ValueBindingHandle?[] _objects;

    // whether a frame was given the cells of _objects: they are then the frame's too, and the next call is given cells of its own.
    private bool _objectsGiven;

    internal CompiledActivation(IRuntimeSession session, CallStackFrame frame, InstructionList list, ProcedureExecutor executor, RuntimeEvaluationContext context,
        CompiledBody body, RuntimeProcedureInvoker invoker)
        : this(session, list, executor, context, body, invoker, procedure: null)
    {
        _frame = frame;
        frame.RunsCompiled = true;
    }

    // an activation of a call compiled code makes directly, on the stack without a frame (EnterDirectly).
    private CompiledActivation(IRuntimeSession session, InstructionList list, ProcedureExecutor executor, RuntimeEvaluationContext context, CompiledBody body,
        RuntimeProcedureInvoker invoker, VBTypeMemberSymbol? procedure)
    {
        (_session, _list, _executor, _context, _body, _invoker, _procedure) = (session, list, executor, context, body, invoker, procedure);
        _halt = session.Halt;
        (_sessionHalt, _table, _errors) = (session.Halt as SessionHalt, (session.Symbols as SessionSymbols)?.Table, session.Errors as SessionErrorState);
        _stack = session.CallStack as RuntimeCallStack;
        _cells = body.CellSlots.Count == 0 ? [] : new object?[body.CellSlots.Count];
        _ownsCell = body.CellSlots.Count == 0 ? [] : new bool[body.CellSlots.Count];
        _texts = body.TextSlots.Length == 0 ? [] : new TextCell?[body.TextSlots.Length];
        _textAliases = body.TextSlots.Length == 0 ? [] : new bool[body.TextSlots.Length];
        _objects = body.ObjectSlots.Length == 0 ? [] : new ValueBindingHandle?[body.ObjectSlots.Length];
        _objectAliases = body.ObjectSlots.Length == 0 ? [] : new bool[body.ObjectSlots.Length];
        _aliases = body.AliasSlots.Length == 0 ? [] : new IBindingHandle?[body.AliasSlots.Length];
        Begin();
    }

    // what every activation begins with, one made again too (EnterDirectly): the session's symbols as they are now, which a call made directly is given by
    // the activation that makes it, which found them unchanged (MayEnterDirectly). What nothing reads before it is written again is left as it is:
    // the cells of scalars (TakeReference, CellOf), and of records and arrays (TakeAlias), which the call and the entry give before anything else runs. So
    // is the error handling of an activation that ran no On Error.
    private void Begin(ScopeTree? scopes = null)
    {
        BeginTexts();
        BeginObjects();
        (_entered, _instance, _me) = (null, null, null);
        _scopes = scopes ?? _session.Symbols.Scopes;

        if (_errorHandlerSet)
        {
            (_errorHandler, _errorHandlerSet) = (ErrorHandlerState.Disabled, false);
        }

        _directAt = -1;
        (_pc, _call, _library, _hasResult, _resultText, _failed, _unspilled) = (0, -1, -1, false, null, null, false);
        _givenCount = 0;
        _knowns?.Clear();
        _untilPoll = PollInterval;
        _handedOver = false;

        // the safepoint the activation is handed to the interpreter at, under the random walk-back (CompiledBody.NextRandomSafepoint).
        if (CompiledExecution.WalksBackAtRandom)
        {
            _untilPoll = _body.NextRandomSafepoint();
        }

        _untilFailedAccess = CompiledExecution.FailsReloadsAtRandom ? _body.NextRandomFailedAccess() : 0;
    }

    // the Strings' cells the last call left are the activation's alone, and hold vbNullString for the next: all but those of its caller's variables, and those
    // a frame was given or the memory has an address of, which others may still read.
    private void BeginTexts()
    {
        for (var number = 0; number < _texts.Length; number++)
        {
            if (_textsGiven || _textAliases[number] || _texts[number] is { Address: not null })
            {
                (_texts[number], _textAliases[number]) = (null, false);
            }
            else
            {
                _texts[number]?.StoreText(null);
            }
        }

        _textsGiven = false;
    }

    // whether the interpreter was given the activation's frame since it began (Interpret, AfterFailedCall, Recover). One it was not given ran its compiled
    // code to the end, and holds what an activation that returned from a call made directly holds: the invoker may begin it again for its next call of the
    // body (BeginAgain).
    private bool _handedOver;

    /// <summary>
    /// Whether the activation, made by the invoker for a call through it, ran its compiled code to the end without handing its frame to the interpreter: the
    /// invoker may then begin it again for its next call of the same body (<see cref="BeginAgain"/>).
    /// </summary>
    internal bool ReturnedInCompiledCode => !_handedOver;

    /// <summary>
    /// Whether the activation runs <paramref name="list"/>, the instructions <paramref name="body"/> was compiled from, for <paramref name="invoker"/>: an
    /// activation the invoker keeps is begun again only for a call of the same code.
    /// </summary>
    /// <param name="body">The compiled body of the call.</param>
    /// <param name="list">The instructions the body was compiled from.</param>
    /// <param name="invoker">The invoker that makes the call.</param>
    internal bool Runs(CompiledBody body, InstructionList list, RuntimeProcedureInvoker invoker)
        => ReferenceEquals(_body, body) && ReferenceEquals(_list, list) && ReferenceEquals(_invoker, invoker);

    /// <summary>
    /// Begins the activation again for another call the invoker makes of the body, in <paramref name="frame"/>, the call's frame, as an activation made for
    /// the call begins.
    /// </summary>
    /// <param name="frame">The call's frame.</param>
    /// <param name="context">The context the body's code is evaluated in.</param>
    internal void BeginAgain(CallStackFrame frame, RuntimeEvaluationContext context)
    {
        (_frame, _context) = (frame, context);
        frame.RunsCompiled = true;
        Begin();
    }

    /// <summary>
    /// Lets go of the frame of the call the activation returned from, and of what it held, while the invoker keeps it for its next call of the body.
    /// </summary>
    internal void LetGoAfterCall()
    {
        _frame = null;
        Array.Clear(_cells);
        LetGoOfMe();
        LetGoOfBareMembers();
    }

    // how many accesses of the frame the activation makes before the one it fails, under the random failed accesses (CompiledExecution.FailsReloadsAtRandom):
    // 0 when it fails none.
    private int _untilFailedAccess;

    private bool FailsAccessAtRandom() => _untilFailedAccess > 0 && --_untilFailedAccess == 0;

    /// <summary>
    /// Whether the cell compiled code is about to find again, after the interpreter ran an instruction or the program waited, cannot be read: the
    /// activation is then the interpreter's, from where it is. One fails only under the random failed accesses.
    /// </summary>
    public bool FailsReload() => FailsAccessAtRandom();

    CallStackFrame ILightActivation.MakeFrame()
    {
        // a member of a class entered on an object (EnterMemberDirectly): its frame holds Me in the cell the activation has it in, which lets go of it. An
        // activation that let go of Me already (LetGoOfMyself) counts nothing here.
        HoldMe();
        var frame = _entered is { } member && _me is { } me
            ? _invoker.CreateMemberFrame(member, _list, _instance!.ObjectId, me)
            : _invoker.CreateCompiledFrame(_procedure!, _list);
        (frame.Pc, frame.RunsCompiled, frame.ErrorHandler, frame.LetsGoBefore) = (_pc, true, _errorHandler, _letsGoBefore);
        if (_call >= 0)
        {
            _ = frame.EnterCall(_body.Callees[_call].CallLocation);
        }
        else if (_library >= 0)
        {
            _ = frame.EnterCall(_body.Libraries[_library].Site);
        }

        // a String or a Variant result is what it was last assigned, or its type's default before it is first assigned, as the invoker seeds a frame's.
        if (_body.ResultIsText || _body.ResultIsVariant)
        {
            frame.ReturnValue = ObjectReferences.AssignResult(_session, frame.ResultCell, _body.ResultIsText ? HeldResultText() : HeldResultVariant());
        }
        else if (_hasResult)
        {
            frame.AssignResult(_result);
        }

        for (var number = 0; number < _cells.Length; number++)
        {
            Hold(frame, number);
        }

        for (var number = 0; number < _texts.Length; number++)
        {
            HoldText(frame, number);
        }

        GiveObjects(frame);
        GiveAliases(frame);
        GiveResult(frame);
        GiveBlocks(frame);

        // a parameter the invoker gave a payload that compiled code has not read yet: the interpreter, given the activation before its entry ran, reads it
        // in its cell. One compiled code read is in its locals, which it writes into the frame before the interpreter is given the activation (Spill).
        for (var i = 0; i < _givenCount; i++)
        {
            if (_givenSlots[i] is var slot and >= 0 && !frame.IsSlotFilled(slot))
            {
                frame.PushPayload(_body.SlotSymbols[slot], _given[i], slot);
            }
        }

        return frame;
    }

    // the payload of each scalar parameter passed by value the invoker gave an activation it made without a frame (EnterThroughInvoker), and its slot - the
    // complement of it once compiled code read it as it began (TryRead): from then on, the parameter is compiled code's, as one
    // given through a typed entry is.
    private int[] _givenSlots = [];
    private ScalarPayload[] _given = [];
    private int _givenCount;

    /// <summary>
    /// The activation of a call the invoker makes of <paramref name="procedure"/>, whose compiled code holds every variable of its own
    /// (<see cref="CompiledBody.NeedsFrame"/>), on the stack without a frame, as a call compiled code makes directly is (<see cref="EnterDirectly"/>): in the
    /// activation of the same body that last left its place of the stack, begun again. The invoker then gives it its arguments
    /// (<see cref="GivePayload"/>, <see cref="GiveReference"/>, <see cref="TakeText"/>, <see cref="TakeTextReference"/>), and runs its body.
    /// </summary>
    /// <param name="session">The session the call is made in.</param>
    /// <param name="stack">The session's call stack.</param>
    /// <param name="procedure">The procedure called.</param>
    /// <param name="list">The procedure's lowered body.</param>
    /// <param name="executor">The interpreter the activation is handed to.</param>
    /// <param name="body">The procedure's compiled body.</param>
    /// <param name="invoker">The invoker that makes the call.</param>
    /// <param name="made">Whether the activation was made for the call, rather than begun again.</param>
    /// <returns><see langword="null"/> when the call stack is full.</returns>
    internal static CompiledActivation? EnterThroughInvoker(IRuntimeSession session, RuntimeCallStack stack, VBTypeMemberSymbol procedure, InstructionList list,
        ProcedureExecutor executor, CompiledBody body, RuntimeProcedureInvoker invoker, out bool made)
    {
        CompiledActivation activation;
        if (SpareOf(stack, procedure, list, body, invoker) is { } spare)
        {
            spare._frame = null;
            spare.Begin();
            (activation, made) = (spare, false);
        }
        else
        {
            (activation, made) = (new CompiledActivation(session, list, executor, new RuntimeEvaluationContext(procedure.Uri), body, invoker, procedure), true);
        }

        return stack.TryPushLight(activation) ? activation : null;
    }

    /// <summary>
    /// Gives the scalar parameter passed by value in <paramref name="slot"/> of an activation the invoker made without a frame
    /// (<see cref="EnterThroughInvoker"/>) its argument, a payload of the parameter's type, which compiled code reads as it begins.
    /// </summary>
    /// <param name="slot">The parameter's slot.</param>
    /// <param name="payload">The argument.</param>
    internal void GivePayload(int slot, ScalarPayload payload)
    {
        if (_givenCount == _given.Length)
        {
            Array.Resize(ref _given, Math.Max(4, _given.Length * 2));
            Array.Resize(ref _givenSlots, _given.Length);
        }

        (_givenSlots[_givenCount], _given[_givenCount]) = (slot, payload);
        _givenCount++;
    }

    /// <summary>
    /// Gives the scalar parameter passed by reference in <paramref name="slot"/> of an activation the invoker made without a frame
    /// (<see cref="EnterThroughInvoker"/>) the cell of its argument (<see cref="TakeReference"/>): the caller's variable, or a cell of a value
    /// (<see cref="ScalarCell.IsGivenValue"/>).
    /// </summary>
    /// <param name="slot">The parameter's slot.</param>
    /// <param name="cell">The argument's cell.</param>
    internal void GiveReference(int slot, ScalarCell cell) => TakeReference(CellNumberOf(slot), cell);

    // the number of the cell of the slot (CompiledBody.CellSlots); -1 when the slot is held in none.
    private int CellNumberOf(int slot)
    {
        for (var number = 0; number < _body.CellSlots.Count; number++)
        {
            if (_body.CellSlots[number] == slot)
            {
                return number;
            }
        }

        return -1;
    }

    // the payload the invoker gave the parameter in slot, when compiled code has not read it yet: it is read once, as the activation begins.
    private bool TryTakeGiven(int slot, out ScalarPayload payload)
    {
        for (var i = 0; i < _givenCount; i++)
        {
            if (_givenSlots[i] == slot)
            {
                _givenSlots[i] = ~slot;
                payload = _given[i];
                return true;
            }
        }

        payload = default;
        return false;
    }

    /// <summary>
    /// The activation's frame, when it has one; <see langword="null"/> when it is on the stack without one.
    /// </summary>
    internal CallStackFrame? HeldFrame => _frame;

    // the frame given the String numbered number, when it has none in its slot: a parameter passed by reference given its caller's variable is a second name
    // for it (PushAlias), as a scalar's is; any other is the activation's own (PushText).
    private void HoldText(CallStackFrame frame, int number)
    {
        var slot = _body.TextSlots[number];
        if (_texts[number] is not { } cell || frame.IsSlotFilled(slot))
        {
            return;
        }

        _textsGiven = true;
        var symbol = _body.SlotSymbols[slot];
        if (_textAliases[number])
        {
            frame.PushAlias(symbol, cell, slot);
        }
        else
        {
            frame.PushText(symbol, cell, slot);
        }
    }

    /// <summary>
    /// Gives the <c>String</c> parameter in <paramref name="slot"/> of a call compiled code makes directly (<see cref="EnterDirectly"/>,
    /// <see cref="EnterMemberDirectly"/>) the text of its argument (MS-VBAL §5.3.1.11): a cell of the activation's own holding it, as the interpreter's
    /// callee makes one of a <c>String</c> given by value, or of a value given to a parameter passed by reference.
    /// </summary>
    /// <param name="slot">The parameter's slot (<see cref="CompiledCallee.TextSlots"/>).</param>
    /// <param name="text">The text given; <see langword="null"/> for <c>vbNullString</c>.</param>
    public void TakeText(int slot, string? text)
    {
        if (_texts[Array.IndexOf(_body.TextSlots, slot)] is { } own)
        {
            own.StoreText(text);
            return;
        }

        HoldGivenText(slot, new TextCell(new VBRuntimeValue<string>(text!)), alias: false);
    }

    /// <summary>
    /// Gives the <c>String</c> parameter passed by reference in <paramref name="slot"/> of a call compiled code makes directly (<see cref="EnterDirectly"/>,
    /// <see cref="EnterMemberDirectly"/>) the cell of the caller's variable, a <see cref="TextCell"/>, which the parameter is a second name for
    /// (MS-VBAL §5.3.1.11): what it is assigned is what the variable holds, and the variable has one address, whichever of its names is asked for it first.
    /// </summary>
    /// <param name="slot">The parameter's slot (<see cref="CompiledCallee.TextSlots"/>).</param>
    /// <param name="cell">The cell of the caller's variable.</param>
    public void TakeTextReference(int slot, object cell) => HoldGivenText(slot, (TextCell)cell, alias: true);

    /// <summary>
    /// Whether the cell of a <c>String</c> variable is one a call made directly gives a parameter passed by reference (<see cref="TakeTextReference"/>): a
    /// <see cref="TextCell"/>, which knows the address the variable has. A parameter bound to another cell (an element of an array) is given the address,
    /// through the invoker (<see cref="SetVariableReference"/>).
    /// </summary>
    /// <param name="cell">The cell of the variable given.</param>
    public static bool IsTextCell(object? cell) => cell is TextCell;

    // the cell held for the parameter: a frame made as the call was made, under a debugger, is given it as the entry finds its Strings' cells, before
    // anything can see the frame (StringCellOf); any other when it is made (MakeFrame).
    private void HoldGivenText(int slot, TextCell cell, bool alias)
    {
        var number = Array.IndexOf(_body.TextSlots, slot);
        (_texts[number], _textAliases[number]) = (cell, alias);
    }

    // the frame given the cell numbered number, when it has none for its slot: a parameter passed by reference's is its caller's variable, which the frame
    // has a second name for (PushAlias), unless it was given a value (TakeReference); any other is the activation's own.
    private void Hold(CallStackFrame frame, int number)
    {
        var slot = _body.CellSlots[number];
        if (_cells[number] is not ScalarCell cell || frame.IsSlotFilled(slot))
        {
            return;
        }

        var symbol = _body.SlotSymbols[slot];
        if (symbol is VBParameterSymbol parameter && RuntimeProcedureInvoker.IsByRef(parameter.ParameterKind) && !_ownsCell[number])
        {
            frame.PushAlias(symbol, cell, slot);
        }
        else
        {
            frame.PushCell(symbol, cell, slot);
        }
    }

    /// <summary>
    /// Holds <paramref name="cell"/>, the argument of a parameter passed by reference (its caller's variable, or a cell of its own that a value was
    /// copied into), as the cell numbered <paramref name="number"/>. For a variable, the frame has the parameter as a second name for it, now or when
    /// the frame is made. A cell of a value (<see cref="NewCell"/>) is the activation's own, as the cell the interpreter makes of a value given to such a
    /// parameter is its callee's: the frame lets go of it, and of the address it was given, as it lets go of its variables. A procedure the activation
    /// passes the parameter to by reference gets that cell as a variable of the activation's.
    /// </summary>
    /// <param name="number">The number of the cell.</param>
    /// <param name="cell">The argument's cell.</param>
    public void TakeReference(int number, object cell)
    {
        _ownsCell[number] = cell is ScalarCell { IsGivenValue: true };
        if (_ownsCell[number])
        {
            Unsafe.As<ScalarCell>(cell).IsGivenValue = false;
        }

        _cells[number] = cell;
        if (_frame is { } frame)
        {
            Hold(frame, number);
        }
    }

    /// <summary>
    /// The cell numbered <paramref name="number"/>, of a scalar slot that is not a parameter passed by reference: the frame's, when it holds one for it (the
    /// cell an interpreted caller gave a parameter, a variable it declared), and otherwise one holding the payload of the slot's kind, whose other half
    /// compiled code gives as zero, which the frame is given.
    /// </summary>
    /// <returns><see langword="null"/> when the frame holds the variable in no cell of its kind: the activation is then the interpreter's.</returns>
    public object? CellOf(int number, long integral, double floating)
    {
        var slot = _body.CellSlots[number];
        var type = VBEnumType.AsDeclaredType(((ITypedSymbol)_body.SlotSymbols[slot]).ResolvedType);
        if (_frame is { } frame && frame.IsSlotFilled(slot))
        {
            var held = frame.TryGetSlotCell(slot, out var cell) && cell is ScalarCell scalar && scalar.Type.Equals(type) ? scalar : null;
            _cells[number] = held;
            return held;
        }

        var made = ScalarCell.Of(new ScalarPayload(type, integral, floating));
        TakeReference(number, made);
        return made;
    }

    /// <summary>
    /// The cell of the parameter passed by reference in <paramref name="slot"/>, as an interpreted caller gave it: its variable, or a cell its value was
    /// copied into: the frame's, or the one the invoker gave an activation without a frame (<see cref="GiveReference"/>).
    /// </summary>
    /// <returns><see langword="false"/> when the parameter is bound to an address - a field, an element - which is the interpreter's to read.</returns>
    public bool TryReadReference(int slot, out object? cell)
    {
        if (_frame is null && CellNumberOf(slot) is var number and >= 0 && _cells[number] is ScalarCell given)
        {
            cell = given;
            return true;
        }

        cell = Frame.TryGetSlotCell(slot, out var held) && held is ScalarCell scalar ? scalar : null;
        return cell is not null;
    }

    /// <summary>
    /// The bits of a floating-point result, the way a procedure's answer carries it.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long BitsOf(double value) => BitConverter.DoubleToInt64Bits(value);

    /// <summary>
    /// The floating-point result whose bits <see cref="BitsOf"/> gave.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double FromBits(long bits) => BitConverter.Int64BitsToDouble(bits);

    /// <summary>The payload of a cell of an integral kind, when it holds one.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool ReadIntegral(object cell, out long value)
    {
        var read = Unsafe.As<ScalarCell>(cell).TryRead(out var payload);
        value = payload.Integral;
        return read;
    }

    /// <summary>The payload of a cell of a floating-point kind, when it holds one.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool ReadFloating(object cell, out double value)
    {
        var read = Unsafe.As<ScalarCell>(cell).TryRead(out var payload);
        value = payload.Floating;
        return read;
    }

    /// <summary>Writes a payload of the cell's integral kind into it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void WriteIntegral(object cell, long value)
    {
        var scalar = Unsafe.As<ScalarCell>(cell);
        scalar.Write(new ScalarPayload(scalar.Type, value, 0));
    }

    /// <summary>Writes a payload of the cell's floating-point kind into it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void WriteFloating(object cell, double value)
    {
        var scalar = Unsafe.As<ScalarCell>(cell);
        scalar.Write(new ScalarPayload(scalar.Type, 0, value));
    }

    /// <summary>
    /// A cell of its own for the argument of a parameter passed by reference that is no variable, holding its value (MS-VBAL §5.3.1.11), and marked
    /// as the cell of a value (<see cref="ScalarCell.IsGivenValue"/>).
    /// </summary>
    /// <param name="kind">The value's scalar kind.</param>
    /// <param name="integral">The payload's <see cref="ScalarPayload.Integral"/>.</param>
    /// <param name="floating">The payload's <see cref="ScalarPayload.Floating"/>.</param>
    /// <returns>The cell.</returns>
    public static object NewCell(ScalarKind kind, long integral, double floating)
    {
        var cell = ScalarCell.Of(new ScalarPayload(ScalarKinds.TypeOf(kind), integral, floating));
        cell.IsGivenValue = true;
        return cell;
    }

    /// <summary>
    /// The cell holding the element of an array a call gives by reference to a callee that cannot tell it from a copy (MS-VBAL §5.3.1.11,
    /// <see cref="CompiledBody.CopyIsEnough"/>): the callee's parameter is a second name for the cell, as for a variable of the caller's, and the caller writes
    /// what the cell holds to the element when the callee is done (<see cref="ArrayOperations.WriteBack"/>). A call site keeps one cell for the argument and
    /// writes each element into it: a callee that calls nothing cannot tell it from a new one. A cell that was given an address is left as it is, and another is made.
    /// </summary>
    /// <param name="kept">The cell the call site used before; <see langword="null"/> at its first call.</param>
    /// <param name="kind">The element's scalar kind.</param>
    /// <param name="integral">The payload's <see cref="ScalarPayload.Integral"/>.</param>
    /// <param name="floating">The payload's <see cref="ScalarPayload.Floating"/>.</param>
    /// <returns>The cell.</returns>
    public static object ElementCellFor(object? kept, ScalarKind kind, long integral, double floating)
    {
        if (kept is ScalarCell { Address: null } cell)
        {
            cell.Write(new ScalarPayload(cell.Type, integral, floating));
            return cell;
        }

        return ScalarCell.Of(new ScalarPayload(ScalarKinds.TypeOf(kind), integral, floating));
    }

    /// <summary>
    /// Whether a call may give a callee a copy of an element of an array it gives by reference: not while a debugger is attached or the analysis observes
    /// the program, which show the element while the callee runs; and not when a run that fails accesses at random fails this one.
    /// </summary>
    public bool CopiesElements() => !FailsAccessAtRandom() && !IsDebugged && _executor.Observation is null;

    void ILightActivation.HeldIn(CallStackFrame frame)
    {
        _frame = frame;
        _body.CountFrameMade();
    }

    void ILightActivation.LetGo() => LetGoOfMe();

    object ILightActivation.Code => _body;

    VBTypeMemberSymbol? ILightActivation.Procedure => _procedure;

    // the directives of the frame it would be given (MakeFrame): those of the module the procedure is declared in.
    ModuleDirectives ILightActivation.Directives => _invoker.DirectivesOf(_procedure!);

    // the spare of the place of the stack the next activation goes in that ran the body of procedure for invoker (RuntimeCallStack.TakeSpare); none when the
    // place has none.
    private static CompiledActivation? SpareOf(RuntimeCallStack stack, VBTypeMemberSymbol procedure, InstructionList list, CompiledBody body,
        RuntimeProcedureInvoker invoker)
        => stack.TakeSpare(body) is CompiledActivation spare && ReferenceEquals(spare._procedure, procedure) && ReferenceEquals(spare._list, list)
            && ReferenceEquals(spare._invoker, invoker) ? spare : null;

    // the activation's frame, made now when it has none: the frames of every activation below it on the stack that has none are made with it, first.
    private CallStackFrame Frame
    {
        get
        {
            if (_frame is null)
            {
                _stack!.MaterializeLights();
            }

            return _frame!;
        }
    }

    // the instruction the activation is at, which its frame says, or says once it has one.
    private void SetPc(int pc)
    {
        if (_frame is { } frame)
        {
            frame.Pc = pc;
        }
        else
        {
            (_pc, _call, _library) = (pc, -1, -1);
        }
    }

    // the call numbered callee the activation makes at the instruction at pc, which its frame locates it at while the callee runs (CallStackFrame.EnterCall),
    // as the interpreter's does: a frame is told it now, one the activation is given later is told it then (MakeFrame). The call is not taken back when it
    // returns: the frame says the activation is at another instruction before anything can be called on top of it again (SetPc, Return, a hand-over to
    // the interpreter), and a call is the frame's only at the instruction that made it.
    private void SetCall(int pc, int callee)
    {
        if (_frame is { } frame)
        {
            frame.Pc = pc;
            _ = frame.EnterCall(_body.Callees[callee].CallLocation);
        }
        else
        {
            (_pc, _call, _library) = (pc, callee, -1);
        }
    }

    // the call of the function of the standard library numbered library, made at the instruction at pc, located at as SetCall locates a call.
    private void SetLibraryCall(int pc, int library)
    {
        if (_frame is { } frame)
        {
            frame.Pc = pc;
            _ = frame.EnterCall(_body.Libraries[library].Site);
        }
        else
        {
            (_pc, _call, _library) = (pc, -1, library);
        }
    }

    // the function result variable, as the activation's frame holds it, or as the activation does while it has none.
    private bool TryReadResult(out ScalarPayload payload)
    {
        if (_frame is { } frame)
        {
            return frame.TryReadResult(out payload);
        }

        payload = _result;
        return _hasResult;
    }

    // how many polls go by before the next looks: a program is stopped within a few microseconds all the same.
    private const int PollInterval = 256;

    private int _untilPoll = PollInterval;

    /// <summary>
    /// Whether the program is to stop, or the interpreter is wanted (<see cref="ISessionHalt.WantsInterpreter"/>): the activation is then handed to the
    /// interpreter, which stops it, or runs it under the debugger. Polled where the interpreter polls cancellation - at the back edges of loops - which is
    /// between two instructions; one poll in <c>256</c> looks.
    /// </summary>
    public bool ShouldWalkBack
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => --_untilPoll <= 0 && IsStopping();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool IsStopping()
    {
        _untilPoll = PollInterval;
        _body.NoteLook();

        // a cancellation the program was resumed from is not asked about again: the interpreter would run the activation on without breaking.
        return CompiledExecution.WalksBackAtRandom || _executor.IsCancellationPending || _halt.WantsInterpreter;
    }

    // the arguments of the call compiled code is making, as it gives them: each a payload's long and double, of the kind of its parameter.
    private (long Integral, double Floating)[] _arguments = [];

    // what the last call that did not return did: the error it raised, or that the program was stopped in it; none when the callee was not one compiled code
    // calls, and the interpreter makes the call.
    private RuntimeExecutionOutcome? _failed;

    // _failed of what did not go on: its error, or an internal error when it was stopped, which has no answer the interpreter takes from compiled code.
    private void Fail(RuntimeExecutionOutcome outcome)
        => _failed = outcome.Kind is RuntimeExecutionOutcomeKind.Error ? outcome : RuntimeExecutionOutcome.InternalError;

    private void Fail(RuntimeSemanticsEvaluationResult result)
        => _failed = result.IsInternalError ? RuntimeExecutionOutcome.InternalError : RuntimeExecutionOutcome.Error(result.ErrorInfo!);

    // a variable compiled code could not write into its frame (Spill): the frame has the activation as compiled code does not, and the interpreter goes on with it.
    private bool _unspilled;

    private int _suspensionsBeforeCall;

    /// <summary>Gives the argument at <paramref name="index"/> of the call compiled code is about to make.</summary>
    public void SetArgument(int index, long integral, double floating)
    {
        if (index >= _arguments.Length)
        {
            Array.Resize(ref _arguments, Math.Max(index + 1, _arguments.Length * 2));
        }

        _arguments[index] = (integral, floating);
    }

    // the cells of the arguments of the call compiled code is making that are passed by reference, by index; none for one passed by value.
    private object?[] _references = [];

    /// <summary>
    /// Gives the argument at <paramref name="index"/> of the call compiled code is about to make, of a parameter passed by reference: the cell of the variable
    /// given. A value given to such a parameter is given with <see cref="SetArgument"/>.
    /// </summary>
    public void SetReference(int index, object cell)
    {
        if (index >= _references.Length)
        {
            Array.Resize(ref _references, Math.Max(index + 1, _references.Length * 2));
        }

        _references[index] = cell;
    }

    /// <summary>
    /// Gives the argument at <paramref name="index"/> of the call compiled code is about to make, of a <c>String</c> parameter given Strings: the text they
    /// are (<see langword="null"/> for <c>vbNullString</c>), a <c>String</c> as the interpreter passes one by value. A <c>String</c> variable given by
    /// reference is given with <see cref="SetVariableReference"/>.
    /// </summary>
    /// <param name="index">The argument's position in the callee's parameter list.</param>
    /// <param name="text">The text given; <see langword="null"/> for <c>vbNullString</c>.</param>
    public void SetText(int index, string? text) => SetReference(index, new VBRuntimeValue<string>(text!));

    /// <summary>
    /// Gives the argument at <paramref name="index"/> of the call compiled code is about to make, of an optional <c>Variant</c> parameter the call leaves
    /// out: what the interpreter gives it (<c>RuntimeExpressionEvaluator.OmittedArgument</c>, MS-VBAL §5.3.1.11), the default the parameter declares or
    /// <c>Missing</c>. The parameter is the one of the member the call invokes, which <see cref="CanCallMember"/> found for a call of a member of an object.
    /// </summary>
    /// <param name="index">The argument's position in the callee's parameter list, after its <c>Me</c>.</param>
    /// <param name="callee">The number of the call among the body's callees.</param>
    /// <returns>
    /// Whether the argument was given; <see langword="false"/> when making the default raises an error, which the interpreter raises as it makes the call.
    /// </returns>
    public bool SetOmitted(int index, int callee)
    {
        var called = _body.Callees[callee];
        var parameters = MemberParameters.Of(called.Site is not null || called.CallsOwnMember ? _member! : called.Procedure);
        var first = parameters is [{ IsImplicitMe: true }, ..] ? 1 : 0;
        if (_executor.Expressions.OmittedArgument(_session, parameters[first + index]) is not { IsSuccess: true, Result: { } omitted })
        {
            return false;
        }

        SetReference(index, omitted.RuntimeValue);
        return true;
    }

    /// <summary>
    /// Gives the argument at <paramref name="index"/> of the call compiled code is about to make, of a <c>String</c> or an object parameter passed by
    /// reference given a variable of the activation of its type: the variable's address, as the interpreter passes it (MS-VBAL §5.3.1.11). The parameter is
    /// a second name for the variable: <c>VarPtr</c> of the parameter is <c>VarPtr</c> of the variable, and what the callee assigns or Sets it to is what
    /// the variable holds after the call, in the cell compiled code reads it from.
    /// </summary>
    /// <param name="index">The argument's position in the callee's parameter list.</param>
    /// <param name="slot">The slot of the variable given.</param>
    /// <returns><see langword="false"/> when the variable cannot be given an address: the interpreter then makes the call.</returns>
    public bool SetVariableReference(int index, int slot)
    {
        // a run that fails accesses at random fails this one too, so the recovery is taken. The interpreter makes the call: the arguments given for it
        // so far are let go of, as a call made lets go of them (ForgetReferences).
        if (FailsAccessAtRandom() || !Frame.TryGetAddress(_body.SlotSymbols[slot], out var address))
        {
            Array.Clear(_references);
            return false;
        }

        SetReference(index, new VBRuntimeReference(address));
        return true;
    }

    /// <summary>
    /// Whether compiled code writes its variables into its frame before a call: under a debugger, which shows the frame of a caller while the program waits
    /// in its callee.
    /// </summary>
    public bool SpillsBeforeCalls => IsDebugged;

    // whether a debugger, or whatever else the program waits for, was given the session's program.
    private bool IsDebugged => (_sessionHalt is { } halt ? halt.Gate : _halt.Gate) is not null;

    /// <summary>
    /// The session the activation runs in, which compiled code gives the typed form of a function of the standard library that reads it (its locale, its
    /// comparison rules).
    /// </summary>
    public IRuntimeSession Session => _session;

    /// <summary>
    /// Calls the procedure numbered <paramref name="callee"/> of the body with the arguments given (<see cref="SetArgument"/>, <see cref="SetReference"/>), as
    /// the interpreter calls a procedure every parameter of which is a scalar passed by value - or, when any is passed by reference, with the cell of each
    /// variable given to one, which the parameter is a second name for (<see cref="CellReference"/>; the address of a <c>String</c> variable,
    /// <see cref="SetVariableReference"/>), and the value of anything else, of which the callee
    /// makes a cell of its own: the instruction at <paramref name="pc"/> is the one that makes
    /// the call, which the frame says while the callee runs.
    /// </summary>
    /// <param name="pc">The offset of the instruction that makes the call.</param>
    /// <param name="callee">The number of the call among the body's callees.</param>
    /// <param name="locks">How many arrays were locked for the call (<see cref="LockArray"/>), let go of once the invoker returns, before what the callee
    /// returned is assigned.</param>
    /// <param name="integral">What the callee returned, when it is of an integral kind.</param>
    /// <param name="floating">What the callee returned, when it is of a floating-point kind.</param>
    /// <returns>Whether the call returned: what it returned is then a payload of its kind. When not, the interpreter is given the call (<see cref="AfterFailedCall"/>).</returns>
    public bool Call(int pc, int callee, int locks, out long integral, out double floating)
    {
        Invoke(pc, callee, locks);
        return Invoked(callee, out integral, out floating);
    }

    // what the invoker returned, from Invoke until Invoked takes it: none when there is no invoker for the callee.
    private RuntimeSemanticsEvaluationResult? _invoked;

    /// <summary>
    /// The first half of <see cref="Call"/>: makes the call and lets go of the locks, and keeps what the callee returned, unassigned, for
    /// <see cref="Invoked"/>. A call given a copy of an element of an array writes it back between the two, since assigning what was returned may end an
    /// object whose <c>Class_Terminate</c> reads or writes the array.
    /// </summary>
    /// <param name="pc">The offset of the instruction that makes the call.</param>
    /// <param name="callee">The number of the call among the body's callees.</param>
    /// <param name="locks">How many arrays were locked for the call, as for <see cref="Call"/>.</param>
    public void Invoke(int pc, int callee, int locks)
    {
        SetCall(pc, callee);
        _failed = null;
        _body.CountIndirectCall();
        var called = _body.Callees[callee];
        if (_executor.Expressions.ScalarInvokerOf(called.Procedure) is not { } invoker)
        {
            ForgetReferences(called);
            _stack?.Unlock(locks);
            return;
        }

        _suspensionsBeforeCall = Suspensions;
        _invoked = called.TakesReferences ? invoker.Invoke(called.Procedure, _session.Symbols.Resolver, ArgumentsOf(called, 0)) : invoker.InvokeScalars(called.Procedure, PayloadsOf(called));
        // before what it returned is assigned, which may end an object whose Class_Terminate re-dimensions the array (MS-VBA, observed in Excel).
        _stack?.Unlock(locks);
    }

    /// <summary>
    /// The second half of <see cref="Call"/>: ends the call <see cref="Invoke"/> made with what the callee returned, which the activation keeps no longer.
    /// </summary>
    /// <param name="callee">The number of the call among the body's callees.</param>
    /// <param name="integral">What the callee returned, when it is of an integral kind.</param>
    /// <param name="floating">What the callee returned, when it is of a floating-point kind.</param>
    /// <returns>Whether the call returned, as <see cref="Call"/> says.</returns>
    public bool Invoked(int callee, out long integral, out double floating)
    {
        (integral, floating) = (0, 0);
        if (_invoked is not { } result)
        {
            return false;
        }

        _invoked = null;
        return Returned(_body.Callees[callee], result, out integral, out floating);
    }

    // the member a call of a member of an object invokes, and the object it invokes it on: found before the call (CanCallMember), and
    // let go of as it is made (CallMember).
    private VBTypeMemberSymbol? _member;
    private IRuntimeValue? _receiver;
    private IObjectInstance? _memberInstance;

    /// <summary>
    /// Whether compiled code makes the call numbered <paramref name="callee"/> of the body, of a member of the object the variable whose cell is
    /// <paramref name="cell"/> refers to: the member the object's class invokes for it is found as the interpreter finds it
    /// (<c>EvaluateBoundMember</c>), and is one compiled code calls as the member it was bound to is called: its parameters after <c>Me</c> of the same
    /// kinds, passed the same way, and what it returns of the same kind. A member of the class whose code runs, named bare, is called on <c>Me</c> as
    /// itself (<see cref="CompiledCallee.CallsOwnMember"/>), as the interpreter calls it. Not when the variable holds no reference compiled code reads, holds
    /// <c>Nothing</c> (error 91, which the interpreter raises), or refers to an object the session has no instance of, or whose class invokes another kind of
    /// member: the interpreter makes the call.
    /// </summary>
    /// <param name="callee">The number of the call among the body's callees.</param>
    /// <param name="cell">The cell of the object variable the member is called on.</param>
    public bool CanCallMember(int callee, object? cell)
    {
        (_member, _receiver, _memberInstance) = (null, null, null);
        var called = _body.Callees[callee];
        if (_executor.Observation is not null || !ObjectOperations.TryRead(cell, out var instance) || instance.Equals(default(VBRuntimeObjectId))
            || !TryGetInstance(instance, out var target)
            || MemberOf(called, target) is not { } member || !Takes(called, member) || !IsGiven(called, member))
        {
            return false;
        }

        (_member, _receiver, _memberInstance) = (member, Unsafe.As<ValueBindingHandle>(cell!).Value, target);
        return true;
    }

    // whether the member is given what the call gives it: a cell is read by the invoker of the workspace alone (CellReference). A member of a library or of
    // a server is the interpreter's to call, which gives it an address (MS-VBAL §5.3.1.11).
    private bool IsGiven(CompiledCallee called, VBTypeMemberSymbol member)
        => !called.GivesCellsOnlyVbaReads || _executor.Expressions.ScalarInvokerOf(member) is not null;

    // the instance of the object a member is called on: the one the activation is on when it is called on Me, which the activation holds, as it holds Me.
    private bool TryGetInstance(VBRuntimeObjectId instance, [NotNullWhen(true)] out IObjectInstance? target)
    {
        if (_instance is { } me && me.ObjectId.Equals(instance))
        {
            target = me;
            return true;
        }

        return _session.Symbols.TryGetInstance(instance, out target);
    }

    // the member an object of actual invokes for a call: as the interpreter finds it for an expression (RuntimeExpressionEvaluator.MemberOf), or, for a
    // Property Let or Set, as an assignment finds it (ResolveAssignableMember): the accessor itself, of an object of the class the call was bound to, and the
    // one implementing it, of a class that implements that class as an interface. A member of the class whose code runs, named bare, has no site: it is
    // called on Me, which is of that class, and whose class is not looked up. What an object of a class invokes is the same at every call, so the call keeps
    // the last class's (Invoked), and looks the member up (InvokedOf) only for an object of another class than the last.
    private VBTypeMemberSymbol? MemberOf(CompiledCallee called, IObjectInstance target)
    {
        if (called.DefaultOf is null && called.Site is null)
        {
            return called.Procedure;
        }

        var actual = target.ClassModule;

        // an object a server holds, called late-bound, is called by the member's name with its arguments as they are written, whatever its class declares of
        // the member: that is the interpreter's call to make (RuntimeExpressionEvaluator.TryResolveInvocableMember).
        if (called.Site is { IsLateBound: true } && Execution.External.Automation.LateBinding.IsHeldByAServer(_session, actual, target.ObjectId))
        {
            return null;
        }

        if (called.Invoked is { } invoked && ReferenceEquals(invoked.Class, actual))
        {
            return invoked.Member;
        }

        if (InvokedOf(called, actual) is not { } member)
        {
            return null;
        }

        called.Invoked = new InvokedMember(actual, member);
        return member;
    }

    // the default member of an object of the class it is declared as, and the member implementing it of an object of a class that implements that class as an
    // interface (MS-VBAL §5.3.1.9), as the interpreter finds it (RuntimeExpressionEvaluator.TryResolveDefaultMember); one of any other class is the
    // interpreter's to resolve. A Property Let or Set is found the same way from the class its site is declared as, and any other member as the interpreter
    // finds it for an expression.
    private VBTypeMemberSymbol? InvokedOf(CompiledCallee called, VBClassModuleSymbol actual)
    {
        _body.CountMemberLookedUp();
        // a member called late-bound is the one of its name the object's class has, as the procedure's project reaches it (MS-VBAL §5.6.12, §5.3.1.1).
        if (called.Site is { IsLateBound: true } site)
        {
            return RuntimeExpressionEvaluator.InvocableMemberOf(_session, _context, actual, site.Access.Member.IdentifierName, site.Access.Owner);
        }

        var declared = called.DefaultOf ?? (called.Procedure is VBPropertyLetMemberSymbol or VBPropertySetMemberSymbol ? called.Site!.DeclaredClass : null);
        if (declared is null)
        {
            return _executor.Expressions.MemberOf(called.Site!, actual);
        }

        return ReferenceEquals(actual, declared) || RuntimeExpressionEvaluator.IsReachedThroughLibraryClass(actual, declared) ? called.Procedure
            : actual.ImplementedInterfaces.Any(implemented => implemented.Uri.AbsoluteUri == declared.Uri.AbsoluteUri) ? actual.FindImplementation(declared, called.Procedure)
            : null;
    }

    // whether a member is called as the member a call was bound to: itself, or one whose parameters after Me, and what it returns, are of the same kinds. The
    // last one found to be is remembered, as an object of one class nearly always is what a call is made on.
    private static bool Takes(CompiledCallee called, VBTypeMemberSymbol member)
    {
        if (ReferenceEquals(member, called.Procedure) || ReferenceEquals(member, called.Implementation))
        {
            return true;
        }

        var parameters = MemberParameters.Of(member);
        if (member is not (VBProcedureMemberSymbol or VBFunctionMemberSymbol or VBPropertyGetMemberSymbol) || parameters is not [{ IsImplicitMe: true }, ..]
            || parameters.Length - 1 != called.Parameters.Count || !ProcedureAnalysis.Serves(member, called.Use, called.Result))
        {
            return false;
        }

        for (var i = 0; i < called.Parameters.Count; i++)
        {
            var parameter = parameters[i + 1];
            var omitted = i < called.Omitted.Count && called.Omitted[i];
            var passed = i < called.ObjectParameters.Count ? called.ObjectParameters[i] : null;
            var variant = i < called.VariantReferences.Count && called.VariantReferences[i];
            var text = i < called.TextSlots.Count && called.TextSlots[i] >= 0;
            // an object parameter is one of the member's too, of the very type, which what it is given is Set-coerced to (SetObject). A Variant the call
            // leaves out is one of the member's too, given what the member's parameter is given (SetOmitted), and so is one given a variable's address, passed
            // by reference as the call's is (SetVariantReference). A String of variable length is one of the member's too, given the text or the variable's
            // address (SetText, SetVariableReference). A scalar the call leaves out is given the default the member it was bound to declares, which is this
            // member's: an implemented member declares the defaults of the interface member (MS-VBAL §5.3.1.9), and one that does not is refused before
            // the program runs.
            if (parameter is ParamArrayParameterSymbol || ScalarKinds.Of(parameter.ResolvedType) != called.Parameters[i]
                || RuntimeProcedureInvoker.IsByRef(parameter.ParameterKind) != called.ByReference[i]
                || called.Parameters[i] is null && (passed is not null ? !passed.Equals(parameter.ResolvedType)
                    : text ? !ProcedureAnalysis.IsText(parameter.ResolvedType)
                    : !(omitted || variant) || parameter.ResolvedType is not SDK.Model.Types.VBVariantType))
            {
                return false;
            }

            // a String or an object a call made directly gives the member's activation is given in the slot the call has for it (TakeText, TakeObject):
            // a parameter's slot is its position among the parameters (FrameLayout), Me's included, which is the same in both members.
            var slot = text ? called.TextSlots[i] : i < called.ObjectSlots.Count ? called.ObjectSlots[i] : -1;
            Debug.Assert(slot < 0 || LanguageCore.Binding.FrameLayout.For(member).ParameterSlots[i + 1] == slot,
                "the member holds the parameter in the slot the call gives it in");
        }

        called.Implementation = member;
        return true;
    }

    /// <summary>
    /// Calls the member <see cref="CanCallMember"/> found, on the object it found, with the arguments given (<see cref="SetArgument"/>,
    /// <see cref="SetReference"/>), as the interpreter calls a member of an object: through its binding, the object given as <c>Me</c>. The instruction at
    /// <paramref name="pc"/> is the one that makes the call, which the frame says while the member runs.
    /// </summary>
    /// <param name="pc">The offset of the instruction that makes the call.</param>
    /// <param name="callee">The number of the call among the body's callees.</param>
    /// <param name="integral">What the member returned, when it is of an integral kind.</param>
    /// <param name="floating">What the member returned, when it is of a floating-point kind.</param>
    /// <returns>Whether the call returned, as <see cref="Call"/> says.</returns>
    public bool CallMember(int pc, int callee, out long integral, out double floating)
    {
        SetCall(pc, callee);
        _failed = null;
        _body.CountIndirectCall();
        var called = _body.Callees[callee];
        var (member, receiver) = (_member!, _receiver!);
        (_member, _receiver, _memberInstance) = (null, null, null);

        _suspensionsBeforeCall = Suspensions;
        var arguments = ArgumentsOf(called, 1);
        arguments[0] = receiver;
        var expressions = _executor.Expressions;
        var result = expressions.Bindings is { } bindings
            ? bindings.ForMember(member).Call(_session.Symbols.Resolver, arguments)
            : expressions.ProcedureInvoker is { } invoker ? invoker.Invoke(member, _session.Symbols.Resolver, arguments) : RuntimeSemanticsEvaluationResult.InternalError();
        return Returned(called, result, out integral, out floating);
    }

    // what a call returned: a payload of the callee's kind, or why it did not return.
    private bool Returned(CompiledCallee called, RuntimeSemanticsEvaluationResult result, out long integral, out double floating)
    {
        (integral, floating) = (0, 0);
        if (!result.IsSuccess)
        {
            Fail(result);
            EndStatementAfter(called, _failed!.Value);
            return false;
        }

        // an object, a String or a Variant, which the statement's temporaries hold (RuntimeProcedureInvoker.ReleaseLocals): compiled code takes it
        // (TakeReturnedObject, TakeReturnedValue).
        if (called.Use is CallUse.Object or CallUse.Value)
        {
            _returnedObject = result.Result;
            _failed = result.Result is null ? RuntimeExecutionOutcome.InternalError : null;
            return result.Result is not null;
        }

        // a String, which compiled code takes whole (TakeReturnedText).
        if (called.Use is CallUse.Text)
        {
            _returnedText = result.Result;
            _failed = result.Result is null ? RuntimeExecutionOutcome.InternalError : null;
            return result.Result is not null;
        }

        if (called.Result is null)
        {
            return AssignReturned(called, result.Result);
        }

        // a function of a scalar type returns a known value of it.
        if (result.Result is not { } value || !ScalarPayload.TryOf(value.TypeInfo, value.RuntimeValue, out var payload))
        {
            _failed = RuntimeExecutionOutcome.InternalError;
            return false;
        }

        (integral, floating) = (payload.Integral, payload.Floating);
        return true;
    }

    private ScalarPayload[] PayloadsOf(CompiledCallee called)
    {
        var arguments = new ScalarPayload[called.Parameters.Count];
        for (var i = 0; i < arguments.Length; i++)
        {
            arguments[i] = new ScalarPayload(ScalarKinds.TypeOf(called.Parameters[i]!.Value), _arguments[i].Integral, _arguments[i].Floating);
        }

        return arguments;
    }

    // the arguments as the interpreter passes them (RuntimeExpressionEvaluator.BindArguments): the cell of a variable, or a value of the parameter's type -
    // of which the callee makes a cell of its own when the parameter is passed by reference. They come after the first ones, which are the caller's to give:
    // the object a member is called on. A String is given the text (SetText), or the address of the String variable given (SetVariableReference). A Variant
    // passed by reference given a variable of a scalar type is given its cell and the type the variable is declared as: the parameter reads the variable
    // as a Variant of that type, and what it is assigned is let-coerced to that type (MS-VBAL §5.3.1.11).
    private IRuntimeValue[] ArgumentsOf(CompiledCallee called, int first)
    {
        var arguments = new IRuntimeValue[first + called.Parameters.Count];
        for (var i = 0; i < called.Parameters.Count; i++)
        {
            if (called.Parameters[i] is not { } kind)
            {
                arguments[first + i] = _references[i] is ScalarCell scalar ? new CellReference(scalar, scalar.Type) : (IRuntimeValue)_references[i]!;
                continue;
            }

            // a variable given by reference to a member of a library or of a server is given by its address (SetScalarReference).
            arguments[first + i] = (i < _references.Length ? _references[i] : null) switch
            {
                null => new ScalarPayload(ScalarKinds.TypeOf(kind), _arguments[i].Integral, _arguments[i].Floating).Box(),
                IRuntimeValue address => address,
                var cell => new CellReference(Unsafe.As<ScalarCell>(cell)),
            };
        }

        ForgetReferences(called);
        return arguments;
    }

    // the cells given for a call are let go of once it is made, or once the interpreter is to make it: the next call is given its own.
    private void ForgetReferences(CompiledCallee called)
    {
        if (called.TakesReferences)
        {
            Array.Clear(_references, 0, Math.Min(called.Parameters.Count, _references.Length));
        }
    }

    /// <summary>
    /// The activation of the procedure numbered <paramref name="callee"/> of the body, a compiled one, which compiled code is about to call through its typed
    /// entry (<see cref="DirectCall"/>), with the arguments as it holds them: the instruction at <paramref name="pc"/> is the one that makes the call, which the
    /// frame says while the callee runs. The call is the invoker's (<see cref="Call"/>) when the callee is not called this way, or not now: the session runs
    /// no compiled code any more (its engine was changed); the session's symbols were defined again since this activation began, or the callee's body was
    /// loaded again, either of which the body it was compiled against may no longer be; the interpreter is wanted (<see cref="ISessionHalt.WantsInterpreter"/>);
    /// the session is being analyzed; a break was asked for and is not answered, which the invoker's call has the interpreter answer before the callee's
    /// first instruction; or the call stack has no room for another frame.
    /// </summary>
    /// <returns>The callee's activation, which its entry is called with; <see langword="null"/> when the call is to be made through the invoker.</returns>
    public CompiledActivation? EnterDirectly(int pc, int callee)
    {
        if (_body.Directs[callee] is not { } direct || !MayEnterDirectly() || !IsCurrent(direct) || (direct.Body ?? LateBodyOf(direct)) is not { } body)
        {
            return null;
        }

        _foundEntry = direct.Pointer;
        SetCall(pc, callee);
        _failed = null;

        // under a debugger, which may look at the stack while the program waits in it, the callee's frame is made as it is called; any other is on the stack
        // without one until something is to see it, in the activation of the same procedure that last left its place of the stack, begun again: a loop of
        // calls is made in one, calls of a few procedures in turn in one each, a recursion in as many as it goes deep.
        CompiledActivation activation;
        if (IsDebugged || _stack is null)
        {
            if (_invoker.PushCompiledActivation(direct.Procedure, direct.List) is not { } frame)
            {
                return null;
            }

            activation = new CompiledActivation(_session, frame, direct.List, _executor, direct.Context, body, _invoker);
        }
        else
        {
            // the context the callee is evaluated in is its procedure's (DirectCall.Context).
            if (SpareOf(_stack, direct.Procedure, direct.List, body, _invoker) is { } spare)
            {
                spare._frame = null;
                spare.Begin(_scopes);
                activation = spare;
            }
            else
            {
                activation = new CompiledActivation(_session, direct.List, _executor, direct.Context, body, _invoker, direct.Procedure);
                body.CountActivationMade();
            }

            if (!_stack.TryPushLight(activation))
            {
                return null;
            }
        }

        activation.EnteredBy(this);
        _body.CountDirectCall();
        _suspensionsBeforeCall = Suspensions;
        return activation;
    }

    // the body of a procedure that was not compiled when its caller was (DirectCall.IsLate), once its first calls were made: compiled now, if it isn't. None
    // for one of them, nor for a procedure whose calls stay the invoker's.
    private CompiledBody? LateBodyOf(DirectCall direct)
    {
        if (direct.IsRefused || _invoker.CompilationOf(direct.Procedure, direct.List) is not { } result)
        {
            return null;
        }

        if (result.Body is not { Entry: { } method, NeedsFrame: false } body)
        {
            direct.IsRefused = true;
            return null;
        }

        (direct.Pointer, direct.Bare) = (method.MethodHandle.GetFunctionPointer(), body.Bare);
        direct.Body = body;
        return body;
    }

    // the member of a class the activation is of, entered directly on an object (EnterMemberDirectly): its end lets go of Me and of what its locals hold.
    private VBTypeMemberSymbol? _entered;

    // the typed entry EnterMemberDirectly or EnterDirectly found last as the call was made, which compiled code calls next.
    private nint _foundEntry;

    /// <summary>
    /// The activation of the member <see cref="CanCallMember"/> found, which compiled code is about to call through its typed entry (<see cref="FoundEntry"/>)
    /// with the arguments as it holds them, on the object it found, the object its <c>Me</c>: on the stack without a frame, as
    /// <see cref="EnterDirectly"/> makes one, when the frame would hold nothing compiled code does not but <c>Me</c> (<see cref="CompiledBody.EntersWithoutFrame"/>)
    /// and no debugger is to see it (<c>Me</c> is in its own cell, and its frame, once something is to see it, is the one the invoker would have made); with
    /// its frame otherwise (<c>RuntimeProcedureInvoker.PushMemberActivation</c>). The instruction at <paramref name="pc"/> is the one that makes the call,
    /// which the frame says while the member runs. The call is made through its binding (<see cref="CallMember"/>) when it is not made this way, or not now, for the reasons
    /// <see cref="EnterDirectly"/> gives; or when the member is not compiled, or is not the workspace's to run.
    /// </summary>
    /// <param name="pc">The offset of the instruction that makes the call.</param>
    /// <param name="callee">The number of the call among the body's callees.</param>
    /// <returns>The member's activation, which its entry is called with; <see langword="null"/> when the call is to be made through its binding.</returns>
    public CompiledActivation? EnterMemberDirectly(int pc, int callee)
    {
        if (_member is not { } member || _receiver is not VBRuntimeValue<VBRuntimeObjectId> || !MayEnterDirectly()
            || EntryOf(_body.Callees[callee], member) is not { } entry)
        {
            return null;
        }

        SetCall(pc, callee);
        _failed = null;
        CompiledActivation activation;
        if (entry.Body.EntersWithoutFrame && !IsDebugged && _stack is not null && UnboxedEvaluation.IsEnabled)
        {
            // a member whose frame would hold nothing compiled code does not but Me is on the stack without one, as a procedure called directly is: in the
            // activation of the same member that last left its place of the stack, begun again. Me is in a cell of the activation's own: two activations of
            // the member on the stack - a recursion, a call on another object - each have theirs.
            if (SpareOf(_stack, member, entry.List, entry.Body, _invoker) is { } spare)
            {
                spare._frame = null;
                spare.Begin(_scopes);
                activation = spare;
            }
            else
            {
                activation = new CompiledActivation(_session, entry.List, _executor, entry.Context, entry.Body, _invoker, member);
                entry.Body.CountActivationMade();
            }

            if (!_stack.TryPushLight(activation))
            {
                return null;
            }

            // the reference as the variable or the With block holds it, which the cell holds as it is: no copy of it is made. A spare holds it in the cell
            // its last activation let go of, when nothing else can hold that cell (EndMember).
            var me = activation._spareMe ?? new ValueBindingHandle(_receiver);
            if (activation._spareMe is not null)
            {
                me.Store(_receiver, isKnown: true);
                activation._spareMe = null;
            }

            // the activation runs on the object without its cell being counted (_meLent). The object knows the outermost activation that does, which is there
            // for as long as those made inside it: its cell counted is enough to keep the object for them all.
            (activation._entered, activation._instance, activation._me) = (member, _memberInstance, me);
            activation._meLent = true;
            ((ObjectInstance)_memberInstance!).Lent ??= activation;
        }
        else if (_invoker.PushMemberActivation(member, entry.List, (VBRuntimeValue<VBRuntimeObjectId>)_receiver) is { } frame)
        {
            activation = new CompiledActivation(_session, frame, entry.List, _executor, entry.Context, entry.Body, _invoker) { _entered = member };
        }
        else
        {
            return null;
        }

        activation.EnteredBy(this);
        (_member, _receiver, _memberInstance, _foundEntry) = (null, null, null, entry.Entry);
        _body.CountDirectCall();
        _suspensionsBeforeCall = Suspensions;
        return activation;
    }

    // the object an activation of a member of a class entered without a frame is on (EnterMemberDirectly), and the cell Me is in: the frame it is given
    // later holds Me in that cell (MakeFrame), and the activation lets go of it as the frame would have, when it returns (ReturnedDirectly).
    private IObjectInstance? _instance;
    private ValueBindingHandle? _me;

    // whether the activation runs on the object without its cell being counted among what holds it. What called the member holds the object, nearly
    // always for as long as the member runs: the cell is counted only once that stops being so (RuntimeSession.ReleaseReference), or the activation gets a
    // frame (MakeFrame), which counts what it holds. A program sees no difference.
    private bool _meLent;

    /// <summary>
    /// Has the cell of <c>Me</c> counted among what holds the object the member runs on, if it isn't yet: the last of the others let go of the object while
    /// the member runs, which keeps it until it returns, or the activation is given its frame.
    /// </summary>
    internal void HoldMe()
    {
        if (TakeBackMe())
        {
            ObjectReferences.HoldIn(_session, _me!, _instance!.ObjectId);
        }
    }

    // Me let go of by the activation that returns: nothing, unless its cell was counted.
    private void LetGoOfMyself(ValueBindingHandle me)
    {
        if (!TakeBackMe())
        {
            _ = _session.ReleaseReference(_instance!.ObjectId, me);
        }
    }

    // ends the activation's running on the object uncounted: whether it was.
    private bool TakeBackMe()
    {
        if (!_meLent)
        {
            return false;
        }

        _meLent = false;
        var lender = (ObjectInstance)_instance!;
        if (ReferenceEquals(lender.Lent, this))
        {
            lender.Lent = null;
        }

        return true;
    }

    // the cell this activation held Me in the last time it ran a member, let go of when that member returned without a frame: no frame, and so nothing
    // but the activation, ever held it, and no object is counted in it. The next member this activation runs holds Me in it (EnterMemberDirectly).
    private ValueBindingHandle? _spareMe;

    /// <summary>
    /// The typed entry of the member <see cref="EnterMemberDirectly"/> entered, or of the procedure <see cref="EnterDirectly"/> did that was not compiled
    /// when its caller was, which compiled code calls with its activation and its arguments.
    /// </summary>
    public nint FoundEntry => _foundEntry;

    // the compiled member a call enters directly: the one it entered last, while its body is the one the invoker runs; else the member compiled now, when it
    // is the workspace's to run - its binding is this invoker's.
    private MemberEntry? EntryOf(CompiledCallee called, VBTypeMemberSymbol member)
    {
        if (called.Entered is { } entered && ReferenceEquals(entered.Member, member) && IsCurrent(entered))
        {
            return entered;
        }

        var expressions = _executor.Expressions;
        var invoker = expressions.Bindings is { } bindings
            ? bindings.ForMember(member) is CallableBindingHandle { Receiver: null } handle ? handle.Invoker : null
            : expressions.ProcedureInvoker;
        if (!ReferenceEquals(invoker, _invoker) || _invoker.BodyOf(member) is not { } list
            || _invoker.CompilationOf(member, list) is not { Body: { Entry: { } method } body })
        {
            return null;
        }

        entered = new MemberEntry(member, list, body, method.MethodHandle.GetFunctionPointer(), new RuntimeEvaluationContext(member.Uri)) { Image = _invoker.Image };
        called.Entered = entered;
        return entered;
    }

    /// <summary>
    /// Ends the activation <paramref name="callee"/> of the call numbered <paramref name="call"/> of the body, which compiled code made through the callee's
    /// typed entry (<see cref="EnterDirectly"/>, <see cref="EnterMemberDirectly"/>), once the entry returned: the activation off the stack, as the
    /// invoker takes it off.
    /// </summary>
    /// <param name="call">The number of the call among the body's callees.</param>
    /// <param name="callee">The activation the call entered.</param>
    /// <param name="answer">
    /// What the typed entry returned: a scalar function's result, a floating-point one by its bits; and <c>0</c> of any other procedure. Where the
    /// callee has its result in its frame, it is what the frame has.
    /// </param>
    /// <returns>
    /// Whether the call returned: what it returned is then <paramref name="answer"/>, when a value of a scalar type is read. When not, the interpreter is given the call
    /// (<see cref="AfterFailedCall"/>), with the error the callee raised, or with the program stopped in it.
    /// </returns>
    public bool ReturnedDirectly(int call, CompiledActivation callee, ref long answer)
    {
        // a scalar a callee that has no frame returned is what its entry returned, and nothing else holds it. One that has a frame has it there, where the
        // interpreter or a debugger may have changed it.
        var called = _body.Callees[call];
        if (called.Use is CallUse.Read)
        {
            var isAnswer = callee._frame is null;
            if (!EndedDirectly(call, callee))
            {
                return false;
            }

            if (isAnswer)
            {
                return true;
            }

            // its compiled code assigned it when it returned, and so did the interpreter it was handed to.
            if (!callee.TryReadResult(out var payload))
            {
                _failed = RuntimeExecutionOutcome.InternalError;
                return false;
            }

            answer = ScalarKinds.IsIntegral(called.Result!.Value) ? payload.Integral : BitConverter.DoubleToInt64Bits(payload.Floating);
            return true;
        }

        callee.KeepResult(answer);
        if (!EndedDirectly(call, callee))
        {
            return false;
        }

        // what the call returns is read only where the call reads it, as Call reads it: a Function called as a statement returns what is let go of, and one
        // whose statement assigns what it returns is assigned it. One that returns a String inside a text returns the frame's function result, which compiled
        // code takes whole (TakeReturnedText).

        // an object, which the statement's temporaries hold since the callee returned (LetGoOfResult, RuntimeProcedureInvoker.ReleaseLocals): compiled
        // code takes it (TakeReturnedObject), as it takes what a call through the invoker returns: the reference alone, of a callee that has no frame.
        if (called.Use is CallUse.Object)
        {
            if (callee is { _frame: null, _body.ResultIsObject: true })
            {
                _returnedReference = callee.OwnReference();
                return true;
            }

            _returnedObject = ReturnedBy(callee);
            _failed = _returnedObject is null ? RuntimeExecutionOutcome.InternalError : null;
            return _returnedObject is not null;
        }

        // a Variant, which compiled code takes the payload of (TakeReturnedPayload) or gives to the standard library (TakeReturnedValue): a value of a scalar
        // type the callee holds with no frame is kept as its payload, which nothing holds; anything else, as an object is.
        if (called.Use is CallUse.Value)
        {
            if (callee.HeldPayload() is { } held)
            {
                (_returnedPayload, _returnsPayload) = (held, true);
                return true;
            }

            _returnedObject = ReturnedBy(callee);
            _failed = _returnedObject is null ? RuntimeExecutionOutcome.InternalError : null;
            return _returnedObject is not null;
        }

        // a String, which compiled code takes the text of (TakeReturnedText): one the callee holds with no frame is kept as its text, with no value made of it.
        if (called.Use is CallUse.Text)
        {
            if (callee is { _frame: null, _hasResult: true, _body.ResultIsText: true })
            {
                (_returnedOwnText, _returnsOwnText) = (callee._resultText, true);
                return true;
            }

            _returnedText = ReturnedBy(callee);
            if (_returnedText is null)
            {
                _failed = RuntimeExecutionOutcome.InternalError;
                return false;
            }

            return true;
        }

        return AssignReturned(called, called.Use is CallUse.Assigned ? ReturnedBy(callee) : null);
    }

    // the function result variable as the typed entry returned it, a scalar function's, for what reads it in an activation that has no frame. One that has a
    // frame was given it there as it returned (Return), and it is read there.
    private void KeepResult(long answer)
    {
        if (_body.ResultKind is { } kind)
        {
            (_result, _hasResult) = (PayloadOf(kind, answer), true);
        }
    }

    private static ScalarPayload PayloadOf(ScalarKind kind, long answer)
        => ScalarKinds.IsIntegral(kind)
            ? new ScalarPayload(ScalarKinds.TypeOf(kind), answer, 0)
            : new ScalarPayload(ScalarKinds.TypeOf(kind), 0, BitConverter.Int64BitsToDouble(answer));

    // how the activation ended when its compiled code did not return by itself: the interpreter was given the rest of it, or the error of a call it made.
    // None while its code returned, and none when it is begun again: one the interpreter was given is not (_handedOver).
    private RuntimeExecutionOutcome? _endedWith;

    private long EndsWith(RuntimeExecutionOutcome outcome)
    {
        _endedWith = outcome;
        return 0;
    }

    /// <summary>
    /// How an activation the invoker entered ended, once its typed entry returned <paramref name="answer"/>: with the function result where the invoker
    /// reads it.
    /// </summary>
    /// <param name="answer">What the typed entry returned (<see cref="ReturnedDirectly"/>).</param>
    public RuntimeExecutionOutcome Ended(long answer)
    {
        KeepResult(answer);
        return _endedWith ?? RuntimeExecutionOutcome.ExitProcedure;
    }

    /// <summary>
    /// Ends the activation <paramref name="callee"/> of the call numbered <paramref name="call"/>, whose statement assigns what it returns to a Variant of
    /// the activation (<see cref="CallStep.VariantTarget"/>), as <see cref="ReturnedDirectly"/> ends it: a value of a scalar type the callee holds with no
    /// frame is let-assigned to it as a payload, of its own subtype (MS-VBAL §5.5.1.2.12), as a Variant's Let writes one; anything else, as the interpreter
    /// assigns it (<c>StatementRuntimeSemanticsProvider.AssignValue</c>).
    /// </summary>
    /// <param name="call">The number of the call among the body's callees.</param>
    /// <param name="callee">The activation the call entered.</param>
    /// <param name="answer">What the callee's typed entry returned (<see cref="ReturnedDirectly"/>).</param>
    /// <param name="variant">The cell of the Variant assigned; <see langword="null"/> when its frame holds it in no Variant's cell.</param>
    /// <returns>
    /// Whether the call returned and what it returned was assigned; when not, the interpreter is given the call (<see cref="AfterFailedCall"/>).
    /// </returns>
    public bool ReturnedDirectlyInto(int call, CompiledActivation callee, long answer, object? variant)
    {
        callee.KeepResult(answer);
        if (!EndedDirectly(call, callee))
        {
            return false;
        }

        if (callee.HeldPayload() is { } payload && VariantOperations.Write(variant, new VariantPayload(payload)))
        {
            _body.CountPayloadWritten();
            return true;
        }

        return AssignReturned(_body.Callees[call], ReturnedBy(callee));
    }

    /// <summary>
    /// Ends the activation <paramref name="callee"/> of the call numbered <paramref name="call"/>, whose statement assigns what it returns to a
    /// <c>String</c> of the activation (<see cref="CallStep.TextTarget"/>), as <see cref="ReturnedDirectly"/> ends it: the text of a <c>String</c>
    /// function the callee holds with no frame is let-assigned to it as it is (MS-VBAL §5.4.3.8), as a String's Let writes it
    /// (<see cref="StringOperations.Write"/>); anything else, as the interpreter assigns it (<c>StatementRuntimeSemanticsProvider.AssignValue</c>).
    /// </summary>
    /// <param name="call">The number of the call among the body's callees.</param>
    /// <param name="callee">The activation the call entered.</param>
    /// <param name="answer">What the callee's typed entry returned (<see cref="ReturnedDirectly"/>).</param>
    /// <param name="cell">The cell of the String assigned; <see langword="null"/> when its frame holds it in no cell compiled code writes.</param>
    /// <returns>
    /// Whether the call returned and what it returned was assigned; when not, the interpreter is given the call (<see cref="AfterFailedCall"/>).
    /// </returns>
    public bool ReturnedDirectlyIntoText(int call, CompiledActivation callee, long answer, object? cell)
    {
        callee.KeepResult(answer);
        if (!EndedDirectly(call, callee))
        {
            return false;
        }

        if (callee is { _frame: null, _hasResult: true, _body.ResultIsText: true } && StringOperations.Write(cell, callee._resultText))
        {
            _body.CountTextWritten();
            return true;
        }

        return AssignReturned(_body.Callees[call], ReturnedBy(callee));
    }

    // the end of a call made directly, as the invoker ends one: whether it returned. An error is the call's, and a call that was stopped has no answer
    // (InvokeScalars).
    private bool EndedDirectly(int call, CompiledActivation callee)
    {
        var outcome = callee._endedWith ?? RuntimeExecutionOutcome.ExitProcedure;
        outcome = callee._entered is not { } member ? EndProcedure(callee, outcome)
            : callee._me is { } me && callee._frame is null ? EndMember(callee, me, outcome)
            : _invoker.PopMemberActivation(callee._frame!, member, outcome, callee.ArgumentsAsGiven());
        callee.LetGoOfMe();
        if (outcome.Kind is RuntimeExecutionOutcomeKind.ExitProcedure)
        {
            // a callee made without a frame (its procedure known), given one while it ran, which ran its compiled code to the end, is the spare of its place
            // as one that still has none is (PopLight). It is made so after its pop: a Class_Terminate the end of its frame runs takes no spare of it while
            // this activation has its result to read.
            if (callee is { _frame: not null, _procedure: not null, _handedOver: false } && _stack is { } stack)
            {
                stack.Spare(callee);
            }

            return true;
        }

        Fail(outcome);
        EndStatementAfter(_body.Callees[call], outcome);
        return false;
    }

    // the value of a scalar type the function result variable holds with no frame, of its own subtype: a Variant's payload, or a scalar function's; none
    // when it holds anything else, or nothing before it is first assigned.
    private ScalarPayload? HeldPayload()
        => _frame is null && _hasResult && !_body.ResultIsObject && !_body.ResultIsText ? _result : null;

    // the end of an activation of a member entered without a frame, which still has none (EnterMemberDirectly): Me let go of as the invoker lets go of it
    // (RuntimeProcedureInvoker.PopMemberActivation), while the activation is still on the stack. A Class_Terminate that runs then gives it its frame, as any
    // call does; it is then taken off the stack with that frame, which holds Me in the same cell, let go of already. Only a member that returned has no
    // frame: an error, a halt or a break gives the activation its frame before it ends.
    private RuntimeExecutionOutcome EndMember(CompiledActivation callee, ValueBindingHandle me, RuntimeExecutionOutcome outcome)
    {
        Debug.Assert(outcome.Kind is RuntimeExecutionOutcomeKind.ExitProcedure, "a member that did not return ends with its frame");

        // what its blocks and its variables hold is let go of before Me, as the frame lets go of them (RuntimeProcedureInvoker.ReleaseLocals).
        callee.LetGoOfResult();
        callee.LetGoOfBlocks();
        callee.LetGoOfObjects(me);
        outcome = PopOf(callee, outcome);

        // a cell that was let go of and given to no frame, not even by a Class_Terminate run as it was let go of, is the next activation's (_spareMe).
        if (callee._frame is null)
        {
            callee._spareMe = me;
        }

        return outcome;
    }

    // an activation off the stack is the spare of its place (RuntimeCallStack.TakeSpare) until it is begun again: it keeps no object alive meanwhile.
    // One a .NET exception went by is still uncounted on the object (RuntimeCallStack.AbandonTo), which must not keep it as the one to count
    // (ObjectInstance.Lent).
    private void LetGoOfMe()
    {
        _ = TakeBackMe();
        (_instance, _me) = (null, null);
    }

    private int Suspensions => _sessionHalt?.Suspensions ?? 0;

    /// <summary>
    /// Whether the program waited while the last call ran: a debugger may then have changed the variables of the frame, which compiled code reads back.
    /// </summary>
    public bool WaitedDuringCall => Suspensions != _suspensionsBeforeCall;

    /// <summary>
    /// Whether compiled code reads its variables back after the call it made returned: the program waited during it (<see cref="WaitedDuringCall"/>). Under
    /// the random failed accesses (<see cref="CompiledExecution.FailsReloadsAtRandom"/>), the first read-back then fails, whatever the seed: every call that
    /// waited reaches the hand-over of a variable compiled code can't read back.
    /// </summary>
    public bool ReadsBackAfterCall
    {
        get
        {
            if (!WaitedDuringCall)
            {
                return false;
            }

            if (CompiledExecution.FailsReloadsAtRandom)
            {
                _untilFailedAccess = 1;
            }

            return true;
        }
    }

    // the symbols compiled code was compiled against: a procedure it calls, defined again since - its parameters retyped, passed another way, one added - is
    // another call than the one compiled.
    private ScopeTree _scopes = null!;

    // what says, as one number, whether anything a call made directly depends on changed: what the interpreter is wanted for, the session's symbols, an
    // error nothing can trap, the program asked to stop, and the engine (CompiledExecution.EngineEpoch).
    private readonly SessionHalt? _sessionHalt;
    private readonly SymbolTable? _table;
    private readonly SessionErrorState? _errors;

    // the number (DirectEntryEpoch) at which the activation last found that it makes the calls compiled code makes directly, and goes on after them: its
    // symbols not defined again since it began, the interpreter not wanted, no error that can't be trapped, no analysis made, and the session's engine the
    // compiled one. -1 when it has not, or when the session's halt, symbols or errors are not ones that number their changes. A call made directly is made at
    // the same number (EnteredBy).
    private long _directAt = -1;

    // the numbers only grow, so their sum is the same only while none changed.
    private long DirectEntryEpoch
        => _sessionHalt is { } halt && _table is { } table && _errors is { } errors
            ? (long)halt.Epoch + table.Version + errors.UntrappableRaises + CompiledExecution.EngineEpoch
            : -1;

    // whether nothing a call made directly depends on changed since the activation last found that it makes them.
    private bool IsUnchanged => DirectEntryEpoch is var epoch and >= 0 && epoch == _directAt;

    // whether calls are made directly now (EnterDirectly, EnterMemberDirectly): the run cancelled is looked at each time, since compiled code is to stop at
    // once for it; the rest only when the number of what they depend on changed (DirectEntryEpoch), which it is read before, so a change made while they
    // are looked at is looked at again.
    private bool MayEnterDirectly()
    {
        if (_executor.IsCancellationPending)
        {
            return false;
        }

        var epoch = DirectEntryEpoch;
        if (epoch >= 0 && epoch == _directAt)
        {
            return true;
        }

        if (_session.Errors.Untrappable is not null || _halt.Pending is not null || !ReferenceEquals(_session.Symbols.Scopes, _scopes)
            || _halt.WantsInterpreter || _executor.Observation is not null
            || CompiledExecution.EngineFor(_session.Environment.ExecutionEngine) is not VBExecutionEngine.Compiled)
        {
            return false;
        }

        _directAt = epoch;
        return true;
    }

    // an activation of a call this one made directly is made where this one found that it makes them: on the same session, by the same executor, at the
    // same number, with the symbols this one began with (Begin).
    private void EnteredBy(CompiledActivation caller) => _directAt = caller._directAt;

    // whether the body a call made directly enters is the one the invoker runs: its procedures as they are now, which a module loaded again replaces
    // (RuntimeProcedureInvoker.Image), are the ones it was found in.
    private bool IsCurrent(DirectCall direct)
    {
        if (_invoker.Image is { } image && ReferenceEquals(direct.Image, image))
        {
            return true;
        }

        if (!ReferenceEquals(_invoker.BodyOf(direct.Procedure), direct.List))
        {
            return false;
        }

        direct.Image = _invoker.Image;
        return true;
    }

    private bool IsCurrent(MemberEntry entered)
    {
        if (_invoker.Image is { } image && ReferenceEquals(entered.Image, image))
        {
            return true;
        }

        if (!ReferenceEquals(_invoker.BodyOf(entered.Member), entered.List))
        {
            return false;
        }

        entered.Image = _invoker.Image;
        return true;
    }

    /// <summary>
    /// Whether the activation is handed to the interpreter after the call it made returns: the interpreter is wanted (<see cref="ISessionHalt.WantsInterpreter"/>);
    /// the procedure was edited while the program waited in the callee, and the activation goes on in its edited body (<see cref="CallStackFrame.HasPendingRebase"/>);
    /// or the session's symbols were defined again while the callee ran - an edit made while the program waited - and what compiled code calls, and how,
    /// may not be what it was compiled for. The interpreter goes on with them as they are now, from the instruction after the call. So it does after a call, or
    /// an instruction it ran alone, that let go of an object whose <c>Terminate</c> left an error unhandled (<see cref="ISessionErrorState.Untrappable"/>),
    /// or ended or stopped the program (<see cref="ISessionHalt.Pending"/>): the program stops with it there, before the next instruction, as the
    /// interpreter stops it (<c>ProcedureExecutor.RunInstructions</c>). And so it does
    /// after one during which a break was asked for, which is not answered: the interpreter breaks there, before the next instruction, where compiled code
    /// would look only at the back edge of a loop.
    /// </summary>
    /// <remarks>
    /// An activation without a frame has no edit to go on in: the program waited in none, since what looks at the stack while it waits gives every activation
    /// its frame (<see cref="RuntimeCallStack.MaterializeLights"/>).
    /// </remarks>
    // the error, the interpreter wanted and the symbols defined again are looked at only when the number of what they depend on changed since the activation
    // last found none of them (MayEnterDirectly).
    public bool WantsInterpreterAfterCall => _frame is { HasPendingRebase: true } || _executor.IsCancellationPending
        || !IsUnchanged && (_session.Errors.Untrappable is not null || _halt.Pending is not null || _halt.WantsInterpreter
            || !ReferenceEquals(_session.Symbols.Scopes, _scopes));

    /// <summary>
    /// Hands the activation to the interpreter at the call at <paramref name="pc"/> that did not return: with the error the callee raised, which the
    /// interpreter gives the activation's handler as it would have; with the program stopped in the callee, which stops this activation too; or, when compiled
    /// code could not make the call, to make it as it always does. The frame has every variable and every loop that was opened.
    /// </summary>
    public long AfterFailedCall(int pc) => EndsWith(GiveFailedCall(pc));

    private RuntimeExecutionOutcome GiveFailedCall(int pc)
    {
        _handedOver = true;
        var frame = Frame;
        frame.RunsCompiled = false;

        // the procedure edited while the program waited in the callee: the error is the call's, where the call now is.
        if (frame.ApplyPendingRebase(atTheCall: true))
        {
            pc = frame.Pc;
        }

        var list = Body;
        _body.WalkedBack(pc < list.Items.Length ? BreakpointTable.LocationOf(list.Items[pc]) : null);
        if (!HandKnowns(frame, list, pc, inside: _failed is null))
        {
            return RuntimeExecutionOutcome.InternalError;
        }

        if (_failed is not { } outcome)
        {
            frame.Pc = pc;
            return _executor.Run(_session, frame, list, _context, HandStatement());
        }

        return _executor.RunAfter(_session, frame, list, _context, pc, outcome, HandStatement());
    }

    /// <summary>
    /// The payload of the variable in <paramref name="slot"/>, when its cell holds one it knows; compiled code takes the half of the variable's kind. When
    /// it does not, compiled code hands the activation to the interpreter, which reads the variable where the frame has it. A parameter of an activation
    /// the invoker made without a frame is read, the first time, in the payload it was given (<see cref="GivePayload"/>).
    /// </summary>
    public bool TryRead(int slot, out long integral, out double floating)
    {
        if (_frame is null && TryTakeGiven(slot, out var given))
        {
            (integral, floating) = (given.Integral, given.Floating);
            return true;
        }

        (integral, floating) = (0, 0);
        if (!TryGetScalarCell(slot, out var scalar) || !scalar.TryRead(out var payload))
        {
            return false;
        }

        (integral, floating) = (payload.Integral, payload.Floating);
        return true;
    }

    /// <summary>
    /// The payload of the variable in <paramref name="slot"/>, read back after the interpreter ran an instruction or the program waited
    /// (<see cref="TryRead"/>).
    /// </summary>
    public bool TryReload(int slot, out long integral, out double floating)
    {
        (integral, floating) = (0, 0);
        return !FailsAccessAtRandom() && TryRead(slot, out integral, out floating);
    }

    // the cell of the variable in slot: the one its slot holds; or, once the variable was given an address - passed by reference to a Declare, its VarPtr
    // taken - the cell bound at the address, while that is a cell of the variable's type.
    private bool TryGetScalarCell(int slot, [NotNullWhen(true)] out ScalarCell? scalar)
    {
        var frame = Frame;
        if (frame.TryGetSlotCell(slot, out var cell))
        {
            scalar = cell as ScalarCell;
            return scalar is not null;
        }

        scalar = frame.TryGetAddressedSlot(slot, out var bound) && bound is ScalarCell held
            && _body.SlotSymbols.TryGetValue(slot, out var symbol) && symbol is ITypedSymbol { ResolvedType: var type } && held.Type.Equals(VBEnumType.AsDeclaredType(type))
            ? held
            : null;
        return scalar is not null;
    }

    /// <summary>
    /// The payload of the function result variable, read back when it holds one: what a debugger may have assigned it while the program waited. Compiled
    /// code takes the half of the result's kind.
    /// </summary>
    public bool TryReloadResult(out long integral, out double floating)
    {
        ScalarPayload payload = default;
        var read = !FailsAccessAtRandom() && TryReadResult(out payload);
        (integral, floating) = read ? (payload.Integral, payload.Floating) : (0, 0);
        return read;
    }

    /// <summary>
    /// The cell the frame holds the <c>Variant</c> parameter or variable in <paramref name="slot"/> in: what compiled code reads and
    /// writes it in, for as long as the interpreter runs nothing of the activation. A parameter passed by reference that is bound to its caller's variable's
    /// address (<c>CallStackFrame.PushByRef</c>) is in the cell held at that address: the caller's variable.
    /// </summary>
    /// <param name="slot">The slot of the parameter or variable.</param>
    /// <returns>
    /// <see langword="null"/> when the frame holds it in no Variant's cell (a Variant parameter passed an object, an array or a record by value, a variable of
    /// another type passed by reference, an element of an array): compiled code reads and writes nothing of it (<see cref="VariantOperations.Read"/>), and
    /// the interpreter runs each statement that does.
    /// </returns>
    public object? VariantCellOf(int slot)
    {
        var frame = Frame;
        return (frame.TryGetSlotCell(slot, out var cell) || frame.TryResolve(_body.SlotSymbols[slot], out cell)) && cell is VariantCell variant ? variant : null;
    }

    /// <summary>
    /// The cell the frame holds the object parameter or variable in <paramref name="slot"/> in: what compiled code reads the reference
    /// it holds from (<see cref="ObjectOperations"/>), for as long as the interpreter runs nothing of the activation. A parameter passed by reference that is
    /// bound to its caller's variable's address is in the cell held at that address, as a <c>Variant</c>'s is (<see cref="VariantCellOf"/>).
    /// </summary>
    /// <param name="slot">The slot of the parameter or variable.</param>
    /// <returns>
    /// <see langword="null"/> when the frame holds it in no cell of an object reference: compiled code reads nothing of it, and the interpreter runs each
    /// statement that does.
    /// </returns>
    public object? ObjectCellOf(int slot)
    {
        // Me, of a member entered without a frame: the cell the activation holds it in, which its frame is given when it has one (EnterMemberDirectly). Any
        // other object of an activation without a frame: the cell the activation holds it in (OwnObjectCell).
        if (_frame is null)
        {
            if (_me is { } me && slot == _body.MeSlot)
            {
                return me;
            }

            if (Array.IndexOf(_body.ObjectSlots, slot) is var own and >= 0)
            {
                return OwnObjectCell(own);
            }
        }

        var frame = Frame;
        if (frame.TryGetSlotCell(slot, out var cell) || frame.TryResolve(_body.SlotSymbols[slot], out cell))
        {
            return cell is ValueBindingHandle handle ? handle : null;
        }

        // a frame made as the call was made, under a debugger, which holds none of the activation's variables: given the variable's cell now.
        return Array.IndexOf(_body.ObjectSlots, slot) is var number and >= 0 ? GiveObject(frame, number) : null;
    }

    /// <summary>
    /// The cell of the <c>String</c> parameter or variable in <paramref name="slot"/>: what compiled code reads the text it holds from and writes the text
    /// it is assigned to (<see cref="StringOperations"/>), for as long as the interpreter runs nothing of the activation. The frame's, which the
    /// interpreter's own evaluation of Strings reads and writes (<c>RuntimeExpressionEvaluator.BindingOf</c>); without a frame, the activation's, which
    /// its frame is given once it has one: the cell its caller gave a parameter (<see cref="TakeText"/>, <see cref="TakeTextReference"/>), or one made
    /// for a variable, holding what the interpreter declares it with. A frame made as the call was made, under a debugger, is given the parameter's or
    /// the variable's cell so.
    /// </summary>
    /// <param name="slot">The slot of the parameter or variable.</param>
    /// <returns>
    /// <see langword="null"/> when the frame holds it in no cell of its own: a parameter passed by reference bound to a variable of another type, which
    /// compiled code reads and writes nothing of, and the interpreter runs each statement that does.
    /// </returns>
    public object? StringCellOf(int slot)
    {
        var number = Array.IndexOf(_body.TextSlots, slot);
        if (_frame is not { } frame)
        {
            return _texts[number] ??= NewText(slot);
        }

        var symbol = _body.SlotSymbols[slot];
        if (frame.Procedure is not { } procedure)
        {
            return null;
        }

        var held = new LanguageCore.Binding.FrameSlot(LanguageCore.Binding.FrameLayout.For(procedure), slot);
        if (frame.TryReadSlot(held, symbol, out var cell, out var referenced))
        {
            return referenced is null && cell is ValueBindingHandle handle ? handle : null;
        }

        if (number < 0 || frame.TryResolve(symbol, out _))
        {
            return null;
        }

        var made = _texts[number] ??= NewText(slot);
        HoldText(frame, number);
        return made;
    }

    // the cell of a String variable of the activation, holding what the interpreter declares it with (RuntimeProcedureInvoker.DefaultValueOf).
    private TextCell NewText(int slot)
        => new(_body.SlotSymbols[slot] is VBLocalVariableSymbol variable
            ? RuntimeProcedureInvoker.DefaultValueOf(_session, variable).Handle.Value
            : new VBRuntimeValue<string>(null!));

    /// <summary>
    /// Two texts compared under the comparison mode of the module (MS-VBAL §5.6.9.5), as the interpreter compares them
    /// (<c>RuntimeExpressionEvaluator.TryCompareText</c>): the mode of the innermost activation, which this one is, read without making its frame
    /// (<c>ICallStack.Directives</c>, which <c>RuntimeCallStack</c> answers).
    /// </summary>
    /// <param name="comparison">The comparison operator.</param>
    /// <param name="left">The characters of the left text, none for <c>vbNullString</c>: a part of a text is not made a <c>String</c> first.</param>
    /// <param name="right">The characters of the right text, none for <c>vbNullString</c>.</param>
    /// <returns>The comparison's result.</returns>
    public bool CompareText(ComparisonOperator comparison, ReadOnlySpan<char> left, ReadOnlySpan<char> right)
    {
        var order = SDK.Runtime.RuntimeSessionExtensions.CurrentStringComparison(_session).Compare(left, right);
        return comparison switch
        {
            ComparisonOperator.Equal => order == 0,
            ComparisonOperator.NotEqual => order != 0,
            ComparisonOperator.Less => order < 0,
            ComparisonOperator.LessOrEqual => order <= 0,
            ComparisonOperator.Greater => order > 0,
            _ => order >= 0,
        };
    }

    /// <summary>
    /// <c>TypeOf</c> of the object held in <paramref name="cell"/>, tested against the class the body knows by <paramref name="number"/> (MS-VBAL §5.6.7): as
    /// the interpreter tests it (<c>RuntimeExpressionEvaluator.IsInstanceOf</c>).
    /// </summary>
    /// <param name="cell">The cell of the object variable tested, or of the <c>Variant</c>: one that holds no object (a number, <c>Empty</c>, <c>Null</c>,
    /// a <c>String</c>) is no instance of any class.</param>
    /// <param name="number">The number the body knows the class by.</param>
    /// <param name="isOf">Whether the object is of the class.</param>
    /// <returns>
    /// <see langword="false"/> when it is the interpreter's: the cell holds no reference compiled code reads, or holds <c>Nothing</c>, of which <c>TypeOf</c>
    /// raises error 91.
    /// </returns>
    public bool TypeOf(object? cell, int number, out bool isOf)
    {
        isOf = false;
        if (cell is VariantCell { IsKnown: true, HoldsNoObject: true })
        {
            return true;
        }

        if (!ObjectOperations.TryRead(cell, out var instance) || instance.Equals(default(VBRuntimeObjectId))
            || RuntimeExpressionEvaluator.IsInstanceOf(_session, instance, _body.Classes[number]) is not { } answered)
        {
            return false;
        }

        isOf = answered;
        return true;
    }

    /// <summary>
    /// Steps the <c>For</c> loop whose statement is at <paramref name="opener"/>, of a <c>Variant</c> counter, as the interpreter steps it on payloads
    /// (<c>RuntimeExpressionEvaluator.TryStepForUnboxed</c>), with the state its statement, which the interpreter ran, gave the frame.
    /// </summary>
    /// <param name="opener">The offset of the loop's <c>For</c> statement.</param>
    /// <returns>1 when the counter is past the end and the loop ends; 0 when the body runs again; -1 when the step is the interpreter's.</returns>
    public int StepVariantFor(int opener)
        => Frame.TryGetForLoopState(opener, out var state) && _executor.Expressions.TryStepForUnboxed(_session, state, _context, out var past) ? (past ? 1 : 0) : -1;

    /// <summary>
    /// The step and the end of the loop of a Variant counter held in <paramref name="cell"/> whose <c>For</c> statement is at <paramref name="opener"/>,
    /// in the subtype <paramref name="kind"/> compiled code speculates the counter holds, and whether it counts down: what each Next that finds the counter
    /// holding a value of that subtype steps it with, as the interpreter does (<c>RuntimeExpressionEvaluator.TryVariantForBounds</c>).
    /// </summary>
    /// <param name="opener">The offset of the loop's <c>For</c> statement.</param>
    /// <param name="cell">The cell of the counter.</param>
    /// <param name="kind">The subtype compiled code speculates the counter holds.</param>
    /// <param name="stepIntegral">The step, when <paramref name="kind"/> is integral.</param>
    /// <param name="stepFloating">The step, when <paramref name="kind"/> is floating-point.</param>
    /// <param name="endIntegral">The end, when <paramref name="kind"/> is integral.</param>
    /// <param name="endFloating">The end, when <paramref name="kind"/> is floating-point.</param>
    /// <param name="countsDown">Whether the step is negative, so the loop counts down.</param>
    /// <returns>1 when each Next is stepped in that subtype; -1 when each is stepped as any is (<see cref="StepVariantFor"/>).</returns>
    public int VariantForBounds(int opener, object? cell, ScalarKind kind, out long stepIntegral, out double stepFloating, out long endIntegral,
        out double endFloating, out bool countsDown)
    {
        (stepIntegral, stepFloating, endIntegral, endFloating, countsDown) = (0, 0, 0, 0, false);
        if (cell is not VariantCell variant || !Frame.TryGetForLoopState(opener, out var state)
            || !_executor.Expressions.TryVariantForBounds(_session, state, _context, variant, ScalarKinds.TypeOf(kind), out var step, out var end))
        {
            return -1;
        }

        (stepIntegral, stepFloating, endIntegral, endFloating, countsDown) = (step.Integral, step.Floating, end.Integral, end.Floating, state.CountsDown);
        return 1;
    }

    /// <summary>
    /// Writes the variable in <paramref name="slot"/> into its cell: the payload of the variable's kind, whose other half compiled code gives as zero.
    /// </summary>
    public void Spill(int slot, long integral, double floating)
    {
        if (TryGetScalarCell(slot, out var scalar))
        {
            scalar.Write(new ScalarPayload(scalar.Type, integral, floating));
            _unspilled |= FailsAccessAtRandom();
            return;
        }

        // a variable the frame holds where compiled code cannot write it - a cell of another kind, at its address - is the interpreter's (Recover).
        var frame = Frame;
        if (frame.IsSlotFilled(slot))
        {
            _unspilled = true;
            return;
        }

        // an activation of a call compiled code made through the callee's typed entry holds no cell until it needs one (EnterDirectly): it is given the cell
        // it would have been given at the call, holding what the variable holds now.
        if (_body.SlotSymbols.TryGetValue(slot, out var symbol) && symbol is ITypedSymbol { ResolvedType: var declared }
            && VBEnumType.AsDeclaredType(declared) is var type && ScalarPayload.IsScalar(type))
        {
            frame.PushPayload(symbol, new ScalarPayload(type, integral, floating), slot);
        }
    }

    /// <summary>
    /// Assigns the function result variable a payload of the result's kind, whose other half compiled code gives as zero.
    /// </summary>
    public void AssignResult(long integral, double floating)
    {
        var payload = new ScalarPayload(ScalarKinds.TypeOf(_body.ResultKind!.Value), integral, floating);
        if (_frame is { } frame)
        {
            frame.AssignResult(payload);
            return;
        }

        (_result, _hasResult) = (payload, true);
    }

    /// <summary>
    /// Writes the state of the <c>For</c> loop numbered <paramref name="loop"/> into the frame, as its opener would have stashed it: its end and its step,
    /// of the kind it counts in.
    /// </summary>
    public void SpillForLoop(int loop, long endIntegral, double endFloating, long stepIntegral, double stepFloating)
    {
        var info = _body.Loops[loop];
        var type = ScalarKinds.TypeOf(info.Kind);
        var end = new ScalarPayload(type, endIntegral, endFloating);
        var step = new ScalarPayload(type, stepIntegral, stepFloating);
        Frame.SetForLoopState(info.Opener, new ForLoopState(info.Counter, info.Control, type.CreateValue(new ValueBindingHandle(end.Box())),
            type.CreateValue(new ValueBindingHandle(step.Box())))
        {
            CountsDown = ScalarKinds.IsIntegral(info.Kind) ? stepIntegral < 0 : stepFloating < 0,
            RuntimeState = new ForLoopPayloads(),
        });
    }

    /// <summary>
    /// Hands the activation to the interpreter, which runs it from the instruction at <paramref name="pc"/>: what the activation returns is what the
    /// interpreter's run of it does. Every variable and every loop that was opened has been written into the frame.
    /// </summary>
    public long Interpret(int pc) => EndsWith(GiveRest(pc));

    private RuntimeExecutionOutcome GiveRest(int pc)
    {
        // the procedure edited while the program waited in a callee: the activation goes on after the call, in the edited body - or, handed over in the
        // middle of an instruction after a call inside it, in that instruction, where it now is (HandKnowns).
        _handedOver = true;
        var frame = Frame;
        (frame.Pc, frame.RunsCompiled) = (pc, false);
        var inside = HasKnowns;
        _ = frame.ApplyPendingRebase(atTheCall: inside);
        var list = Body;
        pc = frame.Pc;
        if (!HandKnowns(frame, list, pc, inside))
        {
            return RuntimeExecutionOutcome.InternalError;
        }

        _body.WalkedBack(pc < list.Items.Length ? BreakpointTable.LocationOf(list.Items[pc]) : null);
        return _executor.Run(_session, frame, list, _context, HandStatement());
    }

    private RuntimeExecutionOutcome _recovered;

    /// <summary>
    /// Has the interpreter run the instruction at <paramref name="pc"/> alone, or the loop around it that compiled code leaves to the interpreter, from that
    /// instruction until the activation is outside the loop (<see cref="CompiledBody.InterpretedLoopAt"/>). After a call there that raised an error, gives
    /// the error to the activation's handler instead. Says where compiled code goes on: at the offset the interpreter left the activation at, every
    /// variable, the function result and each loop read back from the frame; or nowhere (<c>-1</c>), when the activation returned, the program stopped, or
    /// the interpreter goes on with it (<see cref="Recovered"/>). Every variable and every loop that was opened has been written into the frame.
    /// </summary>
    /// <remarks>
    /// The interpreter goes on with the activation when the program waited while the instruction or the loop ran (at an error, which a debugger asked to
    /// see), or the interpreter is wanted, or the symbols were defined again, or a break was asked for and is not answered
    /// (<see cref="WantsInterpreterAfterCall"/>); and when the activation goes on inside a <c>For</c> loop the frame holds no state of, which compiled code
    /// would step with what it does not have. It runs the activation from <paramref name="pc"/> without stepping, when compiled code could not write a variable
    /// into the frame.
    /// </remarks>
    public int Recover(int pc)
    {
        _handedOver = true;

        // a variable not written into the frame: the interpreter runs the activation from the instruction, as the frame has it.
        if (_unspilled)
        {
            _unspilled = false;
            _recovered = _failed is null ? GiveRest(pc) : GiveFailedCall(pc);
            _failed = null;
            return -1;
        }

        var frame = Frame;
        (frame.Pc, frame.RunsCompiled) = (pc, false);
        var failed = _failed;
        _failed = null;
        var list = Body;
        if (!HandKnowns(frame, list, pc, inside: failed is null))
        {
            _recovered = RuntimeExecutionOutcome.InternalError;
            return -1;
        }

        var suspensions = Suspensions;
        var outcome = _executor.Step(_session, frame, list, _context, failed, HandStatement(), failed is null ? _body.InterpretedLoopAt(pc) : null);
        if (outcome.Kind is not RuntimeExecutionOutcomeKind.Next)
        {
            _recovered = outcome;
            return -1;
        }

        // an instruction that falls through goes on inside the loops it was inside, whose state the frame has: compiled code was there. A For statement is the
        // one that falls through into a loop, when its start, end or step failed under Resume Next - and the interpreter gave the loop a state then, the one
        // it had or a 0 end and step (ProcedureExecutor.Unevaluated, as MS-VBA does), which the re-entry reads back. A Select falls through into the block
        // it gave its selector - boxed, when the interpreter evaluated it boxed - which is checked as a jump's destination is.
        if (Suspensions != suspensions || WantsInterpreterAfterCall || !ReferenceEquals(frame.Body ?? list, list)
            || ((frame.Pc != pc + 1 || list.Items[pc].Kind is InstructionKind.Select) && !CanGoOnAt(frame, list, frame.Pc)))
        {
            _recovered = GiveRest(frame.Pc);
            return -1;
        }

        _body.CountRecovered();
        frame.RunsCompiled = true;
        return frame.Pc;
    }

    /// <summary>What the activation returns when <see cref="Recover"/> said it goes on nowhere.</summary>
    public long Recovered() => EndsWith(_recovered);

    // whether compiled code can go on at pc: every For loop it is inside has its state in the frame, of the kind compiled code steps it in; and every
    // Select Case its selector, of the kind compiled code compares it in - one the interpreter evaluated boxed is compared boxed.
    private bool CanGoOnAt(CallStackFrame frame, InstructionList list, int pc)
    {
        for (var i = 0; i < _body.Loops.Count; i++)
        {
            var info = _body.Loops[i];
            if (pc > info.Opener && list.Items[info.Opener].End is { } past && pc < past && !TryReadForLoop(frame, info, out _, out _, out _))
            {
                return false;
            }
        }

        for (var i = 0; i < _body.Selects.Count; i++)
        {
            var select = _body.Selects[i];
            if (pc > select.Opener && pc < select.End && !(select.IsText ? TryReadTextSelector(frame, select, out _) : TryReadSelector(frame, select, out _)))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryReadSelector(CallStackFrame frame, CompiledSelect select, out ScalarPayload selector)
        => frame.TryGetSelectorPayload(select.Opener, out selector) && ScalarKinds.Of(selector.Type) == select.Kind;

    // a String selector, as the interpreter stashes it (ProcedureExecutor.ExecuteSelect): the String value it evaluated, whose text compiled code compares.
    private static bool TryReadTextSelector(CallStackFrame frame, CompiledSelect select, out string? text)
    {
        if (frame.TryGetBlockState(select.Opener, out var held) && held is VBStringValue { IsIndeterminate: false, RuntimeValue: VBRuntimeValue<string> value })
        {
            text = value.StoredValue;
            return true;
        }

        text = null;
        return false;
    }

    /// <summary>
    /// Writes the selector of the <c>Select Case</c> numbered <paramref name="select"/>, of a <c>String</c> selector, into the frame, as the interpreter
    /// stashes one: the String value of its text (<c>CallStackFrame.SetBlockState</c>).
    /// </summary>
    /// <param name="select">The number of the <c>Select Case</c>.</param>
    /// <param name="text">The text of its selector; <see langword="null"/> for <c>vbNullString</c>.</param>
    public void SpillTextSelector(int select, string? text)
        => Frame.SetBlockState(_body.Selects[select].Opener, text is null ? VBStringValue.VBNullString : new VBStringValue(text));

    /// <summary>
    /// The selector of the <c>Select Case</c> numbered <paramref name="select"/>, of a <c>String</c> selector, read back from the frame.
    /// </summary>
    /// <param name="select">The number of the <c>Select Case</c>.</param>
    /// <param name="selector">The text of its selector, when it was evaluated.</param>
    /// <returns>Whether it was evaluated, to a String whose text compiled code reads.</returns>
    public bool ReloadTextSelector(int select, out string? selector) => TryReadTextSelector(Frame, _body.Selects[select], out selector);

    /// <summary>
    /// Writes the selector of the <c>Select Case</c> numbered <paramref name="select"/> into the frame, as the interpreter stashes a selector evaluated on
    /// payloads (<c>CallStackFrame.SetSelectorPayload</c>).
    /// </summary>
    public void SpillSelector(int select, long integral, double floating)
    {
        var info = _body.Selects[select];
        Frame.SetSelectorPayload(info.Opener, new ScalarPayload(ScalarKinds.TypeOf(info.Kind), integral, floating));
    }

    /// <summary>
    /// The selector of the <c>Select Case</c> numbered <paramref name="select"/>, read back from the frame: whether it was evaluated. Compiled code takes
    /// the half of the payload of the selector's kind.
    /// </summary>
    public bool ReloadSelector(int select, out long integral, out double floating)
    {
        var evaluated = TryReadSelector(Frame, _body.Selects[select], out var payload);
        (integral, floating) = (payload.Integral, payload.Floating);
        return evaluated;
    }

    private static bool TryReadForLoop(CallStackFrame frame, CompiledForLoop info, out ScalarPayload end, out ScalarPayload step, out bool countsDown)
    {
        (end, step, countsDown) = (default, default, false);
        var type = ScalarKinds.TypeOf(info.Kind);
        if (!frame.TryGetForLoopState(info.Opener, out var state)
            || state.End is not { Handle: ValueBindingHandle boxedEnd } || !ScalarPayload.TryOf(type, boxedEnd.Value, out end)
            || state.Step is not { Handle: ValueBindingHandle boxedStep } || !ScalarPayload.TryOf(type, boxedStep.Value, out step))
        {
            return false;
        }

        countsDown = state.CountsDown;
        return true;
    }

    /// <summary>
    /// The end and the step of the <c>For</c> loop numbered <paramref name="loop"/>, read back from the frame: whether the loop was opened. Compiled code
    /// takes the half of each payload of the kind the loop counts in.
    /// </summary>
    public bool ReloadForLoop(int loop, out long endIntegral, out double endFloating, out long stepIntegral, out double stepFloating, out bool countsDown)
    {
        var open = TryReadForLoop(Frame, _body.Loops[loop], out var end, out var step, out countsDown);
        (endIntegral, endFloating, stepIntegral, stepFloating) = (end.Integral, end.Floating, step.Integral, step.Floating);
        return open;
    }

    /// <summary>
    /// What the <c>On Error</c> statement at <paramref name="pc"/> does, to the activation's frame (MS-VBAL §5.4.4): its error handling policy set, and the
    /// Err object cleared.
    /// </summary>
    public bool OnError(int pc)
    {
        if (_frame is { } frame)
        {
            return ProcedureExecutor.TryApplyOnError(_session, frame, Body.Items[pc]);
        }

        _errorHandlerSet = true;
        return ProcedureExecutor.TryApplyOnError(_session, _errorHandler, Body.Items[pc], out _errorHandler);
    }

    /// <summary>
    /// A <c>GoSub</c>: <paramref name="returnPc"/> pushed onto the activation's GoSub Resumption List (MS-VBAL §5.4.2.14); <see langword="false"/> when the
    /// list is full, and the interpreter is handed the <c>GoSub</c>, which raises error 28 (<see cref="CallStackFrame.MaxGoSubDepth"/>).
    /// </summary>
    public bool GoSub(int returnPc) => Frame.TryPushGoSubReturn(returnPc);

    /// <summary>
    /// A jump from <paramref name="from"/> to <paramref name="to"/> that leaves a <c>For Each</c> block (an <c>Exit For</c>) ends the loop: what it held is
    /// let go of, as the interpreter lets go of it. The frame says the jump is the instruction being run, for a <c>Terminate</c> that runs there.
    /// </summary>
    /// <param name="from">The offset of the jump.</param>
    /// <param name="to">The offset it goes to.</param>
    public void LeaveLoops(int from, int to)
    {
        Frame.Pc = from;
        ProcedureExecutor.LeaveLoops(_session, Frame, from, to);
    }

    /// <summary>A <c>Return</c>: the offset popped off the GoSub Resumption List; <see langword="false"/> when it is empty (MS-VBAL §5.4.2.15).</summary>
    public bool TryReturnFromGoSub(out int pc) => Frame.TryPopGoSubReturn(out pc);

    // the body the interpreter goes on in: the frame's, which an edit made while the program waited may have given it, the same instructions at the same
    // offsets as the one compiled code was compiled from (CallStackFrame.TryRebase).
    private InstructionList Body => _frame?.Body ?? _list;

    /// <summary>
    /// What an activation that reached its end, or an <c>Exit</c>, returns. The frame says the activation is at <paramref name="pc"/>, the <c>Exit</c> or the
    /// end of the body, as the frame of an activation the interpreter runs says when it returns: what lets go of its locals then, and a <c>Class_Terminate</c>
    /// that runs of it, sees it there, and not at the last call it made. An activation without a frame gives its result to nothing but its caller.
    /// </summary>
    /// <param name="pc">The offset of the <c>Exit</c>, or of the end of the body.</param>
    /// <param name="answer">A scalar function's result, a floating-point one by its bits; <c>0</c> for any other procedure.</param>
    /// <returns><paramref name="answer"/>, which the typed entry returns.</returns>
    public long Return(int pc, long answer)
    {
        if (_frame is { } frame)
        {
            ReturnFrom(frame, pc, answer);
        }
        else
        {
            _pc = pc;
        }

        return answer;
    }

    private void ReturnFrom(CallStackFrame frame, int pc, long answer)
    {
        if (_body.ResultKind is { } kind)
        {
            frame.AssignResult(PayloadOf(kind, answer));
        }

        SetPc(pc);
        frame.RunsCompiled = false;
        ProcedureExecutor.ClearHandledError(_session, frame);
    }
}

/// <summary>
/// The compiled body of a procedure: its code, and what the activation needs to know of it to hand it to the interpreter.
/// </summary>
/// <param name="Run">The compiled code.</param>
/// <param name="ResultKind">The kind of the function result variable; <see langword="null"/> for a <c>Sub</c>.</param>
/// <param name="Loops">The <c>For</c> loops, by the number compiled code knows each by.</param>
/// <param name="Name">The procedure's name: what the random walk-back tells one body from another by, the same in every run.</param>
/// <param name="Callees">The procedures the body calls, by the number compiled code knows each by.</param>
/// <param name="Directs">For each of <paramref name="Callees"/>, the compiled callee it calls directly; <see langword="null"/> for one it calls through the invoker.</param>
/// <param name="SlotSymbols">The parameter or the variable each slot of the body's activations holds: what a cell is made for, when the activation has none yet.</param>
internal sealed record class CompiledBody(Func<CompiledActivation, RuntimeExecutionOutcome> Run, ScalarKind? ResultKind, IReadOnlyList<CompiledForLoop> Loops,
    string Name, CompiledCallee[] Callees, DirectCall?[] Directs, IReadOnlyDictionary<int, Symbol> SlotSymbols)
{
    private long _walkedBack;
    private int _activations;

    private long _directCalls;
    private long _indirectCalls;

    /// <summary>
    /// How many calls the body made of a compiled procedure directly: through its typed entry, or with no activation at all (<see cref="BareCalls"/>).
    /// </summary>
    public long DirectCalls => Interlocked.Read(ref _directCalls) + BareCalls;

    /// <summary>
    /// The body's second form, called with no activation; <see langword="null"/> when it can have none (<see cref="BareCallees"/>).
    /// </summary>
    public BareForm? Bare { get; init; }

    private long _bareCalls;

    /// <summary>
    /// How many calls the body made of a compiled procedure with no activation of it (<see cref="CompiledActivation.TryBare"/>); not the calls such a
    /// procedure made in turn, nor those that gave up. Counted with no interlock, which would cost more than the call: threads that run the body at once
    /// can lose some.
    /// </summary>
    public long BareCalls => Volatile.Read(ref _bareCalls);

    internal void CountBareCall() => _bareCalls++;

    private long _bareCallsGivenUp;

    /// <summary>
    /// How many calls the body tried to make with no activation gave up, and were made through the typed entry or the invoker.
    /// </summary>
    public long BareCallsGivenUp => Volatile.Read(ref _bareCallsGivenUp);

    internal void CountGivenUp()
    {
        _bareCalls--;
        _bareCallsGivenUp++;
    }

    /// <summary>How many calls the body made through the invoker: of a procedure that is not compiled, or not when it was.</summary>
    public long IndirectCalls => Interlocked.Read(ref _indirectCalls);

    internal void CountDirectCall() => Interlocked.Increment(ref _directCalls);

    private long _framesMade;

    /// <summary>
    /// How many activations of the body that compiled code called directly were given a frame after the call: because something looked at the stack while
    /// they were on it, or they were handed to the interpreter. One called under a debugger, which is given its frame as it is called, is
    /// not counted.
    /// </summary>
    public long FramesMade => Interlocked.Read(ref _framesMade);

    internal void CountFrameMade() => Interlocked.Increment(ref _framesMade);

    private long _textsCopied;

    /// <summary>
    /// How many times a <c>Mid</c> statement of an activation of the body copied the <c>String</c> it changes: of a variable, into the builder it changes the
    /// characters in, once for each <c>String</c> the variable is given (<see cref="CompiledActivation.TryMid"/>); of a parameter by reference, once for
    /// each statement, into the new String its cell is given (<see cref="CompiledActivation.TryMidInCell"/>).
    /// </summary>
    public long TextsCopied => Interlocked.Read(ref _textsCopied);

    internal void CountTextCopied() => Interlocked.Increment(ref _textsCopied);

    private long _membersLookedUp;

    /// <summary>
    /// How many times the body looked up a member in an object's class: the one a call of a member, or of the default member, invokes
    /// (<see cref="CompiledActivation.CanCallMember"/>), or the one an access of a public variable finds. Each call and access looks it up once for a class,
    /// and again on an object of another class than at its last. An access also looks it up each time it meets an object whose class has a procedure for
    /// the member, and for another object that was given the variable after it was made.
    /// </summary>
    public long MembersLookedUp => Interlocked.Read(ref _membersLookedUp);

    internal void CountMemberLookedUp() => Interlocked.Increment(ref _membersLookedUp);

    private long _activationsMade;

    /// <summary>
    /// How many activations of the body were made for calls compiled code made directly without a frame: each call is made in the activation that last left
    /// its place of the stack when it can be, so a loop of calls makes one, and a recursion as many as it goes deep.
    /// </summary>
    public long ActivationsMade => Interlocked.Read(ref _activationsMade);

    internal void CountActivationMade() => Interlocked.Increment(ref _activationsMade);

    private long _invokerActivationsMade;

    /// <summary>
    /// How many activations of the body the invoker made for the calls made through it: each call is made in the activation that last returned from one,
    /// when that one ran its compiled code to the end, so a loop of calls makes one.
    /// </summary>
    public long InvokerActivationsMade => Interlocked.Read(ref _invokerActivationsMade);

    internal void CountInvokerActivationMade() => Interlocked.Increment(ref _invokerActivationsMade);

    private long _payloadsWritten;

    /// <summary>
    /// How many values of a scalar type, returned by calls the body made directly, were written into the Variant of the activation the call's statement
    /// assigns, as a payload (<see cref="CompiledActivation.ReturnedDirectlyInto"/>). One the interpreter assigned is not counted.
    /// </summary>
    public long PayloadsWritten => Interlocked.Read(ref _payloadsWritten);

    internal void CountPayloadWritten() => Interlocked.Increment(ref _payloadsWritten);

    private long _textsWritten;

    /// <summary>
    /// How many texts of <c>String</c> functions, returned by calls the body made directly, were written into the <c>String</c> of the activation the call's
    /// statement assigns, as they are (<see cref="CompiledActivation.ReturnedDirectlyIntoText"/>). One the interpreter assigned is not counted.
    /// </summary>
    public long TextsWritten => Interlocked.Read(ref _textsWritten);

    internal void CountTextWritten() => Interlocked.Increment(ref _textsWritten);

    // the activation of the body each invoker last returned from a call it made of it, which its next call is made in (RuntimeProcedureInvoker.Run). Keyed
    // weakly by the invoker, which the activation holds: an entry goes with its invoker once the run its pipeline was composed for is over, and every entry
    // goes with the body when an edit replaces it.
    internal ConditionalWeakTable<RuntimeProcedureInvoker, StrongBox<CompiledActivation?>> Spares { get; } = [];

    internal void CountIndirectCall() => Interlocked.Increment(ref _indirectCalls);

    private long _supportCallsMade;

    /// <summary>
    /// How many statements of the body the interpreter ran for compiled code as support calls: a statement compiled code does not make itself, with every
    /// variable written into the frame before it (<c>CompiledActivation.RunStatement</c>, <c>CompiledActivation.LetMember</c>). A recovered instruction is
    /// not one.
    /// </summary>
    public long SupportCallsMade => Interlocked.Read(ref _supportCallsMade);

    internal void CountSupportCall() => Interlocked.Increment(ref _supportCallsMade);

    private long _libraryCallsMade;

    /// <summary>
    /// How many calls the body made of a function of the standard library, or of a member of one of its classes, that it calls inside an expression
    /// (<see cref="Libraries"/>), through the binding or straight to the library. A typed form compiled code calls, or what it reads of a Variant's cell
    /// in place of a call, is not one.
    /// </summary>
    public long LibraryCallsMade => Interlocked.Read(ref _libraryCallsMade);

    internal void CountLibraryCall() => Interlocked.Increment(ref _libraryCallsMade);

    private long _nativeCallsMade;

    /// <summary>
    /// How many calls of a procedure declared with <c>Declare</c> the body made itself, in the process that runs the program
    /// (<see cref="CompiledActivation.CallNative"/>). One the interpreter made is not counted.
    /// </summary>
    public long NativeCallsMade => Interlocked.Read(ref _nativeCallsMade);

    internal void CountNativeCall() => Interlocked.Increment(ref _nativeCallsMade);

    /// <summary>
    /// The calls of procedures declared with <c>Declare</c> the body makes itself, by the number its steps know each by (<see cref="NativeCallStep"/>).
    /// </summary>
    public IReadOnlyList<CompiledNativeCall> Natives { get; init; } = [];

    // each of Natives as a session found it: the function, and what its calls are given and given back in (NativeSite); none until its first call. While the
    // function of one runs, its place holds the site kept for a call made meanwhile, or none.
    internal NativeSite?[] NativeSites => _nativeSites ??= new NativeSite?[Natives.Count];

    private NativeSite?[]? _nativeSites;

    /// <summary>The typed entry of the body: its compiled activation, then each parameter. Set once the body's type is created.</summary>
    public System.Reflection.MethodInfo? Entry { get; init; }

    /// <summary>
    /// The slots its activations hold in cells, by the number compiled code knows each cell by (<see cref="ProcedureAnalysis.CellSlots"/>): each parameter
    /// passed by reference, and each parameter or variable the body passes by reference.
    /// </summary>
    public IReadOnlyList<int> CellSlots { get; init; } = [];

    /// <summary>
    /// The slots of its <c>String</c> parameters and variables of variable length (<see cref="ProcedureAnalysis.TextSlots"/>), in order: an activation
    /// without a frame holds the cell of each, by its number here (<see cref="CompiledActivation.StringCellOf"/>).
    /// </summary>
    public int[] TextSlots { get; init; } = [];

    /// <summary>
    /// The slots of its object parameters and variables, but <c>Me</c> (<see cref="ProcedureAnalysis.HeldObjectSlots"/>), in order: an activation without a
    /// frame holds the cell of each, by its number here (<see cref="CompiledActivation.ObjectCellOf"/>).
    /// </summary>
    public int[] ObjectSlots { get; init; } = [];

    /// <summary>
    /// The slots of its record and array parameters (<see cref="ProcedureAnalysis.AliasSlots"/>), in order: an activation without a frame holds the cell of
    /// the caller's variable each is a second name for, by its number here (<see cref="CompiledActivation.TakeAlias"/>).
    /// </summary>
    public int[] AliasSlots { get; init; } = [];

    /// <summary>
    /// Whether the body is of a function that returns an object (<see cref="ProcedureAnalysis.ResultIsObject"/>): an activation without a frame holds its
    /// result in a cell of its own.
    /// </summary>
    public bool ResultIsObject { get; init; }

    /// <summary>
    /// Whether the body is of a function that returns a <c>String</c> of variable length (<see cref="ProcedureAnalysis.ResultIsText"/>): an activation
    /// without a frame holds the text it was last assigned.
    /// </summary>
    public bool ResultIsText { get; init; }

    /// <summary>
    /// Whether the body cannot tell a parameter passed by reference that is a second name for an element of an array from one that is a cell holding a
    /// copy of it (<see cref="ProcedureAnalysis.CopyIsEnough"/>): a caller gives it the copy.
    /// </summary>
    public bool CopyIsEnough { get; init; }

    /// <summary>
    /// Whether the body is of a function that returns a <c>Variant</c> (<see cref="ProcedureAnalysis.ResultIsVariant"/>): an activation without a frame
    /// holds the payload it was last assigned, of its own subtype.
    /// </summary>
    public bool ResultIsVariant { get; init; }

    /// <summary>
    /// Whether an activation of the body holds in its frame what compiled code does not (<see cref="ProcedureAnalysis.NeedsFrame"/>): it is called through
    /// the invoker, which makes the frame, and never directly without one.
    /// </summary>
    public bool NeedsFrame { get; init; }

    /// <summary>
    /// Whether the body is of a member of a class that a call compiled code makes of it on an object enters without a frame
    /// (<see cref="ProcedureAnalysis.EntersWithoutFrame"/>).
    /// </summary>
    public bool EntersWithoutFrame { get; init; }

    /// <summary>
    /// The slot of <c>Me</c>, when the body is of a member of a class; <c>-1</c> otherwise.
    /// </summary>
    public int MeSlot { get; init; } = -1;

    /// <summary>
    /// The functions of the standard library the body calls inside an expression, by the number its nodes know each by (<see cref="LibraryCallNode"/>).
    /// </summary>
    public IReadOnlyList<CompiledLibraryCall> Libraries { get; init; } = [];

    /// <summary>
    /// The fields compiled code reaches, by the number it knows each by (<see cref="ProcedureAnalysis.Fields"/>).
    /// </summary>
    public IReadOnlyList<CompiledField> Fields { get; init; } = [];

    /// <summary>
    /// Where the fields of <c>Me</c> the body reaches are in the fields the object an activation of it was last on holds (<see cref="FieldIndices"/>):
    /// the same for every object of its class laid out at the same version, found again for an object that holds another list.
    /// </summary>
    internal FieldIndices? ObjectFieldIndices { get; set; }

    /// <summary>
    /// The cells of the fields of the session the body found last: those of the storage an activation of it last ran in, for as long as
    /// what it binds is what it bound then: a variable's cell is the one it was until anything is allocated, freed or rebound
    /// (<c>SessionStorage.Generation</c>).
    /// </summary>
    internal SessionFieldCells? SessionFields { get; set; }

    /// <summary>The <c>Select Case</c> statements of a scalar selector, by the number compiled code knows each by.</summary>
    public IReadOnlyList<CompiledSelect> Selects { get; init; } = [];

    /// <summary>
    /// The loops of the body the interpreter runs whole, each by the offsets of its first and its last instruction
    /// (<see cref="ProcedureAnalysis.InterpretedLoops"/>).
    /// </summary>
    public (int First, int Last)[] InterpretedLoops { get; init; } = [];

    /// <summary>
    /// The loop of <see cref="InterpretedLoops"/> that holds the instruction at <paramref name="pc"/>; <see langword="null"/> when none does.
    /// </summary>
    /// <param name="pc">The offset of the instruction.</param>
    internal (int First, int Last)? InterpretedLoopAt(int pc)
    {
        foreach (var loop in InterpretedLoops)
        {
            if (pc >= loop.First && pc <= loop.Last)
            {
                return loop;
            }
        }

        return null;
    }

    /// <summary>
    /// The classes the body's <c>TypeOf</c> expressions test against, by the number compiled code knows each by (<see cref="ProcedureAnalysis.Classes"/>).
    /// </summary>
    public IReadOnlyList<VBClassModuleSymbol> Classes { get; init; } = [];

    /// <summary>
    /// The <c>New</c> expressions whose objects the body makes, by the number compiled code knows each by (<see cref="ProcedureAnalysis.News"/>).
    /// </summary>
    public IReadOnlyList<LanguageCore.Binding.BoundNew> News { get; init; } = [];

    /// <summary>
    /// The public variables of objects the body reads, by the number compiled code knows each by (<see cref="ProcedureAnalysis.MemberFields"/>).
    /// </summary>
    public IReadOnlyList<CompiledMemberField> MemberFields { get; init; } = [];

    /// <summary>
    /// Where each integral operation of the body is written, by the number compiled code knows it by (<see cref="ProcedureAnalysis.ArithmeticSites"/>).
    /// </summary>
    public IReadOnlyList<SDK.Model.Source.SourceLocation> ArithmeticSites { get; init; } = [];

    /// <summary>
    /// The constant patterns of the body's <c>Like</c> operations, by the number compiled code knows each by (<see cref="ProcedureAnalysis.LikePatterns"/>).
    /// </summary>
    internal IReadOnlyList<Semantics.Operators.Relational.LikePattern> LikePatterns { get; init; } = [];

    /// <summary>
    /// The safepoint the next activation of the body is handed to the interpreter at, under the random walk-back: how many safepoints it passes first -
    /// under that mode every instruction boundary is one. It is chosen from the body's name, how many activations of it came before, and the seed
    /// (<see cref="CompiledExecution.WalkBackSeed"/>), so that a run can be replayed whatever else runs beside it; and from 1 to 3,969 (a 5-bit count
    /// times a power of two up to 128), so that the late iterations of a loop are reached as well as the first.
    /// </summary>
    internal int NextRandomSafepoint()
    {
        var hash = 2166136261u;
        foreach (var character in Name)
        {
            hash = (hash ^ character) * 16777619u;
        }

        hash = (hash ^ (uint)CompiledExecution.WalkBackSeed) * 16777619u;
        hash = (hash ^ (uint)Interlocked.Increment(ref _activations)) * 2654435761u;
        return 1 + (int)((hash >> 27) << (int)((hash >> 8) % 8));
    }

    private int _failedAccesses;

    /// <summary>
    /// The access of its frame the next activation of the body fails, under the random failed accesses (<see cref="CompiledExecution.FailsReloadsAtRandom"/>):
    /// how many it makes first. Chosen as <see cref="NextRandomSafepoint"/> is, with a hash of its own, and from 1 to 121 (a 4-bit count times a power of two
    /// up to 8): an activation that steps few instructions makes few.
    /// </summary>
    internal int NextRandomFailedAccess()
    {
        var hash = 2166136261u ^ 0x5bd1e995u;
        foreach (var character in Name)
        {
            hash = (hash ^ character) * 16777619u;
        }

        hash = (hash ^ (uint)CompiledExecution.WalkBackSeed) * 16777619u;
        hash = (hash ^ (uint)Interlocked.Increment(ref _failedAccesses)) * 2654435761u;
        return 1 + (int)((hash >> 28) << (int)((hash >> 8) % 4));
    }

    /// <summary>How many times an activation of the body was handed to the interpreter.</summary>
    public long WalkBacks => Interlocked.Read(ref _walkedBack);

    /// <summary>
    /// Where the statement is that an activation of the body was last handed to the interpreter at: the one that failed or declined, or a back edge where the
    /// program was to stop, or the first when a parameter's cell held no payload. <see langword="null"/> before any was.
    /// </summary>
    public SDK.Model.Source.SourceLocation? LastWalkedBackAt { get; private set; }

    internal void WalkedBack(SDK.Model.Source.SourceLocation? at)
    {
        LastWalkedBackAt = at;
        _ = Interlocked.Increment(ref _walkedBack);
    }

    private long _recovered;

    /// <summary>
    /// How many times an activation of the body had the interpreter run one instruction, or a loop it runs whole, and went on compiled: an error its handler
    /// caught, a <c>Resume</c>, an <c>On...GoTo</c> (<see cref="CompiledActivation.Recover"/>). An error its <c>On Error Resume Next</c> was given where
    /// compiled code is counts too (<see cref="CompiledActivation.TryResumeNext"/>).
    /// </summary>
    public long Recoveries => Interlocked.Read(ref _recovered);

    internal void CountRecovered() => Interlocked.Increment(ref _recovered);

    private long _raised;

    /// <summary>
    /// How many errors an operation compiled code evaluated found and gave to the interpreter, which did not evaluate the instruction again to find them
    /// (<see cref="CompiledActivation.RaiseArithmetic"/>).
    /// </summary>
    public long RaisedErrors => Interlocked.Read(ref _raised);

    internal void CountRaised() => Interlocked.Increment(ref _raised);

    private readonly TaskCompletionSource _looked = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Completes when an activation of the body first looks whether the program is to stop, at a back edge of a loop
    /// (<see cref="CompiledActivation.ShouldWalkBack"/>): what is asked of it after that - a breakpoint, a pause - is seen at its next look.
    /// </summary>
    public Task Looked => _looked.Task;

    internal void NoteLook()
    {
        if (!_looked.Task.IsCompleted)
        {
            _ = _looked.TrySetResult();
        }
    }
}

/// <summary>
/// A <c>For</c> loop of a compiled body.
/// </summary>
/// <param name="Opener">The offset of its opener, which its state is stashed by.</param>
/// <param name="Past">The offset right past the loop.</param>
/// <param name="Counter">The variable it counts with.</param>
/// <param name="Control">The counter's expression.</param>
/// <param name="Kind">The kind it counts in, the counter's.</param>
internal sealed record class CompiledForLoop(int Opener, int Past, Symbol Counter, ExpressionNode Control, ScalarKind Kind);

/// <summary>
/// A <c>Select Case</c> of a scalar selector or of a <c>String</c> one, of a compiled body (MS-VBAL §5.4.2.10).
/// </summary>
/// <param name="Opener">The offset of its <c>Select</c>, which its selector is stashed by.</param>
/// <param name="End">The offset right past its block.</param>
/// <param name="Kind">The kind of a scalar selector; <c>default</c> for a String one, which is compared as text.</param>
/// <param name="IsText">Whether its selector is a String of variable length, which the frame holds as the interpreter stashes it, a value.</param>
internal sealed record class CompiledSelect(int Opener, int End, ScalarKind Kind, bool IsText = false);
