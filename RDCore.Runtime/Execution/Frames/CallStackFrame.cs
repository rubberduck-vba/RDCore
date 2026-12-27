using RDCore.Runtime.Execution;
using RDCore.Runtime.LanguageCore.Instructions;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Semantics;
using RDCore.Runtime.LanguageCore.Binding;
using RDCore.Runtime.Semantics.Operators;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Runtime.Execution.Frames;

/// <summary>
/// Represents a single <em>call stack</em> frame — the activation record of one procedure call. Every
/// locally-scoped <see cref="Symbol"/> the procedure declares (its parameters and its <c>Dim</c>
/// locals alike, MS-VBAL drawing no distinction between the two for name-resolution purposes) is
/// <see cref="Push"/>ed here and reserved storage through the same <see cref="ISessionStorage"/> the
/// session's module/global symbols use — this is what makes the frame's members addressable, not just
/// held in a private lookup, and what lets <see cref="ReleaseAll"/> free them all in one pass when the
/// frame is popped.
/// </summary>
public sealed record class CallStackFrame(SyntaxNodeId NodeId, StaticSymbol StaticSymbol, ImmutableArray<VBTypedValue> Inputs, ISessionStorage Storage, ModuleDirectives Directives = default) : ICallStackFrame
{
    // made when the activation first needs one: most activations have no ByRef alias, no block, no loop and no GoSub, and one that has
    // none does not hash a symbol's identity to find out - and, laid out, no variable without a slot and no variable that was given an address.
    private SymbolAddressTable? _addresses;
    private HashSet<SemanticId>? _declared;

    // what a block keeps by its opener: a With's target, and for a record a variable holds the block of memory the record is in and the arrays its expression
    // subscripts (LocksArray); a Select Case's value.
    private readonly record struct BlockEntry(VBTypedValue Target, object? Block, ImmutableArray<VBArrayValue> Arrays);

    // what few activations have - a ByRef alias by address, a block, a loop, a GoSub, a variable declared at a stop - is kept apart, made when it is first
    // needed: an activation that has none is that much smaller, and most calls make one that has none.
    private sealed class Occasional
    {
        public Dictionary<SemanticId, MemoryAddress>? ByRefAliases;
        public Dictionary<SemanticId, VBType>? ReferencedTypes;
        public Dictionary<int, BlockEntry>? BlockState;
        public Dictionary<int, ScalarPayload>? SelectorPayloads;
        public Dictionary<int, ForLoopState>? ForLoopState;
        public Dictionary<int, ForEachState>? ForEachState;
        public Stack<int>? GoSubReturns;
        public Dictionary<int, (int? End, ValueBindingHandle Cell)>? BlockHolders;
        public Dictionary<int, ValueBindingHandle>? SourceHolders;
        public List<Symbol>? DeclaredAtAStop;
        public List<Symbol>? EditedLocals;
        public List<Symbol>? RetiredLocals;
        public List<IBindingHandle>? RetiredCells;
        public List<MemoryAddress>? RetiredAddresses;
        public Dictionary<SemanticId, MemoryAddress>? ReferenceVariants;
    }

    private Occasional? _occasional;

    private Occasional Occasionally => _occasional ??= new();

    /// <inheritdoc/>
    public int Pc { get; set; }

    /// <summary>
    /// The procedure this is an activation of, with the module that declares it; <see cref="ICallStackFrame.StaticSymbol"/> has only its name and type.
    /// </summary>
    public VBTypeMemberSymbol? Procedure { get; set; }

    /// <summary>
    /// The body this activation runs: what <see cref="Pc"/> is an offset into. Not replaced by loading the module again, which is for the calls made after it - an
    /// activation goes on with the code it started with, unless it is moved into the edited body while the program waits (<see cref="TryRebase"/>).
    /// </summary>
    public InstructionList? Body { get; set; }

    /// <summary>
    /// Where the activation stands in its body: while a procedure it called runs, the call expression it is suspended at (<see cref="EnterCall"/>);
    /// otherwise the location of the instruction at <see cref="Pc"/>, the statement it runs. <see langword="null"/> when <see cref="Pc"/> is past the end of
    /// the body, and for an activation that has none.
    /// </summary>
    /// <remarks>
    /// The call counts only while the activation stands at the instruction that made it, and only if the call lies in that instruction's statement.
    /// Anywhere else (an instruction it went on to, a body an edit moved it into, a statement typed while the program waited), the activation is located
    /// at the statement.
    /// </remarks>
    public SourceLocation? CurrentLocation
    {
        get
        {
            var pc = LetsGoBefore ?? Pc;
            if (Body is not { } body || pc < 0 || pc >= body.Items.Length)
            {
                return null;
            }

            var statement = BreakpointTable.LocationOf(body.Items[pc]);
            return _call is { } call && _callPc == pc && statement is { } at && call.Uri == at.Uri
                && call.Range.Start >= at.Range.Start && call.Range.Start <= at.Range.End
                    ? call
                    : statement;
        }
    }

    /// <summary>
    /// The instruction compiled code is about to run, while it lets go of what the statement at <see cref="Pc"/>, which is over, held: the activation is
    /// located there (<see cref="CurrentLocation"/>), as the interpreter's is, which lets go of it before that instruction. <see cref="Pc"/> stays at the
    /// statement, which an edit made meanwhile moves the activation from (<see cref="ApplyPendingRebase"/>).
    /// </summary>
    internal int? LetsGoBefore { get; set; }

    // the call expression the activation is suspended at, and the instruction it made the call at (EnterCall).
    private SourceLocation? _call;
    private int _callPc = -1;

    /// <summary>
    /// The activation makes the call at <paramref name="call"/>, from the instruction at <see cref="Pc"/>: it is located there while the callee runs
    /// (<see cref="CurrentLocation"/>).
    /// </summary>
    /// <param name="call">Where the call expression is; <see langword="null"/> for a call that is written nowhere, which is located by its statement.</param>
    /// <returns>The call the activation was making before, which <see cref="LeaveCall"/> gives back when this one returns.</returns>
    public (SourceLocation? Call, int Pc) EnterCall(SourceLocation? call)
    {
        var before = (_call, _callPc);
        (_call, _callPc) = (call, Pc);
        return before;
    }

    /// <summary>
    /// The call <see cref="EnterCall"/> recorded has returned: the activation is again making the call it was making before, if any.
    /// </summary>
    /// <param name="before">What <see cref="EnterCall"/> returned.</param>
    public void LeaveCall((SourceLocation? Call, int Pc) before) => (_call, _callPc) = before;

    /// <summary>
    /// The offset the program waited before, and is resumed at: a breakpoint there is not waited at again, once.
    /// </summary>
    public int WaitedAt { get; set; } = -1;

    /// <summary>
    /// What compiled code had evaluated of the instruction at <see cref="Pc"/> when it handed the activation to the interpreter in the middle of it: the
    /// interpreter runs that instruction with them, and no other.
    /// </summary>
    internal KnownOperands? Known { get; private set; }

    /// <summary>
    /// Gives the activation what compiled code had evaluated of the instruction at <see cref="Pc"/>.
    /// </summary>
    /// <param name="known">What compiled code had evaluated.</param>
    internal void Know(KnownOperands known)
    {
        Forget();
        Known = known;
        KnownOperands.Count(held: true);
    }

    /// <summary>
    /// Lets go of what compiled code had evaluated of an instruction: the interpreter is past it.
    /// </summary>
    internal void Forget()
    {
        if (Known is not null)
        {
            Known = null;
            _knowsHoistsOnly = false;
            KnownOperands.Count(held: false);
        }
    }

    // whether what the activation knows is only what Hoist knew, which Unhoist lets go of.
    private bool _knowsHoistsOnly;

    /// <summary>
    /// Knows what a call among the arguments of a call the interpreter makes returned, made ahead of the rest of the argument it is written in
    /// (<see cref="KnownOperands.Hoist"/>), until <see cref="Unhoist"/>.
    /// </summary>
    /// <param name="call">The call expression.</param>
    /// <param name="value">What it returned; <see langword="null"/> when only <paramref name="extended"/> is known.</param>
    /// <param name="extended">The 80 bits of an extended intermediate, <paramref name="value"/> being what it is stored as.</param>
    internal void Hoist(SyntaxNode call, VBTypedValue? value, WideValue? extended = null)
    {
        if (Known is null)
        {
            Know(KnownOperands.None());
            _knowsHoistsOnly = true;
        }

        Known!.Hoist(call, value, extended);
    }

    /// <summary>
    /// Lets go of what <see cref="Hoist"/> knew of <paramref name="call"/>.
    /// </summary>
    /// <param name="call">The call expression.</param>
    internal void Unhoist(SyntaxNode call)
    {
        if (Known?.Unhoist(call) is true && _knowsHoistsOnly)
        {
            Forget();
        }
    }

    private bool _moved;

    /// <summary>
    /// Moves the program counter to <paramref name="offset"/> of the <see cref="Body"/> while the activation waits at a stop, so that it goes on from there and
    /// not from where it stopped (<c>Set Next Statement</c>).
    /// </summary>
    /// <param name="offset">An offset of the body, or its length for the end of the procedure.</param>
    public void MoveTo(int offset)
    {
        Pc = offset;
        _moved = true;
    }

    /// <summary>
    /// Whether the program counter was moved while the activation waited, which forgets it: the instruction it stopped at is then not the one to go on after.
    /// </summary>
    public bool TakeMove()
    {
        var moved = _moved;
        _moved = false;
        return moved;
    }

    /// <summary>
    /// Whether the activation waits after the instruction at <see cref="Pc"/>, which has run - a <c>Stop</c>, a failed <c>Debug.Assert</c> - and goes on
    /// from the one after it; and not before it, as at a breakpoint or a step.
    /// </summary>
    public bool WaitsAfterPc { get; internal set; }

    /// <summary>
    /// Whether the activation waits at an error the instruction at <see cref="Pc"/> raised, under a debugger that asked to see errors: when it goes on, the
    /// error is caught by its handler, or ends the program, from that instruction.
    /// </summary>
    public bool WaitsAtAnError { get; internal set; }

    /// <summary>
    /// Whether the error the activation waits at (<see cref="WaitsAtAnError"/>) has a handler on the call stack to catch it when the program goes on. One
    /// that has none is not given to the program: it goes on by running the statement that raised it again, as it now is (MS-VBA, measured in Excel).
    /// </summary>
    public bool WaitsAtAHandledError { get; internal set; }

    /// <summary>
    /// Whether the activation runs compiled code: it keeps its variables, and the state of its loops, in compiled code's own locals, and its frame has them
    /// only when it is handed to the interpreter - or, under a debugger, as they were when it made the call it is in the middle of. <see cref="Pc"/> is then
    /// the call's.
    /// </summary>
    public bool RunsCompiled { get; internal set; }

