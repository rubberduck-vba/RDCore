using RDCore.Runtime.Compiled;
using RDCore.Runtime.Semantics;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Runtime.Abstract.Execution;
using System.Reflection;
using static RDCore.Tests.Cli.CompiledDirectCallTests;
using static RDCore.Tests.Cli.CompiledErrorHandlingTests;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A whole record let to a record variable or to an element of an array of records (<c>A(I) = B(J)</c>, <c>R = A(I)</c>, <c>A(I) = R</c>), compiled: a copy
/// of the source (MS-VBAL §5.5.1.2.8) written where the target's record is (MS-VBAL §5.4.3.8), as the interpreter writes it. A program runs the same either
/// way.
/// </summary>
[TestClass]
public sealed class CompiledRecordCopyTests
{
    private static readonly (string Name, string Source)[] Classes =
    [
        ("Thing", ClassModule("Thing",
            "Option Explicit",
            "Public Name As String",
            "Private Sub Class_Terminate()",
            "    Debug.Print \"-\"; Name;",
            "End Sub")),
        ("Keeper", ClassModule("Keeper",
            "Option Explicit",
            "Private Type TState",
            "    N As Long",
            "    Name As String",
            "End Type",
            "Private this As TState",
            "Public Function Swapped(ByVal N As Long) As String",
            "    Dim Fresh As TState, Old As TState",
            "    Old = this",
            "    Fresh.N = N",
            "    Fresh.Name = \"n\" & N",
            "    this = Fresh",
            "    Fresh.N = 0",
            "    Swapped = Old.N & Old.Name & \"/\" & this.N & this.Name & \" \"",
            "End Function")),
    ];

    private static string Module(params string[] lines) => Program([
        "Option Explicit",
        "Private Type TPoint", "    X As Long", "    Y As Double", "End Type",
        "Private Type TItem",
        "    N As Long", "    Small As Integer", "    Flag As Boolean", "    Text As String", "    V As Variant", "    At As TPoint", "    Held As Thing",
        "    Cells(0 To 2) As Long", "    Rows() As TPoint",
        "End Type",
        "Private Src As TItem",
        "Private Out As TItem",
        "Private Dyn() As TItem",
        "Private Never() As TItem",
        "Private I As Long",
        "Private J As Long",
        .. lines]);

    // a Thing named name.
    private static readonly string[] Named =
    [
        "Private Function Named(ByVal Name As String) As Thing",
        "    Set Named = New Thing",
        "    Named.Name = Name",
        "End Function",
    ];

    // Src given a value in each field, then Copy, which copies it along the chain into Out; then Src's fields written again, which Out shares none of.
    private static string Chain(params string[] copies) => Module([
        "Public Sub Main()",
        "    Dim M() As TItem, K As TItem",
        "    ReDim M(1 To 2)",
        "    ReDim Dyn(1 To 2)",
        "    ReDim Src.Rows(0 To 1)",
        "    Src.N = 7: Src.Small = 3: Src.Flag = True: Src.Text = \"seven\": Src.V = 2.5: Src.At.X = 4: Src.At.Y = 0.25",
        "    Set Src.Held = Named(\"made\")",
        "    Src.Cells(1) = 9: Src.Rows(1).X = 11",
        "    I = 1: J = 1",
        "    Copy M, K",
        "    Src.N = 0: Src.Text = \"\": Src.V = Empty: Src.At.X = 0: Src.Cells(1) = 0: Src.Rows(1).X = 0",
        "    Set Src.Held = Nothing",
        "    Debug.Print Out.N & \"|\" & Out.Small & \"|\" & Out.Flag & \"|\" & Out.Text & \"|\" & Out.V & \"|\" & Out.At.X & \"|\" & Out.At.Y & \"|\" & _",
        "        Out.Held.Name & \"|\" & Out.Cells(1) & \"|\" & Out.Rows(1).X",
        "End Sub",
        "Private Sub Copy(P() As TItem, Q As TItem)",
        "    Dim A(1 To 3) As TItem, R As TItem, G(1 To 3, 1 To 2) As TItem",
        .. copies.Select(copy => "    " + copy),
        "End Sub",
        .. Named]);

