using RDCore.External.Automation;
using RDCore.Forms.Model;
using RDCore.SDK.Runtime;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace RDCore.External.Forms.RDForms;

// the handle of the items a component holds as data (a list's Items, an ImageList's ListImages), or of one of them. What they are called, and what a program
// reaches on one, is the library's to say (ItemClass): no code here is for one control's.
internal abstract class RDFormsItemObject(RDFormsForm form, ComponentInstance component)
{
    public RDFormsForm Form { get; } = form;

    public ComponentInstance Component { get; } = component;

    // its class in the RDForms library.
    public abstract string ClassName { get; }

    public override string ToString() => $"{Component}: {ClassName}";
}

internal sealed class RDFormsItems(RDFormsForm form, ItemCollection items) : RDFormsItemObject(form, items.Component)
{
    public ItemCollection Items { get; } = items;

    public override string ClassName => Items.Class.CollectionName;
}

internal sealed class RDFormsItem(RDFormsForm form, ComponentInstance component, ComponentItem item) : RDFormsItemObject(form, component)
{
    // the item as it was last seen, by which the library finds it as it is now; once it is removed, what the program still reads of it.
    public ComponentItem Item { get; set; } = item;

    // whether the program has the object, and whether the component has the item no more: its picture is let go of when neither has it.
    public bool IsHeld { get; set; }

    public bool IsRemoved { get; set; }

    public override string ClassName => ItemClass.Of(Item).Name;
}

// the handles of the items of a form's components: one to a collection and one to an item, however the item changes or moves, so that a program that asks for
// it twice gets the same object. One that the program has no more goes with its item.
internal sealed class RDFormsItemHandles(RDFormsForm form)
{
    private readonly ConditionalWeakTable<object, RDFormsItems> _collections = [];
    private readonly ConditionalWeakTable<object, RDFormsItem> _items = [];

    public RDFormsItems HandleOf(ItemCollection items) => _collections.GetValue(items.Identity, _ => new RDFormsItems(form, items));

    public RDFormsItem HandleOf(ComponentInstance component, ComponentItem item)
    {
        var handle = _items.GetValue(item.Identity, _ => new RDFormsItem(form, component, item));
        handle.IsHeld = true;
        return handle;
    }

    // the item a call is about to take out, or none where the call names none: the call itself refuses it, with its own error.
    public static IReadOnlyList<ComponentItem> Found(Func<ComponentItem> find)
    {
        try
        {
            return [find()];
        }
        catch (Exception exception) when (exception is FormErrorException or AutomationException)
        {
            return [];
        }
    }

    public static IReadOnlyList<ComponentItem> All(ItemCollection items) => [.. Enumerable.Range(0, items.Count).Select(index => items[index])];

    // makes a call that takes items out of a collection, and those under them: an object the program has keeps what its item was, its picture included, and the
    // pictures of the others are let go of.
    public void TakeOut(ItemCollection items, IReadOnlyList<ComponentItem> taken, Action take)
    {
        ComponentItem[] gone = [.. taken.SelectMany(items.WithThoseUnder)];
        foreach (var item in gone)
        {
            if (_items.TryGetValue(item.Identity, out var handle))
            {
                handle.Item = item;
            }
        }

        take();
        foreach (var item in gone)
        {
            if (_items.TryGetValue(item.Identity, out var handle) && handle.IsHeld)
            {
                handle.IsRemoved = true;
            }
            else
            {
                form.Pictures.LetGo(item);
            }
        }
    }

    // the program has the object no more.
    public void Release(RDFormsItem handle)
    {
        handle.IsHeld = false;
        if (handle.IsRemoved)
        {
            RDFormsUI.Run(form.Program, () => form.Pictures.LetGo(handle.Item));
        }
    }
}

// the members of a collection of items and of an item, whatever their class. They run on the UI thread. What the library refuses is an error of VB's, with its
// number and its description: 381 for an item there is none of, 383 for a read-only member.
internal static class RDFormsItemsMembers
{
    private const int UnknownName = unchecked((int)0x80020006);

    public static object? Invoke(
        RDFormsAutomationServer server, RDFormsItemObject target, string member, AutomationInvocation invocation, object?[] arguments, CultureInfo culture)
    {
        var owner = target.Form.HandleOf(target.Component);
        RDFormsAutomationServer.Alive(owner);
        var assigns = invocation is AutomationInvocation.Let or AutomationInvocation.Set;
        try
        {
            return target switch
            {
                RDFormsItem item => InvokeItem(server, owner, item, member, invocation, arguments, culture),
                RDFormsItems items when !assigns => InvokeItems(server, owner, items, member, arguments, culture),
                _ => throw new AutomationException(UnknownName, $"{target}.{member} cannot be assigned."),
            };
        }
        catch (FormErrorException exception)
        {
            throw RDFormsAutomationServer.FormFailure(exception.Error);
        }
    }

