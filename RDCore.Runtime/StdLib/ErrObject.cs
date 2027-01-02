using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.External.Automation;
using RDCore.Runtime.LanguageCore.StdLib.Abstract;
using RDCore.Runtime.Semantics.Conversion;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Values;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Runtime.StdLib;

/// <inheritdoc cref="IStdErrClass"/>
/// <remarks>
/// The <em>error object</em> has no storage of its own: every one of its properties reads and writes the
/// session's <see cref="ISessionErrorState"/>, which is what makes it a singleton over "the error state
/// of the active VBA Environment" rather than an instance anything could have two of.
/// </remarks>
/// <param name="session">The session whose error state this object is the view of.</param>
/// <param name="raiseLocation">
/// Where in the workspace an <see cref="Raise"/> on this object is written. An error carries the location
/// of what raised it, and an activation record does not say where in itself it is suspended, so the
/// invoker dispatching the call is the only thing that knows it.
/// </param>
public sealed class ErrObject(IRuntimeSession session, SourceLocation raiseLocation = default) : IStdErrClass
{
    private ISessionErrorState State => session.Errors;

    public RuntimeSemanticsEvaluationResult Clear()
    {
        Clear(session);
        return RuntimeSemanticsEvaluationResult.Success(VBVoidValue.Void);
    }

    // what Err.Clear does, which compiled code does without a call (CompiledActivation.TryClearErr).
    internal static void Clear(IRuntimeSession session)
        => session.Errors.Clear(keepLineNumber: session.Environment.ErlAfterErrClear is VBErlAfterErrClear.Kept);

    public RuntimeSemanticsEvaluationResult Raise(
        VBLongValue number,
        VBVariantValue? source = default,
        VBVariantValue? description = default,
        VBVariantValue? helpFile = default,
        VBVariantValue? helpContext = default)
    {
        // "If Raise is invoked without specifying some arguments, and the property settings of the Err
        // object contain values that have not been cleared, those values serve as the values for the new
        // error" - so an omitted argument reads the property rather than resetting it.
        // a number in VBA's facility (&H800A0005) is the error it is the low word of, and 0 or a number past 65535 is not an error number at all:
        // error 5 (vb6.exe). The other negative numbers (vbObjectError + n, other facilities) are kept.
        var errorNumber = AutomationErrors.ErrorOfHResult(Convert.ToInt32(number.Handle.Value.BoxedValue));
        if (errorNumber is 0 or > 65535)
        {
            errorNumber = (int)VBRuntimeErrorId.InvalidProcedureCallOrArgument;
        }

        // MS-VBAL §6.1.3.2.1.2, §6.1.3.2.2: Source, Description and HelpFile are Strings and HelpContext is a Long, which each argument is let-coerced to
        // by the session's regional settings: True is -1. An argument that is not one (a Null, a String that is no number) raises the error its
        // let-coercion raises, before anything is kept of the others.
        var givenSource = Text(source);
        var givenDescription = Text(description);
        var givenHelpFile = Text(helpFile);
        var givenContext = Number(helpContext);
        if (new[] { givenSource, givenDescription, givenHelpFile, givenContext }.FirstOrDefault(given => given is { IsSuccess: false }) is { } refused)
        {
            return RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(refused.Error ?? VBRuntimeErrorId.TypeMismatch, default,
                "Err.Raise: Source, Description and HelpFile are Strings, and HelpContext is a Long."));
        }

        // the source is the error's, which the session's error state takes from it when it is raised: given none and keeping none, the project's.
        var raisedSource = TextOf(givenSource) ?? State.Source;
        State.HelpFile = TextOf(givenHelpFile) ?? State.HelpFile;
        // a help context of 0 is none: the error's own, as a run-time error has (Err.Raise 5, , , , 0 is 1000005, observed in Excel).
        var context = givenContext is { Value: VBLongValue { Value: var given } }
            ? given != 0 ? given : SessionErrorState.HelpContextOf(errorNumber)
            : State.HasError ? State.HelpContext : SessionErrorState.HelpContextOf(errorNumber);

        // "If unspecified, the value in Number is examined. If it can be mapped to a VBA run-time error
        // code, the String that would be returned by the Error function is used as Description. If there
        // is no VBA error corresponding to Number, the 'Application-defined or object-defined error'
        // message is used" - which is what GetErrorString falls back to.
        var raised = TextOf(givenDescription)
            ?? (State.HasError && State.Description.Length > 0
                ? State.Description
                : VBRuntimeErrorInfo.GetErrorString((VBRuntimeErrorId)errorNumber));

