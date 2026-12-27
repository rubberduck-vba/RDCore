using RDCore.Runtime.LanguageCore.Binding;
using RDCore.Runtime.LanguageCore.Instructions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;

namespace RDCore.Runtime.Compiled;

// what compiled code does of a With block.
internal sealed partial class ProcedureAnalysis
{
    // MS-VBAL §5.4.2.21: the With statement of a block of an object compiled code reads (an object variable of the activation or Me, an object field of
    // one of its records, a New of a class, or a call that returns an object), the block holding the reference it read, as the interpreter holds it
    // (CompiledActivation.TryWith); or of a record variable of the activation or a field path of one (RecordSubjectOf), or an element of an array of
    // records (ElementSubjectOf), where control enters the block only through its With (CompiledActivation.TryWithRecord, CompiledActivation.TryWithElement
    // for an element of an array variable, or the interpreter's With run as a support call). Any other record, a Variant and anything else is the interpreter's statement, which evaluates the
    // block's object and holds it in the frame: what compiled code did not read gives no reason but the statement's own. An object variable declared As
    // New is read too, while it holds an object (WithStep.MakesObject).
    private WithStep? WithOf(Instruction instruction)
    {
        if (instruction is not { Node: WithStatementNode with, End: not null })
        {
            return null;
        }

        var mark = _reasons.Count;
        var target = Bind(with.WithExpression);
        WithStep? step = null;
        if ((RecordSubjectOf(target) ?? ElementSubjectOf(target, instruction.Offset)) is var (subject, type))
        {
            if (EntersOnlyThroughItsWith(instruction))
            {
                _recordBlocks[instruction.Offset] = (subject, type);
                step = new WithStep(instruction.Offset, Source: null) { Record = subject, Element = subject.IsBlock ? ElementOfWith(target) : null };
            }
        }
        else if (ObjectFieldOf(target) is { } field)
        {
            step = new WithStep(instruction.Offset, new ObjectFieldNode(field));
        }
        else if (_nesting is not null && ObjectCallOf(target) is { } call)
        {
            step = new WithStep(instruction.Offset, Source: null) { SourceCall = call };
        }
        else if (target is BoundNew created && NewOf(created) is { } fresh)
        {
            step = new WithStep(instruction.Offset, Source: null) { SourceNew = fresh };
        }
        else if (target is BoundVariable { IsAutoInstantiated: true } made && ObjectSlotOf(made, receiver: true) is { } making)
        {
            step = new WithStep(instruction.Offset, new ObjectSlotOperand(making)) { MakesObject = true };
        }
        else if (target is BoundVariable or BoundInstance && TrySetSource(target, out var slot) && slot is { } held)
        {
            step = new WithStep(instruction.Offset, new ObjectSlotOperand(held));
        }

        if (step is null)
        {
            ForgetReasonsSince(mark);
            return null;
        }

        // an activation without a frame holds the block's object itself, and lets go of it as it returns when the block is left before its End With.
        return step;
    }

    // the record blocks compiled code opens, by the offset of their With statement: each block's subject, as a path from its holder, and its type. `.X` in
    // the block is that field of the subject.
    private readonly Dictionary<int, (FieldPath Subject, VBUserDefinedType Type)> _recordBlocks = [];

    /// <summary>
    /// The holders of the record blocks whose <c>With</c> the interpreter runs (<see cref="FieldPath.IsBlock"/>): each is found in the frame's block, at the
    /// entry and again after the interpreter ran an instruction (<c>CompiledActivation.RecordOfBlock</c>).
    /// </summary>
    public IEnumerable<int> BlockHolders => _recordBlocks.Values.Where(block => block.Subject.IsBlock).Select(block => block.Subject.Holder);

    // the body analyzed, which a record block's entries are looked for in (EntersOnlyThroughItsWith).
    private InstructionList? _list;

    // the record block of the instruction being analyzed, when compiled code opened it; none in any other block, whose `.X` the interpreter finds in the
    // block's state.
    private (FieldPath Subject, VBUserDefinedType Type)? RecordBlock()
        => _enclosingWith is { } opener && _recordBlocks.TryGetValue(opener, out var block) ? block : null;