    private static object? InvokeItems(
        RDFormsAutomationServer server, RDFormsObject owner, RDFormsItems target, string member, object?[] arguments, CultureInfo culture)
    {
        var (form, items) = (target.Form, target.Items);
        switch (member.ToUpperInvariant())
        {
            case "COUNT":
                RDFormsArrayMembers.Takes(target, member, arguments, 0);
                return items.Count;

            case "ITEM" or "_DEFAULT" or RDFormsArrayMembers.DefaultMember:
                RDFormsArrayMembers.Takes(target, member, arguments, 1);
                return form.Items.HandleOf(items.Component, Find(items, arguments[0], server.LetCoercion));

            // the items there are when For Each starts; the program has the object of one once the loop comes to it.
            case "_NEWENUM" or RDFormsArrayMembers.EnumerationMember:
                RDFormsArrayMembers.Takes(target, member, arguments, 0);
                return new RDFormsControlsEnumerator(RDFormsItemHandles.All(items), item => form.Items.HandleOf(items.Component, (ComponentItem)item));

            case "ADD" when items.Class.Add is { } add:
                return Add(server, owner, target, add, arguments, culture);

            case "REMOVE":
                RDFormsArrayMembers.Takes(target, member, arguments, 1);
                form.Items.TakeOut(items, RDFormsItemHandles.Found(() => Find(items, arguments[0], server.LetCoercion)), () =>
                {
                    if (arguments[0] is string name)
                    {
                        items.Remove(name);
                    }
                    else
                    {
                        items.Remove(RDFormsArrayMembers.IndexOf(arguments[0], server.LetCoercion));
                    }
                });
                return null;

            case "CLEAR":
                RDFormsArrayMembers.Takes(target, member, arguments, 0);
                form.Items.TakeOut(items, RDFormsItemHandles.All(items), items.Clear);
                return null;

            default:
                throw new AutomationException(UnknownName, $"{target} has no member named {member}.");
        }
    }

    // by its name, or by its index from 0.
    private static ComponentItem Find(ItemCollection items, object? key, ILetCoercion coercion)
        => key is string name ? items[name] : items[RDFormsArrayMembers.IndexOf(key, coercion)];

    private static RDFormsItem Add(
        RDFormsAutomationServer server, RDFormsObject owner, RDFormsItems target, MethodDefinition add, object?[] arguments, CultureInfo culture)
    {
        var given = server.ArgumentsOf(owner, add, arguments, arguments.Length, culture);
        var added = target.Items.Add(given);
        for (var index = 0; index < given.Length; index++)
        {
            if (RDFormsPictures.IsPicture(add.Parameters[index]) && given[index] is { } picture)
            {
                target.Form.Pictures.HoldItem(target.Component, added, arguments[index], picture.AsObject() as byte[]);
            }
        }

        return target.Form.Items.HandleOf(target.Component, added);
    }

    private static object? InvokeItem(RDFormsAutomationServer server, RDFormsObject owner, RDFormsItem target, string member, AutomationInvocation invocation,
        object?[] arguments, CultureInfo culture)
    {
        var (form, component) = (target.Form, target.Component);
        var described = ItemClass.Of(target.Item).Member(member) ?? throw new AutomationException(UnknownName, $"{target} has no member named {member}.");
        if (invocation is AutomationInvocation.Let or AutomationInvocation.Set)
        {
            RDFormsArrayMembers.Takes(target, member, arguments, 1);
            var given = RDFormsValues.ArgumentOf(
                server.AssignedValueOf(owner, invocation, described.Value, arguments[0], culture), described.Value, server.LetCoercion);
            target.Item = described.Assign(component, target.Item, given);
            if (RDFormsPictures.IsPicture(described.Value))
            {
                form.Pictures.HoldItem(component, target.Item, arguments[0], given.AsObject() as byte[]);
            }

            return null;
        }

        if (described.Value is null)
        {
            RDFormsArrayMembers.Takes(target, member, arguments, 0);
            form.Window.InvokeItem(component, target.Item, described);
            return null;
        }

        var value = described.Read(component, target.Item);
        if (RDFormsPictures.IsPicture(described.Value))
        {
            RDFormsArrayMembers.Takes(target, member, arguments, 0);
            return form.Pictures.ItemPictureOf(component, target.Item, value.AsObject() as byte[]);
        }

        // given arguments, the items an item has under it give them to their default member: o.Items(0), late bound in one call.
        var read = RDFormsValues.ToNeutral(value, form, component);
        if (arguments.Length > 0 && read is RDFormsItems under)
        {
            return InvokeItems(server, owner, under, RDFormsArrayMembers.DefaultMember, arguments, culture);
        }

        RDFormsArrayMembers.Takes(target, member, arguments, 0);
        return read;
    }
}
