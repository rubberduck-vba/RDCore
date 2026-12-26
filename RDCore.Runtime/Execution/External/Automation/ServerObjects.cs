using RDCore.External.Automation;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.StdLib;

namespace RDCore.Runtime.Execution.External.Automation;

/// <summary>
/// The objects a server holds for a session, as the language holds them: an identity, and an instance of a class of a referenced library.
/// </summary>
/// <remarks>
/// What a call that returns an object and an event that hands one over have in common. The same server object is the same object to the program, which is what <c>Is</c> asks.
/// </remarks>
/// <param name="session">The session whose objects these are.</param>
/// <param name="server">The server that holds them, and the owner of them in the session.</param>
internal sealed class ServerObjects(IRuntimeSession session, IAutomationServer server)
{
    /// <summary>
    /// The handle behind an object, when the server holds it.
    /// </summary>
    public object? HandleOf(VBRuntimeObjectId identity)
        => session.ExternalObjects.TryGet(identity, out var owner, out var handle) && ReferenceEquals(owner, server) ? handle : null;

    /// <summary>
    /// What the server is given for an object: its handle, for one it holds; for an object of the session's own (an object of a class module, a
    /// <c>Collection</c>), the stand-in its side makes for it, as MS-VBA hands one to a COM server (<see cref="SessionObjectHost"/>); for a picture of the
    /// session's (<c>LoadPicture</c>), the same, with what it pictures, which its side draws; for a font of the session's (<c>New StdFont</c>), the same, with
    /// its values; for a picture that another server holds, the same, with what it pictures. <see langword="null"/> for any other object of another server's.
    /// </summary>
    public object? ToServer(VBRuntimeObjectId identity)
        => session.ExternalObjects.TryGet(identity, out var owner, out var handle)
            ? ReferenceEquals(owner, server) ? handle
                : handle switch
                {
                    RDCore.SDK.Runtime.Stdole.StdPictureObject picture
                        => SessionObjectHost.Of(session).Export(identity, server) with { Picture = Pictures.PictureBytes.ContentOf(picture) },
                    RDCore.SDK.Runtime.Stdole.StdFontObject font => SessionObjectHost.Of(session).Export(identity, server) with { Font = SessionFont.Of(font) },
                    _ => owner is IAutomationServer other && PictureOfAnother(other, handle) is { } content
                        ? SessionObjectHost.Of(session).Export(identity, server) with { Picture = content }
                        : null,
                }
            : session.Symbols.TryGetInstance(identity, out _) ? SessionObjectHost.Of(session).Export(identity, server) : null;

    // asked as a call is made, the program waiting with its turn given up.
    private SessionPicture? PictureOfAnother(IAutomationServer other, object handle)
    {
        using (session.Turn.Yield())
        {
            return other.PictureOf(handle);
        }
    }

    /// <summary>
    /// Tells the server that holds a font of the session's, if one does, that the font changed: what its side draws of it is made again from its values.
    /// </summary>
    /// <remarks>
    /// It is told as a call is made, the program waiting with its turn given up, so that what the server does meanwhile can call back into the session.
    /// </remarks>
    /// <param name="session">The session whose font it is.</param>
    /// <param name="identity">The font.</param>
    /// <param name="font">What it holds now.</param>
    public static void Changed(IRuntimeSession session, VBRuntimeObjectId identity, RDCore.SDK.Runtime.Stdole.StdFontObject font)
    {
        var host = SessionObjectHost.Of(session);
        if (host.HolderOf(identity) is not { } holder)
        {
            return;
        }

        using (session.Turn.Yield())
        {
            holder.SessionObjectChanged(new SessionObjectReference(identity.ToString(), host) { Font = SessionFont.Of(font) });
        }
    }

