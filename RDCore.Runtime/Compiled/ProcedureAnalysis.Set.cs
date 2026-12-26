using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.Frames;
using RDCore.Runtime.LanguageCore.Instructions;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.Runtime.LanguageCore.Binding;

namespace RDCore.Runtime.Compiled;

// what compiled code does of a Set statement.
internal sealed partial class ProcedureAnalysis
{
    // MS-VBAL §5.4.3.9: a Set compiled code assigns (SetStep), or else the interpreter's statement, run as a support call (SupportCallStep) - what is
    // given is a call, a member of an object, New, or anything else the interpreter evaluates, or what is assigned is a WithEvents variable, a parameter
    // passed by reference, or anything else the interpreter assigns. A Property Set of an object, or of the class whose code runs, is called by compiled code
    // (AccessorCallOf, OwnAccessorCallOf).
    private CompiledStep? AnalyzeSet(Instruction instruction, AssignmentStatementNode assignment)
    {
        var mark = _reasons.Count;
        if (assignment.Target is MemberAccessExpressionNode && AccessorCallOf(instruction.Offset, assignment, isSet: true) is { } accessor)
        {
            return accessor;
        }

        if (OwnAccessorCallOf(instruction.Offset, assignment, isSet: true) is { } ownAccessor)
        {
            return ownAccessor;
        }

        return SetOf(instruction.Offset, assignment) is { } set ? set : SupportCallOf(instruction, mark);
    }

    // a Set compiled code assigns, as ExecuteSetAssignment assigns: an object variable of the activation - neither Me nor a parameter passed by reference,
    // whose cell is its caller's, or an object field it reaches, or the function result variable of a function returning an object; or an object field of a
    // record or an element of an array of objects, in its own cell (SetStep.Place), found once what it is given is evaluated, as the interpreter finds it
    // (SetField, AssignElementOf). What it is given (TryObjectSource) is Set-coerced to the declared type of what it is assigned to, at run time
    // (CompiledActivation.TrySet). A WithEvents variable has its handlers detached and attached again by the Set, which is the interpreter's. An object
    // variable declared As New is assigned too: a Set does not read the variable, and reading it is what makes its object (MS-VBAL §5.2.3.1.4), so the
    // variable holds what it is given, Nothing included, until it is next read. The default instance of a class is assigned where ObjectSlotOf finds it for a
    // read.
    private SetStep? SetOf(int offset, AssignmentStatementNode assignment)
    {
        int? target = null;
        var place = ObjectFieldOf(Bind(assignment.Target));
        if (place is null && assignment.Target is not SimpleNameExpressionNode)
        {
            Refuse(IneligibilityKind.AssignmentTarget, assignment.Target.GetType().Name, assignment.SourceLocation);
            return null;
        }

        switch (Bind(assignment.Target))
        {
            case not null when place is not null:
                break; // SetStep.Place
            case BoundName { Symbol: var function } when IsOwnObjectResult(function):
                target = SetStep.Result;
                break;
            case BoundVariable variable when ObjectSlotOf(variable, receiver: variable.Variable is not VBPredeclaredInstanceSymbol) is { } slot
                && slot != MeSlot && !IsPassedByReference(slot) && !variable.Variable.GetProperty(SymbolProperties.WithEvents):
                target = slot;
                break;
            default:
                Refuse(IneligibilityKind.AssignmentTarget, ((SimpleNameExpressionNode)assignment.Target).IdentifierName, assignment.SourceLocation);
                return null;
        }

        return TryObjectSource(Bind(assignment.Value), out var source) ? new SetStep(offset, target, source) { Place = place } : null;
    }

    /// <summary>
    /// The <c>New</c> expressions whose objects compiled code makes (of a <c>Set</c>, a <c>With</c>, an object argument), by the number compiled code knows
    /// each by (<see cref="NewNode.Made"/>).
    /// </summary>
    public IReadOnlyList<BoundNew> News => _news;

    private readonly List<BoundNew> _news = [];

    // a New inside an instruction that calls (NestingOf), whose object compiled code makes, numbered among the body's; null when the interpreter is to make
    // it.
    private NewNode? NewOf(BoundNew created)
    {
        if (_nesting is null || KnownOperands.IndexOf(_nesting, created.Expression) is not (>= 0 and var syntax))
        {
            return null;
        }

        _news.Add(created);
        return new NewNode(_news.Count - 1, syntax);
    }

    private bool IsPassedByReference(int slot) => _slotSymbols[slot] is VBParameterSymbol { ParameterKind: var kind } && RuntimeProcedureInvoker.IsByRef(kind);

    // what a Set is given: an object field of a record or an element of an array, read in its own cell; a function, or a function or Property Get member of an
    // object, that returns an object, whose call compiled code makes (ObjectCallOf), what it returned held by the statement's temporaries; a New of a class,
    // whose object compiled code makes as the interpreter makes it (CompiledActivation.New), the statement's temporary until it is over; or an object variable,
    // Me, or Nothing (none), as TrySetSource reads them. Anything else is refused.
    private bool TryObjectSource(BoundNode value, out ObjectOperand? source)
    {
        source = ObjectFieldOf(value) is { } place ? new ObjectFieldNode(place)
            : _nesting is not null && ObjectCallOf(value) is { } call ? new ObjectCallOperand(call)
            : value is BoundNew created && NewOf(created) is { } made ? new NewOperand(made)
            : null;
        if (source is not null)
        {
            return true;
        }

        if (!TrySetSource(value, out var slot))
        {
            return false;
        }

        source = slot is { } held ? new ObjectSlotOperand(held) : null;
        return true;
    }

    // what a Set is given that compiled code reads, as an object argument is (TryHeldObject); anything else is refused.
    private bool TrySetSource(BoundNode value, out int? slot)
    {
        if (TryHeldObject(value, out slot))
        {
            return true;
        }

        _ = Unsupported(value);
        return false;
    }
}

/// <summary>
/// A <c>Set</c> of <see cref="Target"/> (an object slot, or the function result variable, <see cref="Result"/>), or of <see cref="Place"/>, to the object
/// <see cref="Source"/> holds, or to <c>Nothing</c> when it is none. What a call returns, or a <c>New</c> makes, is made first, and held by the statement's
/// temporaries until the statement is over.
/// </summary>
internal sealed record class SetStep(int Offset, int? Target, ObjectOperand? Source) : CompiledStep(Offset)
{
    /// <summary>
    /// The object field of a record or the element of an array that is <c>Set</c>; none for a <see cref="Target"/>.
    /// </summary>
    public FieldPath? Place { get; init; }

    /// <summary>
    /// The <see cref="Target"/> of a <c>Set</c> of the function result variable.
    /// </summary>
    public const int Result = -1;
}
