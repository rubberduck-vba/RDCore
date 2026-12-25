using Microsoft.Extensions.Logging.Abstractions;
using RDCore.CLI.Host.Handlers;
using RDCore.Runtime.Compiled;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.CompiledDirectCallTests;
using static RDCore.Tests.Cli.CompiledErrorHandlingTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// A loop in which compiled code would do nothing, in a procedure it does something in elsewhere: the interpreter runs that loop whole, and the rest of
/// the procedure is compiled. A program runs the same either way: what it prints, how often it does each thing, its errors and where they are.
/// </summary>
[TestClass]
public sealed class CompiledLoopLeftToTheInterpreterTests
{
    // a cap on a hang, not a budget: each wait is on the event itself.
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(5);

    // the class of P, a variable of the module declared As Object. What a member of it returns is a Variant, and within an expression an operand the
    // interpreter evaluates: a statement that calls one there is what each loop left to the interpreter is made of. Each counts how often it was called.
    private static readonly (string Name, string Source)[] Classes =
    [
        ("Piece", ModuleWorkspace.ClassModule("Piece", "Option Explicit",
            "Public Calls As Long", "Private M As Long",
            "Public Function Text() As String", "    Calls = Calls + 1", "    Text = \"x\"", "End Function",
            "Public Function Size(ByVal S As String) As Long", "    Size = Len(S)", "End Function",
            "Public Function Following(ByVal N As Long) As Long", "    Calls = Calls + 1", "    If N = 2 Then Err.Raise 1003",
                "    Following = N + 1", "End Function",
            "Public Property Let Level(ByVal N As Long)", "    M = N", "End Property",
            "Public Function Bump(N As Long) As Long", "    Calls = Calls + 1", "    N = N + 1", "    Bump = N", "End Function",
            "Public Function Itself() As Object", "    Calls = Calls + 1", "    Set Itself = Me", "End Function")),
        ("Dies", ModuleWorkspace.ClassModule("Dies", "Private Sub Class_Terminate()", "    Debug.Print \"gone\"", "End Sub")),
    ];

    // Main, whose statements after P and Items are made are the lines given up to its End Sub, and what follows it.
    private static string Starting(params string[] lines) => Program(["Option Explicit", "Public P As Object", "Public Items As Collection", "Public M As Long",
        "Public G As Variant", "Public Sub Main()", "    Set P = New Piece", "    Set Items = New Collection",
        "    Items.Add 1", "    Items.Add 2", "    Items.Add 3", .. lines]);

    // a function that runs the lines of body, then says what each variable holds and how often P was called; what rest holds is after its Exit Function.
    private static string Working(string body, string rest = "") => Starting([
        "    Debug.Print Work()",
        "End Sub",
        "Private Function Work() As String",
        "Dim I As Long, T As Long, N As Long, S As String, V As Variant",
        .. body.Split('|'),
        "Done:",
        "Work = N & \"|\" & S & \"|\" & T & \"|\" & I & \"|\" & P.Calls",
        "Exit Function",
        .. rest.Split('|'),
        "End Function"]);

    private const string Hot = "For I = 1 To 4|T = T + I|Next";

    // the program run by both engines, printing what is expected, and the procedure compiled.
    private static async Task AssertLeavesAsync(string program, string procedure, string expected, IReadOnlyList<(string Name, string Source)>? classes = null)
        => AssertStaysCompiled(procedure, await AssertAlikeAsync(program, classes ?? Classes, expected));

    private static void AssertStaysCompiled(string procedure, IReadOnlyDictionary<string, CompilationResult> compiled)
    {
        var result = compiled[procedure];
        Assert.IsNotNull(result.Body, string.Join("; ", result.Reasons.Select(reason => $"{reason.Kind} {reason.Detail}")));
    }