    /// <summary>
    /// Why the activation can't go on in <paramref name="body"/>, the edited body of its procedure, from where it is in <see cref="Body"/>; none when it can.
    /// </summary>
    /// <param name="body">The procedure's body, as it was edited.</param>
    /// <param name="alignment">The instructions of <see cref="Body"/> that <paramref name="body"/> has as they were.</param>
    /// <param name="waits">
    /// Whether this is the activation the program waits in. Any other is in the middle of the call the instruction at its <see cref="Pc"/> makes.
    /// </param>
    public FrameRebaseRefusal? WhyNotRebased(InstructionList body, InstructionAlignment alignment, bool waits)
        => Rebased(body, alignment, waits, out _);

    /// <summary>
    /// Goes on in <paramref name="body"/>, the edited body of its procedure, from where the activation is in <see cref="Body"/>: its program counter, and
    /// what it holds of the blocks, the loops, the <c>GoSub</c>s and the error handler it is in, are moved to where they now are.
    /// </summary>
    /// <param name="body">The procedure's body, as it was edited.</param>
    /// <param name="alignment">The instructions of <see cref="Body"/> that <paramref name="body"/> has as they were.</param>
    /// <param name="waits">Whether this is the activation the program waits in.</param>
    /// <returns>Whether it goes on in <paramref name="body"/>; when not, nothing of it was moved (<see cref="WhyNotRebased"/>).</returns>
    /// <remarks>
    /// Its variables are where they were: the edited body names them by the same identities, in the same slots, as long as the procedure's locals are
    /// the ones it had.
    /// </remarks>
    public bool TryRebase(InstructionList body, InstructionAlignment alignment, bool waits)
    {
        // a rebase that is refused has no rebasing: the refusal returned is not null, and the rebasing is.
        if (Rebased(body, alignment, waits, out var rebased) is not null || rebased is null)
        {
            return false;
        }

        // an activation that only unwinds runs none of its code again: it unwinds from where it is, and lets go of what its blocks hold as it does.
        if (rebased.Unwinds)
        {
            return true;
        }

        // an activation whose body, edited, has every instruction it had at the offset it had is given it, and nothing of it moves: what it keeps by offset
        // is where it was. What the instructions bind to is bound again as they are made. An edit pending for when its call returns is undone by this one,
        // which is aligned with the body it runs.
        if (rebased.Stays)
        {
            (Body, _pendingRebase) = (body, null);
            return true;
        }

        // an activation running compiled code is moved when its call returns, and its variables and its loops are in its frame (ApplyPendingRebase). An
        // edit pending from an earlier wait is replaced by this one, which is aligned with the same body.
        if (rebased.Deferred)
        {
            _pendingRebase = (body, alignment, Pc, rebased.ErrorHandler);
            return true;
        }

        (Body, Pc, WaitedAt, ErrorHandler, _pendingRebase) = (body, rebased.Pc, rebased.WaitedAt, rebased.ErrorHandler, null);
        _moved = rebased.Moved;
        if (_occasional is { } occasional)
        {
            occasional.BlockState = Rekeyed(occasional.BlockState, rebased.Offsets);
            occasional.SelectorPayloads = Rekeyed(occasional.SelectorPayloads, rebased.Offsets);
            occasional.ForLoopState = Rekeyed(occasional.ForLoopState, rebased.Offsets);
            occasional.ForEachState = Rekeyed(occasional.ForEachState, rebased.Offsets);
            MoveHolders(occasional, body, (opener, _) => rebased.Offsets.TryGetValue(opener, out var to) ? to : null);

            if (occasional.GoSubReturns is { } returns)
            {
                // a stack enumerates from its top, and is pushed from its bottom.
                occasional.GoSubReturns = new Stack<int>(returns.Select(offset => alignment[offset - 1]!.Value + 1).Reverse());
            }
        }

        return true;
    }

    // what a block the activation has left behind kept, and that can't be moved, is let go of.
    private static Dictionary<int, T>? Rekeyed<T>(Dictionary<int, T>? state, IReadOnlyDictionary<int, int> offsets)
        => state?.Where(entry => offsets.ContainsKey(entry.Key)).ToDictionary(entry => offsets[entry.Key], entry => entry.Value);

    // what the blocks hold, kept by the offset of the statement that opened each, goes where those statements went, in body: movedTo is given the offset, and
    // whether the block is a With's, which has no end. A With's target is held until its End With; a For Each's until the loop is over, and the end of its
    // block says whether it still runs (LocksArray). What a For Each made of its collection expression is held until the activation returns. What a block the
    // edit did not keep holds is held apart, and let go of when the activation returns, as a retired local is.
    private static void MoveHolders(Occasional occasional, InstructionList body, Func<int, bool, int?> movedTo)
    {
        void Retire(ValueBindingHandle cell) => (occasional.RetiredCells ??= []).Add(cell);

        if (occasional.BlockHolders is { } holders)
        {
            var moved = new Dictionary<int, (int? End, ValueBindingHandle Cell)>(holders.Count);
            // a With's first: one that stays where it was gives its place to a block that moves to it.
            foreach (var (opener, (end, cell)) in holders.OrderBy(holder => holder.Value.End is not null))
            {
                if (movedTo(opener, end is null) is not { } to)
                {
                    Retire(cell);
                    continue;
                }

                if (moved.TryGetValue(to, out var displaced))
                {
                    Retire(displaced.Cell);
                }

                moved[to] = (end is null ? null : body.Items[to].End, cell);
            }

            occasional.BlockHolders = moved;
        }

        if (occasional.SourceHolders is { } sources)
        {
            var moved = new Dictionary<int, ValueBindingHandle>(sources.Count);
            foreach (var (opener, cell) in sources)
            {
                if (movedTo(opener, false) is { } to)
                {
                    moved[to] = cell;
                }
                else
                {
                    Retire(cell);
                }
            }

            occasional.SourceHolders = moved;
        }
    }

    private sealed record class Rebasing(int Pc, bool Moved, int WaitedAt, ErrorHandlerState ErrorHandler, IReadOnlyDictionary<int, int> Offsets)
    {
        // the activation goes on in no body of its own: it only unwinds.
        public bool Unwinds { get; init; }

        // nothing of the activation is moved: its body, edited, is the one it runs.
        public bool Stays { get; init; }

        // the activation runs compiled code, and is moved when the call it is in the middle of returns.
        public bool Deferred { get; init; }
    }

    // the edited body an activation running compiled code goes on in once its call returns, how it aligns with the body it runs, and the call.
    private (InstructionList Body, InstructionAlignment Alignment, int Call, ErrorHandlerState Handler)? _pendingRebase;

    /// <summary>
    /// Whether the activation, running compiled code, is to go on in an edited body once the call it is in the middle of returns
    /// (<see cref="ApplyPendingRebase"/>): an edit made while the program waited in the callee.
    /// </summary>
    public bool HasPendingRebase => _pendingRebase is not null;

    /// <summary>
    /// Moves the activation into the edited body it is to go on in (<see cref="HasPendingRebase"/>), once compiled code has written its variables and the
    /// state of its loops into its frame: <see cref="Pc"/> is the instruction after its call in that body - or, when the call did not return, the call
    /// itself, where the error it raised is given to its handler.
    /// </summary>
    /// <param name="atTheCall">Whether the call did not return.</param>
    /// <returns>Whether there was an edited body to move into.</returns>
    public bool ApplyPendingRebase(bool atTheCall)
    {
        if (_pendingRebase is not var (body, alignment, call, handler))
        {
            return false;
        }

        // the call, the loops around it, the handler and each GoSub it is in are as they were: TryRebase found it so.
        var kept = alignment[call]!.Value;
        (Body, Pc, ErrorHandler, _pendingRebase) = (body, atTheCall ? kept : kept + 1, handler, null);
        if (_occasional is { } occasional)
        {
            if (occasional.ForLoopState is { } loops)
            {
                occasional.ForLoopState = loops.Where(loop => alignment[loop.Key] is not null).ToDictionary(loop => alignment[loop.Key]!.Value, loop => loop.Value);
            }

            occasional.ForEachState = occasional.ForEachState?.Where(loop => alignment[loop.Key] is not null).ToDictionary(loop => alignment[loop.Key]!.Value, loop => loop.Value);
            // a With's stays where it was.
            MoveHolders(occasional, body, (opener, isWith) => isWith ? opener : alignment[opener]);

            if (occasional.GoSubReturns is { } returns)
            {
                // a stack enumerates from its top, and is pushed from its bottom.
                occasional.GoSubReturns = new Stack<int>(returns.Select(offset => alignment[offset - 1]!.Value + 1).Reverse());
            }
        }

        return true;
    }

    // an activation running compiled code, in the middle of a call: the call, and the For loops around it, are kept, for certain, and around it still - no
    // loop of the edited body is around it that was not - so that its loops' state, which compiled code writes into the frame when the call returns, is of
    // the loops it is in. Its If, Do and While blocks hold no state in its frame, and compiled code has no With; its handler and its GoSub Resumption List are
    // in its frame, and are moved as an interpreted activation's are (ApplyPendingRebase). Its variables are its layout's, as any frame's.
    private FrameRebaseRefusal? CompiledRebased(InstructionList before, InstructionList body, InstructionAlignment alignment, [NotNullWhen(false)] out Rebasing? rebased)
    {
        rebased = null;
        if (!alignment.IsCertain(Pc))
        {
            return FrameRebaseRefusal.Uncertain;
        }

        if (alignment[Pc] is not { } call)
        {
            return FrameRebaseRefusal.CallChanged;
        }

        static bool Opens(Instruction instruction) => instruction.Kind is InstructionKind.ForOpener or InstructionKind.ForEachOpener;
        static bool Encloses(Instruction opener, int offset) => opener.Offset <= offset && opener.End is { } end && offset < end;
        var around = new HashSet<int>();
        foreach (var opener in before.Items.Where(item => Opens(item) && Encloses(item, Pc)))
        {
            if (!alignment.IsCertain(opener.Offset))
            {
                return FrameRebaseRefusal.Uncertain;
            }

            if (alignment[opener.Offset] is not { } kept || !Encloses(body.Items[kept], call))
            {
                return FrameRebaseRefusal.BlockChanged;
            }

            _ = around.Add(kept);
        }

        if (body.Items.Any(item => Opens(item) && Encloses(item, call) && !around.Contains(item.Offset)))
        {
            return FrameRebaseRefusal.BlockChanged;
        }

        // the handler and the GoSub Resumption List compiled code keeps in the frame are moved as an interpreted activation's are.
        if (RebasedGoSubReturns(alignment) is { } goSubRefusal)
        {
            return goSubRefusal;
        }

        if (RebasedHandler(before, body, alignment, ErrorHandler, out var handler) is { } handlerRefusal)
        {
            return handlerRefusal;
        }

        rebased = new Rebasing(Pc, false, WaitedAt, handler, new Dictionary<int, int>()) { Deferred = true };
        return null;
    }

