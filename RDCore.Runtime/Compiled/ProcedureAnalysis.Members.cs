using RDCore.Runtime.Execution;
using RDCore.SDK.Semantics;
using RDCore.Runtime.LanguageCore.Instructions;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Semantics.Statements;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.Runtime.LanguageCore.Binding;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.Runtime.LanguageCore.Symbols;
using System.Collections.Immutable;

namespace RDCore.Runtime.Compiled;

/// <remarks>
/// A <c>Let</c> of a member of an object declared as a class (an object variable compiled code holds, <c>Me</c>, or the object of the enclosing
/// <c>With</c> block) is assigned as the interpreter assigns it (<c>CompiledActivation.LetMember</c>): the value is evaluated by compiled code, and the
/// member found on the object and assigned by the interpreter's own assignment, a field or a <c>Property Let</c>. A scalar public variable is written by
/// compiled code, and so is a <c>String</c> one named through <c>Me</c> (<see cref="MemberFieldLetOf"/>). A <c>Property Let</c> or <c>Property Set</c> of
/// an object variable compiled code holds, of <c>Me</c>, of the object an object field of one of its records holds, or of the object of the enclosing
/// <c>With</c> block, is called by compiled code, as a member is (<see cref="AccessorCallOf"/>), and so is one of the class whose code runs, named alone
/// (<see cref="OwnAccessorCallOf"/>). A member of the object of a <c>With</c> block
/// is called as a member of an object variable is, the object the one the interpreter holds for the block: the <c>With</c> statement is the
/// interpreter's, which evaluates and holds it. A member of any other object (what a call or a property returns, an <c>Object</c>, a control of a form) is
/// assigned by the interpreter too, given a value that calls nothing (<see cref="FoundMemberLetOf"/>).
/// </remarks>
internal sealed partial class ProcedureAnalysis
{
    // the With block of the instruction being analyzed, by the offset of its With statement, and the block's expression; none outside one.
    private int? _enclosingWith;
    private ExpressionNode? _withExpression;

    // the expressions of the With blocks the instruction is in, outermost first, which a member of the innermost one is bound in (Bind), and the context an
    // expression of the block is typed in: the interpreter's (ProcedureExecutor.ResolveContext) without the object the block holds.
    private ImmutableArray<ExpressionNode> _withExpressions;
    private RuntimeEvaluationContext _blockContext;

    private void EnterBlockOf(InstructionList list, Instruction instruction)
    {
        _enclosingWith = instruction.EnclosingWith;
        _withExpression = instruction.EnclosingWith is { } opener ? (list.Items[opener].Node as WithStatementNode)?.WithExpression : null;
        _withExpressions = instruction.EnclosingWith is { } enclosing ? list.WithExpressionsOf(enclosing) : default;
        _blockContext = new RuntimeEvaluationContext(_procedure.Uri, EnclosingWithTargetExpression: _withExpression, EnclosingWithExpressions: _withExpressions);
    }

    // whether a member access is a member of an object compiled code reaches, declared as a class, not late-bound: of an object variable it holds, of Me, of
    // the object an object field of a record or an element of an array holds, of the function's own result, or of the object of the enclosing With block, whose
    // expression is declared as a class. A record's own field, and a member of anything else, is not. A member of an object variable declared As New is one:
    // compiled code assigns it while the variable holds an object, and while the variable holds Nothing the interpreter assigns it, which makes the object
    // (MS-VBAL §5.2.3.1.4).
    private bool IsMemberOfAnObject(BoundNode node)
        => node is BoundMember { IsLateBound: false, Arguments: null } member && ReceiverOf(member) is not null && member.Owner switch
        {
            null => _withExpression is { } with && _evaluator.DeclaredTypeOf(_session, with, _blockContext) is VBClassType,
            BoundVariable variable => variable.Variable is SDK.Model.Symbols.Abstract.ITypedSymbol { ResolvedType: VBClassType },
            BoundInstance => true,
            BoundMember or BoundIndex => PlaceTypeOf(member.Owner) is (VBClassType, _),
            BoundName => _procedure is VBReturningMemberSymbol { ResolvedType: VBClassType },
            _ => false,
        };

