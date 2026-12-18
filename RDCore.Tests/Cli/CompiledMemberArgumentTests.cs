using static RDCore.Tests.Cli.CompiledErrorHandlingTests;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A member of an object given a <c>String</c> of variable length or an object (MS-VBAL §5.3.1.11), called by compiled code through the member's typed
/// entry, as a procedure of a module given them is: by value, its own copy; by reference, a second name for the caller's variable. What the member
/// assigns, what it lets go of and when, and the error it raises are what they are when the interpreter makes the call.
/// </summary>
[TestClass]
public sealed class CompiledMemberArgumentTests
{
    // a thing that says when it is destroyed; an interface given a String and a thing, and two classes that implement it; a class whose members take
    // Strings and things, one of them with a field that holds an object, which gives its activations a frame.
    private static readonly (string Name, string Source)[] Classes =
    [
        ("Thing", ClassModule("Thing", "Option Explicit", "Public Id As Long",
            "Private Sub Class_Terminate()", "    Debug.Print \"~\" & Id", "End Sub")),
        ("IGive", ClassModule("IGive", "Option Explicit",
            "Public Function Give(ByVal S As String, ByVal O As Thing) As Long", "End Function")),
        ("Other", ClassModule("Other", "Option Explicit", "Implements IGive",
            "Private Function IGive_Give(ByVal A As String, ByVal B As Thing) As Long",
            "    IGive_Give = 100 + Len(A)", "    If Not B Is Nothing Then IGive_Give = IGive_Give + B.Id", "End Function")),
        ("Taker", ClassModule("Taker", "Option Explicit", "Implements IGive", "Private Kept As Thing",
            "Private Sub Class_Terminate()", "    Debug.Print \"~taker\"", "End Sub",
            "Public Function LenOf(ByVal S As String) As Long", "    S = S & \"+\"", "    LenOf = Len(S)", "End Function",
            "Public Sub Bang(S As String)", "    S = S & \"!\"", "End Sub",
            "Public Function IdOf(ByVal O As Thing) As Long", "    If O Is Nothing Then IdOf = -1 Else IdOf = O.Id", "    Set O = Nothing", "End Function",
            "Public Sub Swap(O As Thing)", "    Set O = New Thing", "    O.Id = 7", "End Sub",
            "Public Sub SwapKept(O As Thing)", "    Set Kept = O", "    Set O = New Thing", "    O.Id = 9", "End Sub",
            "Public Function Deep(ByVal S As String, ByVal N As Long) As Long",
            "    If N = 0 Then Deep = Len(S) Else Deep = Me.Deep(S & N, N - 1) * 10 + Len(S)", "    S = \"x\"", "End Function",
            "Public Function Fail(S As String, O As Thing) As Long",
            "    S = S & \"?\"", "    Set O = New Thing", "    O.Id = 5", "    Err.Raise 5", "End Function",
            "Public Sub Relay(S As String, O As Thing)", "    Bang S", "    Swap O", "End Sub",
            "Public Sub DropMe(ByVal O As Thing)",
            "    Dim L As Thing", "    Set L = New Thing", "    L.Id = 3", "    Set Program.G = Nothing", "    Set Program.MO = Nothing", "End Sub",
            "Private Function IGive_Give(ByVal Text As String, ByVal Item As Thing) As Long",
            "    IGive_Give = Len(Text)", "    If Not Item Is Nothing Then IGive_Give = IGive_Give + 10 * Item.Id", "End Function")),
    ];

    private static string Program(params string[] lines)
        => CompiledDirectCallTests.Program(
            ["Option Explicit", "Public G As Taker", "Public MO As Thing", "Public Sub Main()", "    Go", "    Debug.Print \"end\"", "End Sub", .. lines]);

    // the program run both ways, Go compiled, printing what expected says, and making as many calls through the members' typed entries as direct says,
    // none through their binding.
    private static async Task AssertDirectAsync(string program, long direct, string expected)
    {
        var compiled = await AssertAlikeAsync(program, Classes, expected);
        Assert.IsTrue(compiled.TryGetValue("Go", out var result) && result.Body is not null, "Go is compiled");
        CompiledDirectCallTests.AssertCalls(direct, (result.Body!.DirectCalls, result.Body.IndirectCalls));
    }

    // a literal, a variable and vbNullString given by value, which the member's copy of is assigned; a variable given by reference, which is assigned.
    [TestMethod]
    public async Task AStringGivenToAMember_IsItsCopyByValue_AndTheCallersVariableByReference()
        => await AssertDirectAsync(Program(
            "Private Sub Go()",
            "    Dim T As Taker, S As String, K As Long, R As Long",
            "    Set T = New Taker",
            "    S = \"s\"",
            "    For K = 1 To 2",
            "        R = T.LenOf(\"ab\") * 100 + T.LenOf(S) * 10 + T.LenOf(vbNullString)",
            "        T.Bang S",
            "        Debug.Print R; S",
            "    Next",
            "End Sub"), direct: 8, expected: "| 321 s! ; 331 s!! ;");

