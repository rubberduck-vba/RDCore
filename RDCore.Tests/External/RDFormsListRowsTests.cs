using NSubstitute;
using RDCore.External.Automation;
using RDCore.External.Forms.RDForms;
using RDCore.SDK.Workspace.Forms;
using RDCore.Tests.Runtime.Pictures;
using System.Globalization;
using FormDefinition = RDCore.External.Forms.FormDefinition;

namespace RDCore.Tests.External;

/// <summary>
/// The rows of a ListBox and of a ComboBox of an RDForms form, given and read all at once through its <c>ItemsSource</c>, as the session gives and reads an array.
/// </summary>
[TestClass]
[TestCategory("External host")]
public sealed class RDFormsListRowsTests
{
    private const int InvalidPropertyValue = unchecked((int)0x800A017C);
    private const int TypeMismatch = unchecked((int)0x80020005);

    private static object? Invoke(RDFormsFormHost host, object target, string member, AutomationInvocation invocation, params object?[] arguments)
        => host.Server.Invoke(target, member, invocation, arguments, new bool[arguments.Length], CultureInfo.InvariantCulture);

    private static object? Get(RDFormsFormHost host, object target, string member, params object?[] arguments)
        => Invoke(host, target, member, AutomationInvocation.Get, arguments);

    private static void Let(RDFormsFormHost host, object target, string member, params object?[] argumentsThenValue)
        => Invoke(host, target, member, AutomationInvocation.Let, argumentsThenValue);

    private static void OnEachList(Action<RDFormsFormHost, object> test)
    {
        foreach (var className in new[] { "ListBox", "ComboBox" })
        {
            var host = new RDFormsFormHost(new RDFormsAutomationServer(RDFormsPlatform.Headless, ProgramCoercion.Of));
            var form = host.Create(new FormDefinition("Form1", ReadOnlyMemory<byte>.Empty)
            {
                Kind = FormDesignerKind.RDForms,
                Caption = "Form1",
                DesignerText = $"<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"Form1\">\n  <{className} Name=\"List1\" />\n</Form>\n",
            });
            try
            {
                test(host, Get(host, form, "List1")!);
            }
            finally
            {
                host.Destroy(form);
            }
        }
    }

    private static Array Filled(Type element, int[] lengths, int[] lowerBounds, params object?[] values)
    {
        var array = Array.CreateInstance(element, lengths, lowerBounds);
        var next = 0;
        for (var row = 0; row < lengths[0]; row++)
        {
            for (var column = 0; column < (lengths.Length > 1 ? lengths[1] : 1); column++)
            {
                int[] at = lengths.Length > 1 ? [lowerBounds[0] + row, lowerBounds[1] + column] : [lowerBounds[0] + row];
                array.SetValue(values[next++], at);
            }
        }

        return array;
    }

    public static IEnumerable<object?[]> OneDimension =>
    [
        [Filled(typeof(object), [2], [0], "a", 5), new object?[] { "a", 5 }],
        [Filled(typeof(string), [2], [1], "a", "b"), new object?[] { "a", "b" }],
        [Filled(typeof(short), [2], [-1], (short)7, (short)8), new object?[] { (short)7, (short)8 }],
    ];

    [TestMethod]
    [DynamicData(nameof(OneDimension))]
    public void AnArrayOfOneDimension_IsOneColumn(Array given, object?[] cells) => OnEachList((host, list) =>
    {
        Let(host, list, "ItemsSource", given);

        Assert.AreEqual(cells.Length, Get(host, list, "ItemCount"));
        Assert.AreEqual(Convert.ToString(cells[1], CultureInfo.InvariantCulture), Get(host, list, "List", 1));
        var read = Assert.IsInstanceOfType<object?[,]>(Get(host, list, "ItemsSource"));
        Assert.AreEqual(1, read.GetLength(1));
        CollectionAssert.AreEqual(cells, read.Cast<object?>().ToArray());
    });

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    public void AnArrayOfTwoDimensions_IsItsRowsAndTheirCells_EachOfItsType(int lower) => OnEachList((host, list) =>
    {
        object?[] cells = ["Oak", 12.5, new DateTime(2026, 1, 15), "Pine", DBNull.Value, true];

        Let(host, list, "ItemsSource", Filled(typeof(object), [2, 3], [lower, lower + 1], cells));

        Assert.AreEqual(2, Get(host, list, "ItemCount"));
        Assert.AreEqual("Pine", Get(host, list, "List", 1));
        var read = Assert.IsInstanceOfType<object?[,]>(Get(host, list, "ItemsSource"));
        Assert.AreEqual(3, read.GetLength(1));
        CollectionAssert.AreEqual(cells, read.Cast<object?>().ToArray());
    });

    [TestMethod]
    public void WhatIsNoRows_IsRefused_AndChangesNothing() => OnEachList((host, list) =>
    {
        int ErrorOf(object? value) => Assert.ThrowsExactly<AutomationException>(() => Let(host, list, "ItemsSource", value)).HResult;
        Let(host, list, "ItemsSource", new object?[] { "a" });

        Assert.AreEqual(InvalidPropertyValue, ErrorOf("b"), "a text");
        Assert.AreEqual(InvalidPropertyValue, ErrorOf(new object[1, 1, 1]), "three dimensions");
        Assert.AreEqual(TypeMismatch, ErrorOf(new object?[] { new object?[] { "b" } }), "an array in a cell");
        Assert.AreEqual(1, Get(host, list, "ItemCount"));
        Assert.AreEqual("a", Get(host, list, "List", 0));
    });

    // the session holds a picture for as long as an item has it.
    [TestMethod]
    public void TheItemsThatAreReplaced_LetGoOfTheirPictures() => OnEachList((host, list) =>
    {
        var session = Substitute.For<ISessionObjectHost>();
        Let(host, list, "ItemsSource", new object?[] { "a" });
        Let(host, list, "ItemIcon", 0, new SessionObjectReference("picture", session) { Picture = new SessionPicture(TestPictureFiles.Gif(7, 5), 7, 5, IsNew: false) });
        session.DidNotReceive().Release("picture", 1);

        Let(host, list, "ItemsSource", new object?[] { "a" });

        session.Received(1).Release("picture", 1);
    });
}
