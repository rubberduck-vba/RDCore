using RDCore.Runtime.Execution.External.Forms;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using System.Globalization;

namespace RDCore.Tests.Workspace.Forms;

/// <summary>
/// The texts a DataGrid shows for the array a program assigns to its <c>ItemsSource</c>.
/// </summary>
[TestClass]
public sealed class GridRowsTests
{
    private static VBFixedSizeArrayValue Table((int, int)[] bounds, params VBTypedValue[] cells)
    {
        var array = new VBFixedSizeArrayValue(bounds);
        var next = 0;
        foreach (var subscripts in array.Subscripts())
        {
            Assert.IsTrue(array.TrySetElement(new ValueBindingHandle(new VBVariantValue(cells[next++]).RuntimeValue), subscripts));
        }

        return array;
    }

    private static string[,]? TextsOf(VBArrayValue array)
        => GridRows.TryTextsOf(array, CultureInfo.InvariantCulture, null, out var texts) ? texts : null;

    [TestMethod]
    public void ACellsText_IsWhatALetToStringGivesIt_AndNullAndEmptyAreNone()
    {
        var texts = TextsOf(Table([(1, 1), (1, 5)],
            new VBDoubleValue(0.1 + 0.2), new VBDateValue(new DateTime(2026, 1, 15).ToOADate()), new VBBooleanValue(true), VBNullValue.Null,
            VBEmptyValue.Empty))!;

        CollectionAssert.AreEqual(new[] { "0.3", "01/15/2026", "True", "", "" }, texts.Cast<string>().ToArray());
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(-1)]
    public void TheTexts_AreByRowThenColumn_WhateverTheLowerBounds(int lower)
    {
        var texts = TextsOf(Table([(lower, lower + 1), (lower, lower + 2)],
            new VBStringValue("a"), new VBStringValue("b"), new VBStringValue("c"), new VBStringValue("d"), new VBStringValue("e"), new VBStringValue("f")))!;

        Assert.AreEqual(2, texts.GetLength(0));
        Assert.AreEqual(3, texts.GetLength(1));
        CollectionAssert.AreEqual(new[] { "a", "b", "c", "d", "e", "f" }, texts.Cast<string>().ToArray());
    }

    [TestMethod]
    public void ACellWithNoText_RefusesTheArray()
    {
        Assert.IsNull(TextsOf(Table([(1, 1), (1, 1)], new VBErrorValue(5))), "an error");
        Assert.IsNull(TextsOf(Table([(1, 1), (1, 1)], VBObjectValue.Nothing)), "an object");
        Assert.IsNull(TextsOf(Table([(1, 1), (1, 1)], new VBResizableByteArrayValue([(0, 1)]))), "an array, a Byte() too");
    }

    [TestMethod]
    public void AnArrayThatIsNotOfTwoDimensions_IsRefused()
    {
        Assert.IsNull(TextsOf(new VBResizableArrayValue([])), "never given bounds");
        Assert.IsNull(TextsOf(new VBFixedSizeArrayValue([(1, 2)])));
        Assert.IsNull(TextsOf(new VBFixedSizeArrayValue([(1, 2), (1, 2), (1, 2)])));
    }
}
