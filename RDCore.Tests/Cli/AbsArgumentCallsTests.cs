using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// MS-VBAL §5.3.1.11, §6.1.2.10.1.1: the argument of <c>Abs</c> is evaluated once, whatever it is, and the absolute value of the least value of a type
/// is decided by what that one evaluation gave and by whether the argument is declared a number or a <c>Variant</c>.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 6.1.2.10 Math")]
public sealed class AbsArgumentCallsTests
{
    [TestMethod]
    [DataRow("v = Abs(VarInteger()) ;; Debug.Print v ;; Debug.Print TypeName(v)", "32768|Long|e0 n1", DisplayName = "a Variant Integer")]
    [DataRow("v = Abs(VarLong()) ;; Debug.Print v ;; Debug.Print TypeName(v)", "2147483648|Double|e0 n1", DisplayName = "a Variant Long")]
    [DataRow("v = Abs(VarLongLong()) ;; Debug.Print v ;; Debug.Print TypeName(v)", "9.22337203685478E+18|Double|e0 n1", DisplayName = "a Variant LongLong")]
    [DataRow("Debug.Print Abs(TypedInteger())", "e6 n1", DisplayName = "As Integer")]
    [DataRow("Debug.Print Abs(TypedLong())", "e6 n1", DisplayName = "As Long")]
    [DataRow("Debug.Print Abs(TypedLongLong())", "e6 n1", DisplayName = "As LongLong")]
    [DataRow("Debug.Print VBA.Abs(VarInteger())", "32768|e0 n1", DisplayName = "VBA.Abs of a Variant")]
    [DataRow("Debug.Print VBA.Abs(TypedLong())", "e6 n1", DisplayName = "VBA.Abs, As Long")]
    [DataRow("v = Abs(LeastThenFive()) ;; Debug.Print v", "32768|e0 n1", DisplayName = "another value the second time")]
    [DataRow("Debug.Print Abs(VarInteger()) + 1", "32769|e0 n1", DisplayName = "in an expression")]
    [DataRow("If Abs(VarInteger()) > 0 Then Debug.Print \"yes\"", "yes|e0 n1", DisplayName = "in a condition")]
    [DataRow("PrintIt Abs(VarInteger())", "32768|e0 n1", DisplayName = "as an argument")]
    [DataRow("Dim d As Double ;; d = 7 ;; d = Abs(TypedLong()) ;; Debug.Print d", "7|e6 n1", DisplayName = "into a Double")]
    public async Task TheArgument_IsEvaluatedOnce(string body, string expected)
        => await AssertPrintedInEitherEngineAsync(body, expected);

