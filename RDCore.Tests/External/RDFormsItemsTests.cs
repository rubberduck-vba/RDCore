using NSubstitute;
using RDCore.External.Automation;
using RDCore.External.Forms.RDForms;
using RDCore.Forms.Libraries;
using RDCore.Forms.Model;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Workspace.Forms;
using RDCore.Tests.Runtime.Pictures;
using System.Globalization;
using System.Runtime.InteropServices;
using FormDefinition = RDCore.External.Forms.FormDefinition;

namespace RDCore.Tests.External;

/// <summary>
/// The items an RDForms control holds, reached by name through the RDForms host's automation server as a program reaches them: one object to a collection and
/// one to each item, which follows its item as the control changes. The rows are every control whose items the RDForms library describes, so that a class of
/// items the library gains is tested as the others are.
/// </summary>
[TestClass]
[TestCategory("External host")]
public sealed class RDFormsItemsTests
{
    private const int VisualBasicError = unchecked((int)0x800A0000);
    private const int UnknownName = unchecked((int)0x80020006);
    private const int TypeMismatch = unchecked((int)0x80020005);

    private static readonly LibraryDescription Library = RDFormsLibraries.Instance.TryGet(RDFormsLibraries.RDForms, out var library)
        ? library
        : throw new InvalidOperationException("RDForms has no description of its library.");

    private static ClassDescription Described(string className) => Library.Classes.Single(declared => declared.Name == className);

    // each control class with a property whose value is a collection of items the library describes: the control's class, the property, and the collection's
    // class. What is in a container's Controls or a MultiPage's Pages is a control, and no item.
    public static IEnumerable<object[]> Controls =>
        from control in ComponentClasses.All
        from property in control.Methods
        where property is { IsProperty: true, Parameters.Count: 0 }
        from collection in Library.Classes
        where collection.Name == property.Value!.TypeName && collection.Members.Any(member => member.Name == "_NewEnum")
            && ItemClassOf(collection.Name) is var item && Library.Classes.Any(declared => declared.Name == item) && ComponentClasses.All.All(declared => declared.ClassName != item)
        select new object[] { control.ClassName, property.Name, collection.Name };

    // those whose items have a picture.
    public static IEnumerable<object[]> ControlsWithPictures =>
        Controls.Where(row => PicturesOf((string)row[2]).Length > 0);

    private static string[] PicturesOf(string collection) =>
        [.. Described(ItemClassOf(collection)).Members.Where(member => member.Type?.EndsWith("Picture", StringComparison.Ordinal) == true).Select(member => member.Name).Distinct()];

    private static string ItemClassOf(string collection) => Described(collection).Members.Single(member => member.Name == "Item").Type!;

    private static object? Invoke(RDFormsFormHost host, object target, string member, AutomationInvocation invocation, params object?[] arguments)
        => host.Server.Invoke(target, member, invocation, arguments, new bool[arguments.Length], CultureInfo.InvariantCulture);

    private static object? Get(RDFormsFormHost host, object target, string member, params object?[] arguments)
        => Invoke(host, target, member, AutomationInvocation.Get, arguments);

    private static object? Call(RDFormsFormHost host, object target, string member, params object?[] arguments)
        => Invoke(host, target, member, AutomationInvocation.Method, arguments);

    private static void Let(RDFormsFormHost host, object target, string member, object? value) => Invoke(host, target, member, AutomationInvocation.Let, value);

    private static void Set(RDFormsFormHost host, object target, string member, object? value) => Invoke(host, target, member, AutomationInvocation.Set, value);

    // what an item says of itself: its Index, its Name and its Tag.
    private static string Said(RDFormsFormHost host, object item) => $"{Get(host, item, "Index")} {Get(host, item, "Name")} {Get(host, item, "Tag")}".TrimEnd();

    private static int ErrorOf(Action call) => Assert.ThrowsExactly<AutomationException>(call).HResult;

    // an error of VB's own, whichever the library raises for that class.
    private static void AssertRefused(Action call, string message) => Assert.AreEqual(VisualBasicError, ErrorOf(call) & unchecked((int)0xFFFF0000), message);

    // CA1416: reading a wrapper's object asks nothing of COM, whatever the platform.
#pragma warning disable CA1416
    private static bool IsNothing(object? value) => value is DispatchWrapper { WrappedObject: null };
#pragma warning restore CA1416