    // MS-VBAL §5.4.2.21: the subject of a record block compiled code opens (a record variable of the activation, or a field path of one: `With r.Inner`,
    // `With .Inner` in such a block), as a path from its holder; none for an element, or a path through one, or anything else.
    private (FieldPath, VBUserDefinedType)? RecordSubjectOf(BoundNode target)
    {
        if (target is BoundVariable { Variable: ITypedSymbol { ResolvedType: VBUserDefinedType declared } } variable && RecordSlotOf(variable) is { } slot)
        {
            var current = CurrentRecordOf(declared);
            return (new FieldPath(slot, [], current), current);
        }

        return target is BoundMember && RecordFieldOf(target) is ({ IsBlock: false, Subscripts: null } path, VBUserDefinedType type) ? (path, type) : null;
    }

    // MS-VBAL §5.4.2.21: the subject of a record block that is an element of an array of records, or a field path through one (`With a(i)`, `With a(i).P`,
    // `With r.Items(i)`, `With .P` in the block of one), rooted in a variable. Its With evaluates the subscripts once and locks the arrays they subscript
    // (ProcedureExecutor.OpenBlock): compiled code's for an element of an array variable (ElementOfWith), the interpreter's, run as a support call, for any
    // other. Compiled code reads and writes the fields of the record the block holds, its holder.
    private (FieldPath, VBUserDefinedType)? ElementSubjectOf(BoundNode target, int opener)
        => PlaceTypeOf(target) is (VBUserDefinedType type, true) ? (new FieldPath(~opener, [], type), type) : null;

    // the element of a record block's With compiled code finds itself (CompiledActivation.TryWithElement): an element a variable is indexed for (BoundIndex:
    // `With a(i)`, `With a(i, j)`, the array a variable of the activation, or an array field of a module, Me or a Static), found as `a(i).X` finds it
    // (RecordElementOf), whose subscripts call nothing. The block it opens is the one the interpreter's With opens: the element itself, in the block of the
    // array, which it locks. None for an element of an array field (`With r.Items(i)`, `With a(i).Rows(j)`, `With .Rows(i)`, bound as a member given
    // arguments), whose block is the record's and whose locks include the arrays before the field: the interpreter's to find.
    private FieldPath? ElementOfWith(BoundNode target)
        => target is BoundIndex && RecordElementOf(target) is var (element, _) ? element : null;

    // the declared type of a place rooted in a variable or in the record block of the instruction being analyzed, a record's as the session has it now
    // (CurrentRecordOf), and whether its path subscripts an array.
    private (VBType Type, bool Subscripts)? PlaceTypeOf(BoundNode node)
        => DeclaredPlaceTypeOf(node) is not var (type, subscripts) ? null
            : (type is VBUserDefinedType record ? CurrentRecordOf(record) : type, subscripts);

    private (VBType Type, bool Subscripts)? DeclaredPlaceTypeOf(BoundNode node)
    {
        switch (node)
        {
            case BoundVariable { Variable: ITypedSymbol { ResolvedType: { } declared } }:
                return (declared, false);
            case BoundIndex { Callee: var callee }:
                return PlaceTypeOf(callee) is (VBArrayType { ItemType: var item }, _) ? (item, true) : null;
            case BoundMember { DeclaredClass: null, Member: null, IsLateBound: false } member:
                var owner = member.Owner is { } given ? PlaceTypeOf(given) : RecordBlock() is var (subject, type) ? (type, subject.IsBlock) : null;
                if (owner is not (VBUserDefinedType record, var subscripts)
                    || record.Fields().FirstOrDefault(field => field.Name.Equals(member.Access.Member.IdentifierName, StringComparison.OrdinalIgnoreCase))
                        is not { ResolvedType: { } fieldType })
                {
                    return null;
                }

                return member.Arguments is null ? (fieldType, subscripts) : fieldType is VBArrayType { ItemType: var element } ? (element, true) : null;
            default:
                return null;
        }
    }