    // MS-VBAL §5.4.3.8 with a <member-access-expression> target that is a member of an object (IsMemberOfAnObject), as AssignValue assigns it: the value
    // evaluated, then the object, and the member found on it assigned the value let-coerced - a field - or called with it - a Property Let. What a function
    // returns is given to the Property Let, or written in the public variable, by compiled code (TakesWhatIsReturned); where neither is compiled code's, it
    // is assigned so once the call returned (AssignedCallOf), except to a member of an object that a field of an element of an array of records holds, for
    // the reason given at AnalyzeFieldLet. Any other value is one compiled code evaluates on payloads (MemberValueOf).
    private CompiledStep? MemberLetOf(int offset, AssignmentStatementNode assignment)
    {
        var assigned = Bind(assignment.Value);
        if (TakesWhatIsReturned(assignment))
        {
            return AccessorCallOf(offset, assignment, isSet: false) ?? MemberFieldLetOf(offset, assignment, assigned);
        }

        if (ReceiverOf((BoundMember)Bind(assignment.Target)) is not { Field.Subscripts: not null } && AssignedCallOf(assigned, offset) is { } call)
        {
            return call;
        }

        if (AccessorCallOf(offset, assignment, isSet: false) is { } accessor)
        {
            return accessor;
        }

        if (MemberFieldLetOf(offset, assignment, assigned) is { } field)
        {
            return field;
        }

        return MemberValueOf(assignment, assigned) is { } value ? new MemberLetStep(offset, value) : null;
    }

    // MS-VBAL §5.4.3.8 with a <member-access-expression> target that is a member of an object compiled code does not reach (IsMemberOfAnObject says not): of
    // what a call, a property or a default member returns, or of an Object. LetMember evaluates the value, then finds the object. A constant is assigned here,
    // which no code changes. A member bound late, of an Object, is given a variable as itself, read once its object is found (RD-VBAL §5.3.1.11): any other
    // value is assigned here only when finding the object runs no code (IsFoundWithoutRunningCode), which could change it. A member bound early is given the
    // value as it is before the object is found (observed in Excel for a call; the interpreter reads a variable after). The calls among the arguments of an
    // owner are made ahead of the value (ArgumentOrder.TargetCallsIn), so such an owner is assigned only a constant, and only when a single list of arguments
    // calls, since several are not evaluated in the order the owner alone is. An extended value is the interpreter's: it converts one to the type of a member
    // bound early from its 80 bits, which a payload does not keep, and gives a member bound late what is stored in the type of the expression. A value that
    // calls is the interpreter's too. The reasons this found are not the statement's.
    private MemberLetStep? FoundMemberLetOf(int offset, AssignmentStatementNode assignment)
    {
        if (Bind(assignment.Target) is not BoundMember { Arguments: null, Owner: { } owner } target)
        {
            return null;
        }

        var lateOwnerRunsCode = false;
        if (target.DeclaredClass is null)
        {
            var type = _evaluator.DeclaredTypeOf(_session, owner.Expression, new RuntimeEvaluationContext(_procedure.Uri));
            if (type is not (VBClassType or VBObjectType))
            {
                return null;
            }

            lateOwnerRunsCode = type is VBObjectType && !IsFoundWithoutRunningCode(owner);
        }

        var assigned = Bind(assignment.Value);
        if (ArgumentOrder.ContainsCall(assigned) || IsExtended(assigned) || ArgumentListsThatCall(owner) is not { } calling || calling > 1)
        {
            return null;
        }

        var mark = _reasons.Count;
        if (Dynamic(assigned) is { } value && (value is VariantOfNode { Value: ConstantNode } || calling == 0 && !lateOwnerRunsCode))
        {
            return new MemberLetStep(offset, value);
        }

        ForgetReasonsSince(mark);
        return null;
    }

    // whether an object is found without running any code: a variable or a parameter, a record's field, or an element of what is declared an array, each part
    // before it one of these too and each subscript a literal, a Const named alone or a variable of a number type. Anything else may call: a member of
    // an object, what is indexed and isn't an array, a subscript that is an object or a Variant holding one.
    private bool IsFoundWithoutRunningCode(BoundNode node) => node switch
    {
        BoundVariable => true,
        BoundMember { Owner: { } record } field => PlaceTypeOf(field) is not null && IsFoundWithoutRunningCode(record)
            && (field.Arguments?.Arguments.All(subscript => IsPlainSubscript(Bind(subscript))) ?? true),
        BoundIndex element => PlaceTypeOf(element) is not null && IsFoundWithoutRunningCode(element.Callee) && element.Arguments.All(IsPlainSubscript),
        _ => false,
    };

    private static bool IsPlainSubscript(BoundNode node)
        => node is BoundLiteral or BoundName { Symbol: VBLocalConstantSymbol or VBConstantMemberSymbol }
            or BoundVariable { Variable: ITypedSymbol { ResolvedType: VBNumericType } };

