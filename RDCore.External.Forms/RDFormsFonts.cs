using RDCore.External.Automation;
using RDCore.Forms.Model;
using RDCore.SDK.Runtime.Stdole;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Runtime;

namespace RDCore.External.Forms.RDForms;

// a font of a form's components as the program has it, a stdole.StdFont: what a component's Font reads, the same object on every read. A change through any
// reference to it changes each component that holds it, and a Set of it to another component's Font shares it, as VB6 does (measured). On a form in the format
// 2026.1, the parts its component doesn't set are its container's, and the font follows them. Used on the UI thread only.
internal sealed class RDFormsFont
{
    private readonly List<(ComponentInstance Component, PropertyDefinition Property)> _holders = [];

    // the component the font was made from, while it holds it: the only holder that can have parts of the font from its container.
    private (ComponentInstance Component, PropertyDefinition Property)? _source;

    public RDFormsFont(StdFontObject font) => Adopt(font);

    // a font of the program's (New StdFont), which is the session's: its members are the session font's (RDFormsFontMembers.Invoke), and the components
    // draw the values it crossed with, and those it holds once it changed (Update).
    private RDFormsFont(SessionObjectReference program, SessionFont values)
    {
        Program = program;
        Font = values.ToStdFont();
    }

    public static RDFormsFont OfProgram(SessionObjectReference program, SessionFont values) => new(program, values);

    public StdFontObject Font { get; private set; } = null!;

    // the program's font this one draws; null for a font of the form's own.
    public SessionObjectReference? Program { get; }

    public bool IsHeld => _holders.Count > 0;

    // the program's font changed: the components draw what it holds now.
    public void Update(SessionFont values)
    {
        Font = values.ToStdFont();
        Draw(FormFontParts.All);
    }

    public void Hold(ComponentInstance component, PropertyDefinition property)
    {
        _holders.Add((component, property));
        SetWhole(component, property);
    }

    // a Set of a font sets every part of it: none is the container's any more.
    public void SetWhole(ComponentInstance component, PropertyDefinition property) => _ = component.TrySet(property, FormFont.FromStdFont(Font));

    // a component the font was made from holds it already: its value is the font's.
    public void HoldAsItIs(ComponentInstance component, PropertyDefinition property)
    {
        _holders.Add((component, property));
        _source = (component, property);
        component.PropertyChanged += OnSourceChanged;
    }

    public void Release(ComponentInstance component, PropertyDefinition property)
    {
        _holders.Remove((component, property));
        if (_source == (component, property))
        {
            component.PropertyChanged -= OnSourceChanged;
            _source = null;
        }
    }

    public void Release(ComponentInstance component)
    {
        foreach (var (held, property) in _holders.Where(holder => ReferenceEquals(holder.Component, component)).ToArray())
        {
            Release(held, property);
        }
    }

    // a member of the font was assigned. A change is drawn already, and a part assigned the value it had is the component's own from now on all the same.
    public void Assigned(string member)
    {
        var part = PartOf(member);
        if (_source is { } source && (source.Component.InheritedParts(source.Property) & part) != 0)
        {
            Draw(part);
        }
    }

    private static FormFontParts PartOf(string member)
        => string.Equals(member, nameof(StdFontObject.Bold), StringComparison.OrdinalIgnoreCase) ? FormFontParts.Weight : Enum.Parse<FormFontParts>(member, ignoreCase: true);

    private void Adopt(StdFontObject font)
    {
        Font = font;
        font.Changed += (_, e) => Draw(PartOf(e.PropertyName));
    }

    // the container of the component gave it other parts: the font has them too, and so has each other component that holds it.
    private void OnSourceChanged(object? sender, ComponentPropertyChangedEventArgs e)
    {
        if (_source is not var (component, property) || !ReferenceEquals(e.Property, property) || component.InheritedParts(property) is FormFontParts.None)
        {
            return;
        }

        if (((FormFont)component.GetBoxed(property)!).TryToStdFont(out var now) is not StdFontFailure.None || FormFont.FromStdFont(now!) == FormFont.FromStdFont(Font))
        {
            return;
        }

        Adopt(now!);
        foreach (var holder in _holders.Where(holder => holder != _source).ToArray())
        {
            SetWhole(holder.Component, holder.Property);
        }
    }

