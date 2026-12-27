using RDCore.Runtime.Compiled;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.CompiledDirectCallTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// A variable, a constant or nothing at all given to a parameter passed by reference (MS-VBAL §5.3.1.11) by a call compiled code makes: the parameter is a
/// second name for the variable wherever it lives (a variable of a module, a <c>Static</c>, a field of <c>Me</c>, an array of fixed bounds), a constant is
/// given as a value, and an <c>Optional</c> <c>String</c> left out is given its default. A program runs the same either way.
/// </summary>
[TestClass]
public sealed class CompiledArgumentCellTests
{
    private const string Rec = "Private Type TRec\r\n    X As Long\r\n    Y As Long\r\nEnd Type\r\n";

    private const string PublicRec = "Public Type TRec\r\n    X As Long\r\n    Y As Long\r\nEnd Type\r\n";

    private static (string Name, string Source) Class(string name, params string[] members) => (name, ModuleWorkspace.ClassModule(name, ["Option Explicit", .. members]));

    // the program run both ways, printing expected. Compiled code made each of the calls of Go, the procedure that gives the arguments: none is a statement
    // the interpreter ran for it. When it raises no error (settled), nothing of Go was handed to the interpreter either.
    private static async Task<IReadOnlyDictionary<string, CompilationResult>> AssertGivenAsync(string program, string expected, long calls, bool settled = true,
        IReadOnlyList<(string Name, string Source)>? classes = null)
    {
        var compiled = await CompiledErrorHandlingTests.AssertAlikeAsync(program, classes, expected);
        Assert.IsTrue(compiled.TryGetValue("Go", out var result), "Go was not called");
        Assert.IsNotNull(result.Body, string.Join("; ", result.Reasons.Select(reason => $"{reason.Kind} {reason.Detail}")));
        if (CompiledExecution.HandsOverAtRandom)
        {
            return compiled;
        }

        Assert.AreEqual(0L, result.Body.SupportCallsMade, $"support calls: {string.Join("; ", result.SupportCalls.Select(reason => $"{reason.Kind} {reason.Detail}"))}");
        Assert.AreEqual(calls, result.Body.DirectCalls + result.Body.IndirectCalls, "the calls Go made");
        if (settled)
        {
            Assert.IsEmpty(result.Stepped, string.Join("; ", result.Stepped.Select(reason => $"{reason.Kind} {reason.Detail}")));
            Assert.AreEqual((0L, 0L), (result.Body.Recoveries, result.Body.WalkBacks), "Go's recoveries and walk-backs");
        }

        return compiled;
    }

    [TestMethod]
    public async Task AnArrayOfTheModule_IsTheCalleesToWrite()
        => await AssertGivenAsync(Program(
            "Private M(1 To 3) As Long",
            "Public Sub Main()",
            "    Go",
            "    Debug.Print M(2)",
            "End Sub",
            "Private Sub Go()",
            "    Fill M",
            "End Sub",
            "Private Sub Fill(A() As Long)",
            "    A(2) = A(2) + 5",
            "End Sub"), "| 5 |", calls: 1);

    // the callee reads the array by both of its names after the ReDim: neither is the array as it was before.
    [TestMethod]
    public async Task AResizableArrayOfTheModule_IsResizedUnderBothOfItsNames()
        => await AssertGivenAsync(Program(
            "Private Dyn() As Long",
            "Public Sub Main()",
            "    ReDim Dyn(1 To 2)",
            "    Go",
            "    Debug.Print UBound(Dyn)",
            "    Debug.Print Dyn(9)",
            "End Sub",
            "Private Sub Go()",
            "    Grow Dyn",
            "End Sub",
            "Private Sub Grow(A() As Long)",
            "    A(1) = Dyn(1) + 1",
            "    ReDim A(1 To 9)",
            "    Debug.Print UBound(Dyn)",
            "    Dyn(9) = 4",
            "    A(9) = A(9) + 3",
            "End Sub"), "| 9 ; 9 ; 7 |", calls: 1);

    [TestMethod]
    public async Task AnArrayOfFixedBoundsOfTheModule_IsNotTheCalleesToResize()
        => await AssertGivenAsync(Program(
            "Private M(1 To 3) As Long",
            "Public Sub Main()",
            "    On Error Resume Next",
            "    Go",
            "    Debug.Print Err.Number",
            "    Debug.Print UBound(M)",
            "End Sub",
            "Private Sub Go()",
            "    Grow M",
            "End Sub",
            "Private Sub Grow(A() As Long)",
            "    ReDim A(1 To 9)",
            "End Sub"), "| 10 ; 3 |", calls: 1, settled: false);

