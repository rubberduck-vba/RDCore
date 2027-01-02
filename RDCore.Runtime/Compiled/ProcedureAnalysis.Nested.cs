using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.Frames;
using RDCore.Runtime.LanguageCore.Instructions;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.Runtime.LanguageCore.Binding;
using RDCore.SDK.Runtime.StdLib;
using RDCore.SDK.Semantics;
using System.Collections.Immutable;

namespace RDCore.Runtime.Compiled;

// what compiled code does of a call inside an expression: a function of the workspace called for an operand, a condition, or an argument of another call.
internal sealed partial class ProcedureAnalysis
{
    // the statement of the instruction being translated, when it calls a function inside an expression: what compiled code evaluated of it is named by where
    // it is in that statement (KnownOperands.IndexOf), for the interpreter to be given when the instruction is handed to it after a call.
    private StatementNode? _nesting;

    // the instruction being translated gives no record or array field by reference: the interpreter makes the calls that do.
    private bool _withoutGivenFields;

    // what a function returns is not put by compiled code where the instruction being translated assigns it (TakesWhatIsReturned).
    private bool _withoutPlacing;

    // a Let of a scalar, String or Variant variable of the activation or of the function result variable, of a field of a record, of a member of an object,
    // or of an element of an array, a call statement, a Debug.Print, a condition of an If or a loop, the bounds of a For, the selector of a Select Case or
    // the values of a Case, that calls a function inside an expression, is translated with what it reads and what it calls known (CallNode, KnownNode).
    // Every other instruction is translated as any instruction is.
    private CompiledStep? AnalyzeInstruction(Instruction instruction)
    {
        var before = _reasons.Count;
        if (InstructionOf(instruction) is { } step)
        {
            return step;
        }

        if (instruction.Node is not AssignmentStatementNode { Kind: AssignmentKind.ImplicitLet or AssignmentKind.ExplicitLet } assignment
            || !TakesWhatIsReturned(assignment))
        {
            return null;
        }

        // a Let whose target compiled code cannot give what the call returns is translated again without it: the interpreter assigns what a call returns
        // (AssignedCallOf), or runs the statement.
        ForgetReasonsSince(before);
        _withoutPlacing = true;
        try
        {
            return InstructionOf(instruction);
        }
        finally
        {
            _withoutPlacing = false;
        }
    }

    private CompiledStep? InstructionOf(Instruction instruction)
    {
        _nesting = NestingOf(instruction);
        try
        {
            var before = _reasons.Count;
            var step = AnalyzeStep(instruction);

            // a statement with a call for an object that compiled code cannot make is translated again without it, the interpreter making the call.
            if (IsRefused(step) && CallsForAnObject(step!))
            {
                ForgetReasonsSince(before);
                _withoutObjectCalls = true;
                step = AnalyzeStep(instruction);
            }

            // so is one that gives a record or array field by reference beside a field it reads: the interpreter makes that call, and the rest of the
            // procedure is compiled.
            if (IsRefused(step))
            {
                ForgetReasonsSince(before);
                _withoutGivenFields = true;
                step = AnalyzeStep(instruction);
            }

            if (step is not null && _nesting is not null && !Admits(step))
            {
                Refuse(IneligibilityKind.Call, StatementNameOf(instruction.Node), instruction.Node?.SourceLocation);
                return null;
            }

            if (step is not null && _nesting is not null && ReadAndPassed(step) is { } read)
            {
                Refuse(IneligibilityKind.OperandPassedByReference, (KnownOperands.At(_nesting, read.Syntax) as SimpleNameExpressionNode)?.IdentifierName ?? string.Empty,
                    instruction.Node?.SourceLocation);
                return null;
            }

            return step;
        }
        finally
        {
            (_nesting, _withoutObjectCalls, _withoutGivenFields) = (null, false, false);
        }
    }

    private bool IsRefused(CompiledStep? step)
        => step is not null && _nesting is not null && (!Admits(step) || ReadAndPassed(step) is not null);

    private StatementNode? NestingOf(Instruction instruction)
    {
        var nests = instruction switch
        {
            // a Let of a String variable of the activation, or of the String result of the function, that calls a function of the workspace inside its value.
            { Kind: InstructionKind.Simple, Node: AssignmentStatementNode { Kind: AssignmentKind.ImplicitLet or AssignmentKind.ExplicitLet, Target: SimpleNameExpressionNode } assignment }
                when IsTextTarget(Bind(assignment.Target))
                => CallsInsideText(Bind(assignment.Value)),
            { Kind: InstructionKind.Simple, Node: AssignmentStatementNode { Kind: AssignmentKind.ImplicitLet or AssignmentKind.ExplicitLet } assignment }
                => TakesWhatIsReturned(assignment)
                || IsNestedTarget(assignment.Target)
                && (CallsInside(Bind(assignment.Value)) || SubscriptsCall(assignment.Target)
                    || CallsForAnotherKind(Bind(assignment.Target), Bind(assignment.Value))),
            // a Debug.Print of an item that calls a function of the workspace.
            { Kind: InstructionKind.Simple, Node: DebugPrintStatementNode print }
                => print.Items.Any(item => item.Value is { } value and not (PrintSpcClauseNode or PrintTabClauseNode) && CallsWorkspace(Bind(value))),
            // a Set of an object variable, of the function result variable, of an object field of a record or of an element of an array of objects, to what a
            // call returns, or to a New, whose Initialize is a call.
            { Kind: InstructionKind.Simple, Node: AssignmentStatementNode { Kind: AssignmentKind.Set } assignment }
                when assignment.Target is SimpleNameExpressionNode || ObjectFieldOf(Bind(assignment.Target)) is not null
                => Bind(assignment.Value) is var value && (value is BoundNew || Calls(value)),
            // a Set of a property of an object to what a call returns, or to a New, which is given to its Property Set (AccessorCallOf).
            { Kind: InstructionKind.Simple, Node: AssignmentStatementNode { Kind: AssignmentKind.Set, Target: MemberAccessExpressionNode } assignment }
                => Bind(assignment.Target) is BoundMember { Member: VBPropertyGetMemberSymbol or VBPropertySetMemberSymbol }
                    && Bind(assignment.Value) is var given && (given is BoundNew || Calls(given)),
            // a With of what a call returns, or of a New, whose Initialize is a call.
            { Kind: InstructionKind.With, Node: WithStatementNode with }
                => Bind(with.WithExpression) is var target && (target is BoundNew || Calls(target)),
            { Kind: InstructionKind.Simple, Node: CallStatementNode call }
                => CallsInside(Bind(call.Arguments.IsEmpty ? call.Callee : new IndexExpressionNode(call.Callee.Identity, call.Callee.SourceLocation,
                    call.Callee, call.Arguments))),
            { Kind: InstructionKind.ConditionalBranch, Matching: null } or { Kind: InstructionKind.LoopBack }
                => ConditionOf(instruction.Node) is ({ } condition, _) && Calls(Bind(condition)),
            // the start, the end and the step of a For, evaluated once, in that order, before the counter is given the start (MS-VBAL §5.4.2.3).
            { Kind: InstructionKind.ForOpener, Node: ForStatementNode forStatement }
                => Calls(Bind(forStatement.StartExpression)) || Calls(Bind(forStatement.EndExpression))
                || forStatement.StepExpression is { } step && Calls(Bind(step)),
            // the selector of a Select Case, evaluated once (MS-VBAL §5.4.2.10); and the values of a Case, each evaluated as its clause is compared, in
            // order, until one matches.
            { Kind: InstructionKind.Select, Node: SelectCaseStatementNode selectCase } => Calls(Bind(selectCase.ControlExpression)),
            { Kind: InstructionKind.ConditionalBranch, Matching: not null, Node: CaseExpressionStatementNode caseBlock }
                => caseBlock.RangeClauses.SelectMany(ValuesOf).Any(value => Calls(Bind(value))),
            _ => false,
        };

        return nests ? instruction.Node : null;
    }

