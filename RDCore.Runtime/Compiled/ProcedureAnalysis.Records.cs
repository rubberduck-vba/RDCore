using RDCore.Runtime.Semantics;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.Runtime.LanguageCore.Binding;
using System.Collections.Immutable;

namespace RDCore.Runtime.Compiled;

/// <remarks>
/// A record parameter or variable is held in the cell its frame holds it in - its holder (<see cref="RecordSlots"/>) - and compiled code
/// reads and writes its fields there (<see cref="RecordOperations"/>). A record that is a field compiled code reaches - <c>this</c> of a class's
/// <c>Private this As TState</c>, a record of a standard module - is held by the cell Me or the session holds it in, found where the interpreter finds it
/// (<see cref="Fields"/>), and its fields read and written there alike: a field of a scalar type, read as a payload of its kind and let-assigned one; a
/// <c>Variant</c> field, read and let-assigned as a Variant variable is; a <c>String</c> field of variable length, read and let-assigned the text as a String
/// variable is; an object field, held in its own cell, which compiled code compares, tests and Sets there as it does an object variable's
/// (<see cref="ObjectFieldOf"/>). A field of a record that is a record itself is a field too, through it, and so is a field of a record that is an element
/// of an array, held by the element's cell (<see cref="RecordElementOf"/>). What is any other type (a fixed-length <c>String</c>, an array, an
/// enumeration) the interpreter reads and writes, and runs each statement that does.
/// </remarks>
internal sealed partial class ProcedureAnalysis
{
    /// <summary>
    /// The slots of the record parameters and variables, in order: each is held in the cell its frame holds it in, which compiled code
    /// finds its fields in.
    /// </summary>
    public IReadOnlyList<int> RecordSlots => [.. _recordSlots];

    private readonly SortedSet<int> _recordSlots = [];

    // a record parameter or variable, held in its frame; or a parameter held in its caller's cell (aliased), which needs no frame of its own.
    private bool TryHoldRecord(VBType? type, int slot, Symbol symbol, bool aliased = false)
    {
        if (type is not VBUserDefinedType || slot < 0)
        {
            return false;
        }

        NeedsFrame |= !aliased;
        _ = _recordSlots.Add(slot);
        _slotSymbols[slot] = symbol;
        return true;
    }

    // a record's type as the session has it now, which its value was made with: a field is found by its place in the value's layout (FieldPath.Root), and the
    // type a variable was bound with can hold older ones.
    private VBUserDefinedType CurrentRecordOf(VBUserDefinedType declared)
        => (_session.Symbols.Defaults as DeclaredVariableDefaults)?.CurrentRecordOf(declared) ?? declared;

    // a record variable of the activation, by its slot; or a record field compiled code reaches (FieldSlotOf) - `this`, of Me's class - by the slot it numbers.
    private int? RecordSlotOf(BoundVariable variable)
    {
        if (variable is { IsAutoInstantiated: false, Slot: { } slot } && ReferenceEquals(slot.Layout, _layout))
        {
            return _recordSlots.Contains(slot.Index) ? slot.Index : null;
        }

        return FieldSlotOf(variable) is { } field && _recordSlots.Contains(field) ? field : null;
    }

    // the argument of a record or array parameter (MS-VBAL §5.3.1.11): a record or array variable the procedure reaches (RecordSlotOf, ArrayOf) of the
    // parameter's declared type, an array of fixed bounds included (RuntimeExpressionEvaluator.IsOfDeclaredType), given by reference, is given its cell,
    // which the parameter is a second name for; so is an element of an array of records of the activation (ElementAliasOf). Any other argument (a field of a
    // record, an array a Variant holds, an array of another declared type) is the interpreter's to give, which makes the call.
    private PayloadNode? AliasArgumentOf(BoundArgument argument)
    {
        if (ElementAliasOf(argument) is { } element)
        {
            return element;
        }

        if (argument is not { Passing: ArgumentPassing.Reference, Value: BoundVariable { IsAutoInstantiated: false } variable }
            || variable.Variable is not ITypedSymbol { ResolvedType: { } declared }
            || !RuntimeExpressionEvaluator.IsOfDeclaredType(argument.Parameter, declared)
            || _withoutGivenFields && !(variable.Slot is { } local && ReferenceEquals(local.Layout, _layout)))
        {
            return null;
        }

        return declared is VBUserDefinedType ? (RecordSlotOf(variable) is { } record ? new AliasReferenceNode(record, IsArray: false) : null)
            : ArrayOf(variable) is { Slot: var array } ? new AliasReferenceNode(array, IsArray: true)
            : null;
    }