    // the handler of an On Error GoTo is its label, as it was named or where it was; where an error being handled was raised is where its Resume goes back
    // to. Both must be in the edited body.
    private static FrameRebaseRefusal? RebasedHandler(InstructionList before, InstructionList body, InstructionAlignment alignment, ErrorHandlerState handler,
        out ErrorHandlerState rebased)
    {
        rebased = handler;
        int? Handler(int? offset)
            => offset is not { } target ? null
                : before.LabelAt(target) is { } label && body.TryGetLabelOffset(label, out var named) ? named
                : alignment[target];
        if ((handler.HandlerTarget is not null && Handler(handler.HandlerTarget) is null) || (handler.HandlerEntry is not null && Handler(handler.HandlerEntry) is null))
        {
            return FrameRebaseRefusal.HandlerChanged;
        }

        if (handler.IsHandling && handler.FaultStatementOffset is { } fault)
        {
            if (!alignment.IsCertain(fault))
            {
                return FrameRebaseRefusal.Uncertain;
            }

            if (alignment[fault] is null)
            {
                return FrameRebaseRefusal.HandlerChanged;
            }
        }

        rebased = handler with
        {
            HandlerTarget = Handler(handler.HandlerTarget),
            HandlerEntry = Handler(handler.HandlerEntry),
            FaultStatementOffset = handler.FaultStatementOffset is { } raisedAt ? alignment[raisedAt] : null,
        };
        return null;
    }

    // a GoSub returns to the instruction after it, which is after the GoSub as it now is: each GoSub the activation is in must be in the edited body.
    private FrameRebaseRefusal? RebasedGoSubReturns(InstructionAlignment alignment)
    {
        foreach (var offset in _occasional?.GoSubReturns ?? (IEnumerable<int>)[])
        {
            if (!alignment.IsCertain(offset - 1))
            {
                return FrameRebaseRefusal.Uncertain;
            }

            if (alignment[offset - 1] is null)
            {
                return FrameRebaseRefusal.BlockChanged;
            }
        }

        return null;
    }

    private FrameRebaseRefusal? Rebased(InstructionList body, InstructionAlignment alignment, bool waits, [NotNullWhen(false)] out Rebasing? rebased)
    {
        rebased = null;
        if (Body is not { } before)
        {
            return FrameRebaseRefusal.CallChanged;
        }

        // one that waits at an error it has no handler for, and that a caller's handler catches, is unwound by it when the program goes on: nothing of its
        // code runs again, whatever was edited of it.
        if (waits && WaitsAtAnError && WaitsAtAHandledError && !_moved && ErrorHandler.Mode is ErrorHandlingMode.Disabled)
        {
            rebased = new Rebasing(Pc, false, WaitedAt, ErrorHandler, new Dictionary<int, int>()) { Unwinds = true };
            return null;
        }

        // an activation running compiled code has its variables and its loops in compiled code's locals, which nothing here can move while its call runs:
        // it stays where it is when its edited body has the same instructions at the same offsets, and is moved when its call returns otherwise. Either
        // way it is handed to the interpreter as soon as its call returns: the same instructions can bind differently once the module is defined again - a
        // callee's header edited - and it goes on in the edited body from the next instruction (CompiledActivation.WantsInterpreterAfterCall).
        if (RunsCompiled)
        {
            // in the middle of a call a condition or the header of a loop makes, it is refused as an interpreted activation is (below).
            if (!waits && Pc < before.Items.Length && before.Items[Pc].Kind is not InstructionKind.Simple)
            {
                return FrameRebaseRefusal.InTheMiddleOfAHeader;
            }

            if (alignment.IsIdentity)
            {
                rebased = new Rebasing(Pc, false, WaitedAt, ErrorHandler, new Dictionary<int, int>()) { Stays = true };
                return null;
            }

            return CompiledRebased(before, body, alignment, out rebased);
        }

        // the activation the program waits in goes on from where it was moved to, or from after the instruction it stopped at, or from the one it waits
        // before - which is the statement that raised an error no handler catches, run again as it now is. One that waits at an error a handler catches is
        // given the error when it goes on, at the statement that raised it, which must be as it was. Any other goes on from the call it is in the middle of,
        // which must be as it was - and a call made by a statement, not by a condition or the header of a loop, which go on by their own offsets. Each is
        // moved only to where every longest common subsequence of the edit places it.
        int pc;
        var moved = false;
        if (waits && WaitsAtAnError && (_moved || !WaitsAtAHandledError))
        {
            if (alignment.Before(Pc) is not { } next)
            {
                return FrameRebaseRefusal.Uncertain;
            }

            (pc, moved) = (next, _moved);
        }
        else if (waits && WaitsAtAnError)
        {
            if (!alignment.IsCertain(Pc))
            {
                return FrameRebaseRefusal.Uncertain;
            }

            if (alignment[Pc] is not { } faulted)
            {
                return FrameRebaseRefusal.FaultChanged;
            }

            pc = faulted;
        }
        else if (waits)
        {
            if ((_moved || !WaitsAfterPc ? alignment.Before(Pc) : alignment.After(Pc)) is not { } next)
            {
                return FrameRebaseRefusal.Uncertain;
            }

            (pc, moved) = (next, true);
        }
        else if (!alignment.IsCertain(Pc))
        {
            return FrameRebaseRefusal.Uncertain;
        }
        else if (alignment[Pc] is not { } call)
        {
            return FrameRebaseRefusal.CallChanged;
        }
        else if (before.Items[Pc].Kind is not InstructionKind.Simple)
        {
            return FrameRebaseRefusal.InTheMiddleOfAHeader;
        }
        else
        {
            pc = call;
        }

        var handler = ErrorHandler;

        // an error is being handled when an On Error GoTo caught it: its Resume goes back to the statement that raised it. One On Error Resume Next went on
        // past is gone by.
        var handling = handler.IsHandling;

        // where the activation goes on from, and may go back to: where it is, where each GoSub it is in returns to, and the statement a Resume goes back to.
        var returns = _occasional?.GoSubReturns?.ToList() ?? [];
        List<int> positions = [Pc, .. returns, .. handling && handler.FaultStatementOffset is { } resumed ? [resumed] : Array.Empty<int>()];

        // what is kept by the offset of the block it is of - a With's target, a Select's value, a loop's state, what a block holds - is of a block whose
        // opening is as it was, while the activation is in it. What a block it has left behind keeps is of no use to it, and goes when it can't be moved.
        var offsets = new Dictionary<int, int>();
        if (_occasional is { } occasional)
        {
            bool IsIn(int opener) => before.Items[opener].End is not { } end || positions.Any(position => position >= opener && position < end);
            IEnumerable<int> openers = [.. occasional.BlockState?.Keys ?? Enumerable.Empty<int>(), .. occasional.SelectorPayloads?.Keys ?? Enumerable.Empty<int>(),
                .. occasional.ForLoopState?.Keys ?? Enumerable.Empty<int>(), .. occasional.ForEachState?.Keys ?? Enumerable.Empty<int>()];
            foreach (var opener in openers.Concat(occasional.BlockHolders?.Keys ?? Enumerable.Empty<int>())
                .Concat(occasional.SourceHolders?.Keys ?? Enumerable.Empty<int>()).Distinct())
            {
                // what a With holds is let go of only at its End With, so it moves with the block, or the edit is refused. What a For Each the activation has
                // left holds is kept until the loop is over or the activation returns: it moves with the block when it can, and is held apart when it cannot
                // (Rebase). A For Each that ended over an array runs no more: its entry moves or goes as that of a block left behind does, and refuses no edit.
                var holds = occasional.BlockHolders?.TryGetValue(opener, out var held) == true && held.End is null;
                if (!holds && (!IsIn(opener) || HasEndedOverAnArray(opener)))
                {
                    if (alignment[opener] is { } left)
                    {
                        offsets[opener] = left;
                    }

                    continue;
                }

                if (!alignment.IsCertain(opener))
                {
                    return FrameRebaseRefusal.Uncertain;
                }

                if (alignment[opener] is not { } kept)
                {
                    return FrameRebaseRefusal.BlockChanged;
                }

                offsets[opener] = kept;
            }

            if (RebasedGoSubReturns(alignment) is { } goSubRefusal)
            {
                return goSubRefusal;
            }
        }

        if (RebasedHandler(before, body, alignment, handler, out handler) is { } handlerRefusal)
        {
            return handlerRefusal;
        }

        var waitedAt = WaitedAt >= 0 && alignment[WaitedAt] is { } waited ? waited : -1;
        rebased = new Rebasing(pc, moved, waitedAt, handler, offsets);
        return null;
    }

    /// <inheritdoc/>
    public VBRuntimeObjectId? Target { get; set; }

    /// <inheritdoc/>
    public ErrorHandlerState ErrorHandler { get; set; } = ErrorHandlerState.Disabled;

    /// <inheritdoc/>
    public VBTypedValue? ReturnValue
    {
        get
        {
            if (_hasResultPayload)
            {
                _returnValue = _resultPayload.Typed();
                _hasResultPayload = false;
            }

            // a result variable at an address is what is bound there, which a POKE writes.
            if (_resultAddress is { } at && _resultType is { } declared && Storage.TryRead(at, out var bound))
            {
                return declared.CreateValue(bound);
            }

            return _returnValue;
        }
        set
        {
            _returnValue = value;
            _hasResultPayload = false;
            if (_resultAddress is { } at && value is not null)
            {
                Storage.TryRebind(at, SymbolAddressTable.FreshBinding(value));
            }
        }
    }

    private VBTypedValue? _returnValue;

    // where the function result variable is, once its address was asked for (TryGetResultAddress).
    private MemoryAddress? _resultAddress;

    // the declared type of the result variable: a Variant's value is of the type it holds, which is not the type the variable is read as.
    private VBType? _resultType;

    /// <summary>
    /// The address of the function result variable (<strong>MS-VBAL §5.3.1</strong>), given the first time it is asked for: what <c>VarPtr</c> of the
    /// function's own name is in its code, one address for the whole activation and none of its locals' (<strong>MS-VBA</strong>, observed in Excel).
    /// The variable is at the address from then on: what is assigned to it is written there, and what is there is what it returns.
    /// </summary>
    /// <param name="size">How many bytes a value of the function's type occupies.</param>
    /// <param name="type">The function's declared type.</param>
    /// <param name="address">The address.</param>
    /// <returns><see langword="false"/> when there is no room for it.</returns>
    internal bool TryGetResultAddress(int size, VBType type, out MemoryAddress address)
    {
        if (_resultAddress is { } known)
        {
            address = known;
            return true;
        }

        if (!Storage.TryAllocate(size, SymbolAddressTable.FreshBinding(ReturnValue ?? VBEmptyValue.Empty), out address))
        {
            return false;
        }

        _resultAddress = address;
        _resultType = type;
        return true;
    }

    // the function result variable of a scalar type assigned on payloads: a value is made of it once, when it is read as one.
    private ScalarPayload _resultPayload;
    private bool _hasResultPayload;