        // the error is returned rather than recorded: the executor's own error interception is where
        // every run-time error reaches the session's error state, and where the stack trace is captured.
        // It says nothing beyond its description: the program raised it, which its code says (VBA).
        return RuntimeSemanticsEvaluationResult.Error(
            VBApplicationErrorInfo.Raised(errorNumber, raiseLocation, string.Empty, raised) with { HelpContext = context, Source = raisedSource },
            VBVoidValue.Void);
    }

    public RuntimeSemanticsEvaluationResult<VBStringValue> Description()
        => RuntimeSemanticsEvaluationResult<VBStringValue>.Success(new VBStringValue(State.Description));

    public RuntimeSemanticsEvaluationResult Description(VBStringValue value)
        => Set(() => State.Description = Text(value));

    public RuntimeSemanticsEvaluationResult<VBLongValue> HelpContext()
        => RuntimeSemanticsEvaluationResult<VBLongValue>.Success(new VBLongValue(State.HelpContext));

    public RuntimeSemanticsEvaluationResult HelpContext(VBLongValue value)
        => Set(() => State.HelpContext = Convert.ToInt32(value.Handle.Value.BoxedValue));

    public RuntimeSemanticsEvaluationResult<VBStringValue> HelpFile()
        => RuntimeSemanticsEvaluationResult<VBStringValue>.Success(new VBStringValue(State.HelpFile));

    public RuntimeSemanticsEvaluationResult HelpFile(VBStringValue value)
        => Set(() => State.HelpFile = Text(value));

    public RuntimeSemanticsEvaluationResult<VBLongValue> LastDllError()
        => RuntimeSemanticsEvaluationResult<VBLongValue>.Success(new VBLongValue(State.LastDllError));

    public RuntimeSemanticsEvaluationResult<VBLongValue> Number()
        => RuntimeSemanticsEvaluationResult<VBLongValue>.Success(new VBLongValue(State.Number));

    public RuntimeSemanticsEvaluationResult Number(VBLongValue value)
        => Set(() => State.Number = Convert.ToInt32(value.Handle.Value.BoxedValue));

    public RuntimeSemanticsEvaluationResult<VBStringValue> Source()
        => RuntimeSemanticsEvaluationResult<VBStringValue>.Success(new VBStringValue(State.Source));

    public RuntimeSemanticsEvaluationResult Source(VBStringValue value)
        => Set(() => State.Source = Text(value));

    public RuntimeSemanticsEvaluationResult<VBStringValue> StackTrace()
        => RuntimeSemanticsEvaluationResult<VBStringValue>.Success(new VBStringValue(State.StackTrace.ToString()));

    // a Property Let yields no value at all, which is Void rather than Empty: Empty is a real Variant
    // subtype source can see (IsEmpty, VarType, a Let-coercion to 0), and the result of an assignment is
    // not a value source can see anything about. Under Void is the HRESULT every call really has.
    private static RuntimeSemanticsEvaluationResult Set(Action assign)
    {
        assign();
        return RuntimeSemanticsEvaluationResult.Success(VBVoidValue.Void);
    }

    private static string Text(VBStringValue value) => value.Handle.Value.BoxedValue as string ?? string.Empty;

    // an omitted Optional Variant argument is Missing, which the dispatcher passes on as null - and that is not the
    // same as an empty string: it means "leave the property alone", and only a specified one overwrites it.
    private ValueConversionResult? Text(VBVariantValue? value)
        => Specified(value) is { } given ? ValueConversions.ToText(given, session.Environment.Culture, session.Environment.Regional) : null;

    private ValueConversionResult? Number(VBVariantValue? value)
        => Specified(value) is { } given ? ValueConversions.ToNumeric(given, VBLongType.TypeInfo, session.Environment.Regional) : null;

    // the value of an argument the caller specified, or null for one it left out. An explicit Empty is read
    // as left out too, although it is a value the caller passed: Let-coerced, it would be 0 or a zero-length string.
    private static VBTypedValue? Specified(VBVariantValue? value)
        => value is null || value.TypedValue is VBEmptyValue ? null : value.TypedValue;

    private static string? TextOf(ValueConversionResult? given) => given is { Value: VBStringValue text } ? text.Value ?? string.Empty : null;
}
