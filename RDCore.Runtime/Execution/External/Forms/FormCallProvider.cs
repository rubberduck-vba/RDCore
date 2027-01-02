using RDCore.External;
using RDCore.External.Automation;
using RDCore.External.Forms;
using RDCore.Runtime.Execution.External.Automation;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.Runtime.LanguageCore.StdLib;
using RDCore.Runtime.LanguageCore.StdLib.Abstract;
using RDCore.Runtime.Semantics.Conversion;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Values;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Runtime.StdLib;
using RDCore.SDK.Semantics;
using RDCore.SDK.Workspace.Forms;
using RDCore.Runtime.LanguageCore.Errors;
using System.Runtime.CompilerServices;
using static RDCore.SDK.Runtime.Libraries.MemberKind;

namespace RDCore.Runtime.Execution.External.Forms;

/// <summary>
/// Runs the members a form's designer declares on its class (<see cref="FormObject.IsDeclaredBy"/>): its controls, the members of the Microsoft Forms
/// <c>UserForm</c> it is, and those of the VBA form object - with the form host of the platform, which hosts the form in a window of its own.
/// </summary>
/// <remarks>
/// <para>
/// An instance of a form's class is an object of the workspace, whose code is the form's code-behind. The form it is - the Microsoft Forms form, in its window - is an
/// object of the automation server the form host shares, created from what the form's designer declares the first time the program reaches a member of it, and bound to
/// the instance (<see cref="ISessionExternalObjects"/>): when the instance is let go of, so is the form, window and all.
/// </para>
/// <para>
/// What the form host adds to the form is the window, so the members that are the window's are asked of it: <c>Show</c>, <c>Hide</c>, <c>Visible</c>, the
/// <c>Caption</c>, which is the window's caption and not the Microsoft Forms form's own, <c>Left</c>, <c>Top</c>, <c>Width</c> and <c>Height</c>, which are
/// where the window is and its size, and <c>Move</c>, which sets them together. Every other member of the <c>UserForm</c> (<c>Controls</c>,
/// <c>InsideWidth</c>) and every control is the form object's, called through the automation server as any server object's member is. A control is
/// none of the window's members, whatever its name: the server is asked for it.
/// </para>
/// <para>
/// A UserForm's <c>Tag</c>, <c>HelpContextID</c>, <c>RightToLeft</c>, <c>WhatsThisButton</c>, <c>WhatsThisHelp</c> and <c>StartUpPosition</c> are what the
/// program wrote to the instance, or else what the designer says, and are read with no window. <c>HelpContextID</c> and the two <c>WhatsThis</c> values are only
/// kept: they open no help. <c>RightToLeft</c> is always <c>False</c>, whatever the designer says and the program writes (observed in Excel). A written
/// <c>StartUpPosition</c> is given to the form host, which places the window by it when the form is first shown, or, written while it is shown, when it is
/// shown again after <c>Hide</c>; a value that is none of <see cref="FormStartUpPosition"/>'s is error 380. In <c>UserForm_Terminate</c> what was written is
/// gone, and these read the designer's values, after <c>Unload</c> too (observed in Excel).
/// </para>
/// <para>
/// The standard library's <c>Load</c> and <c>Unload</c> are answered here too: <c>Unload</c> asks the form (<c>QueryClose</c>), terminates it, destroys its
/// window and lets its default instance go, and leaves an object whose designer's members fail (<see cref="SessionForms"/>).
/// </para>
/// <para>
/// The <c>ItemsSource</c> of an RDForms <c>DataGrid</c> is answered here as well: the program assigns it a two-dimensional array, the session keeps a copy,
/// and the grid is sent the text of each cell.
/// </para>
/// <para>
/// A Visual Basic 6.0 form follows VB6's lifecycle. The use of its name makes its instance without loading it; any member of its form, <c>Load</c>, <c>Show</c>
/// and <c>Hide</c> load it, and its <c>Form_Load</c> runs inside the use. <c>Unload</c> keeps its instance, its variables and its name, and the next member of
/// its form loads it again (measured in VB6). Its <c>Left</c>, <c>Top</c>, <c>Width</c> and <c>Height</c> are members of its own object model, which its
/// server calls, as it does every other member of the form.
/// </para>
/// <para>
/// 🚧 The form object's <c>PrintForm</c> and <c>WhatsThisMode</c> are not implemented: they raise error 438.
/// </para>
/// </remarks>
/// <param name="session">The session whose forms these are.</param>
/// <param name="outside">The outside world: its form host, and the automation server the forms are objects of.</param>
/// <param name="automation">What calls a member of an automation server's object: the form's, once the form is bound to its instance.</param>
/// <param name="forms">What the designers of the session's forms declare, by the address of the form's module (<see cref="ProgramImage.Forms"/>).</param>
public sealed class FormCallProvider(IRuntimeSession session, ExternalWorld outside, AutomationCallProvider automation, IReadOnlyDictionary<string, FormDescriptor> forms)
    : IExternalCallProvider
{
    // the members of the VBA form object, which the form host is what has; of them, those it hosts so far.
    private static readonly HashSet<string> FormObjectMembers = new(
        FormObject.Description.Classes.SelectMany(described => described.Members).Select(member => member.Name), StringComparer.OrdinalIgnoreCase);

    // Load and Unload are the standard library's (its Global), and what they load and unload is the forms this provider knows of: they are answered here, ahead of
    // the library's own provider, as the servers' provider answers the members of the enumerators it holds.
    private static readonly string LoadKey = GlobalKey(nameof(IStdGlobalClass.Load));
    private static readonly string UnloadKey = GlobalKey(nameof(IStdGlobalClass.Unload));

    // what Load and Unload of an element of a Visual Basic 6.0 control array call, with the array and the index: the array's server loads and unloads its elements.
    private static readonly string LoadElementKey = GlobalKey(nameof(IStdGlobalClass.LoadElement));
    private static readonly string UnloadElementKey = GlobalKey(nameof(IStdGlobalClass.UnloadElement));

    private static string GlobalKey(string member) => StdLibSymbolReader.ExternalTargetOf(typeof(IStdGlobalClass), member);

    // the VB library's global Forms, a Visual Basic 6.0 program's loaded forms: the session's one collection of them, answered here as UserForms is by the
    // standard library.
    internal const string FormsKey = LoadedForms.VisualBasicFormsTarget;

    // RPC_E_SERVER_DIED_DNE, what MS-VBA reports for a member of a form that was unloaded: Err.Number -2147418105 (observed in Excel).
    private const int FormUnloaded = unchecked((int)0x80010007);

    // REGDB_E_CLASSNOTREG: a form no host can create is a class that is not registered, error 429.
    private const int ClassNotRegistered = unchecked((int)0x80040154);

    // the session's forms, which know which of them a Visual Basic 6.0 designer wrote: their lifecycle and their handlers' names are VB6's.
    private readonly SessionForms _forms = Declared(session, forms);

    private static SessionForms Declared(IRuntimeSession session, IReadOnlyDictionary<string, FormDescriptor> forms)
    {
        var known = SessionForms.Of(session);
        known.Declare(forms);
        return known;
    }

    /// <summary>
    /// What gives the pictures that a form names by the path of their files (<see cref="ProgramImage.FormPictures"/>).
    /// </summary>
    public Func<Uri, FormDescriptor, IReadOnlyList<FormPicture>>? Pictures { get; init; }

    /// <summary>
    /// What calls a procedure of the session's code - a form's <c>UserForm_QueryClose</c> and <c>UserForm_Terminate</c>, which <c>Unload</c> runs. Set once the
    /// pipeline has composed it, which needs this provider first.
    /// </summary>
    public ICallableBindingFactory? Bindings { get; set; }

    // Controls.Remove of a hosted form's Controls collection, which MS-VBA's form host refuses for a control of the form's designer (444, observed in Excel): Microsoft
    // Forms itself would remove it.
    private const string RemoveKey = FormDesigner.MSFormsLibrary + ".Controls.Remove/method";

    // a DataGrid's ItemsSource, which the session answers: a cell's text is what a Let to String gives it, which the form host cannot make.
    private const string ItemsSourceMember = "ItemsSource";

    private const string DataGridClass = "RDForms.DataGrid";

    /// <inheritdoc/>
    public bool CanDispatch(ExternalCallRequest request)
        => FormObject.IsDeclaredBy(request.Member)
        || request.Member.GetProperty(SymbolProperties.ExternalTarget) is { } key
            && (key == LoadKey || key == UnloadKey || key == LoadElementKey || key == UnloadElementKey || key == FormsKey
                || key == RemoveKey && DesignedNamesOf(request) is not null)
        || GridOf(request) is not null;

    // the grid, when the request is its ItemsSource: matched by the member's name, as a late-bound call's key has the name as the program wrote it. The name is
    // tested first: asking the server the receiver's class can cross to the external host.
    private object? GridOf(ExternalCallRequest request)
        => string.Equals(request.Member.Name, ItemsSourceMember, StringComparison.OrdinalIgnoreCase)
            && request.Arguments is [VBRuntimeValue<VBRuntimeObjectId> { StoredValue: var receiver }, ..]
            && session.ExternalObjects.TryGet(receiver, out var owner, out var handle) && ReferenceEquals(owner, outside.Automation)
            && Hosted(() => outside.Automation.ClassNameOf(handle)) == DataGridClass
            ? handle
            : null;

    // the names a hosted form's designer declares, when the receiver of a request is that form's Controls collection.
    private IReadOnlySet<string>? DesignedNamesOf(ExternalCallRequest request)
        => request.Arguments is [VBRuntimeValue<VBRuntimeObjectId> { StoredValue: var receiver }, ..]
            && session.ExternalObjects.TryGet(receiver, out var owner, out var handle) && ReferenceEquals(owner, outside.Automation)
            ? SessionForms.Of(session).DesignedNamesOf(handle)
            : null;

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult Dispatch(ExternalCallRequest request, IRuntimeSymbolResolver resolver)
    {
        var key = request.Member.GetProperty(SymbolProperties.ExternalTarget)!;
        if (GridOf(request) is { } grid)
        {
            return ItemsSource(grid, request, resolver);
        }

        if (key == LoadKey || key == UnloadKey)
        {
            return LoadOrUnload(request, resolver, unload: key == UnloadKey);
        }

        if (key == LoadElementKey || key == UnloadElementKey)
        {
            return LoadOrUnloadElement(request, resolver, unload: key == UnloadElementKey);
        }

        if (key == RemoveKey)
        {
            return Remove(request, resolver);
        }

        if (key == FormsKey)
        {
            return FormsCollection();
        }

        if (!LibrarySymbolReader.TryParseExternalTarget(key, out var target))
        {
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        var (form, member, kind) = (target.Owner, target.Member, target.Kind);
        if (request.Arguments is not [VBRuntimeValue<VBRuntimeObjectId> { StoredValue: var identity }, ..])
        {
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        try
        {
            var designer = DesignerOf(identity);

            // a control of the form's designer is itself, whatever its name: it matches none of the arms below, and the automation server is asked for it.
            var name = request.Member.GetProperty(SymbolProperties.DesignerControl) ? string.Empty : member.ToUpperInvariant();

            // an unloaded form's own variables are still there, but its form is gone, and nothing loads it again (observed in Excel). The Terminate that Unload
            // runs still reads the properties that need no window.
            if (_forms.IsUnloaded(identity) && !(kind == PropertyGet && _forms.IsTerminating(identity) && DesignedValueOf(name, designer) is not null))
            {
                throw new AutomationException(FormUnloaded, $"the form '{form}' was unloaded.");
            }

            // what needs no window is answered without making one: a form's name is its module's, and one that was never shown is not visible. A Visual Basic 6.0
            // form is loaded by any member of its form, those two included.
            var visualBasic6 = designer is { HasVisualBasic6FormModel: true };
            var bound = session.ExternalObjects.TryGet(identity, out var owner, out _) && ReferenceEquals(owner, outside.Automation);
            switch (name, kind)
            {
                case ("NAME", PropertyGet) when !visualBasic6:
                    return RuntimeSemanticsEvaluationResult.Success(new VBStringValue(form));
                case ("VISIBLE", PropertyGet) when !bound && !visualBasic6:
                    return RuntimeSemanticsEvaluationResult.Success(new VBBooleanValue(false));
                case (_, PropertyGet) when !visualBasic6 && DesignedValueOf(name, designer) is { } designed:
                    return RuntimeSemanticsEvaluationResult.Success(_forms.WrittenTo(identity).GetValueOrDefault(name) ?? designed);

                // RightToLeft takes a value and stays False (observed in Excel).
                case ("RIGHTTOLEFT", PropertyLet) when !visualBasic6:
                    return RuntimeSemanticsEvaluationResult.Success(VBVoidValue.Void);

                // StartUpPosition is written below: the form host, which places the window by it, is told.
                case (not "STARTUPPOSITION", PropertyLet) when !visualBasic6 && DesignedValueOf(name, designer) is { } designed:
                    _forms.WrittenTo(identity)[name] = designed.TypeInfo.CreateValue(new ValueBindingHandle(request.Arguments[^1]));
                    return RuntimeSemanticsEvaluationResult.Success(VBVoidValue.Void);

                // a program run unattended shows no form, modal or not, in the process or through an external host, and makes none to show: nobody is there to
                // answer it, and the run fails (IRuntimeSession.RunsUnattended).
                case ("SHOW", _) when session.RunsUnattended:
                    return RuntimeSemanticsEvaluationResult.Error(Unattended.NobodyToAnswer(session, $"{form}.Show", request.CallSite));
            }

            if (FormOf(identity, form, designer) is not { } hosted)
            {
                return NoFormToHost(request, form);
            }

            if (visualBasic6 && Loading(identity, request) is { IsSuccess: false } failed)
            {
                return failed;
            }

            return (name, kind) switch
            {
                ("NAME", PropertyGet) => RuntimeSemanticsEvaluationResult.Success(new VBStringValue(form)),
                ("SHOW", _) when visualBasic6 => ShowVisualBasic6(hosted, identity, request, resolver),
                ("HIDE", _) when visualBasic6 => HideVisualBasic6(hosted, identity, request),
                ("SHOW", _) => Show(hosted, request, designer),
                ("HIDE", _) => Hosted(() => outside.Forms.Hide(hosted)),
                ("CAPTION", PropertyGet) => RuntimeSemanticsEvaluationResult.Success(new VBStringValue(Hosted(() => outside.Forms.GetCaption(hosted)))),
                ("CAPTION", PropertyLet) => Hosted(StringOf(request.Arguments[^1]), caption => outside.Forms.SetCaption(hosted, caption)),
                ("VISIBLE", PropertyGet) => RuntimeSemanticsEvaluationResult.Success(new VBBooleanValue(Hosted(() => outside.Forms.IsShown(hosted)))),
                ("LEFT" or "TOP" or "WIDTH" or "HEIGHT", PropertyGet) when !visualBasic6 =>
                    RuntimeSemanticsEvaluationResult.Success(new VBSingleValue(Side(Hosted(() => outside.Forms.GetBounds(hosted)), member))),
                ("LEFT" or "TOP" or "WIDTH" or "HEIGHT", PropertyLet) when !visualBasic6 =>
                    Hosted(SingleOf(request.Arguments[^1]), side => outside.Forms.SetBounds(hosted, WithSide(outside.Forms.GetBounds(hosted), member, side))),
                ("MOVE", _) when !visualBasic6 => Move(hosted, request),
                ("STARTUPPOSITION", PropertyLet) when !visualBasic6 => SetStartUpPosition(hosted, identity, request),

                // a member of the VBA form object that the form host does not host raises 438 on a UserForm; a Visual Basic 6.0 form's own object model
                // has it, and its server calls it.
                _ when FormObjectMembers.Contains(name) && !visualBasic6 => RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(
                    VBRuntimeErrorId.ObjectDoesntSupportThisPropertyOrMethod, request.CallSite, $"{request.Describe()}: the form host does not host '{member}' yet.")),

                // a control, or a member of the Microsoft Forms UserForm: a member of the form object, which the automation server calls.
                _ => automation.Dispatch(request, resolver),
            };
        }
        catch (AutomationException failure)
        {
            // what fails here is the form being hosted - a platform that hosts none, a machine without Microsoft Forms - which is a class that cannot be created (429).
            return RuntimeSemanticsEvaluationResult.Error(AutomationErrors.ToError(failure, request.CallSite, request.Describe(), creating: true));
        }
    }

    // ItemsSource of a DataGrid. An assignment keeps a copy of the array and sends the window its texts; a read gives a copy of the array kept.
    private RuntimeSemanticsEvaluationResult ItemsSource(object grid, ExternalCallRequest request, IRuntimeSymbolResolver resolver)
    {
        if (!LibrarySymbolReader.TryParseExternalTarget(request.Member.GetProperty(SymbolProperties.ExternalTarget), out var target))
        {
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        // a late-bound call gives the arguments that are not the value as a ParamArray. With any of them it is not this property: the server refuses it.
        var assigns = target.Kind is PropertyLet or PropertySet;
        var others = request.Arguments.Length - 1 - (assigns ? 1 : 0);
        if (others != 0 && !(others == 1 && IsEmptyParamArray(request)))
        {
            return automation.Dispatch(request, resolver);
        }

        if (!assigns)
        {
            return RuntimeSemanticsEvaluationResult.Success(
                new VBVariantValue(GridRows.Of(grid) is { } assigned ? (VBTypedValue)assigned.DataCopy() : VBEmptyValue.Empty));
        }

        var value = AssignedValue(request.Arguments[^1], resolver);
        VBArrayValue? rows = null;
        string[,]? texts = null;
        if (value is VBArrayValue array && GridRows.TryTextsOf(array, session.Environment.Culture, session.Environment.Regional, out texts))
        {
            rows = array.DataCopy();
        }
        else if (value is not VBEmptyValue && !(value is VBObjectValue reference && reference.IsNothing()))
        {
            return RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.InvalidPropertyValue, request.CallSite,
                $"{request.Describe()}: the rows are a two-dimensional array of values that have a text."));
        }

        // kept before the call, so that the Grid_Changed it raises reads the new rows.
        var previous = GridRows.Of(grid);
        GridRows.Keep(grid, rows);
        try
        {
            using (session.Turn.Yield())
            {
                _ = outside.Automation.Invoke(grid, ItemsSourceMember, AutomationInvocation.Let, [texts], [false], session.Environment.Culture);
            }
        }
        catch (AutomationException failure)
        {
            GridRows.Keep(grid, previous);
            return RuntimeSemanticsEvaluationResult.Error(AutomationErrors.ToError(failure, request.CallSite, request.Describe()));
        }

        return RuntimeSemanticsEvaluationResult.Success(VBVoidValue.Void);
    }

    private static bool IsEmptyParamArray(ExternalCallRequest request)
        => MemberParameters.Of(request.Member) is [_, ParamArrayParameterSymbol collected, ..]
            && collected.ResolvedType.CreateValue(new ValueBindingHandle(request.Arguments[1])) is VBArrayValue { Length: 0 };

    // the value assigned: of the declared type of the variable, when the argument is one passed by reference, and out of the Variant that holds it.
    private static VBTypedValue AssignedValue(IRuntimeValue argument, IRuntimeSymbolResolver resolver)
    {
        VBType? referenced = null;
        while (argument is VBRuntimeReference reference && resolver.TryRead(reference, VBVariantType.TypeInfo, out var cell))
        {
            referenced ??= reference.DeclaredType;
            argument = cell.Value;
        }

        var value = (referenced ?? VBVariantType.TypeInfo).CreateValue(new ValueBindingHandle(argument));
        return value is VBVariantValue variant ? variant.TypedValue : value;
    }

    // a control the program added is removed, as Microsoft Forms removes it; one the form's designer declares - by its name, or at its position - is not.
    private RuntimeSemanticsEvaluationResult Remove(ExternalCallRequest request, IRuntimeSymbolResolver resolver)
    {
        if (DesignedNamesOf(request) is not { } designed || request.Arguments.Length < 2
            || !session.ExternalObjects.TryGet(((VBRuntimeValue<VBRuntimeObjectId>)request.Arguments[0]).StoredValue, out _, out var controls))
        {
            return automation.Dispatch(request, resolver);
        }

        try
        {
            var name = VariantOf(request.Arguments[1]) switch
            {
                VBStringValue text => text.Value,
                { } position => outside.Automation.Invoke(
                    outside.Automation.Invoke(controls, "Item", AutomationInvocation.Get, [position.RuntimeValue.BoxedValue], [false], session.Environment.Culture)!,
                    "Name", AutomationInvocation.Get, [], [], session.Environment.Culture) as string,
                _ => null,
            };

            if (name is not null && designed.Contains(name))
            {
                return RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.MethodNotApplicableInThisContext, request.CallSite,
                    $"{request.Describe()}: '{name}' is a control of the form's designer, and only a control the program added can be removed."));
            }
        }
        catch (AutomationException)
        {
            // a position that is no control's is the collection's to say, as it says it when it is asked to remove it.
        }

        return automation.Dispatch(request, resolver);
    }

    // Load, which the reference to its argument has done already for a UserForm, and does now for a Visual Basic 6.0 form; and Unload: QueryClose (vbFormCode),
    // which can cancel it; then Terminate, the form's window, and its default instance, which the next reference makes again (observed in Excel). A Visual
    // Basic 6.0 form's Unload is its own (FormHandlers.Unload).
    private RuntimeSemanticsEvaluationResult LoadOrUnload(ExternalCallRequest request, IRuntimeSymbolResolver resolver, bool unload)
    {
        if (request.Arguments is not [var argument, ..] || FormArgument(argument, resolver) is not { } identity)
        {
            return RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.CantLoadOrUnloadThisObject, request.CallSite,
                $"{request.Describe()}: the object is no form."));
        }

        if (!unload)
        {
            return session.Symbols.TryGetInstance(identity, out var live) && _forms.IsVisualBasic6(live.ClassModule)
                ? Load(identity, live.ClassModule, request)
                : RuntimeSemanticsEvaluationResult.Success(VBVoidValue.Void);
        }

        return Bindings is { } bindings
            ? FormHandlers.Unload(session, bindings, identity, FormHandlers.FormCode)
            : RuntimeSemanticsEvaluationResult.InternalError();
    }

    // Load and Unload of an element of a control array, given the array and the index: its server loads or unloads the element, and raises what VB6 raises.
    // Any object other than a control array of a form's server has no element to load (361).
    private RuntimeSemanticsEvaluationResult LoadOrUnloadElement(ExternalCallRequest request, IRuntimeSymbolResolver resolver, bool unload)
    {
        if (request.Arguments is not [var array, var index] || ObjectArgument(array, resolver) is not { } identity
            || !session.ExternalObjects.TryGet(identity, out var owner, out var handle) || !ReferenceEquals(owner, outside.Automation))
        {
            return RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.CantLoadOrUnloadThisObject, request.CallSite,
                $"{request.Describe()}: the object is not a control array of a form."));
        }

        try
        {
            // the turn is given up, as for any call of the forms' host: an element that is unloaded with the focus loses it, which is an event.
            var element = Dereferenced(index, VBLongType.TypeInfo, resolver).BoxedValue;
            var member = unload ? FormControlArrayMembers.Unload : FormControlArrayMembers.Load;
            return Hosted(element, given =>
                _ = outside.Automation.Invoke(handle, member, AutomationInvocation.Method, [given], [false], session.Environment.Culture));
        }
        catch (AutomationException failure)
        {
            return RuntimeSemanticsEvaluationResult.Error(AutomationErrors.ToError(failure, request.CallSite, request.Describe()));
        }
    }

    // the instance of a form's class the argument is, if it is one.
    private VBRuntimeObjectId? FormArgument(IRuntimeValue argument, IRuntimeSymbolResolver resolver)
        => ObjectArgument(argument, resolver) is { } identity && session.Symbols.TryGetInstance(identity, out var live) && FormObject.IsFormClass(live.ClassModule)
            ? identity
            : null;

    // the object an argument is, if it is one: a Variant argument is the object it holds, and a Variant that holds no object (Missing, for an omitted owner form) is
    // none.
    private static VBRuntimeObjectId? ObjectArgument(IRuntimeValue argument, IRuntimeSymbolResolver resolver)
    {
        argument = Dereferenced(argument, VBObjectType.TypeInfo, resolver);
        if (argument is VBRuntimeVariantValue { WrappedValue: var held })
        {
            if (held is not VBObjectValue)
            {
                return null;
            }

            argument = held.RuntimeValue;
        }

        return VBObjectType.TypeInfo.CreateValue(new ValueBindingHandle(argument)) is VBObjectValue { } value && !value.IsNothing() ? value.Value : null;
    }

    // the value an argument is: the variable's, of the type it is read as, for one passed by reference.
    private static IRuntimeValue Dereferenced(IRuntimeValue argument, VBType type, IRuntimeSymbolResolver resolver)
    {
        while (argument is VBRuntimeReference reference && resolver.TryRead(reference, type, out var cell))
        {
            argument = cell.Value;
        }

        return argument;
    }

    /// <summary>
    /// The error of a <c>New</c> of the form class <paramref name="classModule"/>, made at <paramref name="site"/>, when no form host can create its form: error
    /// 429, which the program can trap, before the object is made or its <c>Initialize</c> runs. <see langword="null"/> for a form a host can create, whose form
    /// is made when the program first needs it, and for a class of no form.
    /// </summary>
    /// <param name="classModule">The class of the object to create.</param>
    /// <param name="site">Where the <c>New</c> is written.</param>
    internal RuntimeSemanticsEvaluationResult? CreationFailure(VBClassModuleSymbol classModule, SourceLocation site)
        => DesignerOf(classModule) is { } designer && !CanBeHosted(designer)
            ? RuntimeSemanticsEvaluationResult.Error(AutomationErrors.ToError(
                new AutomationException(ClassNotRegistered, Exceptions.FormHost_VisualBasic6FormUnavailable_Verbose), site, $"New {classModule.Name}", creating: true))
            : null;

    // a Visual Basic 6.0 form, or an RDForms form, is a class that is not registered (429) where the form host does not host one, as a UserForm is where
    // Microsoft Forms is not: the host of the one is the host of the other.
    private bool CanBeHosted(FormDescriptor designer) => !designer.HasVisualBasic6FormModel || outside.Forms.HostsVisualBasic6Forms;

    // what the designer of a form class's own module declares, by the module's address: a referenced project's module of its name is another module.
    private FormDescriptor? DesignerOf(VBClassModuleSymbol classModule) => forms.GetValueOrDefault(classModule.Uri.AbsoluteUri);

    private FormDescriptor? DesignerOf(VBRuntimeObjectId identity)
        => session.Symbols.TryGetInstance(identity, out var live) ? DesignerOf(live.ClassModule) : null;

    // the form an instance of the form's class is: the one it is bound to, or one created for it now from what the designer declares.
    private object? FormOf(VBRuntimeObjectId identity, string form, FormDescriptor? designer)
    {
        if (session.ExternalObjects.TryGet(identity, out var owner, out var bound) && ReferenceEquals(owner, outside.Automation))
        {
            return bound;
        }

        if (designer is null)
        {
            return null;
        }

        if (!CanBeHosted(designer))
        {
            throw new AutomationException(ClassNotRegistered, Exceptions.FormHost_VisualBasic6FormUnavailable_Verbose);
        }

        // from the first form on, its windows' messages wait while a program runs - what Microsoft Forms posts as it creates this one included.
        SessionForms.Of(session).HoldWhileRunning(session, outside.Forms);

        object created;
        using (session.Turn.Yield())
        {
            // a program run unattended shows no form (Show fails, above), and its host makes the form where no screen is needed to load it.
            // the texts of a Visual Basic 6.0 form's .frx are in the code page its module's file is read in.
            var definition = FormDefinition.Of(form, designer) with
            {
                Unattended = session.RunsUnattended,
                AnsiCodePage = session.Environment.AnsiCodePage,
                Pictures = Pictures is { } pictures && session.Symbols.TryGetInstance(identity, out var live) ? pictures(live.ClassModule.Uri, designer) : [],
            };
            created = outside.Forms.Create(definition);
        }

        session.ExternalObjects.Bind(identity, outside.Automation, created);
        PlatformObjects.Of(session).AdoptForm(identity, created, designer);
        FormEvents.Listen(session, outside.Automation, outside.Forms, identity, created, designer);
        return created;
    }

    // the session's Forms collection, of the standard library's class that has no name in VB6 (IStdFormsClass).
    private RuntimeSemanticsEvaluationResult FormsCollection()
    {
        var collection = _forms.FormsCollection ??= session.Objects.CreateObject();
        if (!session.Symbols.TryGetInstance(collection, out _))
        {
            if (VBProjectSymbol.ResolveQualifiedType(session.Symbols.Resolver, StandardLibrary.LibraryName, "_Forms", StaticSymbol.GlobalUri).Symbol
                is not VBClassModuleSymbol collectionClass)
            {
                return RuntimeSemanticsEvaluationResult.InternalError();
            }

            _ = session.Symbols.CreateInstance(collection, collectionClass);
        }

        return RuntimeSemanticsEvaluationResult.Success(new VBObjectValue(collection));
    }

    private static RuntimeSemanticsEvaluationResult NoFormToHost(ExternalCallRequest request, string form)
        => RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.ApplicationDefinedOrObjectDefinedError, request.CallSite,
            $"{request.Describe()} could not be made: the designer of '{form}' declares no form to host."));

    // Load of a Visual Basic 6.0 form: its form is made and loaded, as by a member of it.
    private RuntimeSemanticsEvaluationResult Load(VBRuntimeObjectId identity, VBClassModuleSymbol form, ExternalCallRequest request)
    {
        try
        {
            return FormOf(identity, form.Name, DesignerOf(form)) is null ? NoFormToHost(request, form.Name) : Loading(identity, request);
        }
        catch (AutomationException failure)
        {
            return RuntimeSemanticsEvaluationResult.Error(AutomationErrors.ToError(failure, request.CallSite, request.Describe(), creating: true));
        }
    }

    // a Visual Basic 6.0 form that is not loaded is loaded by the use of its form: it is one of the loaded forms from now on, and its Form_Load runs inside the use.
    // An error Form_Load leaves unhandled ends the program, whatever handler the code that loaded the form has (measured in VB6); one in Form_Initialize is the
    // caller's (FormHandlers.Handle).
    // A Load that unloads the form fails the use (364), and nothing loads it a second time to finish it (measured in VB6).
    private RuntimeSemanticsEvaluationResult Loading(VBRuntimeObjectId identity, ExternalCallRequest request)
    {
        if (_forms.IsLoaded(identity))
        {
            return RuntimeSemanticsEvaluationResult.Success(VBVoidValue.Void);
        }

        if (Bindings is not { } bindings)
        {
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        _forms.LoadVisualBasic6(session, identity);
        var loaded = FormHandlers.Raise(session, bindings, identity, "Load");
        if (!loaded.IsSuccess)
        {
            return loaded;
        }

        return _forms.IsLoaded(identity)
            ? RuntimeSemanticsEvaluationResult.Success(VBVoidValue.Void)
            : RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.ObjectWasUnloaded, request.CallSite,
                $"{request.Describe()}: the form's Load unloaded it."));
    }

    // Show [Modal] of a Visual Basic 6.0 form: the style converts as CInt does, and only vbModeless (0) and vbModal (1) are styles (5 otherwise, the form loaded).
    // A modal form is waited for until it is hidden or unloaded. While one is, a modeless Show fails (401), and so does a modal Show of a form that is modal
    // already (405); a form shown modeless, or one beneath the modal form, turns modal (measured in VB6). The owner form, when its form is hosted, is given to the
    // host with the form it owns.
    private RuntimeSemanticsEvaluationResult ShowVisualBasic6(object hosted, VBRuntimeObjectId identity, ExternalCallRequest request, IRuntimeSymbolResolver resolver)
    {
        var modal = false;
        if (NumberIn(request, 1, VBIntegerType.TypeInfo, "style") is { } style)
        {
            if (!style.IsSuccess)
            {
                return style;
            }

            switch (ValueConversions.WholeValueOf(style.Result!))
            {
                case 0:
                    break;
                case 1:
                    modal = true;
                    break;
                default:
                    return RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.InvalidProcedureCallOrArgument, request.CallSite,
                        $"{request.Describe()}: the style is vbModeless (0) or vbModal (1)."));
            }
        }

        var displayed = _forms.Modal;
        if (displayed.Count > 0 && !modal)
        {
            return RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.CantShowNonModalFormWhenModalFormIsDisplayed, request.CallSite,
                $"{request.Describe()}: a modal form is displayed."));
        }

        if (modal && displayed.Contains(identity))
        {
            return RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.UnableToShowModalFormWithinThisContext, request.CallSite,
                $"{request.Describe()}: the form is modal already."));
        }

        object? owner = null;
        if (request.Arguments.Length > 2 && FormArgument(request.Arguments[2], resolver) is { } ownerIdentity
            && session.ExternalObjects.TryGet(ownerIdentity, out var server, out var ownerForm) && ReferenceEquals(server, outside.Automation))
        {
            owner = ownerForm;
        }

        if (modal)
        {
            _forms.BeginModal(identity);
        }

        try
        {
            ShowHosted(hosted, modal, owner, request.Cancellation);
        }
        finally
        {
            if (modal)
            {
                _forms.EndModal(identity);
            }
        }

        return RuntimeSemanticsEvaluationResult.Success(VBVoidValue.Void);
    }

    // Hide of a Visual Basic 6.0 form: while a modal form is displayed, only the topmost one can be hidden, which ends its Show (measured in VB6).
    private RuntimeSemanticsEvaluationResult HideVisualBasic6(object hosted, VBRuntimeObjectId identity, ExternalCallRequest request)
    {
        if (_forms.Modal is [.., var topmost] && !topmost.Equals(identity))
        {
            return RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.MustCloseOrHideTopmostModalFormFirst, request.CallSite,
                $"{request.Describe()}: another form is the topmost modal form."));
        }

        return Hosted(() => outside.Forms.Hide(hosted));
    }

    // Move Left[, Top][, Width][, Height] of a UserForm: each argument given is read as a Single, all of them before the window is touched, and the window is
    // then moved and sized once; a side left out stays as it is.
    private RuntimeSemanticsEvaluationResult Move(object hosted, ExternalCallRequest request)
    {
        // Left, Top, Width and Height, which follow the form in the arguments.
        var sides = new float?[4];
        for (var index = 0; index < sides.Length; index++)
        {
            if (NumberIn(request, index + 1, VBSingleType.TypeInfo, "position or size") is { } side)
            {
                if (!side.IsSuccess)
                {
                    return side;
                }

                sides[index] = (float)((VBNumericTypedValue)side.Result!).AsDouble;
            }
        }

        // a negative size refuses the whole call, where an assignment of one is ignored (observed in Excel).
        if (sides[2] < 0 || sides[3] < 0)
        {
            return RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.InvalidProcedureCallOrArgument, request.CallSite,
                $"{request.Describe()}: a width or a height is not negative."));
        }

        return Hosted(() =>
        {
            var bounds = outside.Forms.GetBounds(hosted);
            outside.Forms.SetBounds(hosted, new FormBounds(sides[0] ?? bounds.Left, sides[1] ?? bounds.Top, sides[2] ?? bounds.Width, sides[3] ?? bounds.Height));
        });
    }

    // the properties of a UserForm's object that need no window, by their names in capitals, each as it reads until the program writes it: what the designer
    // says, or else what is read of a form whose designer says nothing. The value's type is the property's. Null for any other name.
    private static VBTypedValue? DesignedValueOf(string name, FormDescriptor? designer) => name switch
    {
        "TAG" => new VBStringValue(designer?.Tag ?? string.Empty),
        "HELPCONTEXTID" => new VBLongValue(designer?.HelpContextID ?? 0),
        "RIGHTTOLEFT" => new VBBooleanValue(false),
        "WHATSTHISBUTTON" => new VBBooleanValue(designer?.WhatsThisButton ?? false),
        "WHATSTHISHELP" => new VBBooleanValue(designer?.WhatsThisHelp ?? false),
        "STARTUPPOSITION" => new VBIntegerValue((short)(designer?.StartUpPosition ?? (int)FormStartUpPosition.CenterOwner)),
        _ => null,
    };

    // StartUpPosition = value of a UserForm: the form host is told, and the value is then kept. A value that is none of 0 to 3 is refused, and the one there was
    // stays (observed in Excel).
    private RuntimeSemanticsEvaluationResult SetStartUpPosition(object hosted, VBRuntimeObjectId identity, ExternalCallRequest request)
    {
        // the value has been let-coerced to the Integer the property is declared with, as Left's to a Single.
        var written = IntegerOf(request.Arguments[^1]);
        if (!Enum.IsDefined((FormStartUpPosition)written))
        {
            return RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.InvalidPropertyValue, request.CallSite,
                $"{request.Describe()}: the start up position is 0 to 3."));
        }

        var told = Hosted((FormStartUpPosition)written, value => outside.Forms.SetStartUpPosition(hosted, value));
        _forms.WrittenTo(identity)["STARTUPPOSITION"] = new VBIntegerValue(written);
        return told;
    }

    // Show [Modal]: modal when it says vbModal, and as the designer's ShowModal says when it says nothing: a UserForm's is True unless its designer says
    // otherwise, and a Visual Basic 6.0 form, or an RDForms form, has none, and is shown modeless (vbModeless). A modal form is waited for, and the
    // program gives its turn up while it does: what the form raises meanwhile is the answer to the call.
    private RuntimeSemanticsEvaluationResult Show(object hosted, ExternalCallRequest request, FormDescriptor? designer)
    {
        var style = NumberIn(request, 1, VBLongType.TypeInfo, "style");
        if (style is { IsSuccess: false } refused)
        {
            return refused;
        }

        var modal = style is { Result: { } given }
            ? ValueConversions.WholeValueOf(given) != 0
            : designer is null || (designer.ShowModal ?? !designer.HasVisualBasic6FormModel);

        ShowHosted(hosted, modal, owner: null, request.Cancellation);
        return RuntimeSemanticsEvaluationResult.Success(VBVoidValue.Void);
    }

    // shows a form, with the turn given up. A modal one is waited for until it is hidden, which the end of the run does (stopped); one the run ended before is
    // not shown. A form that is not on the screen yet as the run ends is missed: it is waited for until the user closes it.
    private void ShowHosted(object hosted, bool modal, object? owner, CancellationToken stopped)
    {
        using (session.Turn.Yield())
        {
            if (modal && stopped.IsCancellationRequested)
            {
                return;
            }

            var isOver = new StrongBox<bool>();
            var hiding = modal ? stopped.UnsafeRegister(_ => HideStopped(hosted, isOver), null) : default;
            try
            {
                outside.Forms.Show(hosted, modal, owner);
            }
            finally
            {
                // not disposed of, which waits for the callback: it is told that there is nothing left to hide.
                _ = hiding.Unregister();
                lock (isOver)
                {
                    isOver.Value = true;
                }
            }
        }
    }

    // hides the form a stopped run shows, unless its Show is over, on a thread of its own: the thread the windows are on can be waiting for a call of a
    // handler, and what ends that call is told of the same cancellation after this. The program is not over before the form is hidden, or its host is ended:
    // the next run can show the same form, which a late Hide must not hide.
    private void HideStopped(object hosted, StrongBox<bool> isOver)
    {
        IDisposable? keeping;
        lock (isOver)
        {
            if (isOver.Value)
            {
                return;
            }

            keeping = (session.Turn as SessionTurn)?.KeepsTheProgram();
        }

        void Hide()
        {
            using (keeping)
            {
                try
                {
                    outside.Forms.Hide(hosted);
                }
                catch (Exception)
                {
                    // the form is gone by now, or its host: nothing is left to hide, and nobody to tell.
                }
            }
        }

        _ = Task.Factory.StartNew(Hide, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    // a call of the form host is a call of a server, made with the turn given up as any other is: the thread the host makes it on can be handling
    // an event of this session, which takes the turn, and a program that held it would wait for that thread while the thread waits for it. What the
    // call is given is read first.
    private T Hosted<T>(Func<T> call)
    {
        using (session.Turn.Yield())
        {
            return call();
        }
    }

    private RuntimeSemanticsEvaluationResult Hosted(Action call) => Hosted(true, _ => call());

    private RuntimeSemanticsEvaluationResult Hosted<TValue>(TValue value, Action<TValue> call)
    {
        using (session.Turn.Yield())
        {
            call(value);
        }

        return RuntimeSemanticsEvaluationResult.Success(VBVoidValue.Void);
    }

    // an argument of a form's method that is a number, let-coerced to the type the method reads it as (MS-VBAL §5.5.1.2): the number, or the error the
    // coercion raises; null for an argument left out.
    private RuntimeSemanticsEvaluationResult? NumberIn(ExternalCallRequest request, int position, VBNumericType type, string wanted)
    {
        if (position >= request.Arguments.Length || VariantOf(request.Arguments[position]) is not { } argument || argument is VBMissingValue)
        {
            return null;
        }

        var number = ValueConversions.ToNumeric(argument, type, session.Environment.Regional);
        return number.IsSuccess
            ? RuntimeSemanticsEvaluationResult.Success(number.Value!)
            : RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(number.Error ?? VBRuntimeErrorId.TypeMismatch, request.CallSite,
                $"{request.Describe()}: a value of type {argument.TypeInfo.Name} is no {wanted}."));
    }

    private static VBTypedValue? VariantOf(IRuntimeValue argument)
        => VBVariantType.TypeInfo.CreateValue(new ValueBindingHandle(argument)) is VBVariantValue { TypedValue: var value } ? value : null;

    // the form object's Left, Top, Width or Height, which are its window's, as a Single.
    private static float Side(FormBounds bounds, string member) => (float)(member.ToUpperInvariant() switch
    {
        "LEFT" => bounds.Left,
        "TOP" => bounds.Top,
        "WIDTH" => bounds.Width,
        _ => bounds.Height,
    });

    private static FormBounds WithSide(FormBounds bounds, string member, float value) => member.ToUpperInvariant() switch
    {
        "LEFT" => bounds with { Left = value },
        "TOP" => bounds with { Top = value },
        "WIDTH" => bounds with { Width = value },
        _ => bounds with { Height = value },
    };

    private static float SingleOf(IRuntimeValue argument)
        => VBSingleType.TypeInfo.CreateValue(new ValueBindingHandle(argument)) is VBSingleValue { Value: var value } ? value : 0;

    private static short IntegerOf(IRuntimeValue argument)
        => VBIntegerType.TypeInfo.CreateValue(new ValueBindingHandle(argument)) is VBIntegerValue { Value: var value } ? value : (short)0;

    private static string StringOf(IRuntimeValue argument)
        => VBStringType.TypeInfo.CreateValue(new ValueBindingHandle(argument)) is VBStringValue { Value: var text } ? text : string.Empty;
}