    /// <summary>
    /// Assigns the function result variable a payload of its declared type, which <see cref="ReturnValue"/> is when it is read.
    /// </summary>
    internal void AssignResult(ScalarPayload payload)
    {
        // a result variable at an address is written there.
        if (_resultAddress is not null)
        {
            ReturnValue = payload.Typed();
            return;
        }

        _resultPayload = payload;
        _hasResultPayload = true;
    }

    /// <summary>
    /// The function result variable as a payload, when it holds one: what it was last assigned on payloads, or a value of a scalar type.
    /// </summary>
    internal bool TryReadResult(out ScalarPayload payload)
    {
        if (_hasResultPayload)
        {
            payload = _resultPayload;
            return true;
        }

        payload = default;
        return (_resultAddress is null ? _returnValue : ReturnValue) is { IsIndeterminate: false, Handle: ValueBindingHandle boxed } value
            && ScalarPayload.TryOf(value.TypeInfo, boxed.Value, out payload);
    }

    private ValueBindingHandle? _resultCell;

    /// <summary>
    /// The cell of the function result variable, which holds the objects the result does while the activation runs
    /// (<see cref="ObjectReferences.AssignResult"/>); made when a result that can hold one is first assigned.
    /// </summary>
    public ValueBindingHandle ResultCell => _resultCell ??= BindingKnowledge.NewCell(VBEmptyValue.Empty.RuntimeValue, isKnown: true);

    /// <summary>
    /// Whether the function result was ever assigned a value that can hold an object: whether there is a <see cref="ResultCell"/> to let go of.
    /// </summary>
    public bool HasResultCell => _resultCell is not null;

    /// <summary>
    /// The cell that holds what the block opened at <paramref name="openerOffset"/> holds: a <c>For Each</c>'s enumerator, or the array it reads, which is
    /// held until the loop is over (<see cref="TakeLoopHoldersLeft"/>), started again, or the activation returns, wherever a <c>GoSub</c> or an error
    /// handler takes the program meanwhile, and which the loop runs on while the activation is in its block, or will go back into it
    /// (<see cref="LocksArray"/>); a <c>With</c>'s target, which is held until its <c>End With</c> lets go of it (<see cref="TakeBlockHolder"/>), wherever
    /// the program jumps meanwhile; the object that is a <c>Select Case</c>'s selector, which is held until no <c>Case</c> is left to compare with it. A
    /// <c>For Each</c> over an object keeps its enumerator here even when a jump other than <c>Exit For</c> leaves it, as the loop goes on when the program
    /// comes back.
    /// </summary>
    /// <param name="openerOffset">The offset of the statement that opens the block.</param>
    /// <param name="end">The offset right past the block of a <c>For Each</c> or a <c>Select Case</c>; <see langword="null"/> for a <c>With</c>'s.</param>
    public ValueBindingHandle BlockHolder(int openerOffset, int? end)
    {
        var holders = Occasionally.BlockHolders ??= [];
        if (!holders.TryGetValue(openerOffset, out var holder))
        {
            holder = (end, BindingKnowledge.NewCell(VBEmptyValue.Empty.RuntimeValue, isKnown: true));
            holders[openerOffset] = holder;
        }

        return holder.Cell;
    }

    /// <summary>
    /// Gives the <c>With</c> block opened at <paramref name="openerOffset"/> the cell that holds its object, as <see cref="BlockHolder"/> makes one: a block
    /// compiled code opened before the activation had its frame.
    /// </summary>
    /// <param name="openerOffset">The offset of the <c>With</c> statement.</param>
    /// <param name="cell">The cell, which holds the block's object.</param>
    public void GiveBlockHolder(int openerOffset, ValueBindingHandle cell) => (Occasionally.BlockHolders ??= [])[openerOffset] = (null, cell);

    /// <summary>
    /// The cell that holds what the collection expression of the <c>For Each</c> at <paramref name="openerOffset"/> made, as a hidden local of the
    /// activation: held until the activation returns, or the loop is started again, as MS-VBA holds a function's result there (observed in Excel). A
    /// collection expression that is a variable makes nothing to hold.
    /// </summary>
    /// <param name="openerOffset">The offset of the <c>For Each</c> statement.</param>
    public ValueBindingHandle SourceHolder(int openerOffset)
    {
        var sources = Occasionally.SourceHolders ??= [];
        if (!sources.TryGetValue(openerOffset, out var cell))
        {
            cell = BindingKnowledge.NewCell(VBEmptyValue.Empty.RuntimeValue, isKnown: true);
            sources[openerOffset] = cell;
        }

        return cell;
    }

    /// <summary>
    /// The holders of the <c>For Each</c> and <c>Select Case</c> blocks that a jump from <paramref name="from"/> to <paramref name="to"/> leaves (an
    /// <c>Exit For</c>, a <c>GoTo</c>). An <c>Exit For</c> ends the loop (MS-VBAL §5.4.2.5): its state goes too, so a <c>Next</c> reached from then on finds no
    /// loop running. A loop a <c>GoTo</c> leaves is not over, and goes on when the program comes back (RD-VBAL §5.4.2.4): the holder of one over an object
    /// stays, and is returned with its enumerator, for that to let go of what it enumerates. Every other holder is taken away, for what it holds to be let
    /// go of.
    /// </summary>
    /// <param name="from">The offset of the jump.</param>
    /// <param name="to">The offset it goes to.</param>
    /// <returns>Each block's holder; <c>GoesOn</c> is the enumerator of a loop whose holder stays, and <see langword="null"/> for one taken away.</returns>
    public IReadOnlyList<(ValueBindingHandle Cell, VBObjectValue? GoesOn)> TakeLoopHoldersLeft(int from, int to)
    {
        // an Exit For lands right past the Next of its loop, which says whose it is. The loop is over whether it holds something or not: a GoTo out of it
        // before may have left it to go on. An Exit Do lands past no Next.
        if (_occasional?.ForEachState is { Count: > 0 } && Body is { } body && body.Items[from].Kind is InstructionKind.ExitLoop
            && body.Items[to - 1] is { Kind: InstructionKind.ForEachNext, Matching: { } ended })
        {
            EndForEach(ended);
        }

        if (_occasional?.BlockHolders is not { Count: > 0 } holders)
        {
            return [];
        }

        List<(ValueBindingHandle, VBObjectValue?)>? left = null;
        foreach (var (opener, (end, cell)) in holders)
        {
            if (end is { } blockEnd && from >= opener && from < blockEnd && (to < opener || to >= blockEnd))
            {
                // an Exit For took its loop's state away above: what still has an enumerator goes on.
                var goesOn = _occasional.ForEachState is { } loops && loops.TryGetValue(opener, out var state) ? state.Enumerator : null;
                (left ??= []).Add((cell, goesOn));
                if (goesOn is null)
                {
                    holders.Remove(opener);
                }
            }
        }

        return left ?? [];
    }

    /// <summary>
    /// Whether the frame holds anything <see cref="TakeBlockHolders"/> takes away: what a block holds that the activation is in or left without its end,
    /// or what a <c>For Each</c> made of its collection expression.
    /// </summary>
    public bool HasBlockHolders => _occasional is { } occasional && (occasional.SourceHolders is { Count: > 0 } || occasional.BlockHolders is { Count: > 0 });

    /// <summary>
    /// Takes away the holders of every block and of what every <c>For Each</c> made of its collection expression, for what they hold to be let go of: the
    /// activation is over.
    /// </summary>
    public IReadOnlyList<ValueBindingHandle> TakeBlockHolders()
    {
        List<ValueBindingHandle> left = [];
        if (_occasional?.SourceHolders is { Count: > 0 } sources)
        {
            left.AddRange(sources.Values);
            sources.Clear();
        }

        if (_occasional?.BlockHolders is { Count: > 0 } holders)
        {
            left.AddRange(holders.Values.Select(holder => holder.Cell));
            holders.Clear();
        }

        return left;
    }

    // whether the block that opens at opener and ends at end runs: the activation is in it, or goes back into it - a GoSub it is in returns into it, or a
    // Resume of the error a handler of it handles goes back to a statement of it.
    private bool Runs(int opener, int end)
    {
        bool InTheBlock(int offset) => offset >= opener && offset < end;
        return InTheBlock(Pc) || GoSubReturns.Any(InTheBlock)
            || (ErrorHandler is { ActiveError: not null, FaultStatementOffset: { } faulted } && InTheBlock(faulted));
    }

    /// <summary>
    /// Takes away the holder of the block opened at <paramref name="openerOffset"/>, for what it holds to be let go of: a <c>With</c>'s, at its
    /// <c>End With</c>; a <c>For Each</c>'s, when its <c>Next</c> finds no element left; a <c>Select Case</c>'s, when no <c>Case</c> is left to compare.
    /// A <c>For Each</c>'s loop is over: its state goes too, so a <c>Next</c> reached from then on finds no loop running (MS-VBAL §5.4.2.4).
    /// </summary>
    /// <param name="openerOffset">The offset of the statement that opened the block.</param>
    /// <returns>The holder; <see langword="null"/> when the block holds nothing.</returns>
    public ValueBindingHandle? TakeBlockHolder(int openerOffset)
    {
        EndForEach(openerOffset);
        return _occasional?.BlockHolders is { } holders && holders.Remove(openerOffset, out var holder) ? holder.Cell : null;
    }

    // the loop of the For Each at opener is over, run out or left by Exit For: a Next reached from then on finds no loop running. One that went over an array
    // keeps an entry that says so, with neither array nor enumerator, for that Next to leave its control variable as it is (RD-VBAL §5.4.2.4); starting the
    // loop again replaces it. One over an object keeps none. Nothing for a With or a Select Case, which have no loop state.
    private void EndForEach(int opener)
    {
        if (_occasional?.ForEachState is not { } loops)
        {
            return;
        }

        // looked at, and marked, where it is: a short loop ends often, and its state is wide to copy.
        ref var state = ref CollectionsMarshal.GetValueRefOrNullRef(loops, opener);
        if (Unsafe.IsNullRef(ref state))
        {
            return;
        }

        if (state.Array is not null)
        {
            state = default;
        }
        else if (state.Enumerator is not null)
        {
            _ = loops.Remove(opener);
        }
    }

    // a running loop has an array or an enumerator: an entry with neither is of one that ended over an array (EndForEach).
    private static bool HasEnded(in ForEachState state) => state is { Array: null, Enumerator: null };

    // whether the For Each at openerOffset is over, having gone over an array: asked by a Next that finds no loop running.
    internal bool HasEndedOverAnArray(int openerOffset)
        => _occasional?.ForEachState is { } loops && loops.TryGetValue(openerOffset, out var state) && HasEnded(state);

