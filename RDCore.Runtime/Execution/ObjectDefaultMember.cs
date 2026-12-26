using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Semantics;
using System.Diagnostics.CodeAnalysis;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.Runtime.LanguageCore.Symbols;

namespace RDCore.Runtime.Execution;

/// <summary>
/// The default member of an object, called the way something that wants the object's value calls it: with no arguments.
/// </summary>
/// <remarks>
/// <strong>MS-VBAL §5.5.1.2.13</strong>'s "simple data value" of an object is what its default member returns, when that member is
/// a property or function whose parameters are "compatible with an argument list containing 0 parameters". Let-coercion asks for it,
/// and so does each standard-library function that looks at the value of its argument rather than at the argument - <c>VarType</c>,
/// <c>IsNumeric</c> and the rest - so that what makes a member callable this way, and what it is called with, are said once.
/// </remarks>
internal static class ObjectDefaultMember
{
    /// <summary>
    /// The default member of <paramref name="classModule"/>, reached the way <paramref name="invocation"/> says: the member its class marks
    /// <c>VB_UserMemId = 0</c>, or, for a late-bound object, whatever answers to <c>DISPID_VALUE</c>.
    /// </summary>
    /// <remarks>
    /// A late-bound class declares no members: what the object answers to, and with what arguments, is the object's to say. Its default member is read
    /// or called (<see cref="RDCore.External.Automation.AutomationInvocation.Get"/>), or assigned
    /// (<see cref="RDCore.External.Automation.AutomationInvocation.Let"/>, <see cref="RDCore.External.Automation.AutomationInvocation.Set"/>); a class
    /// of the workspace or of a library has the one it declares, however it is reached. A default property that has a <c>Property Let</c> and no
    /// <c>Property Get</c> is the class's default member for a <c>Let</c> only.
    /// </remarks>
    /// <param name="classModule">The class of the object.</param>
    /// <param name="invocation">How the member is reached.</param>
    /// <returns>The default member, or <see langword="null"/> when the class has none.</returns>
    public static VBTypeMemberSymbol? Of(VBClassModuleSymbol classModule, RDCore.External.Automation.AutomationInvocation invocation)
        => External.Automation.LateBinding.IsLateBound(classModule)
            ? External.Automation.LateBinding.MemberOf(classModule, External.Automation.LateBinding.DefaultMemberName, invocation)
            : invocation == RDCore.External.Automation.AutomationInvocation.Let
                ? ReadOrAssigned(VBClassType.FromClassModule(classModule))
                : VBClassType.FromClassModule(classModule).DefaultMember;

    // the default member that is read or, where a class has none, the Property Let of its default property.
    private static VBTypeMemberSymbol? ReadOrAssigned(VBClassType classType)
        => classType.DefaultMember ?? PropertyBinding.Assigned(classType.DefaultAccessors, PropertyUse.LetTarget);

    /// <summary>
    /// Finds the default member of <paramref name="classModule"/> that can be called with no arguments.
    /// </summary>
    /// <param name="classModule">The class of the object.</param>
    /// <param name="member">The default member, when there is one that can be called with no arguments.</param>
    /// <returns>
    /// <see langword="false"/> when the class has no default member, or when it is not a property or function, or when it has a
    /// parameter that is neither optional nor a <c>ParamArray</c> - a <c>Collection</c>'s <c>Item</c> takes the key it reads.
    /// </returns>
    public static bool TryFind(VBClassModuleSymbol classModule, [NotNullWhen(true)] out VBReturningMemberSymbol? member)
    {
        member = Of(classModule, RDCore.External.Automation.AutomationInvocation.Get) as VBReturningMemberSymbol;

        // SymbolBuilder.BuildParameters gives every member of a class an implicit Me at slot 0; anything after it is the member's own.
        var parameters = member is null ? [] : MemberParameters.Of(member);
        if (parameters.Length == 0 || parameters.Skip(1).Any(parameter => parameter is not ParamArrayParameterSymbol && !parameter.IsOptional))
        {
            member = null;
        }

        return member is not null;
    }

