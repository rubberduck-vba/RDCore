using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// An assignment to a <c>Property Let</c> whose value parameter is an array gives the procedure a copy of the array: what it does to the parameter does not
/// reach the caller's array. Observed in Excel.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.4.3.8 Let Statement")]
[TestCategory("MS-VBAL 5.3.1.7 Property Declarations")]
public sealed class PropertyLetArrayValueTests
{
    private static string Program(params string[] lines)
        => StandardModule("Program", ["Option Explicit", .. lines]);

    private static async Task AssertPrintsAsync(IReadOnlyList<(string Name, string Source)> classes, string program, params string[] expected)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            CollectionAssert.AreEqual(expected, await RunAsync(classes, program, engine), engine.ToString());
        }
    }

    [TestMethod]
    [DataRow("Holder", "Long", "5", "99", DisplayName = "a Long(), early bound")]
    [DataRow("Object", "Long", "5", "99", DisplayName = "a Long(), late bound")]
    [DataRow("Holder", "Byte", "5", "99", DisplayName = "a Byte(), early bound")]
    [DataRow("Object", "Byte", "5", "99", DisplayName = "a Byte(), late bound")]
    [DataRow("Holder", "String", "\"five\"", "\"other\"", DisplayName = "a String(), early bound")]
    [DataRow("Object", "String", "\"five\"", "\"other\"", DisplayName = "a String(), late bound")]
    public async Task APropertyLet_ThatWritesItsArray_LeavesTheCallersArray(string declaredAs, string elementType, string held, string written)
    {
        var holder = ClassModule("Holder",
            $"Public Property Let P(v() As {elementType})",
            "    Debug.Print v(0)",
            $"    v(0) = {written}",
            "    Debug.Print v(0)",
            "End Property");
        var program = Program(
            "Public Sub Main()",
            $"    Dim h As {declaredAs}",
            "    Set h = New Holder",
            $"    Dim a() As {elementType}",
            "    ReDim a(0)",
            $"    a(0) = {held}",
            "    h.P = a",
            "    Debug.Print a(0)",
            "End Sub");

        await AssertPrintsAsync([("Holder", holder)], program, held.Trim('"'), written.Trim('"'), held.Trim('"'));
    }

    [TestMethod]
    [DataRow("Holder", DisplayName = "early bound")]
    [DataRow("Object", DisplayName = "late bound")]
    public async Task APropertyLet_IsGivenAnArrayOfObjects(string declaredAs)
    {
        var holder = ClassModule("Holder",
            "Public Property Let P(v() As Collection)",
            "    Debug.Print v(0).Count",
            "End Property");
        var program = Program(
            "Public Sub Main()",
            $"    Dim h As {declaredAs}",
            "    Set h = New Holder",
            "    Dim a() As Collection",
            "    ReDim a(0)",
            "    Set a(0) = New Collection",
            "    a(0).Add 1",
            "    h.P = a",
            "    Debug.Print a(0).Count",
            "End Sub");

        await AssertPrintsAsync([("Holder", holder)], program, "1", "1");
    }

    [TestMethod]
    public async Task APropertyLet_OfAStandardModule_KeepsTheArrayItIsAssigned()
    {
        var program = Program(
            "Private mItems() As Long",
            "Public Property Get Items() As Long()",
            "    Items = mItems",
            "End Property",
            "Public Property Let Items(value() As Long)",
            "    mItems = value",
            "End Property",
            "Public Sub Main()",
            "    Dim a() As Long",
            "    ReDim a(2)",
            "    a(1) = 7",
            "    Items = a",
            "    Dim b() As Long",
            "    b = Items",
            "    Debug.Print b(1)",
            "End Sub");

        await AssertPrintsAsync([], program, "7");
    }

    [TestMethod]
    public async Task APropertyLet_GivenAnArrayOfAnotherTypeLateBound_IsATypeMismatch()
    {
        var holder = ClassModule("Holder",
            "Public Property Let P(v() As Long)",
            "    Debug.Print \"entered\"",
            "End Property");
        var program = Program(
            "Public Sub Main()",
            "    Dim h As Object",
            "    Set h = New Holder",
            "    Dim a() As Integer",
            "    ReDim a(0)",
            "    On Error Resume Next",
            "    h.P = a",
            "    Debug.Print Err.Number",
            "End Sub");

        await AssertPrintsAsync([("Holder", holder)], program, "13");
    }
}
