using RDCore.Runtime.LanguageCore.Instructions;
using RDCore.SDK.Model.Symbols.Abstract;
using System.Reflection;

namespace RDCore.Runtime.Compiled;

/// <summary>
/// The second compiled form of a small procedure, called with no activation: a method that works on its arguments and its variables alone (of a member of a
/// class, on the cells of its scalar fields too), and gives up wherever the typed entry would leave compiled code (<see cref="BareCallees"/>). The call that
/// gave up is made again, from its start, as any call is.
/// </summary>
/// <param name="procedure">The procedure.</param>
/// <param name="list">The body it is compiled from.</param>
internal sealed class BareForm(VBTypeMemberSymbol procedure, InstructionList list)
{
    // how many times a call gives up before the procedure is called as any other is: one whose calls end in an error would be begun twice each time.
    private const int Tries = 4;

    private int _givenUp;

    public VBTypeMemberSymbol Procedure { get; } = procedure;

    public InstructionList List { get; } = list;


    /// <summary>
    /// Whether the procedure has the form at all (<see cref="BareCallees.IsBare"/>); <see langword="null"/> until a call is first made of it, when that is
    /// decided, since most procedures of a program that starts are called once.
    /// </summary>
    public bool? Exists { get; set; }

    /// <summary>
    /// What the method is written from, let go of once it is; <see langword="null"/> too for a form a build wrote.
    /// </summary>
    public (ProcedureAnalysis Analysis, DirectCall?[] Directs)? Source { get; set; }

    /// <summary>
    /// The method; <see langword="null"/> until it is written, which it is when a call is first made of it (<see cref="ProcedureCompiler.Prepares"/>).
    /// </summary>
    /// <remarks>
    /// It takes the activation that makes the call, the places left for it on the call stack (<see cref="CompiledActivation.TryBare"/>), of a member of a class
    /// the cells of the fields of <c>Me</c> it reaches (<see cref="ProcedureAnalysis.Fields"/>, in their order), the arguments as the typed entry takes them,
    /// each record (<see cref="ProcedureAnalysis.AliasSlots"/>, in their order) as what holds it and where (<see cref="RecordOperations.FieldIn"/>), and where
    /// its answer goes. It returns whether the call was made.
    /// </remarks>
    public MethodInfo? Method { get; set; }

    /// <summary>
    /// The address of <see cref="Method"/> once the runtime compiled it, and every other form it reaches; zero until then.
    /// </summary>
    public nint Entry { get; set; }

    /// <summary>
    /// The forms a call may run, this one included: what each was compiled from is still what the program has, or the call isn't made
    /// (<see cref="CompiledActivation.TryBare"/>).
    /// </summary>
    public IReadOnlyList<BareForm> Reached { get; set; } = [];

    /// <summary>
    /// Whether a call may write a variable of its caller, given by reference: nothing after it may then give up (<see cref="BareCallees.IsBare"/>).
    /// </summary>
    public bool Writes { get; set; }

    /// <summary>
    /// Of a member of a class, whether compiled code called it before on an object: the first time, it is called as any other is, as
    /// <see cref="DirectCall.WasMade"/> says of a procedure. A call of a member finds its callee as it is made, so the form keeps it.
    /// </summary>
    public bool WasCalledOnAnObject { get; set; }

    /// <summary>
    /// Whether calls are still made this way.
    /// </summary>
    public bool IsTried => _givenUp < Tries;

    /// <summary>
    /// A call gave up.
    /// </summary>
    public void GiveUp() => Interlocked.Increment(ref _givenUp);

    /// <summary>
    /// No call is made this way any more.
    /// </summary>
    public void Drop() => Volatile.Write(ref _givenUp, Tries);
}