    // no call to count: what the argument is declared as is all that tells a number from a Variant, the library being given a Variant either way.
    [TestMethod]
    [DataRow("Dim a(1) As Long ;; a(1) = &H80000000 ;; Debug.Print Abs(a(1))", "e6 n0", DisplayName = "an element of a Long array")]
    [DataRow("Dim p As Pair ;; p.First = &H80000000 ;; Debug.Print Abs(p.First)", "e6 n0", DisplayName = "a Long field of a record")]
    [DataRow("Dim h As New Holder ;; Debug.Print Abs(h.Smallest)", "e6 n0", DisplayName = "a Long property of a class")]
    [DataRow("Stored = &H80000000 ;; Debug.Print Abs(Stored)", "e6 n0", DisplayName = "a variable of another module")]
    [DataRow("Dim c As Colour ;; c = &H80000000 ;; Debug.Print Abs(c)", "e6 n0", DisplayName = "an Enum variable")]
    [DataRow("Debug.Print Abs(Darkest)", "-2147483648|e0 n0", DisplayName = "an Enum member, a constant")]
    [DataRow("Dim l As Long ;; l = &H80000000 ;; Debug.Print Abs(Number:=l)", "e6 n0", DisplayName = "a named argument")]
    [DataRow("Dim w(1) As Variant ;; w(1) = CInt(-32767) - 1 ;; Debug.Print Abs(w(1))", "32768|e0 n0", DisplayName = "an element of a Variant array")]
    [DataRow("v = CLng(-2147483647) - 1 ;; Debug.Print Abs(v + 0)", "2147483648|e0 n0", DisplayName = "an operation of a Variant")]
    [DataRow("u = CInt(-32767) - 1 ;; Debug.Print Abs(u)", "32768|e0 n0", DisplayName = "a variable nothing declares")]
    [DataRow("Const One = 1 ;; Dim i As Integer ;; i = -32767 ;; Debug.Print Abs(i - One)", "e6 n0", DisplayName = "an Integer less an untyped Const")]
    [DataRow("Const One = 1 ;; Dim l As Long ;; l = -2147483647 ;; Debug.Print Abs(l - One)", "e6 n0", DisplayName = "a Long less an untyped Const")]
    [DataRow("Dim i As Integer ;; i = -32767 ;; Debug.Print Abs(i - ModuleOne)", "e6 n0", DisplayName = "an untyped Const of the module")]
    [DataRow("Dim i As Integer ;; i = -32767 ;; Debug.Print Abs(i - Store.SharedOne)", "e6 n0", DisplayName = "an untyped Const of another module")]
    [DataRow("Dim i As Integer ;; i = -32767 ;; Debug.Print Abs((i + -ModuleOne) * ModuleOne)", "e6 n0", DisplayName = "operations of them, nested")]
    [DataRow("Const K = &H80000000 ;; Debug.Print Abs(-K)", "-2147483648|e0 n0", DisplayName = "a negated untyped Const, a constant")]
    public async Task WhatTheArgumentIsDeclaredAs_DecidesTheResult(string body, string expected)
        => await AssertPrintedInEitherEngineAsync(body, expected);

    private static async Task AssertPrintedInEitherEngineAsync(string body, string expected)
    {
        var program = StandardModule("Program",
        [
            "Private n As Long",
            "Private Const ModuleOne = 1",
            "Private Enum Colour",
            "    Darkest = &H80000000",
            "End Enum",
            "Private Type Pair",
            "    First As Long",
            "End Type",
            "Private Function VarInteger() As Variant",
            "    n = n + 1",
            "    VarInteger = CInt(-32767) - 1",
            "End Function",
            "Private Function VarLong() As Variant",
            "    n = n + 1",
            "    VarLong = CLng(-2147483647) - 1",
            "End Function",
            "Private Function VarLongLong() As Variant",
            "    n = n + 1",
            "    VarLongLong = CLngLng(-9223372036854775807^ - 1)",
            "End Function",
            "Private Function TypedInteger() As Integer",
            "    n = n + 1",
            "    TypedInteger = &H8000",
            "End Function",
            "Private Function TypedLong() As Long",
            "    n = n + 1",
            "    TypedLong = &H80000000",
            "End Function",
            "Private Function TypedLongLong() As LongLong",
            "    n = n + 1",
            "    TypedLongLong = CLngLng(-9223372036854775807^ - 1)",
            "End Function",
            "Private Function LeastThenFive() As Variant",
            "    n = n + 1",
            "    If n = 1 Then LeastThenFive = CInt(-32767) - 1 Else LeastThenFive = 5",
            "End Function",
            "Private Sub PrintIt(ByVal x As Variant)",
            "    Debug.Print x",
            "End Sub",
            "Public Sub Main()",
            "    On Error Resume Next",
            "    Dim v As Variant",
            "    " + string.Join("\r\n    ", body.Split(" ;; ")),
            "    Debug.Print \"e\" & Err.Number & \" n\" & n",
            "End Sub",
        ]);
        (string, string)[] classes = [("Holder", ClassModule("Holder", "Public Property Get Smallest() As Long", "    Smallest = &H80000000", "End Property"))];
        (string, string)[] modules = [("Store", StandardModule("Store", "Public Stored As Long", "Public Const SharedOne = 1"))];

        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var observed = string.Join("|", (await RunAsync(classes, modules, program, engine)).Select(line => line.Trim()));
            Assert.AreEqual(expected, observed, $"{engine}, which printed {observed}");
        }
    }
}
