using RDCore.Runtime.Compiled;
using static RDCore.Tests.Cli.CompiledDirectCallTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// <c>VarPtr</c> of a record parameter passed by reference is the address of the caller's variable, however the call is made: the parameter is a second name
/// for the variable (MS-VBAL §5.3.1.11).
/// </summary>
[TestClass]
public sealed class RecordArgumentAddressTests
{
    private const string Rec = "Private Type TRec\r\n    X As Long\r\n    Y As Long\r\nEnd Type\r\n";

    [TestMethod]
    public async Task ARecordGivenByReference_HasTheAddressOfTheCallersVariable()
    {
        var probed = await CompiledErrorHandlingTests.AssertAlikeAsync(Rec + Program(
            "Private First As LongPtr",
            "Public Sub Main()",
            "    Debug.Print Probed()",
            "End Sub",
            "Private Function Probed() As Long",
            "    Dim R As TRec",
            "    Dim I As Long",
            "    Dim N As Long",
            "    R.X = 5",
            "    For I = 1 To 3",
            "        N = Probe(R)",
            "        Probed = Probed * 10 + N",
            "    Next",
            "    N = Passed(R)",
            "    Probed = Probed * 10 + N",
            "    N = Twice(R, R)",
            "    Probed = Probed * 10 + N",
            "    If VarPtr(R) = First Then Probed = Probed * 10 + 1 Else Probed = Probed * 10 + 2",
            "End Function",
            "Private Function Probe(ByRef T As TRec) As Long",
            "    If First = 0 Then First = VarPtr(T)",
            "    If VarPtr(T) = First Then Probe = 1 Else Probe = 2",
            "End Function",
            "Private Function Passed(ByRef T As TRec) As Long",
            "    Passed = Probe(T)",
            "End Function",
            "Private Function Twice(ByRef A As TRec, ByRef B As TRec) As Long",
            "    If VarPtr(A) = VarPtr(B) And VarPtr(A) = First Then Twice = 1 Else Twice = 2",
            "End Function"), "Probed", recoveries: 1, expected: "| 111111 |");

        AssertCalls(5, (probed.Body!.DirectCalls, probed.Body.IndirectCalls));
    }

    // Probed takes the address, then gives its record to Passed, which gives its parameter on to Probe. The calls counted are Passed's: a record in a record
    // is read at its address in a binding that knows none, so it is given on through the invoker. -1: an element's binding is direct or not, either way right.
    [TestMethod]
    [DataRow("", "Dim R As TInner", "R", 0, DisplayName = "a local")]
    [DataRow("Private R As TInner", "", "R", 0, DisplayName = "a module's")]
    [DataRow("", "Static R As TInner", "R", 0, DisplayName = "a Static")]
    [DataRow("", "Dim R As TOuter", "R.I", 2, DisplayName = "a record in a record")]
    [DataRow("Private A(1 To 3) As TInner", "", "A(2)", -1, DisplayName = "an element")]
    [DataRow("Private A(1 To 3) As TOuter", "", "A(2).I", 2, DisplayName = "a record in an element")]
    public async Task ARecordGivenOn_HasTheAddressOfTheFirstCallersVariable(string module, string local, string argument, int indirect)
    {
        var compiled = await CompiledErrorHandlingTests.AssertAlikeAsync(Program(
            "Private Type TInner",
            "    X As Long",
            "    S As String",
            "End Type",
            "Private Type TOuter",
            "    N As Long",
            "    I As TInner",
            "End Type",
            "Private First As LongPtr",
            module,
            "Public Sub Main()",
            "    Debug.Print Probed()",
            "End Sub",
            "Private Function Probed() As Long",
            "    " + local,
            "    Dim N As Long",
            $"    First = VarPtr({argument})",
            $"    N = Passed({argument})",
            "    Probed = N",
            $"    N = Passed({argument})",
            "    Probed = Probed * 10 + N",
            "End Function",
            "Private Function Passed(ByRef T As TInner) As Long",
            "    Passed = Probe(T)",
            "End Function",
            "Private Function Probe(ByRef T As TInner) As Long",
            "    If VarPtr(T) = First Then Probe = 1 Else Probe = 2",
            "End Function"), expected: "| 11 |");

        var passed = compiled["Passed"].Body;
        Assert.IsNotNull(passed);
        if (indirect >= 0)
        {
            AssertCalls(2, (passed.DirectCalls, passed.IndirectCalls), indirect);
        }
        else if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.AreEqual(2L, passed.DirectCalls + passed.IndirectCalls);
        }
    }

    [TestMethod]
    public async Task AnAddressTakenInACallStatement_IsTheCallersVariables()
    {
        var compiled = await CompiledErrorHandlingTests.AssertAlikeAsync(Rec + Program(
            "Private First As LongPtr",
            "Private Same As Long",
            "Public Sub Main()",
            "    Debug.Print Probed()",
            "End Sub",
            "Private Function Probed() As Long",
            "    Dim R As TRec, I As Long",
            "    First = VarPtr(R)",
            "    For I = 1 To 3",
            "        Bump R",
            "    Next",
            "    Probed = R.X * 10 + Same",
            "End Function",
            "Private Sub Bump(ByRef T As TRec)",
            "    T.X = T.X + 1",
            "    Keep VarPtr(T)",
            "    Keep VarPtr(T.Y) - 4",
            "End Sub",
            "Private Sub Keep(ByVal At As LongPtr)",
            "    If At = First Then Same = Same + 1",
            "End Sub"), expected: "| 36 |");

        var probed = compiled["Probed"].Body;
        Assert.IsNotNull(probed);
        AssertCalls(3, (probed.DirectCalls, probed.IndirectCalls));
    }

    [TestMethod]
    public async Task ARecordGivenDownARecursion_KeepsItsAddress()
    {
        var compiled = await CompiledErrorHandlingTests.AssertAlikeAsync(Rec + Program(
            "Private First As LongPtr",
            "Public Sub Main()",
            "    Debug.Print Probed()",
            "End Sub",
            "Private Function Probed() As Long",
            "    Dim R As TRec",
            "    First = VarPtr(R)",
            "    Probed = Down(R, 3)",
            "End Function",
            "Private Function Down(ByRef T As TRec, ByVal N As Long) As Long",
            "    If N = 0 Then",
            "        If VarPtr(T) = First Then Down = 1 Else Down = 2",
            "        Exit Function",
            "    End If",
            "    Down = Down(T, N - 1)",
            "End Function"), expected: "| 1 |");

        CompiledBody probed = compiled["Probed"].Body!, down = compiled["Down"].Body!;
        AssertCalls(4, (probed.DirectCalls + down.DirectCalls, probed.IndirectCalls + down.IndirectCalls));
    }
}
