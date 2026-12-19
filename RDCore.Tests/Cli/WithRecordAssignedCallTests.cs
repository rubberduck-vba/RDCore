using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §5.4.2.21</strong> (With), <strong>MS-VBAL §5.4.3.8</strong> (Let): a statement of a <c>With</c> block of a record assigns what a function
/// returns to a member written with no object before the dot (<c>.V0 = Add(.V0, .V1)</c>), whatever holds the record (a <c>ByRef</c> parameter, a local, a
/// module variable), and the same in both engines. The values are worked out by hand from the programs.
/// </summary>
[TestClass]
public sealed class WithRecordAssignedCallTests
{
    // Add and its kin return what their arguments say; Bump has a With of its own over the record it is given by reference. Show prints every field, so that
    // a row says what the statement left in all of them.
    private const string Declarations =
        "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\n"
        + "Private Type Inner\r\n    V0 As Long\r\nEnd Type\r\n"
        + "Private Type Ctx\r\n    V0 As Long\r\n    V1 As Long\r\n    D As Double\r\n    S As String\r\n    V As Variant\r\n    In1 As Inner\r\n    B As Box\r\nEnd Type\r\n"
        + "Private M As Ctx\r\n"
        + "Private Function Add(ByVal a As Long, ByVal b As Long) As Long\r\n    Add = a + b\r\nEnd Function\r\n"
        + "Private Function AddD(ByVal a As Long, ByVal b As Long) As Double\r\n    AddD = a + b\r\nEnd Function\r\n"
        + "Private Function Txt() As String\r\n    Txt = \"x\"\r\nEnd Function\r\n"
        + "Private Function Var() As Variant\r\n    Var = 3\r\nEnd Function\r\n"
        + "Private Function Bump(c As Ctx) As Long\r\n    With c\r\n        .V0 = Add(.V0, 1)\r\n        Bump = .V0\r\n    End With\r\nEnd Function\r\n"
        + "Private Sub Show(c As Ctx)\r\n    Debug.Print CStr(c.V0) & \",\" & CStr(c.V1) & \",\" & CStr(c.D) & \",\" & c.S & \",\" & CStr(c.V) & \",\" "
        + "& CStr(c.In1.V0) & \",\" & CStr(c.B.X)\r\nEnd Sub\r\n"
        + "Private Sub Init(c As Ctx)\r\n    c.V0 = 5\r\n    c.V1 = 7\r\n    c.S = \"s\"\r\n    Set c.B = New Box\r\nEnd Sub\r\n";

    private static readonly (string Name, string Source)[] Classes =
    [
        ("Box", ClassModule("Box", "Option Explicit", "Public X As Long", "Public Property Let P(ByVal v As Long)", "    X = v * 2", "End Property",
            "Public Function Twice(ByVal v As Long) As Long", "    Twice = v * 2", "End Function")),
    ];

    // the program that runs {body} in a With block of the record: V0 5, V1 7, S "s", the rest empty or 0.
    private static string Program(string host, string body)
        => Declarations + host switch
        {
            "param" => "Private Sub Run(u As Ctx)\r\n    With u\r\n" + body + "\r\n    End With\r\nEnd Sub\r\n"
                + "Public Sub Main()\r\n    Dim c As Ctx\r\n    Init c\r\n    Run c\r\n    Show c\r\nEnd Sub\r\n",
            "local" => "Public Sub Main()\r\n    Dim c As Ctx\r\n    Init c\r\n    With c\r\n" + body + "\r\n    End With\r\n    Show c\r\nEnd Sub\r\n",
            "module" => "Public Sub Main()\r\n    Init M\r\n    With M\r\n" + body + "\r\n    End With\r\n    Show M\r\nEnd Sub\r\n",
            _ => "Public Sub Main()\r\n    Dim a(1 To 2) As Ctx\r\n    Init a(2)\r\n    With a(2)\r\n" + body + "\r\n    End With\r\n    Show a(2)\r\nEnd Sub\r\n",
        };

    private static async Task AssertBothEnginesAsync(string program, string expected)
    {
        Assert.AreEqual(expected, string.Join("|", await RunAsync(Classes, program, VBExecutionEngine.Interpreter)), "interpreted");
        Assert.AreEqual(expected, string.Join("|", await RunAsync(Classes, program, VBExecutionEngine.Compiled)), "compiled");
    }

