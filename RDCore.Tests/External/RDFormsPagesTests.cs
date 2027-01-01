using NSubstitute;
using RDCore.External.Automation;
using RDCore.External.Forms.RDForms;
using RDCore.SDK.Workspace.Forms;
using System.Globalization;
using FormDefinition = RDCore.External.Forms.FormDefinition;

namespace RDCore.Tests.External;

/// <summary>
/// A MultiPage's <c>Pages</c> and <c>SelectedItem</c>, reached by name through the RDForms host's automation server as a program reaches them. A page is a control
/// of the form, with one object however it is asked for.
/// </summary>
[TestClass]
[TestCategory("External host")]
public sealed class RDFormsPagesTests
{
    private const int VisualBasicError = unchecked((int)0x800A0000);
    private const int UnknownName = unchecked((int)0x80020006);

    // the form's MultiPage has the pages One, which holds Text1, Two and Three.
    private static void OnPages(Action<Program> test)
    {
        var host = new RDFormsFormHost(new RDFormsAutomationServer(RDFormsPlatform.Headless, ProgramCoercion.Of));
        var form = host.Create(new FormDefinition("Form1", ReadOnlyMemory<byte>.Empty)
        {
            Kind = FormDesignerKind.RDForms,
            Caption = "Form1",
            DesignerText = "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"Form1\">\n  <MultiPage Name=\"MultiPage1\">\n" +
                "    <Page Name=\"One\" Caption=\"First\"><TextBox Name=\"Text1\" /></Page>\n    <Page Name=\"Two\" /><Page Name=\"Three\" />\n  </MultiPage>\n</Form>\n",
        });
        try
        {
            test(new Program(host.Server, form));
        }
        finally
        {
            host.Destroy(form);
        }
    }

    private sealed class Program(RDFormsAutomationServer server, object form)
    {
        public RDFormsAutomationServer Server { get; } = server;

        public object Form { get; } = form;

        public object MultiPage { get; } = server.Invoke(form, "MultiPage1", AutomationInvocation.Get, [], [], CultureInfo.InvariantCulture)!;

        public object Pages => Get(MultiPage, "Pages")!;

        private object? Invoke(object target, string member, AutomationInvocation invocation, object?[] arguments)
            => Server.Invoke(target, member, invocation, arguments, new bool[arguments.Length], CultureInfo.InvariantCulture);

        public object? Get(object target, string member, params object?[] arguments) => Invoke(target, member, AutomationInvocation.Get, arguments);

        public object? Call(object target, string member, params object?[] arguments) => Invoke(target, member, AutomationInvocation.Method, arguments);

        public void Let(object target, string member, params object?[] arguments) => Invoke(target, member, AutomationInvocation.Let, arguments);

        // the pages' names in their order, and the selected page's.
        public string Said
        {
            get
            {
                var names = Enumerable.Range(0, (int)Get(Pages, "Count")!).Select(index => Get(Get(Pages, "Item", index)!, "Name"));
                var selected = Get(MultiPage, "SelectedItem")!;
                return $"{string.Join(" ", names)} [{(Server.Owns(selected) ? Get(selected, "Name") : "none")}]";
            }
        }
    }

    private static int ErrorOf(Action call) => Assert.ThrowsExactly<AutomationException>(call).HResult;

    [TestMethod]
    public void Pages_AndEachPage_AreOneObject_ByIndexOrByName() => OnPages(program =>
    {
        var (pages, two) = (program.Pages, program.Get(program.Form, "Two")!);

        Assert.AreSame(pages, program.Pages);
        Assert.AreEqual(3, program.Get(pages, "Count"));
        foreach (var key in new object[] { 1, 1.4, "TWO" })
        {
            Assert.AreSame(two, program.Get(pages, "Item", key), $"by name: {key}");
            Assert.AreSame(two, program.Get(pages, "[DISPID=0]", key), $"its default member: {key}");
            Assert.AreSame(two, program.Get(program.MultiPage, "Pages", key), $"late bound, in one call: {key}");
        }

        Assert.AreSame(program.Get(pages, "Item", 0), program.Get(program.MultiPage, "SelectedItem"));
        Assert.AreSame(program.MultiPage, program.Get(two, "Parent"));
    });

    [TestMethod]
    public void Pages_IsOfItsClassOfRDForms_AndRaisesNoEvents() => OnPages(program =>
    {
        var (server, pages) = (program.Server, program.Pages);

        Assert.IsTrue(server.Owns(pages));
        Assert.AreEqual("RDForms.Pages", server.ClassNameOf(pages));
        Assert.AreEqual("RDForms.Page", server.ClassNameOf(program.Get(pages, "Item", 0)!));
        Assert.IsTrue(server.IsInstanceOf(pages, "RDForms", "pages"));
        Assert.IsFalse(server.IsInstanceOf(pages, "RDForms", "Page"));
        Assert.IsNull(server.IsInstanceOf(pages, "MSForms", "Pages"));
        Assert.AreEqual(unchecked((int)0x80004001), ErrorOf(() => server.Advise(pages, Substitute.For<IAutomationEventSink>())), "E_NOTIMPL");
        server.Unadvise(pages);
    });