    private static SessionObjectReference Picture(ISessionObjectHost? session = null, string name = "picture")
        => new(name, session ?? Substitute.For<ISessionObjectHost>()) { Picture = new SessionPicture(TestPictureFiles.Gif(7, 5), 7, 5, IsNew: false) };

    // a control of a class, alone on a form, as its designer leaves it.
    private static void On(string className, Action<RDFormsFormHost, object> test)
    {
        var host = new RDFormsFormHost(new RDFormsAutomationServer(RDFormsPlatform.Headless, ProgramCoercion.Of));
        var form = host.Create(new FormDefinition("Form1", ReadOnlyMemory<byte>.Empty)
        {
            Kind = FormDesignerKind.RDForms,
            Caption = "Form1",
            DesignerText = $"<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"Form1\">\n  <{className} Name=\"Control1\" />\n</Form>\n",
        });
        try
        {
            test(host, Get(host, form, "Control1")!);
        }
        finally
        {
            host.Destroy(form);
        }
    }

    // a control with three items, named a, b and c: added by its collection, or by the control where the collection has no Add.
    private static void OnItems(string className, string property, Action<RDFormsFormHost, object, object> test) => On(className, (host, control) =>
    {
        var items = Get(host, control, property)!;
        if (((RDFormsItems)items).Items.Class.Add is { } add)
        {
            _ = Call(host, items, "Clear");
            foreach (var name in new[] { "a", "b", "c" })
            {
                _ = Call(host, items, "Add", name, add.Parameters[1].TypeName == "Picture" ? Picture() : name);
            }
        }
        else
        {
            foreach (var name in new[] { "a", "b", "c" })
            {
                _ = Call(host, control, "AddItem", name);
                Let(host, Get(host, items, "Item", Get(host, items, "Count") is int count ? count - 1 : 0)!, "Name", name);
            }
        }

        test(host, control, items);
    });

    private static void Remove(RDFormsFormHost host, object control, object items, int index)
        => _ = ((RDFormsItems)items).Items.Class.Add is null ? Call(host, control, "RemoveItem", index) : Call(host, items, "Remove", index);

    [TestMethod]
    [DataRow("Item")]
    [DataRow("Remove")]
    public void AnItemsIndexOfNull_IsATypeMismatch(string member) => OnItems("StatusBar", "Panels", (host, _, panels) =>
        Assert.AreEqual(unchecked((int)0x80020005), ErrorOf(() => Call(host, panels, member, DBNull.Value))));

    [TestMethod]
    [Ignore("not implemented: a Frame's Controls and a MultiPage's Pages have no object for a program yet")]
    [DataRow("Frame", "Controls", 0)]
    [DataRow("MultiPage", "Pages", 0)]
    public void TheControlsInAContainer_AreAnObjectOfTheProgram(string className, string property, int count)
        => On(className, (host, control) => Assert.AreEqual(count, Get(host, Get(host, control, property)!, "Count")));

    // what the program changes on an item is the control's: read from the control's own data, not through the item's object.
    [TestMethod]
    public void AnItemsCaption_ThatTheProgramChanges_IsTheControls() => On("StatusBar", (host, status) =>
    {
        var item = Call(host, Get(host, status, "Items")!, "Add", "line", "Line 1")!;

        Let(host, item, "Caption", "changed");

        var held = RDFormsAutomationServer.HandleOf(status).Component.Get(Properties.StatusBarItems);
        Assert.AreEqual("line: changed", string.Join(", ", held.Select(each => $"{each.Name}: {each.Caption}")));
    });