    private static IEnumerable<ExpressionNode> ValuesOf(CaseRangeClauseNode clause) => clause switch
    {
        CaseValueRangeClauseNode value => [value.Value],
        CaseComparisonRangeClauseNode comparison => [comparison.Value],
        CaseToRangeClauseNode range => [range.Start, range.End],
        _ => [],
    };

    // what a Let that calls inside its value, or inside a subscript of its target, assigns: a variable (IsScalarTarget); a property of the class whose code
    // runs, named alone (OwnPropertyOf); a field of a record, a member of an object, or an element of an array of a scalar type or of Variants, each found
    // once the value is evaluated, after its calls, as the interpreter finds it (MS-VBAL §5.4.3.8). A String field or element of variable length is not among
    // them (TakesWhatIsReturned).
    private bool IsNestedTarget(ExpressionNode target)
    {
        var bound = Bind(target);
        return target switch
        {
            SimpleNameExpressionNode => IsScalarTarget(bound) || OwnPropertyOf(bound) is not null,
            MemberAccessExpressionNode => IsMemberOfAnObject(bound) || RecordFieldOf(bound) is (_, var type) && !IsText(type),
            IndexExpressionNode => (FieldElementOf(bound) ?? bound) is BoundIndex index && ArrayOf(index.Callee) is { Class: ElementClass.Scalar or ElementClass.Variant },
            _ => false,
        };
    }

    // whether a Let of a target other than a variable calls a function of the workspace for its value, which compiled code then puts there itself, as it puts
    // the value of an operation: an element of an array, a field of a record, or a property or a public variable of an object, found once the function
    // returned (RD-VBAL §5.4.3.8). What a function returns as a Variant is assigned to a Variant whatever it is, an object or an array included, and a
    // value that compiled code does not convert to the kind of the target without declining it (a Currency to an integer type) is converted by the
    // interpreter: both are its to assign. A String is put where the target holds one and no subscript of it calls, a text that calls inside it included.
    private bool TakesWhatIsReturned(AssignmentStatementNode assignment)
    {
        if (_withoutPlacing)
        {
            return false;
        }

        var (target, value) = (Bind(assignment.Target), Bind(assignment.Value));
        var element = assignment.Target is IndexExpressionNode && ElementOf(target) is { } index ? ArrayOf(index.Callee) : null;
        var field = assignment.Target is MemberAccessExpressionNode ? RecordFieldOf(target)?.Type : null;
        if (element is { Class: ElementClass.Text } || IsText(field))
        {
            return CallsWorkspace(value) && !SubscriptsCall(assignment.Target);
        }

        if (FunctionCalledBy(value) is not { } function || ReturnedType(function) is not { } returned)
        {
            return false;
        }

        var from = ScalarKinds.Of(returned);
        return assignment.Target switch
        {
            SimpleNameExpressionNode => OwnPropertyOf(target) is not null && (from is not null || IsText(returned)),
            IndexExpressionNode => element?.Class switch
            {
                ElementClass.Scalar => IsGiven(element.Kind),
                ElementClass.Variant => from is not null || returned is VBVariantType || IsText(returned) && !SubscriptsCall(assignment.Target),
                _ => false,
            },
            MemberAccessExpressionNode when IsMemberOfAnObject(target) => from is not null || IsText(returned),
            MemberAccessExpressionNode => field is VBVariantType ? from is not null : IsGiven(ScalarKinds.Of(field)),
            _ => false,
        };

        bool IsGiven(ScalarKind? kind)
            => kind is { } to && (from is { } given ? PayloadOperations.DeclinesOnlyOutOfRange(given, to) : returned is VBVariantType);
    }

    // whether a subscript of the element a Let assigns calls (`this.State(Position.X, Position.Y) = Hit`): made after a value that calls is evaluated,
    // and before a value that calls nothing is read, as the interpreter makes it.
    private bool SubscriptsCall(ExpressionNode target)
        => target is IndexExpressionNode && (FieldElementOf(Bind(target)) ?? Bind(target)) is BoundIndex index && index.Arguments.Any(Calls);

    // a scalar variable of the activation or the scalar result variable, and a Variant variable of the activation or the Variant result variable, assigned
    // what was evaluated of it once: its Let made of the payload the evaluation gives (VariantLetStep, VariantResultLetStep), or of what a member of a class
    // of the standard library returns (LibraryMemberLetStep), never speculated, which would evaluate the value again where the speculation fails.
    private bool IsScalarTarget(BoundNode target) => target switch
    {
        BoundName { Symbol: var function } => (ResultKind is not null || ResultIsVariant) && IsOwnFunction(function),
        BoundVariable variable => SlotOf(variable) is not null || VariantSlotOf(variable) is not null,
        _ => false,
    };