    // what Work prints is N|S|T|I|the calls of P.
    [TestMethod]
    [DataRow(Hot + "|Do|S = S & P.Text|Loop Until P.Size(S) >= 3", "0|xxx|10|5|3", DisplayName = "after the compiled loop")]
    [DataRow("Do|S = S & P.Text|Loop Until P.Size(S) >= 3|" + Hot, "0|xxx|10|5|3", DisplayName = "before the compiled loop")]
    [DataRow("For I = 1 To 4|T = T + I|S = \"\"|Do|S = S & P.Text|Loop Until P.Size(S) >= 3|Next", "0|xxx|10|5|12", DisplayName = "inside the compiled loop")]
    [DataRow("Do|S = S & P.Text|Loop Until P.Size(S) >= 3|" + Hot + "|Do|N = P.Bump(N) + 0|Loop Until P.Size(S) <= N", "3|xxx|10|5|6",
        DisplayName = "two, on either side of the compiled loop")]
    [DataRow("Do While P.Size(S) < 3|S = S & P.Text|Loop|" + Hot, "0|xxx|10|5|3", DisplayName = "Do While")]
    [DataRow("Do Until P.Size(S) >= 3|S = S & P.Text|Loop|" + Hot, "0|xxx|10|5|3", DisplayName = "Do Until")]
    [DataRow("While P.Size(S) < 3|S = S & P.Text|Wend|" + Hot, "0|xxx|10|5|3", DisplayName = "While")]
    [DataRow("For Each V In Items|S = S & P.Text|Next|" + Hot, "0|xxx|10|5|3", DisplayName = "For Each")]
    [DataRow("For M = 1 To 3|S = S & P.Text|Next|" + Hot, "0|xxx|10|5|3", DisplayName = "a For that counts with a variable of the module")]
    [DataRow("Again:|S = S & P.Text|If P.Size(S) < 3 Then GoTo Again|" + Hot, "0|xxx|10|5|3", DisplayName = "a GoTo backwards")]
    [DataRow("Do|S = S & P.Text|Do|N = P.Bump(N) + 0|Loop Until P.Size(S) < N|Loop Until P.Size(S) >= 3|" + Hot, "4|xxx|10|5|7",
        DisplayName = "one inside another")]
    [DataRow("One:|S = S & P.Text|Two:|N = P.Bump(N) + 0|If P.Size(S) < 3 Then GoTo One|If P.Size(S) + 2 > N Then GoTo Two|" + Hot, "5|xxx|10|5|8",
        DisplayName = "two made with GoTo that overlap")]
    public async Task ALoopCompiledCodeDoesNothingIn_IsTheInterpreters_AndTheOthersAreCompiled(string body, string expected)
        => await AssertLeavesAsync(Working(body), "Work", $"| {expected} |");

    // the loop is given to the interpreter once each time the program enters it, and never again at a pass: at most 1 for the loop beside, 3 for the one the
    // compiled loop enters at each of its 3 passes, and 1 more for the last statement, which calls P. A loop inside another left to it, or that overlaps
    // one, is of the same hand-over.
    [TestMethod]
    [DataRow("For I = 1 To 3|T = T + I|Next|Do|S = S & P.Text|Loop Until P.Size(S) >= 10", 2L, DisplayName = "beside, 10 passes")]
    [DataRow("For I = 1 To 3|T = T + I|Next|Do|S = S & P.Text|Loop Until P.Size(S) >= 100", 2L, DisplayName = "beside, 100 passes")]
    [DataRow("For I = 1 To 3|T = T + I|S = \"\"|Do|S = S & P.Text|Loop Until P.Size(S) >= 10|Next", 4L, DisplayName = "inside, 10 passes")]
    [DataRow("Do|S = S & P.Text|Loop Until P.Size(S) >= 3|" + Hot + "|Do|N = P.Bump(N) + 0|Loop Until P.Size(S) <= N", 3L, DisplayName = "on either side")]
    [DataRow("Do|S = S & P.Text|Do|N = P.Bump(N) + 0|Loop Until P.Size(S) < N|Loop Until P.Size(S) >= 3|" + Hot, 2L, DisplayName = "one inside another")]
    [DataRow("One:|S = S & P.Text|Two:|N = P.Bump(N) + 0|If P.Size(S) < 3 Then GoTo One|If P.Size(S) + 2 > N Then GoTo Two|" + Hot, 2L,
        DisplayName = "two made with GoTo that overlap")]
    public async Task TheLoopIsHandedOver_OnceForEachTimeItIsEntered(string body, long atMost)
        => await AssertHandsOverAtMostAsync(Working(body), "Work", atMost, Classes);

