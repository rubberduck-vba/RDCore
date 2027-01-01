using RDCore.External.Automation;
using RDCore.Forms.Model;
using RDCore.Forms.Porting;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Runtime;
using System.Globalization;

namespace RDCore.External.Forms.RDForms;

// the handle of a form's Controls collection: one to a form, so that a program that asks for it twice gets the same object.
internal sealed class RDFormsControls(RDFormsForm form)
{
    public RDFormsForm Form { get; } = form;

    public override string ToString() => $"{Form.Model.Name}.Controls";
}

// the handle of an enumerator of a form's Controls collection, of a control array or of a collection of items: what it held when the enumerator was made, in its
// order, as handles or as what each one's handle is made of when the loop comes to it.
internal sealed class RDFormsControlsEnumerator(IReadOnlyList<object> members, Func<object, object>? handleOf = null)
{
    private int _next;

    public bool MoveNext(out object? current)
    {
        if (_next < members.Count)
        {
            var member = members[_next++];
            current = handleOf?.Invoke(member) ?? member;
            return true;
        }

        current = null;
        return false;
    }

    public void Reset() => _next = 0;
}

// the members of a form's Controls collection, as VB6 has them: Count, Item (its default member, by index from 0 or by name), Add, Remove, and its enumerator. They
// run on the UI thread. What the form refuses (a name taken, a control of the file removed) is the error VB6 raises, with its number and its description.
internal static class RDFormsControlsMembers
{
    private const int UnknownName = unchecked((int)0x80020006);
    private const int BadParameterCount = unchecked((int)0x8002000E);
    private const int BadIndex = unchecked((int)0x8002000B);
    private const int VisualBasicError = unchecked((int)0x800A0000);
    private const int TypeMismatch = VisualBasicError | 13;

    // the RDForms class of each class of the VB library, by its VB6 ProgID (VB.Menu). A Controls.Add literal names a control's ProgID only: VB6 refuses a
    // menu or a form as no control type (720), and the model raises that error once it is given the menu's or the form's RDForms class.
    private static readonly Dictionary<string, string> VisualBasicClasses = FormsPortMap.VB6.Types
        .Where(type => type.Kind == TypePortKind.Class)
        .GroupBy(type => $"{type.LegacyLibrary}.{type.LegacyName}", StringComparer.OrdinalIgnoreCase)
        .ToDictionary(group => group.Key, group => group.First().RDFormsName, StringComparer.OrdinalIgnoreCase);

    public static object? Invoke(RDFormsControls collection, string member, AutomationInvocation invocation, object?[] arguments, ILetCoercion coercion)
    {
        if (invocation is AutomationInvocation.Let or AutomationInvocation.Set)
        {
            throw new AutomationException(UnknownName, $"{collection}.{member} cannot be assigned.");
        }

        var form = collection.Form;
        try
        {
            switch (member.ToUpperInvariant())
            {
                case "COUNT":
                    Takes(collection, member, arguments, 0, 0);
                    return form.Model.Controls.Count;

                case "ITEM" or RDFormsArrayMembers.DefaultMember:
                    Takes(collection, member, arguments, 1, 1);
                    // the name of a control array is the array, as Form1.Command2 is, not its first element: an object with no Name (438), as in VB6.
                    return arguments[0] is string arrayName && form.ArrayOf(arrayName) is { } array
                        ? array
                        : form.HandleOf(ItemOf(form, arguments[0], coercion));

                case "ADD":
                    Takes(collection, member, arguments, 2, 3);
                    var progId = RDFormsValues.TextOf(arguments[0], coercion);
                    var name = RDFormsValues.TextOf(arguments[1], coercion);
                    var container = arguments.Length == 3 && arguments[2] is not System.Reflection.Missing ? ContainerOf(form, arguments[2]) : null;
                    var (type, orientation) = ClassOf(progId);
                    var added = form.Model.AddControl(type, name, container);
                    if (orientation is { } way)
                    {
                        added.Set(Properties.Orientation, way);
                    }

                    return form.HandleOf(added);

                case "REMOVE":
                    Takes(collection, member, arguments, 1, 1);
                    if (arguments[0] is string removed)
                    {
                        form.Model.RemoveControl(removed);
                    }
                    else
                    {
                        form.Model.RemoveControl(Find(form, arguments[0], coercion));
                    }

                    return null;

                case RDFormsArrayMembers.EnumerationMember:
                    Takes(collection, member, arguments, 0, 0);
                    return new RDFormsControlsEnumerator([.. form.Model.Controls.Select(form.HandleOf)]);

                default:
                    throw new AutomationException(UnknownName, $"{collection} has no member named {member}.");
            }
        }
        catch (FormErrorException exception)
        {
            throw new AutomationException(VisualBasicError | exception.Error.Number, exception.Error.Description);
        }
    }

