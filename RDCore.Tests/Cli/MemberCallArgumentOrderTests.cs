using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Cli;

/// <summary>
/// The order a call of a member of an object evaluates its parts in: the arguments first, then the receiver is checked (error 91 when it is Nothing,
/// 424 when a Variant holds no object), then the member is resolved (error 438 when the object has none), as <strong>MS-VBA</strong> does it (observed
/// in Excel, 64-bit). An argument that raises an error wins over the receiver's; an argument that calls runs before it. MS-VBAL §5.6.13 does not say.
/// <c>Vl</c> writes its tag to <c>Trail</c>.
/// </summary>
[TestClass]
[TestCategory(TestCategories.Slow)]
public sealed class MemberCallArgumentOrderTests
{
    internal static readonly (string Name, string Source) Box = ("Box", ModuleWorkspace.ClassModule("Box",
        "Private mItems(1 To 3) As Long",
        "Public Sub Take1(ByVal A As Long)", "End Sub",
        "Public Sub Take2(ByVal A As Long, ByVal B As Long)", "End Sub",
        "Public Function Sum2F(ByVal A As Long, ByVal B As Long) As String", "    Sum2F = A & \",\" & B", "End Function",
        "Public Function RefSum(ByRef A As Long, ByVal B As Long) As String", "    RefSum = A & \",\" & B", "End Function",
        "Public Sub AddTo(ByRef A As Long, ByVal B As Long)", "    A = A + B", "End Sub",
        "Public Property Get Item(ByVal K As Long) As Long", "    Item = mItems(K)", "End Property",
        "Public Property Let Item(ByVal K As Long, ByVal V As Long)", "    mItems(K) = V", "End Property"));

    internal static readonly string[] Procedures =
    [
        "Public Trail As String",
        "Private acc As String",
        "Private Sub P(ByVal x As Variant)", "    acc = acc & CStr(x) & \"|\"", "End Sub",
        "Private Function Vl(ByVal Tag As String, ByVal V As Long) As Long", "    Trail = Trail & Tag & \" \"", "    Vl = V", "End Function",
        "Private Function Bump(ByRef N As Long) As Long", "    N = N + 10", "    Bump = N", "End Function",
    ];