    // the function of the workspace a Let calls for the whole value it assigns: a function of a standard module, or a function or Property Get member of an
    // object. None of the standard library, which compiled code calls otherwise.
    private VBTypeMemberSymbol? WholeCallOf(BoundNode value) => value switch
    {
        BoundCall { Procedure: VBTypeMemberSymbol called } when !IsCalledOnPayloads(called) => called,
        BoundMember { Member: (VBFunctionMemberSymbol or VBPropertyGetMemberSymbol) and VBTypeMemberSymbol called } member
            when ErrNumberOf(member) is null && LibraryMemberCallOf(member) is null => called,
        _ => null,
    };

    // whether a function returns kind, or what is neither a scalar nor a Variant: one that returns another scalar kind is called inside the value, as
    // NestedCall calls one, and one that returns a Variant as ValueCallOf calls one; what it returns is let-coerced to kind (MS-VBAL §5.4.3.8), and an error
    // of the coercion (Overflow, Type mismatch) is raised by the interpreter, given what the call returned (UnvariantNode).
    private static bool ReturnsKind(VBTypeMemberSymbol function, ScalarKind kind)
        => ReturnedType(function) is var returned && (ScalarKinds.Of(returned) is { } of ? of == kind : returned is not VBVariantType);

    // a Let of a scalar variable of the activation, or of the scalar result variable, of what a function returns of another scalar kind or of a Variant.
    private bool CallsForAnotherKind(BoundNode target, BoundNode value)
    {
        var kind = target switch
        {
            BoundName { Symbol: var function } when IsOwnFunction(function) => ResultKind,
            BoundVariable variable when SlotOf(variable) is { } slot => _slots[slot],
            _ => null,
        };

        return kind is { } assigned && WholeCallOf(value) is { } called && !ReturnsKind(called, assigned);
    }

    private bool IsTextTarget(BoundNode target) => target switch
    {
        BoundName { Symbol: var function } => ResultIsText && IsOwnFunction(function),
        BoundVariable variable => TextValueSlotOf(variable) is not null,
        _ => false,
    };

    // whether the value of a String Let calls a function of the workspace inside it. What is called for the whole value is a call step (AssignedCallOf),
    // which calls nothing inside it unless its arguments do.
    private bool CallsInsideText(BoundNode value) => value switch
    {
        BoundCall { BoundArguments: var arguments } => arguments?.Any(argument => CallsWorkspace(argument.Value)) ?? false,
        BoundMember { Member: VBFunctionMemberSymbol or VBPropertyGetMemberSymbol, BoundArguments: var arguments }
            => arguments?.Any(argument => CallsWorkspace(argument.Value)) ?? false,
        BoundName { Symbol: VBFunctionMemberSymbol or VBPropertyGetMemberSymbol } => false,
        _ => CallsWorkspace(value),
    };

    // whether evaluating node calls a function of the workspace: a function of the standard library that compiled code calls for a String (Chr$, TypeName,
    // Replace) calls only what its arguments call.
    private bool CallsWorkspace(BoundNode? node) => node switch
    {
        null => false,
        BoundCall { Procedure: var library, BoundArguments: var arguments } when StandardLibrary.IsLibraryMember(library)
            => arguments?.Any(argument => CallsWorkspace(argument.Value)) ?? false,
        BoundBinary binary => CallsWorkspace(binary.Left) || CallsWorkspace(binary.Right),
        BoundUnary unary => CallsWorkspace(unary.Operand),
        _ => Calls(node),
    };

    // whether what is called for the whole value - a call statement, a function whose result is assigned - is given the value of a call, or an object
    // New makes, whose Initialize is a call (MS-VBAL §5.3.1.10); or, of anything else, whether it calls.
    private bool CallsInside(BoundNode node) => node switch
    {
        BoundCall { BoundArguments: { } arguments } => arguments.Any(GivenACall),
        BoundMember { Member: VBFunctionMemberSymbol or VBProcedureMemberSymbol, BoundArguments: { } arguments } member
            => arguments.Any(GivenACall) || Calls(member.Owner),
        // a late-bound call compiled code makes (ProcedureAnalysis.LateBound.cs), given the value of a call as one bound early is.
        BoundMember { IsLateBound: true } late
            => ResolvedLateBound(late) is { BoundArguments: { } arguments } && arguments.Any(GivenACall),
        _ => Calls(node),
    };

    private bool GivenACall(BoundArgument argument) => argument.Value is BoundNew || Calls(argument.Value);

    // whether evaluating node calls a procedure: a function, called with arguments or by its bare name, a Property Get named so, or a function or Property
    // Get member of an object.
    private bool Calls(BoundNode? node) => node switch
    {
        null => false,
        // a function of the standard library that keeps nothing calls nothing of the workspace: only what its arguments call. The interpreter makes it again
        // when the instruction is handed to it before any call of it; after one, it is given what the function returned (LibraryCallOf, LibraryVariantOf).
        // Named with no arguments (Now, VBA.DateTime.Timer), it calls nothing.
        BoundCall { Procedure: var library, BoundArguments: var arguments } when KeepsNothing(library) => arguments?.Any(argument => Calls(argument.Value)) ?? false,
        BoundCall => true,
        BoundName { Symbol: VBFunctionMemberSymbol or VBPropertyGetMemberSymbol } name => !IsOwnFunction(name.Symbol) && !KeepsNothing(name.Symbol),
        BoundQualifiedName { Member: var qualified } => IsCompiledLibrary(qualified) && !KeepsNothing(qualified),
        // a member of Err compiled code reads where the session holds it calls nothing.
        BoundMember member when ErrNumberOf(member) is not null || ErrTextOf(member) is not null => false,
        // a pure member of a class of the standard library compiled code calls on an object calls nothing of the workspace: only what its arguments call.
        // What it returned is given to the interpreter after a call, which may have changed the object (ProcedureAnalysis.LibraryMembers.cs).
        (BoundMember or BoundIndex) and var library when LibraryMemberCallOf(library) is { Arguments: var given } => given.Any(argument => Calls(argument.Value)),
        // the default member of an object of a class of the workspace is a call (ProcedureAnalysis.DefaultMembers.cs).
        BoundMember or BoundIndex or BoundDictionaryAccess when DefaultCallOf(node) is not null => true,
        BoundMember { Member: VBFunctionMemberSymbol or VBPropertyGetMemberSymbol } => true,
        // an element of an array field of a record, which calls what its subscripts call.
        BoundMember member when FieldElementOf(member) is { } element => Calls(element),
        BoundMember member => Calls(member.Owner) || member.BoundArguments is { } arguments && arguments.Any(argument => Calls(argument.Value)),
        BoundBinary binary => Calls(binary.Left) || Calls(binary.Right),
        BoundUnary unary => Calls(unary.Operand),
        BoundIndex index => Calls(index.Callee) || index.Arguments.Any(Calls),
        BoundTypeOf typeOf => Calls(typeOf.Operand),
        _ => false,
    };

