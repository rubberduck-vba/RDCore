namespace RDCore.Tests.Symbols;

/// <summary>
/// What the port writes for the <c>List</c> and the <c>Column</c> of a ListBox or a ComboBox of MSForms that the code gives no index: every row, an array.
/// </summary>
[TestClass]
public sealed class FormPortRowsTests
{
    [TestMethod]
    [DataRow("Combo1.List = Array(1, 2)", "Combo1.ItemsSource = Array(1, 2)")]
    [DataRow("Me.List1.list = v", "Me.List1.ItemsSource = v", DisplayName = "a name in another case")]
    [DataRow("v = List1.List", "v = List1.ItemsSource")]
    [DataRow("v = List1.List()", "v = List1.ItemsSource()", DisplayName = "parentheses with no index")]
    [DataRow("List1.List = Combo1.List", "List1.ItemsSource = Combo1.ItemsSource")]
    [DataRow("Debug.Print UBound(List1.List, 1)", "Debug.Print UBound(List1.ItemsSource, 1)")]
    [DataRow("With Combo1 | .List = v | End With", "With Combo1 | .ItemsSource = v | End With", DisplayName = "in a With block")]
    [DataRow("Me!List1.List = v", "Me!List1.ItemsSource = v")]
    [DataRow("Me.Controls(\"list1\").List = v", "Me.Controls(\"list1\").ItemsSource = v", DisplayName = "a control named by a text")]
    [DataRow("Controls.Item(\"Combo1\").List = v", "Controls.Item(\"Combo1\").ItemsSource = v")]
    [DataRow("List1.List(0) = v", "List1.List(0) = v", DisplayName = "a row")]
    [DataRow("v = List1.List(0, 1)", "v = List1.List(0, 1)", DisplayName = "a cell")]
    [DataRow("v = o.Column", "v = o.Column", DisplayName = "a Column that may be a Range's")]
    public void AListWithNoIndex_IsItsItemsSource(string statement, string written) => AssertOfTheForm(statement, written, string.Empty);

    [TestMethod]
    [DataRow("o.List = v", "Fails OfAClass", DisplayName = "late bound")]
    [DataRow("v = o.List", "Fails OfAClass")]
    [DataRow("With o | .List = v | End With", "Fails OfAClass")]
    [DataRow("Me.Controls(\"List\" & 1).List = v", "Fails OfAClass", DisplayName = "a control whose name is computed")]
    [DataRow("o.Column = v", "Fails OfAClass")]
    [DataRow("Combo1.Column = v", "Fails ColumnsOfAList")]
    [DataRow("v = List1.Column", "Fails ColumnsOfAList")]
    public void WhatThePortCannotWrite_StaysAsItIs_WithAWarning(string statement, string warned) => AssertOfTheForm(statement, statement, warned);

    // what follows on the list, and what fills it again, needs no word: it works as it does in MSForms.
    [TestMethod]
    [DataRow("Combo1.AddItem \"c\"")]
    [DataRow("Combo1.RemoveItem 0")]
    [DataRow("Combo1.Clear")]
    [DataRow("Combo1.List(0) = \"c\"")]
    [DataRow("Combo1.ListIndex = 1")]
    public void WhatFollowsAnArray_StaysWithNoWarning(string next)
        => AssertOfTheForm($"Combo1.List = v | {next} | Combo1.List = v", $"Combo1.ItemsSource = v | {next} | Combo1.ItemsSource = v", string.Empty);

    [TestMethod]
    [DataRow("w", "Fails RowsGiven", DisplayName = "a Variant")]
    [DataRow("o.Value2", "Fails RowsGiven", DisplayName = "a value of an object, such as a Range")]
    [DataRow("Combo1.List(0)", "Fails RowsGiven", DisplayName = "a row of a list")]
    [DataRow("\"a\"", "Fails RowsGiven", DisplayName = "a text")]
    [DataRow("Split(\"a b\")", "")]
    [DataRow("VBA.array(1)", "")]
    public void AListGivenAValue_IsItsItemsSource_WithAWarningWhereItMayBeNoArray(string value, string warned)
        => AssertOfTheForm($"List1.List = {value}", $"List1.ItemsSource = {value}", warned);

    private static void AssertOfTheForm(string statement, string written, string warned)
    {
        static string Run(string line) => $"Public Sub Run(ByVal o As Object, v() As Variant, ByVal w As Variant) | {line} | End Sub";

        var (code, _, said) = FormPortObjectUseTests.AfterThePort(Run(statement), "Public Sub Other() | End Sub");

        Assert.AreEqual(Run(written), code);
        Assert.AreEqual(warned, said);
    }

    [TestMethod]
    [DataRow("UserForm1.Combo1.List = v", "UserForm1.Combo1.ItemsSource = v")]
    [DataRow("box.List = v", "box.ItemsSource = v", DisplayName = "a variable of the class")]
    [DataRow("With box | v = .List | End With", "With box | v = .ItemsSource | End With")]
    [DataRow("other.List = v", "other.List = v", DisplayName = "a class of the project's own")]
    public void AListThatAnotherModuleNames_IsItsItemsSource(string statement, string written)
    {
        static string Run(string line, string library)
            => $"Private Type Lists | List As Variant | End Type | Public Sub Run(v() As Variant, ByVal box As {library}.ComboBox, other As Lists) | {line} | End Sub";

        var (_, module, said) = FormPortObjectUseTests.AfterThePort("Public Sub Run() | End Sub", Run(statement, "MSForms"));

        Assert.AreEqual(Run(written, "RDForms"), module);
        Assert.AreEqual(string.Empty, said);
    }
}