    /// <summary>
    /// The object the language holds for an object a server returned.
    /// </summary>
    /// <param name="value">The handle of the object.</param>
    /// <param name="declared">The type it was declared to be.</param>
    /// <param name="resolver">Finds the classes of the referenced libraries.</param>
    /// <remarks>
    /// An object that a member declared <c>Object</c> or <c>Variant</c> returns is late-bound, as in MS-VBA: its members are reached by name
    /// (<see cref="LateBinding"/>). <c>CreateObject</c> gives one, and so does a member of a late-bound object. Its server is asked what its class is only when
    /// something needs it (<see cref="ClassOf(IRuntimeSession, VBRuntimeObjectId, VBClassModuleSymbol)"/>).
    /// </remarks>
    /// <param name="handedOutBy">The object whose event handed the object over; none for a call's result, which is judged by the call being made.</param>
    public VBTypedValue Wrap(object value, VBType declared, IRuntimeSymbolResolver resolver, VBRuntimeObjectId? handedOutBy = null)
    {
        // an object of the session the server held is the session's object again: `d("key") Is w`.
        if (value is ISessionObjectStandIn standIn && SessionObjectHost.Of(session).TryFind(standIn, out var own))
        {
            return new VBObjectValue(own);
        }

        if (session.ExternalObjects.TryFind(server, value, out var existing))
        {
            return new VBObjectValue(existing);
        }

        var classModule = declared is VBClassType declaredClass ? ClassOf(value, declaredClass, resolver) : LateBinding.ClassNamed(null);

        var identity = session.Objects.CreateObject();
        session.Symbols.CreateInstance(identity, classModule);
        session.ExternalObjects.Bind(identity, server, value);

        // an object new to the session that a form, or a control of its, handed over is the platform's too; one the session already held is what it was.
        Forms.PlatformObjects.Of(session).HandedOut(session, server, identity, value, handedOutBy);
        return new VBObjectValue(identity);
    }

    /// <summary>
    /// The object the language holds for an enumerator a server returned: one of the standard library's <c>IEnumVARIANT</c>.
    /// </summary>
    public VBTypedValue WrapEnumerator(object enumerator, IRuntimeSymbolResolver resolver)
    {
        var classModule = Current(resolver, StandardLibrary.LibraryName, "IEnumVARIANT")
            ?? throw new AutomationException(unchecked((int)0x80020005), "The standard library has no enumerator to enumerate with.");

        var identity = session.Objects.CreateObject();
        session.Symbols.CreateInstance(identity, classModule);
        session.ExternalObjects.Bind(identity, server, enumerator);

        // the enumerator of a collection of a form's (Controls) is the platform's too, and so are the controls it hands out of the form's library.
        Forms.PlatformObjects.Of(session).EnumeratorHandedOut(session, identity, enumerator);
        return new VBObjectValue(identity);
    }

    /// <summary>
    /// Lets go of an object that was made for a moment and that nothing holds: the one a call or an event handed over, and that a program did not keep.
    /// </summary>
    /// <param name="identity">The identity of the object.</param>
    public void Discard(VBRuntimeObjectId identity)
    {
        if (session.Objects.RefCount(identity) != 0 || HandleOf(identity) is null)
        {
            return;
        }

        session.ExternalObjects.Release(identity);
        _ = session.Symbols.DestroyInstance(identity);
        _ = session.Objects.TryRemoveObject(identity);
    }

    /// <summary>
    /// Lets go of the objects an event passed that the session does not hold: a server raises every event of an object that is listened to, and hands over the
    /// objects of one that no procedure handles too.
    /// </summary>
    /// <param name="passed">The handles of the objects the event passed.</param>
    public void DiscardUnheld(IReadOnlyList<object> passed)
    {
        foreach (var handle in passed)
        {
            if (session.ExternalObjects.TryFind(server, handle, out _))
            {
                continue;
            }

            using (session.Turn.Yield())
            {
                server.Release(handle);
            }
        }
    }

    // The class an object is an instance of: the one its member declares to return, as the project has it now.
    private VBClassModuleSymbol ClassOf(object value, VBClassType declared, IRuntimeSymbolResolver resolver)
    {
        var named = declared.Symbol;
        var declaredClass = Current(resolver, named.GetProperty(SymbolProperties.Library), named.Name) ?? named;

        // a class's default interface is no class an object is of: the object is of the class (an MSForms.IReturnBoolean is a ReturnBoolean), which is one,
        // and which a variable of the class holds too.
        if (declaredClass.GetProperty(SymbolProperties.DefaultInterfaceOf) is { Length: > 0 } coclass
            && Current(resolver, declaredClass.GetProperty(SymbolProperties.Library), coclass) is { } ofClass)
        {
            declaredClass = ofClass;
        }

        // the extender MS-VBA wraps a form's control in (MSForms.Control) is what Controls.Add and Controls(i) are declared to return, and no object's class: the
        // object is the control it wraps - a CheckBox - which is what TypeName says and what a variable of the control's class holds, as observed in Excel. An
        // RDForms form's ActiveControl is declared as RDForms.Control; its Controls(i) is declared as Object.
        return IsControlExtender(declaredClass) && LibraryClassNamed(resolver, ClassNameOf(value)) is { } control ? control : declaredClass;
    }