    // a function of the workspace called inside an expression, as CallOf and MemberCallOf call one, by where it is in its statement: a function of a
    // standard module called with its arguments, or by its bare name when it takes none, or a function or Property Get member of an object variable of the
    // activation, of the default instance of a class, or of the object of the enclosing With block.
    private PayloadNode? NestedCall(BoundNode node, VBTypeMemberSymbol function)
    {
        var syntax = KnownOperands.IndexOf(_nesting!, node.Expression);
        if (ScalarKinds.Of((function as VBReturningMemberSymbol)?.ResolvedType) is not { } kind || syntax < 0)
        {
            return Unsupported(node);
        }

        var made = CallFor(node, -1, CallUse.Read, defaultMembers: true, kind);
        return made is null ? Unsupported(node) : new CallNode(made.Callee, made.Arguments, made.Receiver, kind, syntax)
        {
            WithAt = made.WithAt, ReceiverField = made.ReceiverField, ReceiverCall = made.ReceiverCall,
        };
    }

    // the function or the Property Get of the workspace node calls, inside an instruction that calls, when it returns a String of variable length: called
    // with arguments, as a member of an object, or by its bare name (the procedure's own name is its result variable). None of the standard library, nor a
    // Declare.
    private VBTypeMemberSymbol? TextCalledBy(BoundNode node)
        => _nesting is not null && FunctionCalledBy(node) is { } function && IsText(ReturnedType(function)) ? function : null;

    // the function or the Property Get of the workspace a node is a call of: with arguments, as a member of an object, or by its bare name, not the
    // procedure's own, which is its result variable.
    private VBTypeMemberSymbol? FunctionCalledBy(BoundNode node)
    {
        var function = node switch
        {
            BoundCall { Procedure: VBTypeMemberSymbol called } => called,
            BoundMember { Member: (VBFunctionMemberSymbol or VBPropertyGetMemberSymbol) and VBTypeMemberSymbol called } => called,
            BoundName { Symbol: (VBFunctionMemberSymbol or VBPropertyGetMemberSymbol) and VBTypeMemberSymbol called } when !IsOwnFunction(called) => called,
            _ => null,
        };

        return function is not null && IsWorkspaceProcedure(function) ? function : null;
    }

    // a function of the workspace that returns a String, called inside the text of an instruction that calls, as NestedCall calls one of a scalar type: what
    // it returns is the String itself (CallUse.Text), which the interpreter is given as it is, by where the call is in its statement.
    private TextCallNode? TextCallOf(BoundNode node)
    {
        var syntax = KnownOperands.IndexOf(_nesting!, node.Expression);
        var made = syntax < 0 ? null : CallFor(node, -1, CallUse.Text, defaultMembers: false);

        if (made is null)
        {
            _ = Unsupported(node);
            return null;
        }

        return new TextCallNode(made.Callee, made.Arguments, made.Receiver, syntax)
        {
            WithAt = made.WithAt, ReceiverField = made.ReceiverField, ReceiverCall = made.ReceiverCall,
        };
    }

    // a function of the workspace that returns a String or a Variant, called inside an expression for the argument of a Variant parameter of the standard
    // library, which takes it by value, or, of a Variant, for what it holds read as a payload (Dynamic): called as NestedCall calls one, by where it is in its
    // statement, what it returns given to the parameter as the interpreter gives it (CallValueNode). Only in an instruction that calls inside an
    // expression, and not when the instruction is translated with the interpreter making its calls for objects (AnalyzeInstruction), whose temporaries
    // these are held by too.
    private CallValueNode? ValueCallOf(BoundNode node)
    {
        if (_nesting is null || _withoutObjectCalls
            || node is not (BoundCall or BoundMember { Member: VBFunctionMemberSymbol or VBPropertyGetMemberSymbol } or BoundName { Symbol: VBFunctionMemberSymbol or VBPropertyGetMemberSymbol })
                && DefaultCallOf(node) is null
            || KnownOperands.IndexOf(_nesting, node.Expression) is not (>= 0 and var syntax))
        {
            return null;
        }

        // a call compiled code cannot make is the interpreter's: the reasons found making it are not the statement's.
        var before = _reasons.Count;
        var made = CallFor(node, -1, CallUse.Value, defaultMembers: true);
        if (made is null)
        {
            ForgetReasonsSince(before);
            return null;
        }

        return Called(node, new CallValueNode(made.Callee, made.Arguments, made.Receiver, syntax)
        {
            WithAt = made.WithAt, ReceiverField = made.ReceiverField, ReceiverCall = made.ReceiverCall,
        });
    }

    // a procedure of a standard module named by itself, which is a call of it given no argument (MS-VBAL §5.6.10), and a member of the class whose code runs
    // named so, called on Me (OwnMemberReceiver): a Function, or a Property Get of the class, for what it returns, whose result the statement assigns
    // (AssignedCallOf), for the object it returns (ObjectCallOf), for the String it returns inside a text (TextCallOf), or for what it returns to the standard
    // library (ValueCallOf); and a Sub or a Function as a statement (MS-VBAL §5.4.2.1), as CallOf makes one written with its arguments.
    private CallStep? BareCallOf(VBTypeMemberSymbol function, int offset, CallUse use, ScalarKind? resultKind, ExpressionNode named)
    {
        if (!IsWorkspaceProcedure(function) || IsDeclared(function))
        {
            return null;
        }

        var parameters = MemberParameters.Of(function).AsSpan();
        int? receiver = null;
        if (parameters is [{ IsImplicitMe: true }, ..])
        {
            if (OwnMemberReceiver(function, named) is not { } me || !CalledAs(function, use))
            {
                return null;
            }

            parameters = parameters[1..];
            receiver = me;
        }
        else if (function is VBPropertyGetMemberSymbol)
        {
            return null;
        }

        // each of its parameters Optional, left out as the interpreter binds it (MS-VBAL §5.3.1.11).
        System.Collections.Immutable.ImmutableArray<BoundArgument> arguments
            = parameters.IsEmpty ? [] : ArgumentMapping.Bind([.. parameters], [], static _ => null, static _ => null) ?? default;
        return !arguments.IsDefault && arguments.Length == parameters.Length
            ? CallWith(function, parameters, arguments, CallStep.NoResult, offset, use, resultKind, site: null, receiver, named.SourceLocation)
            : null;
    }