    [TestMethod]
    [DynamicData(nameof(Controls))]
    public void EachMember_IsAssignedWhereTheLibrarySaysSo_AndReadBackFromTheControl(string control, string property, string collection)
        => OnItems(control, property, (host, _, items) =>
    {
        var described = Described(ItemClassOf(collection)).Members;
        var model = ((RDFormsItems)items).Items;
        var item = Get(host, items, "Item", 1)!;
        foreach (var name in described.Select(member => member.Name).Distinct())
        {
            if (model.Class.Member(name)!.Value is not { } value)
            {
                continue;
            }

            if (!described.Any(member => member.Name == name && member.Kind is MemberKind.PropertyLet or MemberKind.PropertySet))
            {
                Assert.AreEqual(VisualBasicError | 383, ErrorOf(() => Let(host, item, name, 5)), $"{name} is read-only");
                continue;
            }

            object? given = value.TypeName switch
            {
                "String" => "other",
                "Boolean" => !(bool)Get(host, item, name)!,
                "Double" => 12.5,
                "Integer" => (short)2,
                "Long" => 0,
                "Variant" => 7.5,
                "Picture" => Picture(name: "other"),
                _ => throw new InvalidOperationException($"{name} is a {value.TypeName}: say here what to assign to it."),
            };
            // the control's own data before the change: a value of its own, which another takes the place of.
            var before = model[(int)Get(host, item, "Index")!];
            var data = before.GetType().GetProperty(name);
            var was = data?.GetValue(before);

            Invoke(host, item, name, value.TypeName == "Picture" ? AutomationInvocation.Set : AutomationInvocation.Let, given);

            var index = (int)Get(host, item, "Index")!;
            Assert.AreEqual(given, Get(host, Get(host, items, "Item", index)!, name), name);
            Assert.AreSame(item, Get(host, items, "Item", index), $"the item is the same object once its {name} is changed");
            if (data is not null)
            {
                Assert.AreEqual(was, data.GetValue(before), $"{name} is changed in place");
                Assert.AreNotEqual(was, data.GetValue(model[index]), $"{name} is not changed in the control");
            }
        }
    });

    [TestMethod]
    [DynamicData(nameof(Controls))]
    public void TheItems_AndEachItem_AreOneObject_ByIndexOrByName(string control, string property, string collection)
        => OnItems(control, property, (host, owner, items) =>
    {
        var item = Get(host, items, "Item", 1)!;

        Assert.AreSame(items, Get(host, owner, property), collection);
        Assert.AreEqual(3, Get(host, items, "Count"));
        Assert.AreEqual("b", Get(host, item, "Name"));
        foreach (var index in new object[] { 1, 1.4, "B" })
        {
            Assert.AreSame(item, Get(host, items, "_Default", index), $"early bound: {index}");
            Assert.AreSame(item, Get(host, items, "[DISPID=0]", index), $"late bound: {index}");
            Assert.AreSame(item, Get(host, owner, property, index), $"late bound, in one call: {index}");
        }

        foreach (var index in new object[] { -1, 3, "none", "" })
        {
            AssertRefused(() => Get(host, items, "Item", index), $"no item {index}");
        }

        Assert.AreEqual(UnknownName, ErrorOf(() => Get(host, item, "[DISPID=0]")), "an item has no default member: error 438");
        Assert.AreEqual(TypeMismatch, ErrorOf(() => Let(host, item, "Tag", item)), "an object is no text");
    });

    [TestMethod]
    [DynamicData(nameof(Controls))]
    public void TheItems_AndAnItem_AreOfTheirClassesOfRDForms_AndRaiseNoEvents(string control, string property, string collection)
        => OnItems(control, property, (host, _, items) =>
    {
        var itemClass = ItemClassOf(collection);
        foreach (var (target, own, other) in new[] { (items, collection, itemClass), (Get(host, items, "Item", 0)!, itemClass, collection) })
        {
            Assert.IsTrue(host.Server.Owns(target));
            Assert.AreEqual($"RDForms.{own}", host.Server.ClassNameOf(target));
            Assert.IsTrue(host.Server.IsInstanceOf(target, "RDForms", own));
            Assert.IsFalse(host.Server.IsInstanceOf(target, "RDForms", other));
            Assert.IsNull(host.Server.IsInstanceOf(target, "VB", own));
            Assert.AreEqual(unchecked((int)0x80004001), ErrorOf(() => host.Server.Advise(target, Substitute.For<IAutomationEventSink>())), "E_NOTIMPL");
            host.Server.Unadvise(target);
        }
    });

    [TestMethod]
    [DynamicData(nameof(Controls))]
    public void AnItemHeld_FollowsItsItem_AndKeepsWhatItWasOnceRemoved(string control, string property, string collection)
        => OnItems(control, property, (host, owner, items) =>
    {
        var (b, c) = (Get(host, items, "Item", 1)!, Get(host, items, "Item", 2)!);
        Let(host, b, "Tag", "kept");

        Remove(host, owner, items, 0);
        Assert.AreEqual(0, Get(host, b, "Index"), collection);
        Assert.AreSame(b, Get(host, items, "Item", 0));

        Remove(host, owner, items, 0);
        Assert.AreEqual("-1 b kept", Said(host, b));
        AssertRefused(() => Let(host, b, "Tag", "x"), "the control has the item no more");
        Assert.AreEqual("0 c", Said(host, c));

        _ = Call(host, ((RDFormsItems)items).Items.Class.Add is null ? owner : items, "Clear");
        Assert.AreEqual(0, Get(host, items, "Count"));
        Assert.AreEqual("-1 c", Said(host, c));
    });