    /// <summary>
    /// The class of an object, for what needs one: <c>TypeName</c>, <c>TypeOf</c> and a Set to a variable of a class when the server cannot tell, and the
    /// events of a <c>WithEvents</c> variable.
    /// </summary>
    /// <remarks>
    /// A late-bound object (<see cref="Wrap"/>) is held with no class of its own: each call asks its server what its class is, as MS-VBA does. The answer is the
    /// class of that name in a referenced library, or else a late-bound class of that name; the object itself stays late-bound. Any other object's class is
    /// <paramref name="held"/>.
    /// </remarks>
    /// <param name="session">The session that holds the object.</param>
    /// <param name="identity">The object.</param>
    /// <param name="held">The class the session holds the object as.</param>
    public static VBClassModuleSymbol ClassOf(IRuntimeSession session, VBRuntimeObjectId identity, VBClassModuleSymbol held)
    {
        if (!ReferenceEquals(held, LateBinding.ClassNamed(null))
            || !session.ExternalObjects.TryGet(identity, out var owner, out var handle) || owner is not IAutomationServer server)
        {
            return held;
        }

        var qualified = new ServerObjects(session, server).ClassNameOf(handle);
        return LibraryClassNamed(session.Symbols.Resolver, qualified) ?? LateBinding.ClassNamed(qualified);
    }

    private static bool IsControlExtender(VBClassModuleSymbol classModule)
        => classModule.Name == LanguageCore.Static.FormControlExtender.ClassName
            && classModule.GetProperty(SymbolProperties.Library) is SDK.Workspace.Forms.FormDesigner.MSFormsLibrary or Forms.PlatformObjects.RDFormsLibrary;

    // what the server names the class of an object: asked as a call is made, the program waiting with its turn given up - an event the server raises meanwhile (a
    // form's message dispatched) is handled while it does, or the two would wait for each other.
    private string? ClassNameOf(object value)
    {
        using (session.Turn.Yield())
        {
            return server.ClassNameOf(value);
        }
    }

    // the class a server names, among the classes the project's libraries declare.
    private static VBClassModuleSymbol? LibraryClassNamed(IRuntimeSymbolResolver resolver, string? qualified)
    {
        if (qualified is not { Length: > 0 })
        {
            return null;
        }

        // `Excel._Worksheet`: the interface of a class is named for it, with a leading underscore the library's description leaves out.
        var dot = qualified.IndexOf('.');
        var library = dot < 0 ? null : qualified[..dot];
        var className = (dot < 0 ? qualified : qualified[(dot + 1)..]).TrimStart('_');
        return Current(resolver, library, className);
    }

    /// <summary>
    /// Whether an object of a server is an instance of a class of a library, as the object says (<see cref="IAutomationServer.IsInstanceOf"/>): what
    /// <c>TypeOf ... Is</c> and Set-coercion ask of it (<strong>MS-VBAL §5.6.7, §5.5.2.2</strong>).
    /// </summary>
    /// <remarks>
    /// A form's control is the extender its form wraps it in (<c>MSForms.Control</c>) too, which is no class its own class implements: only the object knows.
    /// <see langword="null"/> for an object of the session's own, a class of no library, and an object its server cannot tell of.
    /// </remarks>
    /// <param name="session">The session that holds the object.</param>
    /// <param name="identity">The object.</param>
    /// <param name="target">The class it is asked of.</param>
    public static bool? IsInstanceOf(IRuntimeSession session, VBRuntimeObjectId identity, VBClassModuleSymbol target)
    {
        if (!session.ExternalObjects.TryGet(identity, out var owner, out var handle)
            || owner is not IAutomationServer server
            || target.GetProperty(SymbolProperties.Library) is not { Length: > 0 } library)
        {
            return null;
        }

        // the program waits for the server, as it does for a call: an event the server raises meanwhile - one a form's message raised - is handled while it does,
        // or the two would wait for each other.
        using (session.Turn.Yield())
        {
            return server.IsInstanceOf(handle, library, target.Name);
        }
    }

    /// <summary>
    /// The class of a library by its name, as the project has it now.
    /// </summary>
    public static VBClassModuleSymbol? Current(IRuntimeSymbolResolver resolver, string? library, string name)
        => VBProjectSymbol.ResolveQualifiedType(resolver, library, name, StaticSymbol.GlobalUri).Symbol as VBClassModuleSymbol;
}
