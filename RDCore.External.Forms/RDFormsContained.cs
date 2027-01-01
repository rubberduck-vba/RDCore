using RDCore.External.Automation;
using RDCore.Forms.Model;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Runtime;

namespace RDCore.External.Forms.RDForms;

// the handle of the Controls of a container on a form: a Frame, a PictureBox, a page or a panel. One to a container, so that a program that asks for it twice gets
// the same object.
internal sealed class RDFormsContained(RDFormsObject owner, ContainerControls held)
{
    // its class in the RDForms library.
    public const string ClassName = "Controls";

    public RDFormsObject Owner { get; } = owner;

    // reads the form at each call.
    public ContainerControls Held { get; } = held;

    public override string ToString() => $"{Owner}.{ClassName}";
}

// the members of a container's Controls: Count, Item (the default member, by index from 0 or by name), Add, Remove, Clear, and the
// enumerator. They run on the UI thread. What the form refuses is the error RDForms says, with its number and its description.
internal static class RDFormsContainedMembers
{
    private const int UnknownName = unchecked((int)0x80020006);
    private const int BadParameterCount = unchecked((int)0x8002000E);

    public static object? Invoke(RDFormsContained target, string member, AutomationInvocation invocation, object?[] arguments, ILetCoercion coercion)
    {
        var (owner, held) = (target.Owner, target.Held);
        var form = owner.Form;
        RDFormsAutomationServer.Alive(owner);
        if (invocation is AutomationInvocation.Let or AutomationInvocation.Set)
        {
            throw new AutomationException(UnknownName, $"{target}.{member} cannot be assigned.");
        }

        try
        {
            switch (member.ToUpperInvariant())
            {
                case "COUNT":
                    RDFormsArrayMembers.Takes(target, member, arguments, 0);
                    return held.Count;

                case "ITEM" or "_DEFAULT" or RDFormsArrayMembers.DefaultMember:
                    RDFormsArrayMembers.Takes(target, member, arguments, 1);
                    // the name of a control array is the array, as in the form's Controls.
                    return Find(held, arguments[0], coercion) is var found && arguments[0] is string && found.Index is not null && form.ArrayOf(found.Name) is { } array
                        ? array
                        : form.HandleOf(found);

                case "_NEWENUM" or RDFormsArrayMembers.EnumerationMember:
                    RDFormsArrayMembers.Takes(target, member, arguments, 0);
                    return new RDFormsControlsEnumerator([.. held.Select(form.HandleOf)]);

                case "ADD":
                    return form.HandleOf(Add(target, arguments, coercion));

                case "REMOVE":
                    RDFormsArrayMembers.Takes(target, member, arguments, 1);
                    Remove(held, arguments[0], coercion);
                    return null;

                case "CLEAR":
                    RDFormsArrayMembers.Takes(target, member, arguments, 0);
                    held.Clear();
                    return null;

                default:
                    throw new AutomationException(UnknownName, $"{target} has no member named {member}.");
            }
        }
        catch (FormErrorException exception)
        {
            throw RDFormsAutomationServer.FormFailure(exception.Error);
        }
    }

    private static ComponentInstance Find(ContainerControls held, object? key, ILetCoercion coercion)
        => key is string name ? held[name] : held[RDFormsArrayMembers.IndexOf(key, coercion)];

    private static void Remove(ContainerControls held, object? key, ILetCoercion coercion)
    {
        if (key is string name)
        {
            held.Remove(name);
        }
        else
        {
            held.Remove(RDFormsArrayMembers.IndexOf(key, coercion));
        }
    }

    // Add(ProgID, [Name], [Visible]), as the library declares it. A control is added hidden, as the form's Controls.Add does, unless the program says otherwise.
    private static ComponentInstance Add(RDFormsContained target, object?[] arguments, ILetCoercion coercion)
    {
        var (progId, name, visible) = (Given(arguments, 0), Given(arguments, 1), Given(arguments, 2));
        if (progId is null || arguments.Length > 3)
        {
            throw new AutomationException(BadParameterCount, $"{target}.Add takes 1 to 3 arguments.");
        }

        // read before the control is there: a value that is refused adds none.
        var isVisible = visible is not null && (bool)RDFormsValues.LetCoerced(visible, VBBooleanType.TypeInfo, coercion);
        var (type, orientation) = RDFormsControlsMembers.ClassOf(RDFormsValues.TextOf(progId, coercion));
        var added = target.Held.Add(type, name is null ? null : RDFormsValues.TextOf(name, coercion));
        if (orientation is { } way)
        {
            added.Set(Properties.Orientation, way);
        }

        if (isVisible && added.Class.Has(Properties.Visible))
        {
            added.Set(Properties.Visible, true);
        }

        return added;
    }

    // an argument given: none past the last one, and none for one left out.
    private static object? Given(object?[] arguments, int index)
        => index < arguments.Length && arguments[index] is not System.Reflection.Missing ? arguments[index] : null;
}