    [TestMethod]
    [DynamicData(nameof(Controls))]
    public void ForEach_GoesThroughTheItemsThereWereWhenItStarted(string control, string property, string collection)
        => OnItems(control, property, (host, owner, items) =>
    {
        var enumerator = Get(host, items, "_NewEnum")!;
        Remove(host, owner, items, 2);
        var names = new List<object?>();
        while (host.Server.MoveNext(enumerator, out var item))
        {
            Assert.IsTrue(host.Server.Owns(item!), $"an item of {collection} is given as its object");
            names.Add(Get(host, item!, "Name"));
        }

        Assert.AreEqual("a b c", string.Join(" ", names));
    });

    // a picture of the program's is the session's object. The control lets go of it once neither the item nor the program's object of a removed item has it.
    [TestMethod]
    [DynamicData(nameof(ControlsWithPictures))]
    public void AnItemsPicture_IsTheProgramsOwn_UntilNothingHasIt(string control, string property, string collection)
        => OnItems(control, property, (host, owner, items) =>
    {
        // one picture to an item, which is what the program's are kept by.
        var name = PicturesOf(collection).Single();
        var session = Substitute.For<ISessionObjectHost>();
        var (first, second, third) = (Picture(session, "first"), Picture(session, "second"), Picture(session, "third"));
        var (a, b) = (Get(host, items, "Item", 0)!, Get(host, items, "Item", 1)!);

        Set(host, b, name, first);
        Assert.AreSame(first, Get(host, b, name));
        Assert.AreEqual(TypeMismatch, ErrorOf(() => Let(host, b, name, 5)));
        Set(host, b, name, second);
        session.Received(1).Release("first", 1);

        Remove(host, owner, items, 1);
        Assert.AreSame(second, Get(host, b, name), "the program has the removed item");
        session.DidNotReceive().Release("second", Arg.Any<int>());
        host.Server.Release(b);
        session.Received(1).Release("second", 1);

        Set(host, a, name, third);
        host.Server.Release(a);
        session.DidNotReceive().Release("third", Arg.Any<int>());
        Remove(host, owner, items, 0);
        session.Received(1).Release("third", 1);
    });

    // the arguments of Add are the library's to name and to order: one left out is not one given.
    [TestMethod]
    public void Add_TakesItsArguments_AndThoseLeftOut() => On("StatusBar", (host, status) =>
    {
        var items = Get(host, status, "Items")!;
        var last = Call(host, items, "Add", System.Reflection.Missing.Value, "last");
        var first = Call(host, items, "Add", "first", System.Reflection.Missing.Value, 0);

        Assert.AreSame(first, Get(host, items, "Item", 0));
        Assert.AreSame(last, Get(host, items, "Item", 1));
        Assert.AreEqual(string.Empty, Get(host, last!, "Name"));
        Assert.AreEqual("last", Get(host, last!, "Caption"));
        AssertRefused(() => Call(host, items, "Add", "FIRST"), "a name another item has");
        AssertRefused(() => Call(host, items, "Add", "x", "x", 0, 0), "an argument too many");
    });

    [TestMethod]
    public void AListsItems_AreAddedAndRemovedByTheList() => OnItems("ListBox", "Items", (host, _, items) =>
    {
        Assert.AreEqual(UnknownName, ErrorOf(() => Call(host, items, "Add", "d")));
        Assert.AreEqual(VisualBasicError | 438, ErrorOf(() => Call(host, items, "Remove", 0)));
        Assert.AreEqual(VisualBasicError | 438, ErrorOf(() => Call(host, items, "Clear")));

        Assert.AreEqual(3, Get(host, items, "Count"));
        Assert.AreEqual(0, Get(host, Get(host, items, "Item", 0)!, "Index"));
    });

