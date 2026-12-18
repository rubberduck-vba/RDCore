using static RDCore.Tests.Cli.CompiledDirectCallTests;
using static RDCore.Tests.Cli.CompiledErrorHandlingTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// A <c>String</c> field of variable length, of a class or of a standard module, compiled: held in the cell the object or the session holds it in, which
/// compiled code reads the text of and writes the text it is assigned to at once (MS-VBAL §5.4.3.8), as the interpreter does; never in an appender, since
/// another activation reaches a field while this one runs. A fixed-length <c>String</c> field, a <c>Mid</c> statement and a field given by reference stay
/// the interpreter's. A program runs the same either way.
/// </summary>
[TestClass]
public sealed class CompiledStringFieldTests
{
    private static (string Name, string Source)[] Classes(params (string Name, string[] Members)[] classes)
        => [.. classes.Select(each => (each.Name, ModuleWorkspace.ClassModule(each.Name, ["Option Explicit", .. each.Members])))];

    // the program run both ways, which agree; each procedure named is compiled with none of its statements stepped.
    private static async Task AssertCompiledAsync(string program, (string Name, string[] Members)[] classes, string expected, params string[] compiled) => await AssertCompiledAsync(program, classes, expected, true, compiled);

    private static async Task AssertCompiledAsync(string program, (string Name, string[] Members)[] classes, string expected, bool unstepped, params string[] compiled)
    {
        var results = await AssertAlikeAsync(program, Classes(classes), expected);
        foreach (var name in compiled)
        {
            Assert.IsTrue(results.TryGetValue(name, out var result), $"{name} was not called");
            Assert.IsNotNull(result.Body, $"{name}: {string.Join("; ", result.Reasons.Select(reason => $"{reason.Kind} {reason.Detail}"))}");
            Assert.IsTrue(!unstepped || result.Stepped.Count == 0, $"{name} steps: {string.Join("; ", result.Stepped.Select(reason => $"{reason.Kind} {reason.Detail}"))}");
        }
    }

    private static readonly string[] Ticket =
    [
        "Private mTitle As String",
        "Public Key As String",
        "Public Property Get Title() As String",
        "    Title = mTitle",
        "End Property",
        "Public Property Let Title(ByVal Value As String)",
        "    mTitle = Value",
        "End Property",
    ];

    // MS-VBAL §5.4.3.8: the Let of a String field, and the Get of it, in the cell the object holds it in; each object its own.
    [TestMethod]
    public async Task AStringFieldOfAClass_IsReadAndWrittenInAPropertyGetAndLet()
        => await AssertCompiledAsync(Program(
            "Public Sub Main()",
            "    Dim A As New Ticket, B As New Ticket",
            "    A.Title = \"first\"",
            "    B.Title = A.Title & \"+\"",
            "    A.Title = A.Title & B.Title",
            "    Debug.Print A.Title; \"|\"; B.Title; \"|\"; Len(A.Title)",
            "End Sub"), [("Ticket", Ticket)], "firstfirst+|first+|", "Title", "Let Title");

    // MS-VBAL §5.4.3.8: vbNullString is not "": StrPtr is 0 for the first only; LenB is the same for both.
    [TestMethod]
    public async Task ANullStringField_IsNotAnEmptyOne()
        => await AssertCompiledAsync(Program(
            "Public Sub Main()",
            "    Dim T As New Ticket",
            "    T.Check",
            "End Sub"), [("Ticket", [.. Ticket,
            "Public Sub Check()",
            "    mTitle = vbNullString",
            "    Debug.Print StrPtr(mTitle) = 0; LenB(mTitle)",
            "    mTitle = \"\"",
            "    Debug.Print StrPtr(mTitle) = 0; LenB(mTitle)",
            "    mTitle = \"ab\"",
            "    Debug.Print StrPtr(mTitle) = 0; LenB(mTitle)",
            "    mTitle = vbNullString",
            "    Debug.Print StrPtr(mTitle) = 0; Title = \"\"",
            "End Sub"])], "", false, "Check");

    // a String the program took StrPtr of, and then assigned: the field holds the text it was assigned, whose address is another String's.
    [TestMethod]
    public async Task AStringFieldTakenStrPtrOf_IsAssignedLikeAnyOther()
        => await AssertCompiledAsync(Program(
            "Public Sub Main()",
            "    Dim T As New Ticket",
            "    Debug.Print T.Pointed()",
            "End Sub"), [("Ticket", [.. Ticket,
            "Public Function Pointed() As String",
            "    Dim P As LongPtr",
            "    mTitle = \"abc\"",
            "    P = StrPtr(mTitle)",
            "    mTitle = \"xyz\"",
            "    Pointed = mTitle & (P = StrPtr(mTitle)) & Title",
            "    mTitle = \"abc\"",
            "    Pointed = Pointed & (P = StrPtr(mTitle))",
            "End Function"])], "xyz", false, "Pointed");