    /// <summary>
    /// The holder of the block opened at <paramref name="openerOffset"/>, left where it is: what <see cref="TakeBlockHolder"/> would take away.
    /// </summary>
    /// <param name="openerOffset">The offset of the statement that opened the block.</param>
    /// <returns>The holder; <see langword="null"/> when the block holds nothing.</returns>
    public ValueBindingHandle? BlockHolderOf(int openerOffset)
        => _occasional?.BlockHolders is { } holders && holders.TryGetValue(openerOffset, out var holder) ? holder.Cell : null;

    /// <summary>
    /// Forgets the hidden state of the block opened at <paramref name="openerOffset"/>: a <c>With</c>'s target, after its <c>End With</c>.
    /// </summary>
    public void ClearBlockState(int openerOffset)
    {
        _ = _occasional?.BlockState?.Remove(openerOffset);
        _ = _occasional?.SelectorPayloads?.Remove(openerOffset);
    }

    /// <summary>
    /// Stashes <paramref name="value"/> as this activation's hidden state for the block-opening
    /// instruction at <paramref name="openerOffset"/> — a <c>With</c>'s target, a <c>Select Case</c>'s
    /// selector.
    /// </summary>
    /// <param name="openerOffset">The offset of the instruction that opens the block.</param>
    /// <param name="value">The block's target or selector.</param>
    /// <param name="block">
    /// For a <c>With</c> block of a record a variable holds, the block of memory the record is in (<c>RuntimeEvaluationContext.EnclosingWithBlock</c>),
    /// kept in the same entry as the target; otherwise <see langword="null"/>.
    /// </param>
    /// <param name="arrays">
    /// For a <c>With</c> block of a record a variable holds, the arrays its own expression subscripts, outermost first: what the block locks while it is
    /// open (<see cref="LocksArray"/>).
    /// </param>
    public void SetBlockState(int openerOffset, VBTypedValue value, object? block = null, ImmutableArray<VBArrayValue> arrays = default)
    {
        (Occasionally.BlockState ??= [])[openerOffset] = new(value, block, arrays.IsDefault ? [] : arrays);
        _ = _occasional!.SelectorPayloads?.Remove(openerOffset);
    }

    /// <inheritdoc/>
    public bool TryGetBlockState(int openerOffset, [NotNullWhen(true)][MaybeNullWhen(false)] out VBTypedValue? value)
    {
        value = null;
        if (_occasional?.BlockState is not { } blockState || !blockState.TryGetValue(openerOffset, out var entry))
        {
            return false;
        }

        value = entry.Target;
        return true;
    }

    // the block of memory that the record of the With block opened at openerOffset is in, as the block found it when it began (SetBlockState).
    internal object? BlockOf(int openerOffset)
        => _occasional?.BlockState is { } blockState && blockState.TryGetValue(openerOffset, out var entry) ? entry.Block : null;

    /// <summary>
    /// Stashes a <c>Select Case</c>'s selector evaluated on payloads, in place of the value <see cref="SetBlockState"/> would stash: the
    /// <c>Case</c> headers compare it as it is, and make a value of it only for a clause compared boxed.
    /// </summary>
    internal void SetSelectorPayload(int openerOffset, ScalarPayload selector)
    {
        (Occasionally.SelectorPayloads ??= [])[openerOffset] = selector;
        _ = _occasional!.BlockState?.Remove(openerOffset);
    }

    internal bool TryGetSelectorPayload(int openerOffset, out ScalarPayload selector)
    {
        selector = default;
        return _occasional?.SelectorPayloads is { } selectors && selectors.TryGetValue(openerOffset, out selector);
    }

    /// <summary>
    /// Stashes <paramref name="state"/> as this activation's hidden state for the <c>ForOpener</c>
    /// instruction at <paramref name="openerOffset"/>.
    /// </summary>
    public void SetForLoopState(int openerOffset, ForLoopState state) => (Occasionally.ForLoopState ??= [])[openerOffset] = state;

    /// <inheritdoc/>
    public bool TryGetForLoopState(int openerOffset, out ForLoopState state)
    {
        state = default;
        return _occasional?.ForLoopState is { } loops && loops.TryGetValue(openerOffset, out state);
    }

    /// <summary>
    /// Stashes <paramref name="state"/> as this activation's hidden state for the <c>ForEachOpener</c>
    /// instruction at <paramref name="openerOffset"/>.
    /// </summary>
    public void SetForEachState(int openerOffset, ForEachState state) => (Occasionally.ForEachState ??= [])[openerOffset] = state;

    /// <inheritdoc/>
    public bool TryGetForEachState(int openerOffset, out ForEachState state)
    {
        state = default;
        return _occasional?.ForEachState is { } loops && loops.TryGetValue(openerOffset, out state) && !HasEnded(state);
    }

    /// <inheritdoc/>
    public int GoSubDepth => _occasional?.GoSubReturns?.Count ?? 0;

    /// <summary>
    /// How many <c>GoSub</c> statements an activation can have that it has not <c>Return</c>ed from: the next is error 28, "Out of stack space", which its
    /// handler can trap, as VB6 p-code raises it past about 252,000.
    /// </summary>
    public const int MaxGoSubDepth = 250_000;

    /// <summary>
    /// Pushes <paramref name="returnOffset"/> onto this activation's own GoSub Resumption List: a <c>GoSub</c> or a successful <c>On...GoSub</c> branch
    /// adds the offset right after itself, for a later <c>Return</c> to pop back to.
    /// </summary>
    /// <param name="returnOffset">The offset of the instruction after the <c>GoSub</c>.</param>
    /// <returns>
    /// <see langword="false"/> when the list holds <see cref="MaxGoSubDepth"/> offsets already: nothing is pushed, and the <c>GoSub</c> is error 28.
    /// </returns>
    public bool TryPushGoSubReturn(int returnOffset)
    {
        var returns = Occasionally.GoSubReturns ??= new();
        if (returns.Count >= MaxGoSubDepth)
        {
            return false;
        }

        returns.Push(returnOffset);
        return true;
    }

    /// <summary>
    /// The offsets this activation returns to, innermost first: the instruction after each <c>GoSub</c> that has not been <c>Return</c>ed from yet (its GoSub Resumption List).
    /// </summary>
    public IReadOnlyCollection<int> GoSubReturns => (IReadOnlyCollection<int>?)_occasional?.GoSubReturns ?? [];

    /// <summary>
    /// Where the <c>GoSub</c> statements this activation has not <c>Return</c>ed from are, innermost first: how it got to where it is. Each is the instruction
    /// before its return offset; <see langword="null"/> for one the body does not place.
    /// </summary>
    public IEnumerable<SourceLocation?> GoSubLocations()
        => Body is not { } body
            ? []
            : GoSubReturns.Select(returnOffset => returnOffset - 1 >= 0 && returnOffset - 1 < body.Items.Length ? body.Items[returnOffset - 1].Node?.SourceLocation : null);

    /// <summary>
    /// Pops this activation's own GoSub Resumption List and returns the offset a <c>Return</c> statement
    /// branches to.
    /// </summary>
    /// <param name="returnOffset">The most recently pushed offset, if the list isn't empty.</param>
    /// <returns><c>false</c> if the list is empty — error 3, "Return without GoSub".</returns>
    public bool TryPopGoSubReturn(out int returnOffset)
    {
        if (_occasional?.GoSubReturns is not { Count: > 0 } returns)
        {
            returnOffset = 0;
            return false;
        }

        returnOffset = returns.Pop();
        return true;
    }

    /// <summary>
    /// Declares <paramref name="symbol"/> on this frame and reserves storage sized for
    /// <paramref name="value"/>, its initial value.
    /// </summary>
    /// <param name="symbol">The locally-scoped <see cref="Symbol"/> being declared — a parameter or a <c>Dim</c> local.</param>
    /// <param name="value">The symbol's initial value: the caller's argument for a parameter, the declared type's default value for a fresh <c>Dim</c>.</param>
    /// <exception cref="InvalidOperationException"><paramref name="symbol"/> is already declared on this frame — a compile-time <c>DuplicateDeclaration</c> that should never reach runtime.</exception>
    public void Push(Symbol symbol, VBTypedValue value) => Push(symbol, value, -1);

    /// <inheritdoc cref="Push(Symbol, VBTypedValue)"/>
    /// <param name="symbol">The locally-scoped <see cref="Symbol"/> being declared — a parameter or a <c>Dim</c> local.</param>
    /// <param name="value">The symbol's initial value: the caller's argument for a parameter, the declared type's default value for a fresh <c>Dim</c>.</param>
    /// <param name="slot">
    /// The number of the symbol's slot in the activation's layout (<see cref="FrameLayout.ParameterSlots"/>, <see cref="FrameLayout.LocalSlots"/>), when the
    /// caller knows it; <c>-1</c> to look it up by the symbol.
    /// </param>
    public void Push(Symbol symbol, VBTypedValue value, int slot)
    {
        // the variable is a cell of the activation, which takes no session memory until something asks for its address: most
        // locals are never passed by reference, and an activation of them reserves nothing. One the layout has a slot for is held in it.
        Hold(symbol, CellFor(value), value.Size, slot);
    }

    /// <summary>
    /// The cell a variable that starts as <paramref name="value"/> is held in - a local's, a field's of an object: a variable of a scalar type holds its value
    /// as a payload, which an expression of it is evaluated on, in a cell made of the value as it is; a Variant that holds a scalar (or
    /// nothing yet) holds it as a payload too, which its subtype is the type of, and a Variant that holds <c>Null</c>, a <c>String</c> or an error holds it in
    /// a Variant's cell as the value it is; a <c>String</c> of variable length is held in a cell that knows its address (<see cref="TextCell"/>); anything
    /// else is a fresh copy of the value (<see cref="SymbolAddressTable.FreshBinding"/>).
    /// </summary>
    internal static IBindingHandle CellFor(VBTypedValue value)
        => UnboxedEvaluation.IsEnabled && ScalarPayload.IsScalar(value.TypeInfo) && value is { IsIndeterminate: false, Handle: ValueBindingHandle boxed }
            && ScalarCell.TryCreate(value.TypeInfo, boxed.Value, out var scalar)
                ? scalar!
                : UnboxedEvaluation.IsEnabled && value is VBVariantValue { IsIndeterminate: false, TypedValue: var held } && IsImmutable(held)
                    && VariantCell.TryCreate(VBVariantType.TypeInfo, new VBRuntimeVariantValue(held.TypeInfo.VarType(), held), out var variant)
                    ? variant!
                    : UnboxedEvaluation.IsEnabled && TextCell.Holds(value.TypeInfo) && value is { IsIndeterminate: false, Handle: ValueBindingHandle text }
                        ? new TextCell(text.Value)
                        : SymbolAddressTable.FreshBinding(value);

    // a value a Variant cell can share with what it was made of, which nothing changes in place: a scalar, Empty, Null, a String, an error (Missing among
    // them). A Mid statement assigns the new String it makes; an object, an array or a record can be changed in place.
    private static bool IsImmutable(VBTypedValue value)
        => ScalarPayload.IsScalar(value.TypeInfo) || value is VBEmptyValue or VBNullValue or VBErrorValue || value is VBStringValue and not VBFixedStringValue;

