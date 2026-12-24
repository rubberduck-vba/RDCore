using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// RD-VBAL §5.4.2.10, MS-VBAL §5.4.2.10: the selector of a <c>Select Case</c> is the value it had at the <c>Select</c>, whatever a <c>Case</c> does to the
/// variable, field or element it was read from. Each row runs on both engines.
/// </summary>
/// <remarks>
/// The rows of <see cref="AScalarSelector_AString_OrACall_IsReadOnce"/> are observed in Excel; the others follow from the same rule.
/// </remarks>
[TestClass]
public sealed class SelectCaseSelectorReadOnceTests
{
    private const string Declarations = """
        Attribute VB_Name = "Program"
        Option Explicit
        Private Type Rec
            N As Long
            S As String
        End Type
        Private r As Rec
        Private M(1) As Rec
        Private h As Holder
        Private f As String * 3
        Private names(1) As String
        Private m1 As Long
        Private fc As Long
        Private Function Bump(ByRef v As Long) As Long
            v = 2: Bump = 99
        End Function
        Private Function BumpV(ByRef v As Variant) As Long
            v = 2: BumpV = 99
        End Function
        Private Function BumpS(ByRef v As String) As Long
            v = "2": BumpS = 99
        End Function
        Private Function BumpM() As Long
            m1 = 2: BumpM = 99
        End Function
        Private Function F1() As Long
            fc = fc + 1: F1 = 1
        End Function
        Private Function Change() As String
            r.N = 2: r.S = "2": M(1).N = 2: M(1).S = "2": h.X = 2: h.S = "2": f = "2": names(1) = "2": m1 = 2
            Change = "99"
        End Function
        Private Function Given(v As Variant) As String
            Select Case v
                Case Change(): Given = "99"
                Case 1: Given = "old"
                Case 2: Given = "new"
            End Select
        End Function

        """;

    private const string Holder = "Public X As Long\r\nPublic S As String\r\n";

    private static async Task AssertBothAsync(string body, string expected)
    {
        CompiledExecutionTests.RequirePayloads();

        var program = Declarations + "Public Sub Main()\r\n"
            + "r.N = 1: r.S = \"1\": M(1).N = 1: M(1).S = \"1\": Set h = New Holder: h.X = 1: h.S = \"1\": f = \"1\": names(1) = \"1\": m1 = 1\r\n"
            + string.Join("\r\n", body.Split(" ;; ")) + "\r\nEnd Sub\r\n";

        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var printed = await RunAsync([("Holder", ClassModule("Holder", Holder))], program, engine);
            Assert.AreEqual(expected, string.Join("/", printed), engine.ToString());
        }
    }

    private static string Select(string selector, string changes, string first, string second)
        => $"Select Case {selector} ;; Case {changes}: Debug.Print \"99\" ;; Case {first}: Debug.Print \"old\" ;; Case {second}: Debug.Print \"new\" ;; End Select";

    [TestMethod]
    [DataRow("Dim i As Long: i = 1 ;; Select Case i ;; Case Bump(i): Debug.Print \"99\" ;; Case 1: Debug.Print \"old\" ;; Case 2: Debug.Print \"new\" ;; End Select", "old", DisplayName = "a local")]
    [DataRow("Select Case m1 ;; Case BumpM(): Debug.Print \"99\" ;; Case 1: Debug.Print \"old\" ;; Case 2: Debug.Print \"new\" ;; End Select", "old", DisplayName = "a module variable")]
    [DataRow("Dim i As Long: i = 1 ;; Select Case i ;; Case Bump(i), 1: Debug.Print \"old(list)\" ;; Case 2: Debug.Print \"new\" ;; End Select", "old(list)", DisplayName = "the second clause of a list")]
    [DataRow("Dim v As Variant: v = 1& ;; Select Case v ;; Case BumpV(v): Debug.Print \"99\" ;; Case 1: Debug.Print \"old\" ;; Case 2: Debug.Print \"new\" ;; End Select", "old", DisplayName = "a Variant")]
    [DataRow("Dim t As String: t = \"1\" ;; Select Case t ;; Case CStr(BumpS(t)): Debug.Print \"99\" ;; Case \"1\": Debug.Print \"old\" ;; Case \"2\": Debug.Print \"new\" ;; End Select", "old", DisplayName = "a String")]
    [DataRow("Dim a(0) As Long: a(0) = 1 ;; Select Case a(0) ;; Case Bump(a(0)): Debug.Print \"99\" ;; Case 1: Debug.Print \"old\" ;; Case 2: Debug.Print \"new\" ;; End Select", "old", DisplayName = "an element")]
    [DataRow("Dim i As Long: i = 1 ;; Select Case i ;; Case Is > Bump(i): Debug.Print \"99\" ;; Case 0 To 1: Debug.Print \"old\" ;; Case 2: Debug.Print \"new\" ;; End Select", "old", DisplayName = "Is and To")]
    [DataRow("Select Case F1() ;; Case 5 ;; Case 6 ;; Case 1: Debug.Print fc ;; End Select", "1", DisplayName = "a function is called once")]
    public async Task AScalarSelector_AString_OrACall_IsReadOnce(string body, string expected)
        => await AssertBothAsync(body, expected);

    [TestMethod]
    [DataRow("r.N", "1", "2", DisplayName = "a field of a record")]
    [DataRow("r.S", "\"1\"", "\"2\"", DisplayName = "a String field of a record")]
    [DataRow("M(1).N", "1", "2", DisplayName = "a field of an element")]
    [DataRow("M(1).S", "\"1\"", "\"2\"", DisplayName = "a String field of an element")]
    [DataRow("h.X", "1", "2", DisplayName = "a public variable of an object")]
    [DataRow("h.S", "\"1\"", "\"2\"", DisplayName = "a public String variable of an object")]
    [DataRow("f", "\"1  \"", "\"2  \"", DisplayName = "a String of a fixed length")]
    [DataRow("names(1)", "\"1\"", "\"2\"", DisplayName = "a String element")]
    public async Task AFieldOrAString_ThatACaseChanges_KeepsItsValue(string selector, string first, string second)
        => await AssertBothAsync(Select(selector, "Change()", first, second), "old");

    [TestMethod]
    public async Task AFieldInAWithBlock_KeepsItsValue()
        => await AssertBothAsync("With r ;; " + Select(".N", "Change()", "1", "2") + " ;; End With", "old");

    [TestMethod]
    public async Task AFieldThatAToClauseChanges_KeepsItsValue()
        => await AssertBothAsync(Select("r.N", "Change() To 200", "0 To 1", "2"), "old");

    // MS-VBAL §5.3.1.11: a Variant ByRef parameter given a Long reads the Long.
    [TestMethod]
    public async Task AVariantParameterGivenAVariableOfAnotherType_KeepsItsValue()
        => await AssertBothAsync("Debug.Print Given(m1)", "old");
}