    // a For in which compiled code can do nothing is the interpreter's whole, its statement and its Next included, whatever counts it: at most 1 hand-over
    // for the loop and 1 for the last statement, however many its passes. After the compiled loop, I is 5.
    [TestMethod]
    [DataRow("I", 5, 6, DisplayName = "a Long counter, 5 passes")]
    [DataRow("I", 50, 51, DisplayName = "a Long counter, 50 passes")]
    [DataRow("V", 5, 5, DisplayName = "a Variant counter, 5 passes")]
    [DataRow("V", 50, 5, DisplayName = "a Variant counter, 50 passes")]
    [DataRow("M", 5, 5, DisplayName = "a counter of the module, 5 passes")]
    [DataRow("M", 50, 5, DisplayName = "a counter of the module, 50 passes")]
    public async Task APlainFor_IsHandedOverOnce_HoweverManyItsPasses(string counter, int passes, int after)
        => await AssertHandsOverAtMostAsync(Working($"{Hot}|For {counter} = 1 To {passes}|N = P.Bump(N) + 0|Next"), "Work", 2, Classes,
            $"| {passes}||10|{after}|{passes} |");

    // For loops inside one another and one after the other, left before their end, and left and entered again with GoTo. A For around one is run whole
    // with it, unless compiled code does something else in it, and then the inner loop is handed over at each of its 3 passes. A For with nothing in it
    // stays compiled.
    [TestMethod]
    [DataRow(Hot + "|For I = 1 To 3|For T = 1 To 5|N = P.Bump(N) + 0|Next|Next", 2L, "15||6|4|15", DisplayName = "one inside another, 5 passes")]
    [DataRow(Hot + "|For I = 1 To 3|For T = 1 To 50|N = P.Bump(N) + 0|Next|Next", 2L, "150||51|4|150", DisplayName = "one inside another, 50 passes")]
    [DataRow(Hot + "|For I = 1 To 3|S = S & \"-\"|For T = 1 To 5|N = P.Bump(N) + 0|Next|Next", 4L, "15|---|6|4|15",
        DisplayName = "inside a compiled loop, 5 passes")]
    [DataRow(Hot + "|For I = 1 To 3|S = S & \"-\"|For T = 1 To 50|N = P.Bump(N) + 0|Next|Next", 4L, "150|---|51|4|150",
        DisplayName = "inside a compiled loop, 50 passes")]
    [DataRow(Hot + "|For I = 1 To 5|N = P.Bump(N) + 0|Next|For I = 1 To 5|N = P.Bump(N) + 0|Next", 3L, "10||10|6|10",
        DisplayName = "one after the other, 5 passes")]
    [DataRow(Hot + "|For I = 1 To 50|N = P.Bump(N) + 0|Next|For I = 1 To 50|N = P.Bump(N) + 0|Next", 3L, "100||10|51|100",
        DisplayName = "one after the other, 50 passes")]
    [DataRow(Hot + "|For I = 1 To 100|N = P.Bump(N) + 0|If P.Size(\"\") + N = 5 Then Exit For|Next", 2L, "5||10|5|5",
        DisplayName = "Exit For, 5 passes")]
    [DataRow(Hot + "|For I = 1 To 100|N = P.Bump(N) + 0|If P.Size(\"\") + N = 50 Then Exit For|Next", 2L, "50||10|50|50",
        DisplayName = "Exit For, 50 passes")]
    [DataRow(Hot + "|For I = 1 To 5|GoTo Away|Back:|Next|GoTo Past|Away:|N = P.Bump(N) + 0|GoTo Back|Past:", 2L, "5||10|6|5",
        DisplayName = "GoTo out of it and into it, 5 passes")]
    [DataRow(Hot + "|For I = 1 To 50|GoTo Away|Back:|Next|GoTo Past|Away:|N = P.Bump(N) + 0|GoTo Back|Past:", 2L, "50||10|51|50",
        DisplayName = "GoTo out of it and into it, 50 passes")]
    [DataRow("Do|N = P.Bump(N) + 0|Loop Until P.Size(\"\") + N >= 3|For I = 1 To 50|Next", 2L, "3||0|51|3",
        DisplayName = "a For with nothing in it")]
    [DataRow("T = 4|T = T * 3 + 1|For I = 1 To 2|N = P.Bump(N) + 0|Next", 2L, "2||13|3|2", DisplayName = "among statements, in a procedure with no other loop")]
    public async Task AForLeftToTheInterpreter_IsHandedOverOnceForEachTimeItIsEntered(string body, long atMost, string expected)
        => await AssertHandsOverAtMostAsync(Working(body), "Work", atMost, Classes, $"| {expected} |");