    /// <summary>
    /// Declares the parameter <paramref name="symbol"/> on this frame, holding <paramref name="value"/> - the argument a call passes by value, already
    /// let-coerced to <paramref name="type"/>, the parameter's declared type.
    /// </summary>
    /// <remarks>
    /// The same as <see cref="Push"/> with a value of <paramref name="type"/> made of <paramref name="value"/>, which a parameter of a scalar type is not
    /// made of: its cell holds the argument as it is.
    /// </remarks>
    /// <param name="slot">The number of the parameter's slot, when the caller knows it (<see cref="Push"/>); <c>-1</c> to look it up.</param>
    /// <exception cref="InvalidOperationException"><paramref name="symbol"/> is already declared on this frame.</exception>
    public void PushArgument(Symbol symbol, VBType type, IRuntimeValue value, int slot = -1) => _ = HoldArgument(symbol, type, value, slot);

    /// <summary>
    /// <see cref="PushArgument"/>, which says what cell the parameter was given - <see langword="null"/> when it was given one the way any declaration is
    /// (<see cref="Push(Symbol, VBTypedValue, int)"/>), which is looked up to be read.
    /// </summary>
    internal IBindingHandle? HoldArgument(Symbol symbol, VBType type, IRuntimeValue value, int slot)
    {
        if (UnboxedEvaluation.IsEnabled && ScalarCell.TryCreate(type, value, out var scalar))
        {
            return Hold(symbol, scalar!, type.DefaultValue.Size, slot);
        }

        if (UnboxedEvaluation.IsEnabled && value is VBRuntimeVariantValue { WrappedValue: { IsIndeterminate: false } held } && IsImmutable(held)
            && VariantCell.TryCreate(type, value, out var variant))
        {
            return Hold(symbol, variant!, type.DefaultValue.Size, slot);
        }

        // an object - the Me of a member, an object passed by value - is the cell of its reference, which is what a value of it would be copied into.
        if (UnboxedEvaluation.IsEnabled && type is VBClassType or VBObjectType && value is VBRuntimeValue<VBRuntimeObjectId>)
        {
            return Hold(symbol, new ValueBindingHandle(value), type.DefaultValue.Size, slot);
        }

        Push(symbol, type.CreateValue(new ValueBindingHandle(value)), slot);
        return null;
    }

    /// <summary>
    /// The cell held in slot <paramref name="slot"/> of the activation's layout, when it holds one rather than an address: what a
    /// variable that has a slot is, read by number rather than looked up by its symbol.
    /// </summary>
    internal bool TryGetSlotCell(int slot, [NotNullWhen(true)] out IBindingHandle? cell)
    {
        cell = (uint)slot < (uint)_slots.Length && _slots[slot] is { IsFilled: true, Cell: { } held } ? held : null;
        return cell is not null;
    }

    /// <summary>
    /// Declares the parameter <paramref name="symbol"/>, a scalar passed by value, holding <paramref name="payload"/>: its argument, of its type.
    /// </summary>
    /// <param name="symbol">The parameter.</param>
    /// <param name="payload">The argument, let-coerced to the parameter's type.</param>
    /// <param name="slot">The number of the parameter's slot, when the caller knows it (<see cref="Push(Symbol, VBTypedValue, int)"/>); <c>-1</c> to look it up.</param>
    internal void PushPayload(Symbol symbol, ScalarPayload payload, int slot)
    {
        // a Variant parameter holds the scalar it is passed as it is, of its own type.
        if (symbol is ITypedSymbol { ResolvedType: VBVariantType })
        {
            Hold(symbol, VariantCell.Of(payload), VBVariantType.TypeInfo.DefaultValue.Size, slot);
            return;
        }

        Hold(symbol, ScalarCell.Of(payload), payload.Type.DefaultValue.Size, slot);
    }

    /// <summary>
    /// Declares the <c>ByRef</c> parameter <paramref name="symbol"/> as a second name for a variable of the caller held in <paramref name="cell"/>: the
    /// parameter's slot holds that very cell (<see cref="CellReference"/>).
    /// </summary>
    /// <param name="symbol">The parameter.</param>
    /// <param name="cell">The cell of the caller's variable.</param>
    /// <param name="slot">The number of the parameter's slot, when the caller knows it; <c>-1</c> to look it up.</param>
    /// <param name="referencedType">
    /// The declared type of the variable when the parameter does not have it - a <c>Variant</c> parameter given a variable of another type
    /// (<see cref="TryGetReferencedType"/>); <see langword="null"/> when it does.
    /// </param>
    internal void PushAlias(Symbol symbol, IBindingHandle cell, int slot, VBType? referencedType = null)
    {
        Hold(symbol, cell, cell is ScalarCell scalar ? scalar.Type.DefaultValue.Size : 0, slot, isAlias: true, referencedType);
        if (referencedType is not null)
        {
            (Occasionally.ReferencedTypes ??= [])[symbol.SemanticId] = referencedType;
        }
    }

    /// <summary>
    /// Declares <paramref name="symbol"/>, a variable of the activation, held in <paramref name="cell"/>: a cell compiled code made of it, and holds it in,
    /// which the activation frees as its own.
    /// </summary>
    /// <param name="symbol">The parameter or the variable.</param>
    /// <param name="cell">Its cell.</param>
    /// <param name="slot">The number of its slot.</param>
    internal void PushCell(Symbol symbol, ScalarCell cell, int slot) => Hold(symbol, cell, cell.Type.DefaultValue.Size, slot);

    /// <summary>
    /// Declares <paramref name="symbol"/>, a <c>String</c> of the activation, held in <paramref name="cell"/>: a cell compiled code made of it, and holds
    /// it in, which the activation frees as its own. Its size is the one <see cref="Push(Symbol, VBTypedValue, int)"/> gives the String it holds.
    /// </summary>
    /// <param name="symbol">The parameter or the variable.</param>
    /// <param name="cell">Its cell.</param>
    /// <param name="slot">The number of its slot.</param>
    internal void PushText(Symbol symbol, TextCell cell, int slot)
        => Hold(symbol, cell, ((ITypedSymbol)symbol).ResolvedType!.CreateValue(new ValueBindingHandle(cell.Value)).Size, slot);

    /// <summary>
    /// Declares <paramref name="symbol"/>, a parameter of an object, held in <paramref name="cell"/>: the cell of its reference, as <see cref="HoldArgument"/>
    /// gives it one: the cell an activation of a member of a class entered without a frame held its <c>Me</c> in, which the activation
    /// lets go of as its own.
    /// </summary>
    /// <param name="symbol">The parameter.</param>
    /// <param name="type">Its declared type.</param>
    /// <param name="cell">The cell of its reference.</param>
    /// <param name="slot">The number of its slot.</param>
    internal void PushObject(Symbol symbol, VBType type, ValueBindingHandle cell, int slot) => Hold(symbol, cell, type.DefaultValue.Size, slot);

    /// <summary>
    /// What is bound at the address the variable in slot <paramref name="slot"/> was given, when the slot holds an address rather than a cell: the variable's
    /// cell, unless something other than a cell is bound there.
    /// </summary>
    internal bool TryGetAddressedSlot(int slot, [NotNullWhen(true)] out IBindingHandle? handle)
    {
        handle = null;
        return (uint)slot < (uint)_slots.Length && _slots[slot] is { IsFilled: true, Cell: null } held && TryRead(held, out handle);
    }

    /// <summary>Whether slot <paramref name="slot"/> of the activation's layout holds a variable: a cell, or an address.</summary>
    internal bool IsSlotFilled(int slot) => (uint)slot < (uint)_slots.Length && _slots[slot].IsFilled;

    /// <summary>The layout the activation was laid out as (<see cref="LayOut"/>), if it was.</summary>
    internal FrameLayout? Layout => _layout;

    // a slot the caller numbered is the one of this activation's layout, which is what the caller read the number from: no symbol is looked up.
    // isAlias: the cell is a variable of the caller's (PushAlias), which this activation has a second name for and does not free; referencedType, the type a
    // Variant reference parameter reads it as.
    private IBindingHandle Hold(Symbol symbol, IBindingHandle cell, int size, int slot, bool isAlias = false, VBType? referencedType = null)
    {
        if ((uint)slot < (uint)_slots.Length || TryGetOwnSlot(symbol, out slot))
        {
            var index = slot;
            ref var held = ref _slots[index];
            if (held.IsFilled || IsByRefParameter(symbol))
            {
                throw new InvalidOperationException($"'{symbol.Uri}' is already declared on this frame.");
            }

            held = new Slot(true, default, cell, referencedType, size, isAlias, IsReferenced: referencedType is not null);
            return cell;
        }

        if (!(_declared ??= []).Add(symbol.SemanticId))
        {
            throw new InvalidOperationException($"'{symbol.Uri}' is already declared on this frame.");
        }

        (_cells ??= [])[symbol.SemanticId] = (cell, size, isAlias);
        return cell;
    }

    /// <summary>
    /// Lays the activation out as <paramref name="layout"/> says: a variable it has a slot for is held in that slot from the moment it
    /// is declared, and is found by its number.
    /// </summary>
    /// <param name="layout">The layout of the procedure this is an activation of (<see cref="FrameLayout.For"/>).</param>
    public void LayOut(FrameLayout layout)
    {
        _layout = layout;
        _slots = layout.Count == 0 ? [] : new Slot[layout.Count];
    }

    // the slot of the activation's layout a variable of it is held in.
    private bool TryGetOwnSlot(Symbol symbol, out int index)
    {
        index = -1;
        if (_layout is null || _slots.Length == 0 || !_layout.TryGetSlot(symbol, out var slot))
        {
            return false;
        }

        index = slot.Index;
        return true;
    }

    // the cells of the activation's variables that no slot holds and that have no address yet (TryGetAddress gives one, and the cell moves to the address
    // table).
    private Dictionary<SemanticId, (IBindingHandle Cell, int Size, bool IsAlias)>? _cells;

    private bool TryGetCell(Symbol symbol, [NotNullWhen(true)] out IBindingHandle? cell)
    {
        cell = null;
        if (TryGetOwnSlot(symbol, out var index) && _slots[index].Cell is { } slotCell)
        {
            cell = slotCell;
            return true;
        }

        if (_cells is not null && _cells.TryGetValue(symbol.SemanticId, out var held))
        {
            cell = held.Cell;
            return true;
        }

        return false;
    }

