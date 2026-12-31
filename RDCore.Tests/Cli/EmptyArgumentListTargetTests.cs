using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL 5.6.13.1</strong> An array declared as one, written with an empty argument list as the target of an assignment, is the array itself:
/// <c>a() = b</c> is <c>a = b</c>.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.6.13.1 Index Expressions")]
public sealed class EmptyArgumentListTargetTests
{
    private static readonly VBExecutionEngine[] Engines = [VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled];

    private static string Program(params string[] body) => string.Join("\r\n",
        "Attribute VB_Name = \"Program\"",
        "Option Explicit",
        "Private Type TRec",
        "    Items() As Long",
        "End Type",
        "Private m() As Long",
        "Public Sub Main()",
        "    Dim f(2) As Long, b() As Long, r As TRec, rs(1) As TRec",
        "    ReDim b(1): b(1) = 77",
        "    " + string.Join("\r\n    ", body),
        "End Sub",
        "Private Function Made() As Long()",
        "    Dim made1(3) As Long",
        "    made1(3) = 5",
        "    Made = made1",
        "End Function",
        "Private Sub Take(ByRef p() As Long, ByRef source() As Long)",
        "    p() = source",
        "End Sub",
        string.Empty);

    private static async Task AssertPrints(string[] printed, string program)
    {
        foreach (var engine in Engines)
        {
            var output = await RunProgramFirstAsync([], [], program, engine);

            CollectionAssert.AreEqual(printed, output, $"{engine}: {string.Join(" / ", output)}");
        }
    }

    [TestMethod]
    [DataRow(new[] { "Dim a() As Long", "a() = b()", "Debug.Print UBound(a) & \" \" & a(1)" }, "1 77", DisplayName = "a local array")]
    [DataRow(new[] { "Dim a() As Long", "a() = Made()", "Debug.Print UBound(a) & \" \" & a(3)" }, "3 5", DisplayName = "a function's array")]
    [DataRow(new[] { "Dim a() As String", "a() = Split(\"x,y\", \",\")", "Debug.Print UBound(a) & \" \" & a(1)" }, "1 y", DisplayName = "Strings, from Split")]
    [DataRow(new[] { "Dim a() As Byte", "a() = \"ab\"", "Debug.Print UBound(a) & \" \" & a(2)" }, "3 98", DisplayName = "Bytes, given a String")]
    [DataRow(new[] { "Dim a() As Variant", "a() = Array(1, 2)", "Debug.Print UBound(a) & \" \" & a(1)" }, "1 2", DisplayName = "Variants")]
    [DataRow(new[] { "Dim a() As Object, c(1) As Object", "Set c(1) = New Collection", "a() = c()", "Debug.Print UBound(a) & \" \" & TypeName(a(1))" }, "1 Collection", DisplayName = "objects")]
    [DataRow(new[] { "Dim a() As TRec", "rs(1).Items = b", "a() = rs()", "Debug.Print UBound(a) & \" \" & a(1).Items(1)" }, "1 77", DisplayName = "records")]
    [DataRow(new[] { "m() = b()", "Debug.Print UBound(m) & \" \" & m(1)" }, "1 77", DisplayName = "a module variable")]
    [DataRow(new[] { "Program.m() = b()", "Debug.Print UBound(m) & \" \" & m(1)" }, "1 77", DisplayName = "named through its module")]
    [DataRow(new[] { "r.Items() = b()", "Debug.Print UBound(r.Items) & \" \" & r.Items(1)" }, "1 77", DisplayName = "a field of a record")]
    [DataRow(new[] { "With r", ".Items() = b()", "End With", "Debug.Print UBound(r.Items) & \" \" & r.Items(1)" }, "1 77", DisplayName = "a field through With")]
    [DataRow(new[] { "rs(1).Items() = b()", "Debug.Print UBound(rs(1).Items) & \" \" & rs(1).Items(1)" }, "1 77", DisplayName = "a field of an element")]
    [DataRow(new[] { "f()(1) = 5", "Debug.Print f(1)" }, "5", DisplayName = "an element of the array itself")]
    [DataRow(new[] { "Dim a() As Long", "Take a(), b()", "Debug.Print UBound(a) & \" \" & a(1)" }, "1 77", DisplayName = "a ByRef array parameter")]
    public async Task ADeclaredArray_AssignedWithAnEmptyArgumentList_IsTheArrayAssigned(string[] body, string printed)
        => await AssertPrints([printed], Program(body));

    // a Variant is not declared as an array: it keeps its array, and the empty argument list has no subscript.
    [TestMethod]
    public async Task AVariantHoldingAnArray_AssignedAnArrayWithAnEmptyArgumentList_IsASubscriptOutOfRange()
        => await AssertPrints(["9 2"], Program(
            "Dim v As Variant", "v = Array(1, 2, 3)", "On Error Resume Next", "v() = b()", "Debug.Print Err.Number & \" \" & UBound(v)"));

    // `f() = b` is refused as `f = b` is, a fixed-size array being no target of an array; `b() = 5` as `b = 5` is, a number being no array.
    [TestMethod]
    [DataRow("f = b", "f() = b", DisplayName = "a fixed-size array assigned")]
    [DataRow("b = 5", "b() = 5", DisplayName = "a number assigned to a dynamic array")]
    public async Task AnAssignmentMsVbaRefuses_WithAnEmptyArgumentList_IsRefusedAsWithoutIt(string bareStatement, string writtenStatement)
    {
        var bare = await LoadErrorsAsync([], Program(bareStatement));
        var written = await LoadErrorsAsync([], Program(writtenStatement));

        Assert.ContainsSingle(bare);
        CollectionAssert.AreEqual(bare, written, string.Join(" / ", written));
    }
}