    // MS-VBAL §5.4.3.5: Mid on the field is the interpreter's, which writes it in place; the program is the same.
    [TestMethod]
    public async Task AMidStatementOnAStringField_IsTheSameEitherWay()
        => await AssertCompiledAsync(Program(
            "Public Sub Main()",
            "    Dim T As New Ticket",
            "    Debug.Print T.Changed()",
            "End Sub"), [("Ticket", [.. Ticket,
            "Public Function Changed() As String",
            "    mTitle = \"abcdef\"",
            "    Mid(mTitle, 2, 2) = \"ZZZ\"",
            "    mTitle = mTitle & \"!\"",
            "    Mid(mTitle, 1, 1) = \"Q\"",
            "    Changed = mTitle",
            "End Function"])], "QZZdef!", false, "Changed");

    // a String field is read by another object's method while this one appends to it in a loop: each read is of what the field holds then, never of a
    // String an appender of the first still holds.
    [TestMethod]
    public async Task AnAppendedStringField_IsReadByAnotherObjectInTheSameLoop()
        => await AssertCompiledAsync(Program(
            "Public Sub Main()",
            "    Dim T As New Ticket, W As New Watcher",
            "    Set W.Ticket = T",
            "    Debug.Print T.Grow(W)",
            "End Sub"), [("Ticket", [.. Ticket,
            "Public Function Grow(ByVal W As Watcher) As String",
            "    Dim I As Long",
            "    For I = 1 To 4",
            "        mTitle = mTitle & CStr(I)",
            "        W.Seen",
            "    Next",
            "    Grow = mTitle",
            "End Function"]), ("Watcher", ["Public Ticket As Ticket", "Public Sub Seen()", "    Debug.Print Ticket.Title", "End Sub"])],
            "1 ; 12 ; 123 ; 1234", "Grow", "Seen");

    // MS-VBAL §5.6.9.2: a String field is read when its operation is computed, after a call right of it that changes it - and as a call's argument, as the call is made.
    [TestMethod]
    public async Task AStringFieldAndACallThatChangesIt_AreEvaluatedAsTheInterpreterDoes()
        => await AssertCompiledAsync(Program(
            "Public Sub Main()",
            "    Dim T As New Ticket",
            "    Debug.Print T.Mixed()",
            "    T.Fresh",
            "End Sub"), [("Ticket", [.. Ticket,
            "Private Function Bump() As String",
            "    mTitle = mTitle & \"b\"",
            "    Bump = \"<\" & mTitle & \">\"",
            "End Function",
            "Private Function Echo(ByVal A As String, ByVal B As String) As String",
            "    Echo = A & \"/\" & B",
            "End Function",
            "Public Function Mixed() As String",
            "    mTitle = \"a\"",
            "    Mixed = mTitle & Bump()",
            "    Mixed = Mixed & \";\" & Bump() & mTitle",
            "    Mixed = Mixed & \";\" & Echo(mTitle, Bump())",
            "    mTitle = Bump()",
            "    Mixed = Mixed & \";\" & mTitle",
            "End Function",
            "Public Sub Fresh()",
            "    mTitle = \"<\" & Bump() & \">\"",
            "    Debug.Print mTitle",
            "End Sub"])], "", "Bump", "Fresh");

    // MS-VBAL §5.3.1.11: a field given by reference is the callee's second name; what it assigns is read back at once.
    [TestMethod]
    public async Task AStringFieldGivenByReference_IsWhatTheCalleeAssigns()
        => await AssertCompiledAsync(Program(
            "Public Sub Main()",
            "    Dim T As New Ticket",
            "    Debug.Print T.Passed()",
            "End Sub"), [("Ticket", [.. Ticket,
            "Private Sub Twice(ByRef S As String)",
            "    S = S & S",
            "    mTitle = mTitle & \"!\"",
            "End Sub",
            "Public Function Passed() As String",
            "    mTitle = \"ab\"",
            "    Twice mTitle",
            "    Passed = mTitle",
            "    Twice Key",
            "    Passed = Passed & \"|\" & Key & \"|\" & mTitle",
            "End Function"])], "", "Twice");