    // what the calls of the body (ArgumentOrder.IsCall) were translated to, each with the call.
    private readonly Dictionary<object, BoundNode> _called = new(ReferenceEqualityComparer.Instance);

    // what node was translated to, kept when node is a call; a Variant of a payload is kept as the payload.
    private T? Called<T>(BoundNode node, T? made) where T : class
    {
        if (made is not (null or VariantOfNode) && ArgumentOrder.IsCall(node))
        {
            _called[made] = node;
        }

        return made;
    }

    // the calls inside an argument that are made ahead of the rest of it (ArgumentOrder.CallsIn), left to right, in what the argument was translated to; null
    // when one of them is not found in it, and the call given the argument is the interpreter's.
    private List<CallAhead>? CallsAheadOf(BoundNode argument, object value)
    {
        List<CallAhead> found = [];
        CollectCalls(value, library: -1, at: -1, among: null, [], found);
        return found.Count == ArgumentOrder.CallsIn(argument).Count() ? found : null;
    }

    // the calls made ahead of the rest of each argument of a call, by the argument; null when one of them is not found, and empty when there are none.
    private IReadOnlyList<CallAhead>?[]? CallsAheadOf(ArgumentOrder order, ImmutableArray<BoundArgument> arguments, IReadOnlyList<object> values)
    {
        var ahead = order.AnyHoisted ? new IReadOnlyList<CallAhead>?[values.Count] : [];
        for (var i = 0; i < ahead.Length; i++)
        {
            if (order.Hoists(i))
            {
                if (arguments[i].Value is not { } hoisted || CallsAheadOf(hoisted, values[i]) is not { } made)
                {
                    return null;
                }

                ahead[i] = made;
            }
        }

        return ahead;
    }

    // the calls an operation makes ahead of both its operands (BoundBinary.Ahead), in what they were translated to; refused, for the interpreter to
    // evaluate, when one of them is not found. The place of a left operand read late is the interpreter's, beside a call.
    private IReadOnlyList<CallAhead>? CallsAheadOf(BoundBinary operation, object left, object right)
    {
        if (operation.Order is OperandOrder.LeftPlaceFirst)
        {
            return CallsNoneAhead(operation) ? [] : null;
        }

        if (operation.Ahead.IsEmpty)
        {
            return [];
        }

        List<CallAhead> found = [];
        CollectCalls(left, library: -1, at: -1, operation.Ahead, [], found);
        CollectCalls(right, library: -1, at: -1, operation.Ahead, [], found);
        if (found.Count == operation.Ahead.Length)
        {
            return found;
        }

        Refuse(IneligibilityKind.Operator, operation.Operation.Token, operation.Expression.SourceLocation);
        return null;
    }

    // whether an operation makes no call ahead of its operands; refused when it does, by an operation compiled code makes none ahead of.
    private bool CallsNoneAhead(BoundBinary operation)
    {
        if (!operation.Ahead.Any(static each => ArgumentOrder.ContainsCall(each.Node)))
        {
            return true;
        }

        Refuse(IneligibilityKind.Operator, operation.Operation.Token, operation.Expression.SourceLocation);
        return false;
    }

    // the calls the translated node is made of that no other of them makes, left to right: those given, or any. within: the calls the node is written in.
    private void CollectCalls(object node, int library, int at, ImmutableArray<EvaluatedAhead>? among, ImmutableArray<object> within, List<CallAhead> found)
    {
        if (_called.TryGetValue(node, out var made))
        {
            if (among is not { } calls || calls.Any(call => ReferenceEquals(call.Node, made)))
            {
                found.Add(new CallAhead(node, library, at, within));
                return;
            }

            within = within.Add(node);
        }

        // the nodes given their arguments by ProcedureEmitter.EmitLibraryArguments, which takes a CallValueNode as the value the parameter is given.
        var given = node switch
        {
            LibraryCallNode call => call.Library,
            LibraryVariantNode call => call.Library,
            LibraryVariantTextNode call => call.Library,
            LibraryMemberNode call => call.Library,
            _ => -1,
        };
        var position = 0;
        foreach (var child in ChildrenOf(node))
        {
            if (child is not null)
            {
                CollectCalls(child, given, position, among, within, found);
            }

            position++;
        }
    }

    // a variable, or the function result variable, read in an instruction that calls inside an expression: known as it was read.
    private PayloadNode? Read(PayloadNode read, BoundNode node)
    {
        if (_nesting is null)
        {
            return read;
        }

        return KnownOperands.IndexOf(_nesting, node.Expression) is var syntax and >= 0 ? new KnownNode(read, syntax) : Unsupported(node);
    }

