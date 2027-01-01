using RDCore.External.Automation;
using RDCore.Forms.Model;
using RDCore.SDK.Runtime;

namespace RDCore.External.Forms.RDForms;

// the handle of a MultiPage's Pages: one to a MultiPage, so that a program that asks for it twice gets the same object. A page is a control of the form, whose
// handle is the form's to give, and not an item that the MultiPage holds as data, as a TabStrip's tabs are (RDFormsItems).
internal sealed class RDFormsPages(RDFormsObject owner, Pages pages)
{
    // its class in the RDForms library.
    public const string ClassName = "Pages";

    public RDFormsObject Owner { get; } = owner;

    // reads the form at each call.
    public Pages Pages { get; } = pages;

    public override string ToString() => $"{Owner}.{ClassName}";
}

// the members of a MultiPage's Pages: Count, Item (the default member, by index from 0 or by name), Add, Remove, Clear, and the enumerator. They
// run on the UI thread. What the form refuses is the error RDForms says, with its number and its description: 5 for an index no page has, 730 for a name.
internal static class RDFormsPagesMembers
{
    private const int UnknownName = unchecked((int)0x80020006);
    private const int BadParameterCount = unchecked((int)0x8002000E);

    public static object? Invoke(RDFormsPages target, string member, AutomationInvocation invocation, object?[] arguments, ILetCoercion coercion)
    {
        var (form, pages) = (target.Owner.Form, target.Pages);
        RDFormsAutomationServer.Alive(target.Owner);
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
                    return pages.Count;

                case "ITEM" or "_DEFAULT" or RDFormsArrayMembers.DefaultMember:
                    RDFormsArrayMembers.Takes(target, member, arguments, 1);
                    return form.HandleOf(arguments[0] is string name ? pages[name] : pages[RDFormsArrayMembers.IndexOf(arguments[0], coercion)]);

                // the pages there are when For Each starts.
                case "ENUM" or "_NEWENUM" or RDFormsArrayMembers.EnumerationMember:
                    RDFormsArrayMembers.Takes(target, member, arguments, 0);
                    return new RDFormsControlsEnumerator([.. pages.Select(form.HandleOf)]);

                case "ADD":
                    return form.HandleOf(Add(target, arguments, coercion));

                case "REMOVE":
                    RDFormsArrayMembers.Takes(target, member, arguments, 1);
                    if (arguments[0] is string removed)
                    {
                        pages.Remove(removed);
                    }
                    else
                    {
                        pages.Remove(RDFormsArrayMembers.IndexOf(arguments[0], coercion));
                    }

                    return null;

                case "CLEAR":
                    RDFormsArrayMembers.Takes(target, member, arguments, 0);
                    pages.Clear();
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

    // Add([Name], [Caption], [Index]).
    private static ComponentInstance Add(RDFormsPages target, object?[] arguments, ILetCoercion coercion)
    {
        if (arguments.Length > 3)
        {
            throw new AutomationException(BadParameterCount, $"{target}.Add takes up to 3 arguments.");
        }

        object? Given(int index) => index < arguments.Length && arguments[index] is not System.Reflection.Missing ? arguments[index] : null;
        var (name, caption, index) = (Given(0), Given(1), Given(2));
        return target.Pages.Add(name is null ? null : RDFormsValues.TextOf(name, coercion), caption is null ? null : RDFormsValues.TextOf(caption, coercion),
            index is null ? null : RDFormsArrayMembers.IndexOf(index, coercion));
    }
}
