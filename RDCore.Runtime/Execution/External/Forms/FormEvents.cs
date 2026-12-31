using RDCore.External.Automation;
using RDCore.External.Forms;
using RDCore.Runtime.Execution.External.Automation;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.SDK.Workspace.Forms;
using System.Collections.Immutable;

namespace RDCore.Runtime.Execution.External.Forms;

/// <summary>
/// Listens to the events of a hosted form and of its controls, for as long as the form is: an event of a control runs the handler of the form's code named after it
/// (<c>CommandButton1_Click</c>), and an event of the form runs its <c>UserForm_</c> handler (<c>UserForm_Click</c>).
/// </summary>
/// <remarks>
/// <para>
/// A control is an implicit <c>WithEvents</c> member of its form, which is what its handlers are the handlers of: no variable is assigned for it, so the form listens to
/// it when it is hosted, and to the form itself. The events come the way a server's do (<see cref="ServerEventRouter"/>): at once, when a call the program waits for
/// raised them - a click while a modal <c>Show</c> waits - or once the session is open to them otherwise, with the arguments a handler can write to
/// (<c>KeyPress(KeyAscii)</c>, <c>BeforeUpdate(Cancel)</c>) written back. A <c>WithEvents</c> variable the program assigns a control to handles its events too.
/// </para>
/// <para>
/// The events of the extender MS-VBA wraps a control in (<c>Enter</c>, <c>Exit</c>, <c>BeforeUpdate</c>, <c>AfterUpdate</c>) come with the control's own: Microsoft
/// Forms, the container of its controls, raises them through the control's connection point as the focus moves, which the control's class does not declare. They run
/// the form's handlers named after the control, and no <c>WithEvents</c> variable's, whose class does not declare them either (<see cref="FormControlExtender"/>).
/// Unloading the form leaves the control that has the focus (<see cref="IFormHost.Leave"/>): its pending update, then its <c>Exit</c>, while the form is still
/// listened to.
/// </para>
/// </remarks>
internal static class FormEvents
{
    private const string ControlsMember = "Controls";