/// <summary>
/// Which procedures have a second compiled form called with no activation (<see cref="BareForm"/>): a list of what is allowed, which anything else refuses.
/// </summary>
/// <remarks>
/// <para>
/// An activation is there for what looks at it: an error, a debugger, the interpreter. A procedure of scalars that calls nothing but
/// procedures like it has none of these unless an operation of it fails, and then its bare form gives up before anything it did can be seen. What it does that
/// can be seen is to write a variable given to it by reference, itself or by a procedure it calls, or a field of <c>Me</c>: from there to its end, on every
/// path, nothing it runs can fail. A member of a class has one too, when the object itself is nothing to it but where its scalar fields are: it holds, sets and
/// lets go of no object, so <c>Me</c> is neither given to it nor counted.
/// </para>
/// <para>
/// A procedure of a module may be given records, each a variable of its caller's or an element of an array. The form finds the bytes of each scalar field it
/// uses as it begins, works on a copy of their payloads, and writes those it assigned as it returns, where nothing can fail: a field is written by a call
/// that is made, and by no other. It gives up as it begins when a field is not held as bytes alone, or when one it writes has two names in the call.
/// </para>
/// </remarks>
internal static class BareCallees
{
    // what the method declares, and the part of the stack it takes, grows with the number of its operations: few enough of them that the calls made between
    // two looks at what is left of the stack always fit in it (CompiledActivation.MayCallBare).
    public const int MostNodes = 96;

    // how many procedures a form may reach, itself included: each is compiled by the runtime at the first call, and looked at again once the program has
    // others (CompiledActivation.TryBare). A caller of more has no form, and still calls each of them with no activation.
    private const int MostReached = 32;

    /// <summary>
    /// The forms a call of <paramref name="form"/> may run (<see cref="BareForm.Reached"/>), or <see langword="null"/> when they are too many.
    /// </summary>
    /// <param name="form">The form.</param>
    /// <param name="directs">For each callee of the procedure, the compiled procedure it calls through its typed entry, or none.</param>
    public static IReadOnlyList<BareForm>? ReachedBy(BareForm form, IReadOnlyList<DirectCall?> directs)
    {
        BareForm[] reached = [form, .. directs.SelectMany(direct => direct?.Bare is { Exists: true } callee ? callee.Reached : []).Where(other => other != form).Distinct()];
        return reached.Length > MostReached ? null : reached;
    }

    /// <summary>
    /// Whether a call of the procedure may write a variable given to it by reference.
    /// </summary>
    /// <param name="analysis">The procedure.</param>
    /// <param name="directs">For each of its callees, the compiled procedure it calls through its typed entry, or none.</param>
    public static bool Writes(ProcedureAnalysis analysis, IReadOnlyList<DirectCall?> directs)
        => analysis.Steps.Any(step => Writes(step, analysis, directs));

    private static bool Writes(CompiledStep step, ProcedureAnalysis analysis, IReadOnlyList<DirectCall?> directs) => step switch
    {
        LetStep let => analysis.CellSlots.Contains(let.Slot),
        CallStep call => analysis.CellSlots.Contains(call.Result) || directs[call.Callee] is { Bare: { Exists: true, Writes: true } },
        _ => false,
    };

    /// <summary>
    /// Whether the procedure may have a bare form, which <see cref="IsBare"/> decides: it is short, and holds scalars alone, and the records it is given.
    /// </summary>
    /// <param name="analysis">The procedure.</param>
    // a variable in a cell is one a parameter passed by reference is another name for, a field of Me, or one the procedure gives by reference in turn: only the
    // first two are held where the form finds them. A variable of a module is not. Every record is a parameter, and no parameter is an array. A member of an
    // object is given a record through its binding, and has no form to take it (IsAttemptedOnAnObject).
    public static bool MayBeBare(ProcedureAnalysis analysis)
        => (!analysis.NeedsFrame || analysis.EntersWithoutFrame) && !analysis.HandlesErrors && analysis.Loops.Count == 0 && analysis.Selects.Count == 0
            && analysis.Fields.All(field => field.Scope is FieldScope.Object && analysis.CellSlots.Contains(field.Slot))
            && analysis.VariantSlots.Count == 0 && analysis.ObjectSlots.All(slot => slot == analysis.MeSlot) && analysis.TextSlots.Count == 0
            && analysis.RecordSlots.SequenceEqual(analysis.AliasSlots) && (analysis.AliasSlots.Count == 0 || analysis.MeSlot is null)
            && !analysis.ResultIsObject && !analysis.ResultIsText && !analysis.ResultIsVariant
            && analysis.Steps.Count <= MostNodes
            && analysis.CellSlots.All(slot => analysis.FieldSlots.Contains(slot) || analysis.Parameters.Any(parameter => parameter.Slot == slot && parameter.ByReference));