    // what an instruction that calls inside an expression is made of: payloads known as they were read, and the calls, and the operations of them. What
    // compiled code reads that the interpreter is not given known (a Variant, a String, an object) would be
    // read again by the interpreter after the call that may have changed it. A statement the interpreter runs as a support call is its own whole, calls
    // inside it included: compiled code evaluates nothing of it.
    private static bool Admits(CompiledStep step) => step switch
    {
        SupportCallStep => true,
        // the call it makes is of the library's Err, which compiled code doesn't call (TryClearErr).
        ErrClearStep => true,
        LetStep let => Admits(let.Value),
        VariantLetStep let => Admits(let.Value),
        FieldLetStep let => Admits(let.Value),
        VariantFieldLetStep let => Admits(let.Value),
        VariantResultLetStep let => Admits(let.Value),
        LibraryMemberLetStep let => Admits(let.Call),
        MemberFieldLetStep let => Admits(let.Value),
        MemberLetStep let => Admits(let.Value),
        ElementLetStep let => Admits(let.Value) && let.Element.Subscripts.All(Admits),
        VariantElementLetStep let => Admits(let.Value) && let.Element.Subscripts.All(Admits),
        TextElementLetStep { Element.Subscripts: var subscripts } let => Admits(let.Value) && subscripts.All(AdmitsReadAfterTheValue),
        VariantElementTextLetStep { Element.Subscripts: var subscripts } let => Admits(let.Value) && subscripts.All(AdmitsReadAfterTheValue),
        FieldTextLetStep let => Admits(let.Value),
        CallStep call => call.Arguments.All(Admits) && Admits(call.ReceiverCall),
        SetStep { Source: ObjectCallOperand { Call: var source } } => Admits(source),
        SetStep { Source: NewOperand } => true,
        WithStep { SourceCall: { } source } => Admits(source),
        // the With of an element: a support call, or one compiled code finds, whose subscripts were admitted where it was found (RecordElementOf).
        WithStep { SourceNew: not null } or WithStep { Record.IsBlock: true } => true,
        BranchStep branch => Admits(branch.Condition),
        AssertStep assert => Admits(assert.Condition),
        LoopBackStep loop => Admits(loop.Condition),
        ForOpenStep open => Admits(open.Start) && Admits(open.End) && Admits(open.Step),
        SelectStep select => Admits(select.Selector),
        CaseStep caseStep => caseStep.Clauses.All(clause => Admits(clause.Lower) && (clause.Upper is not { } upper || Admits(upper))),
        TextLetStep let => Admits(let.Value),
        TextResultLetStep let => Admits(let.Value),
        PrintStep print => Admits(print.Items),
        _ => false,
    };

    private static bool Admits(TextNode node) => Admits(new[] { node });

    // a subscript of the target of a Let of a text, which calls nothing: the interpreter given the statement after a call of the subscript would read the
    // Strings of the text again.
    private static bool AdmitsReadAfterTheValue(PayloadNode subscript) => Admits(subscript) && !CallsTheWorkspace(subscript);

    // the items of a Debug.Print, which compiled code evaluates all before it writes the first. The interpreter writes each item before it evaluates the next
    // (MS-VBAL §5.4.5.8): an item after the first that calls is the interpreter's, since what the call writes, or an error it raises, comes after the items
    // left of it are written.
    private static bool Admits(IReadOnlyList<TextNode> texts)
    {
        for (var i = 0; i < texts.Count; i++)
        {
            var calls = false;
            if (!Admits(texts[i], ref calls) || calls && i > 0)
            {
                return false;
            }
        }

        return true;
    }

    // the text of a String Let, made of what is admitted. A String compiled code reads (a variable, a public variable of an object, Err.Description) is
    // read when its operation is computed (RD-VBAL §5.6.9.2), after a call right of it that may change it: one read left of a call is the interpreter's
    // to read. The text is walked right to left, so that whether a call comes after a String is known when the String is reached.
    private static bool Admits(TextNode node, ref bool calledAfter)
    {
        switch (node)
        {
            case TextConstantNode:
                return true;

            case TextSlotNode or TextResultNode or MemberTextNode or ErrTextNode:
                return !calledAfter;

            // an element of an array of Strings is read as a String variable is, once its subscripts are evaluated.
            case TextElementNode { Subscripts: var subscripts }:
                return !calledAfter && subscripts.All(Admits) && !subscripts.Any(CallsTheWorkspace);

            case ConcatNode concat:
                return Admits(concat.Right, ref calledAfter) && Admits(concat.Left, ref calledAfter);

            case WholeTextNode { Value: var whole }:
                return Admits(whole, ref calledAfter);

            case FloatingTextNode { Value: var floating }:
                return Admits(floating, ref calledAfter);

            case ChrTextNode { Code: var code }:
                return Admits(code, ref calledAfter);

            // TypeName of an object field of a record, or of an element of an array of objects: the field is read as the call is made. One with a call right of
            // it is the interpreter's, which reads the field before that call, since the call may put another object in it.
            case FieldTypeNameTextNode:
                return !calledAfter;

            // TypeName of an object variable or of Me: the object is read as the call is made. One with a call right of it is the interpreter's, which reads
            // the object before that call. Of Nothing, nothing is read.
            case TypeNameTextNode { Slot: var slot }:
                return slot is null || !calledAfter;

            // TypeName of a value (LibraryVariantTextOf, the only call of IsVariantTextLibrary inside such an instruction): its arguments evaluated
            // before the call.
            case LibraryVariantTextNode { Arguments: var arguments }:
                calledAfter |= arguments.Any(CallsTheWorkspace);
                return arguments.All(Admits);

            // a call that returns a String, made after the calls among its arguments: a String left of it is read after it.
            case TextCallNode call:
                calledAfter = true;
                return call.Arguments.All(Admits) && Admits(call.ReceiverCall);

            // the typed form of a function of the library that returns a String, made where it is written: one left of a call is the interpreter's to make.
            case IntrinsicTextNode intrinsic:
                return !calledAfter && AdmitsArguments(intrinsic.Arguments, ref calledAfter);

            default:
                return false;
        }
    }

    private static bool Admits(PayloadNode payload, ref bool calledAfter)
    {
        calledAfter |= CallsTheWorkspace(payload);
        return Admits(payload);
    }

    // the arguments of a typed form, which are evaluated left to right: one that calls is its only argument (FormOf).
    private static bool AdmitsArguments(IReadOnlyList<PayloadNode> arguments, ref bool calledAfter)
    {
        foreach (var argument in arguments)
        {
            if (!(argument is TextArgumentNode { Value: var text } ? Admits(text, ref calledAfter) : Admits(argument, ref calledAfter)))
            {
                return false;
            }
        }

        return true;
    }

    // what is made of Strings, a comparison, a Like or the typed form of a function of the library, known once it is made: a String read left of a call
    // inside it is the interpreter's to read, as in a text.
    private static bool AdmitsOfTexts(PayloadNode node)
    {
        var calledAfter = false;
        return node is TextOperationNode compare
            ? Admits(compare.Right, ref calledAfter) && Admits(compare.Left, ref calledAfter)
            : AdmitsArguments(((IntrinsicNode)node).Arguments, ref calledAfter);
    }

