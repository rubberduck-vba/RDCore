using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// How often a function called in the target of an argument given to a <c>String</c> parameter runs (<strong>MS-VBAL §5.3.1.11</strong>): once for a
/// <c>String</c> field of a record that is an element, an element of a <c>String</c> array field of one, and a public variable of an object that is an
/// element; twice for a fixed-length field or element, which is found again to be written (observed in Excel, but for a <c>Declare</c>'s
/// <c>ByRef String</c>). For a <c>Declare</c>'s <c>ByVal String</c>, a <c>Long</c> field and an element of a <c>Variant</c> field are covered too.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.3.1.11 Procedure invocation argument processing")]
public sealed class StringArgumentEvaluatedOnceTests
{
    // each call, then how often Zero ran for it.
    private static async Task<string> CountsAsync(string declarations, params string[] arguments)
        => (await RunAsync([("Box", ClassModule("Box", "Public Name As String"))], StandardModule("Program",
            [
                declarations,
                "Private Type R",
                "    S As String",
                "    F As String * 8",
                "    L As Long",
                "    V As Variant",
                "    A(0 To 1) As String",
                "    G(0 To 1) As String * 8",
                "End Type",
                "Private Made As Long, Counts As String",
                "Private y(0 To 1) As R, o(0 To 1) As Box",
                "Private Function Zero() As Long",
                "    Made = Made + 1",
                "End Function",
                "Private Sub Note()",
                "    Counts = Counts & Made",
                "    Made = 0",
                "End Sub",
                "Private Sub Take(ByRef s As String)",
                "End Sub",
                "Public Sub Main()",
                "Set o(0) = New Box",
                "y(0).V = Array(\"a\", \"b\")",
                .. arguments.Select(argument => argument + ": Note"),
                "Debug.Print Counts",
                "End Sub",
            ]))).Single();

    [TestMethod]
    public async Task AFunctionInTheTarget_OfAByRefStringArgument_OfAProcedure_RunsOnce_AndTwiceForAFixedLengthString()
        => Assert.AreEqual("12121", await CountsAsync(string.Empty,
            "Take y(Zero()).S",
            "Take y(Zero()).F",
            "Take y(Zero()).A(1)",
            "Take y(Zero()).G(1)",
            "Take o(Zero()).Name"));

    // lstrlenA reads its argument, and RtlMoveMemory given a length of 0 copies nothing.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public async Task AFunctionInTheTarget_OfAByValStringArgument_OfADeclare_RunsOnce_AndTwiceForAFixedLengthString()
        => Assert.AreEqual("1212111", await CountsAsync(
            "Private Declare PtrSafe Function Take1 Lib \"kernel32\" Alias \"lstrlenA\" (ByVal s As String) As Long",
            "Take1 y(Zero()).S",
            "Take1 y(Zero()).F",
            "Take1 y(Zero()).A(1)",
            "Take1 y(Zero()).G(1)",
            "Take1 o(Zero()).Name",
            "Take1 y(Zero()).L",
            "Take1 y(Zero()).V(1)"));

    // in parentheses the variable is looked for inside them, and is evaluated as often as without them: a call, which names no variable, once.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public async Task AFunctionInTheTarget_OfAByValStringArgumentInParentheses_OfADeclare_RunsOnce_AndTwiceForAFixedLengthString()
        => Assert.AreEqual("112121111", await CountsAsync(
            "Private Declare PtrSafe Function Take1 Lib \"kernel32\" Alias \"lstrlenA\" (ByVal s As String) As Long",
            "Take1 (y(Zero()).S)",
            "Take1 ((y(Zero()).S))",
            "Take1 (y(Zero()).F)",
            "Take1 (y(Zero()).A(1))",
            "Take1 (y(Zero()).G(1))",
            "Take1 (o(Zero()).Name)",
            "Take1 (y(Zero()).L)",
            "Take1 (y(Zero()).V(1))",
            "Take1 (Zero())"));

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public async Task AFunctionInTheTarget_OfAByRefStringArgument_OfADeclare_RunsOnce_AndTwiceForAFixedLengthString()
        => Assert.AreEqual("12121", await CountsAsync(
            "Private Declare PtrSafe Sub Take2 Lib \"kernel32\" Alias \"RtlMoveMemory\" (ByRef d As String, ByRef s As LongPtr, ByVal n As LongPtr)",
            "Take2 y(Zero()).S, 0, 0",
            "Take2 y(Zero()).F, 0, 0",
            "Take2 y(Zero()).A(1), 0, 0",
            "Take2 y(Zero()).G(1), 0, 0",
            "Take2 o(Zero()).Name, 0, 0"));
}