    /// <summary>
    /// Whether the procedure, which may have a bare form (<see cref="MayBeBare"/>), has one.
    /// </summary>
    /// <param name="analysis">The procedure.</param>
    /// <param name="directs">
    /// For each of its callees, the compiled procedure it calls through its typed entry, or none. Whether each has a bare form is decided already. The procedure
    /// itself, when it calls itself, is said to have one (<see cref="BareForm.Exists"/>), and whether it writes: it does if the rest of it does.
    /// </param>
    public static bool IsBare(ProcedureAnalysis analysis, IReadOnlyList<DirectCall?> directs)
    {
        if (analysis.Steps.Sum(step => ProcedureAnalysis.Within(step).Count()) > MostNodes)
        {
            return false;
        }

        // from the last instruction to the first, whether the body can come to its end from each without a step that always gives up, and whether anything
        // from it to the end, on any path, may give up. An instruction with no step is one that gives up.
        var ends = new bool[analysis.Length + 1];
        var givesUp = Enumerable.Repeat(true, analysis.Length + 1).ToArray();
        (ends[analysis.Length], givesUp[analysis.Length]) = (true, false);
        for (var i = analysis.Steps.Count - 1; i >= 0; i--)
        {
            var step = analysis.Steps[i];
            int[] next;
            switch (step)
            {
                // a loop, which nothing here would stop.
                case JumpStep jump when jump.Target <= jump.Offset:
                case BranchStep branch when branch.Else <= branch.Offset:
                case LoopBackStep or GoSubStep or ReturnStep:
                    return false;

                case JumpStep jump:
                    next = [jump.Target];
                    break;

                case BranchStep branch:
                    next = [step.Offset + 1, branch.Else];
                    break;

                case ExitStep:
                    next = [analysis.Length];
                    break;

                default:
                    next = [step.Offset + 1];
                    break;
            }

            // what a step wrote stays written, and the call would be made again: nothing after it gives up.
            if (Writes(step, analysis, directs) && next.Any(offset => givesUp[offset]))
            {
                return false;
            }

            var taken = Takes(step, analysis, directs);
            ends[step.Offset] = taken && next.Any(offset => ends[offset]);
            givesUp[step.Offset] = !taken || MayGiveUp(step, analysis) || next.Any(offset => givesUp[offset]);
        }

        return ends[0];
    }

    /// <summary>
    /// Whether the bare form runs <paramref name="step"/>: it gives up at any other.
    /// </summary>
    /// <param name="step">The step.</param>
    /// <param name="analysis">The procedure.</param>
    /// <param name="directs">For each of its callees, the compiled procedure it calls through its typed entry, or none.</param>
    public static bool Takes(CompiledStep step, ProcedureAnalysis analysis, IReadOnlyList<DirectCall?> directs) => step switch
    {
        JumpStep or ExitStep => true,
        FieldLetStep { Field: var field } when !IsOfAParameter(field) => false,
        LetStep or FieldLetStep or BranchStep => ProcedureAnalysis.Within(step).Skip(1).All(node => TakesNode(node, directs)),
        CallStep call => IsAttempted(call, analysis.Callees[call.Callee], directs[call.Callee])
            && call.Arguments.SelectMany(ProcedureAnalysis.Within).All(node => TakesNode(node, directs)),
        _ => false,
    };

