using RDCore.Runtime.Compiled;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Cli;

/// <summary>
/// A call given a <c>String</c> inside an expression is made by compiled code, whether the parameter is passed by reference or by value, and so is what a
/// function of the standard library reads of a <c>String</c> beside it: the program does what the interpreter does. The cells an activation holds its
/// <c>String</c>s in hold nothing of the call before.
/// </summary>
[TestClass]
public sealed class CompiledTextCallTests
{
    private const string Callees = """
        Private Held As String
        Private Function IsPear(C As String) As Boolean
            IsPear = (C = "pear")
        End Function
        Private Function Grown(C As String) As Long
            C = C & "+"
            Grown = Len(C)
        End Function
        Private Function Marked(C As String) As String
            C = C & "*"
            Marked = C
        End Function
        Private Function Answer(C As String) As Variant
            C = C & "!"
            Answer = "-1"
        End Function
        Private Function GrownHeld() As Long
            Held = Held & "+"
            GrownHeld = Len(Held)
        End Function
        Private Function Twice(ByVal C As String) As String
            Dim L As String, I As Long
            For I = 1 To 2
                L = L & C
            Next
            Twice = L
        End Function
        Private Function Addressed(C As String) As Boolean
            Addressed = VarPtr(C) <> 0
            C = C & "@"
        End Function
        Private Function AddressedLocal() As Long
            Dim L As String
            L = L & "q"
            If Addressed(L) Then AddressedLocal = Len(L)
        End Function

        """;

    [TestMethod]
    [DataRow("If IsPear(s) Then n = 1", "1 | pear |  |", DisplayName = "a variable given by reference")]
    [DataRow("Held = \"pear\" : If IsPear(Held) Then n = 1", "1 | pear |  |", DisplayName = "a variable of the module given by reference")]
    [DataRow("If IsPear(Mid$(\"a pear\", 3)) Then n = 1", "1 | pear |  |", DisplayName = "what a function of the library returns")]
    [DataRow("t = Marked(s) & s", "0 | pear* | pear*pear* |", DisplayName = "a variable read after the call that wrote it")]
    [DataRow("t = s & Marked(s)", null, DisplayName = "a variable written before the call that writes it")]
    [DataRow("If Marked(s) = s Then n = 1", "1 | pear* |  |", DisplayName = "a comparison with the variable the call wrote")]
    [DataRow("n = Len(s) * 10 + Grown(s)", "45 | pear+ |  |", DisplayName = "a length read before the call that changes it")]
    [DataRow("Held = \"abc\" : n = Len(Held) * 10 + GrownHeld()", "34 | pear |  |", DisplayName = "a length of a variable of the module")]
    [DataRow("n = Len(s) * 1.5 + Grown(s)", "11 | pear+ |  |", DisplayName = "a length read for a Double before the call that changes it")]
    // what was read before the call the interpreter goes on after is what it is given.
    [DataRow("n = (Len(s) + 1.5) * Answer(s)", "-6 | pear! |  |", DisplayName = "a length and more, read before a call the interpreter goes on after")]
    // InStr returns a Variant: a Long it holds that overflows is a Double (RD-VBAL §5.6.9.3), and divided by 0 it assigns nothing (RD-VBAL §5.4.3.8).
    [DataRow("t = \"z\" : n = (InStr(t, \"z\") + 2147483647) * 0 * Answer(s)", "0 | pear! | z |", DisplayName = "a sum past a Long, of what a function of the library returned")]
    [DataRow("On Error Resume Next : Dim d As Double : d = 5 : d = (1 - Grown(s)) / InStr(t, \"z\") : n = d", "5 | pear+ |  |", DisplayName = "a division by the 0 a function of the library returned")]
    // the call returns a String in a Variant, which the interpreter goes on with: the comparison made before the call is not made again.
    [DataRow("If s = \"pear\" And Answer(s) Then n = 1 Else n = 2", "1 | pear! |  |", DisplayName = "a comparison made before a call the interpreter goes on after")]
    [DataRow("t = Twice(\"ab\") & Twice(\"c\") & Twice(vbNullString)", "0 | pear | ababcc |", DisplayName = "a local empty as each call begins")]
    [DataRow("t = Twice(Marked(s) & s)", "0 | pear* | pear*pear*pear*pear* |", DisplayName = "a call given the text of a call")]
    // the inner call wrote the variable once, whatever fails after it.
    [DataRow("On Error Resume Next : t = Twice(Marked(s) & Mid$(s, 0))", "0 | pear* |  |", DisplayName = "a text that fails after its call")]
    [DataRow("n = Grown(s) + Grown(\"x\") + Grown(s)", "13 | pear++ |  |", DisplayName = "a parameter given a variable, then a value, then the variable")]
    [DataRow("If Addressed(\"x\") And Addressed(s) And Addressed(\"y\") Then n = 1", "1 | pear@ |  |", DisplayName = "a parameter whose address is taken")]
    [DataRow("n = AddressedLocal() * 10 + AddressedLocal()", "22 | pear |  |", DisplayName = "a local whose address is taken, in each of two calls")]
    public async Task ACallGivenAString_InsideAnExpression_IsWhatTheInterpreterMakes(string statement, string? printed)
    {
        var compiled = await AssertAlikeAsync(statement);
        if (printed is not null)
        {
            StringAssert.Contains(compiled.Observed, printed);
            Assert.IsEmpty(compiled.Compiled["Outer"].Stepped, string.Join("; ", compiled.Compiled["Outer"].Stepped.Select(reason => $"{reason.Kind} {reason.Detail}")));
        }
    }

    private static async Task<CompiledNestedCallTests.Run> AssertAlikeAsync(string statement)
    {
        CompiledExecutionTests.RequirePayloads();
        var program = Callees.ReplaceLineEndings("\r\n") + string.Join("\r\n",
            "Public Sub Main()",
            "    Outer",
            "End Sub",
            "Private Sub Outer()",
            "    Dim s As String, t As String, n As Long",
            "    s = \"pear\"",
            $"    {statement}",
            "    Debug.Print n; \"| \"; s; \" | \"; t; \" |\"",
            "End Sub",
            "");
        var interpreted = await CompiledNestedCallTests.RunAsync(program, VBExecutionEngine.Interpreter);
        var compiled = await CompiledNestedCallTests.RunAsync(program, VBExecutionEngine.Compiled);

        Assert.AreEqual(interpreted.Observed, compiled.Observed);
        return compiled;
    }
}