    // what each component that holds the font draws. Where the component has other parts from its container, the one assigned alone is set, with the size it
    // is drawn at in a new name. Reading the size snaps it, which a later name snaps again from (StdFontObject.Size).
    private void Draw(FormFontParts part)
    {
        var drawn = FormFont.FromStdFont(Font);
        foreach (var (component, property) in _holders.ToArray())
        {
            var inherited = component.InheritedParts(property);
            var parts = part.HasFlag(FormFontParts.Name) ? part | (FormFontParts.Size & ~inherited) : part;
            _ = inherited is FormFontParts.None ? component.TrySet(property, drawn) : component.TrySet(property, drawn, parts);
        }
    }
}

// the fonts the Font properties of a form's components hand out: one per component and property, made from the value the component holds when it is first read.
internal sealed class RDFormsFonts
{
    private readonly Dictionary<(ComponentInstance Component, string Property), RDFormsFont> _fonts = [];

    // the program's fonts that the form's components hold, by their identity in the session: one each, which accounts for one crossing of it.
    private readonly Dictionary<string, RDFormsFont> _programs = [];

    public static bool IsFont(PropertyDefinition property) => property.ValueType == typeof(FormFont);

    public RDFormsFont FontOf(ComponentInstance component, PropertyDefinition property)
    {
        var key = (component, property.Name);
        if (!_fonts.TryGetValue(key, out var font))
        {
            // a form's file writes no font a StdFont refuses; one written by hand is refused when it is read, as VB6 refuses it when it is set.
            if (((FormFont)component.GetBoxed(property)!).TryToStdFont(out var made) is not StdFontFailure.None and var failure)
            {
                throw RDFormsFontMembers.Failure(failure);
            }

            font = new RDFormsFont(made!);
            font.HoldAsItIs(component, property);
            _fonts[key] = font;
        }

        return font;
    }

    // Set of a font to a component's Font: the component holds that font, and lets go of its own.
    public void Share(ComponentInstance component, PropertyDefinition property, RDFormsFont font)
    {
        var key = (component, property.Name);
        if (_fonts.TryGetValue(key, out var held))
        {
            if (ReferenceEquals(held, font))
            {
                if (component.InheritedParts(property) is not FormFontParts.None)
                {
                    font.SetWhole(component, property);
                }

                return;
            }

            held.Release(component, property);
            LetGo(held);
        }

        font.Hold(component, property);
        _fonts[key] = font;
    }

    // Set of a font of the program's to a component's Font: the component draws it, with each component of the form that holds it already, and a change
    // through any reference is seen through all of them. Each crossing after the form's first is accounted for at once.
    public void Share(ComponentInstance component, PropertyDefinition property, SessionObjectReference program, SessionFont values)
    {
        if (_programs.TryGetValue(program.SessionObject, out var font))
        {
            program.Host.Release(program.SessionObject, 1);
        }
        else
        {
            font = RDFormsFont.OfProgram(program, values);
            _programs[program.SessionObject] = font;
        }

        Share(component, property, font);
    }

    // a font of the program's changed: the components that hold it draw what it holds now.
    public void Changed(SessionObjectReference changed)
    {
        if (changed.Font is { } values && _programs.TryGetValue(changed.SessionObject, out var font))
        {
            font.Update(values);
        }
    }

    // a component was removed from the form: it holds its fonts no more.
    public void Forget(ComponentInstance removed)
    {
        foreach (var key in _fonts.Keys.Where(key => ReferenceEquals(key.Component, removed)).ToList())
        {
            _ = _fonts.Remove(key, out var font);
            font!.Release(removed);
            LetGo(font);
        }
    }

    // the form is gone: the program's fonts its components held are let go of.
    public void ReleaseAll()
    {
        foreach (var program in _programs.Values.Select(font => font.Program!))
        {
            program.Host.Release(program.SessionObject, 1);
        }

        _programs.Clear();
    }

    // a font of the program's that no component of the form holds any more is let go of: its crossing is accounted for.
    private void LetGo(RDFormsFont font)
    {
        if (font is { Program: { } program, IsHeld: false } && _programs.Remove(program.SessionObject))
        {
            program.Host.Release(program.SessionObject, 1);
        }
    }
}