    /// <summary>
    /// The error of the value of a <c>Let</c> to a public variable of an object that holds <paramref name="held"/>, where that object cannot take a value
    /// through its default member (<strong>MS-VBAL §5.4.3.8</strong>): its class has none, or has a <c>Property Get</c> that returns no object and no
    /// <c>Property Let</c>. <c>Nothing</c> is error 91, and an object whose class has no default member error 438.
    /// </summary>
    /// <remarks>
    /// MS-VBA looks at the value before it calls the held object's default member (observed in Excel). Any other value is assigned, and the assignment runs
    /// the <c>Property Get</c> and raises the held object's error. A library's object and a late-bound one are not judged here.
    /// </remarks>
    /// <param name="session">The session the objects live in.</param>
    /// <param name="held">The object the variable holds, which is not <c>Nothing</c>.</param>
    /// <param name="heldAs">The declared type of the variable.</param>
    /// <param name="value">The value being let.</param>
    /// <param name="lateBoundFrom">
    /// The root of the project whose code assigns the held object late-bound, which can reach a <c>Property Let</c> it does not see
    /// (<see cref="ProjectVisibility.MembersReachedLate"/>); <see langword="null"/> when the object is assigned early-bound.
    /// </param>
    /// <returns>The error, or <see langword="null"/> when the value is assigned.</returns>
    public static VBRuntimeErrorId? LetRefusal(IRuntimeSession session, VBObjectValue held, VBType heldAs, VBTypedValue value, Uri? lateBoundFrom)
    {
        VBRuntimeErrorId? refused = Unwrapped(value) switch
        {
            VBObjectValue given when given.IsNothing() => VBRuntimeErrorId.ObjectVariableOrWithBlockVariableNotSet,
            VBObjectValue given when session.Symbols.TryGetInstance(given.Value, out var givenInstance)
                && Of(givenInstance.ClassModule, RDCore.External.Automation.AutomationInvocation.Get) is null
                => VBRuntimeErrorId.ObjectDoesntSupportThisPropertyOrMethod,
            _ => null,
        };

        if (refused is null
            || !session.Symbols.TryGetInstance(held.Value, out var instance)
            || SymbolProperties.IsOfALibraryProject(instance.ClassModule)
            || External.Automation.LateBinding.IsLateBound(instance.ClassModule)
            || LetOfTheInterface(instance.ClassModule, heldAs) is not null)
        {
            return null;
        }

        var takesNoValue = Of(instance.ClassModule, RDCore.External.Automation.AutomationInvocation.Let) is null
            || TryFind(instance.ClassModule, out var member)
                && PropertyBinding.Bind(instance.ClassModule.DefaultInterfaceMembers
                        .Where(candidate => string.Equals(candidate.Name, member.Name, StringComparison.OrdinalIgnoreCase)), PropertyUse.LetTarget)
                    is VBPropertyGetMemberSymbol { ResolvedType: not (VBClassType or VBObjectType or VBVariantType) }
                && PropertyBinding.Assigned(ProjectVisibility.MembersReachedLate(instance.ClassModule, member.Name, lateBoundFrom), PropertyUse.LetTarget) is null;
        return takesNoValue ? refused : null;
    }

    /// <summary>
    /// The default member of an interface class that a <c>Let</c> assigns, and the <c>Property Let</c> an object's class implements it with.
    /// </summary>
    /// <param name="Name">The name of the interface's default member.</param>
    /// <param name="Implementation">The <c>Property Let</c> of the object's class.</param>
    internal sealed record class InterfaceDefaultLet(string Name, VBTypeMemberSymbol Implementation);

