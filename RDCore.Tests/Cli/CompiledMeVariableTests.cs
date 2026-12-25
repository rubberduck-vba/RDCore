using RDCore.Runtime.Compiled;
using static RDCore.Tests.Cli.CompiledErrorHandlingTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// A public variable of the procedure's own class named through <c>Me</c> (MS-VBAL §5.6.11, §5.6.12): compiled code reads and writes a scalar or a
/// <c>String</c> one where it reads and writes the variable named alone, and calls the <c>Property Let</c> or <c>Property Set</c> a <c>Let</c> or a
/// <c>Set</c> of a property of <c>Me</c> names. Given to a parameter passed by reference, <c>Me.N</c> is a copy where <c>N</c> is the variable.
/// </summary>
[TestClass]
public sealed class CompiledMeVariableTests
{
    // N is 20 and S is "i" once a Gauge is made; it prints both when it terminates. Held is a variable of the program's module.
    private static (string Name, string Source)[] Gauge(params string[] work) =>
    [
        ("Gauge", ModuleWorkspace.ClassModule("Gauge",
        [
            "Attribute VB_PredeclaredId = True",
            "Option Explicit",
            "Public Event Growing(ByRef X As Long)",
            "Public N As Long",
            "Public D As Double",
            "Public S As String",
            "Public B As Byte",
            "Public F As Boolean",
            "Public V As Variant",
            "Public O As Gauge",
            "Private mP As Long",
            "Private Sub Class_Initialize()",
            "    Me.N = 10",
            "    Me.S = \"i\"",
            "    Me.N = Me.N + N",
            "End Sub",
            "Private Sub Class_Terminate()",
            "    Debug.Print \"gone\" & Me.N & Me.S",
            "End Sub",
            "Public Property Get P() As Long",
            "    P = mP",
            "End Property",
            "Public Property Let P(ByVal Value As Long)",
            "    mP = Value",
            "End Property",
            "Public Property Let Kept(ByVal Value As Long)",
            "    mP = Value",
            "    Err.Raise 5",
            "End Property",
            "Public Property Let Bad(ByVal Value As Long)",
            "    Err.Raise 5",
            "End Property",
            "Public Property Let Chain(ByVal Value As Long)",
            "    If Value > 0 Then Me.Chain = Value - 1",
            "    Me.N = Me.N + Value",
            "End Property",
            "Public Property Let Dropped(ByVal Value As Long)",
            "    Set Held = Nothing",
            "    Me.N = Me.N + Value",
            "End Property",
            "Public Property Set Peer(ByVal Value As Gauge)",
            "    Set O = Value",
            "End Property",
            "Public Property Get Twice() As Long",
            "    Twice = Me.N * 2",
            "End Property",
            "Private Sub Grow(ByRef X As Long)",
            "    X = X + 100",
            "End Sub",
            "Private Function Grown(ByRef X As Long) As Long",
            "    X = X + 100",
            "    Grown = X",
            "End Function",
            "Private Sub Mark(ByRef T As String)",
            "    T = T & \"!\"",
            "End Sub",
            "Private Sub GrowAll(ParamArray Items() As Variant)",
            "    Items(0) = Items(0) + 100",
            "End Sub",
            "Public Function Bump() As Long",
            "    N = N + 1",
            "    Bump = N",
            "End Function",
            "Public Sub Shadow(ByVal N As Long)",
            "    N = N + 1",
            "    Me.N = Me.N + N",
            "    Debug.Print N & \"/\" & Me.N",
            "End Sub",
            "Public Sub Down(ByVal K As Long)",
            "    If K = 0 Then Exit Sub",
            "    Me.N = Me.N + K",
            "    Down K - 1",
            "End Sub",
            "Public Function Reads(ByVal Times As Long) As Long",
            "    Dim I As Long, T As String",
            "    For I = 1 To Times",
            "        If Me.N > 5 Then Reads = Reads + Me.N * 2",
            "        T = Me.S",
            "        N = N + 1",
            "    Next",
            "    S = T & \"!\"",
            "End Function",
            "Public Sub Writes(ByVal Times As Long)",
            "    Dim I As Long",
            "    For I = 1 To Times",
            "        Me.N = I",
            "        Me.D = I / 4",
            "        Me.F = I Mod 2 = 0",
            "        Me.S = Me.S & I",
            "    Next",
            "End Sub",
            "Public Sub Lets(ByVal Times As Long)",
            "    Dim I As Long",
            "    For I = 1 To Times",
            "        Me.P = I * 2",
            "        Set Me.Peer = Nothing",
            "    Next",
            "End Sub",
            "Public Sub Work()",
            .. work.Select(static line => "    " + line),
            "End Sub",
        ])),
    ];