    /// <summary>
    /// Listens to the events of <paramref name="form"/>, hosted for the instance <paramref name="identity"/>, and of each control its designer declares.
    /// </summary>
    /// <param name="session">The session whose code handles the events.</param>
    /// <param name="server">The automation server the form and its controls are objects of.</param>
    /// <param name="host">The form host the form is hosted by, which the focus leaves the form through when it is unloaded.</param>
    /// <param name="identity">The instance of the form's class.</param>
    /// <param name="form">The hosted form.</param>
    /// <param name="designer">What the form's designer declares.</param>
    public static void Listen(IRuntimeSession session, IAutomationServer server, IFormHost host, VBRuntimeObjectId identity, object form, FormDescriptor designer)
    {
        if (!session.Symbols.TryGetInstance(identity, out var live))
        {
            return;
        }

        var resolver = session.Symbols.Resolver;
        var forms = SessionForms.Of(session);
        var objects = new ServerObjects(session, server);
        var listened = new List<(object Handle, VBRuntimeObjectId Control, IBindingHandle Holder)>();
        var extender = FormControlExtender.Of(resolver, StaticSymbol.GlobalUri);
        (VBRuntimeObjectId Identity, IBindingHandle Holder)? collection = null;

        using (session.Turn.Yield())
        {
            // the form's own events are those of the classes its designer makes it of, as the editor has them: MSForms.UserForm and then the VBA form object, whose
            // Activate, Deactivate and Resize its window raises, run by UserForm_ handlers; VB.Form or RDForms.Form, run by Form_ handlers.
            var classes = FormClasses.Of(designer, resolver, StaticSymbol.GlobalUri, live.ClassModule.WorkspaceRoot).ToArray();
            // its user closing its window is the session's to do, as Unload does (its QueryClose can cancel it). A form of Visual Basic 6.0's model is told why, as
            // its QueryUnload's UnloadMode.
            var visualBasic6 = forms.IsVisualBasic6(live.ClassModule);
            var prefix = FormHandlers.PrefixOf(session, live.ClassModule);

            // the form is listened to here, and only here: a WithEvents variable assigned the form once it is hosted (ExternalEvents) does not listen to it again,
            // which would leave its close with no route to its QueryClose.
            _ = session.ExternalObjects.TryBeginListening(identity);
            Advise(server, form, new ServerEventRouter(
                session,
                server,
                name => classes.Select(of => of.FindEvent(name)).FirstOrDefault(found => found is not null) is { } raised
                    ? new ServerEventRoute(raised, HandlerOf(session, identity, ClassModuleEventSemantics.CallOf(prefix, name, raised.Parameters)))
                    : null,
                (name, arguments) =>
                {
                    if (name != RDCore.External.Forms.FormWindowEvents.Close || session.Callables is not { } callables)
                    {
                        return null;
                    }

                    var mode = visualBasic6 && arguments is [var given, ..] && given is not null
                        ? Convert.ToInt16(given, System.Globalization.CultureInfo.InvariantCulture)
                        : FormHandlers.FormControlMenu;
                    return FormHandlers.Unload(session, callables, identity, mode);
                }));

            // the form's collection of its controls, whose designer's controls Controls.Remove cannot remove. It is held for as long as the form is, as the object
            // Me.Controls is: it is known by its handle, and an external host holds the form for as long as it holds a handle of its collection.
            if (HandleOf(server, form, ControlsMember, session) is { } controls)
            {
                var declared = classes.SelectMany(of => of.DefaultInterfaceMembers)
                    .FirstOrDefault(member => string.Equals(member.Name, ControlsMember, StringComparison.OrdinalIgnoreCase)) as ITypedSymbol;
                var wrapped = (VBObjectValue)objects.Wrap(controls, declared?.ResolvedType ?? VBObjectType.TypeInfo, resolver, handedOutBy: identity);
                var holder = new ValueBindingHandle(wrapped.RuntimeValue);
                session.Objects.AddRef(wrapped.Value, holder);
                collection = (wrapped.Value, holder);
                forms.Designed(identity, controls, designer.AllControls().Select(control => control.Name));
            }

            foreach (var control in designer.DeclaredControls())
            {
                if (live.ClassModule.Members.FirstOrDefault(member => member.GetProperty(SymbolProperties.DesignerControl)
                        && string.Equals(member.Name, control.Name, StringComparison.OrdinalIgnoreCase)) is not ITypedSymbol { ResolvedType: VBClassType declared } member
                    || HandleOf(server, form, control.Name, session) is not { } handle)
                {
                    continue;
                }

                // the control as the program knows it - the object Me.TextBox1 is - held for as long as the form is, so that what it raises has a source.
                var wrapped = (VBObjectValue)objects.Wrap(handle, declared, resolver);
                var holder = new ValueBindingHandle(wrapped.RuntimeValue);
                session.Objects.AddRef(wrapped.Value, holder);
                _ = session.ExternalObjects.TryBeginListening(wrapped.Value);
                listened.Add((handle, wrapped.Value, holder));

                var controlName = control.Name;
                var controlIdentity = wrapped.Value;

                // a control array raises the events of its controls' class, each with first the index of the control that raised it; the form's handler is the
                // array's, and no variable holds the array WithEvents.
                if (FormControlArray.ElementOf(declared) is VBClassType element)
                {
                    Advise(server, handle, new ServerEventRouter(session, server, name =>
                        // the handler has the Index too.
                        (element.Symbol.FindEvent(name) ?? extender?.FindEvent(name)) is { } raised
                            && ClassModuleEventSemantics.CallOf(controlName, element.Symbol, raised, isArray: true) is var call
                            ? new ServerEventRoute(raised with { Parameters = call.Required }, [.. HandlerOf(session, identity, call)])
                            : null));
                    continue;
                }

                Advise(server, handle, new ServerEventRouter(session, server, name =>
                {
                    if (!session.Symbols.TryGetInstance(controlIdentity, out var source))
                    {
                        return null;
                    }

                    IEnumerable<(VBRuntimeObjectId, VBTypeMemberSymbol)> HandlerOfForm(VBEventMemberSymbol raised)
                        => HandlerOf(session, identity, ClassModuleEventSemantics.CallOf(controlName, source.ClassModule, raised, isArray: false));

                    // the control's own events, or its extender's, which Microsoft Forms raises with them and only the form's handlers handle.
                    return source.ClassModule.FindEvent(name) is { } raised
                        ? new ServerEventRoute(raised, [.. HandlerOfForm(raised), .. ServerEventRouter.SubscribersOf(session, controlIdentity, raised)])
                        : extender?.FindEvent(name) is { } extended
                            ? new ServerEventRoute(extended, [.. HandlerOfForm(extended)])
                            : null;
                }, source: controlIdentity));
            }
        }

        forms.Listening(identity, [.. listened.Select(entry => entry.Control)], () =>
        {
            using (session.Turn.Yield())
            {
                host.Leave(form);
            }
        }, () =>
        {
            using (session.Turn.Yield())
            {
                server.Unadvise(form);
                foreach (var (handle, _, _) in listened)
                {
                    server.Unadvise(handle);
                }
            }

            _ = session.ExternalObjects.TryEndListening(identity);
            foreach (var (_, control, holder) in listened)
            {
                _ = session.ExternalObjects.TryEndListening(control);
                _ = session.ReleaseReference(control, holder);
            }

            if (collection is var (held, heldBy))
            {
                _ = session.ReleaseReference(held, heldBy);
            }
        });
    }

    // the handler of the form's code an event runs, if it has one that matches: the instance is what it runs on.
    private static IEnumerable<(VBRuntimeObjectId Subscriber, VBTypeMemberSymbol Handler)> HandlerOf(
        IRuntimeSession session, VBRuntimeObjectId form, ClassModuleEventSemantics.FormEventCall call)
    {
        if (session.Symbols.TryGetInstance(form, out var live) && call.In(live.ClassModule.Members) is { } handler)
        {
            yield return (form, handler);
        }
    }

    private static object? HandleOf(IAutomationServer server, object form, string control, IRuntimeSession session)
    {
        try
        {
            return server.Invoke(form, control, AutomationInvocation.Get, [], [], session.Environment.Culture);
        }
        catch (AutomationException)
        {
            // a control the form does not answer to by its name - one of a library the machine does not have - raises nothing to listen to.
            return null;
        }
    }

    private static void Advise(IAutomationServer server, object source, IAutomationEventSink sink)
    {
        try
        {
            server.Advise(source, sink);
        }
        catch (AutomationException)
        {
            // an object that cannot say what it raises raises nothing the program can handle, and is no worse for having been asked.
        }
    }
}
