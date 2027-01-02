using RDCore.External.Automation;
using RDCore.External.Protocol;
using RDCore.Forms.Avalonia.Rendering;
using RDCore.Forms.Libraries;
using RDCore.Forms.Menus;
using RDCore.Forms.Model;
using RDCore.Forms.Porting;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Libraries;
using System.Globalization;

namespace RDCore.External.Forms.RDForms;

/// <summary>
/// The automation server of the RDForms forms a <see cref="RDFormsFormHost"/> hosts: a form and each of its controls are objects of it. An object's properties are
/// those of its RDForms component, and a form's controls are reached by their names. A Visual Basic 6.0 form's code also reaches, by VB's name and values, a
/// member that VB names or values otherwise than the component, such as a ListBox's <c>ListIndex</c> or an Image's <c>Stretch</c>.
/// </summary>
/// <remarks>
/// It creates nothing by name: a form is created by its form host, and its controls with it. Every call on its objects is made on the RDForms UI thread, inline
/// when it comes from that thread already, as the calls an event's handlers make are.
/// </remarks>
public sealed class RDFormsAutomationServer : IAutomationServer
{
    private const int ClassNotRegistered = unchecked((int)0x80040154);
    private const int UnknownName = unchecked((int)0x80020006);
    private const int MemberNotFound = unchecked((int)0x80020003);
    private const int TypeMismatch = unchecked((int)0x80020005);
    private const int BadParameterCount = unchecked((int)0x8002000E);
    private const int NotImplemented = unchecked((int)0x80004001);
    private const int VisualBasicError = unchecked((int)0x800A0000);
    private const int ArgumentNotOptional = VisualBasicError | 449;
    private const int WrongNumberOfArguments = VisualBasicError | 450;
    private const int ParameterNotOptional = unchecked((int)0x8002000F);
    private const string VisualBasicLibrary = "VB";
    private const string RDFormsLibrary = "RDForms";
    private const string PopupMenuMember = "PopupMenu";
    private const string ControlsMember = "Controls";
    private const string NameMember = "Name";
    private const string IndexMember = "Index";
    private const string ContainerMember = "Container";
    private const string ControlClass = "Control";
    private const string CheckBoxClass = "CheckBox";
    private const string ControlsClass = $"{RDFormsLibrary}.Controls";
    private const string FontProperty = "Font";
    private const string StdFontClass = "stdole.StdFont";

    private const string StdPictureClass = "stdole.StdPicture";

    // the classes of stdole's that a picture of the host's own is of, as TypeOf reads them in VB6.
    private static readonly string[] PictureClasses = ["StdPicture", "Picture"];

    // a control's font is a StdFont, and of the interfaces it implements, as TypeOf reads them in VB6.
    private static readonly string[] FontClasses = ["StdFont", "Font", "IFontDisp", "IFont"];

    // the members each class of the VB library declares, RD-VBA's additions included, and of the RDForms library, with the type each one holds.
    private static readonly Lazy<Dictionary<string, Dictionary<string, string?>>> VisualBasicMembers = new(() => MembersOf(RDFormsLibraries.VB));
    private static readonly Lazy<Dictionary<string, Dictionary<string, string?>>> RDFormsMembers = new(() => MembersOf(RDFormsLibrary));