    // a RaiseEvent compiled code makes, and a GoSub whose subroutine it runs, are something it does at each pass: the loop stays compiled, though no other
    // loop of the procedure is, and each of its 5 passes hands over the one statement that calls P; the statement after the loop is 1 more.
    [TestMethod]
    public async Task ARaiseEventInTheLoop_IsWhatTheLoopIsCompiledFor()
        => await AssertHandsOverAtMostAsync(Starting(
            "    Dim Source As New Ticker",
            "    Debug.Print Source.Work()",
            "End Sub"), "Work", 6, [.. Classes, ("Ticker", ModuleWorkspace.ClassModule("Ticker", "Option Explicit",
                "Public Event Tick(ByVal N As Long)",
                "Public Function Work() As String",
                "    Dim I As Long, N As Long",
                "    For I = 1 To 5",
                "        RaiseEvent Tick(I)",
                "        N = P.Bump(N) + 0",
                "    Next",
                "    Work = N & \"|\" & P.Calls",
                "End Function"))], "| 5|5 |");

    // a property the loop assigns, whose value, a Currency given to a Long, compiled code works out and does not convert: the assignment alone is not a gain, but
    // with the For's Next it is what the loop is compiled for, there being nothing else in the procedure. At each of its 5 passes at most the property and
    // the statement that calls P are handed over; the statement after the loop is 1 more.
    [TestMethod]
    public async Task APropertyAssignedInAFor_IsWhatTheLoopIsCompiledFor()
        => await AssertHandsOverAtMostAsync(Starting(
            "    Debug.Print Work(New Piece, 1.5)",
            "End Sub",
            "Private Function Work(ByVal Q As Piece, ByVal C As Currency) As String",
            "    Dim I As Long, N As Long",
            "    For I = 1 To 5",
            "        Q.Level = C * 2",
            "        N = P.Bump(N) + 0",
            "    Next",
            "    Work = N & \"|\" & P.Calls",
            "End Function"), "Work", 11, Classes, "| 5|5 |");

    [TestMethod]
    public async Task AGoSubInTheLoop_IsWhatTheLoopIsCompiledFor()
        => await AssertHandsOverAtMostAsync(Working("For I = 1 To 5|GoSub Count|N = P.Bump(N) + 0|Next", "Count:|T = T + 1|Return"), "Work", 6, Classes,
            "| 5||5|6|5 |");

    // where the program leaves the loop, and what it finds there: a For around it still has its counter, its end and its step, and a loop entered at its last
    // instruction, which falls through to the next, has its variables read back too.
    [TestMethod]
    [DataRow("Do|S = S & P.Text|If P.Size(S) >= 3 Then Exit Do|Loop|" + Hot, "0|xxx|10|5|3", DisplayName = "Exit Do")]
    [DataRow("For I = 1 To 4|T = T + I|Do|S = S & P.Text|If P.Size(S) > I Then Exit For|Loop|Next", "0|xx|1|1|2", DisplayName = "Exit For, of the loop around")]
    [DataRow("Do|S = S & P.Text|If P.Size(S) = 3 Then GoTo Past|Loop|" + Hot + "|Past:", "0|xxx|0|0|3", DisplayName = "GoTo past the compiled loop")]
    [DataRow("Back:|" + Hot + "|Do|S = S & P.Text|If P.Size(S) = 2 Then GoTo Back|Loop Until P.Size(S) >= 3", "0|xxx|20|5|3",
        DisplayName = "GoTo back to the compiled loop")]
    [DataRow("For I = 7 To 1 Step -2|T = T + I|Do|S = S & P.Text|If P.Size(S) + I > 7 Then GoTo Skip|Loop|Skip:|Next", "0|xxxxxxx|16|-1|7",
        DisplayName = "GoTo the Next of the loop around")]
    [DataRow("GoTo Inside|Do|N = P.Bump(N) + 0|S = S & P.Text|Inside:|Loop Until P.Size(S) >= 3|" + Hot, "3|xxx|10|5|6",
        DisplayName = "entered at its last instruction")]
    [DataRow("For I = 1 To 2|GoTo Inside|Do|N = P.Bump(N) + 0|Inside:|Loop Until P.Size(\"ab\") * I <= N|T = T + N|Next", "4||6|3|4",
        DisplayName = "entered at its last instruction, in a compiled loop")]
    public async Task WhereTheProgramLeavesTheLoop_CompiledCodeGoesOn(string body, string expected)
        => await AssertLeavesAsync(Working(body), "Work", $"| {expected} |");