    // an object given to a call is read as the call is made, after the calls left of it, where the interpreter reads it (CompiledActivation.SetObject).
    private static bool Admits(PayloadNode node) => node switch
    {
        KnownNode { Value: TextOperationNode or IntrinsicNode } made => AdmitsOfTexts(made.Value),
        KnownNode { Value: MemberFieldNode { ReceiverCall: { } returned } } => Admits(returned),
        // an element, read once its subscripts are evaluated, calls among them; and one given by reference, found as they are.
        KnownNode { Value: ElementNode element } => element.Subscripts.All(Admits),
        ElementAliasNode alias => alias.Subscripts.All(Admits),
        ObjectArgumentNode { Call: { } returned } => Admits(returned),
        // the selector of a Select Case is what its Select evaluated, which no call changes.
        KnownNode or ConstantNode or ReferenceNode or TextReferenceNode or VariantReferenceNode or ObjectArgumentNode or ObjectReferenceNode
            or AliasReferenceNode or SelectorNode or OmittedArgumentNode => true,
        CallNode call => call.Arguments.All(Admits) && Admits(call.ReceiverCall),
        LibraryCallNode library => library.Arguments.All(argument => argument is VariantOfNode { Value: var value } && Admits(value) || argument is CallValueNode && Admits(argument)),
        ConvertNode convert => Admits(convert.Operand),
        IntegralNode integral => Admits(integral.Left) && Admits(integral.Right),
        LogicalNode logical => Admits(logical.Left) && Admits(logical.Right),
        PowerNode power => Admits(power.Left) && Admits(power.Right),
        CompareNode compare => Admits(compare.Left) && Admits(compare.Right),
        NotNode not => Admits(not.Operand),
        NegateNode negate => Admits(negate.Operand),
        StoreNode store => Admits(store.Value),
        ExtendedCompareNode compare => Admits(compare.Left) && Admits(compare.Right),
        ExtendedSignNode sign => Admits(sign.Value),
        TemporaryNode temporary => Admits(temporary.Value),
        UnvariantNode unvariant => Admits(unvariant.Value),
        TruthNode truth => Admits(truth.Value),
        // what a call returns, compared with Nothing or with what another returns: an object read (of a variable, a field, an element) is not known.
        ElementIsNode compared => Admits(compared.Left) && Admits(compared.Right),
        // a String given to a call by value: its text, evaluated where the interpreter evaluates it.
        TextArgumentNode { Value: var text } => Admits(text),
        // the elements of a ParamArray, collected as the call is made: none of them calls (ParamArrayOf).
        ParamArrayArgumentNode collected => collected.Elements.All(Admits),
        _ => false,
    };

    private static bool Admits(ObjectOperand? operand) => operand switch
    {
        null => true,
        ObjectCallOperand { Call: var returned } => Admits(returned),
        _ => false,
    };

    // a Variant computed of what is admitted, what a function or a member of a class of the standard library returns of it, and what a function of the
    // workspace returns, which is known once it is made; a Variant read (of a variable, a field, an element) is not known, and would be read again.
    private static bool Admits(VariantNode node) => node switch
    {
        VariantOfNode of => Admits(of.Value),
        VariantBinaryNode binary => Admits(binary.Left) && Admits(binary.Right),
        VariantUnaryNode unary => Admits(unary.Operand),
        LibraryVariantNode library => library.Arguments.All(Admits),
        LibraryMemberNode member => member.Arguments.All(Admits),
        CallValueNode call => call.Arguments.All(Admits) && Admits(call.ReceiverCall),
        _ => false,
    };

    // a call whose object a member is called on, or read of: none, or one made with arguments that are.
    private static bool Admits(ObjectCallNode? call) => call is null || call.Arguments.All(Admits) && Admits(call.ReceiverCall);

    private static bool Admits(ExtendedNode node) => node switch
    {
        WidenNode widen => Admits(widen.Operand),
        ExtendedOperationNode operation => Admits(operation.Left) && Admits(operation.Right),
        ExtendedNegateNode negate => Admits(negate.Operand),
        ExtendedApplyNode applied => Admits(applied.Argument),
        _ => false,
    };

    // a variable a call of the instruction may change - one given it by reference, or given a parameter passed by reference, which can be the same variable
    // as one the procedure was given by reference, or any call, of a field - that compiled code may read at another time than MS-VBA: in an argument that
    // also calls, or in an expression that computes anything of a type MS-VBA reads when its operation is computed. When it is read there is the
    // interpreter's to say. A read an argument that makes no call makes is not (ReadAsTheirCallIsMade), nor one a String Let or a Debug.Print makes after
    // every call of the statement (ReadAfterEveryCall).
    private KnownNode? ReadAndPassed(CompiledStep step)
    {
        var after = ReadAfterEveryCall(step);
        after.UnionWith(ReadAsTheirCallIsMade(step));
        var nodes = Within(step).OfType<PayloadNode>().ToList();
        // the arguments of each call: of one inside the expression, and of the call of the statement itself - a call statement, a function whose result
        // is assigned whole. The elements of a ParamArray are passed as its arguments are.
        var given = Within(step).Select(ArgumentsOf).OfType<IReadOnlyList<PayloadNode>>()
            .Select(static list => (IReadOnlyList<PayloadNode>)[
                .. list.SelectMany(static argument => argument is ParamArrayArgumentNode collected ? collected.Elements : [argument])])
            .ToList();
        var passed = given.SelectMany(list => list.OfType<ReferenceNode>().Select(reference => reference.Slot)
            .Concat(list.OfType<VariantReferenceNode>().Select(reference => reference.Slot))).ToHashSet();
        var arguments = new HashSet<KnownNode>(given.SelectMany(list => list.SelectMany(Within)).OfType<KnownNode>(), ReferenceEqualityComparer.Instance);
        // a whole number joined to a String is an operand of an operation of the String type, which is read when it is computed.
        var early = TextsOf(step).Count == 0 && nodes.All(node => IsReadWhereWritten(node.Kind));

        var byReference = Parameters.Where(parameter => parameter.ByReference).Select(parameter => parameter.Slot).ToHashSet();
        var aliased = passed.Overlaps(byReference);
        return nodes.OfType<KnownNode>().FirstOrDefault(read => !after.Contains(read) && (read.Value is SlotNode { Slot: var slot } && (!early || arguments.Contains(read))
            && (passed.Contains(slot) || aliased && byReference.Contains(slot) || FieldSlots.Contains(slot))
            // a field of a record, an element of an array, and a public variable of an object, which any call may change, as a field.
            || read.Value is FieldNode or ElementNode or MemberFieldNode && (!early || arguments.Contains(read))));
    }

