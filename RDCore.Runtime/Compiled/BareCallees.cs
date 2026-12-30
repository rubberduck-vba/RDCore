using RDCore.Runtime.LanguageCore.Instructions;
using RDCore.SDK.Model.Symbols.Abstract;
using System.Reflection;

namespace RDCore.Runtime.Compiled;

/// <summary>
/// The second compiled form of a small procedure, called with no activation: a method that works on its arguments and its variables alone, and gives up
/// wherever the typed entry would leave compiled code (<see cref="BareCallees"/>). The call that gave up is made again, from its start, as any call is.
/// </summary>
/// <param name="procedure">The procedure.</param>
/// <param name="list">The body it was compiled from.</param>
internal sealed class BareForm(VBTypeMemberSymbol procedure, InstructionList list)
{
    // how many times a call gives up before the procedure is called as any other is: one whose calls end in an error would be begun twice each time.
    private const int Tries = 4;

    private int _givenUp;

    public VBTypeMemberSymbol Procedure { get; } = procedure;

    public InstructionList List { get; } = list;

    /// <summary>
    /// The method: whether the call was made, given the activation that makes it, the places left for it on the call stack
    /// (<see cref="CompiledActivation.TryBare"/>), the arguments as the typed entry takes them, and where its answer goes. The one being written, until its
    /// type is created.
    /// </summary>
    public MethodInfo Method { get; set; } = null!;

    /// <summary>
    /// The forms a call may run, this one included: what each was compiled from is still what the program has, or the call isn't made
    /// (<see cref="CompiledActivation.TryBare"/>).
    /// </summary>
    public IReadOnlyList<BareForm> Reached { get; set; } = [];

    /// <summary>Whether calls are still made this way.</summary>
    public bool IsTried => _givenUp < Tries;

    /// <summary>A call gave up.</summary>
    public void GiveUp() => Interlocked.Increment(ref _givenUp);

    /// <summary>No call is made this way any more.</summary>
    public void Drop() => Volatile.Write(ref _givenUp, Tries);
}

/// <summary>
/// Which procedures have a second compiled form called with no activation (<see cref="BareForm"/>): a list of what is allowed, which anything else refuses.
/// </summary>
/// <remarks>
/// An activation is there for what looks at it: an error, a debugger, the interpreter. A procedure of scalars that calls nothing else has none of these
/// unless an operation of it fails, and then its bare form gives up before anything it did can be seen.
/// </remarks>
internal static class BareCallees
{
    // what the method declares, and the part of the stack it takes, grows with the number of its operations: few enough of them that the calls made between
    // two looks at what is left of the stack always fit in it (CompiledActivation.MayCallBare).
    private const int MostNodes = 96;

    /// <summary>
    /// Whether the procedure has a bare form.
    /// </summary>
    /// <param name="analysis">The procedure.</param>
    /// <param name="directs">
    /// For each of its callees, the compiled procedure it calls through its typed entry, or none. The procedure itself, when it calls itself, has a bare form
    /// (<see cref="DirectCall.Bare"/>): it does if the rest of it does.
    /// </param>
    public static bool IsBare(ProcedureAnalysis analysis, IReadOnlyList<DirectCall?> directs)
    {
        if (analysis.NeedsFrame || analysis.HandlesErrors || analysis.Loops.Count > 0 || analysis.Selects.Count > 0 || analysis.CellSlots.Count > 0
            || analysis.Fields.Count > 0 || analysis.VariantSlots.Count > 0 || analysis.ObjectSlots.Count > 0 || analysis.TextSlots.Count > 0
            || analysis.RecordSlots.Count > 0 || analysis.AliasSlots.Count > 0
            || analysis.ResultIsObject || analysis.ResultIsText || analysis.ResultIsVariant
            || analysis.Steps.Sum(step => ProcedureAnalysis.Within(step).Count()) > MostNodes)
        {
            return false;
        }

        // from the last instruction to the first, whether the body can come to its end from each without a step that always gives up.
        var ends = new bool[analysis.Length + 1];
        ends[analysis.Length] = true;
        for (var i = analysis.Steps.Count - 1; i >= 0; i--)
        {
            var step = analysis.Steps[i];
            bool From(int offset) => offset <= analysis.Length && ends[offset];
            switch (step)
            {
                // a loop, which nothing here would stop.
                case JumpStep jump when jump.Target <= jump.Offset:
                case BranchStep branch when branch.Else <= branch.Offset:
                case LoopBackStep or GoSubStep or ReturnStep:
                    return false;

                case JumpStep jump:
                    ends[step.Offset] = From(jump.Target);
                    break;

                case BranchStep branch:
                    ends[step.Offset] = Takes(step, analysis, directs) && (From(step.Offset + 1) || From(branch.Else));
                    break;

                case ExitStep:
                    ends[step.Offset] = true;
                    break;

                default:
                    ends[step.Offset] = Takes(step, analysis, directs) && From(step.Offset + 1);
                    break;
            }
        }

        return ends[0];
    }

    /// <summary>
    /// Whether the bare form runs <paramref name="step"/>: it gives up at any other.
    /// </summary>
    public static bool Takes(CompiledStep step, ProcedureAnalysis analysis, IReadOnlyList<DirectCall?> directs) => step switch
    {
        JumpStep or ExitStep => true,
        LetStep or BranchStep => ProcedureAnalysis.Within(step).Skip(1).All(node => TakesNode(node, directs)),
        CallStep call => IsAttempted(call, analysis.Callees[call.Callee], directs[call.Callee])
            && call.Arguments.SelectMany(ProcedureAnalysis.Within).All(node => TakesNode(node, directs)),
        _ => false,
    };

    /// <summary>
    /// Whether <paramref name="call"/> is tried with no activation (<see cref="CompiledActivation.TryBare"/>): a call of a procedure that has a bare form,
    /// whose answer is let go of or read as the payload it is.
    /// </summary>
    /// <param name="call">The call.</param>
    /// <param name="callee">What it calls.</param>
    /// <param name="direct">The compiled procedure it enters, or none.</param>
    public static bool IsAttempted(CallStep call, CompiledCallee callee, DirectCall? direct)
        => direct is { Bare: not null } && call is { IsOfAMember: false, VariantTarget: null, TextTarget: null }
            && callee is { HoldsWhatItReturns: false, Use: CallUse.Read or CallUse.Statement };

    private static bool TakesNode(object node, IReadOnlyList<DirectCall?> directs) => node switch
    {
        SlotNode or ResultNode or ConstantNode or KnownNode or ConvertNode or IntegralNode or LogicalNode or PowerNode or CompareNode or NotNode or NegateNode
            or StoreNode or ExtendedCompareNode or ExtendedSignNode or WidenNode or ExtendedOperationNode or ExtendedNegateNode or ExtendedApplyNode => true,
        CallNode { Receiver: null, WithAt: null, ReceiverField: null, ReceiverCall: null } call => directs[call.Callee] is { Bare: not null },
        _ => false,
    };
}