    [TestMethod]
    public void AnItemsOwnItems_AreItsObjectsToo_AndGoWithIt() => On("TreeView", (host, tree) =>
    {
        var items = Get(host, tree, "Items")!;
        var root = Call(host, items, "Add", "root", "Root")!;
        var under = Get(host, root, "Items")!;
        var leaf = Call(host, under, "Add", "leaf", "Leaf")!;

        Let(host, root, "Text", "changed");
        Assert.AreSame(under, Get(host, root, "Items"), "the items under one that is changed");
        Assert.AreNotSame(items, under);
        Assert.AreSame(leaf, Get(host, root, "Items", 0), "late bound, in one call");
        Assert.AreSame(leaf, Call(host, tree, "FindItem", "LEAF"));
        Assert.AreSame(root, Get(host, leaf, "Parent"));
        Assert.IsTrue(IsNothing(Get(host, root, "Parent")));

        Set(host, tree, "SelectedItem", leaf);
        Assert.AreSame(leaf, Get(host, tree, "SelectedItem"));
        Let(host, root, "Expanded", false);
        _ = Call(host, leaf, "EnsureVisible");
        Assert.AreEqual(true, Get(host, root, "Expanded"));

        // what the control changed since the program last had the item is kept too, of one that was under the item removed.
        var bud = Call(host, Get(host, leaf, "Items")!, "Add", "bud", "Bud")!;
        Let(host, leaf, "Tag", "kept");
        Let(host, leaf, "Expanded", false);
        _ = Call(host, bud, "EnsureVisible");
        _ = Call(host, items, "Remove", "root");
        Assert.AreEqual("-1 leaf kept", Said(host, leaf));
        Assert.AreEqual(true, Get(host, leaf, "Expanded"));
        AssertRefused(() => Let(host, leaf, "Tag", "x"), "it went with the item it was under");
    });

    [TestMethod]
    [DataRow("ListBox")]
    [DataRow("TreeView")]
    public void AnItemsValue_TakesNoObject(string control) => OnItems(control, "Items", (host, _, items) =>
    {
        var item = Get(host, items, "Item", 0)!;
        Let(host, item, "Value", 7);
        foreach (var (given, what) in new (object, string)[]
        {
            (new SessionObjectReference("object", Substitute.For<ISessionObjectHost>()), "an object"), (Get(host, items, "Item", 1)!, "an item"),
            (RDFormsValues.Nothing, "Nothing"),
        })
        {
            Assert.AreEqual(VisualBasicError | 13, ErrorOf(() => Set(host, item, "Value", given)), what);
            Assert.AreEqual(7, Get(host, item, "Value"), $"{what} changed the value");
        }
    });

    // an object of the model's that has no handle would be read and written by reflection: it is refused, by the name of its class.
    [TestMethod]
    public void AnObjectOfTheModels_ThatHasNoHandle_IsNotGivenToAProgram() => On("StatusBar", (_, status) =>
    {
        var (form, component) = (RDFormsAutomationServer.HandleOf(status).Form, RDFormsAutomationServer.HandleOf(status).Component);
        var rows = new string[1, 1];

        var refused = Assert.ThrowsExactly<AutomationException>(() => RDFormsValues.ToNeutral(FormValue.FromObject(component.Class), form, component));

        StringAssert.Contains(refused.Message, nameof(ComponentClass));
        Assert.AreSame(rows, RDFormsValues.ToNeutral(FormValue.FromObject(rows), form, component));
        Assert.IsTrue(IsNothing(RDFormsValues.ToNeutral(FormValue.Nothing, form, component)));
    });

    [TestMethod]
    public void AnEventsItem_IsTheObjectTheCollectionGives() => OnItems("StatusBar", "Items", (host, status, items) =>
    {
        object?[] heard = [];
        var sink = Substitute.For<IAutomationEventSink>();
        sink.When(each => each.OnEvent(Arg.Any<AutomationEvent>())).Do(call => heard = [.. call.Arg<AutomationEvent>().Arguments]);
        host.Server.Advise(status, sink);
        var (form, model) = (RDFormsAutomationServer.HandleOf(status).Form, ((RDFormsItems)items).Items);

        RDFormsUI.Run(form.Program, () => form.Raise(model.Component, Events.StatusBarItemClick, [FormValue.FromObject(model[1])]));

        Assert.AreSame(Get(host, items, "Item", 1), heard.Single());
    });

    [TestMethod]
    public void AnItemOfAFormThatIsGone_IsRefused()
    {
        (RDFormsFormHost Host, object Item)? kept = null;
        OnItems("ListBox", "Items", (host, _, items) => kept = (host, Get(host, items, "Item", 0)!));

        Assert.AreEqual(unchecked((int)0x80010108), ErrorOf(() => Get(kept!.Value.Host, kept.Value.Item, "Name")));
        kept!.Value.Host.Server.Release(kept.Value.Item);
    }
}
