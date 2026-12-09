using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Cli;

/// <summary>
/// The order a default-member call, <c>O(args)</c>, evaluates its parts in: the arguments first, then the receiver is checked (error 91 when it is
/// Nothing, 438 when it has no default member), as <strong>MS-VBA</strong> does it (observed in Excel, 64-bit). An argument that raises an error
/// wins over the receiver's; an argument that calls runs before it. MS-VBAL §5.6.13 does not say. <c>Vl</c> writes its tag to <c>Trail</c>.
/// </summary>
[TestClass]
[TestCategory(TestCategories.Slow)]
public sealed class DefaultMemberCallArgumentOrderTests
{
    private static readonly (string Name, string Source) Box = ("Box", ModuleWorkspace.ClassModule("Box",
        "Public Sub Take1(ByVal A As Long)", "End Sub"));

    private static readonly string[] Procedures =
    [
        "Public Trail As String",
        "Private acc As String",
        "Private Sub P(ByVal x As Variant)", "    acc = acc & CStr(x) & \"|\"", "End Sub",
        "Private Function Vl(ByVal Tag As String, ByVal V As Long) As Long", "    Trail = Trail & Tag & \" \"", "    Vl = V", "End Function",
    ];

    private static async Task<string> RunAsync(string body, VBExecutionEngine engine)
        => string.Join(" ", await ModuleWorkspace.RunAsync([Box], string.Join("\r\n",
            ["Attribute VB_Name = \"Program\"", "Option Explicit", .. Procedures,
                "Private Sub Body()", .. body.Split(" ;; "), "End Sub",
                "Public Sub Main()", "    Body", "    Debug.Print acc", "End Sub", ""]), engine));

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.13 Index Expressions")]
    [DataRow("N18", "Dim O As Object ;; Dim R As Variant ;; On Error Resume Next ;; R = O(1 / 0) ;; P Err.Number", "11|",
        DisplayName = "N18 an argument that raises, on Nothing")]
    [DataRow("N19", "Dim O As Object ;; Dim R As Variant ;; On Error Resume Next ;; R = O(Vl(\"v\", 5)) ;; P Err.Number ;; P Trail", "91|v |",
        DisplayName = "N19 an argument that calls, then 91")]
    [DataRow("N20", "Dim O As Object ;; Set O = New Box ;; Dim R As Variant ;; On Error Resume Next ;; R = O(1 / 0) ;; P Err.Number", "11|",
        DisplayName = "N20 an argument that raises, on an object with no default member")]
    [DataRow("N21", "Dim O As Object ;; Set O = New Box ;; Dim R As Variant ;; On Error Resume Next ;; R = O(Vl(\"v\", 5)) ;; P Err.Number ;; P Trail",
        "438|v |", DisplayName = "N21 an argument that calls, then 438")]
    [DataRow("N22", "Dim V As Variant ;; Set V = New Box ;; Dim R As Variant ;; On Error Resume Next ;; R = V(1 / 0) ;; P Err.Number", "11|",
        DisplayName = "N22 an argument that raises, on a Variant holding an object with no default member")]
    [DataRow("N23", "Dim V As Variant ;; Set V = New Box ;; Dim R As Variant ;; On Error Resume Next ;; R = V(Vl(\"v\", 5)) ;; P Err.Number ;; P Trail",
        "438|v |", DisplayName = "N23 a Variant holding such an object, an argument that calls, then 438")]
    [DataRow("N27", "Dim O As Object ;; Dim R As Variant ;; On Error Resume Next ;; R = O(Vl(\"a\", 1), Vl(\"b\", 2)) ;; P Err.Number ;; P Trail",
        "91|a b |", DisplayName = "N27 two arguments that call run left to right, then 91")]
    [DataRow("N28", "Dim O As Object ;; Dim R As Variant ;; On Error Resume Next ;; R = O(1 / 0, Vl(\"b\", 2)) ;; P Err.Number ;; P Trail",
        "11||", DisplayName = "N28 a first argument that raises stops the second from running")]
    [DataRow("N29", "Dim O As Object ;; Set O = New Box ;; Dim R As Variant ;; On Error Resume Next ;; R = O(Vl(\"a\", 1), Vl(\"b\", 2))"
        + " ;; P Err.Number ;; P Trail", "438|a b |", DisplayName = "N29 two arguments that call, then 438")]
    public async Task ADefaultMemberCall_EvaluatesItsArgumentsBeforeItsReceiverIsChecked(string row, string body, string expected)
    {
        var interpreted = await RunAsync(body, VBExecutionEngine.Interpreter);
        var compiled = await RunAsync(body, VBExecutionEngine.Compiled);
        Assert.IsTrue(expected == interpreted && expected == compiled, $"{row}: expected '{expected}', interpreter '{interpreted}', compiled '{compiled}'");
    }
}
