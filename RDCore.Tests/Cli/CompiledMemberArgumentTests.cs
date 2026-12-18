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
            "Public Sub DropMe(ByVal O As Thing)",
            "    Dim L As Thing", "    Set L = New Thing", "    L.Id = 3", "    Set Program.G = Nothing", "    Set Program.MO = Nothing", "End Sub",
            "Private Function IGive_Give(ByVal Text As String, ByVal Item As Thing) As Long",
            "    IGive_Give = Len(Text)", "    If Not Item Is Nothing Then IGive_Give = IGive_Give + 10 * Item.Id", "End Function")),

        // two classes with members of the same names, the first's given a String, the second's a Variant: a call bound late finds either.
        ("LbA", ClassModule("LbA", "Option Explicit",
            "Public Function LenOf(ByVal S As String) As Long", "    S = S & \"+\"", "    LenOf = Len(S)", "End Function",
            "Public Sub Bang(S As String)", "    S = S & \"!\"", "End Sub")),
        ("LbB", ClassModule("LbB", "Option Explicit",
            "Public Function LenOf(ByVal S As Variant) As Long", "    LenOf = 100 + Len(S)", "End Function",
            "Public Sub Bang(S As Variant)", "    S = S & \"?\"", "End Sub")),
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

    // elements of arrays given by reference to procedures, which give their parameters on by reference to a member: a parameter bound to an element is
    // in no cell a call made directly gives the member, which is given the element's address through its binding (MS-VBAL §5.3.1.11), and what the
    // member assigns is what the element holds.
    [TestMethod]
    public async Task ElementsGivenOnByReferenceToAMember_AreAssignedByTheMember()
    {
        var compiled = await AssertAlikeAsync(Program(
            "Private Sub Go()",
            "    Dim A(1 To 2) As String, OA(1 To 2) As Thing",
            "    Set G = New Taker",
            "    A(1) = \"e\"",
            "    Set OA(1) = New Thing",
            "    OA(1).Id = 1",
            "    Passed A(1)",
            "    PassedO OA(1)",
            "    Debug.Print A(1); OA(1).Id",
            "End Sub",
            "Private Sub Passed(T As String)",
            "    G.Bang T",
            "    G.Bang T",
            "End Sub",
            "Private Sub PassedO(O As Thing)",
            "    G.Swap O",
            "    Debug.Print O.Id",
            "End Sub"), Classes, expected: "| ~1 ; 7 ; e!! 7 ;");
        Assert.IsTrue(compiled.TryGetValue("Passed", out var passed) && passed.Body is not null, "Passed is compiled");
        Assert.IsTrue(compiled.TryGetValue("PassedO", out var passedO) && passedO.Body is not null, "PassedO is compiled");
        CompiledDirectCallTests.AssertCalls(2, (passed.Body.DirectCalls, passed.Body.IndirectCalls), indirect: 2);
    }

    // a call bound late (MS-VBAL §5.6.12) of members of the same name, of an object of a class whose member takes a String, then of one whose member
    // takes a Variant: the first is entered through its typed entry, given the String; the second, whose activation holds no String for it, is the
    // interpreter's to call (CompiledActivation.CanCallMember).
    [TestMethod]
    public async Task ACallBoundLate_OfAMemberGivenAStringOrAVariant_IsMadeAsEachMemberTakesIt()
    {
        var compiled = await AssertAlikeAsync(Program(
            "Private Sub Go()",
            "    Dim X As Object, S As String, K As Long, A As Long, B As Long",
            "    For K = 1 To 4",
            "        S = \"s\"",
            "        If K Mod 2 = 0 Then Set X = New LbB Else Set X = New LbA",
            "        A = X.LenOf(S)",
            "        B = X.LenOf(\"ab\")",
            "        X.Bang S",
            "        Debug.Print A; B; S",
            "    Next",
            "End Sub"), Classes, expected: "| 2  3 s! ; 101  102 s? ; 2  3 s! ; 101  102 s? ;");
        Assert.IsTrue(compiled.TryGetValue("Go", out var go) && go.Body is not null, "Go is compiled");
        if (!RDCore.Runtime.Compiled.CompiledExecution.HandsOverAtRandom)
        {
            Assert.IsGreaterThanOrEqualTo(3L, go.Body.DirectCalls, "the first object's members are entered through their typed entries");
        }
    }
}