    // an element of an array of records compiled code finds, of the parameter's very type, given by reference: found once, as its subscripts are evaluated,
    // which call nothing (ElementPathOf), and given its cell, its array locked while the call runs, as the interpreter's callee frame locks it
    // (CallStackFrame.LocksArray). A record that can hold an object (a Variant, an object) is the interpreter's to give, which counts the references it
    // holds through its cell.
    private ElementAliasNode? ElementAliasOf(BoundArgument argument)
        => argument is { Passing: ArgumentPassing.Reference, Value: { } given } && argument.Parameter.ResolvedType is VBUserDefinedType declared
            && Execution.ObjectReferences.HoldsNoObject(declared)
            && RecordElementOf(given) is ({ Subscripts: { } subscripts, Indexes.Length: 0 } path, var type) && type.Equals(declared)
                ? new ElementAliasNode(path.Holder, subscripts)
                : null;

    // a field of a record of the activation - `r.X`, `r.Inner.X` - and the type it is declared as: a member access of a record, which is bound with no
    // member (BoundMember), the field found by its name in the record's type as the interpreter finds it in the record (EvaluateInstanceField). A field
    // declared As New is made when it is read (MS-VBAL §2.5.1), which is the interpreter's. A member written with no record before the dot, in a record
    // block compiled code opened (`.X`, ProcedureAnalysis.With.cs), is that field of the block's subject: the variable itself (MS-VBAL §5.4.2.21).
    private (FieldPath Path, VBType Type)? RecordFieldOf(BoundNode node)
    {
        if (node is not BoundMember { DeclaredClass: null, Member: null, Arguments: null, IsLateBound: false } member)
        {
            return null;
        }

        FieldPath record;
        VBUserDefinedType recordType;
        switch (member.Owner)
        {
            case null when RecordBlock() is var (subject, subjectType):
                (record, recordType) = (subject, subjectType);
                break;
            case BoundVariable { Variable: ITypedSymbol { ResolvedType: VBUserDefinedType declared } } variable when RecordSlotOf(variable) is { } slot:
                recordType = CurrentRecordOf(declared);
                record = new FieldPath(slot, [], recordType);
                break;
            case BoundMember owner when RecordFieldOf(owner) is ({ } outer, VBUserDefinedType inner):
                (record, recordType) = (outer, inner);
                break;
            case BoundIndex or BoundMember when RecordElementOf(member.Owner) is var (element, elementType):
                (record, recordType) = (element, elementType);
                break;
            default:
                return null;
        }

        var fields = recordType.Fields().ToList();
        var index = fields.FindIndex(field => field.Name.Equals(member.Access.Member.IdentifierName, StringComparison.OrdinalIgnoreCase));
        if (index < 0 || fields[index] is not { ResolvedType: { } type } found || found.GetProperty(SymbolProperties.AutoInstantiated))
        {
            return null;
        }

        return (record with { Indexes = record.Indexes.Add(index) }, type);
    }

    // an element of an array of records compiled code finds (`a(i)`, `r.Items(i)`, `a(i).Items(j)`), as the record a path of fields starts at.
    private (FieldPath Path, VBUserDefinedType Type)? RecordElementOf(BoundNode node)
        => ElementOf(node) is { } index && PlaceTypeOf(index.Callee) is (VBArrayType { ItemType: VBUserDefinedType declared }, _)
            && CurrentRecordOf(declared) is var type && ArrayOf(index.Callee) is { } array && ElementPathOf(index, array, type) is { } path
                ? (path, type) : null;

    // an element of an array of records or of objects, as a path starts at it: found in its array each time what it holds, or a field of it, is read or
    // written, as any element is (ArrayOperations.ElementCell), once the value the statement assigns is evaluated, as the interpreter finds it
    // (AssignField, AssignElementOf). One with a subscript that calls is the interpreter's, which finds it in the array there is once the subscript ran.
    // So is one, in an instruction that calls inside an expression, whose subscript the interpreter would read again after the call (Admits).
    private FieldPath? ElementPathOf(BoundIndex index, CompiledArray array, VBUserDefinedType? record)
    {
        var mark = _reasons.Count;
        if (Subscripts(index) is { } subscripts && !subscripts.Any(MakesACall)
            && (_nesting is null || subscripts.All(Admits)))
        {
            return new FieldPath(array.Slot, [], record) { Subscripts = subscripts };
        }

        ForgetReasonsSince(mark);
        return null;
    }

