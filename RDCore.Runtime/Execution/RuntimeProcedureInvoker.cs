using RDCore.Runtime.Compiled;
using RDCore.Runtime.Execution.Frames;
using RDCore.Runtime.LanguageCore.Instructions;
using RDCore.Runtime.Semantics;
using RDCore.SDK;
using System.Collections.Concurrent;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Values;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Semantics;
using RDCore.Runtime.LanguageCore.Static;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Runtime.Execution;

/// <summary>
/// The <strong>RDCore.Runtime</strong> implementation of <see cref="IProcedureInvoker"/>: a <c>Sub</c>,
/// <c>Function</c> or <c>Property Get</c>, same session, no <c>Me</c>. Parameters are bound <c>ByVal</c>
/// (a fresh copy) or <c>ByRef</c> (a real alias onto the caller's own storage, per
/// <strong>MS-VBAL §5.3.1.11</strong>) depending on <see cref="VBParameterSymbol.ParameterKind"/> and
/// whether <see cref="RuntimeExpressionEvaluator"/> could resolve the argument's own address; a
/// <c>Function</c>/<c>Property Get</c> returns the data value of its own function result variable
/// (<strong>MS-VBAL §5.3.1</strong>) rather than <c>Void</c>.
/// </summary>
/// <remarks>
/// One instance per session, matching <see cref="IProcedureInvoker"/>'s own xmldoc ("what a runtime
/// provides... once, for the procedures of a session") — <paramref name="Session"/> is held directly
/// rather than derived from <see cref="ISymbolResolver"/> (<c>Invoke</c>'s own parameter), since
/// <see cref="ISymbolResolver"/> has no path back to <see cref="IRuntimeSession.CallStack"/> or
/// <see cref="ISessionSymbols.CreateFrame"/>. <paramref name="Bodies"/> is the symbol-to-body bridge
/// that whoever composes the session populates: the bodies it has lowered, each keyed by its own symbol.
/// </remarks>
/// <param name="Session">The session this invoker runs every call against.</param>
/// <param name="Bodies">Every procedure's own lowered body, keyed by its <see cref="Symbol.SemanticId"/>.</param>
/// <param name="Executor">The interpreter that steps through a called procedure's own instructions.</param>
public sealed class RuntimeProcedureInvoker(IRuntimeSession Session, IReadOnlyDictionary<SemanticId, InstructionList> Bodies, ProcedureExecutor Executor) : IProcedureInvoker
{
    // the interpreter this invoker runs the procedures with.
    private ProcedureExecutor Executor { get; } = Executor;

    // whether the interpreter runs every procedure, whatever the session's engine: compiled code works out many of the standard library's functions itself,
    // and makes a call again in the interpreter when it cannot hold what the call returned. An interceptor that may answer a call has to see each, once.
    internal bool Interprets { get; set; }

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult Invoke(VBTypeMemberSymbol procedure, IRuntimeSymbolResolver resolver, IRuntimeValue[] arguments)
        => Activate(procedure, arguments, [], sweep: false);

    /// <summary>
    /// The arguments a program's entry point is invoked with (<see cref="RDCore.SDK.Workspace.ProgramEntryPoint"/>): none, which a <c>ParamArray</c> it declares
    /// collects as an array with no elements, as it does in a call that passes it none (<strong>MS-VBAL §5.3.1.11</strong>).
    /// </summary>
    /// <param name="entryPoint">The procedure the program starts with.</param>
    public static IRuntimeValue[] ProgramArguments(VBTypeMemberSymbol entryPoint) => ProgramArguments(entryPoint, []);

    /// <summary>
    /// The array a <c>ParamArray</c> collects <paramref name="count"/> arguments into, 0-based whatever <c>Option Base</c> says: a resizable array of
    /// <c>Variant</c> (<strong>MS-VBAL §5.3.1.5</strong>), with no elements when it is given none.
    /// </summary>
    /// <param name="count">How many arguments it collects.</param>
    public static VBResizableArrayValue NewParamArray(int count) => new([(0, count - 1)]);

    /// <summary>
    /// What a <c>ParamArray</c> given no argument is given: the array it collects, with no elements (<see cref="NewParamArray"/>).
    /// </summary>
    public static IRuntimeValue EmptyParamArray() => new VBRuntimeValue<VBRuntimeArrayValue>(new VBRuntimeArrayValue(NewParamArray(0)));

    /// <summary>
    /// The arguments a program's entry point is invoked with (<see cref="RDCore.SDK.Workspace.ProgramEntryPoint"/>) when the program is started with
    /// <paramref name="arguments"/>: a <c>ParamArray</c> it declares collects them, in order, as a 0-based array of <c>Variant</c>s that hold <c>String</c>s,
    /// as it collects the arguments of a call (<strong>MS-VBAL §5.3.1.11</strong>). An entry point that declares no parameter is invoked with none.
    /// </summary>
    /// <param name="entryPoint">The procedure the program starts with.</param>
    /// <param name="arguments">What the program was started with, one argument each.</param>
    public static IRuntimeValue[] ProgramArguments(VBTypeMemberSymbol entryPoint, IReadOnlyList<string> arguments)
    {
        if (MemberParameters.Of(entryPoint) is not [ParamArrayParameterSymbol])
        {
            return [];
        }

        var array = NewParamArray(arguments.Count);
        for (var i = 0; i < arguments.Count; i++)
        {
            array.TrySetElement(BindingKnowledge.NewCell(new VBVariantValue(new VBStringValue(arguments[i]))), i);
        }

        return [new VBRuntimeValue<VBRuntimeArrayValue>(new VBRuntimeArrayValue(array))];
    }

    /// <summary>
    /// Invokes <paramref name="procedure"/>, every parameter of which is a scalar passed by value, with <paramref name="arguments"/> - payloads of the
    /// parameters' types, in order: each is what the parameter's cell is made of, and no value is made of it.
    /// </summary>
    internal RuntimeSemanticsEvaluationResult InvokeScalars(VBTypeMemberSymbol procedure, ReadOnlySpan<ScalarPayload> arguments)
        => Activate(procedure, null, arguments, sweep: false);

    /// <summary>
    /// Evaluates every instruction of <paramref name="procedure"/> once, as the entry point of an analysis (<see cref="ProcedureExecutor.Sweep"/>).
    /// </summary>
    /// <param name="procedure">The <c>Sub</c>, <c>Function</c> or property accessor to evaluate.</param>
    /// <returns>Whether every instruction was evaluated.</returns>
    /// <remarks>
    /// The procedure is entered as any procedure is, with a parameter for each of its own, and no caller to say what they hold: each is
    /// its type's default, which an analysis does not trust (<see cref="RuntimeExpressionEvaluator.AssumesVariables"/>). A member of a class is
    /// entered with a <c>Me</c> that is an instance of its class, made for the occasion and not initialized.
    /// </remarks>
    public bool Sweep(VBTypeMemberSymbol procedure)
        => Activate(procedure, [.. MemberParameters.Of(procedure).Select(AssumedArgument(procedure))], [], sweep: true).IsSuccess;