    private static Dictionary<string, Dictionary<string, string?>> MembersOf(string name)
        => RDFormsLibraries.Instance.TryGet(name, out var library)
            ? library.Classes.ToDictionary(declared => declared.Name, declared => declared.Members
                .GroupBy(member => member.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(accessors => accessors.Key, accessors => accessors.FirstOrDefault(member => member.Kind is MemberKind.PropertyGet)?.Type,
                    StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase)
            : [];

    // the numeric type the library declares a property to be, which the model can hold in a wider one: VB's Left is a Single, and the model's a double. None
    // where it is not declared one, such as an enumeration's or a color's.
    private static VBNumericType? DeclaredTypeOf(RDFormsForm form, ComponentInstance component, PropertyDefinition property)
    {
        var declared = form.IsVisualBasic && form.HandleOf(component).VisualBasicClass is { LegacyLibrary: VisualBasicLibrary, LegacyName: var legacy }
            ? VisualBasicMembers.Value.GetValueOrDefault(legacy)
            : RDFormsMembers.Value.GetValueOrDefault(component.Class.ClassName);
        return declared?.GetValueOrDefault(property.Name) switch
        {
            "Byte" => VBByteType.TypeInfo,
            "Integer" => VBIntegerType.TypeInfo,
            "Long" => VBLongType.TypeInfo,
            "Single" => VBSingleType.TypeInfo,
            _ => null,
        };
    }

    // a control's font is also an RDForms.Font: one font object serves as both, as a UserForm control's is a StdFont and an MSForms Font in Excel.
    private static bool? IsFontClass(string library, string className)
        => string.Equals(library, "stdole", StringComparison.OrdinalIgnoreCase)
            ? FontClasses.Contains(className, StringComparer.OrdinalIgnoreCase)
            : string.Equals(library, RDFormsLibrary, StringComparison.OrdinalIgnoreCase)
                ? string.Equals(className, FontProperty, StringComparison.OrdinalIgnoreCase)
                : null;

    private const string DefaultMemberName = "_Default";

    private const string ItemMember = "Item";

    // DISPID_VALUE: the default member of an object of the program's.
    private const int DefaultDispatchId = 0;

    // how many objects deep a default member that returns an object is followed, as the session follows one.
    private const int DeepestDefaultMember = 64;

    private const string NoEnumerator = "The object is no enumerator of RDForms'.";

    private readonly IAutomationServer? _others;
    private readonly Func<RegionalSettings, ILetCoercion> _letCoercionOf;
    private volatile ILetCoercion _letCoercion;
    private volatile RegionalSettings _regional = RegionalSettings.Default;

    /// <summary>
    /// Creates the server of the forms of a process, whose windows are on <paramref name="platform"/>.
    /// </summary>
    /// <param name="platform">
    /// Where the windows are. The process's first form starts the RDForms UI thread on it, once per process: a server of the same process that asks for the other
    /// platform cannot create a form.
    /// </param>
    /// <param name="letCoercionOf">Makes the let-coercion of a program of the regional settings given, which converts what the program gives the objects.</param>
    /// <param name="others">
    /// The server of the objects that are not RDForms', which reads the value of one a program gives a control's property; <see langword="null"/> when there
    /// is none.
    /// </param>
    public RDFormsAutomationServer(RDFormsPlatform platform, Func<RegionalSettings, ILetCoercion> letCoercionOf, IAutomationServer? others = null)
    {
        Platform = platform;
        _others = others;
        _letCoercionOf = letCoercionOf;
        _letCoercion = letCoercionOf(_regional);
    }

    // the regional settings of the program the forms are of (IFormHost.RegionalSettings).
    internal RegionalSettings Regional
    {
        get => _regional;
        set
        {
            _regional = value;
            _letCoercion = _letCoercionOf(value);
        }
    }

    // what converts the values the program gives its forms' objects, by the program's own rules and regional settings.
    internal ILetCoercion LetCoercion => _letCoercion;

    /// <summary>
    /// Where the windows of the forms are.
    /// </summary>
    public RDFormsPlatform Platform { get; }

    /// <summary>
    /// Whether an object is one of this server's: a form, one of its controls, or what one of them hands out, such as a font, a margin or an item of a list.
    /// </summary>
    /// <param name="handle">The handle of the object.</param>
    public bool Owns(object handle) => handle is RDFormsObject or RDFormsControls or RDFormsControlsEnumerator or RDFormsArray or RDFormsFont
        or RDFormsPicture or RDFormsItemObject or RDFormsMargin or RDFormsContained or RDFormsPages;

    /// <inheritdoc/>
    public bool IsAvailable => true;

    /// <inheritdoc/>
    public object CreateObject(string progId) => throw new AutomationException(ClassNotRegistered, $"{progId}: RDForms creates no object by name.");

    /// <inheritdoc/>
    public object? Invoke(object target, string member, AutomationInvocation invocation, object?[] arguments, bool[] byReference, CultureInfo culture)
    {
        if (target is RDFormsControls collection)
        {
            return RDFormsUI.Run(Program, () =>
            {
                Alive(collection.Form.Handle);
                return AssignsAnItem(member, invocation, arguments)
                    ? AssignItem(RDFormsControlsMembers.Invoke(collection, ItemMember, AutomationInvocation.Get, arguments[..1], LetCoercion, culture)!, arguments[1], culture)
                    : RDFormsControlsMembers.Invoke(collection, member, invocation, arguments, LetCoercion, culture);
            });
        }

        if (target is RDFormsArray array)
        {
            return RDFormsUI.Run(Program, () =>
            {
                Alive(array.Form.Handle);
                return AssignsAnItem(member, invocation, arguments)
                    ? AssignItem(RDFormsArrayMembers.Invoke(array, ItemMember, AutomationInvocation.Get, arguments[..1])!, arguments[1], culture)
                    : RDFormsArrayMembers.Invoke(array, member, invocation, arguments);
            });
        }

        if (target is RDFormsItemObject items)
        {
            return RDFormsUI.Run(Program, () => RDFormsItemsMembers.Invoke(this, items, member, invocation, arguments, culture));
        }

        if (target is RDFormsPages pages)
        {
            return RDFormsUI.Run(Program, () => RDFormsPagesMembers.Invoke(pages, member, invocation, arguments, LetCoercion));
        }

        if (target is RDFormsContained contained)
        {
            return RDFormsUI.Run(Program, () => AssignsAnItem(member, invocation, arguments)
                ? AssignItem(RDFormsContainedMembers.Invoke(contained, ItemMember, AutomationInvocation.Get, arguments[..1], LetCoercion)!, arguments[1], culture)
                : RDFormsContainedMembers.Invoke(contained, member, invocation, arguments, LetCoercion));
        }

        if (target is RDFormsMargin margin)
        {
            return RDFormsUI.Run(Program, () => RDFormsMarginMembers.Invoke(this, margin, member, invocation, arguments, culture));
        }

        // a picture is read after its form is gone too, and touches no window: it is answered on this thread.
        if (target is RDFormsPicture picture)
        {
            return picture.Invoke(member, invocation, arguments, LetCoercion);
        }

        // a font is read after its control's form is gone, as VB6 reads it.
        if (target is RDFormsFont font)
        {
            return RDFormsUI.Run(Program, () => RDFormsFontMembers.Invoke(
                font, member, invocation, WithValueOf(null, invocation, arguments, culture), LetCoercion));
        }

        var handle = HandleOf(target);
        return RDFormsUI.Run(Program, () =>
        {
            Alive(handle);
            var component = handle.Component;

            // FontBold and its kin are members of the control's Font.
            if (component.Class.Property(member) is null && RDFormsFontMembers.TryShorthand(member, out var fontMember)
                && component.Class.Property(FontProperty) is { } fontProperty && RDFormsFonts.IsFont(fontProperty))
            {
                return RDFormsFontMembers.Invoke(handle.Form.Fonts.FontOf(component, fontProperty), fontMember, invocation,
                    WithValueOf(handle, invocation, arguments, culture), LetCoercion);
            }

            // on a VB6 form, a name that only RDForms' class has is a control of the form, or nothing: error 438.
            if (handle.Form.IsVisualBasic && IsRDFormsAlone(handle, member))
            {
                var control = Control(handle, member) ?? throw new AutomationException(UnknownName, $"{handle} has no member named {member}.");
                return invocation is AutomationInvocation.Get or AutomationInvocation.Method && arguments.Length == 0
                    ? control
                    : Invoke(control, DefaultMemberName, invocation, arguments, byReference, culture);
            }

            // a control's default member (_Default early bound, DISPID 0 late bound) is the member its class names for it, reached as if the program named it:
            // by VB's name on a VB6 form.
            if (IsDefaultMember(member) && component.Class.DefaultMember is { } named)
            {
                member = handle.Form.IsVisualBasic ? VisualBasicNameOf(handle, named) : named;
            }

            return handle.Form.IsVisualBasic && LegacyMemberOf(handle, member) is { } port
                ? InvokeLegacy(handle, port, member, invocation, arguments, byReference, culture)
                : InvokeMember(handle, member, invocation, arguments, byReference, culture);
        });
    }

    // whether a call assigns a value to an item of a form's or a container's Controls or of a control array without Set (Controls("Text1") = "a"): neither can have another
    // item in its place, so the value goes to the item's own default member (MS-VBAL §5.4.3.8), as Form1.Text1 = "a" does. An item with none refuses it.
    private static bool AssignsAnItem(string member, AutomationInvocation invocation, object?[] arguments)
        => invocation is AutomationInvocation.Let && arguments.Length == 2
            && (IsDefaultMember(member) || string.Equals(member, ItemMember, StringComparison.OrdinalIgnoreCase));

    private object? AssignItem(object item, object? value, CultureInfo culture)
        => Invoke(item, DefaultMemberName, AutomationInvocation.Let, [value], [false], culture);

    // the value of what a program assigns to a text, number or Boolean property, or gives a parameter of one of those types: an object stands for the value of
    // its default member (MS-VBAL §5.5.1.2.13), which the server reads, since it is the one that knows the type; anything else is as it was given. It is called
    // before the first coercion of a value, so that a Property Get of the program's runs once, and its object is let go of once. `assigned` is what the
    // value is for, which the program's code can have destroyed meanwhile; none for a font, which outlives its form.
    internal object? ValueOf(RDFormsObject? assigned, object? given, CultureInfo culture)
    {
        if (given is null or IConvertible)
        {
            return given;
        }

        var value = DefaultValueOf(given, crossed: true, depth: 0, culture);
        if (assigned is not null && !ReferenceEquals(value, given))
        {
            Alive(assigned);
        }

        return value;
    }

    // what has no default member to read here (Nothing, a control array, a form's Controls, an item) is as it was, for the coercion to refuse. An object of the
    // program's that was handed over for this read, which `crossed` says, is let go of once it is read; one a control holds, a PictureBox's Picture, is not.
    // Nor is an object of another server's, given or returned: the program can hold it too, and a Release would take it from the program. The process lets
    // go of one that nothing holds.
    private object? DefaultValueOf(object? value, bool crossed, int depth, CultureInfo culture)
    {
        var program = value as SessionObjectReference;
        var ours = value is RDFormsObject or RDFormsFont or RDFormsPicture or RDFormsMargin;
        if (program is null && !ours && !IsOfOthers(value))
        {
            return value;
        }

        object? read;
        try
        {
            read = depth == DeepestDefaultMember ? throw new AutomationException(VisualBasicError | 28, "Out of stack space")
                : program is not null ? RDFormsUI.Call(program, null, DefaultDispatchId, AutomationInvocation.Get, [])
                : ours ? Invoke(value!, DefaultMemberName, AutomationInvocation.Get, [], [], culture)
                : RDFormsUI.Handle(() => _others!.Invoke(value!, RDFormsArrayMembers.DefaultMember, AutomationInvocation.Get, [], [], culture));
        }
        // no default member, or one that needs an argument (a Collection's Item: 449, or 450): the object has no value. Any other error is the member's own.
        catch (AutomationException exception) when (exception.HResult is UnknownName or MemberNotFound or BadParameterCount
            or ParameterNotOptional or ArgumentNotOptional or WrongNumberOfArguments)
        {
            throw new AutomationException(TypeMismatch, "Type mismatch");
        }
        finally
        {
            if (crossed)
            {
                program?.Host.Release(program.SessionObject, 1);
            }
        }

        return DefaultValueOf(read, crossed: program is not null, depth + 1, culture);
    }

    // whether a value is an object of the other server's. A platform with no servers has none, whatever the value is.
    private bool IsOfOthers(object? value) => RDFormsValues.IsServerObject(value) && !Owns(value!) && _others is { IsAvailable: true };

    // the arguments of a call of a member that takes a text, a number or a Boolean, with the value a Let assigns read (ValueOf). They are copied when it is an
    // object: the caller writes the array it gave back into the variables passed by reference. A Set gives the object itself.
    private object?[] WithValueOf(RDFormsObject? assigned, AutomationInvocation invocation, object?[] arguments, CultureInfo culture)
    {
        if (invocation is not AutomationInvocation.Let || arguments.Length == 0)
        {
            return arguments;
        }

        var value = ValueOf(assigned, arguments[^1], culture);
        return ReferenceEquals(value, arguments[^1]) ? arguments : [.. arguments[..^1], value];
    }

    // what a program assigns to a property that `taken` describes, read when the property takes a text, a number or a Boolean. One that takes a Variant (an
    // item's Value, SelectedValue, ItemsSource), a picture or an object is given the object.
    internal object? AssignedValueOf(RDFormsObject assigned, AutomationInvocation invocation, MethodParameter? taken, object? given, CultureInfo culture)
        => invocation is AutomationInvocation.Let && taken?.TypeName is "String" or "Boolean" or "Single" or "Double" or "Integer" or "Long"
            ? ValueOf(assigned, given, culture)
            : given;

    // a member a program reaches on RDForms' class, and that the component's class of VB does not declare: a ListBox's SelectedIndex and Items, a scroll bar's
    // Orientation. What the server answers for by itself, such as Name, is not of the model's class, and what no program reads, a Timer's Left, is error 393.
    private static bool IsRDFormsAlone(RDFormsObject handle, string member)
        => handle is { VisualBasicClass: { LegacyLibrary: VisualBasicLibrary, LegacyName: var className }, Component.Class: var modelled }
            && (modelled.Method(member) is not null || modelled.Property(member) is { } property && !modelled.IsNotAvailableAtRunTime(property))
            && VisualBasicMembers.Value.TryGetValue(className, out var declared) && !declared.ContainsKey(member);

    // the name VB has for a member the port map renames, a TextBox's Text for RDForms' Value, which an error gives the program; else the model's.
    private static string VisualBasicNameOf(RDFormsObject handle, string member)
        => FormsPortMap.VB6.Members.FirstOrDefault(port => port.IsRenamed
            && string.Equals(port.LegacyClass, handle.VisualBasicClass?.LegacyName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(port.RDFormsName, member, StringComparison.OrdinalIgnoreCase))?.LegacyName ?? member;

    // a member a VB6 form's code knows by another name, or with other values, than the model's, as the port map's row says: a form that is not ported keeps its
    // code. Every other member, a length among them, is the model's own.
    private static MemberPort? LegacyMemberOf(RDFormsObject handle, string member)
        => handle is { VisualBasicClass: { } ported, Component.Class: var modelled }
            ? FormsPortMap.VB6.UnportedMemberOf(modelled, ported.LegacyName, member)
            : null;

    // the model's member the row names, its values converted both ways. The row's name is not looked up again: CheckBox.Value ports to Value. An error that
    // names the member names it as the program wrote it.
    private object? InvokeLegacy(RDFormsObject handle, MemberPort port, string member, AutomationInvocation invocation, object?[] arguments,
        bool[] byReference, CultureInfo culture)
    {
        var assigns = invocation is AutomationInvocation.Let or AutomationInvocation.Set;
        if (assigns && arguments.Length > 0)
        {
            if (port.Value is { } values)
            {
                // a copy: the caller writes the array it gave back into the variables passed by reference.
                arguments = [.. WithValueOf(handle, invocation, arguments, culture)];
                arguments[^1] = port.LegacyClass == CheckBoxClass ? CheckStateOf(values, arguments[^1]) : ModelValueOf(values, arguments[^1]);
            }
            else if (handle.Component.Class.Method(port.RDFormsName) is { Value.TypeName: "Long" })
            {
                arguments = WithValueOf(handle, invocation, arguments, culture);
                RequireInteger(arguments[^1]);
            }
        }

        object? result;
        try
        {
            result = InvokeMember(handle, port.RDFormsName, invocation, arguments, byReference, culture);
        }
        catch (AutomationException exception) when (exception.HResult == (VisualBasicError | FormError.PropertyIsReadOnly(member).Number))
        {
            throw FormFailure(FormError.PropertyIsReadOnly(member));
        }

        return assigns ? result : LegacyResultOf(port.Value, result);
    }

    // VB's member is an Integer where the model's is a Long, as a ListBox's ListIndex is: a number no Integer holds is error 6. What is no number is the model's
    // to refuse.
    private void RequireInteger(object? given)
    {
        try
        {
            _ = RDFormsValues.IntegerOf(given, LetCoercion);
        }
        catch (AutomationException exception)
        {
            if (exception.HResult == RDFormsValues.Overflow)
            {
                throw FormFailure(FormError.Overflow);
            }
        }
    }

    // a CheckBox's Value as VB6 takes it: an Integer first, converted as for any other Integer member, then 0, 1 or 2; any other number, True (-1) among them,
    // is error 380.
    private object? CheckStateOf(ValuePort values, object? given)
    {
        var converted = values.Convert(RDFormsValues.LongOf(given, LetCoercion));
        return converted.IsConvertible ? converted.Value : throw FormFailure(FormError.InvalidPropertyValue);
    }

    // what the model takes for what a program assigns: the row converts the program's value as VB types it, a Boolean or an Integer. A value the row does not
    // convert is given as the program gave it, for the model to take or refuse.
    private object? ModelValueOf(ValuePort values, object? given)
    {
        object? legacy;
        try
        {
            legacy = RDFormsValues.LetCoerced(given, values.Values.Keys.First() is bool ? VBBooleanType.TypeInfo : VBLongType.TypeInfo, LetCoercion);
        }
        catch (AutomationException)
        {
            return given;
        }

        var converted = values.Convert(legacy);
        return converted.IsConvertible ? converted.Value : given;
    }

    // what a program reads for the model's value: VB's value of it, and an Integer where VB's member is one.
    private static object? LegacyResultOf(ValuePort? values, object? result)
    {
        if (values is not null)
        {
            foreach (var (legacy, model) in values.Values)
            {
                if (Equals(model, result))
                {
                    result = legacy;
                    break;
                }
            }
        }

        // a count past an Integer's range stays a Long.
        return result is int number and >= short.MinValue and <= short.MaxValue ? (short)number : result;
    }

    // a member of a form or a control, by the name its model has for it; on the UI thread.
    private object? InvokeMember(RDFormsObject handle, string member, AutomationInvocation invocation, object?[] arguments, bool[] byReference, CultureInfo culture)
    {
        var component = handle.Component;

        // a control assigned a value through its form (Form1.Text1 = "abc") is assigned it through its own default member: the form's control is a property
        // that returns the control, and an object assigned a value gives it to its default member.
        if (invocation is AutomationInvocation.Let && arguments.Length == 1 && component.Class.Property(member) is null && Control(handle, member) is { } assigned)
        {
            return Invoke(assigned, DefaultMemberName, invocation, arguments, byReference, culture);
        }

        // an RDForms form's program renames a control it added, as MSForms lets it; a control of the form's file keeps its name (382).
        if (invocation is AutomationInvocation.Let && arguments.Length == 1 && !handle.Form.IsVisualBasic && component != handle.Form.Model.Root
            && component.Class.Property(member) is null && string.Equals(member, NameMember, StringComparison.OrdinalIgnoreCase))
        {
            var name = ValueOf(handle, arguments[0], culture);
            try
            {
                handle.Form.Model.RenameControl(component, RDFormsValues.TextOf(name, LetCoercion));
                return null;
            }
            catch (FormErrorException exception)
            {
                throw FormFailure(exception.Error);
            }
        }

        // a property the form's window answers, whose value its control holds, or which takes arguments: a ListBox's ListIndex and List(Index). It comes
        // before the model's property of the same name (a ListBox's List), which is the designer's.
        if (component.Class.Method(member) is { IsProperty: true } answered)
        {
            // a control in a container, assigned a value in one late-bound call: o.Controls("Text1") = "a".
            if (AssignsAnItem(ItemMember, invocation, arguments) && ReferenceEquals(answered, Methods.Controls))
            {
                return Invoke(Call(handle, answered, [], culture)!, ItemMember, invocation, arguments, byReference, culture);
            }

            return invocation is AutomationInvocation.Let or AutomationInvocation.Set
                ? AssignThroughWindow(handle, answered, invocation, arguments, culture)
                : Call(handle, answered, arguments, culture);
        }

        if (RDFormsGraphics.TryInvoke(this, handle, member, invocation, arguments, culture, out var drawn))
        {
            return drawn;
        }

        if (component.Class.Property(member) is { } property)
        {
            // the class says which of its properties only a form's file and a designer set (382 on an assignment), and which a program cannot reach at
            // all (393 on a read): the Timer's Left and Top are its class's, not the property's. A VB6 form keeps VB6's rule; an RDForms form's program
            // also sets what either library lets a program set (a TextBox's MultiLine, as MSForms does).
            var readOnly = handle.Form.IsVisualBasic
                ? component.Class.IsReadOnlyAtRunTimeOnAVisualBasic6Form(property)
                : component.Class.IsReadOnlyAtRunTime(property);
            if (invocation is AutomationInvocation.Let or AutomationInvocation.Set && readOnly)
            {
                throw FormFailure(FormError.SetNotSupportedAtRuntime);
            }

            if (invocation is not (AutomationInvocation.Let or AutomationInvocation.Set) && component.Class.IsNotAvailableAtRunTime(property))
            {
                throw FormFailure(FormError.GetNotSupportedAtRuntime);
            }

            return invocation switch
            {
                AutomationInvocation.Let or AutomationInvocation.Set => Assign(handle, property, invocation, arguments, culture),
                _ when arguments.Length == 0 => Read(handle.Form, component, property),
                _ => throw new AutomationException(BadParameterCount, $"{handle}.{member} takes no argument."),
            };
        }

        if (invocation is AutomationInvocation.Get or AutomationInvocation.Method && component.Class.Method(member) is { } method)
        {
            return Call(handle, method, arguments, culture);
        }

        // a control's name is not a property of its class: the file names the control, and Controls.Add names the one it adds.
        if (invocation is AutomationInvocation.Get or AutomationInvocation.Method && arguments.Length == 0
            && string.Equals(member, NameMember, StringComparison.OrdinalIgnoreCase))
        {
            return component.Name;
        }

        // an element's index in its array is not a property of its class either: the file gives it, and Load the one it loads. A control of no array has
        // none (343).
        if (invocation is AutomationInvocation.Get or AutomationInvocation.Method && arguments.Length == 0
            && string.Equals(member, IndexMember, StringComparison.OrdinalIgnoreCase) && component.Class.Property(member) is null)
        {
            return component.Index is { } index ? (short)index : throw FormFailure(FormError.ObjectNotAnArray);
        }

        // a control's container is not a property of its class either: the form, a Frame or a PictureBox, read as its object and placed with Set.
        // A Timer, a menu and a form have none (438), and an assignment without Set is 438 too.
        if (component.Class.HasContainer && component.Class.Property(member) is null
            && string.Equals(member, ContainerMember, StringComparison.OrdinalIgnoreCase))
        {
            if (invocation is AutomationInvocation.Get or AutomationInvocation.Method && arguments.Length == 0)
            {
                return handle.Form.HandleOf(component.Container!);
            }

            if (invocation is AutomationInvocation.Set && arguments.Length == 1)
            {
                PlaceIn(handle, arguments[0]);
                return null;
            }
        }

        // the form's collection of its controls, which a control of its file cannot be named for; given arguments, its default member: Controls(0) is
        // Controls.Item(0).
        if (handle.IsForm && string.Equals(member, ControlsMember, StringComparison.OrdinalIgnoreCase)
            && (invocation is AutomationInvocation.Get or AutomationInvocation.Method || AssignsAnItem(ItemMember, invocation, arguments)))
        {
            return arguments.Length == 0 ? handle.Form.Controls : Invoke(handle.Form.Controls, ItemMember, invocation, arguments, byReference, culture);
        }

        if (invocation is AutomationInvocation.Get or AutomationInvocation.Method && arguments.Length == 0
            && Control(handle, member) is { } control)
        {
            return control;
        }

        // an array, given arguments, is its default member, as a late-bound call reaches an element (f.mnuRecent(2), f.picCell(0)) in one call.
        if (handle.IsForm && (invocation is AutomationInvocation.Get or AutomationInvocation.Method || AssignsAnItem(ItemMember, invocation, arguments))
            && handle.Form.ArrayOf(member) is { } indexed)
        {
            return Invoke(indexed, ItemMember, invocation, arguments, byReference, culture);
        }

        if (invocation is AutomationInvocation.Get or AutomationInvocation.Method && handle.IsForm
            && string.Equals(member, PopupMenuMember, StringComparison.OrdinalIgnoreCase))
        {
            PopupMenu(handle, arguments);
            return null;
        }

        throw new AutomationException(UnknownName, $"{handle} has no member named {member}.");
    }

    // a method runs on the form's window, which checks the arguments as VB6 does and raises what the method raises. An argument left out is none, and one for a
    // typed parameter is let-coerced to its type first, as a typed parameter's argument is before the call. A property the window answers is read the same way,
    // and returns its value.
    private object? Call(RDFormsObject handle, MethodDefinition method, object?[] arguments, CultureInfo culture)
    {
        // a control's items, its pages or the controls in it, given arguments, give them to their default member: o.Items(0), late bound in one call.
        if (method is { IsProperty: true, Parameters.Count: 0 } && arguments.Length > 0 && Call(handle, method, [], culture) is (RDFormsItems or RDFormsContained or RDFormsPages) and var read)
        {
            return Invoke(read, RDFormsArrayMembers.DefaultMember, AutomationInvocation.Get, arguments, new bool[arguments.Length], culture);
        }

        var given = ArgumentsOf(handle, method, arguments, arguments.Length, culture);
        try
        {
            if (ReferenceEquals(handle.Component.Class, ComponentClasses.CommonDialog) && !method.IsProperty)
            {
                return ShowDialog(handle, method, given);
            }

            FormValue result = default;
            void Make() => result = handle.Form.Window.Invoke(handle.Component, method, given, handle.Form.Unit);
            var clears = ReferenceEquals(method, Methods.Clear);
            if ((clears || ReferenceEquals(method, Methods.RemoveItem)) && ItemsOf(handle) is { } items)
            {
                handle.Form.Items.TakeOut(items, clears ? RDFormsItemHandles.All(items)
                    : RDFormsItemHandles.Found(() => items[RDFormsValues.LongOf(Given(arguments, 0), LetCoercion)]), Make);
            }
            else
            {
                Make();
            }

            return RDFormsPictures.IsPicture(method.Value)
                ? handle.Form.Pictures.ItemPictureOf(handle.Component, ItemOf(handle, arguments[0]), result.AsObject() as byte[])
                : RDFormsValues.ToNeutral(result, handle.Form, handle.Component);
        }
        catch (FormErrorException exception)
        {
            throw FormFailure(exception.Error);
        }
    }

    // a CommonDialog's ShowOpen or ShowSave: the system's dialog, over the form's window, which no code closes. The call waits until its user does, and answers
    // whether they chose a file. ShowPrinter shows nothing, and fails.
    private bool ShowDialog(RDFormsObject handle, MethodDefinition method, FormValue?[] given)
    {
        if (handle.Form.IsUnattended && !ReferenceEquals(method, Methods.ShowPrinter))
        {
            throw new AutomationException(ExternalProtocol.NoDialogs, $"{handle}.{method.Name}: nobody is there to answer the dialog.");
        }

        return WhileOthersWait(handle.Form, () => RDFormsUI.WaitFor(handle.Form.ShowCommonDialog(handle.Component, method, given)));
    }

    // Set Control.Container: the form places the control and its window moves it. Nothing, an object other than one of the same form's, and what the form
    // refuses are 425.
    private static void PlaceIn(RDFormsObject handle, object? value)
    {
        if (value is not RDFormsObject container || !ReferenceEquals(container.Form, handle.Form))
        {
            throw FormFailure(FormError.InvalidObjectUse);
        }

        Alive(container);
        try
        {
            handle.Form.Model.SetContainer(handle.Component, container.Component);
        }
        catch (FormErrorException exception)
        {
            throw FormFailure(exception.Error);
        }
    }

    // a property the form's window answers, assigned: its arguments come first, and the value last, let-coerced to the property's type (List(0) = 5 assigns "5").
    private object? AssignThroughWindow(
        RDFormsObject handle, MethodDefinition property, AutomationInvocation invocation, object?[] arguments, CultureInfo culture)
    {
        if (arguments.Length == 0)
        {
            throw new AutomationException(BadParameterCount, $"{handle}.{property.Name} is assigned no value.");
        }

        var given = ArgumentsOf(handle, property, arguments, arguments.Length - 1, culture);

        // the items a list is given replace its own, as a Clear takes them out. A DataGrid has none: the session gives it the texts of its rows (FormCallProvider).
        var replaced = ReferenceEquals(property, Methods.ItemsSource) ? ItemsOf(handle) : null;
        var value = replaced is not null
            ? RDFormsValues.RowsOf(arguments[^1])
            : RDFormsValues.ArgumentOf(AssignedValueOf(handle, invocation, property.Value, arguments[^1], culture), property.Value, LetCoercion);
        try
        {
            void Assign() => handle.Form.Window.Assign(handle.Component, property, given, value);
            if (replaced is not null)
            {
                handle.Form.Items.TakeOut(replaced, RDFormsItemHandles.All(replaced), Assign);
            }
            else
            {
                Assign();
            }

            if (RDFormsPictures.IsPicture(property.Value))
            {
                handle.Form.Pictures.HoldItem(handle.Component, ItemOf(handle, arguments[0]), arguments[^1], value.AsObject() as byte[]);
            }

            return null;
        }
        catch (FormErrorException exception)
        {
            throw FormFailure(exception.Error);
        }
    }

    // the items a control's own members work on; none for a control that has no Items.
    private static ItemCollection? ItemsOf(RDFormsObject handle)
        => handle.Component.Class.Method(Methods.Items.Name) is { } items
            ? handle.Form.Window.Invoke(handle.Component, items, [], handle.Form.Unit).AsObject() as ItemCollection
            : null;

    // the item at the index the program gave a member of the control, which the control has taken, and let-coerced.
    private ComponentItem ItemOf(RDFormsObject handle, object? index)
        => ItemsOf(handle)![RDFormsValues.LongOf(index, LetCoercion)];

    // what a program gives a method of `handle`, as each of its parameters takes it; none for an argument left out. An object given to one that is let-coerced
    // to a type (RDFormsValues.ArgumentOf) is read for its value; an index is not.
    // The last ones, left out, are none: an early-bound call gives each parameter of the class, and RDForms' library declares some that the window has none for,
    // the Layout of a control's Move and the column of a list's List.
    internal FormValue?[] ArgumentsOf(RDFormsObject handle, MethodDefinition method, object?[] arguments, int count, CultureInfo culture)
    {
        while (count > 0 && arguments[count - 1] is System.Reflection.Missing)
        {
            count--;
        }

        var given = new FormValue?[count];
        for (var index = 0; index < count; index++)
        {
            if (arguments[index] is System.Reflection.Missing)
            {
                continue;
            }

            var parameter = index < method.Parameters.Count ? method.Parameters[index] : null;
            var argument = parameter?.TypeName is "String" or "Boolean" or "Single" or "Double" ? ValueOf(handle, arguments[index], culture) : arguments[index];
            given[index] = RDFormsValues.ArgumentOf(argument, parameter, LetCoercion);
        }

        return given;
    }

    // VB's PopupMenu Menu, [Flags], [X], [Y], [BoldCommand]: the form's window pops up the menu's items, and the call waits, as a modal Show does, until the menu
    // closes, after the Click of an item chosen from it. X and Y are in the form's scale, and either one left out is the pointer's. Of Flags, 4 centers the menu
    // on the point and 8 puts its right edge there; the mouse button flag (2) is accepted and changes nothing. A form that is not shown has no menu host, and pops up nothing.
    private void PopupMenu(RDFormsObject handle, object?[] arguments)
    {
        if (arguments.Length is 0 or > 5)
        {
            throw new AutomationException(BadParameterCount, $"{handle}.{PopupMenuMember} takes a menu, and up to four arguments after it.");
        }

        var menu = MenuOf(handle, arguments[0]) ?? throw NotAMenu(handle);
        var flags = Given(arguments, 1) is { } flag ? RDFormsValues.LongOf(flag, LetCoercion) : 0;
        double? x = Given(arguments, 2) is { } left ? RDFormsValues.SingleOf(left, LetCoercion) : null;
        double? y = Given(arguments, 3) is { } top ? RDFormsValues.SingleOf(top, LetCoercion) : null;
        var bold = Given(arguments, 4) is { } boldCommand ? MenuOf(handle, boldCommand) ?? throw NotAMenu(handle) : null;
        var alignment = (flags & 8) != 0 ? PopupMenuAlignment.Right : (flags & 4) != 0 ? PopupMenuAlignment.Center : PopupMenuAlignment.Left;

        if (MenuHosts.Of(handle.Form.Model.Root) is not { } host)
        {
            return;
        }

        // what the menu raised as it closed fails the call.
        RDFormsUI.WaitFor(host.PopupMenu(menu, x, y, alignment, bold));
    }

    // an argument given: none past the last one, and none for one left out.
    private static object? Given(object?[] arguments, int index)
        => index < arguments.Length && arguments[index] is not System.Reflection.Missing ? arguments[index] : null;

    // the item a menu of the form's own is; null for any other value.
    private static FormMenuItem? MenuOf(RDFormsObject form, object? value)
        => value is RDFormsObject { IsForm: false } menu && ReferenceEquals(menu.Form, form.Form) && menu.Component.Class == ComponentClasses.Menu
            ? FormMenuItem.Of(menu.Component)
            : null;

    private static AutomationException NotAMenu(RDFormsObject handle)
        => new(VisualBasicError | 5, $"{handle}.{PopupMenuMember}: the argument is not a menu of the form.");

    // a control of the form, by its name: a control that is an element of an array is reached through the array, which its name alone names.
    private static object? Control(RDFormsObject handle, string name)
        => !handle.IsForm ? null
            : handle.Form.Model.Find(name) is { } control && !ReferenceEquals(control, handle.Component) ? handle.Form.HandleOf(control)
            : handle.Form.ArrayOf(name);

    // the model holds a component's position and size in pixels: the program reads and writes them in its form's unit.
    private static object? Read(RDFormsForm form, ComponentInstance component, PropertyDefinition property)
    {
        // a font of the program's that the component holds is the program's object again: `Label1.Font Is f`.
        if (RDFormsFonts.IsFont(property))
        {
            var font = form.Fonts.FontOf(component, property);
            return font.Program ?? (object)font;
        }

        if (property is PropertyDefinition<ControlMargin> margin)
        {
            return form.HandleOf(component).MarginOf(margin);
        }

        var stored = component.GetBoxed(property);
        // a picture property that holds none reads an empty picture on a VB6 form, as in VB6, and Nothing on an RDForms form.
        if (RDFormsPictures.IsPicture(property))
        {
            return form.Pictures.PictureOf(component, property, stored as byte[], hasEmpty: form.IsVisualBasic);
        }

        if (CodeUnits.IsExtent(property))
        {
            // a form's own are its whole window's, and the model holds the inside's.
            stored = ReferenceEquals(component, form.Model.Root)
                ? form.Window.ExtentOf((PropertyDefinition<double>)property, form.Unit)
                : CodeUnits.ToCode(component, property, (double)stored!, form.Unit);
        }

        // a property that takes Null (a CheckBox's or a ToggleButton's Value) holds it as no value, and no value is Empty to a program.
        if (stored is null && Nullable.GetUnderlyingType(property.ValueType) is not null)
        {
            return DBNull.Value;
        }

        // a length is the Single the library declares it, which the model holds in a double.
        if (stored is double number && DeclaredTypeOf(form, component, property) is VBSingleType)
        {
            return (float)number;
        }

        return RDFormsValues.TryToNeutral(stored, out var value)
            ? value
            : throw new AutomationException(NotImplemented, $"{component}.{property.Name}: a value of type {property.ValueType.Name} cannot be given to a program.");
    }

    private object? Assign(RDFormsObject handle, PropertyDefinition property, AutomationInvocation invocation, object?[] arguments, CultureInfo culture)
    {
        var (form, component) = (handle.Form, handle.Component);
        if (arguments.Length != 1)
        {
            throw new AutomationException(BadParameterCount, $"{component}.{property.Name} takes no argument.");
        }

        if (RDFormsFonts.IsFont(property))
        {
            AssignFont(form, component, property, arguments[0]);
            return null;
        }

        if (RDFormsPictures.IsPicture(property))
        {
            try
            {
                form.Pictures.Assign(component, property, arguments[0], bytes => RunTime.Assign(component, property, bytes, form.IsVisualBasic));
            }
            catch (FormErrorException exception)
            {
                throw FormFailure(exception.Error);
            }

            return null;
        }

        if (property is PropertyDefinition<ControlMargin> margin)
        {
            RDFormsMarginMembers.Assign(handle, margin, RDFormsMarginMembers.Of(WithValueOf(handle, invocation, arguments, culture)[0], LetCoercion));
            return null;
        }

        var value = RDFormsValues.ModelValueOf(WithValueOf(handle, invocation, arguments, culture)[0], property.ValueType,
            DeclaredTypeOf(form, component, property), LetCoercion);
        // RDForms' rules for a running program's assignment decide it, a VB6 form's or an RDForms form's: what is refused, and what is dropped, such as a
        // transparent Label's BackColor. A form's own position and size are its whole window's, which moves or is sized.
        try
        {
            if (CodeUnits.IsExtent(property))
            {
                if (ReferenceEquals(component, form.Model.Root))
                {
                    form.Window.SetExtent((PropertyDefinition<double>)property, (double)value!, form.Unit);
                    return null;
                }

                value = CodeUnits.FromCode(component, property, (double)value!, form.Unit);
            }

            RunTime.Assign(component, property, value, form.IsVisualBasic);
        }
        catch (FormErrorException exception)
        {
            throw FormFailure(exception.Error);
        }

        return null;
    }

    // Set of a font shares it: the control draws it, and a change through any reference is the control's (measured in VB6). A font of the program's
    // (New StdFont) is the session's, which the control holds and reads back, and whose values it draws. Nothing is 380, and the font stays. A String or a
    // number, which a Let of a font gives as its default member, sets the font's name.
    private void AssignFont(RDFormsForm form, ComponentInstance component, PropertyDefinition property, object? value)
    {
        switch (value)
        {
            case RDFormsFont font:
                form.Fonts.Share(component, property, font);
                return;

            case SessionObjectReference { Font: { } values } program:
                form.Fonts.Share(component, property, program, values);
                return;

            case var none when none is null || RDFormsValues.IsNothing(none):
                throw FormFailure(FormError.InvalidPropertyValue);

            case string or bool or byte or short or int or long or float or double or decimal or DateTime:
                _ = RDFormsFontMembers.Invoke(form.Fonts.FontOf(component, property), NameMember, AutomationInvocation.Let, [value], LetCoercion);
                return;

            default:
                throw new AutomationException(NotImplemented, $"{component}.{property.Name}: only a font can be given to it.");
        }
    }

    /// <inheritdoc/>
    public string? ClassNameOf(object target)
        // a control array, and the Controls of a VB6 form, are not of a library's class: a late-bound Object.
        => target is RDFormsFont ? StdFontClass
            : target is RDFormsPicture ? StdPictureClass
            : OwnClassOf(target) is { } own ? $"{RDFormsLibrary}.{own}"
            : target is RDFormsControls controls ? controls.Form.IsVisualBasic ? null : ControlsClass
            : target is RDFormsArray ? null
            : HandleOf(target) is { Form.IsVisualBasic: true, VisualBasicClass: { } ported }
                ? $"{ported.LegacyLibrary}.{ported.LegacyName}"
                : HandleOf(target).Component.Class.TypeName;

    // the class of the RDForms library that an object a control hands out is of, whatever its form; none for any other object.
    private static string? OwnClassOf(object target) => target switch
    {
        RDFormsItemObject items => items.ClassName,
        RDFormsContained => RDFormsContained.ClassName,
        RDFormsPages => RDFormsPages.ClassName,
        RDFormsMargin => RDFormsMarginMembers.ClassName,
        _ => null,
    };

    /// <inheritdoc/>
    public bool IsFormHostObject(object target) => Owns(target);

    /// <inheritdoc/>
    public SessionPicture? PictureOf(object target) => (target as RDFormsPicture)?.Content;

    /// <inheritdoc/>
    // a VB6 form's components are of VB's classes, and an RDForms form's of RDForms'.
    public bool? IsInstanceOf(object target, string library, string className)
    {
        if (target is RDFormsFont)
        {
            return IsFontClass(library, className);
        }

        if (target is RDFormsPicture)
        {
            return string.Equals(library, "stdole", StringComparison.OrdinalIgnoreCase)
                ? PictureClasses.Contains(className, StringComparer.OrdinalIgnoreCase)
                : null;
        }

        // what is not a component, a collection or an item of one, is of the class it names.
        if (target is RDFormsControls or RDFormsArray || OwnClassOf(target) is not null)
        {
            return ClassNameOf(target) is { } named && string.Equals(library, RDFormsLibrary, StringComparison.OrdinalIgnoreCase)
                ? string.Equals(named, $"{RDFormsLibrary}.{className}", StringComparison.OrdinalIgnoreCase)
                : null;
        }

        var handle = HandleOf(target);
        var typeName = handle.Component.Class.TypeName;
        if (handle.Form.IsVisualBasic)
        {
            // a common control's class is of a library of its own (MSComctlLib.ProgressBar), and of each version of it that ports to the component's class.
            if (!string.Equals(library, VisualBasicLibrary, StringComparison.OrdinalIgnoreCase))
            {
                return FormsPortMap.VB6.TypeOf($"{library}.{className}") is { } common
                    ? string.Equals(common.RDFormsName, typeName, StringComparison.OrdinalIgnoreCase)
                    : null;
            }

            // VB's Control is the class of every control of a form, a menu included, and not of the form itself (measured in VB6).
            return string.Equals(className, ControlClass, StringComparison.OrdinalIgnoreCase)
                ? !handle.IsForm
                : handle.VisualBasicClass is { LegacyLibrary: VisualBasicLibrary } ported
                    && string.Equals(ported.LegacyName, className, StringComparison.OrdinalIgnoreCase);
        }

        // RDForms' Control is VB's: every control of a form, a menu and a page included, and not the form itself.
        return string.Equals(library, RDFormsLibrary, StringComparison.OrdinalIgnoreCase)
            ? string.Equals(className, ControlClass, StringComparison.OrdinalIgnoreCase)
                ? !handle.IsForm
                : string.Equals(typeName, $"{RDFormsLibrary}.{className}", StringComparison.OrdinalIgnoreCase)
            : null;
    }

    /// <inheritdoc/>
    public bool MoveNext(object enumerator, out object? current)
        => enumerator is RDFormsControlsEnumerator controls
            ? controls.MoveNext(out current)
            : throw new AutomationException(NotImplemented, NoEnumerator);

    /// <inheritdoc/>
    public void Reset(object enumerator)
    {
        if (enumerator is not RDFormsControlsEnumerator controls)
        {
            throw new AutomationException(NotImplemented, NoEnumerator);
        }

        controls.Reset();
    }

    /// <inheritdoc/>
    public void Advise(object source, IAutomationEventSink sink)
    {
        // an array raises the events of its elements, each with the element's index first.
        if (source is RDFormsArray array)
        {
            RDFormsUI.Run(Program, () => array.Form.Advise(array, sink));
            return;
        }

        var handle = source is RDFormsControls or RDFormsPicture || OwnClassOf(source) is not null
            ? throw new AutomationException(NotImplemented, "A Controls collection, the items, the pages or the margin of a control, and a picture raise no events.")
            : HandleOf(source);
        RDFormsUI.Run(Program, () => handle.Form.Advise(handle.Component, sink));
    }

    /// <inheritdoc/>
    public void Unadvise(object source)
    {
        if (source is RDFormsArray array)
        {
            RDFormsUI.Run(Program, () => array.Form.Unadvise(array));
            return;
        }

        if (source is RDFormsControls or RDFormsPicture || OwnClassOf(source) is not null)
        {
            return;
        }

        var handle = HandleOf(source);
        RDFormsUI.Run(Program, () => handle.Form.Unadvise(handle.Component));
    }

    /// <inheritdoc/>
    public void Release(object handle)
    {
        // a form is destroyed when it is let go of, as a UserForm of the platform's own server is; a control is the form's, and goes with it.
        if (handle is RDFormsObject { IsForm: true } form)
        {
            Destroy(form.Form);
        }
        else if (handle is RDFormsItem item)
        {
            item.Form.Items.Release(item);
        }
    }

    // a font of the program's changed: each form whose components hold it draws it again. A process with no RDForms window holds none.
    /// <inheritdoc/>
    public void SessionObjectChanged(SessionObjectReference changed)
    {
        if (changed.Font is null || !RDFormsUI.IsStarted)
        {
            return;
        }

        RDFormsUI.Run(Program, () =>
        {
            foreach (var form in Forms)
            {
                form.Fonts.Changed(changed);
            }
        });
    }

    // the forms that are not destroyed, which a modal one keeps from being used. Touched on the UI thread only.
    internal List<RDFormsForm> Forms { get; } = [];

    // makes a call that waits for a dialog over one of the forms, or over none, with the others disabled; on the UI thread.
    internal T WhileOthersWait<T>(RDFormsForm? over, Func<T> wait)
    {
        var waiting = Forms.Where(form => !form.IsDestroyed && form.Window.IsEnabled && !ReferenceEquals(form, over)).ToList();
        foreach (var form in waiting)
        {
            form.Window.IsEnabled = false;
        }

        try
        {
            return wait();
        }
        finally
        {
            foreach (var form in waiting.Where(form => !form.IsDestroyed))
            {
                form.Window.IsEnabled = true;
            }
        }
    }

    // the program the forms are of, as RDForms sees it: its windows share one active form, which another program's window taking the activation leaves alone,
    // and the calls the UI thread makes for it are the ones its forms' events answer (RDFormsUI.IsInCallOf).
    internal RDFormsProgram Program { get; } = new();

    internal void Destroy(RDFormsForm form) => RDFormsUI.Run(Program, () =>
    {
        form.Destroy();
        _ = Forms.Remove(form);
        RDFormsUI.FinishClosing();
    });

    internal static RDFormsObject HandleOf(object target)
        => target as RDFormsObject ?? throw new AutomationException(unchecked((int)0x80020005), "The object is not one of RDForms.");

    internal static void Alive(RDFormsObject handle)
    {
        if (handle.Form.IsDestroyed)
        {
            throw Destroyed(handle);
        }

        // a control Controls.Remove took out of the form, or one a control it took out held: any use of it is 735, whatever still holds its object.
        if (!handle.IsForm && !IsPlaced(handle))
        {
            throw FormFailure(FormError.ControlRemoved);
        }
    }

    internal static AutomationException Destroyed(RDFormsObject handle) => new(unchecked((int)0x80010108), $"{handle}: its form was destroyed.");

    // what a form raises, as the program's Err has it.
    internal static AutomationException FormFailure(FormError error) => new(VisualBasicError | error.Number, error.Description);

    private static bool IsDefaultMember(string member)
        => string.Equals(member, DefaultMemberName, StringComparison.OrdinalIgnoreCase) || string.Equals(member, RDFormsArrayMembers.DefaultMember, StringComparison.Ordinal);

    // whether a control is in its form: its containers lead to the form's root.
    internal static bool IsPlaced(RDFormsObject handle)
    {
        var component = handle.Component;
        while (component.Container is { } container)
        {
            component = container;
        }

        return ReferenceEquals(component, handle.Form.Model.Root);
    }
}