    /// <summary>
    /// Whether <paramref name="call"/> is tried with no activation (<see cref="CompiledActivation.TryBare"/>): a call of a procedure that has a bare form, or
    /// for which that isn't decided yet (one not compiled yet included, <see cref="DirectCall.MayTurnBare"/>), given nothing but scalars and records, whose
    /// answer is let go of or read as the payload it is.
    /// </summary>
    /// <param name="call">The call.</param>
    /// <param name="callee">What it calls.</param>
    /// <param name="direct">The compiled procedure it enters, or none.</param>
    public static bool IsAttempted(CallStep call, CompiledCallee callee, DirectCall? direct)
        => direct is { Bare.Exists: not false } or { Body: null, MayTurnBare: true } && call is { IsOfAMember: false, VariantTarget: null, TextTarget: null }
            && callee is { HoldsWhatItReturns: false, Use: CallUse.Read or CallUse.Statement }
            && !call.Arguments.Where((argument, i) => argument is ElementReferenceNode || callee.Parameters[i] is null && !GivesARecord(argument)).Any();

    /// <summary>
    /// Whether <paramref name="argument"/> gives a record: a variable, or an element of an array of records.
    /// </summary>
    /// <param name="argument">The argument of a call.</param>
    public static bool GivesARecord(PayloadNode argument) => argument is ElementAliasNode or AliasReferenceNode { IsArray: false };

    /// <summary>
    /// Whether <paramref name="call"/>, of a member of an object, is tried with no activation (<see cref="CompiledActivation.TryBareMember"/>): one given
    /// nothing but scalars, whose answer is let go of or read as the payload it is. Which member it calls, and whether that one has a bare form, is the
    /// object's class's to say as the call is made. Not one of a member of what another call returned, an object the statement holds.
    /// </summary>
    /// <param name="call">The call.</param>
    /// <param name="callee">What it was bound to.</param>
    public static bool IsAttemptedOnAnObject(CallStep call, CompiledCallee callee)
        => call is { IsOfAMember: true, ReceiverCall: null, VariantTarget: null, TextTarget: null }
            && callee is { HoldsWhatItReturns: false, Raise: null, Use: CallUse.Read or CallUse.Statement } && !callee.Parameters.Contains(null)
            && !call.Arguments.Any(static argument => argument is ElementReferenceNode);

    private static bool TakesNode(object node, IReadOnlyList<DirectCall?> directs) => node switch
    {
        SlotNode or ResultNode or ConstantNode or KnownNode or ConvertNode or IntegralNode or LogicalNode or PowerNode or CompareNode or NotNode or NegateNode
            or StoreNode or ExtendedCompareNode or ExtendedSignNode or WidenNode or ExtendedOperationNode or ExtendedNegateNode or ExtendedApplyNode
            or ReferenceNode or TemporaryNode => true,
        FieldNode field => IsOfAParameter(field.Field),

        // a call inside an expression, which goes on after it: one that writes nothing.
        CallNode { Receiver: null, WithAt: null, ReceiverField: null, ReceiverCall: null } call => directs[call.Callee] is { Bare: { Exists: true, Writes: false } },
        _ => false,
    };

    // whether the field is one of a record the procedure is given, which the form found as it began: every record is a parameter (MayBeBare), and an element
    // or a With block is none.
    private static bool IsOfAParameter(FieldPath field) => field is { Subscripts: null, IsBlock: false };

    // whether a step the form runs may give up: any but an assignment of what is there already or a branch on it, which evaluates nothing that can fail. A
    // variable given by reference may be held as what compiled code can't read.
    private static bool MayGiveUp(CompiledStep step, ProcedureAnalysis analysis) => step switch
    {
        JumpStep or ExitStep => false,
        LetStep or FieldLetStep or BranchStep => ProcedureAnalysis.Within(step).Skip(1).Any(node => node switch
        {
            ConstantNode or ResultNode or KnownNode or CompareNode or FieldNode => false,
            SlotNode slot => analysis.CellSlots.Contains(slot.Slot),
            _ => true,
        }),
        _ => true,
    };
}
