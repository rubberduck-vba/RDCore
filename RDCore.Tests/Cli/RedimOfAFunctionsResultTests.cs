using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §5.3.1</strong>: the name of a function, in its own body, is its result variable, which a <c>ReDim</c> and an <c>Erase</c>
/// (<strong>§5.4.3.3-4</strong>) act on as they do on any variable declared as an array or a <c>Variant</c>.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.4.3.3 ReDim")]
[TestCategory("MS-VBAL 5.4.3.4 Erase")]
public sealed class RedimOfAFunctionsResultTests
{
    private const string Filled = "Dim a() As Long: ReDim a(1): a(1) = 7: Items = a";

    [TestMethod]
    [DataRow("ReDim Items(2)", "2/0/0", DisplayName = "ReDim")]
    [DataRow(Filled + ": ReDim Items(1 To 3)", "3/0/0", DisplayName = "ReDim of a result already assigned")]
    [DataRow(Filled + ": ReDim Preserve Items(3)", "3/7/0", DisplayName = "ReDim Preserve")]
    [DataRow("ReDim Items(4): ReDim Items(2)", "2/0/0", DisplayName = "the last of two")]
    [DataRow(Filled + ": Erase Items", "-1/0/9", DisplayName = "Erase")]
    public Task AnArrayResult_IsWhatTheStatementMakesOfIt(string body, string expected)
        => AssertBothEnginesAsync(expected,
            "Private Function Items() As Long()",
            "    " + body,
            "End Function",
            "Public Sub Main()",
            "    Dim r() As Long, last As Long, element As Long",
            "    r = Items",
            "    last = -1",
            "    On Error Resume Next",
            "    last = UBound(r)",
            "    If Err.Number = 0 Then element = r(1)",
            "    Debug.Print last & \"/\" & element & \"/\" & Err.Number",
            "End Sub");

    [TestMethod]
    [DataRow("Private Function Items() As Variant", "End Function", "ReDim Items(2)", "Variant() 2", DisplayName = "a Variant result")]
    [DataRow("Private Function Items() As Variant", "End Function", "ReDim Items(2) As Long", "Long() 2", DisplayName = "a Variant result, As Long")]
    [DataRow("Private Property Get Items() As Long()", "End Property", "ReDim Items(2)", "Long() 2", DisplayName = "a Property Get")]
    public Task AResultOfAnotherKind_IsReDimensioned(string header, string end, string body, string expected)
        => AssertBothEnginesAsync(expected,
            header,
            "    " + body,
            end,
            "Public Sub Main()",
            "    Dim v As Variant",
            "    v = Items",
            "    Debug.Print TypeName(v) & \" \" & UBound(v)",
            "End Sub");

    [TestMethod]
    public Task TheResultOfACallInACall_IsTheInnerCallsOwn()
        => AssertBothEnginesAsync("3/1",
            "Private inner As Long",
            "Private Function Items(ByVal n As Long) As Long()",
            "    ReDim Items(n)",
            "    If n = 3 Then inner = UBound(Items(1))",
            "End Function",
            "Public Sub Main()",
            "    Dim last As Long",
            "    last = UBound(Items(3))",
            "    Debug.Print last & \"/\" & inner",
            "End Sub");

    private static async Task AssertBothEnginesAsync(string expected, params string[] program)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var printed = await ModuleWorkspace.RunAsync([], [], ModuleWorkspace.StandardModule("Program", program), engine);

            CollectionAssert.AreEqual(new[] { expected }, printed, $"{engine}: {string.Join(" | ", printed)}");
        }
    }
}