    // the address of a variable that has none yet: the cell is bound at it, and is reached through it from now on - something other than a cell may be
    // bound at an address, which a slot that held the cell would not see, so the slot holds the address instead.
    // NOTE: TryAllocate failing here (storage exhausted) needs to surface as a coded VBRuntimeErrorId.OutOfMemory runtime error once this has a caller with
    // a source location to attach it to - matches RuntimeSymbolResolver.TryAllocate's own documented contract.
    private bool TryGiveAddress(Symbol symbol, out MemoryAddress address)
    {
        address = default;
        if (TryGetOwnSlot(symbol, out var index) && _slots[index] is { Cell: { } slotCell } held)
        {
            if (!TryGiveAddress(symbol, slotCell, held.Size, held.IsAlias, out address))
            {
                return false;
            }

            _slots[index] = held with { Address = address, Cell = null };
            _cells?.Remove(symbol.SemanticId);
            return true;
        }

        if (_cells is null || !_cells.TryGetValue(symbol.SemanticId, out var cell) || !TryGiveAddress(symbol, cell.Cell, cell.Size, cell.IsAlias, out address))
        {
            return false;
        }

        _cells.Remove(symbol.SemanticId);
        return true;
    }

    // a variable has one address, whichever of its names is asked for it first (MS-VBA: VarPtr of a ByRef parameter is the caller's variable's): the one
    // its cell is bound at, if it is, and a new one otherwise. The activation that declared the variable frees it - a parameter that is a second name for
    // a variable of the caller's (PushAlias) is then the reference parameter it is (PushByRef), and the address is the caller's to free, as is one that the
    // caller's variable was given by a parameter of a call it made (ReleaseAll). An element of an array of records that compiled code gave the parameter
    // (IRecordElementBinding) is where the element is, the address VarPtr of the element gives.
    private bool TryGiveAddress(Symbol symbol, IBindingHandle cell, int size, bool isAlias, out MemoryAddress address)
    {
        if (cell is IAddressedCell { Address: { } bound }
            || cell is IRecordElementBinding element && Storage is Memory.SessionStorage storage
                && storage.TryAddressOfElement(element.Array, element.FlatIndex, out bound))
        {
            address = bound;
            if (isAlias)
            {
                (Occasionally.ByRefAliases ??= [])[symbol.SemanticId] = address;
            }
            else
            {
                (_addresses ??= new(Storage)).Adopt(symbol, address);
            }

            return true;
        }

        if (!isAlias)
        {
            return (_addresses ??= new(Storage)).TryAllocate(symbol, size, cell, out address);
        }

        if (!Storage.TryAllocate(size, cell, out address))
        {
            return false;
        }

        (Occasionally.ByRefAliases ??= [])[symbol.SemanticId] = address;
        return true;
    }

    /// <summary>
    /// Declares <paramref name="symbol"/> on this frame as <see cref="Push"/> does, for a local the procedure's code does not declare: one a statement typed where the
    /// program waits declared implicitly (<strong>MS-VBAL §5.6.10</strong>). It is a local of this activation from then on, and is among
    /// <see cref="DeclaredAtAStop"/>, since the procedure's symbol does not list it.
    /// </summary>
    /// <param name="symbol">The local.</param>
    /// <param name="value">Its initial value: <c>Empty</c>, for the <c>Variant</c> an implicit declaration is.</param>
    public void PushDeclaredAtAStop(Symbol symbol, VBTypedValue value)
    {
        Push(symbol, value);
        (Occasionally.DeclaredAtAStop ??= []).Add(symbol);
    }

    /// <summary>
    /// The locals of this activation that statements typed where the program waited declared (<see cref="PushDeclaredAtAStop"/>), in the order they were.
    /// </summary>
    public IReadOnlyList<Symbol> DeclaredAtAStop => (IReadOnlyList<Symbol>?)_occasional?.DeclaredAtAStop ?? [];

    /// <summary>
    /// The locals the activation holds since an edit made while the program waited changed what its procedure declares, in the order the procedure now
    /// declares them (<see cref="Relaid"/>); <see langword="null"/> while it holds those its procedure had when it began. What it lets go of when it returns,
    /// in that order, with <see cref="RetiredLocals"/>.
    /// </summary>
    public IReadOnlyList<Symbol>? EditedLocals => _occasional?.EditedLocals;

    /// <summary>
    /// The locals an edit removed from the procedure this is an activation of while the activation holds them: nothing names them any more, and the activation
    /// lets go of them when it returns.
    /// </summary>
    public IReadOnlyList<Symbol> RetiredLocals => (IReadOnlyList<Symbol>?)_occasional?.RetiredLocals ?? [];

    /// <summary>
    /// Says which locals the activation holds once an edit changed what its procedure declares (<see cref="EditedLocals"/>), and which it holds that the procedure
    /// no longer declares (<see cref="RetiredLocals"/>).
    /// </summary>
    /// <param name="locals">The locals the procedure declares, in its order, each declared on the activation.</param>
    /// <param name="retired">The locals it holds that the procedure no longer declares.</param>
    public void Relaid(IReadOnlyList<Symbol> locals, IReadOnlyList<Symbol> retired)
        => (Occasionally.EditedLocals, Occasionally.RetiredLocals) = ([.. locals], [.. retired]);

    /// <summary>
    /// Lets go of the name of <paramref name="local"/>, so that it can be declared again as another variable of the same name: the cell it named is held apart
    /// (<see cref="RetiredCells"/>) and let go of when the activation returns, as the activation's own locals are, and so is the address it was given.
    /// </summary>
    /// <param name="local">The local.</param>
    public void Retire(Symbol local)
    {
        if (TryResolve(local, out var cell))
        {
            (Occasionally.RetiredCells ??= []).Add(cell);
        }

        var retired = Occasionally.RetiredAddresses ??= [];
        if (TryGetOwnSlot(local, out var index))
        {
            if (_slots[index] is { IsAlias: false, Cell: IAddressedCell { Address: { } given } })
            {
                retired.Add(given);
            }

            _slots[index] = default;
        }

        if (_cells is not null && _cells.Remove(local.SemanticId, out var held) && held is { IsAlias: false, Cell: IAddressedCell { Address: { } address } })
        {
            retired.Add(address);
        }

        if (_addresses?.Forget(local) is { } bound)
        {
            retired.Add(bound);
        }

        _ = _declared?.Remove(local.SemanticId);
    }

    /// <summary>
    /// The cells of locals whose names the activation let go of (<see cref="Retire"/>): what they hold is let go of when the activation returns.
    /// </summary>
    public IReadOnlyList<IBindingHandle> RetiredCells => (IReadOnlyList<IBindingHandle>?)_occasional?.RetiredCells ?? [];

    /// <summary>
    /// Whether the activation holds variables its body does not lay out, which it lets go of when it returns: the locals an edit relaid it with
    /// (<see cref="EditedLocals"/>), the cells of locals and blocks an edit took out of its procedure (<see cref="RetiredCells"/>), and the locals declared by
    /// statements typed where the program waited (<see cref="DeclaredAtAStop"/>).
    /// </summary>
    internal bool HoldsWhatItsBodyDoesNotLayOut => _occasional is { EditedLocals: not null } or { RetiredCells.Count: > 0 } or { DeclaredAtAStop.Count: > 0 };

    /// <summary>
    /// Declares <paramref name="symbol"/> on this frame as a <c>ByRef</c> reference parameter binding
    /// (<strong>MS-VBAL §5.3.1.11</strong>): <paramref name="address"/> is an existing address — the
    /// caller's own argument variable, not storage this frame allocates or ever frees — so every
    /// subsequent read or write through <paramref name="symbol"/> goes straight to it. This is real
    /// aliasing, the same variable under a second local name, not a copy: a write inside this activation
    /// is visible to the caller the instant it happens, with no copy-back step needed.
    /// </summary>
    /// <param name="symbol">The parameter.</param>
    /// <param name="address">The address of the variable it is a second name for.</param>
    /// <param name="referencedType">
    /// The declared type of that variable when the parameter does not have it - a <c>Variant</c> parameter given a variable of another type
    /// (<see cref="TryGetReferencedType"/>); <see langword="null"/> when it does.
    /// </param>
    /// <exception cref="InvalidOperationException"><paramref name="symbol"/> is already declared on this frame.</exception>
    public void PushByRef(Symbol symbol, MemoryAddress address, VBType? referencedType = null)
    {
        if (!(_declared ??= []).Add(symbol.SemanticId))
        {
            throw new InvalidOperationException($"'{symbol.Uri}' is already declared on this frame.");
        }

        (Occasionally.ByRefAliases ??= [])[symbol.SemanticId] = address;
        if (referencedType is not null)
        {
            (_occasional!.ReferencedTypes ??= [])[symbol.SemanticId] = referencedType;
        }
    }

    /// <inheritdoc/>
    public bool TryGetReferencedType(Symbol symbol, [NotNullWhen(true)] out VBType? declaredType)
    {
        declaredType = null;
        return _occasional?.ReferencedTypes is { } referencedTypes && referencedTypes.TryGetValue(symbol.SemanticId, out declaredType);
    }

    /// <summary>
    /// The address of the <c>VARIANT</c> a <c>Variant</c> reference parameter given a variable of another type is (<see cref="TryGetReferencedType"/>):
    /// <strong>MS-VBA</strong> passes it a <c>VARIANT</c> of its own that refers to the variable, at one address for as long as the activation runs
    /// (observed in Excel). It is what <c>VarPtr</c> of the parameter is; the parameter reads and writes the variable it was given.
    /// </summary>
    /// <param name="symbol">The parameter.</param>
    /// <param name="size">The size of a <c>VARIANT</c> in the session's memory.</param>
    /// <param name="address">The address.</param>
    /// <returns><see langword="false"/> when the parameter is not one bound to a variable of another type.</returns>
    internal bool TryGetReferenceVariantAddress(Symbol symbol, int size, out MemoryAddress address)
    {
        address = default;
        if (!TryGetReferencedType(symbol, out _))
        {
            return false;
        }

        var variants = Occasionally.ReferenceVariants ??= [];
        if (variants.TryGetValue(symbol.SemanticId, out address))
        {
            return true;
        }

        if (!Storage.TryAllocateBytes(size, out address))
        {
            return false;
        }

        variants[symbol.SemanticId] = address;
        return true;
    }

    // the address a ByRef parameter is an alias of, if the symbol is one.
    private bool TryGetAlias(Symbol symbol, out MemoryAddress address)
    {
        address = default;
        return _occasional?.ByRefAliases is { } aliases && aliases.TryGetValue(symbol.SemanticId, out address);
    }

    // the type of the place a ByRef parameter reads at the address of its variable (ISessionStorage.TryRead), since a field of a record can start where the
    // record does: the variable's, which is the parameter's unless the parameter is a Variant given a variable of another type. A cell of the caller's given
    // an address (TryGiveAddress) is bound there itself, and is of that type.
    private VBType? ReadTypeOf(Symbol parameter)
        => TryGetReferencedType(parameter, out var referenced) ? referenced : (parameter as ITypedSymbol)?.ResolvedType;