// the members of a stdole.StdFont that a form's component hands out: its type library's Font interface, with Name its default member. What a StdFontObject refuses
// raises the error MS-VBA raises for it.
internal static class RDFormsFontMembers
{
    private const int UnknownName = unchecked((int)0x80020006);
    private const int BadParameterCount = unchecked((int)0x8002000E);
    private const int VisualBasicError = unchecked((int)0x800A0000);

    // the dispatch identifier of a member called by its name (DISPID_UNKNOWN).
    private const int ByName = -1;

    // VB6's own properties of a control's font, each one a member of the control's Font: FontBold is Font.Bold.
    private static readonly Dictionary<string, string> Shorthands = new(StringComparer.OrdinalIgnoreCase)
    {
        ["FontBold"] = "Bold",
        ["FontItalic"] = "Italic",
        ["FontName"] = "Name",
        ["FontSize"] = "Size",
        ["FontStrikethru"] = "Strikethrough",
        ["FontUnderline"] = "Underline",
    };

    public static bool TryShorthand(string member, out string fontMember) => Shorthands.TryGetValue(member, out fontMember!);

    public static object? Invoke(RDFormsFont handle, string member, AutomationInvocation invocation, object?[] arguments, ILetCoercion coercion)
    {
        var font = handle.Font;
        var name = member is "_Default" or RDFormsArrayMembers.DefaultMember ? "Name" : member;
        var assigns = invocation is AutomationInvocation.Let or AutomationInvocation.Set;
        if (assigns ? arguments.Length != 1 : arguments.Length != 0)
        {
            throw new AutomationException(BadParameterCount, $"Font.{name} takes {(assigns ? "one value" : "no argument")}.");
        }

        // a font of the program's is the session's, which reads and changes it, and tells the form what it holds once it changed (RDFormsFonts.Changed). The
        // member is called for a call of the program's, which waits for it, and a change runs the handlers of the font's FontChanged.
        if (handle.Program is { } program)
        {
            return RDFormsUI.Call(program, name, ByName, invocation, arguments);
        }

        if (!assigns)
        {
            return name.ToUpperInvariant() switch
            {
                "NAME" => font.Name,
                // the type library declares it a Currency.
                "SIZE" => RDFormsValues.CurrencyOf(font.Size),
                "BOLD" => font.Bold,
                "ITALIC" => font.Italic,
                "UNDERLINE" => font.Underline,
                "STRIKETHROUGH" => font.Strikethrough,
                "WEIGHT" => font.Weight,
                "CHARSET" => font.Charset,
                _ => throw new AutomationException(UnknownName, $"Font has no member named {member}."),
            };
        }

        var value = arguments[0];
        var failure = name.ToUpperInvariant() switch
        {
            "NAME" => font.TrySetName(RDFormsValues.TextOf(value, coercion)),
            "SIZE" => font.TrySetSize((decimal)RDFormsValues.Unwrapped(RDFormsValues.LetCoerced(value, VBCurrencyType.TypeInfo, coercion))!),
            "WEIGHT" => font.TrySetWeight(RDFormsValues.IntegerOf(value, coercion)),
            "CHARSET" => font.TrySetCharset(RDFormsValues.IntegerOf(value, coercion)),
            "BOLD" => Assigned(() => font.Bold = Truth(value, coercion)),
            "ITALIC" => Assigned(() => font.Italic = Truth(value, coercion)),
            "UNDERLINE" => Assigned(() => font.Underline = Truth(value, coercion)),
            "STRIKETHROUGH" => Assigned(() => font.Strikethrough = Truth(value, coercion)),
            _ => throw new AutomationException(UnknownName, $"Font has no member named {member}."),
        };

        if (failure is not StdFontFailure.None)
        {
            throw Failure(failure);
        }

        handle.Assigned(name);
        return null;
    }

    public static AutomationException Failure(StdFontFailure failure)
    {
        var error = failure is StdFontFailure.Overflow ? FormError.Overflow : FormError.InvalidPropertyValue;
        return new AutomationException(VisualBasicError | error.Number, error.Description);
    }

    private static bool Truth(object? value, ILetCoercion coercion) => (bool)RDFormsValues.LetCoerced(value, VBBooleanType.TypeInfo, coercion);

    private static StdFontFailure Assigned(Action assign)
    {
        assign();
        return StdFontFailure.None;
    }
}
