using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Values;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;

namespace RDCore.Runtime.Execution;

/// <summary>
/// The <strong>RDCore.Runtime</strong> implementation of <see cref="IObjectLifecycle"/> (<strong>MS-VBAL §5.3.1.10</strong>).
/// </summary>
/// <remarks>
/// A class does not declare that it handles its lifecycle: every class module implements
/// <see cref="ClassLifecycleInterface"/> implicitly, so raising an event is dispatching an interface member
/// (<strong>MS-VBAL §5.3.1.9</strong>) to what the object's class implements it with, with the object as the target.
/// The handler is never looked up by the caller and never called by name.
/// <para>
/// A form's class is the exception: its lifecycle is the UserForm's, whose event procedures are named after it (<c>UserForm_Initialize</c>,
/// <c>UserForm_Terminate</c>), and its <c>Class_Initialize</c> and <c>Class_Terminate</c> do not run (observed in Excel). Creating one loads it,
/// and its <c>Terminate</c> runs once: when it is let go of, unless <c>Unload</c> unloaded it before, which ran it then (<see cref="External.Forms.SessionForms"/>).
/// </para>
/// <para>
/// A Visual Basic 6.0 form's handlers are <c>Form_Initialize</c> and <c>Form_Terminate</c>. Creating one does not load it, and its <c>Terminate</c> runs when its
/// last reference goes, whether it was ever loaded (measured in VB6).
/// </para>
/// </remarks>
/// <param name="session">The session whose objects' events are raised.</param>
/// <param name="bindings">What binds a handler to the code that runs it, as at any other call.</param>
public sealed class ClassLifecycle(IRuntimeSession session, ICallableBindingFactory bindings) : IObjectLifecycle
{
    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult Initialize(VBRuntimeObjectId instance)
    {
        if (!session.Symbols.TryGetInstance(instance, out var live))
        {
            return RuntimeSemanticsEvaluationResult.Success(VBVoidValue.Void);
        }

        var traits = ClassTraits.Of(live);
        if (traits.IsForm)
        {
            // a Visual Basic 6.0 form's instance is not loaded yet: a built-in member, a control, Load or Show loads it.
            if (!External.Forms.SessionForms.Of(session).IsVisualBasic6(session, instance))
            {
                External.Forms.SessionForms.Of(session).Load(instance);
            }

            return External.Forms.FormHandlers.Raise(session, bindings, instance, "Initialize");
        }

        return Raise(instance, traits.Initialize);
    }

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult Terminate(VBRuntimeObjectId instance)
    {
        if (!session.Symbols.TryGetInstance(instance, out var live))
        {
            return RuntimeSemanticsEvaluationResult.Success(VBVoidValue.Void);
        }

        var traits = ClassTraits.Of(live);
        if (traits.IsForm)
        {
            // what the form listened to goes with it; one that was unloaded stopped listening then.
            External.Forms.SessionForms.Of(session).StopListening(instance);

            // a Visual Basic 6.0 form's Terminate runs when its instance goes, whether it was ever loaded: the loaded forms hold a loaded one until its unload.
            if (External.Forms.SessionForms.Of(session).IsVisualBasic6(session, instance))
            {
                return External.Forms.FormHandlers.Raise(session, bindings, instance, "Terminate");
            }

            return External.Forms.SessionForms.Of(session).Release(instance)
                ? External.Forms.FormHandlers.Raise(session, bindings, instance, "Terminate")
                : RuntimeSemanticsEvaluationResult.Success(VBVoidValue.Void);
        }

        return Raise(instance, traits.Terminate);
    }

    // whether letting go of the object runs code of its class: a form's Terminate is the UserForm's, whatever its class has.
    internal static bool HandlesTerminate(IObjectInstance live) => ClassTraits.Of(live) is { IsForm: true } or { Terminate: not null };

    // runs the handler the object's class has for one of its events, if any.
    private RuntimeSemanticsEvaluationResult Raise(VBRuntimeObjectId instance, VBTypeMemberSymbol? handler)
    {
        if (handler is null)
        {
            return RuntimeSemanticsEvaluationResult.Success(VBVoidValue.Void);
        }

        SessionTurn.AssertCodeMayRunHere(session);
        return bindings.ForMember(handler).Call(session.Symbols.Resolver, [new VBObjectValue(instance).RuntimeValue]);
    }
}