    private Func<VBParameterSymbol, IRuntimeValue> AssumedArgument(VBTypeMemberSymbol procedure) => parameter =>
    {
        // the class is the module the member is declared in, found by its address: a referenced project's class of a name the project also has is its own.
        if (parameter.IsImplicitMe && Session.Symbols.TryGetModule(procedure.ParentUri, out var module) && module is VBClassModuleSymbol classModule)
        {
            var objectId = Session.Objects.CreateObject();
            Session.Symbols.CreateInstance(objectId, classModule);
            return new VBObjectValue(objectId).RuntimeValue;
        }

        // the argument is the caller's, which there is none of: its type's default is what the parameter assumes, and a Variant's says nothing of its subtype.
        return SymbolAddressTable.BoxedValue(parameter.ResolvedType.DefaultValue.AsAssumed());
    };

    // every call but the ones compiled code makes of a compiled procedure (CompiledActivation.EnterDirectly, EnterMemberDirectly) is made here: the
    // program's entry, a call the interpreter or a library makes, an event's handler, an object's Initialize and Terminate. A CLR exception (a defect of the
    // platform, which no handler of the program catches) leaves the stack as deep as this call found it: whatever catches it, between this call and the
    // program's start, goes on with the activations that were there. The calls compiled code makes directly have no such guard of their own: only the code
    // of compiled procedures is between them and this one, and it catches nothing.
    private RuntimeSemanticsEvaluationResult Activate(VBTypeMemberSymbol procedure, IRuntimeValue[]? arguments, ReadOnlySpan<ScalarPayload> payloads, bool sweep)
    {
        var depth = Session.CallStack.Depth;
        var ended = false;
        try
        {
            var result = RunActivation(procedure, arguments, payloads, sweep);
            ended = true;
            return result;
        }
        finally
        {
            if (!ended && Session.CallStack is RuntimeCallStack stack)
            {
                stack.AbandonTo(depth, UncountMe);
            }
        }
    }

    // Me of a member an exception goes by no longer holds its object, which lives for as long as what held it before the call does, whichever engine ran the
    // member. Nothing is destroyed here, and no Class_Terminate runs.
    private void UncountMe(CallStackFrame frame)
    {
        if (frame.Procedure is not { } procedure || MemberParameters.Of(procedure) is not [{ IsImplicitMe: true } me, ..]
            || CellOf(frame, me, frame.Layout is { ParameterSlots: [var slot, ..] } ? slot : -1) is not { } cell)
        {
            return;
        }

        foreach (var (holder, instance) in ObjectReferences.HeldIn(Session, cell))
        {
            if (Session.Objects.IsHeldBy(instance, holder))
            {
                _ = Session.Objects.RemoveRef(instance, holder);
            }
        }
    }

    // an activation that runs the body (Invoke), or that evaluates every instruction of it once (Sweep). Its arguments are runtime values, or - when
    // there are none of those - payloads, for a procedure whose parameters are all scalars passed by value (InvokeScalars).
    private RuntimeSemanticsEvaluationResult RunActivation(VBTypeMemberSymbol procedure, IRuntimeValue[]? arguments, ReadOnlySpan<ScalarPayload> payloads, bool sweep)
    {
        if (!_activations.TryGetValue(procedure, out var activation))
        {
            activation = _activations.GetOrAdd(procedure, ActivationOf);
        }

        if (BodyOf(procedure, activation) is not { } body)
        {
            // a member with no body is a real gap in the platform. A member whose code is not the workspace's
            // never reaches here at all: ICallableBindingFactory binds it to an IExternalDispatcher instead,
            // which is where that decision belongs - at the binding, not inside the thing that runs one kind.
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        var parameters = MemberParameters.Of(procedure);
        if (parameters.Length != (arguments?.Length ?? payloads.Length))
        {
            // arity mismatch: a real static-semantics gap (no call-site argument-count check exists yet
            // either), not something this code invents error handling for.
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        // with no program running, what a Class_Terminate or an event's handler left unhandled (ISessionErrorState.Untrappable) stops nothing that runs next. A
        // program that a host runs begins with none, and keeps the one that ends it: the stack is empty between two calls of one, and in its last wait.
        if (Session.CallStack.Depth == 0 && !Session.Turn.IsRunning)
        {
            Session.Errors.ClearUntrappable();
        }

        // a body whose compiled code holds every variable of its own runs without a frame, as a call compiled code makes directly does, when nothing is to
        // see one: no debugger is attached, and each argument is what the parameter holds as compiled code does - a payload of its scalar type, a String, or
        // the cell of the caller's variable. The frame is made when something is to see it (RuntimeCallStack.MaterializeLights): the interpreter given the
        // activation - at an error, a break, a Stop, an edit while a call waits - an error's trace, or a call made through the invoker with its frame.
        var compiled = sweep ? null : CompiledNow(procedure, body);
        if (compiled?.Body is { NeedsFrame: false } code && Session.Halt.Gate is null && Session.CallStack is RuntimeCallStack stack
            && GivesWithoutFrame(parameters, arguments))
        {
            return ActivateWithoutFrame(procedure, activation, body, code, stack, parameters, arguments, payloads);
        }

        var frame = (CallStackFrame)Session.Symbols.CreateFrame(activation.NodeId, activation.Symbol, activation.Directives);

        // the first parameter of a member of a class is its Me, and the object the member is a call on is what its
        // fields are the storage of.
        if (parameters is [{ IsImplicitMe: true }, ..] && arguments is [VBRuntimeValue<VBRuntimeObjectId> { StoredValue: var target }, ..])
        {
            frame.Target = target;
        }

        (frame.Procedure, frame.Body) = (procedure, body);
        frame.LayOut(activation.Layout);

        if (!Session.CallStack.TryPush(frame))
        {
            return RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.OutOfStackSpace,
                default, Exceptions.VBProcedureCall_OutOfStackSpace_Verbose));
        }

        if (procedure is VBReturningMemberSymbol returning)
        {
            // MS-VBAL §5.3.1: "each invocation of a function declaration has a distinct function result
            // variable" - seeded to the declared return type's own default, exactly like a fresh Dim,
            // before the body ever runs (a Function that never assigns its own name still returns
            // something well-defined, not an uninitialized slot).
            // A record is seeded field by field, as a declared variable of it is: a fixed-size array field has its dimensions, and the fields are the type's as
            // the session has it now (CurrentTypes).
            frame.ReturnValue = returning.ResolvedType is VBUserDefinedType record && Session.Symbols.Defaults is { } defaults
                ? new VBUserDefinedTypeValue(
                    defaults is DeclaredVariableDefaults declared ? declared.CurrentRecordOf(record) : CurrentTypes.Of(Session.Symbols.Resolver, record), defaults)
                : returning.ResolvedType.DefaultValue;
        }

        for (var i = 0; i < parameters.Length; i++)
        {
            var parameter = parameters[i];
            if (arguments is null)
            {
                frame.PushPayload(parameter, payloads[i], activation.Layout.ParameterSlots[i]);
            }
            else if (IsAliased(parameter, arguments[i]) && arguments[i] is CellReference shared)
            {
                // a variable of the caller held in a cell, which the parameter is a second name for: the parameter's slot holds the very cell, so
                // what one writes the other reads, as through an address - with no address made, and none looked up.
                frame.PushAlias(parameter, shared.Cell, activation.Layout.ParameterSlots[i], shared.ReferencedType);
            }
            else if (IsAliased(parameter, arguments[i]) && arguments[i] is VBRuntimeReference reference)
            {
                // MS-VBAL §5.3.1.11: "a reference parameter binding is defined... referring to the
                // variable referenced by the argument's expression" - true aliasing onto the caller's own
                // storage, set up by RuntimeExpressionEvaluator when it could resolve the argument's own
                // address. A write inside this activation is visible to the caller instantly; no
                // copy-back step is needed because nothing was ever copied.
                frame.PushByRef(parameter, reference.Value, reference.DeclaredType);
            }
            else
            {
                // ByVal, or ByRef with a non-addressable argument (a literal, an expression result) -
                // MS-VBAL §5.3.1.11's own "otherwise" case: a fresh local, Let-assigned from the
                // argument's value, never aliasing anything the caller can see again.
                var held = frame.HoldArgument(parameter, parameter.ResolvedType, arguments[i], activation.Layout.ParameterSlots[i]);

                // the local holds what it was given for as long as the activation does, whatever the caller does with its own variable meanwhile -
                // Me as much as any: a member that lets go of the last variable of its own object still runs on a live object. An object New is
                // initializing is held by the New expression's temporary (ObjectReferences.HoldTemporarily) until the statement is over, so letting go
                // of Me when Initialize returns does not destroy it. A parameter of a type that holds no object (a number, a String) has nothing to count.
                if (ObjectReferences.CanHoldAnObject(parameter.ResolvedType) && (held ?? (frame.TryResolve(parameter, out var resolved) ? resolved : null)) is { } cell)
                {
                    ObjectReferences.Rebind(Session, cell, ObjectReferences.Held.None);
                }
            }
        }

        var hasRoom = HoistLocals(Session, frame, MemberLocals.Of(procedure));

        var context = new RuntimeEvaluationContext(procedure.Uri);
        var outcome = !hasRoom ? RuntimeExecutionOutcome.Error(ArrayMemory.OutOfMemory())
            : !sweep
            ? Run(frame, body, context, compiled)
            : Executor.Sweep(Session, frame, body, context) ? RuntimeExecutionOutcome.ExitProcedure : RuntimeExecutionOutcome.InternalError;

        // a program that was stopped does not unwind: the objects its locals held are not let go of, because that is where a Terminate would run, and an End
        // runs none. What it leaves is the session's to clear (ISessionSymbols.ResetStorage) when it is over, or to keep when it is only broken. An error that
        // ends the program is an end too.
        if (outcome.Kind is not (RuntimeExecutionOutcomeKind.Halt or RuntimeExecutionOutcomeKind.Break) && !EndsTheProgram(outcome))
        {
            ReleaseLocals(frame, MemberLocals.Of(procedure), parameters, arguments);

            // a Class_Terminate that letting go of them ran, and that left an error unhandled, fails the call with it - which no handler of the caller
            // handles (ISessionErrorState.Untrappable).
            if (Session.Errors.Untrappable is { } untrappable && outcome.Kind is not RuntimeExecutionOutcomeKind.Error)
            {
                outcome = RuntimeExecutionOutcome.Error(untrappable);
            }

            // one that ended or stopped the program ends the call so, whatever the call's own outcome was.
            outcome = ProcedureExecutor.StoppedOutcome(Session) ?? outcome;
        }

        // A program that was stopped by a Stop, or by a break, is suspended and not over (MS-VBAL 5.4.2.11): "all variables maintain their state if execution resumes". Its
        // activations stay on the stack, innermost on top, each with its locals and the place it stopped at, for as long as the session has not been told to let the program
        // go (SessionWipe.Abandon). An End is over, and the wipe that follows it pops what is left of it.
        if (outcome.Kind is not RuntimeExecutionOutcomeKind.Break)
        {
            Session.CallStack.TryPop(out _);
        }

        return outcome.Kind switch
        {
            RuntimeExecutionOutcomeKind.ExitProcedure => RuntimeSemanticsEvaluationResult.Success(
                procedure is VBReturningMemberSymbol ? frame.ReturnValue! : VBVoidValue.Void),
            RuntimeExecutionOutcomeKind.Error => RuntimeSemanticsEvaluationResult.Error(outcome.ErrorInfo!),
            // Halt (End) and Break (Stop) have no answer to give: this return type is a value or an error, and a call that was
            // stopped is neither. It fails as a call fails that has no answer, and the session says why (ISessionHalt) - which is
            // what the Run of the procedure that made the call, and the host that started the program, ask when they see it.
            _ => RuntimeSemanticsEvaluationResult.InternalError(),
        };
    }

