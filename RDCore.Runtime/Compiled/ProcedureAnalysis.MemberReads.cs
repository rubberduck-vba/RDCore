using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.Runtime.LanguageCore.Binding;
using RDCore.Runtime.LanguageCore.StdLib.Abstract;
using RDCore.SDK.Runtime.StdLib;

namespace RDCore.Runtime.Compiled;

// what compiled code does of a member of an object read in an expression that is no call of a procedure of the workspace: a scalar public variable, or a
// String one, of an object variable of the activation, of the default instance of a class, or of the object of the enclosing With block; and Err.Number,
// Err.Description and Err.Source.
internal sealed partial class ProcedureAnalysis
{
    // Err.Number (MS-VBAL §6.1.3.2.2.5), of the standard library's Err: the number of the session's error, which compiled code reads where the session
    // holds it, as the error object reads it. Err named otherwise - qualified, or a procedure of the workspace named Err - is the interpreter's.
    private static PayloadNode? ErrNumberOf(BoundMember member) => IsErrMember(member, ErrNumber) ? new ErrNumberNode() : null;

    // Err.Description and Err.Source (MS-VBAL §6.1.3.2.2.1, §6.1.3.2.2.6), of the standard library's Err: the text of the session's error, read where the
    // session holds it, as the error object reads it.
    private static TextNode? ErrTextOf(BoundMember member)
        => IsErrMember(member, ErrDescription) ? new ErrTextNode(Source: false)
            : IsErrMember(member, ErrSource) ? new ErrTextNode(Source: true)
            : null;

    // the library's Err (IStdInformationModule.Err), and the members of its error object compiled code reads, by the members the library declares them as.
    private static readonly string ErrFunction = Target<IStdInformationModule>(nameof(IStdInformationModule.Err), 0);
    private static readonly string ErrNumber = Target<IStdErrClass>(nameof(IStdErrClass.Number), 0);
    private static readonly string ErrDescription = Target<IStdErrClass>(nameof(IStdErrClass.Description), 0);
    private static readonly string ErrSource = Target<IStdErrClass>(nameof(IStdErrClass.Source), 0);
    private static readonly string ErrClear = Target<IStdErrClass>(nameof(IStdErrClass.Clear), 0);

    private static bool IsErrMember(BoundMember member, string target)
        => member is { Owner: BoundName { Symbol: var err }, Member: VBPropertyGetMemberSymbol read, Arguments: null, IsLateBound: false }
            && IsLibraryErr(err) && read.GetProperty(SymbolProperties.ExternalTarget) == target;

    // Err.Clear (MS-VBAL §6.1.3.2.1.1), of the standard library's Err, by its name or qualified.
    private static bool IsErrClear(BoundMember member)
        => member is { Member: VBProcedureMemberSymbol called, Arguments: null, IsLateBound: false }
            && member.Owner switch
            {
                BoundName { Symbol: var err } => IsLibraryErr(err),
                BoundQualifiedName { Member: var err } => IsLibraryErr(err),
                _ => false,
            }
            && called.GetProperty(SymbolProperties.ExternalTarget) == ErrClear;

    private static bool IsLibraryErr(Symbol symbol)
        => symbol is VBFunctionMemberSymbol err && StandardLibrary.IsLibraryMember(err) && err.GetProperty(SymbolProperties.ExternalTarget) == ErrFunction;

    /// <summary>
    /// The public variables of objects the body reads, by the number compiled code knows each by: each as it is written, and the kind it is read in.
    /// </summary>
    public IReadOnlyList<CompiledMemberField> MemberFields => _memberFields;

    private readonly List<CompiledMemberField> _memberFields = [];