    // a Static String of a class's method is one for each object, of a module's procedure one for the session; a module field is reached from two modules.
    [TestMethod]
    public async Task AStaticStringAndAModuleStringField_AreHeldWhereTheInterpreterHoldsThem()
        => await AssertCompiledAsync(Program(
            "Public Pooled As String",
            "Public Sub Main()",
            "    Dim A As New Ticket, B As New Ticket",
            "    Debug.Print A.CountedHere(); A.CountedHere(); B.CountedHere(); A.CountedHere()",
            "    Debug.Print Counted(); Counted()",
            "    Pooled = \"s\"",
            "    A.Touch",
            "    B.Touch",
            "    Debug.Print Pooled",
            "End Sub",
            "Public Function Counted() As String",
            "    Static S As String",
            "    S = S & \"m\"",
            "    Counted = S",
            "End Function"), [("Ticket", [.. Ticket,
            "Public Function CountedHere() As String",
            "    Static S As String",
            "    S = S & \"c\"",
            "    CountedHere = S",
            "End Function",
            "Public Sub Touch()",
            "    Pooled = Pooled & \"t\"",
            "End Sub"])], "stt", "Counted", "CountedHere", "Touch");

    // a fixed-length String pads and truncates: its field is the interpreter's, and a program with one runs the same.
    [TestMethod]
    public async Task AFixedLengthStringField_StaysTheInterpretersAndRunsTheSame()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Dim T As New Ticket",
            "    Debug.Print T.Fixed()",
            "End Sub"), Classes(("Ticket", ["Private mFixed As String * 5", .. Ticket,
            "Public Function Fixed() As String",
            "    mFixed = \"abcdefg\"",
            "    Fixed = mFixed & \"|\"",
            "    mFixed = \"ab\"",
            "    Fixed = Fixed & mFixed & \"|\" & Len(mFixed) & mTitle",
            "End Function"])), "abcde|ab   |5");

    // MS-VBAL §5.3.1: a field assigned in a With Me block, and the field of Me read after a Set that destroys an object whose Terminate writes it.
    [TestMethod]
    public async Task AStringFieldWrittenByATerminateAndInAWithBlock_IsWhatTheyLeft()
        => await AssertCompiledAsync(Program(
            "Public Sub Main()",
            "    Dim T As New Ticket",
            "    Debug.Print T.Swapped()",
            "End Sub"), [("Ticket", [.. Ticket,
            "Public Function Swapped() As String",
            "    Dim D As Doomed",
            "    mTitle = \"before\"",
            "    Set D = New Doomed",
            "    Set D.Owner = Me",
            "    Set D = Nothing",
            "    Swapped = mTitle",
            "    With Me",
            "        mTitle = mTitle & \"+with\"",
            "        Swapped = Swapped & \";\" & mTitle",
            "    End With",
            "End Function"]), ("Doomed", ["Public Owner As Ticket", "Private Sub Class_Terminate()", "    Owner.Title = \"terminated\"", "End Sub"])],
            "", "Swapped");

    // a String field written by an event handler of the class.
    [TestMethod]
    public async Task AStringFieldWrittenInAnEventHandler_IsReadByCompiledCode()
        => await AssertCompiledAsync(Program(
            "Public Sub Main()",
            "    Dim S As New Source, K As New Sink",
            "    Debug.Print K.Run(S)",
            "End Sub"), [("Source", ["Public Event Fired(ByVal N As Long)", "Public Sub Fire(ByVal N As Long)", "    RaiseEvent Fired(N)", "End Sub"]),
            ("Sink", ["Private WithEvents mSource As Source", "Private mLog As String",
            "Public Function Run(ByVal S As Source) As String",
            "    Dim I As Long",
            "    Set mSource = S",
            "    For I = 1 To 3",
            "        mLog = mLog & \"(\"",
            "        mSource.Fire I",
            "        mLog = mLog & mLog",
            "    Next",
            "    Run = mLog",
            "End Function",
            "Private Sub mSource_Fired(ByVal N As Long)",
            "    mLog = mLog & CStr(N)",
            "End Sub"])], "", "mSource_Fired");

    // the field of an object that was not made yet, an uninitialised one, and one reached from outside the class, whose Let compiled code runs in the object.
    [TestMethod]
    public async Task AStringFieldNeverAssigned_IsTheZeroLengthString()
        => await AssertCompiledAsync(Program(
            "Public Sub Main()",
            "    Dim T As New Ticket",
            "    Debug.Print \"[\" & T.Title & \"]\"; Len(T.Title); T.Title = \"\"; T.Title = vbNullString",
            "    T.Key = \"k\"",
            "    T.Title = T.Key",
            "    Debug.Print T.Title & T.Key",
            "End Sub"), [("Ticket", Ticket)], "", "Title", "Let Title");
}
