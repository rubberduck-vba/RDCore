using static RDCore.Tests.Cli.CompiledErrorHandlingTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// What the fields of a new object start as (<strong>MS-VBAL §5.2.3.1.3</strong>), whatever other objects of its class were given, and a field that is a
/// record of numbers, which is held as its bytes until something asks for the record (<c>RecordBytes</c>): each way of reaching the record reads what the
/// others wrote.
/// </summary>
[TestClass]
public sealed class NewObjectFieldTests
{
    private static (string Name, string Source)[] Widget(string declarations, string poke, string peek) =>
    [
        ("Widget", ModuleWorkspace.ClassModule("Widget", $"""
            Option Explicit
            {declarations}
            Public Sub Poke(ByVal N As Long)
            {poke}
            End Sub
            Public Function Peek() As String
            Peek = {peek}
            End Function
            """.ReplaceLineEndings("\r\n"))),
    ];

    private static readonly string Objects = """
        Public Sub Main()
        Dim First As Widget, Second As Widget
        Set First = New Widget
        First.Poke 5
        Set Second = New Widget
        Debug.Print First.Peek(); Second.Peek()
        End Sub

        """.ReplaceLineEndings("\r\n");

    private const string Point = "Private Type TPoint\r\nX As Long\r\nY As Long\r\nEnd Type\r\nPrivate This As TPoint";

    [TestMethod]
    [DataRow("Private F As String", "F = F & N", "\"[\" & F & \"]\"", "[5][]", DisplayName = "a String")]
    [DataRow("Private F(1 To 2) As Long", "F(2) = N", "\"[\" & F(2) & \"]\"", "[5][0]", DisplayName = "a fixed-size array")]
    [DataRow("Private Type T\r\nX As Long\r\nEnd Type\r\nPrivate F(1) As T", "F(1).X = N", "\"[\" & F(1).X & \"]\"", "[5][0]", DisplayName = "an array of records")]
    [DataRow("Private Type T\r\nX As Long\r\nS As String\r\nR(1) As Long\r\nEnd Type\r\nPrivate F As T", "F.X = N\r\nF.S = \"a\"\r\nF.R(1) = N", "\"[\" & F.X & F.S & F.R(1) & \"]\"", "[5a5][00]",
        DisplayName = "a record that holds a String and an array")]
    [DataRow("Private Type U\r\nY As Double\r\nEnd Type\r\nPrivate Type T\r\nX As Long\r\nI As U\r\nEnd Type\r\nPrivate F As T", "F.X = N\r\nF.I.Y = N / 2", "\"[\" & F.X & \";\" & F.I.Y & \"]\"", "[5;2.5][0;0]",
        DisplayName = "a record in a record")]
    [DataRow("Private Type T\r\nX As Long\r\nEnd Type\r\nPrivate Type U\r\nY As Double\r\nEnd Type\r\nPrivate F As T\r\nPrivate G As U", "F.X = N\r\nG.Y = N / 2", "\"[\" & F.X & \";\" & G.Y & \"]\"", "[5;2.5][0;0]",
        DisplayName = "two records")]
    [DataRow("Private F As Variant", "F = N", "\"[\" & F & \"]\"", "[5][]", DisplayName = "a Variant")]
    public async Task AFieldOfANewObject_StartsAsItsTypeDoes_WhateverAnotherObjectsHolds(string declarations, string poke, string peek, string expected)
        => await AssertAlikeAsync(Objects, Widget(declarations, poke, peek), expected);