    // whether control reaches the block of a record only through its With statement, which gives the interpreter its state: a block entered otherwise has
    // none, and `.X` raises 91 there (observed in Excel), which a field bound to the subject would not. Any On Error GoTo a label or Resume Next, any
    // Resume, and any GoSub in the procedure may enter it otherwise (a handler or a return point inside it, after its End With ran too), and so does a
    // jump from outside it to a label inside it, GoTo or a label of an On...GoTo list. A jump out of it does not enter it.
    private bool EntersOnlyThroughItsWith(Instruction opener)
    {
        var items = _list!.Items;
        if (items.Any(item => item.Kind is InstructionKind.OnErrorGoTo or InstructionKind.OnErrorResumeNext or InstructionKind.ResumeCurrentStatement
            or InstructionKind.ResumeNext or InstructionKind.ResumeLabel or InstructionKind.GoSub or InstructionKind.GoSubTable))
        {
            return false;
        }

        var (first, end) = (opener.Offset + 1, opener.End!.Value);
        bool Inside(int? offset) => offset is { } at && at >= first && at < end;
        return !items.Any(item => !Inside(item.Offset) && item.Kind is InstructionKind.Jump or InstructionKind.JumpTable
            && (Inside(item.Target) || item.Targets.Any(Inside)));
    }

    // MS-VBAL §5.4.2.21: the End With of the block opened at the With statement it matches, which compiled code does (CompiledActivation.TryEndWith).
    private static EndWithStep? EndWithOf(Instruction instruction)
        => instruction.Matching is { } opener ? new EndWithStep(instruction.Offset, opener) : null;
}

/// <summary>
/// A <c>With</c> statement of an object (MS-VBAL §5.4.2.21): the block opened at <see cref="CompiledStep.Offset"/> holds the reference held in
/// <see cref="Source"/>, or the object <see cref="SourceCall"/> returns, or the one <see cref="SourceNew"/> makes, until its <c>End With</c>
/// (<c>CompiledActivation.TryWith</c>).
/// </summary>
internal sealed record class WithStep(int Offset, ObjectOperand? Source) : CompiledStep(Offset)
{
    /// <summary>
    /// The call whose object the block holds: made first, and what it returns held by the statement's temporaries until the statement is over.
    /// </summary>
    public ObjectCallNode? SourceCall { get; init; }

    /// <summary>
    /// The <c>New</c> whose object the block holds: made first, and held by the statement's temporaries until the statement is over.
    /// </summary>
    public NewNode? SourceNew { get; init; }

    /// <summary>
    /// Whether <see cref="Source"/> is the slot of an object variable declared <c>As New</c>: one that holds <c>Nothing</c> is read by the interpreter, which
    /// makes the object the variable is given (MS-VBAL §5.2.3.1.4) and holds it (<c>CompiledActivation.TryWith</c>).
    /// </summary>
    public bool MakesObject { get; init; }

    /// <summary>
    /// The record the block is of, as a path from the holder of a record variable of the activation (MS-VBAL §5.4.2.21): the variable itself, with no
    /// index, or a field of it that is a record. The block's state is that record, in the block of the holder's record
    /// (<c>CompiledActivation.TryWithRecord</c>), which compiled code opens only when the interpreter or a debugger is given the activation before its
    /// <c>End With</c> (<c>CompiledActivation.DefersRecordBlock</c>); a member of the block is that field of the subject, bound as the analysis binds it
    /// (<c>ProcedureAnalysis.RecordFieldOf</c>). For an element, or a path through one (<see cref="FieldPath.IsBlock"/>), the holder is the record of the
    /// block the statement opened: compiled code runs the statement for an <see cref="Element"/>, and the interpreter runs it as a support call
    /// for any other.
    /// </summary>
    public FieldPath? Record { get; init; }

    /// <summary>
    /// The element of an array variable a record block is of (<c>With a(i)</c>), as a path from the array with its subscripts: compiled code finds it, and
    /// opens the block of it in the frame, locking the array, only when something needs it (<c>CompiledActivation.DefersElementBlock</c>).
    /// </summary>
    public FieldPath? Element { get; init; }
}

/// <summary>
/// An <c>End With</c> (MS-VBAL §5.4.2.21): the block opened at <see cref="Opener"/> has no object from here on, and what it held is let go of
/// (<c>CompiledActivation.TryEndWith</c>).
/// </summary>
internal sealed record class EndWithStep(int Offset, int Opener) : CompiledStep(Offset);