    [TestMethod]
    [DataRow(-1, 5)]
    [DataRow(3, 5)]
    [DataRow("None", 730)]
    [DataRow("Text1", 730, DisplayName = "a control of the form that is no page")]
    public void AKeyNoPageHas_IsRefused(object key, int error) => OnPages(program =>
    {
        Assert.AreEqual(VisualBasicError | error, ErrorOf(() => program.Get(program.Pages, "Item", key)));
        Assert.AreEqual(VisualBasicError | error, ErrorOf(() => program.Call(program.Pages, "Remove", key)));
        Assert.AreEqual("One Two Three [One]", program.Said);
    });

    [TestMethod]
    public void WhatIsReadOnly_IsRefused() => OnPages(program =>
    {
        Assert.AreEqual(VisualBasicError | 383, ErrorOf(() => program.Let(program.MultiPage, "Pages", 1)));
        Assert.AreEqual(VisualBasicError | 383, ErrorOf(() => program.Let(program.MultiPage, "SelectedItem", 1)));
        Assert.AreEqual(UnknownName, ErrorOf(() => program.Let(program.Pages, "Item", 0, "a")), "a page has no value: error 438");
    });

    [TestMethod]
    public void Add_TakesItsArguments_AndThoseLeftOut() => OnPages(program =>
    {
        var missing = System.Reflection.Missing.Value;

        var last = program.Call(program.Pages, "Add")!;
        var first = program.Call(program.Pages, "Add", "Zero", "Start", 0)!;
        var captioned = program.Call(program.Pages, "Add", missing, 42)!;

        Assert.AreEqual("Zero One Two Three Page1 Page2 [One]", program.Said, "the selected page stays selected");
        Assert.AreEqual("Page1", program.Get(last, "Caption"));
        Assert.AreEqual("Start", program.Get(first, "Caption"));
        Assert.AreEqual("42", program.Get(captioned, "Caption"));
        Assert.AreSame(first, program.Get(program.Form, "Zero"), "a page is one of the form's controls");
        Assert.AreEqual(VisualBasicError | 5, ErrorOf(() => program.Call(program.Pages, "Add", "x", "x", 7)), "an index past the pages");
        Assert.AreEqual(VisualBasicError | 727, ErrorOf(() => program.Call(program.Pages, "Add", "text1")), "a name another control has");
        Assert.AreNotEqual(UnknownName, ErrorOf(() => program.Call(program.Pages, "Add", "x", "x", 0, 0)), "an argument too many");
        Assert.AreEqual(6, program.Get(program.Pages, "Count"));
    });

    [TestMethod]
    public void Index_IsThePagesPlace_AndMovesIt() => OnPages(program =>
    {
        var three = program.Get(program.Pages, "Item", "Three")!;

        program.Let(three, "Index", 0);

        Assert.AreEqual("Three One Two [One]", program.Said);
        Assert.AreEqual(0, program.Get(three, "Index"));
        Assert.AreEqual(VisualBasicError | 380, ErrorOf(() => program.Let(three, "Index", 3)));
        Assert.AreEqual(0, program.Get(three, "Index"));
    });

    // a page that a variable holds is a removed control's object, and its controls' are too; the form and the other pages go on.
    [TestMethod]
    public void APageKeptWhileItIsRemoved_IsARemovedControl() => OnPages(program =>
    {
        var (one, text) = (program.Get(program.Pages, "Item", "One")!, program.Get(program.Form, "Text1")!);
        var pages = program.Pages;

        _ = program.Call(pages, "Remove", "One");

        Assert.AreEqual("Two Three [Two]", program.Said);
        Assert.AreEqual(VisualBasicError | 735, ErrorOf(() => program.Get(one, "Caption")));
        Assert.AreEqual(VisualBasicError | 735, ErrorOf(() => program.Get(text, "Name")));
        Assert.AreNotSame(one, program.Call(pages, "Add", "One"), "a page added under its name is another");

        _ = program.Call(pages, "Remove", 0);
        _ = program.Call(pages, "Clear");
        Assert.AreEqual(" [none]", program.Said);
        Assert.AreEqual(-1, program.Get(program.MultiPage, "SelectedIndex"));
    });

    [TestMethod]
    public void ThePagesOfAMultiPageThatIsRemoved_AreGoneWithIt() => OnPages(program =>
    {
        var added = program.Call(program.Get(program.Form, "Controls")!, "Add", "RDForms.MultiPage", "Other")!;
        var pages = program.Get(added, "Pages")!;
        Assert.AreNotSame(program.Pages, pages);

        _ = program.Call(program.Get(program.Form, "Controls")!, "Remove", "Other");

        Assert.AreEqual(VisualBasicError | 735, ErrorOf(() => program.Get(pages, "Count")));
    });

    [TestMethod]
    public void ForEach_GoesThroughThePagesThereWereWhenItStarted() => OnPages(program =>
    {
        foreach (var enumeration in new[] { "_NewEnum", "[DISPID=-4]" })
        {
            var enumerator = program.Get(program.Pages, enumeration)!;
            var added = program.Call(program.Pages, "Add", "Late")!;
            var names = new List<object?>();
            while (program.Server.MoveNext(enumerator, out var page))
            {
                names.Add(program.Get(page!, "Name"));
            }

            Assert.AreEqual("One Two Three", string.Join(" ", names), enumeration);
            _ = program.Call(program.Pages, "Remove", program.Get(added, "Index"));
        }
    });
}