    [TestMethod]
    [DataRow("This.X = N\r\nBump This.X\r\nThis.X = This.X + 1", "[7,0][0,0]", DisplayName = "a field passed by reference")]
    [DataRow("This.X = N\r\nNudge This\r\nThis.X = This.X + 1\r\nNudge This", "[26,2][0,0]", DisplayName = "the record passed by reference")]
    [DataRow("This.X = N\r\nWith This\r\n.Y = .X\r\nThis.X = 8\r\n.Y = .Y + .X\r\nEnd With\r\nThis.X = This.X + 1", "[9,13][0,0]", DisplayName = "a With block")]
    [DataRow("Dim Copy As TPoint\r\nThis.X = N\r\nCopy = This\r\nCopy.Y = 9\r\nThis = Copy\r\nCopy.X = 1", "[5,9][0,0]", DisplayName = "a copy, and a copy back")]
    [DataRow("This.X = N\r\nIf VarPtr(This.Y) - VarPtr(This) = 4 Then This.Y = This.X", "[5,5][0,0]", DisplayName = "its address")]
    [DataRow("Dim I As Long\r\nFor I = 1 To 4\r\nThis.X = This.X + I\r\nIf I = 2 Then Nudge This\r\nThis.Y = This.Y + This.X\r\nNext", "[20,51][0,0]",
        DisplayName = "by reference halfway through a loop")]
    public async Task ARecordOfNumbersOfAnObject_IsTheSameRecord_HoweverItIsReached(string poke, string expected)
        => await AssertAlikeAsync(Objects, Widget(Point, poke,
            "\"[\" & This.X & \",\" & This.Y & \"]\"\r\nEnd Function\r\nPrivate Sub Bump(ByRef N As Long)\r\nN = N + 1\r\nEnd Sub\r\nPrivate Sub Nudge(ByRef P As TPoint)\r\nP.X = P.X + 10\r\nP.Y = P.Y + 1\r\nEnd Sub\r\nPrivate Function Unused() As Long"),
            expected);

    private static (string Name, string Source)[] Family =>
    [
        ("Child", ModuleWorkspace.ClassModule("Child", "Option Explicit", "Public Id As Long",
            "Private Sub Class_Terminate()", "    Debug.Print \"child \" & Id", "    If Id = 0 Then Err.Raise 5", "End Sub")),
        ("Holder", ModuleWorkspace.ClassModule("Holder", "Option Explicit", "Private Type THolder", "    Kid As Child", "End Type", "Private This As THolder",
            "Public Property Set Kid(ByVal Value As Child)", "    Set This.Kid = Value", "End Property")),
    ];

    private static string Program(params string[] lines) => string.Join("\r\n", lines) + "\r\n";

    // an object let go of by a Set, the last to hold another whose Terminate raises an error: the program ends there (MS-VBAL §5.3.1.10), whatever handler
    // the Set has. One whose child something else holds is let go of alone.
    [TestMethod]
    [DataRow("Set H.Kid = New Child", "| 1 ; child 0 | 5 VBA00005", DisplayName = "the last to hold it")]
    [DataRow("Set Kept = New Child\r\nKept.Id = 3\r\nSet H.Kid = Kept", "| 1 ; child 3 ; 2 ; after ; child 3 |", DisplayName = "held by a variable too")]
    public async Task AnObjectASetLetsGoOf_LetsGoOfWhatItHolds(string give, string expected)
        => await AssertAlikeAsync(Program("Public Sub Main()", "Replace", "End Sub", "Private Sub Replace()", "Dim H As Holder, Kept As Child, I As Long",
            "On Error Resume Next", "For I = 1 To 2", "Set H = New Holder", give, "Debug.Print I", "Next", "Set H = Nothing", "Debug.Print \"after\"", "End Sub"),
            Family, expected);

    // an error in a Terminate that a Set runs, of the object it lets go of or of the one that object was the last to hold, is raised at the Set.
    [TestMethod]
    [DataRow("Dim H As Child\r\nSet H = New Child", DisplayName = "the object's own Terminate")]
    [DataRow("Dim H As Holder\r\nSet H = New Holder\r\nSet H.Kid = New Child", DisplayName = "the Terminate of what it holds")]
    public async Task AnErrorInTheTerminateASetRuns_IsRaisedAtTheSet(string make)
        => await AssertAlikeAsync(Program("Public Sub Main()", "Drop", "End Sub", "Private Sub Drop()", make, "Debug.Print 1", "Set H = Nothing",
            "Debug.Print 2", "End Sub"), Family, "| 1 ; child 0 | 5 VBA00005");

    // two objects a function returns to one statement: each lives until the statement is over.
    [TestMethod]
    public async Task TwoObjectsAFunctionReturnsToOneStatement_AreHeldUntilItIsOver()
        => await AssertAlikeAsync(Program("Public Sub Main()", "Report", "End Sub", "Private Sub Report()", "Dim Total As Long", "Total = Made(1).Id + Made(2).Id",
            "Debug.Print \"total \" & Total", "End Sub", "Private Function Made(ByVal Id As Long) As Child", "Set Made = New Child", "Made.Id = Id", "End Function"),
            Family, "| child 1 ; child 2 ; total 3 |");
}
