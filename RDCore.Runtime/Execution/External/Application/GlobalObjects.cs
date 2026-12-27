using RDCore.External.Automation;
using RDCore.External.Forms;
using RDCore.Runtime.Execution.External.Automation;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Values;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Semantics;

namespace RDCore.Runtime.Execution.External.Application;

// what a session holds of one of the objects VB.Global and RDForms.Globals hand out (App, Screen, Clipboard), which the platform runs itself.
internal interface ISessionGlobalObject
{
    // the one object of the session, while something holds it.
    VBRuntimeObjectId? Object { get; set; }
}

internal static class GlobalObjects
{
    // the session's object of the library class: the one that is held, or a new one when nothing holds it.
    public static RuntimeSemanticsEvaluationResult Instance(IRuntimeSession session, IRuntimeSymbolResolver resolver, IExternalObjectOwner owner,
        ISessionGlobalObject state, string library, string className)
    {
        if (state.Object is { } held && session.ExternalObjects.TryGet(held, out _, out var handle) && ReferenceEquals(handle, state))
        {
            return Success(new VBObjectValue(held));
        }

        if (ServerObjects.Current(resolver, library, className) is not { } classModule)
        {
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        var identity = session.Objects.CreateObject();
        session.Symbols.CreateInstance(identity, classModule);
        session.ExternalObjects.Bind(identity, owner, state);
        state.Object = identity;
        return Success(new VBObjectValue(identity));
    }

    // what the object says is the session's, which outlives the object.
    public static void Release(object handle)
    {
        if (handle is ISessionGlobalObject state)
        {
            state.Object = null;
        }
    }

    // whether a member is called on the session's object whose state is a TState.
    public static bool IsOf<TState>(IRuntimeSession session, ExternalCallRequest request) where TState : ISessionGlobalObject
        => request.Arguments is [VBRuntimeValue<VBRuntimeObjectId> { StoredValue: var receiver }, ..]
            && session.ExternalObjects.TryGet(receiver, out _, out var handle) && handle is TState;

    // what the form host answers, told whether the program runs unattended. It is asked with the turn given up, as for a call of a form: it can be handling
    // an event of this session.
    public static RuntimeSemanticsEvaluationResult AskHost(IRuntimeSession session, ExternalCallRequest request, Func<bool, VBTypedValue> ask)
    {
        var unattended = session.RunsUnattended;
        try
        {
            using (session.Turn.Yield())
            {
                return Success(ask(unattended));
            }
        }
        // named, so that the program has the error's own description, in its language, rather than the host's text.
        catch (AutomationException failure) when (failure.HResult == IFormHost.ClipboardBusy)
        {
            return Error(VBRuntimeErrorId.CantOpenClipboard, request, failure.Message);
        }
        catch (AutomationException failure)
        {
            return RuntimeSemanticsEvaluationResult.Error(AutomationErrors.ToError(failure, request.CallSite, request.Describe(), creating: true));
        }
    }

    // an argument as the type its parameter declares; one passed by reference is the variable it names.
    public static VBTypedValue? Read(IRuntimeValue argument, VBType declared, IRuntimeSymbolResolver resolver)
    {
        while (argument is VBRuntimeReference reference && resolver.TryRead(reference, declared, out var cell))
        {
            argument = cell.Value;
        }

        return declared.CreateValue(new ValueBindingHandle(argument));
    }

    // a Property Let: the value it is given, as its parameter declares it.
    public static RuntimeSemanticsEvaluationResult Assigned(ExternalCallRequest request, IRuntimeSymbolResolver resolver, Action<VBTypedValue?> assign)
    {
        var parameters = MemberParameters.Of(request.Member);
        if (request.Arguments is not [_, .., var value] || parameters.Length == 0)
        {
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        assign(Read(value, parameters[^1].ResolvedType, resolver));
        return RuntimeSemanticsEvaluationResult.Success(VBVoidValue.Void);
    }

    public static RuntimeSemanticsEvaluationResult Success(VBTypedValue value) => RuntimeSemanticsEvaluationResult.Success(value);

    public static RuntimeSemanticsEvaluationResult Error(VBRuntimeErrorId error, ExternalCallRequest request, string detail)
        => RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(error, request.CallSite, $"{request.Describe()}: {detail}"));
}