    // a SHA-256 compression routine, cut: a LongLong added without overflow through the sign bit, 5 + 7 = 12, then 19.
    [TestMethod]
    public async Task ALongLongSumAssignedToAMemberOfAByRefRecord_IsTheMembers()
    {
        const string program = "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\n"
            + "Private Type Ctx\r\n    V0 As LongLong\r\n    V1 As LongLong\r\n    Partial(0 To 7) As Byte\r\nEnd Type\r\n"
            + "Private LNG_SIGN_BIT As LongLong\r\n"
            + "Private Function UAdd64(ByVal lX As LongLong, ByVal lY As LongLong) As LongLong\r\n    If (lX Xor lY) >= 0 Then\r\n"
            + "        UAdd64 = ((lX Xor LNG_SIGN_BIT) + lY) Xor LNG_SIGN_BIT\r\n    Else\r\n        UAdd64 = lX + lY\r\n    End If\r\nEnd Function\r\n"
            + "Private Sub Compress(uCtx As Ctx, ByVal lRounds As Long)\r\n    With uCtx\r\n        Do While lRounds > 0\r\n"
            + "            .V0 = UAdd64(.V0, .V1)\r\n            lRounds = lRounds - 1\r\n        Loop\r\n    End With\r\nEnd Sub\r\n"
            + "Public Sub Main()\r\n    Dim u As Ctx\r\n    LNG_SIGN_BIT = &H8000000000000000^\r\n    u.V0 = 5: u.V1 = 7\r\n    Compress u, 2\r\n    Debug.Print u.V0\r\nEnd Sub\r\n";
        await AssertBothEnginesAsync(program, "19");
    }

    // the record by reference (as a compression routine takes its context), in a loop, with a call that reads two of its fields: 5 + 7 = 12, + 7 = 19.
    [TestMethod]
    [DataRow("param", DisplayName = "a ByRef parameter")]
    [DataRow("local", DisplayName = "a local variable")]
    [DataRow("module", DisplayName = "a module variable")]
    public async Task AFunctionResultAssignedToAMemberInALoop_IsTheMembers(string host)
        => await AssertBothEnginesAsync(
            Program(host, "        Dim n As Long\r\n        n = 2\r\n        Do While n > 0\r\n            .V0 = Add(.V0, .V1)\r\n            n = n - 1\r\n        Loop"),
            "19,7,0,s,,0,0");

    [TestMethod]
    [DataRow("param", ".V0 = Add(1, 2)", "3,7,0,s,,0,0", DisplayName = "a call with constants, on a parameter")]
    [DataRow("local", ".V1 = Add(.V0, 3)", "5,8,0,s,,0,0", DisplayName = "a call with a field, on a local")]
    [DataRow("param", ".D = AddD(1, 2)", "5,7,3,s,,0,0", DisplayName = "a Double field")]
    [DataRow("param", ".S = Txt()", "5,7,0,x,,0,0", DisplayName = "a String field")]
    [DataRow("module", ".V = Var()", "5,7,0,s,3,0,0", DisplayName = "a Variant field")]
    [DataRow("param", ".V0 = Add(1, 2)\r\n        .V1 = Add(.V0, 5)", "3,8,0,s,,0,0", DisplayName = "a second call that reads what the first assigned")]
    [DataRow("local", "If Add(1, 2) = 3 Then .V0 = Add(.V0, 10)", "15,7,0,s,,0,0", DisplayName = "a call in the condition and one in the assignment")]
    [DataRow("param", "With .In1\r\n            .V0 = Add(1, 2)\r\n        End With\r\n        .V0 = Add(.V0, 1)", "6,7,0,s,,3,0",
        DisplayName = "a block of a field of the record, and the outer block after it")]
    [DataRow("param", ".B.X = Add(1, 2)", "5,7,0,s,,0,3", DisplayName = "a field of the object the record holds")]
    [DataRow("module", ".B.P = Add(1, 2)", "5,7,0,s,,0,6", DisplayName = "a Property Let of the object the record holds")]
    [DataRow("param", ".V0 = .B.Twice(.V1)", "14,7,0,s,,0,0", DisplayName = "a member of the object the record holds, given a field")]
    [DataRow("param", ".V1 = Bump(u)", "6,6,0,s,,0,0", DisplayName = "a callee with a With of its own over the same record")]
    [DataRow("element", ".V0 = Add(1, 2)", "3,7,0,s,,0,0", DisplayName = "an element of an array of records (control)")]
    public async Task AFunctionResultAssignedToAMember_IsTheMembers(string host, string statement, string expected)
        => await AssertBothEnginesAsync(Program(host, "        " + statement), expected);
}