    // what is around the loop, or called from it, is as it was: a subroutine compiled code runs at each pass, the object of a With block, the selector of a
    // Select Case, a For Each; and what the loop does itself is done once at each pass.
    [TestMethod]
    [DataRow("Do|GoSub Count|S = S & P.Text|Loop Until P.Size(S) >= 3|" + Hot, "Count:|T = T + 100|Return", "0|xxx|310|5|3", DisplayName = "a GoSub")]
    [DataRow("With P|Do|S = S & .Text|Loop Until .Size(S) >= 3|End With|" + Hot, "", "0|xxx|10|5|3", DisplayName = "in a With block")]
    [DataRow("Select Case N|Case 0|Do|S = S & P.Text|Loop Until P.Size(S) >= 3|T = T + 1|Case Else|T = 99|End Select|" + Hot, "", "0|xxx|11|5|3",
        DisplayName = "in a Select Case")]
    [DataRow("For Each V In Items|S = \"\"|Do|S = S & P.Text|Loop Until P.Size(S) >= 2|T = T + 1|Next|" + Hot, "", "0|xx|13|5|6",
        DisplayName = "in a For Each")]
    [DataRow("V = 7|Do|Debug.Print V|S = S & P.Text|Loop Until P.Size(S) >= 3|" + Hot, "", "7 ; 7 ; 7 ; 0|xxx|10|5|3", DisplayName = "a Debug.Print")]
    [DataRow("V = 2|Do|Select Case V|Case 2|S = S & P.Text|Case Else|T = P.Bump(T) + 0|End Select|Loop Until P.Size(S) >= 3|" + Hot, "", "0|xxx|10|5|3",
        DisplayName = "a Select Case of a Variant")]
    [DataRow("Do|G = G + 1|S = S & P.Text|Loop Until P.Size(S) >= 3|" + Hot + "|N = G", "", "3|xxx|10|5|3", DisplayName = "a Variant of the module")]
    [DataRow("Do|N = P.Bump(N) + 0|Loop Until P.Size(\"abc\") <= N|For I = 1 To N|T = T + N|Next", "", "3||9|4|3",
        DisplayName = "a variable the compiled loop reads")]
    public async Task WhatIsAroundTheLoop_AndWhatItDoes_IsTheSame(string body, string rest, string expected)
        => await AssertLeavesAsync(Working(body, rest), "Work", $"| {expected} |");