    // a field read on payloads: one of a scalar type is its payload; one of any other type is not compiled code's to read.
    private PayloadNode? FieldPayload(BoundMember member, (FieldPath Path, VBType Type) field)
    {
        if (ScalarKinds.Of(field.Type) is { } kind)
        {
            return new FieldNode(field.Path, kind);
        }

        Refuse(field.Type is VBVariantType ? IneligibilityKind.VariantOperand : IneligibilityKind.NotAScalar, member.Access.Member.IdentifierName,
            member.Expression.SourceLocation);
        return null;
    }

    // an object held where compiled code finds its cell each time it reads or Sets it: an object field of a record (RecordFieldOf), in the cell the record
    // holds its object in, or an element of an array of objects (`a(i)`, `r.Items(i)`), in the cell the array holds it in.
    private FieldPath? ObjectFieldOf(BoundNode node)
        => RecordFieldOf(node) is var (path, type) ? (IsObjectType(type) ? path : null)
            : ElementOf(node) is { } index && ArrayOf(index.Callee) is { Class: ElementClass.Object } array ? ElementPathOf(index, array, record: null)
            : null;

    // MS-VBAL §5.4.3.8 with a <member-access-expression> target whose owner is a record, as AssignField assigns it: the value let-coerced to the field's
    // declared type, and the field holding it. What a call returns that compiled code does not put in the field itself
    // (TakesWhatIsReturned) is assigned so once the call returned (AssignedCallOf), as a member of an object is, except in an element of an array: the
    // interpreter's assignment would read its subscripts in the frame, where compiled code has not written the variables it holds.
    private CompiledStep? AnalyzeFieldLet(int offset, AssignmentStatementNode assignment)
    {
        var target = (MemberAccessExpressionNode)assignment.Target;
        if (RecordFieldOf(Bind(target)) is not var (path, type))
        {
            Refuse(IneligibilityKind.AssignmentTarget, target.Member.IdentifierName, assignment.SourceLocation);
            return null;
        }

        if (path.Subscripts is null && !TakesWhatIsReturned(assignment) && AssignedCallOf(Bind(assignment.Value), offset) is { } call)
        {
            return call;
        }

        // a Variant is assigned the payload as it is, of its own type (MS-VBAL §5.5.1.2.12).
        if (type is VBVariantType)
        {
            return Dynamic(Bind(assignment.Value)) is { } variant ? new VariantFieldLetStep(offset, path, variant) : null;
        }

        // a String of variable length is assigned the text as it is, as a String variable is (TextLetStep).
        if (IsText(type))
        {
            return Text(Bind(assignment.Value)) is { } text ? new FieldTextLetStep(offset, path, text) : null;
        }

        if (ScalarKinds.Of(type) is not { } kind)
        {
            Refuse(IneligibilityKind.NotAScalar, target.Member.IdentifierName, assignment.SourceLocation);
            return null;
        }

        return PayloadAs(Bind(assignment.Value), kind) is { } value ? new FieldLetStep(offset, path, value) : null;
    }

    // MS-VBAL §5.4.3.8 of a record (§5.5.1.2.8): a record variable or an element of an array of records let another of its type, each found where a field of
    // it is found, as the interpreter lets it in place (LetAssignmentEvaluator: Store, TryLetElementRecord). Any other record (a field that is a record, what
    // a function returns, a Variant) is the interpreter's.
    private RecordLetStep? AnalyzeRecordLet(int offset, AssignmentStatementNode assignment)
    {
        if (WholeRecordOf(Bind(assignment.Target)) is not var (target, type) || WholeRecordOf(Bind(assignment.Value)) is not var (source, _))
        {
            Refuse(IneligibilityKind.AssignmentTarget, assignment.Target.GetType().Name, assignment.SourceLocation);
            return null;
        }

        // a Let counts object references only for a record whose fields can hold an object: CanHoldAnObject is true of every record type, and only the
        // fields tell (ObjectReferences.HoldsNoObject).
        return new RecordLetStep(offset, target, source, !Execution.ObjectReferences.HoldsNoObject(type));
    }

    // a whole record compiled code finds: a record variable of the activation (RecordSlotOf), or an element of an array of records (RecordElementOf).
    private (FieldPath Path, VBUserDefinedType Type)? WholeRecordOf(BoundNode node)
        => node is BoundVariable { Variable: ITypedSymbol { ResolvedType: VBUserDefinedType declared } } variable
            ? (RecordSlotOf(variable) is { } slot && CurrentRecordOf(declared) is var type ? (new FieldPath(slot, [], type), type) : null)
            : RecordElementOf(node);
}