    private static async Task<string> RunAsync(string body, VBExecutionEngine engine)
        => string.Join(" ", await ModuleWorkspace.RunAsync([Box], string.Join("\r\n",
            ["Attribute VB_Name = \"Program\"", "Option Explicit", .. Procedures,
                "Private Sub Body()", .. body.Split(" ;; "), "End Sub",
                "Public Sub Main()", "    Body", "    Debug.Print acc", "End Sub", ""]), engine));

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.13 Index Expressions")]
    [DataRow("N01", "Dim O As Object ;; On Error Resume Next ;; O.Take1 1 / 0 ;; P Err.Number", "11|", DisplayName = "N01 a call statement on Nothing")]
    [DataRow("N02", "Dim O As Object ;; Dim V As Variant ;; On Error Resume Next ;; V = O.Sum2F(1 / 0, 2) ;; P Err.Number", "11|",
        DisplayName = "N02 an expression on Nothing")]
    [DataRow("N03", "Dim O As Object ;; Set O = New Box ;; On Error Resume Next ;; O.Nope 1 / 0 ;; P Err.Number", "11|",
        DisplayName = "N03 a call statement on an object with no such member")]
    [DataRow("N04", "Dim O As Object ;; Set O = New Box ;; Dim V As Variant ;; On Error Resume Next ;; V = O.Nope(1 / 0) ;; P Err.Number", "11|",
        DisplayName = "N04 an expression on an object with no such member")]
    [DataRow("N05", "Dim O As Object ;; Set O = New Collection ;; On Error Resume Next ;; O.Nope 1 / 0 ;; P Err.Number", "11|",
        DisplayName = "N05 a call statement on a library object with no such member")]
    [DataRow("N06", "Dim T As Box ;; On Error Resume Next ;; T.Take1 1 / 0 ;; P Err.Number", "11|",
        DisplayName = "N06 early-bound, a call statement on Nothing")]
    [DataRow("N07", "Dim T As Box ;; Dim V As Variant ;; On Error Resume Next ;; V = T.Sum2F(1 / 0, 2) ;; P Err.Number", "11|",
        DisplayName = "N07 early-bound, an expression on Nothing")]
    [DataRow("N08", "Dim N As Integer ;; N = 2 ;; Dim O As Object ;; On Error Resume Next ;; O.Take1 N * 20000 ;; P Err.Number", "6|",
        DisplayName = "N08 an overflow in a call statement on Nothing")]
    [DataRow("N09", "Dim N As Integer ;; N = 2 ;; Dim O As Object ;; Dim V As Variant ;; On Error Resume Next ;; V = O.Sum2F(N * 20000, 2)"
        + " ;; P Err.Number", "6|",
        DisplayName = "N09 an overflow in an expression on Nothing")]
    [DataRow("N10", "Dim O As Object ;; On Error Resume Next ;; O.Take1 Vl(\"v\", 5) ;; P Err.Number ;; P Trail", "91|v |",
        DisplayName = "N10 an argument that calls, then 91, in a call statement")]
    [DataRow("N11", "Dim O As Object ;; Dim V As Variant ;; On Error Resume Next ;; V = O.Sum2F(Vl(\"v\", 5), 2) ;; P Err.Number ;; P Trail", "91|v |",
        DisplayName = "N11 an argument that calls, then 91, in an expression")]
    [DataRow("N12", "Dim O As Object ;; Set O = New Box ;; On Error Resume Next ;; O.Nope Vl(\"v\", 5) ;; P Err.Number ;; P Trail", "438|v |",
        DisplayName = "N12 an argument that calls, then 438, in a call statement")]
    [DataRow("N13", "Dim O As Object ;; Set O = New Box ;; Dim V As Variant ;; On Error Resume Next ;; V = O.Nope(Vl(\"v\", 5)) ;; P Err.Number ;; P Trail",
        "438|v |", DisplayName = "N13 an argument that calls, then 438, in an expression")]
    [DataRow("N14", "Dim T As Box ;; On Error Resume Next ;; T.Take1 Vl(\"v\", 5) ;; P Err.Number ;; P Trail", "91|v |",
        DisplayName = "N14 early-bound, an argument that calls, then 91")]
    [DataRow("N15", "Dim V As Variant ;; V = 5 ;; On Error Resume Next ;; V.Take1 1 / 0 ;; P Err.Number", "11|",
        DisplayName = "N15 a call statement on a Variant that holds a number")]
    [DataRow("N16", "Dim V As Variant ;; V = 5 ;; Dim R As Variant ;; On Error Resume Next ;; R = V.Sum2F(1 / 0, 2) ;; P Err.Number", "11|",
        DisplayName = "N16 an expression on a Variant that holds a number")]
    [DataRow("N17", "Dim V As Variant ;; V = 5 ;; On Error Resume Next ;; V.Take1 Vl(\"v\", 5) ;; P Err.Number ;; P Trail", "424|v |",
        DisplayName = "N17 an argument that calls, then 424, on a Variant that holds a number")]
    [DataRow("N24", "Dim O As Object ;; Dim R As Variant ;; On Error Resume Next ;; R = O.Sum2F(Vl(\"a\", 1), Vl(\"b\", 2)) ;; P Err.Number ;; P Trail",
        "91|a b |", DisplayName = "N24 two arguments that call run left to right, then 91")]
    [DataRow("N25", "Dim O As Object ;; Dim R As Variant ;; On Error Resume Next ;; R = O.Sum2F(1 / 0, Vl(\"b\", 2)) ;; P Err.Number ;; P Trail",
        "11||", DisplayName = "N25 a late-bound argument that raises first, the call after it never runs")]
    [DataRow("N33", "Dim O As Object ;; Dim X As Long ;; Dim R As Variant ;; On Error Resume Next ;; R = O.Sum2F(1 / X, Vl(\"b\", 2))"
        + " ;; P Err.Number ;; P Trail", "11||", DisplayName = "N33 a late-bound division by a variable that raises, the call after it never runs")]
    [DataRow("N36", "Dim O As Object ;; Set O = New Box ;; Dim R As Variant ;; On Error Resume Next ;; R = O.Sum2F(Vl(\"a\", 1) / 0, Vl(\"b\", 2))"
        + " ;; P Err.Number ;; P Trail", "11|a |", DisplayName = "N36 a late-bound call inside the argument that raises runs, the next argument does not")]
    [DataRow("N37", "Dim O As Object ;; Set O = New Box ;; Dim R As Variant ;; On Error Resume Next ;; R = O.Sum2F(Vl(\"a\", 1), 1 / 0)"
        + " ;; P Err.Number ;; P Trail", "11|a |", DisplayName = "N37 a late-bound call before the argument that raises has run")]
    [DataRow("N38", "Dim O As Object ;; Set O = New Box ;; On Error Resume Next ;; O.Take2 1 / 0, Vl(\"b\", 2) ;; P Err.Number ;; P Trail",
        "11||", DisplayName = "N38 a late-bound call statement, the call after the raising argument never runs")]
    [DataRow("N40", "Dim B As Box ;; Set B = New Box ;; Dim X As Long ;; Dim R As Variant ;; On Error Resume Next ;; R = B.Sum2F(1 / X, Vl(\"b\", 2))"
        + " ;; P Err.Number ;; P Trail", "11|b |", DisplayName = "N40 an early-bound call is hoisted ahead of the argument that raises")]
    [DataRow("N42", "Dim O As Object ;; Set O = New Box ;; Dim R As Variant ;; On Error Resume Next ;; R = O.Sum2F(1 / 0, CLng(\"x\"))"
        + " ;; P Err.Number ;; P Trail", "11||", DisplayName = "N42 late-bound arguments that call nothing run left to right")]
    [DataRow("N43", "Dim B As Box ;; Set B = New Box ;; Dim R As Variant ;; On Error Resume Next ;; R = B.Sum2F(1 / 0, CLng(\"x\"))"
        + " ;; P Err.Number ;; P Trail", "13||", DisplayName = "N43 early-bound arguments that call nothing run right to left")]
    [DataRow("N44", "Dim O As Object ;; Dim R As Variant ;; On Error Resume Next ;; R = O.Sum2F(1 / 0, CLng(\"x\")) ;; P Err.Number ;; P Trail",
        "11||", DisplayName = "N44 late-bound arguments that call nothing, on Nothing, run left to right")]
    [DataRow("N45", "Dim O As Object ;; Set O = New Box ;; Dim R As Variant ;; On Error Resume Next ;; R = O.Sum2F(CLng(\"x\"), 1 / 0)"
        + " ;; P Err.Number ;; P Trail", "13||", DisplayName = "N45 late-bound, the first argument raises 13 before the second raises 11")]
    [DataRow("N46", "Dim B As Box ;; Set B = New Box ;; Dim R As Variant ;; On Error Resume Next ;; R = B.Sum2F(CLng(\"x\"), 1 / 0)"
        + " ;; P Err.Number ;; P Trail", "11||", DisplayName = "N46 early-bound, the last argument raises 11 before the first raises 13")]
    [DataRow("N47", "Dim O As Object ;; Set O = New Box ;; On Error Resume Next ;; O.Item(1 / 0) = Vl(\"b\", 2) ;; P Err.Number ;; P Trail",
        "11||", DisplayName = "N47 a late-bound Property Let evaluates its index before its value")]
    [DataRow("N48", "Dim B As Box ;; Set B = New Box ;; On Error Resume Next ;; B.Item(1 / 0) = Vl(\"b\", 2) ;; P Err.Number ;; P Trail",
        "11|b |", DisplayName = "N48 an early-bound Property Let hoists the call in its value")]
    [DataRow("N49", "Dim O As Object ;; Set O = New Box ;; On Error Resume Next ;; O.Item(Vl(\"a\", 1)) = 1 / 0 ;; P Err.Number ;; P Trail",
        "11|a |", DisplayName = "N49 a late-bound Property Let runs the index call before the value raises")]
    [DataRow("N50", "Dim O As Object ;; On Error Resume Next ;; O.Item(1 / 0) = Vl(\"b\", 2) ;; P Err.Number ;; P Trail",
        "11||", DisplayName = "N50 a late-bound Property Let on Nothing evaluates its index first")]
    [DataRow("N51", "Dim O As Object ;; Set O = New Box ;; On Error Resume Next ;; O.Item(1 / 0) = CLng(\"x\") ;; P Err.Number ;; P Trail",
        "11||", DisplayName = "N51 a late-bound Property Let, neither side calls, evaluates its index first")]
    [DataRow("N52", "Dim B As Box ;; Set B = New Box ;; On Error Resume Next ;; B.Item(1 / 0) = CLng(\"x\") ;; P Err.Number ;; P Trail",
        "13||", DisplayName = "N52 an early-bound Property Let, neither side calls, evaluates its value first")]
    [DataRow("N53", "Dim O As Object ;; Set O = New Box ;; On Error Resume Next ;; O.Item(CLng(\"x\")) = 1 / 0 ;; P Err.Number ;; P Trail",
        "13||", DisplayName = "N53 a late-bound Property Let raises the index's error before the value's")]
    [DataRow("N54", "Dim B As Box ;; Set B = New Box ;; On Error Resume Next ;; B.Item(CLng(\"x\")) = 1 / 0 ;; P Err.Number ;; P Trail",
        "11||", DisplayName = "N54 an early-bound Property Let raises the value's error before the index's")]
    [DataRow("N55", "Dim O As Object ;; On Error Resume Next ;; O.Item(1 / 0) = CLng(\"x\") ;; P Err.Number ;; P Trail",
        "11||", DisplayName = "N55 a late-bound Property Let on Nothing, neither side calls, evaluates its index first")]
    [DataRow("N56", "Dim O As Object ;; Set O = New Box ;; Dim X As Long ;; X = 1 ;; Dim R As Variant ;; R = O.RefSum(X, Bump(X)) ;; P R ;; P X",
        "11,11|11|", DisplayName = "N56 a late-bound call passes a bare variable by reference, the call after it changes it")]
    [DataRow("N57", "Dim B As Box ;; Set B = New Box ;; Dim X As Long ;; X = 1 ;; Dim R As Variant ;; R = B.RefSum(X, Bump(X)) ;; P R ;; P X",
        "11,11|11|", DisplayName = "N57 an early-bound call passes a bare variable by reference, the call after it changes it")]
    [DataRow("N58", "Dim O As Object ;; Set O = New Box ;; Dim X As Long ;; X = 1 ;; O.AddTo X, Bump(X) ;; P X",
        "22|", DisplayName = "N58 a late-bound call statement passes a bare variable by reference")]
    [DataRow("N59", "Dim B As Box ;; Set B = New Box ;; Dim X As Long ;; X = 1 ;; B.AddTo X, Bump(X) ;; P X",
        "22|", DisplayName = "N59 an early-bound call statement passes a bare variable by reference")]
    [DataRow("N60", "Dim O As Object ;; Set O = New Box ;; Dim X As Long ;; X = 1 ;; Dim R As Variant ;; R = O.RefSum(Bump(X), X) ;; P R ;; P X",
        "11,11|11|", DisplayName = "N60 a late-bound call whose first argument calls, the bare variable after it is read after")]
    [DataRow("N61", "Dim V As Variant ;; Set V = New Box ;; Dim X As Long ;; X = 1 ;; Dim R As Variant ;; R = V.RefSum(X, Bump(X)) ;; P R ;; P X",
        "11,11|11|", DisplayName = "N61 a call on a Variant that holds a Box passes a bare variable by reference")]
    [DataRow("N26", "Dim O As Object ;; Dim R As Variant ;; On Error Resume Next ;; R = O.Sum2F(Vl(\"a\", 1), 1 / 0) ;; P Err.Number ;; P Trail",
        "11|a |", DisplayName = "N26 a second argument that raises, the first has run")]
    [DataRow("N30", "Dim O As Object ;; Set O = New Box ;; Dim R As Variant ;; On Error Resume Next ;; R = O.NoSuch(Vl(\"a\", 1), Vl(\"b\", 2))"
        + " ;; P Err.Number ;; P Trail", "438|a b |", DisplayName = "N30 two arguments that call, then 438")]
    [DataRow("N31", "Dim V As Variant ;; V = 5 ;; Dim R As Variant ;; On Error Resume Next ;; R = V.Sum2F(Vl(\"a\", 1), Vl(\"b\", 2))"
        + " ;; P Err.Number ;; P Trail", "424|a b |", DisplayName = "N31 two arguments that call, then 424, on a Variant that holds a number")]
    [DataRow("N32", "Dim O As Object ;; On Error Resume Next ;; O.Take2 Vl(\"a\", 1), Vl(\"b\", 2) ;; P Err.Number ;; P Trail", "91|a b |",
        DisplayName = "N32 two arguments that call, then 91, in a call statement")]
    public async Task ACallOfAMember_EvaluatesItsArgumentsBeforeItsReceiverIsChecked(string row, string body, string expected)
    {
        var interpreted = await RunAsync(body, VBExecutionEngine.Interpreter);
        var compiled = await RunAsync(body, VBExecutionEngine.Compiled);
        Assert.IsTrue(expected == interpreted && expected == compiled, $"{row}: expected '{expected}', interpreter '{interpreted}', compiled '{compiled}'");
    }
}