    // how many lists of arguments of the owner of a member make a call, from what the owner starts with to the member it ends with; none known for an owner
    // of another form.
    private int? ArgumentListsThatCall(BoundNode? owner) => owner switch
    {
        null or BoundVariable or BoundInstance or BoundName or BoundQualifiedName => 0,
        BoundMember { Arguments: { } written, BoundArguments: null } late
            => ArgumentListsThatCall(late.Owner) + (written.Arguments.Any(argument => ArgumentOrder.ContainsCall(Bind(argument))) ? 1 : 0),
        BoundMember member => ArgumentListsThatCall(member.Owner) + (member.BoundArguments?.Any(MakesACall) ?? false ? 1 : 0),
        BoundIndex index => ArgumentListsThatCall(index.Callee) + (index.Arguments.Any(ArgumentOrder.ContainsCall) ? 1 : 0),
        BoundCall { BoundArguments: { } arguments } => arguments.Any(MakesACall) ? 1 : 0,
        _ => null,
    };

    private static bool MakesACall(BoundArgument argument)
        => argument.Value is { } value && ArgumentOrder.ContainsCall(value) || argument.Elements.Any(ArgumentOrder.ContainsCall);

    // MS-VBAL §5.4.3.8 with a <member-access-expression> target that is a scalar public variable of an object declared as a class, of an object variable of
    // the activation, of the default instance of a class, of an object field of one of its records, or of the object of the enclosing With block: the value
    // let-coerced to the variable's kind by compiled code, then written in the cell the object's class has for it, found each time the statement runs
    // (CompiledActivation.TryLetMemberField) as the interpreter finds it. The value is evaluated before the object, as the interpreter evaluates it. A scalar
    // or a String variable of Me's own class, named through Me, is assigned in the slot its bare name has (OwnVariableOf). A value compiled code does not
    // evaluate, of the variable's kind or as text, is the interpreter's.
    private CompiledStep? MemberFieldLetOf(int offset, AssignmentStatementNode assignment, BoundNode assigned)
    {
        if (Bind(assignment.Target) is not BoundMember { DeclaredClass: not null, Member: VBModuleFieldVariableMemberSymbol field, Arguments: null, IsLateBound: false } member)
        {
            return null;
        }

        var mark = _reasons.Count;
        var own = OwnVariableOf(member, field);
        if (own is not null && IsText(field.ResolvedType) && TextValueSlotOf(own) is { } textSlot)
        {
            if (Text(assigned) is { } text)
            {
                return new TextLetStep(offset, textSlot, text);
            }

            ForgetReasonsSince(mark);
            return null;
        }

        if (ScalarKinds.Of(field.ResolvedType) is not { } kind || ReceiverOf(member) is not { } receiver)
        {
            return null;
        }

        var ownSlot = own is null ? null : SlotOf(own);
        if (PayloadAs(assigned, kind) is not { } value)
        {
            ForgetReasonsSince(mark);
            return null;
        }

        if (ownSlot is { } slot)
        {
            return new LetStep(offset, slot, value) { IsMember = true };
        }

        var number = _memberFields.Count;
        _memberFields.Add(new CompiledMemberField(member, kind));
        return new MemberFieldLetStep(offset, number, receiver.Slot, value) { WithAt = receiver.WithAt, ReceiverField = receiver.Field };
    }

    // a value the interpreter's assignment is given (MemberLetStep): of its own type, but an extended intermediate let to a member of a scalar type, which
    // is converted to it here, once, from its 80 bits (MS-VBAL §5.6.9.3), as the interpreter converts it. The member is the Property Let's value parameter,
    // or else the public variable; with neither, the statement is the interpreter's.
    private VariantNode? MemberValueOf(AssignmentStatementNode assignment, BoundNode assigned)
    {
        if (!IsExtended(assigned))
        {
            return Dynamic(assigned);
        }

        var target = (BoundMember)Bind(assignment.Target);
        var type = (target.DeclaredClass ?? DeclaredClassOf(target)) is { } declared
            && AccessorOf(declared, target.Access.Member.IdentifierName, isSet: false) is { } accessor
                ? MemberParameters.Of(accessor) is [.., var value] ? value.ResolvedType : null
                : (target.Member as VBModuleFieldVariableMemberSymbol)?.ResolvedType;
        return type is null ? null
            : ScalarKinds.Of(type) is not { } kind ? Dynamic(assigned)
            : PayloadAs(assigned, kind) is { } converted ? new VariantOfNode(converted) : null;
    }

