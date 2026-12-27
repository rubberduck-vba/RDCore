using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// MS-VBAL §5.3.1.11: MS-VBA refuses a number or a <c>String</c> given to a parameter declared as a class or as <c>Object</c> at compile time.
/// </summary>
/// <remarks>
/// Each refused argument, and each run-time error, is what MS-VBA reported for it in Excel (64-bit). An argument given by name, and a Function in an
/// expression, were observed there with a Variant variable given ByRef; a number given either way is held to the same rule, and is not observed there. The
/// array elements that compile are not observed there either: they are the neighbours of the refused element, and compile as they did before it was refused.
/// </remarks>
[TestClass]
[TestCategory("MS-VBAL 5.3.1.11 Procedure invocation argument processing")]
public sealed class ObjectParameterValueErrorTests
{
    private static readonly (string Name, string Source)[] Classes =
    [
        ("Widget", ClassModule("Widget", "Option Explicit")),
        ("Other", ClassModule("Other", "Option Explicit")),
        ("Host", ClassModule("Host", "Option Explicit",
            "Public Sub M(ByVal w As Widget)", "End Sub",
            "Public Sub RO(ByRef x As Object)", "End Sub")),
    ];

    private static string Program(string body, params string[] procedures) => StandardModule("Program",
        [
            "Option Explicit",
            "Private Sub ValThing(ByVal x As Widget)", "End Sub",
            "Private Sub ValObj(ByVal x As Object)", "End Sub",
            "Private Sub RefThing(ByRef x As Widget)", "End Sub",
            "Private Sub RefObj(ByRef x As Object)", "End Sub",
            "Private Sub MayThing(Optional ByVal x As Widget)", "End Sub",
            "Private Function Ask(ByVal x As Object) As Long", "End Function",
            "Private Function AskRef(ByRef x As Object) As Long", "End Function",
            "Private Function VarFive() As Variant", "    VarFive = 5", "End Function",
            .. procedures,
            "Public Sub Main()",
            "    " + string.Join("\r\n    ", body.Split(" ;; ")),
            "End Sub",
        ]);

    [TestMethod]
    [DataRow("ValThing 5", DisplayName = "a number, ByVal, a class")]
    [DataRow("ValThing \"x\"", DisplayName = "a String, ByVal, a class")]
    [DataRow("ValObj 5", DisplayName = "a number, ByVal, Object")]
    [DataRow("ValObj \"x\"", DisplayName = "a String, ByVal, Object")]
    [DataRow("ValObj 100000", DisplayName = "a Long literal")]
    [DataRow("Dim n As Long ;; ValThing n", DisplayName = "a Long variable, ByVal, a class")]
    [DataRow("Dim n As Long ;; ValObj n", DisplayName = "a Long variable, ByVal, Object")]
    [DataRow("RefThing 5", DisplayName = "a number, ByRef, a class")]
    [DataRow("RefObj \"x\"", DisplayName = "a String, ByRef, Object")]
    [DataRow("MayThing 5", DisplayName = "an Optional parameter")]
    [DataRow("ValThing x:=5", DisplayName = "a named argument")]
    [DataRow("Debug.Print Ask(5)", DisplayName = "a Function in an expression")]
    [DataRow("Dim h As New Host ;; h.M 5", DisplayName = "a method through a class variable")]
    public async Task ANumberOrAString_GivenToAnObjectParameter_IsATypeMismatch(string body)
        => StringAssert.Contains(string.Join(" / ", await LoadErrorsAsync(Classes, Program(body))), "Type mismatch");