    /// <summary>
    /// The <c>Property Let</c> by which <paramref name="actual"/> implements the default member of the interface class its object is held as
    /// (<strong>MS-VBAL §5.3.1.9</strong>): a <c>Let</c> to what holds the object runs it (<strong>MS-VBAL §5.4.3.8</strong>), whatever default member the
    /// object's own class has.
    /// </summary>
    /// <param name="actual">The class of the object.</param>
    /// <param name="heldAs">The declared type of what holds the object: a variable, an element, an expression.</param>
    /// <returns>
    /// <see langword="null"/> when <paramref name="heldAs"/> is not an interface class that <paramref name="actual"/> implements, or when no <c>Let</c>
    /// assigns the default member of that class.
    /// </returns>
    public static InterfaceDefaultLet? LetOfTheInterface(VBClassModuleSymbol actual, VBType? heldAs)
    {
        if (!ImplementsAnInterface(actual) || heldAs is not VBClassType { Symbol: { } declared }
            || actual.ImplementedInterfaces.FirstOrDefault(candidate => candidate.Uri.AbsoluteUri == declared.Uri.AbsoluteUri) is not { } implemented
            || Of(implemented, RDCore.External.Automation.AutomationInvocation.Let)?.Name is not { } name)
        {
            return null;
        }

        return PropertyBinding.Assigned(
                implemented.Members.Where(candidate => string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase)), PropertyUse.LetTarget) is { } let
            && actual.FindImplementation(implemented, let, ImplementationAccess.Let) is { } implementation
                ? new InterfaceDefaultLet(name, implementation)
                : null;
    }

    /// <summary>
    /// Whether <paramref name="actual"/> implements an interface its code declares: every class module implements the lifecycle interface as well.
    /// </summary>
    /// <param name="actual">The class of an object.</param>
    public static bool ImplementsAnInterface(VBClassModuleSymbol actual) => actual.ImplementedInterfaces.Length > 1;

    /// <summary>
    /// The error of a <c>Let</c> through what a <c>Property Get</c> returned, reached late-bound or by <c>CallByName</c>
    /// (<strong>MS-VBAL §5.4.3.8</strong>): 451 for what is not an object, the value of a <c>Variant</c> included, and 438 for <c>Nothing</c> (MS-VBA,
    /// observed in Excel).
    /// </summary>
    /// <remarks>
    /// Early-bound, they are errors 424 and 91. An object is assigned through its default member, and is error 438 when its class has none.
    /// </remarks>
    /// <param name="returned">What the <c>Property Get</c> returned.</param>
    /// <returns>The error, or <see langword="null"/> when an object was returned, or a value that an analysis does not know.</returns>
    public static VBRuntimeErrorId? LetErrorThrough(VBTypedValue returned) => Unwrapped(returned) switch
    {
        { IsIndeterminate: true } => null,
        VBObjectValue reference => reference.IsNothing() ? VBRuntimeErrorId.ObjectDoesntSupportThisPropertyOrMethod : null,
        _ => VBRuntimeErrorId.PropertyLetNotDefinedPropertyGetDidNotReturnObject,
    };

    /// <summary>
    /// Whether a late-bound <c>Let</c> of a property with a <c>Property Get</c> and no <c>Property Let</c> runs the Get
    /// (<strong>MS-VBAL §5.4.3.8</strong>), written in source or made by <c>CallByName</c>: not when the Get takes arguments and is given more than that,
    /// which is error 451. Arguments given to a Get that takes none index what it returns (<strong>MS-VBAL §5.6.13</strong>), so that Get runs.
    /// </summary>
    /// <remarks>
    /// What the Get raises is the assignment's error; <see cref="LetErrorThrough"/> tells the error of what it returns.
    /// </remarks>
    /// <param name="get">The <c>Property Get</c>.</param>
    /// <param name="arguments">How many arguments the assignment gives the property, the value not among them.</param>
    public static bool RunsBeforeALet(VBPropertyGetMemberSymbol get, int arguments)
    {
        var parameters = MemberParameters.WithoutMe(MemberParameters.Of(get));
        return arguments <= parameters.Length || parameters is [] or [.., ParamArrayParameterSymbol];
    }

    /// <summary>
    /// The arguments the default member is called with: the object as its <c>Me</c>, and nothing for each of its own parameters.
    /// </summary>
    /// <remarks>
    /// An invoker takes an argument for every parameter, so "nothing" is spelled out: a <c>ParamArray</c> collects none - the same
    /// zero-element array a call that passes it nothing collects - and an optional parameter takes the value an omitted argument gives
    /// it, which can be an error: a default that overflows its parameter's type does, as it would on any call that omits it.
    /// </remarks>
    /// <param name="member">The default member, as <see cref="TryFind"/> found it.</param>
    /// <param name="receiver">The object.</param>
    /// <param name="omitted">The value an optional parameter takes when its argument is omitted, or the error giving it that value raised.</param>
    /// <param name="arguments">The arguments, one per parameter; empty when an omitted argument's value was an error.</param>
    /// <returns>The error an omitted argument's value raised, or <see langword="null"/> when every argument was filled in.</returns>
    public static RuntimeSemanticsEvaluationResult? ArgumentsOf(
        VBReturningMemberSymbol member, VBObjectValue receiver, Func<VBParameterSymbol, RuntimeSemanticsEvaluationResult> omitted, out IRuntimeValue[] arguments)
    {
        var parameters = MemberParameters.Of(member);
        var filled = new IRuntimeValue[parameters.Length];
        filled[0] = receiver.RuntimeValue;
        arguments = [];
        for (var index = 1; index < parameters.Length; index++)
        {
            if (parameters[index] is ParamArrayParameterSymbol)
            {
                filled[index] = RuntimeProcedureInvoker.EmptyParamArray();
                continue;
            }

            var value = omitted(parameters[index]);
            if (!value.IsSuccess)
            {
                return value;
            }

            filled[index] = value.Result!.RuntimeValue;
        }

        arguments = filled;
        return null;
    }

    // how many objects deep a default member that returns an object is followed, before it is taken for one that never stops returning one.
    internal const int DeepestDefaultMember = 64;

    /// <summary>
    /// The value a standard-library function reads of its argument: the argument itself, unless it is an object, which stands for its
    /// <em>simple data value</em> (<strong>MS-VBAL §5.5.1.2.13</strong>).
    /// </summary>
    /// <remarks>
    /// A function that computes with the value of a <c>Variant</c> argument - <c>CInt</c>, <c>Abs</c>, <c>Round</c> - is given an object as it
    /// is, a <c>Variant</c> holding objects as well as values; the Let-coercion its declared <c>Variant</c> parameter does not do is this one.
    /// It is what MS-VBA does (recorded in Excel): <c>Nothing</c> is error 91, and an error the default member raises is the function's. A default
    /// member that returns an object stands for that object's simple data value in turn, as Let-coercing the object it returned would make it.
    /// <para>
    /// What has no value is the error <strong>MS-VBAL §5.6.2.2</strong> and <strong>§5.6.2.3</strong> say it is, and what MS-VBA raises for most of
    /// its functions: an object with no default member is error 438; one whose default member takes an argument (a <c>Collection</c>'s <c>Item</c>)
    /// is error 450, which the specification leaves unsaid; and an object that a default member returned, and that has no value, is error 13 - "the
    /// implementation ... can raise error 9 (Subscript out of range) or 13 (Type mismatch)". 👉 MS-VBA's functions do not all agree: its
    /// <c>Format</c> raises 438 for the last, and its <c>Abs</c> and <c>Int</c> raise 438 for a <c>Collection</c>.
    /// </para>
    /// </remarks>
    /// <param name="session">The session the object lives in.</param>
    /// <param name="argument">The argument, as the function was given it.</param>
    /// <returns>The value, never an object or a <c>Variant</c>; or the error reading it raised.</returns>
    public static RuntimeSemanticsEvaluationResult ValueOf(IRuntimeSession session, VBTypedValue argument)
        => Read(session, argument, VBRuntimeErrorId.TypeMismatch, out _, out _);

    /// <summary>
    /// The simple data value of <paramref name="value"/> (<strong>MS-VBAL §5.5.1.2.13</strong>), of its own kind: held in a <c>Variant</c> when it is a
    /// <c>Variant</c>'s, and otherwise of the type the default member is declared to return.
    /// </summary>
    /// <remarks>
    /// What an operation does with a value depends on whether a <c>Variant</c> holds it: a number compared with text is a type mismatch, and a <c>Variant</c>
    /// holding the number is not. The value is a <c>Variant</c>'s where the default member returns one, and where the object is reached late: MS-VBA adds 1
    /// to an <c>Object</c> whose default member is the <c>Integer</c> 32767 as it does to a <c>Variant</c>, and raises an overflow for a variable of the
    /// class (observed in Excel). A reference does not say how the object is reached: a caller that knows it is reached late gives it in a <c>Variant</c>.
    /// </remarks>
    /// <param name="session">The session the object lives in.</param>
    /// <param name="value">The object, or a <c>Variant</c> that holds it or that it was reached through; any other value is its own.</param>
    /// <param name="returnedWithoutValue">
    /// The error of an object that a default member returned and that has no value: <see langword="null"/> for the one it raises when it is read itself.
    /// </param>
    /// <param name="called">The default member that was called last, which is the one that failed when a call did.</param>
    /// <returns>The value, never an object; or the error reading it raised (<see cref="ValueOf"/>).</returns>
    public static RuntimeSemanticsEvaluationResult SimpleDataValueOf(
        IRuntimeSession session, VBTypedValue value, VBRuntimeErrorId? returnedWithoutValue, out VBReturningMemberSymbol? called)
    {
        var read = Read(session, value, returnedWithoutValue, out var isVariant, out called);
        return isVariant && read is { IsSuccess: true, Result: { } held }
            ? RuntimeSemanticsEvaluationResult.Success(held.IsIndeterminate ? new VBVariantValue(held).AsIndeterminate() : new VBVariantValue(held))
            : read;
    }

    // the simple data value, out of any Variant, and whether it is a Variant's.
    private static RuntimeSemanticsEvaluationResult Read(
        IRuntimeSession session, VBTypedValue argument, VBRuntimeErrorId? returnedWithoutValue, out bool isVariant, out VBReturningMemberSymbol? member)
    {
        member = null;
        isVariant = argument is VBVariantValue;
        var value = Unwrapped(argument);
        for (var depth = 0; value is VBObjectValue reference; depth++)
        {
            if (reference.IsNothing())
            {
                return RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.ObjectVariableOrWithBlockVariableNotSet, default,
                    "Nothing has no value."));
            }

            if (depth == DeepestDefaultMember)
            {
                return RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.OutOfStackSpace, default,
                    $"A default member returned an object whose default member returned an object, {DeepestDefaultMember} times."));
            }

            if (Call(session, reference, out member) is not { } called)
            {
                return RuntimeSemanticsEvaluationResult.Error(NoValue(session, reference, depth > 0 ? returnedWithoutValue : null));
            }

            if (!called.IsSuccess)
            {
                return called;
            }

            // an object that a default member declared Object returned is reached late in its turn.
            isVariant |= called.Result is VBVariantValue || member?.ResolvedType is VBVariantType or VBObjectType;
            value = Unwrapped(called.Result!);
        }

        return RuntimeSemanticsEvaluationResult.Success(value);
    }

    /// <summary>
    /// What a pair of parentheses makes of the object it encloses (<strong>MS-VBAL §5.6.6</strong>, "the simple data value of its enclosed expression"):
    /// what its default member returns - read once, whether that is a value or an object.
    /// </summary>
    /// <remarks>
    /// One read for each pair of parentheses, as MS-VBA has it (recorded in Excel): <c>(o)</c> of an object whose default member returns a
    /// <c>Collection</c> is that <c>Collection</c> - <c>TypeName((o))</c>, <c>Set x = (o)</c>, <c>(o) Is Nothing</c> - and <c>((o))</c> is the
    /// <c>Collection</c>'s default member in turn. A Let-coercion reads on until it has a value (<see cref="ValueOf"/>); parentheses do not.
    /// </remarks>
    /// <param name="session">The session the object lives in.</param>
    /// <param name="enclosed">The object.</param>
    /// <returns>What its default member returned; or error 91 for <c>Nothing</c>, and 438 or 450 for an object that has no default member to read.</returns>
    public static RuntimeSemanticsEvaluationResult EnclosedValueOf(IRuntimeSession session, VBObjectValue enclosed)
        => EnclosedValueOf(session, enclosed, out _);

    /// <inheritdoc cref="EnclosedValueOf(IRuntimeSession, VBObjectValue)"/>
    /// <param name="called">The default member that was called, or <see langword="null"/>.</param>
    public static RuntimeSemanticsEvaluationResult EnclosedValueOf(IRuntimeSession session, VBObjectValue enclosed, out VBReturningMemberSymbol? called)
    {
        called = null;
        if (enclosed.IsNothing())
        {
            return RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.ObjectVariableOrWithBlockVariableNotSet, default,
                "Nothing has no value."));
        }

        return Call(session, enclosed, out called) ?? RuntimeSemanticsEvaluationResult.Error(NoValue(session, enclosed));
    }

    /// <summary>
    /// The error of an object that has no simple data value (<strong>MS-VBAL §5.6.2.2</strong>, <strong>§5.6.2.3</strong>): 450 when its default member takes
    /// an argument, or is a property with only a <c>Property Let</c>, and 438 when it has none, unless what reads it raises another for one that a default
    /// member returned.
    /// </summary>
    /// <remarks>
    /// Such an object is error 13 for a function of the library, and its own error where it is Let-coerced to a declared type: <c>n = o</c>, where the default
    /// member of <c>o</c> returns a <c>Collection</c>, is error 450 (observed in Excel). For an operand, the operator and how the operand is declared decide.
    /// </remarks>
    /// <param name="session">The session the object lives in.</param>
    /// <param name="reference">The object, which is not <c>Nothing</c>.</param>
    /// <param name="returnedWithoutValue">The error, when the object is what a default member returned and it is not the object's own.</param>
    private static VBRuntimeErrorInfo NoValue(IRuntimeSession session, VBObjectValue reference, VBRuntimeErrorId? returnedWithoutValue = null)
    {
        if (returnedWithoutValue is { } error)
        {
            return VBRuntimeErrorInfo.For(error, default,
                "A default member returned an object that has no value of its own (MS-VBAL 5.6.2.3).");
        }

        return session.Symbols.TryGetInstance(reference.Value, out var instance)
            && VBClassType.FromClassModule(instance.ClassModule) is { } classType && ReadOrAssigned(classType) is not null
            ? VBRuntimeErrorInfo.For(VBRuntimeErrorId.WrongNumberOfArgumentsOrInvalidPropertyAssignment, default, classType.DefaultMember is not null
                ? "The object's default member takes an argument, which reading its value does not give it."
                : "The object's default property has no Property Get to read its value with.")
            : VBRuntimeErrorInfo.For(VBRuntimeErrorId.ObjectDoesntSupportThisPropertyOrMethod, default,
                "The object has no default member to read its value from.");
    }

    // a Variant holds whatever it was given, another Variant included, so this goes all the way down.
    private static VBTypedValue Unwrapped(VBTypedValue value)
    {
        while (value is VBVariantValue { TypedValue: var wrapped })
        {
            value = wrapped;
        }

        return value;
    }

    /// <summary>
    /// Calls the default member of <paramref name="value"/> with no arguments, through whatever the session binds members with.
    /// </summary>
    /// <param name="session">The session the object lives in.</param>
    /// <param name="value">The object. <c>Nothing</c> has no default member.</param>
    /// <returns>
    /// What the default member returned, or the error it or an omitted argument's declared default raised; <see langword="null"/> when the object
    /// has no default member that can be called with no arguments, or the session cannot run one.
    /// </returns>
    public static RuntimeSemanticsEvaluationResult? Call(IRuntimeSession session, VBObjectValue value) => Call(session, value, out _);

    // the member is the default member that was called, null when there is none to call.
    private static RuntimeSemanticsEvaluationResult? Call(IRuntimeSession session, VBObjectValue value, out VBReturningMemberSymbol? member)
    {
        member = null;
        if (value.IsNothing()
            || session.Callables is not { } callables
            || !session.Symbols.TryGetInstance(value.Value, out var instance)
            || !TryFind(instance.ClassModule, out member))
        {
            return null;
        }

        // an omitted argument's declared default that fails to coerce is the call's error, as it is the error of a call written in source.
        if (ArgumentsOf(member, value, parameter => RuntimeProcedureInvoker.OmittedArgument(session, parameter), out var arguments) is { } omitted)
        {
            return omitted;
        }

        // the arguments already carry Me at index 0, so the binding is asked for with no receiver of its own.
        return callables.ForMember(member).Call(session.Symbols.Resolver, arguments);
    }
}