    private static string MainOf(params string[] lines)
        => "Public Held As Gauge\r\nPublic Sub Main()\r\n" + string.Concat(lines.Select(static line => $"    {line}\r\n")) + "End Sub\r\n";

    // the statements of Work, one to a line of the row, run on a Gauge made for them.
    private static Task<IReadOnlyDictionary<string, CompilationResult>> AssertWorkAsync(string work, string? expected)
        => AssertAlikeAsync(MainOf("Dim G As Gauge", "Set G = New Gauge", "G.Work"), Gauge(work.Split('\n')), expected);

    // the interpreter runs no statement of the procedure, neither on its own nor as a support call.
    [TestMethod]
    [DataRow("Reads", "Debug.Print G.Reads(3) & \"/\" & G.S", "126/i!")]
    [DataRow("Writes", "G.Writes 3: Debug.Print G.N & \"/\" & G.D & \"/\" & G.F & \"/\" & G.S", "3/0.75/False/i123")]
    [DataRow("Lets", "G.Lets 3: Debug.Print G.P & \"/\" & (G.O Is Nothing)", "6/True")]
    public async Task AMemberOfMe_IsReadAndAssignedByCompiledCodeAlone(string procedure, string line, string expected)
    {
        var compiled = await AssertAlikeAsync(MainOf("Dim G As Gauge", "Set G = New Gauge", line), Gauge(), expected);

        Assert.IsTrue(compiled.TryGetValue(procedure, out var result), $"{procedure} was not called");
        var body = result.Body ?? throw new AssertFailedException($"{procedure}: {string.Join("; ", result.Reasons.Select(reason => $"{reason.Kind} {reason.Detail}"))}");

        // the variable is reached where its bare name is, and is not looked up on the object at each access, as a variable of another object is.
        Assert.IsEmpty(body.MemberFields, $"{procedure} looks up {body.MemberFields.Count} variables on an object");

        // under the random walk-back any activation may be handed to the interpreter, which is what that run is for.
        if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.AreEqual("stepped 0, recoveries 0, walk-backs 0, support calls 0",
                $"stepped {result.Stepped.Count}, recoveries {body.Recoveries}, walk-backs {body.WalkBacks}, support calls {body.SupportCallsMade}");
        }
    }

    [TestMethod]
    [DataRow("Me.N = Me.N + 1\nDebug.Print N & \"/\" & Me.N", "21/21")]
    [DataRow("N = 5\nDebug.Print \"v\" & Me.N\nMe.N = 6\nDebug.Print \"v\" & N", "v5 ; v6")]
    [DataRow("Me.S = Me.S & \"a\" & Me.S\nDebug.Print S & \"/\" & Me.S", "iai/iai")]
    [DataRow("Me.S = vbNullString\nDebug.Print StrPtr(S) = 0", "True")]
    [DataRow("Shadow 4", "5/25")]
    [DataRow("Down 3\nDebug.Print \"v\" & Me.N", "v26")]
    [DataRow("Debug.Print \"v\" & Twice & \"/\" & Me.Twice", "v40/40")]
    [DataRow("Me.B = 2.5\nDebug.Print \"v\" & Me.B", "v2")]
    [DataRow("Me.V = \"t\"\nDebug.Print Me.V & V", "tt")]
    [DataRow("With Me\n.N = .N + 1\n.S = .S & \"w\"\nDebug.Print .N & .S\nEnd With", "21iw")]
    [DataRow("Dim X As Object\nSet X = Me\nX.N = X.N + 1\nDebug.Print \"v\" & Me.N", "v21")]
    [DataRow("Do While Me.N < 23\nMe.N = Me.N + 1\nLoop\nDebug.Print \"v\" & N", "v23")]
    [DataRow("Debug.Print VarPtr(N) <> 0\nMe.N = Me.N + 1\nDebug.Print \"v\" & N", "True ; v21")]
    [DataRow("Me.N = Bump()\nDebug.Print \"v\" & N", "v21")]
    public async Task AVariableNamedThroughMe_IsTheVariableItsBareNameIs(string work, string expected)
        => await AssertWorkAsync(work, $"Completed | {expected} ; gone");

    // MS-VBAL §5.3.1.11: a parameter passed by reference given N is a second name for the variable, and given Me.N, holds a copy (observed in Excel).
    [TestMethod]
    [DataRow("Grow Me.N\nDebug.Print \"v\" & N", "v20")]
    [DataRow("Grow N\nDebug.Print \"v\" & Me.N", "v120")]
    [DataRow("Debug.Print \"v\" & Grown(Me.N)\nDebug.Print \"v\" & N", "v120 ; v20")]
    [DataRow("Mark Me.S\nDebug.Print \"v\" & S", "vi")]
    public async Task GivenByReference_MeNIsACopy_AndNTheVariable(string work, string expected)
        => await AssertWorkAsync(work, $"Completed | {expected} ; gone");

    [TestMethod]
    public async Task GivenToAParamArray_MeNIsWhatTheInterpreterGives()
        => await AssertWorkAsync("GrowAll Me.N\nDebug.Print \"v\" & N", expected: null);

    [TestMethod]
    public async Task GivenToAnEvent_MeNIsWhatTheInterpreterGives()
        => await AssertAlikeAsync(MainOf("Dim G As Gauge, L As Listener", "Set G = New Gauge", "Set L = New Listener", "L.Hear G", "G.Work"),
        [
            .. Gauge("RaiseEvent Growing(Me.N)", "Debug.Print \"v\" & N"),
            ("Listener", ModuleWorkspace.ClassModule("Listener",
                "Option Explicit",
                "Private WithEvents mG As Gauge",
                "Public Sub Hear(ByVal G As Gauge)",
                "    Set mG = G",
                "End Sub",
                "Private Sub mG_Growing(ByRef X As Long)",
                "    X = X + 100",
                "    Debug.Print \"heard\" & X",
                "End Sub")),
        ], expected: "heard120 ; v");

    // the property is called once, with the object as its Me: one that raises an error, one that assigns itself, and one that is given an object.
    [TestMethod]
    [DataRow("Me.P = 4\nDebug.Print Me.P & P", "44")]
    [DataRow("On Error Resume Next\nMe.Bad = 1\nDebug.Print \"e\" & Err.Number", "e5")]
    [DataRow("On Error Resume Next\nMe.Kept = 7\nDebug.Print Err.Number & \"/\" & P", "5/7")]
    [DataRow("Me.P = 4\nMe.P = Me.P + 1\nDebug.Print \"v\" & P", "v5")]
    [DataRow("With Me\n.P = 4\n.P = .P + 1\nEnd With\nDebug.Print \"v\" & P", "v5")]
    [DataRow("Me.Chain = 3\nDebug.Print \"v\" & N", "v26")]
    [DataRow("Set Me.Peer = New Gauge\nMe.O.N = 7\nDebug.Print O.N & \"/\" & N", "7/20")]
    [DataRow("Set Me.O = New Gauge\nSet Me.O = Nothing\nDebug.Print \"after\"", "gone20i ; after")]
    public async Task APropertyOfMe_IsAssigned(string work, string expected)
        => await AssertWorkAsync(work, $"Completed | {expected} ; gone");

    [TestMethod]
    public async Task APropertyOfMe_ThatLetsGoOfTheLastVariableHoldingTheObject_RunsToItsEnd()
        => await AssertAlikeAsync(MainOf("Set Held = New Gauge", "Held.Work", "Debug.Print Held Is Nothing"),
            Gauge("Me.Dropped = 5", "Debug.Print \"v\" & Me.N"), "Completed | v25 ; gone25i ; True |");

    // MS-VBAL §5.4.3.8: a value the variable's type does not hold leaves the variable as it was.
    [TestMethod]
    [DataRow("On Error Resume Next\nMe.B = 7\nMe.B = 300\nDebug.Print Err.Number & \"/\" & B", "6/7")]
    [DataRow("Dim T As String\nT = \"x\"\nOn Error Resume Next\nMe.N = T\nDebug.Print Err.Number & \"/\" & N", "13/20")]
    [DataRow("Me.P = 4\nOn Error Resume Next\nMe.P = 3000000000#\nDebug.Print Err.Number & \"/\" & P", "6/4")]
    [DataRow("V = Null\nOn Error Resume Next\nMe.S = V\nDebug.Print Err.Number & \"/\" & S", "94/i")]
    [DataRow("On Error Resume Next\nMe.B = Me.N + Bump() * 100\nDebug.Print Err.Number & \"/\" & B & \"/\" & N", "6/0/21")]
    public async Task AValueTheVariableDoesNotHold_LeavesItAsItWas(string work, string expected)
        => await AssertWorkAsync(work, $"Completed | {expected} ; gone");

    // the error is raised at its statement: both runs name the same line, and the same procedures on the stack.
    [TestMethod]
    [DataRow("Me.N = 1\nMe.B = 300\nMe.N = 2", " | 6 ")]
    [DataRow("Dim T As String\nT = \"x\"\nMe.N = T\nMe.N = 2", " | 13 ")]
    [DataRow("Me.N = 1\nMe.Bad = 1\nMe.N = 2", " | 5 ")]
    public async Task AnErrorNothingHandles_IsRaisedAtItsStatement(string work, string error)
        => await AssertWorkAsync(work, error);

    // MS-VBAL §5.4.3.8: a Double operation past the range of a Double leaves a variable named alone infinite, and a member of an object as it was.
    // observed in Excel.
    [TestMethod]
    [DataRow("Me.D = Me.D * 10", "6/1E+308/20")]
    [DataRow("Me.D = D * 10", "6/1E+308/20")]
    [DataRow("D = Me.D * 10", "6/inf/20")]
    [DataRow("D = D * 10", "6/inf/20")]
    [DataRow("Me.D = D / Z", "11/1E+308/20")]
    public async Task ADoubleThatOverflows_IsStoredInAVariable_AndNotInAMember(string let, string expected)
        => await AssertWorkAsync(Overflowing(let), $"Completed | {expected} ; gone");

    // no row of Excel's for these: the two engines agree on them. Bump() adds one to N, once.
    [TestMethod]
    [DataRow("Me.D = D * 10 * Bump()")]
    [DataRow("Me.D = (Me.D * 10)")]
    [DataRow("Me.D = Me.D / Z")]
    public async Task ADoubleThatOverflows_IsTheSameInCompiledCode(string let)
        => await AssertWorkAsync(Overflowing(let), expected: null);

    private static string Overflowing(string let)
        => $"Dim Z As Double\nOn Error Resume Next\nMe.D = 1E+308\n{let}\nDebug.Print Err.Number & \"/\" & D & \"/\" & N";

    // the product is a little less than 3.5 in the extended format, and 3.5 as a Double: a Long let the one is 3, and let the other 4 (MS-VBAL §5.5.1.2.1.1).
    // observed in Excel.
    [TestMethod]
    [DataRow("Me.N = Me.D * E")]
    [DataRow("Me.N = D * E")]
    [DataRow("N = D * E")]
    public async Task AProductUnderThreeAndAHalf_IsThreeAsALong(string let)
        => await AssertWorkAsync(Rounding(let), "Completed | v3 ; gone");

    // no row of Excel's: the two engines agree.
    [TestMethod]
    public async Task AProductOfAMemberOfMe_LetToAVariable_IsTheSameInCompiledCode()
        => await AssertWorkAsync(Rounding("N = Me.D * E"), expected: null);

    private static string Rounding(string let) => $"Dim E As Double\nMe.D = 1 + 2 ^ -27\nE = 3.5 - 3.5 * 2 ^ -27\n{let}\nDebug.Print \"v\" & N";

    // the same product, given to a Property Let whose parameter is a Long.
    [TestMethod]
    public async Task AProductGivenToALongProperty_IsRoundedOnce()
        => await AssertWorkAsync("Dim E As Double\nMe.D = 1 + 2 ^ -27\nE = 3.5 - 3.5 * 2 ^ -27\nMe.P = D * E\nDebug.Print \"v\" & P", "Completed | v3 ; gone");

    // MS-VBAL §5.6.10, §5.6.11: a local variable of the member's name is the one the bare name is, and the member is reached through Me.
    [TestMethod]
    public async Task ALocalOfTheMembersName_IsNotTheMember()
        => await AssertWorkAsync("Dim N As String\nN = \"7\"\nMe.N = N\nDebug.Print (Me.N + 1) & \"/\" & N & \"/\" & TypeName(N)", "Completed | 8/7/String ; gone7i");

    // MS-VBAL §5.6.9: a variable read beside a call that changes it is read when the interpreter reads it, and the call is made once.
    [TestMethod]
    [DataRow("Debug.Print Me.N + Bump()")]
    [DataRow("Debug.Print Bump() + Me.N")]
    [DataRow("Me.N = Me.N + Bump()")]
    [DataRow("Me.D = 1.5\nDebug.Print Me.D + Bump()")]
    [DataRow("Debug.Print Me.N < Bump()")]
    [DataRow("Debug.Print Me.S & Bump() & Me.S")]
    [DataRow("Me.S = Me.S & Bump()")]
    public async Task AVariableNamedThroughMe_BesideACallThatChangesIt_IsReadWhenTheInterpreterReadsIt(string work)
        => await AssertWorkAsync(work + "\nDebug.Print N & \"/\" & S", expected: null);

    [TestMethod]
    public async Task TheVariableNamedThroughMe_IsTheOneOfTheObjectCalled()
        => await AssertAlikeAsync(MainOf("Dim A As Gauge, B As Gauge", "Set A = New Gauge", "Set B = New Gauge", "A.Writes 2", "B.Writes 5", "A.Work",
            "Debug.Print A.N & \"/\" & B.N", "Set A = Nothing", "Debug.Print \"after\""), Gauge("Me.N = Me.N + 1"), "3/5 ; gone3i12 ; after");

    // MS-VBAL §5.2.4.1.2: the default instance of the class is one object, which each call is a call on.
    [TestMethod]
    public async Task TheVariableNamedThroughMe_InTheDefaultInstance_KeepsItsValueBetweenCalls()
        => await AssertAlikeAsync(MainOf("Gauge.Work", "Gauge.Work", "Debug.Print \"v\" & Gauge.N"), Gauge("Me.N = Me.N + 1"), "v22");
}