    [TestMethod]
    [DataRow("Dim n As Long ;; RefThing n", DisplayName = "a Long variable, a class")]
    [DataRow("Dim n As Long ;; RefObj n", DisplayName = "a Long variable, Object")]
    [DataRow("Dim v As Variant ;; RefObj v", DisplayName = "a Variant variable, Object")]
    [DataRow("Dim h As New Host, v As Variant ;; h.RO v", DisplayName = "a Variant variable, a method through a class variable")]
    [DataRow("Dim a(1) As Variant ;; RefThing a(0)", DisplayName = "an element of a Variant array, a class")]
    [DataRow("Dim a(1) As Variant ;; RefObj a(0)", DisplayName = "an element of a Variant array, Object")]
    [DataRow("Dim v As Variant ;; RefObj x:=v", DisplayName = "a Variant variable given by name")]
    [DataRow("Dim v As Variant, n As Long ;; n = AskRef(v)", DisplayName = "a Variant variable given to a Function in an expression")]
    public async Task AVariableThatIsNoObject_GivenByRefToAnObjectParameter_IsAByRefArgumentTypeMismatch(string body)
        => StringAssert.Contains(string.Join(" / ", await LoadErrorsAsync(Classes, Program(body))), "ByRef argument type mismatch");

    [TestMethod]
    [DataRow("RefThing p(0)", DisplayName = "a class")]
    [DataRow("RefObj p(0)", DisplayName = "Object")]
    public async Task AParamArrayElement_GivenByRefToAnObjectParameter_IsAByRefArgumentTypeMismatch(string call)
        => StringAssert.Contains(
            string.Join(" / ", await LoadErrorsAsync(
                Classes, Program("Pass New Widget", "Private Sub Pass(ParamArray p() As Variant)", "    " + call, "End Sub"))),
            "ByRef argument type mismatch");

    [TestMethod]
    [DataRow("ValObj Empty ;; ValThing Null ;; RefObj Empty ;; RefThing Null", DisplayName = "Empty and Null")]
    [DataRow("RefObj Nothing ;; RefThing Nothing ;; MayThing", DisplayName = "Nothing, and an argument left out")]
    [DataRow("ValThing VarFive() ;; RefObj VarFive()", DisplayName = "what a function returns as Variant")]
    [DataRow("RefThing New Widget ;; ValThing New Other ;; RefObj New Other", DisplayName = "an object, of the class or of another")]
    [DataRow("Dim v As Variant ;; ValThing v ;; ValObj v", DisplayName = "a Variant variable, ByVal")]
    [DataRow("Dim a(1) As Variant ;; ValThing a(0) ;; ValObj a(0)", DisplayName = "an element of a Variant array, ByVal")]
    [DataRow("Dim w(1) As Widget, o(1) As Object ;; RefThing w(0) ;; RefObj w(0) ;; RefObj o(0)", DisplayName = "an element of an array of objects")]
    [DataRow("Dim w As Widget, o As Object ;; RefObj w ;; RefThing o", DisplayName = "a class variable to Object, an Object variable to a class")]
    [DataRow("Dim o As Object ;; Set o = New Host ;; o.M 5", DisplayName = "a method called late")]
    public async Task WhatMsVbaCompiles_Compiles(string body)
    {
        var errors = await LoadErrorsAsync(Classes, Program(body));

        Assert.IsEmpty(errors, string.Join(" | ", errors));
    }

    [TestMethod]
    public async Task WhatCompiles_AndIsNoObjectOfTheParameter_IsAnErrorWhenTheCallRuns()
    {
        var program = Program("Dim v As Variant, o As Object ;; v = 5 ;; On Error Resume Next"
            + " ;; ValThing v ;; Debug.Print Err.Number ;; Err.Clear"
            + " ;; ValObj VarFive() ;; Debug.Print Err.Number ;; Err.Clear"
            + " ;; ValThing New Other ;; Debug.Print Err.Number ;; Err.Clear"
            + " ;; Set o = New Host ;; o.M 5 ;; Debug.Print Err.Number");
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var output = await RunAsync(Classes, program, engine);

            Assert.AreEqual("424 424 13 13", string.Join(" ", output.Select(line => line.Trim())), engine.ToString());
        }
    }
}