    // the body run compiled when the session runs compiled code and the procedure is compiled, and in the interpreter otherwise: an
    // analysis, a session whose calls an interceptor may answer, a debugger attached, an error a Class_Terminate left unhandled, a program that ended or was
    // stopped and a break asked for that is not answered yet are the interpreter's, which stops before the first instruction, where compiled code would look
    // only at the back edge of a loop. A
    // procedure is not compiled when payloads are not used, and the compiler says so (CompiledNow).
    private RuntimeExecutionOutcome Run(CallStackFrame frame, InstructionList body, RuntimeEvaluationContext context, CompilationResult? compiled)
    {
        if (compiled is null)
        {
            return Executor.Run(Session, frame, body, context);
        }

        if (compiled.Body is { } code)
        {
            // the activation of the body that last returned from a call the invoker made of it, which this call is made in (CompiledBody.Spares): each call
            // of a procedure the invoker runs (one with a String parameter or local, among others) would otherwise make one and let go of it. The spare is
            // taken while the activation runs, so a recursion makes its own.
            var spare = code.Spares.GetValue(this, static _ => new StrongBox<CompiledActivation?>());
            if (Interlocked.Exchange(ref spare.Value, null) is not { } activation || !activation.Runs(code, body, this))
            {
                activation = new CompiledActivation(Session, frame, body, Executor, context, code, this);
                code.CountInvokerActivationMade();
            }
            else
            {
                activation.BeginAgain(frame, context);
            }

            var outcome = code.Run(activation);

            // an activation that returned from its compiled code, the interpreter never given its frame, holds nothing of the call: the next call of the body
            // is made in it again, as a call compiled code makes directly is made in the activation that last left its place of the stack.
            if (outcome.Kind is RuntimeExecutionOutcomeKind.ExitProcedure && activation.ReturnedInCompiledCode)
            {
                activation.LetGoAfterCall();
                Volatile.Write(ref spare.Value, activation);
            }

            return outcome;
        }

        // a test that expects every procedure it runs to be compiled fails the call of one that is not, rather than run it interpreted unnoticed.
        return CompiledExecution.IsStrict ? RuntimeExecutionOutcome.InternalError : Executor.Run(Session, frame, body, context);
    }

    // what the compiler made of the procedure's body when the session runs compiled code now (Run); null when the interpreter runs it, as it does the first
    // calls of a procedure with no loop (ProcedureCompiler.FirstCalls).
    private CompilationResult? CompiledNow(VBTypeMemberSymbol procedure, InstructionList body)
        => CompiledExecution.EngineFor(Session.Environment.ExecutionEngine) is not VBExecutionEngine.Compiled
            || Interprets || Executor.Observation is not null || Session.Halt.WantsInterpreter || Session.Halt.Pending is not null
            || Session.Errors.Untrappable is not null || Executor.IsCancellationPending || Bodies is not ProgramImage image
            ? null
            : image.Compiler.AfterFirstCalls(Session, Executor.Expressions, procedure, body, isCall: true);