    // the RDForms class of a ProgID that Add is given. A Visual Basic 6.0 form's code names the control's class by its VB6 ProgID (VB.Label): the RDForms class it
    // ports to (RDForms.Label). A ProgID the map has no class for is the model's to refuse (711). VB's two scroll bars are one class of RDForms: the ProgID says
    // which way the bar goes.
    public static (string Type, ControlOrientation? Orientation) ClassOf(string progId)
        => (FormsPortMap.VB6.ProgIdOf(progId) ?? VisualBasicClasses.GetValueOrDefault(progId) ?? progId, FormsPortMap.VB6.TypeOf(progId)?.Orientation);

    private static void Takes(RDFormsControls collection, string member, object?[] arguments, int fewest, int most)
    {
        var given = arguments.Length;
        while (given > fewest && arguments[given - 1] is System.Reflection.Missing)
        {
            given--;
        }

        if (given < fewest || arguments.Length > most || arguments.Take(fewest).Any(argument => argument is System.Reflection.Missing))
        {
            throw new AutomationException(BadParameterCount, $"{collection}.{member} takes {(fewest == most ? $"{fewest}" : $"{fewest} to {most}")} argument(s).");
        }
    }

    // a control of the collection as Item reaches it, as VB6 does: by its name, else by its position, which a String that reads as a number is too. A position
    // the collection does not hold is 9, Subscript out of range, where a name it does not hold is 730.
    private static ComponentInstance ItemOf(RDFormsForm form, object? key, ILetCoercion coercion)
    {
        if (key is string name && coercion.LetCoerce(name, VBDoubleType.TypeInfo, out var number) == 0
            && !form.Model.Controls.Any(control => string.Equals(control.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            key = number;
        }

        try
        {
            return Find(form, key, coercion);
        }
        catch (FormErrorException) when (key is not (string or RDFormsObject))
        {
            throw new AutomationException(BadIndex, $"{form.Controls}: there is no control at {key}.");
        }
    }

    // a control of the collection: by its name, without regard to case, or by its index from 0; a control object is the one it is, when it is the form's. One the
    // collection does not hold is 730, Control not found.
    private static ComponentInstance Find(RDFormsForm form, object? key, ILetCoercion coercion)
    {
        var controls = form.Model.Controls;
        switch (key)
        {
            case string name:
                return controls.FirstOrDefault(control => string.Equals(control.Name, name, StringComparison.OrdinalIgnoreCase))
                    ?? throw new FormErrorException(FormError.ControlNotFound(name));

            case RDFormsObject { IsForm: false } control when ReferenceEquals(control.Form, form):
                return control.Component;

            case RDFormsObject:
                throw new AutomationException(TypeMismatch, "Type mismatch");

            default:
                var index = RDFormsValues.LongOf(key, coercion);
                return index >= 0 && index < controls.Count
                    ? controls[index]
                    : throw new FormErrorException(FormError.ControlNotFound(index.ToString(CultureInfo.InvariantCulture)));
        }
    }

    // the container Add is given: a control of the same form. Anything else is not a container for it.
    private static ComponentInstance ContainerOf(RDFormsForm form, object? container)
        => container is RDFormsObject handle && ReferenceEquals(handle.Form, form) && (handle.IsForm || RDFormsAutomationServer.IsPlaced(handle))
            ? handle.Component
            : throw new AutomationException(TypeMismatch, "Type mismatch");
}