    // an error in the loop is its handler's, wherever that is, and the program goes on from where the handler sends it: out of the loop, or on in it.
    // Erl counts the lines of the document by default (RD-VBAL §6.1.2.7.1.14): in the first row it is 21, the line of the call of Following, and T is the
    // 10 of the compiled loop, error 1003 and 21, added by the handler once.
    [TestMethod]
    [DataRow("On Error GoTo H|" + Hot + "|Do|N = P.Following(N) + 0|Loop Until P.Size(S) > 9", "H:|T = T + Err.Number + Erl|Resume Done", "2||1034|5|3",
        DisplayName = "Resume a label past the loop")]
    [DataRow("On Error GoTo H|" + Hot + "|Do|N = P.Following(N) + 0|Loop Until P.Size(S) + N > 7", "H:|N = 5|Resume Next", "8||10|5|6",
        DisplayName = "Resume Next, in the loop")]
    [DataRow("On Error Resume Next|" + Hot + "|Do|N = P.Following(N) + 0|S = S & P.Text|Loop Until P.Size(S) >= 5|T = T + Err.Number", "", "2|xxxxx|1013|5|10",
        DisplayName = "On Error Resume Next")]
    [DataRow("On Error GoTo H|For I = 1 To 3|T = T + I|N = 0|Do|N = P.Following(N) + 0|Loop|Skip:|Next", "H:|Resume Skip", "2||6|4|9",
        DisplayName = "Resume the Next of the loop around")]
    [DataRow("Dim A() As Long|ReDim A(0 To 2)|On Error GoTo H|" + Hot + "|For Each V In A|S = S & P.Text|ReDim A(0 To 5)|Next",
        "H:|T = T + Err.Number|Resume Done",
        "0|x|20|5|1", DisplayName = "a ReDim of the array the loop walks")]
    public async Task AnErrorInTheLoop_IsItsHandlers(string body, string rest, string expected)
        => await AssertLeavesAsync(Working(body, rest), "Work", $"| {expected} |");

    // with no handler in the procedure, the error is its caller's, and the procedure's objects are let go of once; with none in the caller either, it ends the
    // program, which says where it was raised and by which calls.
    [TestMethod]
    [DataRow("On Error GoTo H", "| gone ; caught 1003 |", DisplayName = "the caller handles it")]
    [DataRow("", "| 1003 ", DisplayName = "nothing handles it")]
    public async Task AnErrorTheProcedureDoesNotHandle_IsItsCallers(string handler, string expected)
        => await AssertLeavesAsync(Starting(
            "    Debug.Print Calling()",
            "End Sub",
            "Private Function Calling() As String",
            handler,
            "    Calling = Work()",
            "    Exit Function",
            "H:",
            "    Calling = \"caught \" & Err.Number",
            "End Function",
            "Private Function Work() As String",
            "    Dim I As Long, T As Long, N As Long, D As Dies",
            "    Set D = New Dies",
            "    For I = 1 To 4",
            "        T = T + I",
            "    Next",
            "    Do",
            "        N = P.Following(N) + 0",
            "    Loop",
            "End Function"), "Work", expected);

    // Exit Function returns what the loop assigned the result, and End ends the program there.
    [TestMethod]
    [DataRow("Work = \"early\"|" + Hot + "|Do|Work = Work & P.Text|If P.Size(Work) = 8 Then Exit Function|Loop", "| earlyxxx |", DisplayName = "Exit Function")]
    [DataRow(Hot + "|Do|S = S & P.Text|Debug.Print S & P.Text|If P.Size(S) = 2 Then End|Loop", "| xx ; xxx |", DisplayName = "End")]
    public async Task TheProcedureLeftFromTheLoop_IsOver(string body, string expected)
        => await AssertLeavesAsync(Working(body), "Work", expected);

    // a variable by reference is the caller's; a Static and a variable of the module are what both loops, and the next call, find them.
    [TestMethod]
    public async Task AVariableBothLoopsWrite_IsOne()
    {
        var program = Starting(
            "    Dim K As Long",
            "    K = 1",
            "    Grow K",
            "    Debug.Print K",
            "    Debug.Print Kept()",
            "    Debug.Print Kept()",
            "End Sub",
            "Private Sub Grow(N As Long)",
            "    Dim I As Long, T As Long",
            "    For I = 1 To 4",
            "        T = T + N",
            "    Next",
            "    Do",
            "        N = P.Bump(N) + 0",
            "    Loop Until P.Size(\"abc\") <= N",
            "    N = N + T",
            "End Sub",
            "Private Function Kept() As Long",
            "    Static C As Long",
            "    Dim I As Long",
            "    For I = 1 To 4",
            "        C = C + 1",
            "        M = M + 1",
            "    Next",
            "    Do",
            "        C = P.Bump(C) + 0",
            "        M = P.Bump(M) + 0",
            "    Loop Until P.Size(\"abcdefgh\") <= C",
            "    Kept = C * 100 + M",
            "End Function");

        var compiled = await AssertAlikeAsync(program, Classes, "| 7 ; 808 ; 1313 |");

        AssertStaysCompiled("Grow", compiled);
        AssertStaysCompiled("Kept", compiled);
    }