    // whether each argument is what compiled code holds its parameter as, with no let-coercion to make (MS-VBAL §5.3.1.11): a payload of the scalar type of a
    // parameter passed by value, or of one passed by reference given a value; the cell of the caller's variable, for one passed by reference given it; a
    // String, or the cell of the caller's String variable. Arguments given as payloads are of their parameters' types (InvokeScalars).
    private static bool GivesWithoutFrame(ImmutableArray<VBParameterSymbol> parameters, IRuntimeValue[]? arguments)
    {
        if (arguments is null)
        {
            return true;
        }

        for (var i = 0; i < parameters.Length; i++)
        {
            var (parameter, argument) = (parameters[i], arguments[i]);
            var given = ScalarPayload.IsScalar(parameter.ResolvedType)
                ? IsAliased(parameter, argument)
                    ? argument is CellReference { Cell: ScalarCell, ReferencedType: null }
                    : ScalarPayload.TryOf(parameter.ResolvedType, argument, out _)
                : ProcedureAnalysis.IsText(parameter.ResolvedType)
                    && (IsAliased(parameter, argument)
                        ? argument is CellReference { Cell: TextCell, ReferencedType: null }
                        : argument is VBRuntimeValue<string>);
            if (!given)
            {
                return false;
            }
        }

        return true;
    }