    // the copies of procedure, each run by compiled code: none stepped by the interpreter, run as a support call, or declined.
    private static async Task AssertCopiedByCompiledCodeAsync(string program, string procedure, string expected)
    {
        var result = await AssertAlikeAsync(program, procedure, recoveries: 0, classes: Classes, expected: expected);
        Assert.AreEqual(string.Empty, string.Join("; ", result.Stepped.Select(reason => $"{reason.Kind} {reason.Detail}")),
            $"what of {procedure} the interpreter runs alone");
        Assert.AreEqual(string.Empty, string.Join("; ", result.SupportCalls.Select(reason => $"{reason.Kind} {reason.Detail}")),
            $"what of {procedure} the interpreter runs as a support call");
    }

    [TestMethod]
    [DataRow("A(2) = Src: Out = A(2)", DisplayName = "into an element of a local array and out of it")]
    [DataRow("R = Src: Out = R", DisplayName = "into a local record and out of it")]
    [DataRow("Dyn(2) = Src: Out = Dyn(2)", DisplayName = "an array of the module")]
    [DataRow("P(1) = Src: Out = P(1)", DisplayName = "an array parameter")]
    [DataRow("Q = Src: Out = Q", DisplayName = "a record parameter")]
    [DataRow("G(3, 2) = Src: Out = G(3, 2)", DisplayName = "an array of two dimensions")]
    [DataRow("A(2) = Src: A(3) = A(2): Out = A(3)", DisplayName = "from an element to another of the same array")]
    [DataRow("R = Src: A(1) = R: Dyn(1) = A(1): P(2) = Dyn(1): Out = P(2)", DisplayName = "across arrays")]
    [DataRow("A(1) = Src: A(I) = A(J): Out = A(1)", DisplayName = "an element to itself")]
    [DataRow("Out = Src: Out = Out", DisplayName = "a record to itself")]
    public async Task ARecordCopied_HoldsEveryFieldOfTheSource_AndSharesNoneOfThem(string copies)
        => await AssertCopiedByCompiledCodeAsync(Chain(copies.Split(": ")), "Copy", "7|3|True|seven|2.5|4|0.25|made|9|11");

    // the record field of an object (`this`), copied out of and into, by the object's own member.
    [TestMethod]
    public async Task TheRecordFieldOfAnObject_IsCopiedOutAndIn()
        => await AssertCopiedByCompiledCodeAsync(Module([
            "Public Sub Main()",
            "    Dim K As New Keeper",
            "    Debug.Print K.Swapped(1); K.Swapped(2)",
            "End Sub"]), "Swapped", "0/1n1 1n1/2n2 ");

    // an element of an array field of a record, copied out of it and into another element of it.
    [TestMethod]
    public async Task AnElementOfAnArrayFieldOfARecord_IsCopiedOutAndIn()
        => await AssertCopiedByCompiledCodeAsync(Module([
            "Public Sub Main()",
            "    ReDim Src.Rows(0 To 2)",
            "    Src.Rows(1).X = 5: Src.Rows(1).Y = 0.5",
            "    Copy",
            "    Src.Rows(1).X = 0",
            "    Debug.Print Src.Rows(0).X; Src.Rows(0).Y; Src.Rows(2).X; Src.Rows(1).X",
            "End Sub",
            "Private Sub Copy()",
            "    Dim Pt As TPoint",
            "    Pt = Src.Rows(1)",
            "    Src.Rows(0) = Pt",
            "    Src.Rows(2) = Src.Rows(1)",
            "End Sub"]), "Copy", " 5  0.5  5  0 ");

    // the copy is written where the element's record is: a With block of the element, and a ByRef parameter given one of its fields, read it.
    [TestMethod]
    public async Task AnElementCopiedInsideAWithBlockOfIt_IsReadThroughTheBlock()
        => await AssertCopiedByCompiledCodeAsync(Module([
            "Public Sub Main()",
            "    Src.N = 7",
            "    Copy",
            "    Debug.Print Out.N",
            "End Sub",
            "Private Sub Copy()",
            "    Dim A(1 To 2) As TItem",
            "    With A(1)",
            "        A(1) = Src",
            "        Out.N = .N",
            "    End With",
            "End Sub"]), "Copy", "7");