    // MS-VBAL §5.4.3.8, §5.4.3.9 with a <member-access-expression> target that is a property of an object variable of the activation, of Me, of the object an
    // object field of one of its records holds, or of the object of the enclosing With block, declared as a class: its Property Let, or its Property Set,
    // called by compiled code as InvokeAssignment calls it, with the value as its last argument, given as a value whatever the parameter's passing, and the
    // activation located at its statement while it runs. The value is evaluated before the object is read, and a field's object is read where the record
    // holds it, once the value is evaluated (MS-VBAL §5.4.3.9): a call in the value may put another object in the field. It is the member
    // of the class the object is declared as, and of an object of a class that implements it as an interface, the implementing one (CompiledActivation.MemberOf). A
    // property indexed by arguments, and one whose value parameter compiled code passes nothing to, is the interpreter's to assign; the reasons this found
    // are not the statement's. A property with no Property Get is bound with no class, as a member read is (ExpressionBinder.InvocableMember): its class is
    // the one the object is declared as. An object variable declared As New is called on while it holds an object; while it holds Nothing the interpreter
    // assigns the property, and makes the object (CompiledActivation.CanCallMember).
    private CallStep? AccessorCallOf(int offset, AssignmentStatementNode assignment, bool isSet)
    {
        if (Bind(assignment.Target) is not BoundMember { IsLateBound: false, Arguments: null } target
            || (target.DeclaredClass ?? DeclaredClassOf(target)) is not { } declared
            || AccessorOf(declared, target.Access.Member.IdentifierName, isSet) is not { } accessor
            || ValueParameterOf(accessor, assignment.Value, isSet) is not { } valueParameter
            || ReceiverOf(target) is not { } receiver)
        {
            return null;
        }

        return AccessorCallWith(accessor, valueParameter, offset, assignment, target with { Member = accessor, DeclaredClass = declared }, receiver.Slot) is { } call
            ? call with { WithAt = receiver.WithAt, ReceiverField = receiver.Field }
            : null;
    }

    // MS-VBAL §5.4.3.8, §5.4.3.9 with a target that is a property of the class whose code runs, named alone (`Size = 3`): its Property Let, or its Property
    // Set, a Private one included, called on Me as itself (CompiledCallee.CallsOwnMember) with the value as AccessorCallOf gives it. A property of a standard
    // module is the interpreter's to assign. The interpreter converts an extended value to the type the property reads as, before it is given to the
    // parameter; a property that reads as another type, or that has no Property Get, is the interpreter's to assign such a value.
    private CallStep? OwnAccessorCallOf(int offset, AssignmentStatementNode assignment, bool isSet)
        => OwnPropertyOf(Bind(assignment.Target)) is { } property
            && LetAssignmentEvaluator.AccessorOf(_session, property, isSet) is { } accessor
            && ValueParameterOf(accessor, assignment.Value, isSet) is { } valueParameter
            && OwnMemberReceiver(accessor, assignment.Target) is { } me
            && (!IsExtended(Bind(assignment.Value)) || (property as VBPropertyGetMemberSymbol)?.ResolvedType == valueParameter.ResolvedType)
                ? AccessorCallWith(accessor, valueParameter, offset, assignment, site: null, me)
                : null;

    // the property of the class whose code runs that a name is, assigned by its accessor: none when the name is the procedure's own, which is the result
    // variable in a Property Get (MS-VBAL §5.3.1).
    private VBTypeMemberSymbol? OwnPropertyOf(BoundNode target)
        => target is BoundName { Name: var name, Symbol: IVBPropertyMemberSymbol and VBTypeMemberSymbol property } && !IsOwnFunction(property)
            && OwnMemberReceiver(property, name) is not null
                ? property
                : null;

    // the parameter an accessor of an object takes the value by, when it is the only one after Me, takes an object for a Set and any other value for a Let, and
    // compiled code gives it the value.
    private VBParameterSymbol? ValueParameterOf(VBTypeMemberSymbol accessor, ExpressionNode value, bool isSet)
        => MemberParameters.Of(accessor) is [{ IsImplicitMe: true }, var parameter] && IsObjectType(parameter.ResolvedType) == isSet
            && ConvertsWithoutDeclining(value, parameter)
                ? parameter
                : null;