    // the same, by the parameter's identity: the parameter of the activation's procedure that has it (a ByRef parameter is one); null when none has it.
    private VBType? ReadTypeOf(SemanticId parameter)
    {
        if (_occasional?.ReferencedTypes is { } referencedTypes && referencedTypes.TryGetValue(parameter, out var referenced))
        {
            return referenced;
        }

        foreach (var declared in Procedure is { } procedure ? MemberParameters.Of(procedure) : [])
        {
            if (declared.SemanticId == parameter)
            {
                return declared.ResolvedType;
            }
        }

        return null;
    }

    /// <inheritdoc/>
    public IBindingHandle GetValue(Symbol symbol)
        => TryResolve(symbol, out var value) ? value : throw new KeyNotFoundException($"No runtime binding exists yet for '{symbol.Uri}'.");

    /// <inheritdoc/>
    public bool TryResolve(Symbol symbol, [NotNullWhen(true)][MaybeNullWhen(false)] out IBindingHandle? value)
        => TryGetAlias(symbol, out var aliased)
            ? Storage.TryRead(aliased, ReadTypeOf(symbol), out value)
            : TryGetCell(symbol, out value) || _addresses is not null && _addresses.TryRead(symbol, out value);

    /// <inheritdoc/>
    public bool TryGetAddress(Symbol symbol, out MemoryAddress address)
        => TryGetAlias(symbol, out address) || _addresses is not null && _addresses.TryGetAddress(symbol, out address) || TryGiveAddress(symbol, out address);

    // the slots of the activation, filled as they are read: each holds the cell of a variable that has no address, or the address of one
    // that has - this activation's own, or the one a ByRef parameter is an alias of - and the type a Variant reference parameter reads its variable as. A
    // variable's address does not change while the activation runs (Push and PushByRef declare each variable once); the binding at the address may (a POKE
    // rebinds one that is not a cell), which is why it is read there every time rather than kept. Type: that type (IsReferenced), and at an address the type
    // of the place a ByRef parameter reads there (ReadTypeOf), which for a Variant reference parameter is the same; a cell is read as it is. Lent: the cell
    // read at the address of an element of an array held as bytes that was lent to this call (TryReadSlot), read in place of the address.
    private readonly record struct Slot(
        bool IsFilled, MemoryAddress Address, IBindingHandle? Cell, VBType? Type, int Size, bool IsAlias = false, bool IsReferenced = false,
        IBindingHandle? Lent = null)
    {
        public VBType? ReferencedType => IsReferenced ? Type : null;

        public VBType? ReadAs => Cell is null ? Type : null;
    }

    private bool TryRead(in Slot held, [NotNullWhen(true)] out IBindingHandle? handle)
    {
        if (held.Lent is { } lent)
        {
            handle = lent;
            return true;
        }

        return held.ReadAs is { } type ? Storage.TryRead(held.Address, type, out handle) : Storage.TryRead(held.Address, out handle);
    }

    private FrameLayout? _layout;
    private Slot[] _slots = [];

    /// <summary>
    /// Reads the binding of a variable through its slot (<see cref="FrameSlot"/>), filling the slot the first time it is read.
    /// </summary>
    /// <param name="slot">The slot the variable was bound to.</param>
    /// <param name="variable">The variable.</param>
    /// <param name="handle">Its binding.</param>
    /// <param name="referencedType">The declared type of the variable a Variant reference parameter is bound to, if the variable is such a parameter.</param>
    /// <returns>
    /// <see langword="false"/> when the slot is not this activation's to read - its layout is not the one of the definition of the procedure this is an
    /// activation of, or the variable is not declared yet - and the variable is to be read the way it always is.
    /// </returns>
    /// <remarks>
    /// An activation is of one definition of one procedure, which is what the layout of the first slot read in it is: a slot of any other layout is not
    /// read here.
    /// </remarks>
    public bool TryReadSlot(FrameSlot slot, Symbol variable, [NotNullWhen(true)] out IBindingHandle? handle, out VBType? referencedType)
    {
        handle = null;
        referencedType = null;

        _layout ??= slot.Layout;
        if (!ReferenceEquals(_layout, slot.Layout))
        {
            return false;
        }

        if (_slots.Length == 0)
        {
            _slots = new Slot[slot.Layout.Count];
        }

        ref var held = ref _slots[slot.Index];
        if (!held.IsFilled)
        {
            // a cell is read as it is, without giving the variable an address it does not need.
            var referenced = TryGetReferencedType(variable, out var type) ? type : null;
            var aliased = TryGetAlias(variable, out var address);
            if (!aliased && _cells is not null && _cells.TryGetValue(variable.SemanticId, out var cell))
            {
                held = new Slot(true, default, cell.Cell, referenced, cell.Size, IsReferenced: referenced is not null);
            }
            else if (aliased || TryGetAddress(variable, out address))
            {
                held = new Slot(true, address, null, aliased ? ReadTypeOf(variable) : referenced, 0, IsReferenced: referenced is not null);

                // an element held as bytes keeps no cell, and would be given a new one at each read; one lent to this call is read through the first, for
                // its array is locked and held until the call gives the element back, and nothing rebinds it meanwhile (SessionStorage.TryLendElement).
                if (aliased && Storage is Memory.SessionStorage { } storage && storage.IsLentElement(address) && TryRead(held, out var lent)
                    && lent is BlockBytesCell)
                {
                    held = held with { Lent = lent };
                }
            }
            else
            {
                return false;
            }
        }

        referencedType = held.ReferencedType;
        if (held.Cell is { } heldCell)
        {
            handle = heldCell;
            return true;
        }

        return TryRead(held, out handle);
    }

    /// <inheritdoc/>
    public bool IsByRefParameter(Symbol symbol) => _occasional?.ByRefAliases is { } aliases && aliases.ContainsKey(symbol.SemanticId);

    /// <inheritdoc/>
    public bool LocksArray(VBArrayValue array)
    {
        if (array.Length == 0)
        {
            return false;
        }

        // an element passed by reference, or a field of a record element: the parameter reads the element's own cell, or the field's.
        if (_occasional?.ByRefAliases is { } aliases)
        {
            foreach (var (parameter, address) in aliases)
            {
                if (Storage.TryRead(address, ReadTypeOf(parameter), out var handle) && IsCellOf(array, handle))
                {
                    return true;
                }
            }
        }

        // a For Each that is running holds what it enumerates (ProcedureExecutor.HoldForBlock): an array that shares its elements is the one. One the program
        // has left, by its end, Exit For or a jump, holds it, and does not lock it.
        foreach (var (opener, (end, holder)) in _occasional?.BlockHolders ?? [])
        {
            if (end is { } blockEnd && Runs(opener, blockEnd)
                && holder.Value is VBRuntimeValue<VBRuntimeArrayValue> { StoredValue.Array: { Length: > 0 } enumerated }
                && enumerated.SharesElementsWith(array))
            {
                return true;
            }
        }

        // a With block of a record an array holds keeps a place in the array until its End With, or until the activation returns, wherever the program
        // jumps meanwhile (MS-VBA, observed in Excel): it locks each resizable array its own expression subscripts, and a fixed-size one a resizable one
        // comes after in that expression, whose Erase would free that one. A block nested in it locks what it subscripts after the dot, the outer block
        // what it does. A record Let over a record that holds one gives the field another array, which no block locks.
        if (_occasional?.BlockState is { } blockState)
        {
            foreach (var entry in blockState.Values)
            {
                if (Locks(entry.Arrays, array))
                {
                    return true;
                }
            }
        }

        return false;
    }

    // whether a block that subscripts arrays, outermost first, locks array: it does when one of them shares array's elements and is resizable or is
    // followed by a resizable one.
    private static bool Locks(ImmutableArray<VBArrayValue> arrays, VBArrayValue array)
    {
        var resizableAfter = false;
        for (var at = arrays.Length - 1; at >= 0; at--)
        {
            var subscripted = arrays[at];
            if ((resizableAfter || subscripted is not VBFixedSizeArrayValue) && subscripted.SharesElementsWith(array))
            {
                return true;
            }

            resizableAfter |= subscripted is not VBFixedSizeArrayValue;
        }

        return false;
    }

    // an element that is passed by reference is read at its address through a cell of it, which the array tells: a kept one, or for an element held as
    // bytes, which keeps none, any cell of the array's block.
    private static bool IsCellOf(VBArrayValue array, IBindingHandle handle)
    {
        if (array.IsCellOfAnElement(handle))
        {
            return true;
        }

        // a field of the record an element holds is part of the element, a field of a record field of it too: passing one by reference locks the array as
        // passing the element does (MS-VBA, observed in Excel).
        if (array.ItemType is VBUserDefinedType)
        {
            foreach (var (index, _) in array.MadeCells)
            {
                if (array.ElementAt(index) is VBUserDefinedTypeValue record && IsFieldOf(record, handle))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsFieldOf(VBUserDefinedTypeValue record, IBindingHandle handle)
    {
        if (handle is RecordFieldBinding field && ReferenceEquals(field.Record, record))
        {
            return true;
        }

        for (var index = 0; index < record.FieldCount; index++)
        {
            var held = record.StoredFieldAt(index);
            if (ReferenceEquals(held?.Handle, handle) || held is VBUserDefinedTypeValue inner && IsFieldOf(inner, handle))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Frees every local this frame allocated. Called when the frame is popped off the
    /// <see cref="ICallStack"/> that owns it — a frame is never partially torn down.
    /// </summary>
    /// <remarks>
    /// A <c>ByRef</c> alias (<see cref="PushByRef"/>) is never freed here: its address belongs to
    /// whichever frame originally allocated it (the caller's own), and this frame only ever borrowed it.
    /// </remarks>
    public void ReleaseAll()
    {
        // the result variable at an address is what the activation returns, which is read before the address is let go of.
        if (_resultAddress is { } result)
        {
            _returnValue = ReturnValue;
            _resultAddress = null;
            Storage.TryDeallocate(result);
        }

        _addresses?.ReleaseAll();

        // what an activation has none of is not made to be gone through: a frame is let go of at every return.
        if (_occasional?.ReferenceVariants is { } variants)
        {
            foreach (var (_, variant) in variants)
            {
                Storage.TryDeallocate(variant);
            }
        }

        // the addresses of locals whose names an edit let go of (Retire).
        if (_occasional?.RetiredAddresses is { } retiredAddresses)
        {
            foreach (var retired in retiredAddresses)
            {
                Storage.TryDeallocate(retired);
            }
        }

        // a variable of this activation that a parameter of a call it made was asked the address of, and that was not asked for it itself since: the
        // address is this activation's (TryGiveAddress).
        foreach (var slot in _slots)
        {
            if (slot is { IsAlias: false, Cell: IAddressedCell { Address: { } given } })
            {
                Storage.TryDeallocate(given);
            }
        }

        if (_cells is { } cells)
        {
            foreach (var (_, held) in cells)
            {
                if (held is { IsAlias: false, Cell: IAddressedCell { Address: { } given } })
                {
                    Storage.TryDeallocate(given);
                }
            }
        }

        _cells = null;
    }
}