    // the reads made by the arguments that call nothing of the workspace, which compiled code evaluates where the interpreter does, in the order of their
    // call (RD-VBAL §5.3.1.11, ArgumentOrder): after the calls among the arguments beside them, whatever those change, right to left. The reads of any other
    // argument are left to the rule above:
    // - of a call on what a call returns, which is made after them, where the interpreter reads an element or a field after it;
    // - of one evaluated before an argument left of it that runs code of the workspace at its own turn, no call to ArgumentOrder: a New, whose Initialize
    //   may change what was read.
    // One that calls the standard library is read as the interpreter reads it too: inside those calls as they are made, the rest of it in its turn.
    private HashSet<KnownNode> ReadAsTheirCallIsMade(CompiledStep step)
    {
        var reads = new HashSet<KnownNode>(ReferenceEqualityComparer.Instance);
        foreach (var node in Within(step))
        {
            if (ArgumentsOf(node) is not { } arguments || CalleeOf(node) is not (var callee, null))
            {
                continue;
            }

            var order = Callees[callee].Order;
            var runsLeft = false;
            for (var i = 0; i < arguments.Count; i++)
            {
                var argument = arguments[i];
                var calls = CallsTheWorkspace(argument);
                if (!calls && !runsLeft)
                {
                    reads.UnionWith(Within(argument).OfType<KnownNode>());
                }

                runsLeft |= !order.IsCall(i) && !order.Hoists(i) && (calls || Within(argument).Any(static part => part is NewNode));
            }
        }

        return reads;
    }

    // the callee of a call, and the call that returns the object it is made on, if one does; null for any other node.
    private static (int Callee, ObjectCallNode? ReceiverCall)? CalleeOf(object node) => node switch
    {
        CallStep call => (call.Callee, call.ReceiverCall),
        CallNode call => (call.Callee, call.ReceiverCall),
        ObjectCallNode call => (call.Callee, call.ReceiverCall),
        TextCallNode call => (call.Callee, call.ReceiverCall),
        CallValueNode call => (call.Callee, call.ReceiverCall),
        _ => null,
    };

    // the reads of a String Let or of the items of a Debug.Print that no call of the statement comes after, in the order the text is evaluated: the left of
    // a & before its right, an item before the next. MS-VBA reads such an operand when its operation is computed (RD-VBAL §5.6.9.2), after every call,
    // and so does compiled code: it reads it where it is written, after the calls, in the cell the variable is held in. A Static has module extent and
    // outlives the activation (MS-VBAL §5.4.3.1, §2.3), so its cell is the one a call of the procedure itself writes it in. What a call left it is
    // what each reads. A text compiled code does not know of is taken to call: what is read left of it is left to the rule above. So are the reads of the
    // subscripts of the element a Let assigns, when none of them calls: the element is found once the value is evaluated (RD-VBAL §5.4.3.8), as
    // ProcedureEmitter.EmitElementAndValue finds it.
    private static HashSet<KnownNode> ReadAfterEveryCall(CompiledStep step)
    {
        var after = new HashSet<KnownNode>(ReferenceEqualityComparer.Instance);
        var texts = TextsOf(step);
        if (SubscriptsOf(step) is { } subscripts && !subscripts.Any(CallsTheWorkspace))
        {
            after.UnionWith(subscripts.SelectMany(Within).OfType<KnownNode>());
        }

        var calledAfter = false;
        for (var i = texts.Count - 1; i >= 0; i--)
        {
            Collect(texts[i]);
        }

        return after;

        // the text walked right to left, so that whether a call comes after a read is known when the read is reached.
        void Collect(TextNode node)
        {
            switch (node)
            {
                case TextConstantNode or TextSlotNode or MemberTextNode or ErrTextNode or TypeNameTextNode:
                    return;
                case ConcatNode concat:
                    Collect(concat.Right);
                    Collect(concat.Left);
                    return;
                case WholeTextNode { Value: var whole }:
                    CollectPayload(whole);
                    return;
                case FloatingTextNode { Value: var floating }:
                    CollectPayload(floating);
                    return;
                case ChrTextNode { Code: var code }:
                    CollectPayload(code);
                    return;
                case IntrinsicTextNode { Arguments: var arguments }:
                    foreach (var argument in arguments)
                    {
                        CollectPayload(argument);
                    }

                    return;
                default:
                    calledAfter = true;
                    return;
            }
        }

        // a payload that calls is read before its own call, or as its argument: none of its reads is after every call.
        void CollectPayload(PayloadNode payload)
        {
            if (CallsTheWorkspace(payload))
            {
                calledAfter = true;
            }
            else if (!calledAfter)
            {
                after.UnionWith(Within(payload).OfType<KnownNode>());
            }
        }
    }

    // the texts a step assigns or prints, in the order they are evaluated; none for any other step.
    private static IReadOnlyList<TextNode> TextsOf(CompiledStep step) => step switch
    {
        TextLetStep let => [let.Value],
        TextResultLetStep let => [let.Value],
        FieldTextLetStep let => [let.Value],
        TextElementLetStep let => [let.Value],
        VariantElementTextLetStep let => [let.Value],
        PrintStep print => print.Items,
        _ => [],
    };

    private static IReadOnlyList<PayloadNode>? SubscriptsOf(CompiledStep step) => step switch
    {
        ElementLetStep let => let.Element.Subscripts,
        VariantElementLetStep let => let.Element.Subscripts,
        TextElementLetStep let => let.Element.Subscripts,
        VariantElementTextLetStep let => let.Element.Subscripts,
        _ => null,
    };

    // the types of which every operation has its operands evaluated as they are written (OperandOrder): in an instruction of these alone, an operand is read
    // before a call right of it changes it. An operand of any other instruction that a call may change is the interpreter's to read.
    private static bool IsReadWhereWritten(ScalarKind kind)
        => kind is ScalarKind.Byte or ScalarKind.Boolean or ScalarKind.Integer or ScalarKind.Long or ScalarKind.LongLong or ScalarKind.Currency;
}