    // written, then erased, which leaves an array of fixed bounds its bounds: 5 before, then 0 and 3.
    [TestMethod]
    public async Task ALocalArrayOfFixedBounds_IsTheCalleesToWriteAndErase()
        => await AssertGivenAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Go()",
            "End Sub",
            "Private Function Go() As Long",
            "    Dim F(1 To 3) As Long, Written As Long",
            "    Fill F",
            "    Written = F(2)",
            "    Wipe F",
            "    Go = Written * 100 + F(2) * 10 + UBound(F)",
            "End Function",
            "Private Sub Fill(A() As Long)",
            "    A(2) = A(2) + 5",
            "End Sub",
            "Private Sub Wipe(A() As Long)",
            "    Erase A",
            "End Sub"), "| 503 |", calls: 2);

    [TestMethod]
    public async Task AStaticArrayAndRecord_KeepWhatTheCalleeWrote()
        => await AssertGivenAsync(Rec + Program(
            "Public Sub Main()",
            "    Debug.Print Go()",
            "    Debug.Print Go()",
            "End Sub",
            "Private Function Go() As Long",
            "    Static St(1 To 3) As Long",
            "    Static R As TRec",
            "    Fill St",
            "    Bump R",
            "    Go = St(2) * 10 + R.X",
            "End Function",
            "Private Sub Fill(A() As Long)",
            "    A(2) = A(2) + 5",
            "End Sub",
            "Private Sub Bump(P As TRec)",
            "    P.X = P.X + 1",
            "End Sub"), "| 51 ; 102 |", calls: 4);

    // the fields of two objects, given to procedures of a standard module, which are called directly: each object's are its own.
    [TestMethod]
    public async Task TheFieldsOfMe_GivenToAModulesProcedures_AreEachObjectsOwn()
        => await AssertGivenAsync(PublicRec + Program(
            "Public Sub Main()",
            "    Dim A As Box, B As Box",
            "    Set A = New Box",
            "    Set B = New Box",
            "    A.Go",
            "    A.Go",
            "    B.Go",
            "    Debug.Print A.Seen()",
            "    Debug.Print B.Seen()",
            "End Sub",
            "Public Sub Fill(A() As Long)",
            "    A(2) = A(2) + 5",
            "End Sub",
            "Public Sub Bump(P As TRec)",
            "    P.X = P.X + 1",
            "End Sub",
            "Public Sub Change(T As String)",
            "    T = T & \"!\"",
            "End Sub"), "| 10 2 !! ; 5 1 ! |", calls: 9, classes: [Class("Box",
            "Private Items(1 To 3) As Long",
            "Private this As TRec",
            "Private mTitle As String",
            "Public Sub Go()",
            "    Fill Items",
            "    Bump this",
            "    Change mTitle",
            "End Sub",
            "Public Function Seen() As String",
            "    Seen = Items(2) & \" \" & this.X & \" \" & mTitle",
            "End Function")]);

    // the same given to members of the class itself, which are called on Me.
    [TestMethod]
    public async Task TheFieldsOfMe_GivenToMembersOfTheClass_AreEachObjectsOwn()
        => await AssertGivenAsync(Program(
            "Public Sub Main()",
            "    Dim A As Box, B As Box",
            "    Set A = New Box",
            "    Set B = New Box",
            "    A.Go",
            "    A.Go",
            "    B.Go",
            "    Debug.Print A.Seen()",
            "    Debug.Print B.Seen()",
            "End Sub"), "| 10 2 !! ; 5 1 ! |", calls: 9, classes: [Class("Box",
            "Private Type TRec",
            "    X As Long",
            "    Y As Long",
            "End Type",
            "Private Items(1 To 3) As Long",
            "Private this As TRec",
            "Private mTitle As String",
            "Public Sub Go()",
            "    Fill Items",
            "    Bump this",
            "    Change mTitle",
            "End Sub",
            "Public Function Seen() As String",
            "    Seen = Items(2) & \" \" & this.X & \" \" & mTitle",
            "End Function",
            "Private Sub Fill(A() As Long)",
            "    A(2) = A(2) + 5",
            "End Sub",
            "Private Sub Bump(P As TRec)",
            "    P.X = P.X + 1",
            "End Sub",
            "Private Sub Change(T As String)",
            "    T = T & \"!\"",
            "End Sub")]);

    // the callee writes the record and the String by the parameter's name and by the variable's: what either wrote is read by both.
    [TestMethod]
    public async Task ARecordAndAStringOfTheModule_AreWrittenUnderBothOfTheirNames()
        => await AssertGivenAsync(Rec + Program(
            "Private R As TRec",
            "Private S As String",
            "Public Sub Main()",
            "    S = \"a\"",
            "    Go",
            "    Debug.Print R.X",
            "    Debug.Print S",
            "End Sub",
            "Private Sub Go()",
            "    Bump R",
            "    Change S",
            "End Sub",
            "Private Sub Bump(P As TRec)",
            "    P.X = P.X + 1",
            "    R.X = R.X * 10",
            "    P.X = P.X + 1",
            "    Debug.Print P.X",
            "End Sub",
            "Private Sub Change(T As String)",
            "    T = T & \"b\"",
            "    S = S & \"c\"",
            "    T = T & \"d\"",
            "    Debug.Print T",
            "End Sub"), "| 11 ; abcd ; 11 ; abcd |", calls: 2);

    // a constant is no variable: the callee writes a copy of its own, however the constant is declared or named.
    [TestMethod]
    public async Task AConstant_IsGivenAsAValue_AndIsAsItWas()
        => await AssertGivenAsync(Program(
            "Private Enum Colour",
            "    Blue = 7",
            "End Enum",
            "Private Const Title As String = \"x\"",
            "Private Const K As Long = 4",
            "Public Sub Main()",
            "    Go",
            "    Debug.Print Title",
            "    Debug.Print K",
            "    Debug.Print vbRed",
            "    Debug.Print Blue",
            "End Sub",
            "Private Sub Go()",
            "    Const Own As Long = 2",
            "    Change Title",
            "    Bump K",
            "    Bump Own",
            "    Bump vbRed",
            "    Bump Blue",
            "    Bump Colour.Blue",
            "End Sub",
            "Private Sub Change(T As String)",
            "    T = T & \"!\"",
            "    Debug.Print T",
            "End Sub",
            "Private Sub Bump(N As Long)",
            "    N = N + 1",
            "    Debug.Print N",
            "End Sub"), "| x! ; 5 ; 3 ; 256 ; 8 ; 8 ; x ; 4 ; 255 ; 7 |", calls: 6);

    // each call gives the default again, whatever the call before it wrote to its parameter.
    [TestMethod]
    public async Task AnOptionalStringLeftOut_IsGivenItsDefault_AtEachCall()
        => await AssertGivenAsync(Program(
            "Public Sub Main()",
            "    Go",
            "End Sub",
            "Private Sub Go()",
            "    Note",
            "    Note",
            "    Bare",
            "    Bare",
            "End Sub",
            "Private Sub Note(Optional T As String = \"dflt\")",
            "    T = T & \"!\"",
            "    Debug.Print T",
            "End Sub",
            "Private Sub Bare(Optional T As String)",
            "    T = T & \"?\"",
            "    Debug.Print T",
            "End Sub"), "| dflt! ; dflt! ; ? ; ? |", calls: 4);

    [TestMethod]
    public async Task AScalarOfTheModule_IsTheCalleesToWrite_AndAValueIsNot()
        => await AssertGivenAsync(Program(
            "Private G As Long",
            "Public Sub Main()",
            "    G = 1",
            "    Go",
            "    Debug.Print G",
            "End Sub",
            "Private Sub Go()",
            "    Bump G",
            "    Bump 5",
            "    Bump G + 1",
            "End Sub",
            "Private Sub Bump(N As Long)",
            "    N = N + 1",
            "    Debug.Print N",
            "End Sub"), "| 2 ; 6 ; 4 ; 2 |", calls: 3);

    // VarPtr of the parameter, in a callee compiled code runs, is VarPtr of the variable, asked for after the call.
    [TestMethod]
    public async Task ARecordAndAStringOfTheModule_HaveOneAddress()
    {
        var compiled = await AssertGivenAsync(Rec + Program(
            "Private R As TRec",
            "Private S As String",
            "Private AtR As LongPtr",
            "Private AtS As LongPtr",
            "Public Sub Main()",
            "    Go",
            "    Debug.Print AtR = VarPtr(R)",
            "    Debug.Print AtS = VarPtr(S)",
            "    Debug.Print R.X",
            "End Sub",
            "Private Sub Go()",
            "    AddrOfRecord R",
            "    AddrOfText S",
            "End Sub",
            "Private Sub AddrOfRecord(P As TRec)",
            "    P.X = P.X + 1",
            "    AtR = VarPtr(P)",
            "End Sub",
            "Private Sub AddrOfText(T As String)",
            "    T = T & \"x\"",
            "    AtS = VarPtr(T)",
            "End Sub"), "| True ; True ; 1 |", calls: 2);

        Assert.IsNotNull(compiled["AddrOfRecord"].Body);
        Assert.IsNotNull(compiled["AddrOfText"].Body);
    }

    [TestMethod]
    public async Task ALocalRecord_HasOneAddress()
    {
        var compiled = await AssertGivenAsync(Rec + Program(
            "Private At As LongPtr",
            "Public Sub Main()",
            "    Debug.Print Go()",
            "End Sub",
            "Private Function Go() As Long",
            "    Dim R As TRec",
            "    Addr R",
            "    If At = VarPtr(R) Then Go = R.X Else Go = -1",
            "End Function",
            "Private Sub Addr(P As TRec)",
            "    P.X = P.X + 1",
            "    At = VarPtr(P)",
            "End Sub"), "| 1 |", calls: 1, settled: false);

        Assert.IsNotNull(compiled["Addr"].Body);
    }

    // a record of numbers alone, which its object holds as bytes until its cell is asked for: the callee asks for its address first, which is the field's,
    // and is freed with each object. The interpreter, which gives the field its address before the call, leaves as much allocated.
    [TestMethod]
    public async Task ARecordOfMe_HasTheAddressItsCalleeAskedFor_WhichGoesWithTheObject()
    {
        var program = PublicRec + Program(
            "Public At As LongPtr",
            "Public Sub Main()",
            "    Dim B As Box, I As Long, Same As Long",
            "    For I = 1 To 20",
            "        Set B = New Box",
            "        B.Go",
            "        If At = B.Here() Then Same = Same + 1",
            "        Set B = New Box",
            "        B.Go",
            "    Next",
            "    Set B = Nothing",
            "    Debug.Print Same",
            "End Sub",
            "Public Sub Addr(P As TRec)",
            "    P.X = P.X + 1",
            "    At = VarPtr(P)",
            "End Sub");
        var box = Class("Box",
            "Private this As TRec",
            "Public Sub Go()",
            "    Addr this",
            "End Sub",
            "Public Function Here() As LongPtr",
            "    Here = VarPtr(this)",
            "End Function");

        var compiled = await AssertGivenAsync(program, "| 20 |", calls: 40, classes: [box]);

        Assert.IsNotNull(compiled["Addr"].Body);
        Assert.AreEqual(await AllocatedAfterAsync(program, VBExecutionEngine.Interpreter, box), await AllocatedAfterAsync(program, VBExecutionEngine.Compiled, box));
    }

    // the bytes of the session's memory still allocated once the program ran to its end with engine.
    private static async Task<int> AllocatedAfterAsync(string program, VBExecutionEngine engine, params (string Name, string Source)[] classes)
    {
        var allocated = 0;
        using var running = CompiledExecution.Running(engine);
        await ModuleWorkspace.InspectAsync(classes, program, (provider, _, _) =>
        {
            allocated = provider.Session.Memory.Info.AllocatedBytes;
            return Task.CompletedTask;
        }, engine: engine);
        return allocated;
    }

    [TestMethod]
    public async Task WhatTheCalleeWroteBeforeItRaisedAnError_Stays()
        => await AssertGivenAsync(Rec + Program(
            "Private M(1 To 3) As Long",
            "Private R As TRec",
            "Private S As String",
            "Public Sub Main()",
            "    Go",
            "    Debug.Print M(2)",
            "    Debug.Print R.X",
            "    Debug.Print S",
            "End Sub",
            "Private Sub Go()",
            "    On Error Resume Next",
            "    Touch M, R, S",
            "End Sub",
            "Private Sub Touch(A() As Long, P As TRec, T As String)",
            "    A(2) = 5",
            "    P.X = 6",
            "    T = \"t\"",
            "    Err.Raise 5",
            "    A(2) = 0",
            "End Sub"), "| 5 ; 6 ; t |", calls: 1, settled: false);

    // a member of an object is given the cells through the invoker.
    [TestMethod]
    public async Task AnArrayAndAStringOfTheModule_GivenToAMemberOfAnObject_AreTheMembersToWrite()
        => await AssertGivenAsync(Program(
            "Private M(1 To 3) As Long",
            "Private S As String",
            "Private O As Worker",
            "Public Sub Main()",
            "    Set O = New Worker",
            "    Go",
            "    Debug.Print M(2)",
            "    Debug.Print S",
            "End Sub",
            "Private Sub Go()",
            "    O.Fill M",
            "    O.Change S",
            "End Sub"), "| 5 ; ! |", calls: 2, classes: [Class("Worker",
            "Public Sub Fill(A() As Long)",
            "    A(2) = A(2) + 5",
            "End Sub",
            "Public Sub Change(T As String)",
            "    T = T & \"!\"",
            "End Sub")]);

    [TestMethod]
    public async Task AnArrayOfTheModule_GivenInsideAnExpression_IsTheCallersVariable()
        => await AssertGivenAsync(Program(
            "Private M(1 To 3) As Long",
            "Public Sub Main()",
            "    M(1) = 2",
            "    Debug.Print Go()",
            "    Debug.Print M(2)",
            "End Sub",
            "Private Function Go() As Long",
            "    Dim N As Long",
            "    N = 1",
            "    N = N + Sum(M)",
            "    Go = N",
            "End Function",
            "Private Function Sum(A() As Long) As Long",
            "    A(2) = A(2) + 5",
            "    Sum = A(1) + A(2)",
            "End Function"), "| 8 ; 5 |", calls: 1);

    // an array given by reference is what a call in a later argument left it: 7 elements.
    [TestMethod]
    public async Task AnArrayOfTheModule_ChangedByALaterArgument_IsGivenAsItLeftIt()
        => await AssertGivenAsync(Program(
            "Private Dyn() As Long",
            "Public Sub Main()",
            "    ReDim Dyn(1 To 2)",
            "    Go",
            "End Sub",
            "Private Sub Go()",
            "    Show Dyn, Renew()",
            "End Sub",
            "Private Sub Show(A() As Long, ByVal N As Long)",
            "    Debug.Print UBound(A) & \" \" & N",
            "End Sub",
            "Private Function Renew() As Long",
            "    ReDim Dyn(1 To 7)",
            "    Renew = 2",
            "End Function"), "| 7 2 |", calls: 2);

    // beside a field read left of a call inside an expression: the interpreter makes the call of Show, and Go is compiled around it.
    [TestMethod]
    public async Task AnArrayOfTheModule_GivenBesideAFieldReadBeforeACall_LeavesTheProcedureCompiled()
        => AssertIsCompiled("Go", await CompiledErrorHandlingTests.AssertAlikeAsync(Program(
            "Private Dyn() As Long",
            "Private Count As Long",
            "Public Sub Main()",
            "    ReDim Dyn(1 To 2)",
            "    Count = 3",
            "    Go",
            "End Sub",
            "Private Sub Go()",
            "    Show Dyn, Count + Renew()",
            "End Sub",
            "Private Sub Show(A() As Long, ByVal N As Long)",
            "    Debug.Print UBound(A) & \" \" & N",
            "End Sub",
            "Private Function Renew() As Long",
            "    ReDim Dyn(1 To 7)",
            "    Renew = 2",
            "End Function"), null, "| 7 5 |"));

    // so it does for an array and a String.
    [TestMethod]
    public async Task AnArrayAndAStringOfTheModule_ChangedByALaterArgument_AreGivenAsItLeftThem()
        => AssertIsCompiled("Go", await CompiledErrorHandlingTests.AssertAlikeAsync(Program(
            "Private Dyn() As Long",
            "Private S As String",
            "Public Sub Main()",
            "    ReDim Dyn(1 To 2)",
            "    S = \"old\"",
            "    Go",
            "End Sub",
            "Private Sub Go()",
            "    Show Dyn, S, Renew()",
            "End Sub",
            "Private Sub Show(A() As Long, T As String, ByVal N As Long)",
            "    Debug.Print UBound(A) & \" \" & T & \" \" & N",
            "End Sub",
            "Private Function Renew() As Long",
            "    ReDim Dyn(1 To 7)",
            "    S = \"new\"",
            "    Renew = 2",
            "End Function"), null, "| 7 new 2 |"));

    private static void AssertIsCompiled(string procedure, IReadOnlyDictionary<string, CompilationResult> compiled)
    {
        Assert.IsTrue(compiled.TryGetValue(procedure, out var result), $"{procedure} was not called");
        Assert.IsNotNull(result.Body, string.Join("; ", result.Reasons.Select(reason => $"{reason.Kind} {reason.Detail}")));
    }

    // an array of the module and one of its elements given to the same call: the array is locked while the call runs, so the callee can't resize it by the
    // name it was given (error 10), and is no longer once the call returned.
    [TestMethod]
    public async Task AnArrayOfTheModuleGivenWithItsElement_IsLockedWhileTheCallRuns()
        => await AssertGivenAsync(Rec + Program(
            "Private Rs() As TRec",
            "Public Sub Main()",
            "    ReDim Rs(1 To 2)",
            "    Go",
            "    Debug.Print Rs(1).X",
            "    ReDim Rs(1 To 3)",
            "    Debug.Print UBound(Rs)",
            "End Sub",
            "Private Sub Go()",
            "    Touch Rs(1), Rs",
            "End Sub",
            "Private Sub Touch(P As TRec, A() As TRec)",
            "    P.X = 4",
            "    On Error Resume Next",
            "    ReDim A(1 To 9)",
            "    Debug.Print Err.Number",
            "    Debug.Print UBound(A)",
            "End Sub"), "| 10 ; 2 ; 4 ; 3 |", calls: 1);

    // an array of an Enum is lent to a parameter that is an array of another.
    [TestMethod]
    public async Task AnArrayOfAnEnum_GivenAsAnArrayOfAnother_IsTheCalleesToWrite()
        => await AssertGivenAsync(Program(
            "Private Enum Colour",
            "    Blue = 7",
            "End Enum",
            "Private Enum Shade",
            "    Dark = 2",
            "End Enum",
            "Private Cs(1 To 2) As Colour",
            "Public Sub Main()",
            "    Cs(1) = Blue",
            "    Go",
            "    Debug.Print Cs(1)",
            "End Sub",
            "Private Sub Go()",
            "    Fill Cs",
            "End Sub",
            "Private Sub Fill(A() As Shade)",
            "    A(1) = A(1) + Dark",
            "End Sub"), "| 9 |", calls: 1);

    // a constant of another type than the parameter's, given to a member found as the program runs: let-coerced, and as it was after. It guards what the
    // binder says of a constant, which a late-bound call reads too.
    [TestMethod]
    public async Task AConstantGivenToALateBoundMember_IsGivenAsAValue()
        => _ = await CompiledErrorHandlingTests.AssertAlikeAsync(Program(
            "Private Const K As Integer = 4",
            "Public Sub Main()",
            "    Go",
            "    Debug.Print K",
            "End Sub",
            "Private Sub Go()",
            "    Dim O As Object",
            "    Set O = New Worker",
            "    O.Bump K",
            "End Sub"), [Class("Worker",
            "Public Sub Bump(N As Long)",
            "    N = N + 1",
            "    Debug.Print N",
            "End Sub")], "| 5 ; 4 |");

    // the callee is handed to the interpreter by its error handler: what the interpreter writes to the parameters is the module's.
    [TestMethod]
    public async Task TheVariablesOfTheModule_GivenToACalleeTheInterpreterGoesOnWith_AreItsToWrite()
        => await AssertGivenAsync(Rec + Program(
            "Private M(1 To 3) As Long",
            "Private R As TRec",
            "Private S As String",
            "Public Sub Main()",
            "    Go",
            "    Debug.Print M(1) & \" \" & M(2)",
            "    Debug.Print R.X & \" \" & R.Y",
            "    Debug.Print S",
            "End Sub",
            "Private Sub Go()",
            "    Touch M, R, S",
            "    Touch M, R, S",
            "End Sub",
            "Private Sub Touch(A() As Long, P As TRec, T As String)",
            "    On Error GoTo Handler",
            "    A(1) = A(1) + 1",
            "    P.X = P.X + 1",
            "    T = T & \"a\"",
            "    Err.Raise 5",
            "    Exit Sub",
            "Handler:",
            "    A(2) = A(2) + 10",
            "    P.Y = P.Y + 10",
            "    T = T & \"b\"",
            "End Sub"), "| 2 20 ; 2 20 ; abab |", calls: 2);

    [TestMethod]
    public async Task AnArrayOfTheModule_GivenDownARecursion_IsTheSameArray()
        => await AssertGivenAsync(Program(
            "Private M(1 To 3) As Long",
            "Public Sub Main()",
            "    Go",
            "    Debug.Print M(2)",
            "End Sub",
            "Private Sub Go()",
            "    Down M, 3",
            "End Sub",
            "Private Sub Down(A() As Long, ByVal N As Long)",
            "    If N = 0 Then Exit Sub",
            "    A(2) = A(2) + N",
            "    Down A, N - 1",
            "End Sub"), "| 6 |", calls: 1);
}
