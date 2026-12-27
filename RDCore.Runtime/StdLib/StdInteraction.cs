using RDCore.External;
using RDCore.External.Interaction;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.Frames;
using RDCore.Runtime.LanguageCore.StdLib.Abstract;
using RDCore.Runtime.LanguageCore.Symbols;
using RDCore.Runtime.Semantics.Conversion;
using RDCore.Runtime.Semantics.SetCoercion;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Abstract.StdLib;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Semantics;
using System.Security;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.Runtime.LanguageCore.Static;

namespace RDCore.Runtime.StdLib;

/// <inheritdoc cref="IStdInteractionModule"/>
/// <remarks>
/// <para>
/// What this module reaches is the outside world's (<see cref="ExternalWorld"/>), and the host says what that is: the dialogs of <c>MsgBox</c> and <c>InputBox</c> are
/// the person running the program's to answer - Windows' own, the interactive shell's console, or nobody's - the desktop of <c>DoEvents</c>, <c>AppActivate</c>,
/// <c>SendKeys</c> and <c>Shell</c> is Windows' or nothing, the settings are the workspace's <c>appsettings.json</c>, or the registry when the workspace asks for it,
/// and the arguments of <see cref="Command"/> are none unless the host gives some. An analysis reaches none of it (<see cref="ExternalWorld.None"/>).
/// </para>
/// <para>
/// <see cref="MacScript"/> raises run-time error 5 (Invalid procedure call or argument) for every script, as MS-VBA does on Windows: RD-VBA has no AppleScript to run.
/// </para>
/// </remarks>
/// <param name="session">The session whose objects <see cref="CallByName"/> calls, and whose turn <see cref="DoEvents"/> gives up.</param>
/// <param name="outside">What the dialogs, the desktop and the settings are.</param>
/// <param name="cancellation">
/// Gives the run's cancellation as a dialog opens: one that is open when the run is stopped stops being waited for. It gives none once the program was
/// resumed from the stop, or is over (<see cref="ProcedureExecutor.CallCancellation"/>): a token that was cancelled would close every later dialog.
/// </param>
/// <param name="environment">The environment variables of <see cref="Environ"/>; the process's own unless said otherwise.</param>
public sealed class StdInteraction(
    IRuntimeSession session, ExternalWorld? outside = null, Func<CancellationToken>? cancellation = null, ProcessEnvironment? environment = null) : IStdInteractionModule
{
    private readonly ExternalWorld _outside = outside ?? ExternalWorld.None;
    private readonly ProcessEnvironment _environment = environment ?? ProcessEnvironment.Current;

    // what a late-bound read asks for: a method and a property to get at once.
    private const VBCallType LateRead = VBCallType.VBMethod | VBCallType.VBGet;

    // the error a member RD-VBA has no code for returns, rather than a plausible value it could not stand behind.
    private static VBRuntimeErrorInfo NotImplementedError(string member, string because)
        => VBRuntimeErrorInfo.For(VBRuntimeErrorId.ApplicationDefinedOrObjectDefinedError, default, $"'{member}' is not implemented: {because}.");

    private static RuntimeSemanticsEvaluationResult<TValue> Fail<TValue>(VBRuntimeErrorId error, string detail)
        where TValue : VBTypedValue
        => RuntimeSemanticsEvaluationResult<TValue>.Error(VBRuntimeErrorInfo.For(error, default, detail));

    private static RuntimeSemanticsEvaluationResult Fail(VBRuntimeErrorId error, string detail)
        => RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(error, default, detail));

    private static RuntimeSemanticsEvaluationResult<TValue> Succeed<TValue>(TValue value)
        where TValue : VBTypedValue
        => RuntimeSemanticsEvaluationResult<TValue>.Success(value);

    // a Sub yields no value, which the result has no way to say: Empty is what a call of one is the value of.
    private static RuntimeSemanticsEvaluationResult Done() => RuntimeSemanticsEvaluationResult.Success(VBEmptyValue.Empty);

    private static VBVariantValue InVariant(VBTypedValue value) => value as VBVariantValue ?? new VBVariantValue(value);

    private static VBVariantValue NullVariant => new(VBNullValue.Null);

    // what a Variant argument holds, however many Variants deep.
    private static VBTypedValue Unwrapped(VBTypedValue value)
    {
        while (value is VBVariantValue { TypedValue: var wrapped })
        {
            value = wrapped;
        }

        return value;
    }

    // the dispatcher passes null for an argument the caller left out, and the interpreter fills an omitted Optional Variant with Empty: both are omitted.
    private static bool IsOmitted(VBTypedValue? value) => value is null || Unwrapped(value) is VBEmptyValue or VBMissingValue;

    // an omitted Optional String is filled with the type's default, vbNullString, and is no different from one given as "".
    private static string? OptionalText(VBStringValue? value) => value is { Value.Length: > 0 } given ? given.Value : null;

    private static RuntimeSemanticsEvaluationResult<VBTypedValue> Convert(VBTypedValue value, Func<VBTypedValue, ValueConversionResult> conversion, string destination)
    {
        var source = Unwrapped(value);
        var converted = conversion(source);
        return converted.IsSuccess
            ? RuntimeSemanticsEvaluationResult<VBTypedValue>.Success(converted.Value!)
            : Fail<VBTypedValue>(converted.Error ?? VBRuntimeErrorId.TypeMismatch, $"A value of type {source.TypeInfo.Name} cannot be converted to {destination}.");
    }

    // a String is written in the regional settings of the session's environment, as Let-coercion writes it.
    private RuntimeSemanticsEvaluationResult<VBTypedValue> ToText(VBTypedValue value) => Convert(value, source => ValueConversions.ToText(source, session.Environment.Culture, session.Environment.Regional), "String");

    private RuntimeSemanticsEvaluationResult<VBTypedValue> ToLong(VBTypedValue value)
        => Convert(value, source => ValueConversions.ToNumeric(source, VBLongType.TypeInfo, session.Environment.Regional), "Long");

    private RuntimeSemanticsEvaluationResult<VBTypedValue> ToBoolean(VBTypedValue value)
        => Convert(value, source => ValueConversions.ToBoolean(source, session.Environment.Regional), "Boolean");

    private static bool IsTrue(VBTypedValue boolean) => boolean is VBBooleanValue { Value.StoredValue: not 0 };

    #region pure functions

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBVariantValue> IIf(VBVariantValue expression, VBVariantValue truePart, VBVariantValue falsePart)
    {
        // an object is its simple data value (MS-VBAL §5.5.1.2.13): vb6.exe takes IIf(o, "t", "f") of a default 42 as True.
        var read = ObjectDefaultMember.ValueOf(session, expression);
        if (!read.IsSuccess)
        {
            return RuntimeSemanticsEvaluationResult<VBVariantValue>.Error(read.ErrorInfo!);
        }

        // Null is not True: the condition of an If statement that is Null takes its Else, and so does this.
        if (Unwrapped(read.Result!) is VBNullValue)
        {
            return Succeed(falsePart);
        }

        var condition = ToBoolean(read.Result!);
        return condition.IsSuccess
            ? Succeed(IsTrue(condition.Result!) ? truePart : falsePart)
            : RuntimeSemanticsEvaluationResult<VBVariantValue>.Error(condition.ErrorInfo!);
    }

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBVariantValue> Choose(VBSingleValue index, params VBVariantValue[] choice)
    {
        // "rounded to the nearest whole number": the way a Single is Let-coerced to a Long, banker's rounding and all.
        var position = ToLong(index);
        if (!position.IsSuccess)
        {
            // an index too large for a Long is out of the bounds of any list of choices there can be.
            return position.ErrorInfo!.ErrorId == (int)VBRuntimeErrorId.Overflow
                ? Succeed(NullVariant)
                : RuntimeSemanticsEvaluationResult<VBVariantValue>.Error(position.ErrorInfo!);
        }

        var ordinal = ((VBLongValue)position.Result!).Value;

        // an array a variable holds is the variable's: what is returned is a copy.
        return Succeed(ordinal >= 1 && ordinal <= choice.Length ? (VBVariantValue)DataValues.Copy(choice[ordinal - 1]) : NullVariant);
    }

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBVariantValue> Switch(params VBVariantValue[] varExpr)
    {
        if (varExpr.Length % 2 != 0)
        {
            return Fail<VBVariantValue>(VBRuntimeErrorId.InvalidProcedureCallOrArgument,
                $"Switch was given {varExpr.Length} arguments: each expression is followed by the value it selects.");
        }

        for (var pair = 0; pair < varExpr.Length; pair += 2)
        {
            if (Unwrapped(varExpr[pair]) is VBNullValue)
            {
                continue;
            }

            var condition = ToBoolean(varExpr[pair]);
            if (!condition.IsSuccess)
            {
                return RuntimeSemanticsEvaluationResult<VBVariantValue>.Error(condition.ErrorInfo!);
            }

            if (IsTrue(condition.Result!))
            {
                // a copy, as Choose returns.
                return Succeed((VBVariantValue)DataValues.Copy(varExpr[pair + 1]));
            }
        }

        return Succeed(NullVariant);
    }

    #endregion

    #region CallByName

    /// <inheritdoc/>
    /// <remarks>
    /// The member is looked up by name on the default interface of the object's class - late-bound, as <c>IDispatch</c> would look it up - whether the class is the
    /// workspace's or a library's, and invoked the way a call written in source invokes it. <see cref="VBCallType.VBMethod"/> finds a <c>Sub</c> or a
    /// <c>Function</c> (on a library's class, failing those, a <c>Property Get</c>); <see cref="VBCallType.VBGet"/> a <c>Property Get</c> or a public variable;
    /// <see cref="VBCallType.VBLet"/> and <see cref="VBCallType.VBSet"/> a <c>Property Let</c> and a <c>Property Set</c>, the value assigned being the last argument.
    /// On a class that is not a library's, <see cref="VBCallType.VBMethod"/> combined with <see cref="VBCallType.VBGet"/> finds whichever of those the object has,
    /// and a <see cref="VBCallType.VBLet"/> of a property that has a <c>Property Get</c> and no <c>Property Let</c> runs the Get, and assigns the default member
    /// of the object it returns. On such a class, an accessor that is <c>Private</c>, or <c>Friend</c> in another project, is found too where the
    /// calling code sees a <c>Public</c> accessor of the property (RD-VBAL §5.3.1.1).
    /// <para>
    /// A variable given to a <c>ByRef</c> parameter of a member of the workspace's classes is passed by reference, as MS-VBA passes it: the member writes it. A
    /// <c>Variant</c> parameter is given a variable of any type, which keeps its type; a variable of another type than a typed parameter's is a type mismatch.
    /// Any other argument, a value, is passed by value, Let-coerced to the type of its parameter; the member of a late-bound object, or of an object a server
    /// holds, is given every argument as written, a variable by reference, and a failure the server reports keeps its number only. An omitted
    /// <c>Optional</c> parameter, one skipped before another argument included, is given what a call written in source gives it: its declared default, or
    /// Missing for a <c>Variant</c> that declares none. <see cref="VBCallType.VBLet"/> and <see cref="VBCallType.VBSet"/> of a public variable assign it, as
    /// an assignment written in source does.
    /// </para>
    /// <para>
    /// A parameter of a class or <c>Object</c>, and a <see cref="VBCallType.VBSet"/> of a public variable of one, takes an object of that class,
    /// <c>Nothing</c>, and the literal <c>Empty</c> as <c>Nothing</c>. Anything else is a type mismatch, <c>Null</c> and a variable that holds <c>Empty</c>
    /// included. So is the literal <c>Empty</c> given to a member of a library's class.
    /// </para>
    /// </remarks>
    public RuntimeSemanticsEvaluationResult<VBVariantValue> CallByName(VBObjectValue objectValue, VBStringValue procName, VBCallType callType, params VBVariantValue[] args)
        => CallNamed(objectValue, procName, callType, args, defaultMembersFollowed: 0);

    // defaultMembersFollowed counts the objects a Let through a Property Get has gone on to (LetThroughGet).
    private RuntimeSemanticsEvaluationResult<VBVariantValue> CallNamed(
        VBObjectValue objectValue, VBStringValue procName, VBCallType callType, VBVariantValue[] args, int defaultMembersFollowed)
    {
        // MS-VBA: Nothing is an invalid argument (5), where a call written in source on Nothing is 91 (observed in Excel).
        if (objectValue.IsNothing())
        {
            return Fail<VBVariantValue>(VBRuntimeErrorId.InvalidProcedureCallOrArgument, $"CallByName(Nothing, \"{procName.Value}\"): there is no object to call.");
        }

        if (!session.Symbols.TryGetInstance(objectValue.Value, out var instance) || session.Callables is not { } callables)
        {
            return Fail<VBVariantValue>(VBRuntimeErrorId.ObjectDoesntSupportThisPropertyOrMethod, $"The object has no member '{procName.Value}' to call by name.");
        }

        // a late-bound object, and one a server holds whatever its class declares, is called by the name, as the call type says: its arguments are the member's
        // ParamArray, and an assignment's value is the last. The server decides what it takes (MS-VBA, observed in Excel): its parameters' classes are not asked.
        if (Execution.External.Automation.LateBinding.IsLateBound(instance.ClassModule)
            || Execution.External.Automation.LateBinding.IsHeldByAServer(session, instance.ClassModule, objectValue.Value))
        {
            var assigns = callType is VBCallType.VBLet or VBCallType.VBSet;
            if (assigns && args.Length == 0)
            {
                return Fail<VBVariantValue>(VBRuntimeErrorId.ArgumentNotOptional, $"'{procName.Value}' was not given the value it is assigned.");
            }

            var lateBound = Execution.External.Automation.LateBinding.MemberOf(instance.ClassModule, procName.Value ?? string.Empty, callType switch
            {
                VBCallType.VBLet => RDCore.External.Automation.AutomationInvocation.Let,
                VBCallType.VBSet => RDCore.External.Automation.AutomationInvocation.Set,
                _ => RDCore.External.Automation.AutomationInvocation.Get,
            });

            var indexes = ParamArrayOf(assigns ? args.AsSpan(..^1) : args);
            IRuntimeValue[] lateArguments = assigns ? [indexes, args[^1].RuntimeValue] : [indexes];
            var answered = callables.ForMember(lateBound, objectValue.RuntimeValue).Call(session.Symbols.Resolver, lateArguments);
            return answered.IsSuccess
                ? Succeed(answered.Result is null or VBVoidValue ? new VBVariantValue(VBEmptyValue.Empty) : InVariant(answered.Result))
                : CallFailed(answered, keepsOnlyTheNumber: true);
        }

        // MS-VBAL §5.3.1.1: the members the calling code sees: a Friend one from the class's own project only.
        var caller = session.CallStack.Current is CallStackFrame { Procedure: { } procedure }
            ? ProjectVisibility.ProjectOf(session.Symbols, procedure.Uri)
            : null;
        IReadOnlyList<VBTypeMemberSymbol> candidates = ProjectVisibility.MembersSeenFrom(instance.ClassModule.DefaultInterfaceMembers, instance.ClassModule, caller)
            .Where(member => string.Equals(member.Name, procName.Value, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        // MS-VBA tells what kind of member a name lacks (450, or a Let through its Get). A library's class keeps its own answers.
        var tellsTheKind = !SymbolProperties.IsOfALibraryProject(instance.ClassModule);

        if ((callType is VBCallType.VBGet || tellsTheKind && callType is LateRead)
            && candidates.FirstOrDefault(member => member.Kind is SymbolKindExt.Field or SymbolKindExt.Variable) is { } field)
        {
            return args.Length == 0
                ? Succeed(InVariant(field.ResolvedType.CreateValue(instance.GetValue(field).ForReading())))
                : Fail<VBVariantValue>(VBRuntimeErrorId.WrongNumberOfArgumentsOrInvalidPropertyAssignment, $"'{field.Name}' is a variable, and takes no arguments.");
        }

        if (callType is VBCallType.VBLet or VBCallType.VBSet
            && candidates.FirstOrDefault(member => member.Kind is SymbolKindExt.Field or SymbolKindExt.Variable) is { } assigned)
        {
            return AssignVariable(objectValue, instance, assigned, callType is VBCallType.VBSet, args, caller);
        }

        var target = MemberOf(candidates, callType, tellsTheKind);
        if (target is null)
        {
            // an accessor the code does not see runs, as a late-bound access runs it, where it sees a Public one of the property.
            candidates = ProjectVisibility.MembersReachedLate(instance.ClassModule, procName.Value, caller);
            target = MemberOf(candidates, callType, tellsTheKind);
        }

        if (target is null)
        {
            if (tellsTheKind && callType is VBCallType.VBLet && PropertyBinding.Bind(candidates, PropertyUse.LetTarget) is VBPropertyGetMemberSymbol get)
            {
                return LetThroughGet(objectValue, procName, get, args, defaultMembersFollowed);
            }

            // a property without the accessor asked for, or a Sub or a Function asked for as a property, is 450, whatever the value (observed in Excel). A call
            // type that names no one kind, and a name with no such member, are 438. A library's class says 450 of the other assignment's accessor and of a method.
            var calledTheWrongWay = tellsTheKind
                ? callType is VBCallType.VBMethod or VBCallType.VBGet or VBCallType.VBLet or VBCallType.VBSet or LateRead
                    && candidates.Any(member => ProjectVisibility.IsAccessor(member) || callType is not VBCallType.VBMethod && IsMethod(member))
                : callType is VBCallType.VBLet or VBCallType.VBSet
                    && PropertyBinding.HasOnlyTheOtherAccessor(candidates, callType is VBCallType.VBSet ? PropertyUse.SetTarget : PropertyUse.LetTarget)
                    || callType is not VBCallType.VBMethod && candidates.Any(IsMethod);

            return calledTheWrongWay
                ? Fail<VBVariantValue>(VBRuntimeErrorId.WrongNumberOfArgumentsOrInvalidPropertyAssignment,
                    $"'{procName.Value}' cannot be called as {callType}.")
                : Fail<VBVariantValue>(VBRuntimeErrorId.ObjectDoesntSupportThisPropertyOrMethod,
                    $"The object has no member '{procName.Value}' that can be called as {callType}.");
        }

        return CallMember(callables, objectValue, target, callType, args);
    }

    // the member called on the object with the arguments, each converted to the type of its parameter.
    private RuntimeSemanticsEvaluationResult<VBVariantValue> CallMember(
        ICallableBindingFactory callables, VBObjectValue objectValue, VBTypeMemberSymbol target, VBCallType callType, VBVariantValue[] args)
    {
        var parameters = MemberParameters.WithoutMe(MemberParameters.Of(target)).ToArray();

        // VbLet and VbSet assign the last argument, which is the property's last parameter - its value - whatever index parameters come before it, Optional ones
        // included: CallByName(c, "List", VbLet, v) is c.List = v, of Microsoft Forms' List(Optional pvargIndex, Optional pvargColumn).
        var assignsValue = callType is VBCallType.VBLet or VBCallType.VBSet && parameters.Length > 0;
        if (assignsValue && args.Length == 0)
        {
            // MS-VBA, observed in Excel, for a Property Let and a Property Set.
            return Fail<VBVariantValue>(VBRuntimeErrorId.ObjectDoesntSupportNamedArguments, $"'{target.Name}' was not given the value it is assigned.");
        }

        // MS-VBAL §5.3.1.11: a ParamArray, the last parameter, collects the arguments from its position on, none included.
        var given = assignsValue ? args.Length - 1 : args.Length;
        var indexParameters = assignsValue ? parameters.Length - 1 : parameters.Length;
        if (given > indexParameters && parameters.LastOrDefault() is not ParamArrayParameterSymbol)
        {
            return Fail<VBVariantValue>(VBRuntimeErrorId.WrongNumberOfArgumentsOrInvalidPropertyAssignment,
                $"'{target.Name}' takes {parameters.Length} argument(s), and was given {args.Length}.");
        }

        var bound = new IRuntimeValue[parameters.Length];
        List<(IBindingHandle Variable, int Length, TextCell Text)>? fixedStrings = null;
        for (var index = 0; index < parameters.Length; index++)
        {
            var parameter = parameters[index];
            var isValue = assignsValue && index == parameters.Length - 1;
            var argument = isValue ? args.Length - 1 : index;
            if (parameter is ParamArrayParameterSymbol)
            {
                bound[index] = ParamArrayOf(args.AsSpan(Math.Min(index, given), Math.Max(0, given - index)));
                continue;
            }

            if (!isValue && (index >= given || parameter.IsOptional && IsSkipped(args[index])))
            {
                if (!parameter.IsOptional)
                {
                    return Fail<VBVariantValue>(VBRuntimeErrorId.ArgumentNotOptional, $"'{target.Name}' was not given its argument '{parameter.Name}'.");
                }

                // what a call written in source gives an omitted parameter: its declared default, whose error is the call's, or Missing for a Variant that
                // declares none (MS-VBAL §5.3.1.11; MS-VBA, observed in Excel).
                var omitted = RuntimeProcedureInvoker.OmittedArgument(session, parameter);
                if (!omitted.IsSuccess)
                {
                    return CallFailed(omitted);
                }

                bound[index] = omitted.Result!.RuntimeValue;
                continue;
            }

            // MS-VBA gives the member a variable passed to a ByRef parameter by reference, as IDispatch is given a VT_BYREF argument: the member writes the
            // caller's variable, or the element of its array (observed in Excel). A Variant parameter is given a variable of
            // any type, which keeps its type (a Long incremented is a Long); a variable of another type than the parameter's, a Variant among them, is a type
            // mismatch, and the member is not called. An array is given to an array parameter whatever its bounds are.
            if (!isValue && RuntimeProcedureInvoker.IsByRef(parameter.ParameterKind) && args[argument].Handle is VariantReferenceBindingHandle variable)
            {
                if (variable.DeclaredType.Equals(parameter.ResolvedType)
                    || variable.DeclaredType is VBArrayType && parameter.ResolvedType is VBArrayType
                        && Semantics.RuntimeExpressionEvaluator.IsOfDeclaredType(parameter, variable.DeclaredType))
                {
                    bound[index] = new CellReference(variable.Variable);
                    continue;
                }

                if (parameter.ResolvedType is VBVariantType)
                {
                    bound[index] = new CellReference(variable.Variable, variable.DeclaredType);
                    continue;
                }

                // a fixed-length String is given as a String of its own, which the variable is let to when the call returned (FixedStringArgument).
                if (variable.DeclaredType is VBFixedStringType { Length: var length } && parameter.ResolvedType is VBStringType)
                {
                    var text = new TextCell(variable.Variable.Value);
                    bound[index] = new CellReference(text);
                    (fixedStrings ??= []).Add((variable.Variable, length, text));
                    continue;
                }

                // an object variable of another declared type is passed by value, when the object it holds is one the parameter takes (Coerce).
                if (variable.DeclaredType is VBVariantType || !(IsOfObjects(variable.DeclaredType) || IsOfObjects(parameter.ResolvedType)))
                {
                    return Fail<VBVariantValue>(VBRuntimeErrorId.TypeMismatch,
                        $"'{target.Name}' takes '{parameter.Name}' by reference as {parameter.ResolvedType.Name}, and was given a {variable.DeclaredType.Name}.");
                }
            }

            var coerced = Coerce(args[argument], parameter.ResolvedType, target);
            if (!coerced.IsSuccess)
            {
                return RuntimeSemanticsEvaluationResult<VBVariantValue>.Error(coerced.ErrorInfo!);
            }

            bound[index] = coerced.Result!.RuntimeValue;
        }

        var binding = callables.ForMember(target, objectValue.RuntimeValue);
        var called = binding is ExternalBindingHandle ? CallOutside(binding, bound, parameters) : binding.Call(session.Symbols.Resolver, bound);
        if (!called.IsSuccess)
        {
            return CallFailed(called);
        }

        foreach (var (variable, length, text) in fixedStrings ?? [])
        {
            FixedStringArgument.WriteTo(session.Symbols.Resolver, variable, length, text.Value);
        }

        return Succeed(called.Result is null or VBVoidValue ? new VBVariantValue(VBEmptyValue.Empty) : InVariant(called.Result));
    }

    // a member no procedure of the workspace is: what runs it reads a variable at its address, as the call written in source gives it, and knows no cell. A
    // variable that has no address is given one for as long as the call runs, and one that has an address keeps it.
    private RuntimeSemanticsEvaluationResult CallOutside(ICallableBinding binding, IRuntimeValue[] bound, VBParameterSymbol[] parameters)
    {
        var lent = new List<MemoryAddress>();
        try
        {
            for (var index = 0; index < bound.Length; index++)
            {
                if (bound[index] is not CellReference { Cell: var cell } given)
                {
                    continue;
                }

                var declared = given.ReferencedType ?? parameters[index].ResolvedType;
                if (cell is not IAddressedCell { Address: { } address })
                {
                    if (!session.Storage.TryAllocate(declared.DefaultValue.Size, cell, out address))
                    {
                        return Fail<VBVariantValue>(VBRuntimeErrorId.OutOfMemory, $"There is no memory left to pass '{parameters[index].Name}' by reference.");
                    }

                    lent.Add(address);
                }

                bound[index] = new VBRuntimeReference(address, declared);
            }

            return binding.Call(session.Symbols.Resolver, bound);
        }
        finally
        {
            foreach (var address in lent)
            {
                session.Storage.TryDeallocate(address);
            }
        }
    }

    // what the call CallByName made raised, or the internal error of a call that has no answer: an End or a Stop in the member called, which the session
    // says (ISessionHalt), or a fault of the platform's, which CallByName passes on as it is.
    // An error an object's server raised for itself, reached by name, keeps its number and no more: not its text, nor the source it named (MS-VBA, observed in
    // Excel: ADODB's 3420 is "Application-defined or object-defined error" from the project, where the same call written in source has the library's own).
    private static RuntimeSemanticsEvaluationResult<VBVariantValue> CallFailed(RuntimeSemanticsEvaluationResult call, bool keepsOnlyTheNumber = false)
        => call.ErrorInfo is { } error
            ? RuntimeSemanticsEvaluationResult<VBVariantValue>.Error(keepsOnlyTheNumber ? Execution.External.Automation.AutomationErrors.NumberOnly(error) : error)
            : RuntimeSemanticsEvaluationResult<VBVariantValue>.InternalError();

    // VbLet of a property with a Property Get and no Property Let: the Get is given the arguments before the value, and the value goes to the default member of
    // the object it returns. A result that isn't an object is 451 (ObjectDefaultMember.LetErrorThrough), and Nothing, or an object with no default member, 438,
    // for which the Get runs a second time. Too few arguments are 450, and no value is 446 (all observed in Excel). Arguments given to a Get that takes none go
    // to the default member of the object it returns (MS-VBAL §5.6.13).
    private RuntimeSemanticsEvaluationResult<VBVariantValue> LetThroughGet(
        VBObjectValue owner, VBStringValue procName, VBPropertyGetMemberSymbol get, VBVariantValue[] args, int defaultMembersFollowed)
    {
        if (args.Length == 0)
        {
            return Fail<VBVariantValue>(VBRuntimeErrorId.ObjectDoesntSupportNamedArguments, $"'{get.Name}' was not given the value it is assigned.");
        }

        var parameters = MemberParameters.WithoutMe(MemberParameters.Of(get));
        if (args.Length - 1 < parameters.Count(parameter => !parameter.IsOptional && parameter is not ParamArrayParameterSymbol))
        {
            return Fail<VBVariantValue>(VBRuntimeErrorId.WrongNumberOfArgumentsOrInvalidPropertyAssignment,
                $"'{get.Name}' was not given all its arguments before the value it is assigned.");
        }

        if (!ObjectDefaultMember.RunsBeforeALet(get, args.Length - 1))
        {
            return Fail<VBVariantValue>(VBRuntimeErrorId.PropertyLetNotDefinedPropertyGetDidNotReturnObject,
                $"'{get.Name}' does not take {args.Length - 1} argument(s) before the value it is assigned.");
        }

        var (given, assigned) = parameters.IsEmpty ? (Array.Empty<VBVariantValue>(), args) : (args[..^1], args[^1..]);
        var read = CallNamed(owner, procName, VBCallType.VBGet, given, defaultMembersFollowed);
        if (!read.IsSuccess)
        {
            return read;
        }

        var refused = ObjectDefaultMember.LetErrorThrough(read.Result!);
        if (refused is VBRuntimeErrorId.PropertyLetNotDefinedPropertyGetDidNotReturnObject || Unwrapped(read.Result!) is not VBObjectValue returned)
        {
            return Fail<VBVariantValue>(VBRuntimeErrorId.PropertyLetNotDefinedPropertyGetDidNotReturnObject, $"'{get.Name}' returned no object to assign.");
        }

        if (refused is not null || DefaultMemberAssigned(returned, assigned.Length - 1) is not { } defaultMember)
        {
            var again = CallNamed(owner, procName, VBCallType.VBGet, given, defaultMembersFollowed);
            return again.IsSuccess
                ? Fail<VBVariantValue>(VBRuntimeErrorId.ObjectDoesntSupportThisPropertyOrMethod, $"What '{get.Name}' returned has no default member to assign.")
                : again;
        }

        // a default Property Get that returns its own object would be followed for ever.
        return defaultMembersFollowed == ObjectDefaultMember.DeepestDefaultMember
            ? Fail<VBVariantValue>(VBRuntimeErrorId.OutOfStackSpace,
                $"The default member of what '{get.Name}' returned leads on to another object without end.")
            : CallNamed(returned, new VBStringValue(defaultMember.Name), VBCallType.VBLet, assigned, defaultMembersFollowed + 1);
    }

    // the default member that a Let giving that many arguments before the value assigns: given none, it is one that can be called with none, or a property
    // that is only assigned.
    private VBTypeMemberSymbol? DefaultMemberAssigned(VBObjectValue returned, int arguments)
        => !session.Symbols.TryGetInstance(returned.Value, out var instance) ? null
            : arguments > 0 ? ObjectDefaultMember.Of(instance.ClassModule, RDCore.External.Automation.AutomationInvocation.Let)
            : ObjectDefaultMember.TryFind(instance.ClassModule, out var member) ? member
            : ObjectDefaultMember.Of(instance.ClassModule, RDCore.External.Automation.AutomationInvocation.Get) is null
                ? ObjectDefaultMember.Of(instance.ClassModule, RDCore.External.Automation.AutomationInvocation.Let)
            : null;

    // VbLet and VbSet of a public variable of the object assign it, as `obj.Name = value` and `Set obj.Name = value` do: the value is the one argument (MS-VBA,
    // observed in Excel). None is error 446 and more than one 451, as MS-VBA has it; a Let of an object
    // is a Let of its default member's value; a Let into a variable of an object assigns the object's default member, of which Nothing has none (91), and some
    // values are errors where that object can take none (ObjectDefaultMember.LetRefusal); a Set
    // into a variable that holds no object is 451, and of what is no object, or an object of another class, 13.
    private RuntimeSemanticsEvaluationResult<VBVariantValue> AssignVariable(
        VBObjectValue owner, IObjectInstance instance, VBTypeMemberSymbol variable, bool isSet, VBVariantValue[] args, Uri? caller)
    {
        if (args.Length == 0)
        {
            return Fail<VBVariantValue>(VBRuntimeErrorId.ObjectDoesntSupportNamedArguments, $"'{variable.Name}' was not given the value it is assigned.");
        }

        if (args.Length > 1)
        {
            return Fail<VBVariantValue>(VBRuntimeErrorId.PropertyLetNotDefinedPropertyGetDidNotReturnObject, $"'{variable.Name}' is a variable, and takes no arguments.");
        }

        var declared = variable.ResolvedType;
        var holdsAnObject = declared is VBObjectType or VBClassType;
        var handle = instance.GetValue(variable);
        var value = Unwrapped(args[0]);
        VBTypedValue stored;
        if (isSet)
        {
            if (!holdsAnObject && declared is not VBVariantType)
            {
                return Fail<VBVariantValue>(VBRuntimeErrorId.PropertyLetNotDefinedPropertyGetDidNotReturnObject, $"'{variable.Name}' is a {declared.Name}, which holds no object to Set.");
            }

            if (ObjectOf(args[0], declared, variable) is not { } assignedObject)
            {
                return Fail<VBVariantValue>(VBRuntimeErrorId.TypeMismatch, $"'{variable.Name}' is a {declared.Name}, and what is Set into it is no object of it.");
            }

            stored = declared is VBVariantType ? new VBVariantValue(assignedObject) : assignedObject;
        }
        else if (holdsAnObject)
        {
            // a Let into a variable of an object is a Let of the object's default member.
            var held = declared.CreateValue(handle.ForReading()) as VBObjectValue;
            if (held is null || held.IsNothing())
            {
                return Fail<VBVariantValue>(VBRuntimeErrorId.ObjectVariableOrWithBlockVariableNotSet, $"'{variable.Name}' holds Nothing, which has no default member to assign.");
            }

            if (ObjectDefaultMember.LetRefusal(session, held, declared, value, caller) is { } refusal)
            {
                return Fail<VBVariantValue>(refusal, $"The object '{variable.Name}' holds cannot be assigned this value through its default member.");
            }

            // an object held as an interface class is assigned through that class's default member (MS-VBAL §5.3.1.9; MS-VBA, observed in Excel).
            if (session.Symbols.TryGetInstance(held.Value, out var heldInstance) && session.Callables is { } callables
                && ObjectDefaultMember.LetOfTheInterface(heldInstance.ClassModule, declared) is { } interfaceLet)
            {
                return CallMember(callables, held, interfaceLet.Implementation, VBCallType.VBLet, args);
            }

            return DefaultMemberAssigned(held, 0) is { } defaultMember
                ? CallByName(held, new VBStringValue(defaultMember.Name), VBCallType.VBLet, args)
                : Fail<VBVariantValue>(VBRuntimeErrorId.ObjectDoesntSupportThisPropertyOrMethod, $"The object '{variable.Name}' holds has no default member to assign.");
        }
        else
        {
            // a Let of an object is a Let of its default member's value, into a Variant too.
            var assigned = args[0];
            if (value is VBObjectValue)
            {
                var read = ObjectDefaultMember.ValueOf(session, value);
                if (!read.IsSuccess)
                {
                    return RuntimeSemanticsEvaluationResult<VBVariantValue>.Error(read.ErrorInfo!);
                }

                assigned = InVariant(read.Result!);
            }

            var coerced = Coerce(assigned, declared, variable);
            if (!coerced.IsSuccess)
            {
                return RuntimeSemanticsEvaluationResult<VBVariantValue>.Error(coerced.ErrorInfo!);
            }

            stored = coerced.Result!;
        }

        var withEvents = variable.GetProperty(SymbolProperties.WithEvents);
        var previous = holdsAnObject && declared.CreateValue(handle.ForReading()) is VBObjectValue before ? new VBObjectValue(before.Value) : null;
        if (withEvents)
        {
            EventAttachments.Detach(session, owner.Value, variable, previous);
        }

        var heldBefore = ObjectReferences.HeldIn(session, handle);
        handle.Store(session.Symbols.Resolver, SymbolAddressTable.BoxedValue(stored), !stored.IsIndeterminate);
        ObjectReferences.Rebind(session, handle, heldBefore);
        if (withEvents)
        {
            EventAttachments.Attach(session, owner.Value, variable, stored as VBObjectValue);
        }

        return Succeed(new VBVariantValue(VBEmptyValue.Empty));
    }

    private static VBTypeMemberSymbol? MemberOf(IReadOnlyList<VBTypeMemberSymbol> candidates, VBCallType callType, bool tellsTheKind)
    {
        return callType switch
        {
            // a property isn't a method to call, one with a Property Get included: VbMethod of it is 450 (observed in Excel).
            VBCallType.VBMethod when tellsTheKind => candidates.FirstOrDefault(IsMethod),
            VBCallType.VBMethod => candidates.FirstOrDefault(IsMethod) ?? PropertyBinding.Bind(candidates, PropertyUse.Read) as VBPropertyGetMemberSymbol,
            LateRead when tellsTheKind => PropertyBinding.Invoked(candidates),
            // a Function is no property to get: VbGet of one is 450, as MS-VBA has it (observed in Excel).
            VBCallType.VBGet => PropertyBinding.Bind(candidates, PropertyUse.Read) as VBPropertyGetMemberSymbol,
            VBCallType.VBLet => PropertyBinding.Bind(candidates, PropertyUse.LetTarget) as VBPropertyLetMemberSymbol,
            VBCallType.VBSet => PropertyBinding.Bind(candidates, PropertyUse.SetTarget) as VBPropertySetMemberSymbol,
            _ => null,
        };
    }

    private static bool IsOfObjects(VBType type) => type is VBObjectType or VBClassType;

    private static bool IsMethod(VBTypeMemberSymbol member) => member is VBFunctionMemberSymbol or VBProcedureMemberSymbol
        && member is not (VBPropertyGetMemberSymbol or VBPropertyLetMemberSymbol or VBPropertySetMemberSymbol);

    // the elements of a ParamArray, as many as the values collected into it: each a Variant of its own.
    private static VBRuntimeValue<VBRuntimeArrayValue> ParamArrayOf(ReadOnlySpan<VBVariantValue> values)
    {
        var collected = new VBResizableArrayValue([(0, values.Length - 1)], VBVariantType.TypeInfo);
        for (var index = 0; index < values.Length; index++)
        {
            // an argument that is a variable is the variable (MS-VBAL §5.3.1.5), as the elements of a param array written in source are: what the member writes
            // into it is the variable's, as MS-VBA gives IDispatch a VT_BYREF argument.
            collected.TrySetElement(values[index].Handle as VariantReferenceBindingHandle ?? (IBindingHandle)BindingKnowledge.NewCell(values[index]), index);
        }

        return new VBRuntimeValue<VBRuntimeArrayValue>(new VBRuntimeArrayValue(collected));
    }

    // an argument the call leaves out before another one (CallByName(o, "M", VbMethod, , 4)), which is given as Missing.
    private static bool IsSkipped(VBVariantValue argument) => argument.Handle is not VariantReferenceBindingHandle && Unwrapped(argument) is VBMissingValue;

    // the object an argument gives a parameter of a member, or a public variable: an object of its class, Nothing, and Nothing too for an Empty no variable
    // holds, unless the member is of a library's class (MS-VBA, observed in Excel). Null for anything else, which is a type mismatch.
    private VBObjectValue? ObjectOf(VBVariantValue argument, VBType declared, VBTypeMemberSymbol called) => Unwrapped(argument) switch
    {
        VBObjectValue given when SetCoercionRuntimeSemantics.IsObjectOf(session, given.Value, declared) => given,
        VBEmptyValue when IsOfObjects(declared) && argument.Handle is not VariantReferenceBindingHandle
            && !RuntimeCallableBindingFactory.IsLibraryMember(called) => VBObjectValue.Nothing,
        _ => null,
    };

    // what the argument of a call written in source is Let-coerced to, from the value alone: a Variant takes it as it is, an object parameter the object
    // as the reference it is, and a parameter of any other type the object's simple data value (MS-VBAL §5.5.1.2.13).
    private RuntimeSemanticsEvaluationResult<VBTypedValue> Coerce(VBVariantValue argument, VBType declared, VBTypeMemberSymbol called)
    {
        var value = Unwrapped(argument);
        if (declared is VBVariantType)
        {
            // a variable given by value is a copy of what it holds.
            return RuntimeSemanticsEvaluationResult<VBTypedValue>.Success(
                argument.Handle is VariantReferenceBindingHandle ? DataValues.Copy(argument) : argument);
        }

        if (IsOfObjects(declared))
        {
            return ObjectOf(argument, declared, called) is { } given
                ? RuntimeSemanticsEvaluationResult<VBTypedValue>.Success(given)
                : Fail<VBTypedValue>(VBRuntimeErrorId.TypeMismatch, $"What a parameter declared {declared.Name} is given is no object of it.");
        }

        if (value is VBObjectValue)
        {
            var read = ObjectDefaultMember.ValueOf(session, value);
            if (!read.IsSuccess)
            {
                return RuntimeSemanticsEvaluationResult<VBTypedValue>.Error(read.ErrorInfo!);
            }

            value = read.Result!;
        }

        Func<VBTypedValue, ValueConversionResult>? conversion = declared switch
        {
            VBNumericType numeric => source => ValueConversions.ToNumeric(source, numeric, session.Environment.Regional),
            VBStringType => source => ValueConversions.ToText(source, session.Environment.Culture, session.Environment.Regional),
            VBBooleanType => source => ValueConversions.ToBoolean(source, session.Environment.Regional),
            VBDateType => source => ValueConversions.ToDate(source, session.Environment.Regional),
            _ => null,
        };

        return conversion is null ? RuntimeSemanticsEvaluationResult<VBTypedValue>.Success(value) : Convert(value, conversion, declared.Name);
    }

    #endregion

    #region dialogs

    // the help file a dialog names, a relative one taken from the current directory (CurDir) as the program's file statements take it: what opens it can run
    // in another directory. A name with no current directory to take it from, or none a path can be made of, stays as it was given.
    private string? HelpFileOf(RuntimeSemanticsEvaluationResult<VBTypedValue>? file)
    {
        if (file?.Result?.ToString() is not { Length: > 0 } name || Path.IsPathFullyQualified(name)
            || session.Files.TryGetCurrentDirectory(null, out var current) is not null)
        {
            return file?.Result?.ToString();
        }

        try
        {
            return Path.GetFullPath(name, current);
        }
        catch (ArgumentException)
        {
            return name;
        }
    }

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBLongValue> MsgBox(
        VBVariantValue prompt, VBMsgBoxStyle buttons = VBMsgBoxStyle.VBDefaultButton1, VBVariantValue? title = default,
        VBVariantValue? helpFile = default, VBVariantValue? context = default)
    {
        var text = ToText(prompt);
        if (!text.IsSuccess)
        {
            return RuntimeSemanticsEvaluationResult<VBLongValue>.Error(text.ErrorInfo!);
        }

        var caption = TitleOf(title);
        if (!caption.IsSuccess)
        {
            return RuntimeSemanticsEvaluationResult<VBLongValue>.Error(caption.ErrorInfo!);
        }

        RuntimeSemanticsEvaluationResult<VBTypedValue>? file = IsOmitted(helpFile) ? null : ToText(helpFile!);
        RuntimeSemanticsEvaluationResult<VBTypedValue>? topicResult = IsOmitted(context) ? null : ToLong(context!);
        if (new[] { file, topicResult }.FirstOrDefault(result => result is { IsSuccess: false }) is { } failed)
        {
            return RuntimeSemanticsEvaluationResult<VBLongValue>.Error(failed.ErrorInfo!);
        }

        // a program run unattended has nobody to answer it, and fails (IRuntimeSession.RunsUnattended).
        if (session.RunsUnattended)
        {
            return RuntimeSemanticsEvaluationResult<VBLongValue>.Error(Execution.Unattended.NobodyToAnswer(session, "MsgBox"));
        }

        var request = new MessageBoxRequest(
            text.Result!.ToString()!, caption.Result!.ToString()!, buttons, HelpFileOf(file), topicResult is { Result: VBLongValue topic } ? topic.Value : null);
        try
        {
            // the program waits for the dialog with its turn given up, as for any call: what its forms raise meanwhile is handled now.
            VBMsgBoxResult chosen;
            using (session.Turn.Yield())
            {
                chosen = _outside.Interaction.ShowMessage(request, cancellation?.Invoke() ?? CancellationToken.None);
            }

            return Succeed(new VBLongValue((int)chosen));
        }
        catch (OperationCanceledException)
        {
            // the run is being stopped, and stops at the next instruction: what the dialog answers in the meantime is the one a window closed without a choice answers.
            var answer = VBMsgBoxButtons.EscapeResultOf(buttons) ?? VBMsgBoxButtons.ChoicesOf(buttons)[VBMsgBoxButtons.DefaultChoiceOf(buttons)];
            return Succeed(new VBLongValue((int)answer));
        }
        catch (DialogNotAnsweredException unanswered)
        {
            return RuntimeSemanticsEvaluationResult<VBLongValue>.Error(Unanswered(unanswered));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return Fail<VBLongValue>(VBRuntimeErrorId.CantPerformRequestedOperation, $"The message could not be shown: {exception.Message}");
        }
    }

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBStringValue> InputBox(
        VBVariantValue prompt, VBVariantValue? title = default, VBVariantValue? @default = default, VBVariantValue? xpos = default,
        VBVariantValue? ypos = default, VBVariantValue? helpFile = default, VBVariantValue? context = default)
    {
        var text = ToText(prompt);
        var caption = TitleOf(title);
        var initial = IsOmitted(@default) ? RuntimeSemanticsEvaluationResult<VBTypedValue>.Success(VBStringValue.ZeroLengthString) : ToText(@default!);
        RuntimeSemanticsEvaluationResult<VBTypedValue>? x = IsOmitted(xpos) ? null : ToLong(xpos!);
        RuntimeSemanticsEvaluationResult<VBTypedValue>? y = IsOmitted(ypos) ? null : ToLong(ypos!);
        RuntimeSemanticsEvaluationResult<VBTypedValue>? file = IsOmitted(helpFile) ? null : ToText(helpFile!);
        RuntimeSemanticsEvaluationResult<VBTypedValue>? topicResult = IsOmitted(context) ? null : ToLong(context!);
        if (new[] { text, caption, initial, x, y, file, topicResult }.FirstOrDefault(result => result is { IsSuccess: false }) is { } failed)
        {
            return RuntimeSemanticsEvaluationResult<VBStringValue>.Error(failed.ErrorInfo!);
        }

        if (session.RunsUnattended)
        {
            return RuntimeSemanticsEvaluationResult<VBStringValue>.Error(Execution.Unattended.NobodyToAnswer(session, "InputBox"));
        }

        var request = new InputBoxRequest(
            text.Result!.ToString()!, caption.Result!.ToString()!, initial.Result!.ToString()!,
            x is { Result: VBLongValue left } ? left.Value : null, y is { Result: VBLongValue top } ? top.Value : null,
            HelpFileOf(file), topicResult is { Result: VBLongValue topic } ? topic.Value : null);
        try
        {
            string? answer;
            using (session.Turn.Yield())
            {
                answer = _outside.Interaction.Prompt(request, cancellation?.Invoke() ?? CancellationToken.None);
            }

            // a dialog that was cancelled answers vbNullString, and one that was confirmed with nothing in it a zero-length string: StrPtr tells them apart.
            return Succeed(answer is not null ? new VBStringValue(answer) : VBStringValue.VBNullString);
        }
        catch (OperationCanceledException)
        {
            return Succeed(VBStringValue.VBNullString);
        }
        catch (DialogNotAnsweredException unanswered)
        {
            return RuntimeSemanticsEvaluationResult<VBStringValue>.Error(Unanswered(unanswered));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return Fail<VBStringValue>(VBRuntimeErrorId.CantPerformRequestedOperation, $"The input box could not be shown: {exception.Message}");
        }
    }

    // a dialog that cannot be answered fails the run, whatever handler the program has: the fault is not the program's to handle (VBR50001, VBR50002).
    private VBRuntimeErrorInfo Unanswered(DialogNotAnsweredException unanswered)
    {
        var error = VBRuntimeErrorInfo.For(unanswered.Code, default, unanswered.Message);
        session.Errors.RaiseUntrappable(error);
        return error;
    }

    private RuntimeSemanticsEvaluationResult<VBTypedValue> TitleOf(VBVariantValue? title)
        => IsOmitted(title) ? RuntimeSemanticsEvaluationResult<VBTypedValue>.Success(new VBStringValue(_outside.DialogTitle)) : ToText(title!);

    #endregion

    #region desktop

    /// <inheritdoc/>
    /// <remarks>
    /// The session's turn is given up for the events that wait for it - those of the objects of a library, which only Windows has - and the messages that wait in
    /// the queue of the thread the program runs on are processed, which only Windows has either. So are the messages the windows of the program's forms held
    /// while it ran (<see cref="External.Forms.IFormHost.DoEvents"/>): what they raise is handled now, as the answer to the call. Elsewhere there is nothing to yield
    /// to, and it returns at once. The answer is <c>0</c>: the number of open forms, of which there are none.
    /// </remarks>
    public RuntimeSemanticsEvaluationResult<VBIntegerValue> DoEvents()
    {
        session.Turn.Pump();
        using (session.Turn.Yield())
        {
            _outside.Forms.DoEvents();
            _outside.Desktop.DoEvents();
        }

        return Succeed(new VBIntegerValue(0));
    }

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult Beep()
    {
        _outside.Desktop.Beep();
        return Done();
    }

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult AppActivate(VBVariantValue title, VBVariantValue? wait = default)
    {
        var waits = WaitOf(wait);
        if (!waits.IsSuccess)
        {
            return RuntimeSemanticsEvaluationResult.Error(waits.ErrorInfo!);
        }

        // a number is the task ID Shell returned, and anything else is the title of a window.
        var target = Unwrapped(title);
        bool found;
        if (target.TypeInfo is VBNumericType)
        {
            var processId = ToLong(target);
            if (!processId.IsSuccess)
            {
                return RuntimeSemanticsEvaluationResult.Error(processId.ErrorInfo!);
            }

            found = _outside.Desktop.AppActivate(((VBLongValue)processId.Result!).Value, IsTrue(waits.Result!));
        }
        else
        {
            var text = ToText(target);
            if (!text.IsSuccess)
            {
                return RuntimeSemanticsEvaluationResult.Error(text.ErrorInfo!);
            }

            found = _outside.Desktop.AppActivate(text.Result!.ToString()!, IsTrue(waits.Result!));
        }

        return found ? Done() : Fail(VBRuntimeErrorId.InvalidProcedureCallOrArgument, $"No application window is '{target}'.");
    }

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult SendKeys(VBStringValue @string, VBVariantValue? wait = default)
    {
        var waits = WaitOf(wait);
        if (!waits.IsSuccess)
        {
            return RuntimeSemanticsEvaluationResult.Error(waits.ErrorInfo!);
        }

        try
        {
            using (session.Turn.Yield())
            {
                _outside.Desktop.SendKeys(@string.Value, IsTrue(waits.Result!));
            }

            return Done();
        }
        catch (FormatException exception)
        {
            return Fail(VBRuntimeErrorId.InvalidProcedureCallOrArgument, exception.Message);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return Fail(VBRuntimeErrorId.CantPerformRequestedOperation, $"The keys could not be sent: {exception.Message}");
        }
    }

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBDoubleValue> Shell(VBVariantValue pathName, VBAppWinStyle windowStyle = VBAppWinStyle.VBMinimizedFocus)
    {
        var commandLine = ToText(pathName);
        if (!commandLine.IsSuccess)
        {
            return RuntimeSemanticsEvaluationResult<VBDoubleValue>.Error(commandLine.ErrorInfo!);
        }

        // the program starts where the session is, as MS-VBA's starts where its process is: a session's current directory is its own.
        var workingDirectory = session.Files.TryGetCurrentDirectory(null, out var current) is null ? current : null;
        try
        {
            return Succeed(new VBDoubleValue(_outside.Desktop.Shell(commandLine.Result!.ToString()!, windowStyle, workingDirectory)));
        }
        catch (FileNotFoundException exception)
        {
            return Fail<VBDoubleValue>(VBRuntimeErrorId.FileNotFound, exception.Message);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return Fail<VBDoubleValue>(VBRuntimeErrorId.InvalidProcedureCallOrArgument, $"'{commandLine.Result}' could not be run: {exception.Message}");
        }
    }

    private RuntimeSemanticsEvaluationResult<VBTypedValue> WaitOf(VBVariantValue? wait)
        => IsOmitted(wait) ? RuntimeSemanticsEvaluationResult<VBTypedValue>.Success(new VBBooleanValue(false)) : ToBoolean(wait!);

    #endregion

    #region environment

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBVariantValue> Environ(VBVariantValue expression)
    {
        var read = ReadEnvironment(expression);
        return read.IsSuccess
            ? Succeed(new VBVariantValue(read.Result!))
            : RuntimeSemanticsEvaluationResult<VBVariantValue>.Error(read.ErrorInfo!);
    }

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBStringValue> EnvironString(VBVariantValue expression) => ReadEnvironment(expression);

    // MS-VBAL 6.1.2.8.1.6: a string is the name of a variable, and anything else the position of one in the table, from 1. A name that is not in the table, and a
    // position past its end, are a zero-length string.
    private RuntimeSemanticsEvaluationResult<VBStringValue> ReadEnvironment(VBVariantValue key)
    {
        var value = Unwrapped(key);
        if (value is VBNullValue)
        {
            return Fail<VBStringValue>(VBRuntimeErrorId.InvalidUseOfNull, "Environ(Null): Null names no environment variable.");
        }

        if (value is VBStringValue name)
        {
            return Succeed(new VBStringValue(_environment.Get(name.Value) ?? string.Empty));
        }

        var ordinal = ToLong(value);
        if (!ordinal.IsSuccess)
        {
            return RuntimeSemanticsEvaluationResult<VBStringValue>.Error(ordinal.ErrorInfo!);
        }

        var position = ((VBLongValue)ordinal.Result!).Value;
        return position < 1
            ? Fail<VBStringValue>(VBRuntimeErrorId.InvalidProcedureCallOrArgument, $"Environ({position}): the table of environment variables is numbered from 1.")
            : Succeed(new VBStringValue(_environment.GetAt(position) ?? string.Empty));
    }

    #endregion

    #region settings

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBVariantValue> GetSetting(VBStringValue appName, VBStringValue section, VBStringValue key, VBVariantValue? @default = default)
        => Read(() => _outside.ProgramSettings.Get(appName.Value, section.Value, key.Value), @default);

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBVariantValue> GetAllSettings(VBStringValue appName, VBStringValue section)
        => ReadAll(() => _outside.ProgramSettings.GetAll(appName.Value, section.Value));

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult SaveSetting(VBStringValue appName, VBStringValue section, VBStringValue key, VBStringValue setting)
        => Write(() => _outside.ProgramSettings.Save(appName.Value, section.Value, key.Value, setting.Value));

    /// <inheritdoc/>
    /// <remarks>
    /// Given an application and no section, every section of the application is deleted. A section or key setting that does not exist is error 5.
    /// </remarks>
    public RuntimeSemanticsEvaluationResult DeleteSetting(VBStringValue appName, VBStringValue? section = default, VBStringValue? key = default)
    {
        var (sectionName, keyName) = (OptionalText(section), OptionalText(key));
        if (sectionName is null && keyName is not null)
        {
            return Fail(VBRuntimeErrorId.InvalidProcedureCallOrArgument, "DeleteSetting: a key setting is deleted from a section, and none was named.");
        }

        var deleted = false;
        var written = Write(() => deleted = _outside.ProgramSettings.Delete(appName.Value, sectionName, keyName));
        return !written.IsSuccess || deleted
            ? written
            : Fail(VBRuntimeErrorId.InvalidProcedureCallOrArgument,
                $"DeleteSetting: '{string.Join("\\", new[] { appName.Value, sectionName, keyName }.Where(name => name is not null))}' is not a setting that exists.");
    }

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBVariantValue> GetJsonSetting(VBStringValue key, VBStringValue? config = default, VBVariantValue? defaultValue = default)
        => Read(() => _outside.WorkspaceSettings.Get(key.Value, OptionalText(config)), defaultValue);

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBVariantValue> GetAllJsonSettings(VBStringValue key, VBStringValue? config = default)
        => ReadAll(() => _outside.WorkspaceSettings.GetAll(key.Value, OptionalText(config)));

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult SaveJsonSetting(VBStringValue key, VBStringValue setting, VBStringValue? config = default)
        => Write(() => _outside.WorkspaceSettings.Save(key.Value, setting.Value, OptionalText(config)));

    // a setting that is not there is the default, which is "" when there is none: a setting is a string, and so is what stands in for one.
    private RuntimeSemanticsEvaluationResult<VBVariantValue> Read(Func<string?> read, VBVariantValue? defaultValue)
    {
        string? value;
        try
        {
            value = read();
        }
        catch (Exception exception) when (SettingsError(exception) is { } error)
        {
            return Fail<VBVariantValue>(error, exception.Message);
        }

        if (value is not null)
        {
            return Succeed(new VBVariantValue(new VBStringValue(value)));
        }

        if (IsOmitted(defaultValue))
        {
            return Succeed(new VBVariantValue(VBStringValue.ZeroLengthString));
        }

        var fallback = ToText(defaultValue!);
        return fallback.IsSuccess
            ? Succeed(new VBVariantValue(fallback.Result!))
            : RuntimeSemanticsEvaluationResult<VBVariantValue>.Error(fallback.ErrorInfo!);
    }

    // MS-VBAL 6.1.2.8.1.7: a two-dimensional array of strings, a row for each key setting with its key in column 0 and its value in column 1; Empty when there is no
    // such section, or nothing in it.
    private static RuntimeSemanticsEvaluationResult<VBVariantValue> ReadAll(Func<IReadOnlyList<KeyValuePair<string, string>>?> read)
    {
        IReadOnlyList<KeyValuePair<string, string>>? settings;
        try
        {
            settings = read();
        }
        catch (Exception exception) when (SettingsError(exception) is { } error)
        {
            return Fail<VBVariantValue>(error, exception.Message);
        }

        if (settings is not { Count: > 0 })
        {
            return Succeed(new VBVariantValue(VBEmptyValue.Empty));
        }

        var array = new VBResizableArrayValue([(0, settings.Count - 1), (0, 1)], VBVariantType.TypeInfo);
        for (var row = 0; row < settings.Count; row++)
        {
            array.TrySetElement(BindingKnowledge.NewCell(new VBVariantValue(new VBStringValue(settings[row].Key))), row, 0);
            array.TrySetElement(BindingKnowledge.NewCell(new VBVariantValue(new VBStringValue(settings[row].Value))), row, 1);
        }

        return Succeed(new VBVariantValue(array));
    }

    private static RuntimeSemanticsEvaluationResult Write(Action write)
    {
        try
        {
            write();
            return Done();
        }
        catch (Exception exception) when (SettingsError(exception) is { } error)
        {
            return Fail(error, exception.Message);
        }
    }

    // a name or a file the store cannot take is the call's mistake (5); a file that is not JSON is 321; one that cannot be read or written is the file system's, as
    // it is for a file statement.
    private static VBRuntimeErrorId? SettingsError(Exception exception) => exception switch
    {
        ArgumentException or InvalidOperationException => VBRuntimeErrorId.InvalidProcedureCallOrArgument,
        FormatException => VBRuntimeErrorId.InvalidFileFormat,
        UnauthorizedAccessException or SecurityException => VBRuntimeErrorId.PermissionDenied,
        IOException => VBRuntimeErrorId.PathOrFileAccessError,
        _ => null,
    };

    #endregion

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBVariantValue> MacScript(VBStringValue script)
        => Fail<VBVariantValue>(VBRuntimeErrorId.InvalidProcedureCallOrArgument, "MacScript: there is no AppleScript to run the script.");

    #region not implemented

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBObjectValue> CreateObject(VBStringValue @class, VBStringValue? serverName = default)
    {
        var progId = @class.Value ?? string.Empty;
        if (string.IsNullOrEmpty(serverName?.Value) && NativeClassOf(progId) is { } native)
        {
            return Succeed(NewObjectOf(native));
        }

        return Obtain(new ExternalObjectRequest(ExternalObjectSource.Create, progId, ServerName: serverName?.Value));
    }

    // a class the platform implements itself that answers to a programmatic identifier: the class of the identifier's last part in the standard library, if it
    // declares that identifier (StdLibClassAttribute.ProgId).
    private VBClassModuleSymbol? NativeClassOf(string progId)
    {
        var name = progId[(progId.LastIndexOf('.') + 1)..];
        return name.Length > 0
            && VBProjectSymbol.ResolveQualifiedType(session.Symbols.Resolver, SDK.Runtime.StdLib.StandardLibrary.LibraryName, name, StaticSymbol.GlobalUri).Symbol
                is VBClassModuleSymbol classModule
            && string.Equals(classModule.GetProperty(SymbolProperties.ProgId), progId, StringComparison.OrdinalIgnoreCase)
            ? classModule
            : null;
    }

    // what New makes of a class of the standard library: an identity, and the record of its instance.
    private VBObjectValue NewObjectOf(VBClassModuleSymbol classModule)
    {
        var objectId = session.Objects.CreateObject();
        session.Symbols.CreateInstance(objectId, classModule);
        return new VBObjectValue(objectId);
    }

    // an object by name, from whatever reaches the machine's servers: through the session's external calls, which the policy over automation sees.
    private RuntimeSemanticsEvaluationResult<VBObjectValue> Obtain(ExternalObjectRequest request)
    {
        if (session.External is not { } external)
        {
            return Fail<VBObjectValue>(VBRuntimeErrorId.ActiveXComponentCantCreateObject, $"{request.Describe()}: nothing here reaches an automation server.");
        }

        var obtained = external.Invoke(ExternalCallRequest.ForObject(request), session.Symbols.Resolver);
        return obtained switch
        {
            { IsSuccess: true, Result: VBObjectValue objectValue } => Succeed(objectValue),
            { IsSuccess: true } => Fail<VBObjectValue>(VBRuntimeErrorId.ActiveXComponentCantCreateObject, $"{request.Describe()} gave no object."),
            _ => RuntimeSemanticsEvaluationResult<VBObjectValue>.Error(obtained.ErrorInfo!),
        };
    }

    // the text of an argument that names a class or a file: Missing is none, Null is error 94.
    private RuntimeSemanticsEvaluationResult<VBObjectValue>? TextOf(VBVariantValue? argument, out string? text)
    {
        text = null;
        if (argument is null || argument.TypedValue is VBMissingValue)
        {
            return null;
        }

        if (argument.TypedValue is VBNullValue)
        {
            return Fail<VBObjectValue>(VBRuntimeErrorId.InvalidUseOfNull, "GetObject: a name is no Null");
        }

        var converted = ValueConversions.ToText(argument.TypedValue, session.Environment.Culture, session.Environment.Regional);
        if (converted is not { IsSuccess: true, Value: VBStringValue value })
        {
            return Fail<VBObjectValue>(converted.Error ?? VBRuntimeErrorId.TypeMismatch, "GetObject: a name is a String");
        }

        text = value.Value ?? string.Empty;
        return null;
    }

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBLongValue> GetAttr(VBStringValue pathName)
    {
        // through the session's file channels, the one seam file I/O goes through (IStdFileSystemModule).
        var path = pathName.Value ?? string.Empty;
        return session.Files.TryGetAttributes(path, out var attributes) is { } failed
            ? RuntimeSemanticsEvaluationResult<VBLongValue>.Error(VBRuntimeErrorInfo.For(failed, default, $"GetAttr({path})"))
            : RuntimeSemanticsEvaluationResult<VBLongValue>.Success(new VBLongValue((int)attributes));
    }

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBObjectValue> GetObject(VBVariantValue? pathName = default, VBVariantValue? @class = default)
    {
        if (TextOf(pathName, out var path) is { } badPath)
        {
            return badPath;
        }

        if (TextOf(@class, out var progId) is { } badClass)
        {
            return badClass;
        }

        // as MS-VBA answers them (observed in Excel): nothing at all is a type mismatch, no file and no class an invalid argument, and
        // no file but a class a new object of it.
        return (path, progId) switch
        {
            (null, null) => Fail<VBObjectValue>(VBRuntimeErrorId.TypeMismatch, "GetObject(): neither a file nor a class"),
            ("", null or "") => Fail<VBObjectValue>(VBRuntimeErrorId.InvalidProcedureCallOrArgument, "GetObject(\"\"): neither a file nor a class"),
            ("", { } created) => CreateObject(new VBStringValue(created)),
            (null, { } running) => NativeClassOf(running) is not null
                ? Fail<VBObjectValue>(VBRuntimeErrorId.ActiveXComponentCantCreateObject, $"GetObject(, \"{running}\"): no object of it is running")
                : Obtain(new ExternalObjectRequest(ExternalObjectSource.Running, running)),
            ({ } file, var opener) => Obtain(new ExternalObjectRequest(ExternalObjectSource.File, opener is { Length: > 0 } ? opener : null, PathName: file)),
        };
    }

    #endregion

    // what the program was started with, as the host says (ExternalWorld.CommandLine): a String in a Variant, as in MS-VBA.
    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBVariantValue> Command() => Succeed(new VBVariantValue(new VBStringValue(_outside.CommandLine)));

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBStringValue> CommandString() => Succeed(new VBStringValue(_outside.CommandLine));

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBVariantValue> Partition(VBVariantValue number, VBVariantValue start, VBVariantValue stop, VBVariantValue interval)
    {
        // "If any of the parts is Null, Partition returns the data value Null": before what is wrong with the others is (observed in Excel).
        VBVariantValue[] parts = [number, start, stop, interval];
        if (parts.Any(part => Unwrapped(part) is VBNullValue))
        {
            return Succeed(new VBVariantValue(VBNullValue.Null));
        }

        var whole = new long[parts.Length];
        for (var index = 0; index < parts.Length; index++)
        {
            var read = WholeNumberOf(parts[index]);
            if (!read.IsSuccess)
            {
                return RuntimeSemanticsEvaluationResult<VBVariantValue>.Error(read.ErrorInfo!);
            }

            whole[index] = read.Result!.Value;
        }

        var (value, first, last, size) = (whole[0], whole[1], whole[2], whole[3]);
        if (first < 0 || last <= first || size < 1)
        {
            return Fail<VBVariantValue>(VBRuntimeErrorId.InvalidProcedureCallOrArgument,
                $"Partition's range starts at {first}, ends at {last}, and is split {size} at a time: it starts at 0 or above, ends after it starts, and is split one or more at a time.");
        }

        // each side of the colon is as wide as the widest number either can be - what is before the range or after it - so that the ranges sort as text
        // (MS-VBA, observed in Excel: the spec's "characters in Stop, plus one" is that for a Start of 0 and a Stop below a power of ten).
        var below = (first - 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var above = (last + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var width = Math.Max(below.Length, above.Length);
        string Side(string text) => text.PadLeft(width);
        string Range(long lower, long upper) => Side(lower.ToString(System.Globalization.CultureInfo.InvariantCulture)) + ":" + Side(upper.ToString(System.Globalization.CultureInfo.InvariantCulture));

        var range = value < first ? Side(string.Empty) + ":" + Side(below)
            : value > last ? Side(above) + ":" + Side(string.Empty)
            : Range(first + (value - first) / size * size, Math.Min(first + (value - first) / size * size + size - 1, last));
        return Succeed(new VBVariantValue(new VBStringValue(range)));
    }

    // a part of Partition, rounded to a whole number as a Long is (half to even): one too large for a Long is a number all the same, past the range.
    private RuntimeSemanticsEvaluationResult<VBLongLongValue> WholeNumberOf(VBVariantValue part)
    {
        var converted = Convert(part, source => ValueConversions.ToNumeric(source, VBDoubleType.TypeInfo, session.Environment.Regional), "Double");
        if (!converted.IsSuccess)
        {
            return RuntimeSemanticsEvaluationResult<VBLongLongValue>.Error(converted.ErrorInfo!);
        }

        var rounded = Math.Round(((VBDoubleValue)converted.Result!).Value, MidpointRounding.ToEven);
        // 2^63 is the Double long.MaxValue converts to, and no LongLong: the range ends below it.
        return rounded is >= long.MinValue and < 9223372036854775808d
            ? Succeed(new VBLongLongValue((long)rounded))
            : Fail<VBLongLongValue>(VBRuntimeErrorId.Overflow, $"{rounded} is too large a part of a partition.");
    }
}