    [TestMethod]
    public async Task AnElementCopiedWhileAByRefParameterHoldsItsField_IsReadThroughTheParameter()
        => await AssertAlikeAsync(Module([
            "Public Sub Main()",
            "    ReDim Dyn(1 To 2)",
            "    Src.N = 7",
            "    Copy Dyn(1).N",
            "    Debug.Print Out.N; Dyn(1).N",
            "End Sub",
            "Private Sub Copy(ByRef N As Long)",
            "    Dyn(1) = Src",
            "    Out.N = N",
            "End Sub"]), Classes, expected: " 7  7");

    // an object the target's object field held is let go of by the copy, then and there; Class_Terminate prints its name.
    [TestMethod]
    public async Task TheObjectARecordHeld_IsLetGoOfWhenARecordIsCopiedOverIt()
        => await AssertAlikeAsync(Module([
            "Public Sub Main()",
            "    Set Src.Held = Named(\"made\")",
            "    Copy",
            "    Debug.Print \"|\";",
            "End Sub",
            "Private Sub Copy()",
            "    Dim A(1 To 2) As TItem, R As TItem",
            "    Set A(1).Held = Named(\"old\")",
            "    Set R.Held = Named(\"older\")",
            "    Debug.Print \"a\";",
            "    A(1) = Src",
            "    Debug.Print \"b\";",
            "    R = A(2)",
            "    Debug.Print \"c\";",
            "End Sub",
            .. Named]), Classes, expected: "a-oldb-olderc|");

    // an element outside its array, or of an array never dimensioned: error 9, raised by the copy, under On Error Resume Next and in the caller's handler.
    [TestMethod]
    [DataRow("A(3) = Src", DisplayName = "the target outside its array")]
    [DataRow("Out = Dyn(5)", DisplayName = "the source outside its array")]
    [DataRow("Out = Never(1)", DisplayName = "the source in an array never dimensioned")]
    [DataRow("Never(1) = A(1)", DisplayName = "the target in an array never dimensioned")]
    public async Task AnElementNotInItsArray_RaisesError9(string copy)
    {
        await AssertAlikeAsync(Module([
            "Public Sub Main()",
            "    ReDim Dyn(1 To 2)",
            "    Src.N = 7",
            "    Copy",
            "    On Error GoTo Failed",
            "    Unhandled",
            "    Exit Sub",
            "Failed:",
            "    Debug.Print \"|\"; Err.Number; Out.N",
            "End Sub",
            "Private Sub Copy()",
            "    Dim A(1 To 2) As TItem",
            "    On Error Resume Next",
            $"    {copy}",
            "    Debug.Print Err.Number; Out.N;",
            "End Sub",
            "Private Sub Unhandled()",
            "    Dim A(1 To 2) As TItem",
            $"    {copy}",
            "    Debug.Print \"not raised\"",
            "End Sub"]), Classes, expected: " 9  0 | 9  0");
    }

    // a record of no object, copied into and out of elements of two arrays declared apart, and of a record parameter whose variable its caller declared.
    private const string CopiesOfLines = """
        Option Explicit
        Private Type TSpot
            X As Long
            Y As Double
        End Type
        Private Type TLine
            N As Long
            Price As Double
            At As TSpot
        End Type
        Private Lines() As TLine
        Private Copies() As TLine
        Public Sub Main()
            Dim Kept As TLine
            ReDim Lines(1 To 3)
            ReDim Copies(1 To 3)
            Kept.N = 7: Kept.Price = 0.25: Kept.At.X = 3: Kept.At.Y = 1.5
            Debug.Print Copy(Kept); Kept.N; Kept.At.X
        End Sub
        Private Function Copy(ByRef Held As TLine) As Double
            Dim Line As TLine
            Lines(1) = Held
            Copies(2) = Lines(1)
            Line = Copies(2)
            Line.N = Line.N + 1: Line.At.X = Line.At.X * 2
            Lines(3) = Line
            Held = Lines(3)
            Lines(1).N = 0: Copies(2).At.Y = 0
            Copy = Lines(1).N * 10000 + Lines(1).At.X * 1000 + Copies(2).N * 100 + Copies(2).At.Y * 10 + Lines(3).N + Lines(3).Price + Line.At.X
        End Function
        """;