    // the activation of a call of a procedure whose compiled code holds every variable of its own, on the stack without a frame (Activate): its parameters
    // given their arguments as compiled code holds them, and its body run. It ends as a call compiled code made directly ends (PopCompiledActivation) - and,
    // when it was given its frame while it ran, as Activate ends any: what the frame holds let go of, unless the program was stopped in it.
    private RuntimeSemanticsEvaluationResult ActivateWithoutFrame(VBTypeMemberSymbol procedure, Activation activation, InstructionList body, CompiledBody code,
        RuntimeCallStack stack, ImmutableArray<VBParameterSymbol> parameters, IRuntimeValue[]? arguments, ReadOnlySpan<ScalarPayload> payloads)
    {
        if (CompiledActivation.EnterThroughInvoker(Session, stack, procedure, body, Executor, code, this, out var made) is not { } light)
        {
            return RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.OutOfStackSpace,
                default, Exceptions.VBProcedureCall_OutOfStackSpace_Verbose));
        }

        if (made)
        {
            code.CountInvokerActivationMade();
        }

        var slots = activation.Layout.ParameterSlots;
        for (var i = 0; i < parameters.Length; i++)
        {
            var (parameter, slot) = (parameters[i], slots[i]);
            if (arguments is null)
            {
                light.GivePayload(slot, payloads[i]);
            }
            else if (arguments[i] is VBRuntimeValue<string> text)
            {
                light.TakeText(slot, text.Value);
            }
            else if (arguments[i] is CellReference { Cell: TextCell variable })
            {
                light.TakeTextReference(slot, variable);
            }
            else if (arguments[i] is CellReference { Cell: ScalarCell cell })
            {
                light.GiveReference(slot, cell);
            }
            else if (ScalarPayload.TryOf(parameter.ResolvedType, arguments[i], out var payload) && IsByRef(parameter.ParameterKind))
            {
                // a value given to a parameter passed by reference is held in a cell of the activation's own, as the frame holds it (HoldArgument).
                var own = ScalarCell.Of(payload);
                own.IsGivenValue = true;
                light.GiveReference(slot, own);
            }
            else
            {
                light.GivePayload(slot, payload);
            }
        }

        var outcome = code.Run(light);

        // a call that failed or was stopped while holding objects without a frame ends in its frame, which says what is let go of (EndsTheProgram).
        if (light.HeldFrame is null && outcome.Kind is not RuntimeExecutionOutcomeKind.ExitProcedure && light.HoldsObjects)
        {
            stack.MaterializeLights();
        }

        VBTypedValue result = VBVoidValue.Void;
        if (light.HeldFrame is { } frame)
        {
            if (outcome.Kind is not (RuntimeExecutionOutcomeKind.Halt or RuntimeExecutionOutcomeKind.Break) && !EndsTheProgram(outcome))
            {
                ReleaseLocals(frame, MemberLocals.Of(procedure), parameters, arguments);
            }

            if (procedure is VBReturningMemberSymbol returning)
            {
                result = frame.ReturnValue ?? returning.ResolvedType.DefaultValue;
            }

            outcome = PopCompiledActivation(outcome);
        }
        else
        {
            // what its objects hold is let go of first, while it is on the stack, as a frame's end lets go of it: a Class_Terminate that runs then gives it
            // its frame, with which it is taken off the stack.
            var returned = light.EndWithoutFrame();
            if (procedure is VBReturningMemberSymbol returning)
            {
                result = returned ?? returning.ResolvedType.DefaultValue;
            }

            outcome = PopCompiledActivation(outcome, light: light.HeldFrame is null);
        }

        return outcome.Kind switch
        {
            RuntimeExecutionOutcomeKind.ExitProcedure => RuntimeSemanticsEvaluationResult.Success(result),
            RuntimeExecutionOutcomeKind.Error => RuntimeSemanticsEvaluationResult.Error(outcome.ErrorInfo!),
            _ => RuntimeSemanticsEvaluationResult.InternalError(),
        };
    }

    // MS-VBAL §5.3.1.10: the procedure extent variables cease to exist with the activation, and an object that was
    // held by one of them only is destroyed with it - which is where its Terminate runs. What the function returns
    // is taken by whoever called it: it is held as a temporary of the caller's statement first (ObjectReferences.HoldTemporarily),
    // and the function result variable, the blocks still open, the locals and the ByVal parameters let go of what they held
    // after it. A Static local outlives the activation and is not in the frame.
    private void ReleaseLocals(CallStackFrame frame, ImmutableArray<BoundTypedSymbol> locals, ImmutableArray<VBParameterSymbol> parameters, IRuntimeValue[]? arguments)
    {
        ObjectReferences.HoldTemporarily(Session, frame.ReturnValue);
        if (frame.HasResultCell)
        {
            ObjectReferences.Release(Session, frame.ResultCell);
        }

        // what its blocks hold, before its variables (MS-VBA, observed in Excel): what a For Each's collection expression made, the enumerator or array of a
        // loop a GoSub or a handler left, and the target of a With block the activation left by returning from inside it.
        foreach (var holder in frame.TakeBlockHolders())
        {
            ObjectReferences.Release(Session, holder);
        }

        // the cells are read by the number of their slot when they have one, and looked up by their symbol otherwise. An activation an edit relaid holds
        // the locals the procedure declares now, in its order, and those the edit removed, each looked up by its symbol.
        var layout = frame.Layout;
        if (frame.EditedLocals is { } edited)
        {
            (locals, layout) = ([.. edited.Concat(frame.RetiredLocals).OfType<BoundTypedSymbol>()], null);
        }

        for (var i = 0; i < locals.Length; i++)
        {
            // a variable of a type that holds no object (a number, a String) has nothing to let go of, and is not looked up.
            if (locals[i] is not VBLocalVariableSymbol { IsStatic: false } variable || !ObjectReferences.CanHoldAnObject(variable.ResolvedType)
                || CellOf(frame, variable, layout is { LocalSlots.Length: var count } && count == locals.Length ? layout.LocalSlots[i] : -1) is not { } handle)
            {
                continue;
            }

            ObjectReferences.Release(Session, handle);
        }

        // a local declared by a statement typed where the program waited (MS-VBAL §5.6.10, §5.4.3.3) is the activation's, though its procedure does not list
        // it. Unless it is one of the locals above (an edit relays the activation with those it keeps and retires the rest), what it holds is let go of here.
        if (frame.DeclaredAtAStop is { Count: > 0 } declaredAtAStop)
        {
            for (var i = 0; i < declaredAtAStop.Count; i++)
            {
                if (declaredAtAStop[i] is VBLocalVariableSymbol variable && ObjectReferences.CanHoldAnObject(variable.ResolvedType)
                    && !locals.Any(local => local.SemanticId == variable.SemanticId) && CellOf(frame, variable, -1) is { } handle)
                {
                    ObjectReferences.Release(Session, handle);
                }
            }
        }

        // a local whose name an edit gave another variable of the activation: what it held goes with the activation.
        foreach (var retired in frame.RetiredCells)
        {
            ObjectReferences.Release(Session, retired);
        }

        // a ByVal parameter is a local of the activation as much as a Dim is (MS-VBAL §5.3.1.11): what it holds it lets go of with it. Which parameters
        // were given a copy is read again from the arguments, rather than remembered in a list made for each call. Parameters given
        // payloads are all ByVal (InvokeScalars): a Variant one may have been Set to an object since.
        layout = frame.Layout;
        for (var i = 0; i < parameters.Length; i++)
        {
            var parameter = parameters[i];
            if ((arguments is null || !IsAliased(parameter, arguments[i])) && ObjectReferences.CanHoldAnObject(parameter.ResolvedType)
                && CellOf(frame, parameter, layout is { ParameterSlots.Length: var count } && count == parameters.Length ? layout.ParameterSlots[i] : -1) is { } handle)
            {
                ObjectReferences.Release(Session, handle);
            }
        }
    }

    // MS-VBAL §5.4.3: "Create the function result variable and any procedure extent local variables
    // declared within the procedure" is step 4 of procedure invocation, after parameters (steps 1-2)
    // and the error-handling policy reset (step 3, already free - CallStackFrame.ErrorHandler defaults
    // to Disabled on every freshly-constructed frame) and the return-value seed (also already done).
    // A Dim (procedure extent) gets a fresh Push every call, seeded to its declared type's own default,
    // freed with the rest of the frame when this call returns. A Static (module extent) instead needs
    // storage that OUTLIVES this call - ISymbolResolver.TryAllocate reserves it in the session's own
    // module-level heap, the same tier a module field uses, deliberately NOT via ISessionSymbols.TryDefine:
    // TryDefine's own bucket-add would register the SAME symbol a second time, since a procedure's own
    // Locals (ScopeTreeBuilder.LocalsOf, mirroring how Parameters already "ride on" their own procedure
    // symbol) already makes it resolvable by name on its own - a real ambiguous-name risk, not just
    // redundant work. CallStackAwareSymbolResolver already falls through to this same session-level
    // storage for any Local-scoped symbol the current frame doesn't itself declare, so a Static local
    // never needs a frame binding at all. TryAllocate itself is safe to call every time (a symbol
    // already allocated just gets a fresh, independent copy of the same default value - see its own
    // xmldoc), but only the FIRST call should actually happen: every later call must see whatever the
    // previous call's own body last wrote, not get reset back to the default.
    // what a variable's storage starts as: its type's default, except for an array, which is as big as it was declared.
    internal static VBTypedValue DefaultValueOf(IRuntimeSession session, VBLocalVariableSymbol variable)
        => session.Symbols.Defaults?.DefaultValueOf(variable) ?? variable.ResolvedType.DefaultValue;

    /// <summary>
    /// Lays an activation out as its procedure, edited while the program waited, now declares its locals, each declared as the activation's own were when it
    /// began: a <c>Dim</c> at its default, on the activation; a <c>Static</c> at its default, where the procedure's statics are, when it has no storage yet.
    /// The <c>Dim</c>s it lets go of when it returns, in the order the procedure declares them (<see cref="CallStackFrame.EditedLocals"/>).
    /// </summary>
    /// <param name="session">The session the program is in.</param>
    /// <param name="frame">The activation.</param>
    /// <param name="procedure">The procedure the activation is of, as it is defined now.</param>
    /// <param name="goesOn">
    /// Whether the program goes on with the edit: a local the edit removed is retired then - held until the activation returns, with nothing naming it - and
    /// a local declared again under the name of one the activation holds that is not it (one retired, or one a statement typed at a stop declared as
    /// another type) is a variable of its own, at its default. A statement typed at the stop meanwhile (<see langword="false"/>) is only given the locals
    /// the activation holds nothing of yet, so that an edit taken back before the program goes on loses nothing.
    /// </param>
    /// <returns>How many locals were declared.</returns>
    public static int DeclareAddedLocals(IRuntimeSession session, CallStackFrame frame, VBTypeMemberSymbol procedure, bool goesOn)
    {
        // what the activation holds: the procedure's locals it began with and those declared at a stop, or, once an edit relaid it, those it was relaid with.
        var held = (frame.EditedLocals ?? [.. MemberLocals.Of(frame.Procedure ?? procedure).OfType<VBLocalVariableSymbol>().Where(local => !local.IsStatic)])
            .Concat(frame.DeclaredAtAStop).GroupBy(local => local.SemanticId).ToDictionary(group => group.Key, group => group.Last());
        var retired = frame.RetiredLocals.ToDictionary(local => local.SemanticId);
        var declared = MemberLocals.Of(procedure).OfType<VBLocalVariableSymbol>().ToList();

        var fresh = new List<BoundTypedSymbol>();
        var locals = new List<Symbol>();
        foreach (var local in declared)
        {
            if (local.IsStatic)
            {
                // a Static declared under the name of a local the activation holds (one the edit removed, or the Dim it made a Static) is not that cell: the cell is
                // held apart and let go of when the activation returns, and the Static is where the procedure's statics are.
                if (goesOn && frame.TryResolve(local, out _))
                {
                    frame.Retire(local);
                    _ = retired.Remove(local.SemanticId);
                }

                fresh.Add(local);
                continue;
            }

            locals.Add(local);
            var isRetired = retired.ContainsKey(local.SemanticId);
            var stopDeclared = frame.DeclaredAtAStop.Any(other => other.SemanticId == local.SemanticId);
            if (held.TryGetValue(local.SemanticId, out var was) && !isRetired
                && !(goesOn && stopDeclared && !Equals(((ITypedSymbol)was).ResolvedType, local.ResolvedType)))
            {
                continue;
            }

            // a cell the activation has of the name that is no longer this local's is held apart, and let go of when the activation returns: the local is a
            // variable of its own. One a statement typed at the stop declared stays the activation's until the program goes on with the edit, which may yet be
            // taken back.
            if (frame.TryResolve(local, out _))
            {
                if (!goesOn && !isRetired)
                {
                    continue;
                }

                frame.Retire(local);
            }

            _ = retired.Remove(local.SemanticId);
            fresh.Add(local);
        }

        // a local the edit removed is held until the activation returns.
        if (goesOn)
        {
            foreach (var (id, was) in held)
            {
                if (!declared.Any(local => local.SemanticId == id))
                {
                    retired[id] = was;
                }
            }
        }
        else
        {
            locals = [.. held.Values.Where(was => !frame.DeclaredAtAStop.Contains(was)), .. fresh.Where(local => local is VBLocalVariableSymbol { IsStatic: false })];
        }

        _ = HoistLocals(session, frame, [.. fresh], numbered: false);
        frame.Relaid(locals, [.. retired.Values]);
        return fresh.Count;
    }

    // numbered: whether the locals are the procedure's own, which the frame's layout numbers; locals added by an edit are no part of its layout.
    // false when there is no memory for the elements of an array: the frame has every local, and the procedure is not run (error 7).
    internal static bool HoistLocals(IRuntimeSession session, CallStackFrame frame, ImmutableArray<BoundTypedSymbol> locals, bool numbered = true)
    {
        // the locals of the procedure the frame is laid out as are in its slots by number.
        var layout = numbered && frame.Layout is { } own && own.LocalSlots.Length == locals.Length ? own : null;
        var slots = layout?.LocalSlots ?? default;
        // the layout says once for every activation that no local is an array to reserve memory for.
        var reserves = layout?.DeclaresFixedSizeArray ?? true;
        var hasRoom = true;
        for (var i = 0; i < locals.Length; i++)
        {
            var local = locals[i];
            if (local is not VBLocalVariableSymbol variable)
            {
                // VBLocalConstantSymbol (a local Const): MS-VBAL's own value is a compile-time
                // substitution, never a runtime address - the symbol carries its declaration's own
                // expression, and RuntimeExpressionEvaluator folds that at each use site, so there is
                // nothing here to hoist. One that carries no expression has no value to read at all,
                // and reading it resolves to InternalError.
                continue;
            }

            if (variable.IsStatic)
            {
                // a member of a class called on an object: MS-VBA gives each object its own Static local (observed in Excel), which the
                // object holds beside its fields, where MS-VBAL §5.4.3.1 gives it module extent.
                if (frame.Target is { } target && session.Symbols.TryGetInstance(target, out var instance))
                {
                    if (!instance.TryResolve(variable, out _) && TryMake(out var initial))
                    {
                        instance.Push(variable, initial);
                    }
                }
                else if (!session.Symbols.Resolver.TryGetAddress(variable, out _) && TryMake(out var initial))
                {
                    session.Symbols.Resolver.TryAllocate(variable, initial, out _);
                }
            }
            else
            {
                _ = TryMake(out var initial);
                frame.Push(variable, initial, slots.IsDefault ? -1 : slots[i]);
            }

            // a Static there is no memory for is given no storage: the next call tries again.
            bool TryMake(out VBTypedValue initial)
            {
                initial = DefaultValueOf(session, variable);
                var isMade = !reserves || ArrayMemory.TryReserve(session, initial);
                hasRoom &= isMade;
                return isMade;
            }
        }

        return hasRoom;
    }

    // what an activation of a procedure is made of that the procedure alone decides, made once for each procedure the session activates
    // (SessionSymbols.Activations), for the version of the session's symbols it was made under (Version): a procedure that is defined again is another
    // symbol, and the module's Option directives are as the table has them. Its layout too, which is the symbol's.
    // Its body is not among them: a module loaded again while a program is broken replaces it for the calls made after - the activation remembers the body
    // it found, with the program image it found it in (Body), which is the body as long as the image is the same.
    internal sealed record class Activation(
        StaticSymbol Symbol, SyntaxNodeId NodeId, ModuleDirectives Directives, LanguageCore.Binding.FrameLayout Layout, int Version)
    {
        public FoundBody? Body;
    }

    internal sealed record class FoundBody(object Image, InstructionList List);

    // the body of the procedure in the program image as it is now: looked up by the procedure's identity, a string hashed and a tree walked, once for
    // each image a load leaves rather than once for each call.
    private InstructionList? BodyOf(VBTypeMemberSymbol procedure, Activation activation)
    {
        object image = Bodies is ProgramImage program ? program.Procedures : Bodies;
        if (activation.Body is { } found && ReferenceEquals(found.Image, image) && Bodies is ProgramImage)
        {
            return found.List;
        }

        if (!Bodies.TryGetValue(procedure.SemanticId, out var body))
        {
            return null;
        }

        activation.Body = new FoundBody(image, body);
        return body;
    }

    private readonly ConcurrentDictionary<VBTypeMemberSymbol, Activation> _activations = new(ReferenceEqualityComparer.Instance);

    /// <summary>The body of <paramref name="procedure"/> as this invoker runs it; <see langword="null"/> when it has none.</summary>
    internal InstructionList? BodyOf(VBTypeMemberSymbol procedure)
        => BodyOf(procedure, _activations.TryGetValue(procedure, out var activation) ? activation : _activations.GetOrAdd(procedure, ActivationOf));

    /// <summary>
    /// The procedures of the program as this invoker runs them now, which a module loaded again replaces: while it is the same, so is the body of each
    /// (<see cref="BodyOf(VBTypeMemberSymbol)"/>). <see langword="null"/> when the bodies are not a program's.
    /// </summary>
    internal object? Image => Bodies is ProgramImage program ? program.Procedures : null;

    /// <summary>
    /// Whether <paramref name="form"/>, compiled now if it wasn't, can be called (<see cref="Compiled.ProcedureCompiler.Prepares"/>).
    /// </summary>
    /// <param name="form">The form.</param>
    internal bool PreparesBare(BareForm form) => Bodies is ProgramImage image && image.Compiler.Prepares(form);

    /// <summary>
    /// The activation of <paramref name="procedure"/> a call compiled code makes of it runs in, when it is compiled too and every parameter of it is a scalar
    /// passed by value: laid out, and on the call stack, as <see cref="InvokeScalars"/> would make it - but holding nothing. The callee's
    /// compiled code is given its arguments, and holds its parameters and its variables; it gives the frame their cells only when the activation is handed to
    /// the interpreter, or a debugger is to see them (<c>CompiledActivation.Spill</c>).
    /// </summary>
    /// <returns><see langword="null"/> when the call stack is full: the call is then made as any other, which says so (<see cref="VBRuntimeErrorId.OutOfStackSpace"/>).</returns>
    internal CallStackFrame? PushCompiledActivation(VBTypeMemberSymbol procedure, InstructionList body)
    {
        var frame = CreateCompiledFrame(procedure, body);
        return Session.CallStack.TryPush(frame) ? frame : null;
    }

    /// <summary>
    /// The frame of an activation of <paramref name="procedure"/> a call compiled code made of it, as <see cref="PushCompiledActivation"/> makes it, but not
    /// pushed: the frame of an activation that was on the stack without one, which the stack pushes where the activation is.
    /// </summary>
    internal CallStackFrame CreateCompiledFrame(VBTypeMemberSymbol procedure, InstructionList body)
    {
        if (!_activations.TryGetValue(procedure, out var activation))
        {
            activation = _activations.GetOrAdd(procedure, ActivationOf);
        }

        var frame = (CallStackFrame)Session.Symbols.CreateFrame(activation.NodeId, activation.Symbol, activation.Directives);
        (frame.Procedure, frame.Body) = (procedure, body);
        frame.LayOut(activation.Layout);
        return frame;
    }

    /// <summary>
    /// The end of an activation <see cref="PushCompiledActivation"/> made, as <see cref="InvokeScalars"/> ends one: what an error a <c>Class_Terminate</c> left
    /// unhandled, or an <c>End</c> or a <c>Stop</c> in one, makes of its outcome, and the frame off the stack, unless the program was stopped in it, which
    /// leaves it there. Its parameters and variables
    /// are scalars, which hold no object to let go of. An activation that is on the stack without a frame (<paramref name="light"/>) is taken off it as it is.
    /// </summary>
    /// <returns>The activation's outcome, as its caller is to see it.</returns>
    internal RuntimeExecutionOutcome PopCompiledActivation(RuntimeExecutionOutcome outcome, bool light = false)
    {
        if (outcome.Kind is not (RuntimeExecutionOutcomeKind.Halt or RuntimeExecutionOutcomeKind.Break or RuntimeExecutionOutcomeKind.Error)
            && Session.Errors.Untrappable is { } untrappable)
        {
            outcome = RuntimeExecutionOutcome.Error(untrappable);
        }

        outcome = ProcedureExecutor.StoppedOutcome(Session) ?? outcome;
        if (light)
        {
            ((RuntimeCallStack)Session.CallStack).PopLight();
        }
        else if (outcome.Kind is not RuntimeExecutionOutcomeKind.Break)
        {
            Session.CallStack.TryPop(out _);
        }

        return outcome;
    }

    /// <summary>
    /// The activation of <paramref name="member"/>, a member of a class, that a call compiled code makes of it on <paramref name="receiver"/> runs in:
    /// made as <see cref="Activate"/> makes one, on the stack, the object its <c>Target</c>, <c>Me</c> held for as long as the
    /// activation is, its function result and its locals made. Its other parameters are the member's compiled code's, given as a call compiled code makes
    /// of a procedure gives them (<see cref="PushCompiledActivation"/>).
    /// </summary>
    /// <param name="member">The member called.</param>
    /// <param name="body">The member's lowered body.</param>
    /// <param name="receiver">The reference to the object the member is called on.</param>
    /// <returns><see langword="null"/> when the call stack is full, or there is no memory for an array the member declares: the call is then made as any
    /// other, which says so (<see cref="VBRuntimeErrorId.OutOfStackSpace"/>, <see cref="VBRuntimeErrorId.OutOfMemory"/>).</returns>
    internal CallStackFrame? PushMemberActivation(VBTypeMemberSymbol member, InstructionList body, VBRuntimeValue<VBRuntimeObjectId> receiver)
    {
        var frame = CreateCompiledFrame(member, body);
        frame.Target = receiver.StoredValue;
        if (!Session.CallStack.TryPush(frame))
        {
            return null;
        }

        if (member is VBReturningMemberSymbol returning)
        {
            frame.ReturnValue = returning.ResolvedType.DefaultValue;
        }

        // Me is held as Activate holds a parameter given a copy of its argument: the member runs on a live object, whatever its code does with the
        // variables that refer to it.
        var me = MemberParameters.Of(member)[0];
        if ((frame.HoldArgument(me, me.ResolvedType, receiver, frame.Layout!.ParameterSlots[0]) ?? (frame.TryResolve(me, out var resolved) ? resolved : null)) is { } cell)
        {
            ObjectReferences.Rebind(Session, cell, ObjectReferences.Held.None);
        }

        if (!HoistLocals(Session, frame, MemberLocals.Of(member)))
        {
            ReleaseLocals(frame, MemberLocals.Of(member), MemberParameters.Of(member), arguments: null);
            Session.CallStack.TryPop(out _);
            return null;
        }

        return frame;
    }

    /// <summary>
    /// The frame of an activation of <paramref name="member"/>, a member of a class, that a call compiled code made of it on an object entered without one,
    /// as <see cref="PushMemberActivation"/> makes it, but not pushed: <paramref name="target"/> its object, its function result made,
    /// and <c>Me</c> held in <paramref name="me"/>, the cell the activation held it in, which holds its reference already. The activation gives it its other
    /// parameters and its variables, in the cells it holds them in (<see cref="CreateCompiledFrame"/>).
    /// </summary>
    /// <param name="member">The member called.</param>
    /// <param name="body">The member's lowered body.</param>
    /// <param name="target">The object the member was called on.</param>
    /// <param name="me">The cell the activation holds <c>Me</c> in.</param>
    /// <returns>The frame, not pushed.</returns>
    internal CallStackFrame CreateMemberFrame(VBTypeMemberSymbol member, InstructionList body, VBRuntimeObjectId target, ValueBindingHandle me)
    {
        var frame = CreateCompiledFrame(member, body);
        frame.Target = target;
        if (member is VBReturningMemberSymbol returning)
        {
            frame.ReturnValue = returning.ResolvedType.DefaultValue;
        }

        var parameter = MemberParameters.Of(member)[0];
        frame.PushObject(parameter, parameter.ResolvedType, me, frame.Layout!.ParameterSlots[0]);
        return frame;
    }

    /// <summary>
    /// The end of an activation <see cref="PushMemberActivation"/> made, or of one compiled code made of a procedure and gave a frame, as
    /// <see cref="Activate"/> ends one: <c>Me</c> and the objects its parameters and locals held let go of (MS-VBAL §5.3.1.10), unless the program was
    /// stopped in it, and then as <see cref="PopCompiledActivation"/> ends it.
    /// </summary>
    /// <param name="frame">The activation's frame.</param>
    /// <param name="member">The member or the procedure the activation is of.</param>
    /// <param name="outcome">How the member's code ended.</param>
    /// <param name="arguments">
    /// The arguments as the call gave them, which say which parameters passed by reference are their caller's variable, and let go of nothing;
    /// <see langword="null"/> when none is.
    /// </param>
    /// <returns>The activation's outcome, as its caller is to see it.</returns>
    internal RuntimeExecutionOutcome PopMemberActivation(CallStackFrame frame, VBTypeMemberSymbol member, RuntimeExecutionOutcome outcome,
        IRuntimeValue[]? arguments = null)
    {
        if (outcome.Kind is not (RuntimeExecutionOutcomeKind.Halt or RuntimeExecutionOutcomeKind.Break) && !EndsTheProgram(outcome))
        {
            ReleaseLocals(frame, MemberLocals.Of(member), MemberParameters.Of(member), arguments);
        }

        return PopCompiledActivation(outcome);
    }

    // whether an error that leaves an activation ends the program: no activation on the stack handles it, or a Class_Terminate left it unhandled, which
    // nothing handles. The program ends there as an End ends it: nothing is unwound, and no Terminate runs for what the activations held (MS-VBA, measured
    // in Excel), and the session is wiped once the program is over. A statement run while the program waits, and a breakpoint's condition, are not the
    // program, and an event handled between two programs ends none: what they leave is let go of.
    private bool EndsTheProgram(RuntimeExecutionOutcome outcome)
        => outcome.Kind is RuntimeExecutionOutcomeKind.Error && AnErrorEndsTheProgram;

    /// <summary>
    /// Whether what runs is the debugger's and not the program's (<see cref="ProcedureExecutor.RunsBesideTheProgram"/>).
    /// </summary>
    internal bool RunsBesideTheProgram => Executor.RunsBesideTheProgram(Session);

    /// <summary>
    /// Whether an error raised where the program is ends it, with nothing unwound: what the activations and the call that failed hold is not let go of.
    /// </summary>
    internal bool AnErrorEndsTheProgram => !RunsBesideTheProgram && NothingHandlesAnError(Session);

    /// <summary>
    /// Whether <paramref name="session"/>'s program runs, and no activation on its stack handles an error raised where it is.
    /// </summary>
    /// <param name="session">The session the program runs in.</param>
    internal static bool NothingHandlesAnError(IRuntimeSession session)
        => session.Turn.IsRunning
            && !SuspendableExecution.WaitsAtAStop(session)
            && (session.Errors.Untrappable is not null
                || !session.CallStack.Frames.OfType<CallStackFrame>().Any(frame => frame.ErrorHandler.Mode is not ErrorHandlingMode.Disabled));

    /// <summary>
    /// What <paramref name="procedure"/>, whose body is <paramref name="list"/>, was compiled to, compiled now if it wasn't, as this invoker would run it
    /// (<see cref="Run"/>); <see langword="null"/> while its first calls are to be made, through the invoker, which counts them
    /// (<see cref="ProcedureCompiler.FirstCalls"/>).
    /// </summary>
    /// <param name="procedure">The procedure.</param>
    /// <param name="list">The procedure's lowered body.</param>
    /// <returns>What it was compiled to, or why it is not compiled; <see langword="null"/> when it is not yet.</returns>
    internal CompilationResult? CompilationOf(VBTypeMemberSymbol procedure, InstructionList list)
        => Bodies is ProgramImage image ? image.Compiler.AfterFirstCalls(Session, Executor.Expressions, procedure, list, isCall: false) : null;

    // MS-VBAL 5.2.1: a procedure's code runs under the Option directives of the module declaring it, whichever module called it. A StaticSymbol has no link
    // back to its module, so the frame is what carries them.
    // the session's activation of the procedure, while the session's symbols are as they were when it was made: each execution composes an invoker of its
    // own, and an activation it made would otherwise be made again by the next. The session keeps an activation with no body, and each invoker finds the
    // body in its own copy: what the session keeps holds only what the symbol decides, nothing of a program image or of the session, so a symbol that
    // outlives its session keeps neither alive.
    private Activation ActivationOf(VBTypeMemberSymbol procedure)
    {
        if (Session.Symbols is not SessionSymbols symbols)
        {
            return NewActivation(procedure, version: 0);
        }

        var version = symbols.Version;
        if (!symbols.Activations.TryGetValue(procedure, out var kept) || kept.Version != version)
        {
            kept = NewActivation(procedure, version);
            symbols.Activations.AddOrUpdate(procedure, kept);
        }

        return kept with { };
    }

    private Activation NewActivation(VBTypeMemberSymbol procedure, int version) => new(
        new StaticSymbol(procedure.Name, procedure.Kind, procedure.ResolvedType),
        new SyntaxNodeId(procedure.Uri.AbsolutePath, []),
        DeclaringModuleDirectives(Session.Symbols, procedure),
        LanguageCore.Binding.FrameLayout.For(procedure),
        version);

    /// <summary>
    /// The <c>Option</c> directives of the module that declares <paramref name="declared"/>, a procedure or a variable of a module (MS-VBAL §5.2.1).
    /// </summary>
    /// <remarks>
    /// The module is found by its address, which the symbol is addressed under: a referenced project's module of a name the project also has is its own.
    /// A symbol of no module the session has takes the defaults.
    /// </remarks>
    /// <param name="symbols">The session's symbols.</param>
    /// <param name="declared">The procedure or the variable.</param>
    internal static ModuleDirectives DeclaringModuleDirectives(ISessionSymbols symbols, Symbol declared)
        => symbols.TryGetModule(SymbolUri.Module(SymbolUri.ProjectRootOf(declared.Uri), SymbolUri.ModuleNameOf(declared.Uri)), out var module)
            ? module.Directives
            : ModuleDirectives.None;

    /// <summary>
    /// The <c>Option</c> directives an activation of <paramref name="procedure"/> runs under (MS-VBAL §5.2.1): its frame's, which an activation compiled
    /// code holds without a frame reads here.
    /// </summary>
    /// <param name="procedure">The procedure.</param>
    internal ModuleDirectives DirectivesOf(VBTypeMemberSymbol procedure)
    {
        if (!_activations.TryGetValue(procedure, out var activation))
        {
            activation = _activations.GetOrAdd(procedure, ActivationOf);
        }

        return activation.Directives;
    }

    internal static bool IsByRef(ParameterKind kind) => kind is ParameterKind.ImplicitByRef or ParameterKind.ExplicitByRef;

    // the cell of a variable of the activation: the one in its slot, or the one its symbol resolves to.
    private static IBindingHandle? CellOf(CallStackFrame frame, Symbol variable, int slot)
        => frame.TryGetSlotCell(slot, out var cell) || frame.TryResolve(variable, out cell) ? cell : null;

    // a ByRef parameter whose argument is a variable is an alias of it (MS-VBAL §5.3.1.11); any other is a fresh local, given a copy of its argument.
    private static bool IsAliased(VBParameterSymbol parameter, IRuntimeValue argument)
        => IsByRef(parameter.ParameterKind) && argument is VBRuntimeReference or CellReference;

    /// <summary>
    /// The value an optional parameter that declares no default takes when the call supplies no argument for it.
    /// </summary>
    /// <remarks>
    /// A <c>Variant</c> one is Missing (<strong>MS-VBAL §6.1.2.7.1.6</strong>) - the value <c>IsMissing</c> is there to detect, which
    /// any other value would leave it unable to. Any other declared type cannot hold Missing, and takes its type's default. An array's is
    /// a new array with no elements, in a binding of its own like a variable's, because a call reads its arguments from their bindings.
    /// </remarks>
    internal static VBTypedValue OmittedArgumentValue(VBParameterSymbol parameter)
    {
        if (parameter.ResolvedType is VBVariantType)
        {
            return new VBVariantValue(VBMissingValue.Missing);
        }

        var omitted = parameter.ResolvedType.DefaultValue;
        return omitted is VBArrayValue ? omitted with { Handle = SymbolAddressTable.FreshBinding(omitted) } : omitted;
    }

    /// <summary>
    /// What an omitted argument gives <paramref name="parameter"/> in <paramref name="session"/>, as a call written in source gives it
    /// (<see cref="RuntimeExpressionEvaluator.OmittedArgument"/>): its declared default, whose reduction or coercion can raise an error, or
    /// <see cref="OmittedArgumentValue"/> when it declares none.
    /// </summary>
    /// <remarks>
    /// A call made by its member's name (<c>CallByName</c>) and a call of an object's default member are given no argument expression to bind, and ask here.
    /// A session whose calls this invoker does not run has no default to reduce: a declared default is then its type's default.
    /// </remarks>
    /// <param name="session">The session the call is made in.</param>
    /// <param name="parameter">The optional parameter the call gives no argument.</param>
    internal static RuntimeSemanticsEvaluationResult OmittedArgument(IRuntimeSession session, VBParameterSymbol parameter)
        => session.Callables is RuntimeCallableBindingFactory { Invoker: RuntimeProcedureInvoker invoker }
            ? invoker.Executor.Expressions.OmittedArgument(session, parameter)
            : RuntimeSemanticsEvaluationResult.Success(parameter.DefaultValue is null ? OmittedArgumentValue(parameter) : parameter.ResolvedType.DefaultValue);
}