    // an object variable, Nothing and a new object given by value: the member's copy, which it lets go of; a variable given by reference, which the
    // member Sets: the caller's variable refers to the new object, and the old one is destroyed.
    [TestMethod]
    public async Task AnObjectGivenToAMember_IsItsCopyByValue_AndTheCallersVariableByReference()
        => await AssertDirectAsync(Program(
            "Private Sub Go()",
            "    Dim T As Taker, O As Thing, K As Long, R As Long, A As Long, B As Long, C As Long",
            "    Set T = New Taker",
            "    Set O = New Thing",
            "    O.Id = 1",
            "    For K = 1 To 2",
            "        R = T.IdOf(New Thing)",
            "        A = T.IdOf(O)",
            "        B = T.IdOf(Nothing)",
            "        C = T.IdOf(O)",
            "        Debug.Print A; B; R; C",
            "        T.Swap O",
            "    Next",
            "End Sub"), direct: 10, expected: "| ~0 ; 1 -1  0  1 ; ~1 ; ~0 ; 7 -1  0  7 ;");

    // a member whose field holds an object, which is entered with its frame, given a variable by reference: the frame lets go of its own objects as it
    // ends, and of none of the caller's.
    [TestMethod]
    public async Task AnObjectGivenByReferenceToAMemberEnteredWithItsFrame_IsTheCallersAfterTheCall()
        => await AssertDirectAsync(Program(
            "Private Sub Go()",
            "    Dim T As Taker, O As Thing",
            "    Set T = New Taker",
            "    Set O = New Thing",
            "    O.Id = 1",
            "    T.SwapKept O",
            "    Debug.Print T.IdOf(O)",
            "    T.SwapKept O",
            "    Debug.Print T.IdOf(O)",
            "End Sub"), direct: 4, expected: "| 9 ; ~1 ; 9 ;");

    // the member implementing one of an interface (MS-VBAL §5.3.1.9), of two classes, given a String and an object through the interface.
    [TestMethod]
    public async Task TheMemberImplementingOneOfAnInterface_IsGivenTheStringAndTheObject()
        => await AssertDirectAsync(Program(
            "Private Sub Go()",
            "    Dim I As IGive, J As IGive, O As Thing, K As Long, A As Long, B As Long",
            "    Set O = New Thing",
            "    O.Id = 2",
            "    Set I = New Taker",
            "    Set J = New Other",
            "    For K = 1 To 2",
            "        A = I.Give(\"abc\", O)",
            "        B = J.Give(\"abc\", O)",
            "        Debug.Print A; B",
            "    Next",
            "End Sub"), direct: 4, expected: "| 23  105 ; 23  105 ;");

    // a member that calls itself given a String: each activation has its own copy, which the one it calls does not see assigned.
    [TestMethod]
    public async Task AMemberCallingItselfGivenAString_HasItsOwnCopyInEachActivation()
        => await AssertDirectAsync(Program(
            "Private Sub Go()",
            "    Dim T As Taker, K As Long",
            "    Set T = New Taker",
            "    For K = 1 To 2",
            "        Debug.Print T.Deep(\"ab\", 3)",
            "    Next",
            "End Sub"), direct: 2, expected: "| 5432 ; 5432 ;");

    // an error the member raises after it assigned the String and Set the object given by reference: the caller's variables hold what the member
    // assigned (MS-VBAL §5.3.1.11), and the error is the caller's to handle.
    [TestMethod]
    public async Task AnErrorTheMemberRaises_LeavesTheCallersVariablesAsTheMemberSetThem()
        => await AssertDirectAsync(Program(
            "Private Sub Go()",
            "    Dim T As Taker, S As String, O As Thing, R As Long",
            "    Set T = New Taker",
            "    S = \"s\"",
            "    Set O = New Thing",
            "    O.Id = 1",
            "    On Error Resume Next",
            "    R = T.Fail(S, O)",
            "    Debug.Print Err.Number; R; S; O.Id",
            "End Sub"), direct: 1, expected: "| ~1 ; 5  0 s? 5 ;");

    // a member that lets go of the last reference to its own object and to the object it was given by value: what its variables, Me and its parameters
    // hold is let go of as it returns, in the order the interpreter lets go of it.
    [TestMethod]
    public async Task AMemberThatLetsGoOfItsObjectAndOfWhatItWasGiven_LetsGoOfThemAsTheInterpreterDoes()
        => await AssertDirectAsync(Program(
            "Private Sub Go()",
            "    Set G = New Taker",
            "    Set MO = New Thing",
            "    MO.Id = 4",
            "    G.DropMe MO",
            "    Debug.Print (G Is Nothing); (MO Is Nothing)",
            "End Sub"), direct: 1, expected: "TrueTrue ;");

    // elements of arrays given by reference to a member, which gives its parameters on by reference to members of Me: the parameters are bound to the
    // elements, in no cell a call made directly gives, and the inner calls give their addresses through the members' binding (MS-VBAL §5.3.1.11): what
    // the inner members assign is what the elements hold.
    [TestMethod]
    public async Task ElementsGivenByReferenceAndGivenOnByTheMember_AreAssignedByTheMembersItCalls()
    {
        var compiled = await AssertAlikeAsync(Program(
            "Private Sub Go()",
            "    Dim T As Taker, A(1 To 2) As String, OA(1 To 2) As Thing",
            "    Set T = New Taker",
            "    A(1) = \"a\"",
            "    Set OA(1) = New Thing",
            "    OA(1).Id = 1",
            "    T.Relay A(1), OA(1)",
            "    Debug.Print A(1); T.IdOf(OA(1))",
            "End Sub"), Classes, expected: "| ~1 ; a! 7 ;");
        Assert.IsTrue(compiled.TryGetValue("Relay", out var relay) && relay.Body is not null, "Relay is compiled");
        CompiledDirectCallTests.AssertCalls(2, (relay.Body.DirectCalls, relay.Body.IndirectCalls), indirect: 2);
    }
}