    // the function's result, assigned in the loop left to the interpreter, is what the compiled loop reads.
    [TestMethod]
    [DataRow("Long", "Made = P.Bump(N) + 0", "T = T + Made", "Made = Made + T", "Debug.Print Made()", "| 15 |", DisplayName = "a Long")]
    [DataRow("String", "Made = Made & P.Text|N = P.Bump(N) + 0", "T = T + Len(Made)", "Made = Made & T", "Debug.Print Made()", "| xxx12 |",
        DisplayName = "a String")]
    [DataRow("Variant", "Made = Made + P.Bump(N)", "T = T + Made", "Made = Made + T", "Debug.Print Made()", "| 30 |", DisplayName = "a Variant")]
    [DataRow("Object", "Set Made = P.Itself|N = P.Bump(N) + 0", "If Made Is P Then T = T + I", "M = T", "Debug.Print TypeName(Made()) & M", "| Piece10 |",
        DisplayName = "an object")]
    public async Task AResultTheLoopAssigns_IsReadByTheCompiledLoop(string type, string assign, string read, string last, string print, string expected)
        => await AssertLeavesAsync(Starting([
            $"    {print}",
            "End Sub",
            $"Private Function Made() As {type}",
            "Dim I As Long, T As Long, N As Long",
            "Do",
            .. assign.Split('|'),
            "Loop Until P.Size(\"abc\") <= N",
            "For I = 1 To 4",
            read,
            "Next",
            last,
            "End Function"]), "Made", expected);

    // the loop calls the procedure it is in, by a member of P: each activation has its own loop.
    [TestMethod]
    public async Task ALoopThatCallsItsOwnProcedure_RunsForEachActivation()
        => await AssertRecursesAsync("If N > 0 Then Again = Down(N - 1)", "Debug.Print Down(3)", "| 12 |");

    // one that never ends is out of stack space (error 28), as in an interpreted procedure.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ALoopThatCallsItsOwnProcedureWithoutEnd_IsOutOfStackSpace()
        => await AssertRecursesAsync("Again = Down(N + 1)", "Debug.Print Down(1)", "| 28 |");

    private static async Task AssertRecursesAsync(string again, string print, string expected)
        => await AssertLeavesAsync(Starting(
            "    Set P = New Deep",
            "    On Error Resume Next",
            "    " + print,
            "    If Err.Number <> 0 Then Debug.Print Err.Number",
            "End Sub",
            "Public Function Down(ByVal N As Long) As Long",
            "    Dim I As Long, T As Long",
            "    For I = 1 To 2",
            "        T = T + N",
            "    Next",
            "    Do",
            "        T = T + P.Again(N)",
            "    Loop Until P.Size(\"a\") = 1",
            "    Down = T",
            "End Function"), "Down", expected, [.. Classes, ("Deep", ModuleWorkspace.ClassModule("Deep", "Option Explicit",
                "Public Function Again(ByVal N As Long) As Long", "    " + again, "End Function",
                "Public Function Size(ByVal S As String) As Long", "    Size = Len(S)", "End Function"))]);

    // a GoTo from inside a For to before it, out of a loop inside the For: the For is opened again, with the end N has then, and its loop runs to that end.
    // Compiled code enters the loop at its last instruction the second time, and it falls through to the next.
    [TestMethod]
    public async Task AForOpenedAgainFromALoopInsideIt_RunsToItsNewEnd()
        => _ = await AssertAlikeAsync(Working(
            "N = 1|Again:|For I = 1 To N|Do|S = S & P.Text|If P.Size(S) = 3 Then GoTo Again|Inside:|Loop Until P.Size(S) >= 4 Or P.Size(S) = 1|T = T + 1"
                + "|If T = 1 Then|N = 3|S = \"aa\"|GoTo Inside|End If|Next"), Classes, "| 3|aaxxxx|4|4|5 |");