    // the call of an accessor with the value of the assignment; the reasons found when compiled code does not make it are not the statement's.
    private CallStep? AccessorCallWith(VBTypeMemberSymbol accessor, VBParameterSymbol valueParameter, int offset, AssignmentStatementNode assignment,
        BoundMember? site, int? receiver)
    {
        var mark = _reasons.Count;
        var value = new BoundArgument(valueParameter, ArgumentPassing.Value, assignment.Value, Bind(assignment.Value), Plan: null, Elements: []);
        var call = CallWith(accessor, [valueParameter], [value], CallStep.NoResult, offset, CallUse.Statement, resultKind: null, site, receiver, at: null);
        if (call is null)
        {
            ForgetReasonsSince(mark);
        }

        return call;
    }

    // whether compiled code converts the value to the kind of the parameter without declining, whatever value of its declared type it is, short of one out of
    // the parameter's range, which is an error the interpreter raises (PayloadOperations.DeclinesOnlyOutOfRange). What it would decline (a Currency to an
    // integer type, a Variant, a Date) it hands the interpreter to assign, as any member's (MemberLetStep). An object parameter's value is Set-coerced, and
    // declines nothing. A String parameter of variable length is given the value's text: compiled code evaluates it (TextArgumentNode), or leaves the
    // assignment to the interpreter.
    private bool ConvertsWithoutDeclining(ExpressionNode value, VBParameterSymbol parameter)
    {
        if (IsObjectType(parameter.ResolvedType) || IsText(parameter.ResolvedType))
        {
            return true;
        }

        if (ScalarKinds.Of(parameter.ResolvedType) is not { } to
            || _evaluator.DeclaredTypeOf(_session, value, new RuntimeEvaluationContext(_procedure.Uri)) is not { } declared || ScalarKinds.Of(declared) is not { } from)
        {
            return false;
        }

        return PayloadOperations.DeclinesOnlyOutOfRange(from, to);
    }

    // the class the object a member is assigned of is declared as: of the object variable, or of the target of the enclosing With block, as the binder
    // finds it for a member read (ExpressionBinder.OwnerOf).
    private VBClassModuleSymbol? DeclaredClassOf(BoundMember target)
        => (target.Access.Owner ?? _withExpression) is { } owner
            && _evaluator.DeclaredTypeOf(_session, owner, _blockContext) is VBClassType { Symbol: var snapshot }
            ? VBProjectSymbol.ResolveClass(_session.Symbols.Resolver, snapshot) ?? snapshot
            : null;

    // the Property Let, or the Property Set, of the name, of the class, that the procedure's project reaches (MS-VBAL §5.3.1.1): a Friend one of another
    // project's class is not, and the interpreter refuses the assignment as it refuses one through a Private accessor.
    private VBTypeMemberSymbol? AccessorOf(VBClassModuleSymbol declared, string name, bool isSet)
        => PropertyBinding.Bind(
                ProjectVisibility.MembersSeenFrom(declared.DefaultInterfaceMembers, declared, ProjectVisibility.ProjectOf(_session.Symbols, _procedure.Uri))
                    .Where(candidate => string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase)),
                isSet ? PropertyUse.SetTarget : PropertyUse.LetTarget) is (VBPropertyLetMemberSymbol or VBPropertySetMemberSymbol) and var accessor
            ? accessor
            : null;
}

/// <summary>
/// A <c>Let</c> of a member of an object (MS-VBAL §5.4.3.8): <see cref="Value"/> evaluated by compiled code, then assigned by the interpreter's own
/// assignment as a support call (<c>CompiledActivation.LetMember</c>).
/// </summary>
internal sealed record class MemberLetStep(int Offset, VariantNode Value) : CompiledStep(Offset);

/// <summary>
/// A <c>Let</c> of the scalar public variable numbered <see cref="Field"/> among the body's (MS-VBAL §5.4.3.8): <see cref="Value"/>, of the variable's kind,
/// evaluated by compiled code, then written in the variable's cell, of the object the slot <see cref="Receiver"/> holds, of the object of the <c>With</c>
/// block opened at <see cref="WithAt"/>, or of the object an object field of a record holds (<see cref="ReceiverField"/>).
/// </summary>
internal sealed record class MemberFieldLetStep(int Offset, int Field, int? Receiver, PayloadNode Value) : CompiledStep(Offset)
{
    /// <summary>
    /// The offset of the <c>With</c> statement whose object the variable is of; none for the object of a slot or of a record's field.
    /// </summary>
    public int? WithAt { get; init; }

    /// <summary>
    /// The object field of a record whose object the variable is of; none for the object of a slot or of a <c>With</c> block.
    /// </summary>
    public FieldPath? ReceiverField { get; init; }
}