    // a scalar public variable of an object declared as a class, read (MS-VBAL §5.6.12): the variable the object's class has for it is found when it is read
    // (CompiledActivation.TryReadMemberField), as the interpreter finds it (EvaluateBoundMember), and read in its cell. One of Me's own class, named through
    // Me, is read in the slot its bare name has (OwnVariableOf). Given arguments, it is an array the arguments index, which is the interpreter's. A variable
    // of what a call returns (`S.Pos.Y`) is read once the call is made (ObjectCallOf).
    private PayloadNode? MemberFieldOf(BoundMember member)
    {
        if (member is not { DeclaredClass: not null, Member: VBModuleFieldVariableMemberSymbol field, Arguments: null, IsLateBound: false }
            || ScalarKinds.Of(field.ResolvedType) is not { } kind)
        {
            return null;
        }

        if (OwnVariableOf(member, field) is { } own && SlotOf(own) is { } slot)
        {
            return new SlotNode(slot, kind);
        }

        var receiver = ReceiverOf(member);
        ObjectCallNode? returned = null;
        if (receiver is null && (member.Owner is not { } owner || (returned = ObjectCallOf(owner)) is null))
        {
            return null;
        }

        var number = _memberFields.Count;
        _memberFields.Add(new CompiledMemberField(member, kind));
        return new MemberFieldNode(number, receiver?.Slot, kind) { WithAt = receiver?.WithAt, ReceiverField = receiver?.Field, ReceiverCall = returned };
    }

    // a String public variable of variable length of an object declared as a class, read as a scalar one is (MemberFieldOf): the text its cell holds
    // (CompiledActivation.TryReadMemberText).
    private TextNode? MemberTextOf(BoundMember member)
    {
        if (member is not { DeclaredClass: not null, Member: VBModuleFieldVariableMemberSymbol field, Arguments: null, IsLateBound: false }
            || !IsText(field.ResolvedType))
        {
            return null;
        }

        if (OwnVariableOf(member, field) is { } own && TextValueSlotOf(own) is { } slot)
        {
            return new TextSlotNode(slot);
        }

        if (ReceiverOf(member) is not { } receiver)
        {
            return null;
        }

        var number = _memberFields.Count;
        _memberFields.Add(new CompiledMemberField(member, default));
        return new MemberTextNode(number, receiver.Slot) { WithAt = receiver.WithAt, ReceiverField = receiver.Field };
    }

    // a public variable of the procedure's own class named through Me (`Me.N`), as its bare name is bound: the variable of the object the activation is a call
    // on, which has one slot whichever way it is named (FieldSlotOf). Asked only for a scalar or a String, which no As New declares, and only to read or assign
    // it: given to a parameter passed by reference, Me.N is a copy, where N is the variable (MS-VBAL §5.3.1.11).
    private BoundVariable? OwnVariableOf(BoundMember member, VBModuleFieldVariableMemberSymbol field)
        => MeSlotOf(member.Owner) is null ? null : new BoundVariable(member.Access.Member, field, Slot: null, IsAutoInstantiated: false);

    // the object a member is read, assigned or called on, as compiled code reaches it: the object of the enclosing With block, Me, an object variable of the
    // activation or the default instance of a class, by its slot, the object an object field of a record or an element of an array holds, or the object the
    // function result holds, named by the function's own name (`F.Size = Size` inside F), by SetStep.Result in place of a slot. An object variable declared As
    // New is one too: while it holds Nothing, compiled code finds no object (CompiledActivation.CanCallMember, MemberFieldIn, LibraryReceiverIn) and the
    // interpreter reads it, which makes the object (MS-VBAL §5.2.3.1.4). None for any other owner. A variable of the default instance is given its field slot
    // here, so a caller asks once nothing else rules the member out.
    private ObjectReceiver? ReceiverOf(BoundMember member) => member.Owner switch
    {
        null => _enclosingWith is { } opener ? new ObjectReceiver(WithAt: opener) : null,
        BoundInstance instance => MeSlotOf(instance) is { } me ? new ObjectReceiver(Slot: me) : null,
        BoundVariable variable => ObjectSlotOf(variable, receiver: true) is { } slot ? new ObjectReceiver(Slot: slot) : null,
        BoundMember or BoundIndex => ObjectFieldOf(member.Owner) is { } place ? new ObjectReceiver(Field: place) : null,
        BoundName { Symbol: var function } when IsOwnObjectResult(function) => new ObjectReceiver(Slot: SetStep.Result),
        _ => null,
    };

    // where an object a member is reached on is: in the slot of an object variable of the activation or of Me, or in the function result's cell
    // (Slot is SetStep.Result); the object of the enclosing With block opened at WithAt; or held in an object field of a record or an element of an array
    // (Field). One of the three is set.
    private readonly record struct ObjectReceiver(int? Slot = null, int? WithAt = null, FieldPath? Field = null);
}