    [TestMethod]
    public async Task ALoopLeftToTheInterpreterThatNeverEnds_IsStoppedAsInAnInterpretedProcedure()
    {
        CompiledExecutionTests.RequirePayloads();
        var program = Starting(
            "    Forever",
            "End Sub",
            "Private Sub Forever()",
            "    Dim I As Long, T As Long, S As String",
            "    For I = 1 To 4",
            "        T = T + I",
            "    Next",
            "    MsgBox \"in\"",
            "    Do",
            "        S = \"a\" & P.Text",
            "    Loop",
            "End Sub");

        // cancelled once Forever's MsgBox has its answer: from then on, the program is in the loop.
        async Task<(ExecutionOutcome Outcome, IReadOnlyDictionary<string, CompilationResult> Compiled)> StoppedAsync(VBExecutionEngine engine)
        {
            (ExecutionOutcome, IReadOnlyDictionary<string, CompilationResult>) made = default;
            var answered = new AnswersOk();
            using var running = CompiledExecution.Running(engine);
            await ModuleWorkspace.InspectAsync(Classes, program, (provider, run, _) =>
            {
                made = (run.Outcome, CompiledExecutionTests.ByName(provider));
                return Task.CompletedTask;
            }, _ => answered.Asked, engine: engine, interaction: answered);
            return made;
        }

        var interpreted = await StoppedAsync(VBExecutionEngine.Interpreter);
        var stopped = await StoppedAsync(VBExecutionEngine.Compiled);

        Assert.AreEqual(interpreted.Outcome, stopped.Outcome);
        AssertStaysCompiled("Forever", stopped.Compiled);
    }

    // the program waits in the loop and goes on, in the procedure as it was or as it was edited meanwhile, a line added above the statement it waits at.
    [TestMethod]
    [DataRow("        S = S & P.Text", "| xxxx10 |", DisplayName = "as it was")]
    [DataRow("        Debug.Print \"again\"\r\n        S = S & P.Text", "| again ; again ; xxxx10 |", DisplayName = "edited")]
    public async Task AProgramThatWaitsInTheLoop_GoesOnInTheProcedureAsItIsThen(string line, string expected)
    {
        CompiledExecutionTests.RequirePayloads();
        var program = Starting(
            "    Debug.Print Work()",
            "End Sub",
            "Private Function Work() As String",
            "    Dim I As Long, T As Long, S As String",
            "    For I = 1 To 4",
            "        T = T + I",
            "    Next",
            "    Do",
            "        S = S & P.Text",
            "        If P.Size(S) = 2 Then Stop",
            "    Loop Until P.Size(S) >= 4",
            "    Work = S & T",
            "End Function");
        var edited = program.Replace("        S = S & P.Text", line, StringComparison.Ordinal);

        async Task<string> ResumedAsync(VBExecutionEngine engine)
        {
            var observed = string.Empty;
            using var running = CompiledExecution.Running(engine);
            await ModuleWorkspace.InspectAsync(Classes, program, async (provider, stopped, _) =>
            {
                Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
                if (engine is VBExecutionEngine.Compiled)
                {
                    AssertStaysCompiled("Work", CompiledExecutionTests.ByName(provider));
                }

                if (edited != program)
                {
                    Assert.IsEmpty(await ModuleWorkspace.ReloadOnlyAsync(provider, ["Program"],
                        [.. Classes.Select(each => (each.Name, ModuleType.ClassModule, each.Source)), ("Program", ModuleType.StdModule, edited)]));
                }

                observed = Observed(await new HostDebugResumeHandler(provider, NullLogger<HostDebugResumeHandler>.Instance)
                    .Handle(new HostDebugResumeParams(), CancellationToken.None).WaitAsync(Patience));
            }, debug: true, engine: engine);
            return observed;
        }

        var interpreted = await ResumedAsync(VBExecutionEngine.Interpreter);

        StringAssert.Contains(interpreted, expected);
        Assert.AreEqual(interpreted, await ResumedAsync(VBExecutionEngine.Compiled));
    }
}