    // compiled code copies each record into and out of an element where the array holds it and makes no cell of an element; it prints what the interpreter
    // prints (MS-VBAL §5.4.3.8, §5.5.1.2.8).
    [TestMethod]
    public async Task ARecordOfNoObject_CopiedIntoAndOutOfElements_MakesNoCellOfAnElement()
    {
        var interpreted = await RunWithElementsAsync(CopiesOfLines, VBExecutionEngine.Interpreter);
        var compiled = await RunWithElementsAsync(CopiesOfLines, VBExecutionEngine.Compiled);

        Assert.AreEqual(interpreted.Observed, compiled.Observed);
        StringAssert.Contains(compiled.Observed, " 3714.25  8  6 ");
        Assert.IsTrue(compiled.Compiled.TryGetValue("Copy", out var copy) && copy.Body is not null, "Copy is compiled");
        Assert.AreEqual(string.Empty, string.Join("; ", copy.Stepped.Concat(copy.SupportCalls).Select(reason => $"{reason.Kind} {reason.Detail}")));
        if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.AreEqual(0, copy.Body.Recoveries, "Copy's recoveries");
            Assert.AreEqual("Lines: ; Copies: ", compiled.Made, "the elements compiled code made a cell of");
        }
    }

    // the program run to its end with engine: what it printed, what was compiled, and the flat indices of the elements of Lines and Copies that have a cell.
    private static async Task<(string Observed, IReadOnlyDictionary<string, CompilationResult> Compiled, string Made)> RunWithElementsAsync(string program,
        VBExecutionEngine engine)
    {
        (string, IReadOnlyDictionary<string, CompilationResult>, string) made = default;
        CompiledExecutionTests.RequirePayloads();
        using var running = CompiledExecution.Running(engine);
        await InspectAsync([], Program(program), (provider, run, _) =>
        {
            var symbols = provider.Session.Symbols;
            Assert.IsTrue(symbols.TryResolveValue("Program", GlobalSymbols.UnresolvedSymbol, out var module));
            string MadeIn(string name)
            {
                Assert.IsTrue(symbols.TryResolveValue(name, module!, out var symbol));
                var array = ArrayOperations.KnownArray(symbols.Resolver.GetValue(symbol!));
                Assert.IsNotNull(array, $"{name} holds an array");
                return $"{name}: {string.Join(",", array.MadeCells.Select(cell => cell.FlatIndex))}";
            }

            made = (Observed(run), CompiledExecutionTests.ByName(provider), $"{MadeIn("Lines")}; {MadeIn("Copies")}");
            return Task.CompletedTask;
        }, engine: engine);
        return made;
    }

    // an element outside its array, of a record of no object, which compiled code finds with no cell (HeldElement): error 9, raised by the copy, as for any
    // other record (AnElementNotInItsArray_RaisesError9).
    [TestMethod]
    [DataRow("A(3) = R", DisplayName = "the target outside its array")]
    [DataRow("R = B(5)", DisplayName = "the source outside its array")]
    [DataRow("A(0) = B(5)", DisplayName = "both outside their arrays")]
    [DataRow("A(1) = Never(1)", DisplayName = "the source in an array never dimensioned")]
    [DataRow("Never(1) = A(1)", DisplayName = "the target in an array never dimensioned")]
    public async Task AnElementOfARecordOfNoObjectNotInItsArray_RaisesError9(string copy)
        => await AssertAlikeAsync(Program(
            "Option Explicit",
            "Private Type TLine", "    N As Long", "    Price As Double", "End Type",
            "Private Never() As TLine",
            "Public Sub Main()",
            "    Copy",
            "    On Error GoTo Failed",
            "    Unhandled",
            "    Exit Sub",
            "Failed:",
            "    Debug.Print \"|\"; Err.Number",
            "End Sub",
            "Private Sub Copy()",
            "    Dim A(1 To 2) As TLine, B(1 To 2) As TLine, R As TLine",
            "    R.N = 7",
            "    On Error Resume Next",
            $"    {copy}",
            "    Debug.Print Err.Number; R.N; A(1).N",
            "End Sub",
            "Private Sub Unhandled()",
            "    Dim A(1 To 2) As TLine, B(1 To 2) As TLine, R As TLine",
            $"    {copy}",
            "    Debug.Print \"not raised\"",
            "End Sub"), Classes, expected: " 9  7  0 ; | 9");

    // a record with a String field holds no object, and is copied by compiled code: each copy shares no String with its source.
    [TestMethod]
    public async Task ARecordWithAStringField_CopiedIntoAndOutOfElements_SharesNoTextWithItsSource()
        => await AssertCopiedByCompiledCodeAsync(Program(
            "Option Explicit",
            "Private Type TNamed", "    N As Long", "    Name As String", "End Type",
            "Public Sub Main()",
            "    Debug.Print Copy()",
            "End Sub",
            "Private Function Copy() As String",
            "    Dim A(1 To 2) As TNamed, B(1 To 2) As TNamed, R As TNamed",
            "    R.N = 7: R.Name = \"seven\"",
            "    A(1) = R",
            "    B(2) = A(1)",
            "    R.Name = \"\"",
            "    R = B(2)",
            "    A(1).Name = \"one\": B(2).Name = \"two\"",
            "    Copy = R.N & R.Name & \"|\" & A(1).Name & B(2).Name",
            "End Function"), "Copy", "7seven|onetwo");

    // an object a nested record holds counts as the record's: the copy over the element lets go of the object it held, then and there.
    [TestMethod]
    public async Task TheObjectANestedRecordHeld_IsLetGoOfWhenARecordIsCopiedOverIt()
        => await AssertAlikeAsync(Module([
            "Private Type TBox", "    N As Long", "    Inner As TPoint", "    Item As TItem", "End Type",
            "Public Sub Main()",
            "    Copy",
            "    Debug.Print \"|\";",
            "End Sub",
            "Private Sub Copy()",
            "    Dim A(1 To 2) As TBox, R As TBox",
            "    Set A(1).Item.Held = Named(\"old\")",
            "    Set R.Item.Held = Named(\"older\")",
            "    Debug.Print \"a\";",
            "    A(1) = A(2)",
            "    Debug.Print \"b\";",
            "    R = A(2)",
            "    Debug.Print \"c\";",
            "End Sub",
            .. Named]), Classes, expected: "a-oldb-olderc|");

    // the shape of the bench case Arrays.BenchRecordCopy.
    private static string BenchCopies() => Module([
        "Private Type OrderLine", "    Quantity As Long", "    Price As Double", "    Total As Double", "End Type",
        "Public Sub Main()",
        "    Debug.Print Copied()",
        "End Sub",
        "Private Function Copied() As Double",
        "    Dim Lines() As OrderLine",
        "    Dim Copies() As OrderLine",
        "    ReDim Lines(1 To 100)",
        "    ReDim Copies(1 To 100)",
        "    Dim Line As OrderLine",
        "    Dim I As Long",
        "    For I = 1 To 100",
        "        Lines(I).Quantity = I Mod 10 + 1",
        "        Copies(I) = Lines(I)",
        "        Line = Copies(I)",
        "        Line.Total = Line.Quantity * 2",
        "        Lines(I) = Line",
        "    Next",
        "    Copied = Lines(100).Total + Copies(99).Quantity",
        "End Function"]);

    // a copy of a record that holds no object leaves each array variable holding the array it held: compiled code finds every element, of the copies too, in
    // the array it keeps, and never looks for the array in its variable again.
    [TestMethod]
    public async Task TheCopiesOfALoop_FindTheirElementsInTheArraysCompiledCodeKeeps()
    {
        var result = await AssertAlikeAsync(BenchCopies(), "Copied", recoveries: 0, classes: Classes, expected: "12");

        // each operation that finds an array in its holder is given the array kept first.
        var body = result.Body!;
        var finds = new[] { body.Run.Method, body.Entry }.OfType<MethodInfo>()
            .SelectMany(CompiledExecutionTests.MemberReferencesOf)
            .OfType<MethodInfo>()
            .Where(method => method.DeclaringType == typeof(ArrayOperations) && method.GetParameters().Any(parameter => parameter.Name == "holder"))
            .ToList();
        Assert.IsNotEmpty(finds);
        Assert.IsEmpty(finds.Where(method => method.GetParameters()[0].ParameterType != typeof(KeptArray).MakeByRefType()).Select(method => method.Name));
    }

    // MS-VBAL §5.4.3.3: a ReDim between two copies gives the variable another array, the source of one copy or the target of the other, in which the elements
    // are then found.
    [TestMethod]
    public async Task AReDimBetweenTwoCopies_IsFollowedByTheCopiesAfterIt()
    {
        var compiled = await AssertAlikeAsync(Program(
            "Option Explicit",
            "Private Type TLine", "    N As Long", "    Price As Double", "End Type",
            "Public Sub Main()",
            "    Debug.Print Copied()",
            "End Sub",
            "Private Function Copied() As String",
            "    Dim Lines() As TLine, Copies() As TLine, Line As TLine, I As Long",
            "    ReDim Lines(1 To 2)",
            "    ReDim Copies(1 To 2)",
            "    For I = 1 To 6",
            "        Line.N = I",
            "        Lines(1) = Line",
            "        If I = 3 Then ReDim Lines(1 To 4)",
            "        Copies(1) = Lines(1)",
            "        If I = 5 Then ReDim Copies(0 To 1)",
            "        Line = Copies(1)",
            "        Copied = Copied & Line.N & \" \"",
            "    Next",
            "End Function"), Classes, expected: "1 2 0 4 0 6 ");
        Assert.IsNotNull(compiled["Copied"].Body, "Copied is compiled");
    }

    // error 9 on the source of a copy, then on its target, with the arrays kept: nothing is written, and the next pass copies as before.
    [TestMethod]
    public async Task ACopyOutsideItsArrayInALoop_WritesNothing_AndTheLoopCopiesOn()
    {
        var compiled = await AssertAlikeAsync(Program(
            "Option Explicit",
            "Private Type TLine", "    N As Long", "    Price As Double", "End Type",
            "Public Sub Main()",
            "    Debug.Print Copied()",
            "End Sub",
            "Private Function Copied() As String",
            "    Dim Lines(1 To 2) As TLine, Copies() As TLine, Line As TLine, I As Long",
            "    ReDim Copies(1 To 2)",
            "    Lines(2).N = 20",
            "    On Error Resume Next",
            "    For I = 1 To 4",
            "        Line.N = I",
            "        Lines(1) = Line",
            "        Copies(1) = Lines(I)",
            "        Copied = Copied & Err.Number & \":\" & Copies(1).N & \" \"",
            "        Err.Clear",
            "        Copies(I) = Lines(1)",
            "        Copied = Copied & Err.Number & \" \"",
            "        Err.Clear",
            "    Next",
            "End Function"), Classes, expected: "0:1 0 0:20 0 9:20 9 9:20 9 ");
        Assert.IsNotNull(compiled["Copied"].Body, "Copied is compiled");
    }

    // a copy over a record gives its array fields the source's elements: a field of a variable, and of a With block's record, read them.
    [TestMethod]
    public async Task TheArrayFieldsOfARecordCopiedOver_ReadTheElementsOfTheSource()
    {
        var compiled = await AssertAlikeAsync(Program(
            "Option Explicit",
            "Private Type TRows", "    Items() As Long", "    Fixed(1 To 2) As Long", "End Type",
            "Private R As TRows",
            "Private Other As TRows",
            "Public Sub Main()",
            "    ReDim R.Items(1 To 2)",
            "    ReDim Other.Items(1 To 3)",
            "    R.Items(1) = 1: R.Fixed(1) = 2",
            "    Other.Items(1) = 10: Other.Fixed(1) = 20",
            "    Debug.Print Copied()",
            "End Sub",
            "Private Function Copied() As String",
            "    With R",
            "        Copied = .Items(1) & \"/\" & .Fixed(1) & \"/\" & UBound(.Items)",
            "        R = Other",
            "        Copied = Copied & \" \" & .Items(1) & \"/\" & .Fixed(1) & \"/\" & UBound(.Items)",
            "    End With",
            "    Copied = Copied & \" \" & R.Items(1) & \"/\" & R.Fixed(1)",
            "End Function"), Classes, expected: "1/2/2 10/20/3 10/20");
        Assert.IsNotNull(compiled["Copied"].Body, "Copied is compiled");
    }

    // the two ways a record's array field reaches a variable: a Variant assigned it holds a copy, which keeps its elements; an array parameter given it is the
    // field (MS-VBAL §5.3.1.11), which compiled code finds no element in. No value of the parameter is expected here: no MS-VBA row says what a copy over a
    // record whose array is passed by reference does, and both engines are to do the same.
    [TestMethod]
    public async Task ARecordsArrayFieldGivenToAProcedureThatCopiesOverTheRecord_ReadsTheSameEitherWay()
    {
        var compiled = await AssertAlikeAsync(Program(
            "Option Explicit",
            "Private Type TRows", "    Items() As Long", "End Type",
            "Private R As TRows",
            "Private Other As TRows",
            "Public Sub Main()",
            "    ReDim R.Items(1 To 2)",
            "    ReDim Other.Items(1 To 2)",
            "    R.Items(1) = 1: Other.Items(1) = 10",
            "    Dim Boxed As Variant",
            "    Boxed = R.Items",
            "    Held Boxed",
            "    R.Items(1) = 1",
            "    Given R.Items",
            "End Sub",
            "Private Sub Held(ByVal V As Variant)",
            "    Dim I As Long",
            "    For I = 1 To 2",
            "        Debug.Print V(1);",
            "        R = Other",
            "    Next",
            "End Sub",
            "Private Sub Given(A() As Long)",
            "    Dim I As Long",
            "    On Error Resume Next",
            "    For I = 1 To 2",
            "        Debug.Print A(1);",
            "        R = Other",
            "    Next",
            "    Debug.Print \"|done\"",
            "End Sub"), Classes, expected: "|done");
        Assert.IsNotNull(compiled["Held"].Body, "Held is compiled");
    }

    // a copy that lets go of an object runs its Class_Terminate, which gives a module's array another: the element read after the copy is found in it.
    [TestMethod]
    public async Task ACopyThatTerminatesAnObjectThatReDimsAnArray_IsFollowedByReadsOfTheNewArray()
    {
        var compiled = await AssertAlikeAsync(Program(
            "Option Explicit",
            "Private Type THolder", "    N As Long", "    Held As Regrower", "End Type",
            "Private Grid() As Long",
            "Public Sub Regrow()",
            "    ReDim Grid(1 To 3)",
            "    Grid(1) = 100",
            "End Sub",
            "Public Sub Main()",
            "    ReDim Grid(1 To 2)",
            "    Grid(1) = 1",
            "    Debug.Print Copied()",
            "End Sub",
            "Private Function Copied() As String",
            "    Dim Full As THolder, Blank As THolder, N As Long",
            "    Set Full.Held = New Regrower",
            "    N = Grid(1)",
            "    Full = Blank",
            "    Copied = N & \" \" & Grid(1) & \" \" & UBound(Grid)",
            "End Function"),
            [.. Classes, ("Regrower", ClassModule("Regrower", "Option Explicit", "Private Sub Class_Terminate()", "    Regrow", "End Sub"))],
            expected: "1 100 3");
        Assert.IsNotNull(compiled["Copied"].Body, "Copied is compiled");
    }

    // each copy compiled, the loop run by compiled code from start to end.
    [TestMethod]
    public async Task TheBenchCaseOfCopies_IsRunByCompiledCodeAlone()
    {
        var result = await AssertAlikeAsync(BenchCopies(), "Copied", recoveries: 0, classes: Classes, expected: "12");
        Assert.IsEmpty(result.Stepped, string.Join("; ", result.Stepped.Select(reason => $"{reason.Kind} {reason.Detail}")));
        Assert.IsEmpty(result.SupportCalls, string.Join("; ", result.SupportCalls.Select(reason => $"{reason.Kind} {reason.Detail}")));
        // the two ReDim statements, which the interpreter runs (ArrayStatementStep): none of the 300 copies.
        if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.AreEqual(2, result.Body!.SupportCallsMade, "support calls made");
        }
    }
}
