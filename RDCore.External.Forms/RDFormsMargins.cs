using RDCore.External.Automation;
using RDCore.Forms.Model;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Runtime;
using System.Globalization;

namespace RDCore.External.Forms.RDForms;

// the handle of the four distances a component's Margin holds, or a panel's Padding: an RDForms.Margin, one to a component and property, so that a program that
// asks for it twice gets the same object. It holds no distance itself: one that the program keeps reads and sets what the component has then.
internal sealed class RDFormsMargin(RDFormsObject owner, PropertyDefinition<ControlMargin> property)
{
    public RDFormsObject Owner { get; } = owner;

    public PropertyDefinition<ControlMargin> Property { get; } = property;

    public override string ToString() => $"{Owner}.{Property.Name}";
}

// the members of an RDForms.Margin: its four distances, and its text, its default member. They run on the UI thread.
internal static class RDFormsMarginMembers
{
    public const string ClassName = "Margin";

    private const int UnknownName = unchecked((int)0x80020006);

    public static object? Invoke(
        RDFormsAutomationServer server, RDFormsMargin target, string member, AutomationInvocation invocation, object?[] arguments, CultureInfo culture)
    {
        var owner = target.Owner;
        RDFormsAutomationServer.Alive(owner);
        var assigns = invocation is AutomationInvocation.Let or AutomationInvocation.Set;
        RDFormsArrayMembers.Takes(target, member, arguments, assigns ? 1 : 0);
        var margin = owner.Component.Get(target.Property);
        var name = member.ToUpperInvariant();
        if (!assigns)
        {
            return name switch
            {
                "LEFT" => margin.Left,
                "TOP" => margin.Top,
                "RIGHT" => margin.Right,
                "BOTTOM" => margin.Bottom,
                "TEXT" or "_DEFAULT" or RDFormsArrayMembers.DefaultMember => margin.ToString(),
                _ => throw NoMember(target, member),
            };
        }

        // the value can be read from an object of the program's, whose code can move the control: the other distances are those the control has after it.
        var value = invocation is AutomationInvocation.Let ? server.ValueOf(owner, arguments[0], culture) : arguments[0];
        double Distance() => DistanceOf(value, server.LetCoercion);
        margin = owner.Component.Get(target.Property);
        Assign(owner, target.Property, name switch
        {
            "LEFT" => margin with { Left = Distance() },
            "TOP" => margin with { Top = Distance() },
            "RIGHT" => margin with { Right = Distance() },
            "BOTTOM" => margin with { Bottom = Distance() },
            "TEXT" or "_DEFAULT" or RDFormsArrayMembers.DefaultMember => Of(value, server.LetCoercion),
            _ => throw NoMember(target, member),
        });
        return null;
    }

    public static void Assign(RDFormsObject owner, PropertyDefinition<ControlMargin> property, ControlMargin margin)
    {
        try
        {
            RunTime.Assign(owner.Component, property, margin, owner.Form.IsVisualBasic);
        }
        catch (FormErrorException exception)
        {
            throw RDFormsAutomationServer.FormFailure(exception.Error);
        }
    }

    // what a program assigns to a whole margin: a text, as a document writes it, whatever the regional settings are, or one number for the four distances.
    public static ControlMargin Of(object? value, ILetCoercion coercion)
    {
        if (value is string text)
        {
            return ControlMargin.TryParse(text, out var margin) ? margin : throw RDFormsAutomationServer.FormFailure(FormError.InvalidPropertyValue);
        }

        var distance = DistanceOf(value, coercion);
        return new ControlMargin(distance, distance, distance, distance);
    }

    private static double DistanceOf(object? value, ILetCoercion coercion) => (double)RDFormsValues.LetCoerced(value, VBDoubleType.TypeInfo, coercion);

    private static AutomationException NoMember(RDFormsMargin target, string member) => new(UnknownName, $"{target} has no member named {member}.");
}
