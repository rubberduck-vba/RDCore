using RDCore.Runtime.Compiled;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.CompiledBareCallTests;
using static RDCore.Tests.Cli.CompiledDirectCallTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// A call compiled code makes, with no activation of it, of a small procedure given a record, which is a second name for a variable of the caller's or for an
/// element of an array (MS-VBAL §5.3.1.11): what the program prints and the error it raises are what they are when the interpreter runs it. The first time a
/// call is made, it is made as any other.
/// </summary>
[TestClass]
public sealed class CompiledBareRecordCallTests
{
    private static readonly string[] Types =
    [
        "Private Type TCost", "    Net As Double", "    Units As Long", "End Type",
        "Private Type TLine", "    Quantity As Long", "    Price As Double", "    Total As Double", "    Cost As TCost", "End Type",
        "Private Type TNamed", "    Name As String", "    Quantity As Long", "    Marks(1 To 2) As Long", "    Held As Object", "    Any As Variant", "End Type",
        "Private Type TOrder", "    Number As Long", "    Line As TLine", "End Type",
        "Private mLine As TLine, mLines(1 To 5) As TLine, Entered As Long",
    ];

    private static readonly string[] Procedures =
    [
        "Private Sub Price(ByRef L As TLine)", "    L.Total = L.Quantity * L.Price", "End Sub",
        "Private Function Amount(ByRef L As TLine) As Double", "    Amount = L.Quantity * L.Price + L.Total", "End Function",
        "Private Function Shown(ByRef L As TLine) As String",
        "    Shown = L.Quantity & \"/\" & L.Price & \"/\" & L.Total & \"/\" & L.Cost.Net & \"/\" & L.Cost.Units", "End Function",
    ];

    // Go, whose body is a loop of five passes that ends with the lines, given the records every row finds: A of one dimension, B of two, C of three, R, and N.
    private static string Passes(string body, string shown, params string[] procedures) => Program([.. Types,
        "Public Sub Main()", "    Debug.Print Go()", "End Sub",
        "Private Function Go() As String",
        "    On Error Resume Next",
        "    Dim i As Long, k As Long, S As Double, R As TLine, O As TOrder, N(1 To 5) As TNamed",
        "    Dim A() As TLine, B(1 To 2, 0 To 4) As TLine, C(1 To 2, 1 To 1, 1 To 5) As TLine, None() As TLine",
        "    ReDim A(1 To 5)",
        "    R.Price = 1.5: mLine.Price = 2.5: O.Line.Price = 3.5",
        "    For i = 1 To 5",
        "        R.Quantity = i: mLine.Quantity = i: O.Line.Quantity = i: N(i).Quantity = i: N(i).Name = \"n\" & i",
        "        A(i).Quantity = i: A(i).Price = 0.25: mLines(i).Quantity = i: mLines(i).Price = 0.5",
        "        B(2, i - 1).Quantity = i: B(2, i - 1).Price = 0.75: C(2, 1, i).Quantity = i: C(2, 1, i).Price = 1.25",
        "    Next",
        "    For i = 1 To 5",
        .. body.Split('|').Select(line => "        " + line),
        $"        Go = Go & {shown} & \"e\" & Err.Number & \" \"",
        "        Err.Clear",
        "    Next",
        "End Function",
        .. Procedures, .. procedures]);

    // what gives the record.
    [TestMethod]
    [DataRow("Price A(i)", "Shown(A(i))", 4, DisplayName = "an element of an array")]
    [DataRow("Price B(2, i - 1)", "Shown(B(2, i - 1))", 4, DisplayName = "of two dimensions")]
    [DataRow("Price C(2, 1, i)", "Shown(C(2, 1, i))", 4, DisplayName = "of three")]
    [DataRow("Price mLines(i)", "Shown(mLines(i))", 4, DisplayName = "an element of an array of the module")]
    [DataRow("R.Quantity = i: Price R", "Shown(R)", 4, DisplayName = "a variable")]
    [DataRow("mLine.Quantity = i: Price mLine", "Shown(mLine)", 4, DisplayName = "a variable of the module")]
    [DataRow("Price L:=A(i)", "Shown(A(i))", 4, DisplayName = "an element by name")]
    [DataRow("With A(i): .Quantity = 9: Price A(i): .Total = .Total + 1: End With", "Shown(A(i))", 4, DisplayName = "the element of the With block the call is in")]
    [DataRow("S = S + Amount(A(i)) * Amount(R)", "S", 8, DisplayName = "two functions in an expression")]
    [DataRow("Price A(2): Price A(2)", "Shown(A(2))", 8, DisplayName = "one element each time")]
    [DataRow("k = k + 1: Price A(k): k = k", "Shown(A(k))", 4, DisplayName = "a subscript that changes")]
    [DataRow("Price A(Grown(A, i))", "UBound(A) & Shown(A(i))", 0, DisplayName = "an element of the array a call in its subscript makes, which the interpreter gives")]
    [DataRow("ReDim Preserve A(1 To 5 + i): Price A(5 + i)|A(i).Quantity = 7: Price A(i)", "Shown(A(i))", 8, DisplayName = "the array made again between two calls")]
    public async Task ARecordGiven_IsReadAndWrittenWithNoActivation(string body, string shown, int bare)
        => await AssertAlikeAsync(Passes(body, shown,
            "Private Function Grown(ByRef X() As TLine, ByVal i As Long) As Long", "    ReDim Preserve X(1 To UBound(X) + 1)", "    Grown = i", "End Function"), bare);

    // a record that is a field of Me, and a parameter of the caller's.
    [TestMethod]
    public async Task ARecordOfAnObject_AndOneTheCallerWasGiven_AreTheRecordsTheyName()
    {
        var order = ("Order", ModuleWorkspace.ClassModule("Order", "Option Explicit", "Private mLine As TLine", "Public Function Priced(ByVal n As Long) As String",
            "    Dim i As Long", "    mLine.Price = 1.5", "    For i = 1 To n", "        mLine.Quantity = mLine.Quantity + i", "        Price mLine", "    Next",
            "    Priced = mLine.Quantity & \"/\" & mLine.Total", "End Function"));
        var program = Program("Public Type TLine", "    Quantity As Long", "    Price As Double", "    Total As Double", "End Type",
            "Public Sub Main()", "    Dim O As New Order, A(1 To 2) As TLine", "    A(2).Price = 2", "    Through A(2), 4", "    Debug.Print O.Priced(4) & \" \" & A(1).Total & \" \" & A(2).Total", "End Sub",
            "Public Sub Through(ByRef L As TLine, ByVal n As Long)", "    Dim i As Long", "    For i = 1 To n", "        L.Quantity = L.Quantity + i", "        Price L", "    Next", "End Sub",
            "Public Sub Price(ByRef L As TLine)", "    L.Total = L.Quantity * L.Price", "End Sub");

        StringAssert.Contains(await AssertAlikeAsync(program, 3, caller: "Priced", classes: order), "| 10/15 0 20 |");
        await AssertAlikeAsync(program, 3, caller: "Through", classes: order);
    }

    // each scalar type as a field, read and written.
    [TestMethod]
    [DataRow("Byte")]
    [DataRow("Integer")]
    [DataRow("Long")]
    [DataRow("LongLong")]
    [DataRow("LongPtr")]
    [DataRow("Boolean")]
    [DataRow("Currency")]
    [DataRow("Single")]
    [DataRow("Double")]
    [DataRow("Date")]
    public async Task AFieldOfEachScalarType_IsReadAndWritten(string type)
        => await AssertAlikeAsync(Program(
            "Private Type TTwo", "    Before As Byte", $"    X As {type}", $"    Y As {type}", "    After As Byte", "End Type",
            "Public Sub Main()", "    Debug.Print Go()", "End Sub",
            "Private Function Go() As String",
            $"    Dim i As Long, v As {type}, A(1 To 4) As TTwo",
            "    For i = 1 To 4",
            "        v = i",
            "        Turn A(i), v",
            "        Turn A(i), v",
            "        Go = Go & A(i).Before & \",\" & CStr(A(i).X) & \",\" & CStr(A(i).Y) & \",\" & A(i).After & \" \"",
            "    Next",
            "End Function",
            $"Private Sub Turn(ByRef T As TTwo, ByVal v As {type})",
            "    T.Y = T.X",
            "    T.X = v",
            "End Sub"), bare: 6);

    // what the callee does with the record: a field is written by the call that is made, whether it is made with no activation or begun so and given up.
    [TestMethod]
    [DataRow("L.Quantity = n: L.Total = L.Quantity * 2: L.Quantity = L.Quantity + 1", 4, 0, DisplayName = "a field written, read, and written again")]
    [DataRow("L.Cost.Net = n: L.Cost.Units = L.Cost.Units + n", 4, 0, DisplayName = "the fields of a record in the record")]
    [DataRow("L.Quantity = n + 1|L.Total = n \\ (n - 3)", 3, 1, DisplayName = "written, then a division")]
    [DataRow("L.Quantity = n + 1|L.Cost.Units = n * 536870912", 2, 2, DisplayName = "written, then an overflow")]
    [DataRow("If n = 3 Then L.Total = 7: Exit Sub|L.Quantity = 8", 4, 0, DisplayName = "one field on each path")]
    [DataRow("If n > 2 Then L.Quantity = -n|If L.Quantity < 0 Then L.Total = 1", 4, 0, DisplayName = "a field written on one path, then read")]
    [DataRow("L.Total = Twice(L.Quantity) + n", 4, 0, DisplayName = "a function called with a field")]
    [DataRow("c = c + n|L.Quantity = 5", 4, 0, DisplayName = "a variable given by reference written, then a field")]
    [DataRow("c = c + n|L.Total = n \\ (n - 3)", 0, 0, DisplayName = "a variable given by reference written, then a division")]
    [DataRow("L.Quantity = 5|c = c + n|L.Cost.Units = L.Quantity", 4, 0, DisplayName = "the same between two fields")]
    [DataRow("Price L|L.Quantity = 2", 0, 0, DisplayName = "the record given on")]
    [DataRow("Add1 L.Quantity|L.Total = L.Quantity", 0, 0, DisplayName = "a field given on by reference")]
    [DataRow("With L: .Total = .Quantity + n: End With", null, 0, DisplayName = "a With block of the record")]
    [DataRow("Dim X(1 To 2) As TLine|X(1).Total = n|L.Total = X(1).Total", null, 0, DisplayName = "an element of an array of its own")]
    [DataRow("If n = 3 Then|With L|.Total = n|End With|End If|L.Price = 9", 3, 1, DisplayName = "a With block on one path")]
    [DataRow("L = mLine", 0, 0, DisplayName = "the record assigned whole")]
    [DataRow("mLine.Total = n: L.Total = mLine.Total", 0, 0, DisplayName = "a variable of the module")]
    [DataRow("Entered = Entered + 1", 0, 0, DisplayName = "nothing")]
    public async Task AProcedureGivenARecord_WritesItsFieldsOnce(string body, int? bare, int givenUp)
        => await AssertAlikeAsync(Passes("Change A(i), i, k", "k & \":\" & Shown(A(i))",
            ["Private Sub Change(ByRef L As TLine, ByVal n As Long, ByRef c As Long)", .. body.Split('|').Select(line => "    " + line), "End Sub",
            "Private Function Twice(ByVal n As Long) As Long", "    Twice = n * 2", "End Function",
            "Private Sub Add1(ByRef n As Long)", "    n = n + 1", "End Sub"]), bare, givenUp);

    // one record given as two: what is written through one name is read through the other. The callee adds to what it reads, so the order of its writes shows.
    [TestMethod]
    [DataRow("Both A(i), A(i)", 0, 4, DisplayName = "one element")]
    [DataRow("Both R, R", 0, 4, DisplayName = "one variable")]
    [DataRow("Both A(i), A(6 - i)", 3, 1, DisplayName = "two elements, and one in the middle")]
    [DataRow("Both R, A(i)", 4, 0, DisplayName = "a variable and an element")]
    [DataRow("Read2 A(i), A(i), S", 4, 0, DisplayName = "one element only read")]
    [DataRow("After A(i), A(i)", 0, 4, DisplayName = "one element written through one name and read through the other")]
    public async Task ARecordGivenTwice_IsOneRecord(string call, int bare, int givenUp)
        => await AssertAlikeAsync(Passes(call, "S & \":\" & Shown(A(i)) & \" \" & Shown(A(6 - i)) & \" \" & Shown(R)", Two), bare, givenUp);

    private static readonly string[] Two =
    [
        "Private Sub Both(ByRef P As TLine, ByRef Q As TLine)", "    P.Quantity = P.Quantity + 1", "    Q.Total = Q.Total + Q.Quantity", "    Q.Quantity = Q.Quantity + 10",
        "    P.Total = P.Total + P.Quantity", "End Sub",
        "Private Sub After(ByRef P As TLine, ByRef Q As TLine)", "    P.Quantity = P.Quantity + 1", "    P.Total = Q.Quantity", "End Sub",
        "Private Sub Read2(ByRef P As TLine, ByRef Q As TLine, ByRef S As Double)", "    S = P.Quantity * Q.Quantity + Q.Price", "End Sub",
    ];

    // the other ways one variable has two names in a call: a record and one it holds, both given to the caller; an element and the parameter that is a second
    // name for it; a field given by reference with its record.
    [TestMethod]
    [DataRow("Through O, O.Line", DisplayName = "a record and the record in it")]
    [DataRow("Twice O.Line, O.Line", DisplayName = "a record in a record, twice")]
    [DataRow("Elements mLines(i), i", DisplayName = "an element, and a parameter that names it")]
    [DataRow("Field mLines(i), mLines(i).Quantity: Field mLine, mLine.Quantity", DisplayName = "a record and a field of it")]
    public async Task ARecordWithTwoNames_IsOneRecord(string call)
        => await AssertAlikeAsync(Passes(call, "Shown(O.Line) & \" \" & Shown(mLine) & \" \" & Shown(mLines(i))", [.. Two,
            "Private Sub Through(ByRef O As TOrder, ByRef L As TLine)", "    Dim j As Long", "    For j = 1 To 3", "        Inside O, L", "    Next", "End Sub",
            "Private Sub Inside(ByRef O As TOrder, ByRef L As TLine)", "    O.Line.Quantity = O.Line.Quantity + 1", "    L.Total = L.Quantity", "    L.Quantity = L.Quantity * 2",
            "    O.Line.Price = O.Line.Quantity", "End Sub",
            "Private Sub Twice(ByRef P As TLine, ByRef Q As TLine)", "    Dim j As Long", "    For j = 1 To 3", "        Both P, Q", "    Next", "End Sub",
            "Private Sub Elements(ByRef P As TLine, ByVal i As Long)", "    Dim j As Long", "    For j = 1 To 3", "        Both P, mLines(i)", "        Both mLines(i), P", "    Next", "End Sub",
            "Private Sub Field(ByRef P As TLine, ByRef n As Long)", "    P.Quantity = P.Quantity + 1", "    P.Total = P.Total + n", "End Sub"]), bare: null);

    // a record with fields compiled code does not hold as bytes: those it reads and writes that are numbers are, and the others are left as they are.
    [TestMethod]
    [DataRow("N.Quantity = N.Quantity + 1", 4, DisplayName = "a number of a record that holds a String, an array, an object and a Variant")]
    [DataRow("N.Name = N.Name & N.Quantity", 0, DisplayName = "the String")]
    [DataRow("N.Marks(1) = N.Marks(1) + N.Quantity", 0, DisplayName = "the array")]
    [DataRow("N.Any = N.Quantity", 0, DisplayName = "the Variant")]
    [DataRow("Set N.Held = Nothing: N.Quantity = 0", 0, DisplayName = "the object")]
    public async Task ARecordOfOtherFields_IsReadAndWritten(string body, int bare)
        => await AssertAlikeAsync(Program([.. Types, "Public Sub Main()", "    Debug.Print Go()", "End Sub",
            "Private Function Go() As String",
            "    Dim i As Long, N As TNamed",
            "    N.Name = \"n\": N.Any = \"v\": Set N.Held = New Collection",
            "    For i = 1 To 5",
            "        Change N",
            "    Next",
            "    Go = N.Name & N.Quantity & \",\" & N.Marks(1) & \",\" & N.Any & \",\" & (N.Held Is Nothing)",
            "End Function",
            "Private Sub Change(ByRef N As TNamed)", "    " + body, "End Sub"]), bare);

    // an element of an array whose records hold a String has a cell once it was given to a call, or its String read: its numbers are in the cell's record.
    [TestMethod]
    public async Task AnElementWithACell_IsReadAndWrittenInIt()
        => await AssertAlikeAsync(Program(
            "Private Type TNamed", "    Name As String", "    Quantity As Long", "End Type",
            "Public Sub Main()", "    Debug.Print Go()", "End Sub",
            "Private Function Go() As String",
            "    Dim i As Long, j As Long, N(1 To 3) As TNamed",
            "    For j = 1 To 3",
            "        For i = 1 To 3",
            "            N(i).Name = N(i).Name & i",
            "            Change N(i), i",
            "            Go = Go & N(i).Name & \"=\" & N(i).Quantity & \" \"",
            "        Next",
            "    Next",
            "End Function",
            "Private Sub Change(ByRef N As TNamed, ByVal by As Long)", "    N.Quantity = N.Quantity + by", "End Sub"), bare: 8);

    // error 9 is the caller's, before the callee is entered.
    [TestMethod]
    [DataRow("Price A(i + 3)", DisplayName = "past the upper bound")]
    [DataRow("Price A(i - 3)", DisplayName = "below the lower bound")]
    [DataRow("Price None(i)", DisplayName = "an array with no dimension")]
    [DataRow("If i = 4 Then Erase A|Price A(i)", DisplayName = "an array erased between two calls")]
    public async Task AnElementThatIsNotThere_IsError9(string body)
        => StringAssert.Contains(await AssertAlikeAsync(Passes(body, "i", []), bare: null), "e9");

    // the lower bound of an array is the module's Option Base.
    [TestMethod]
    public async Task UnderOptionBase1_TheElementIsTheOneNamed()
        => StringAssert.Contains(await AssertAlikeAsync("Option Base 1\r\n" + Program(
            "Private Type TLine", "    Quantity As Long", "End Type",
            "Public Sub Main()", "    Debug.Print Go()", "End Sub",
            "Private Function Go() As String",
            "    Dim i As Long, A(3) As TLine",
            "    For i = 1 To 3", "        Take A(i), i", "    Next",
            "    Go = LBound(A) & A(1).Quantity & A(2).Quantity & A(3).Quantity",
            "End Function",
            "Private Sub Take(ByRef L As TLine, ByVal n As Long)", "    L.Quantity = n", "End Sub"), bare: 2), "| 1123 |");

    // an error the callee raises has the stack trace, and the fields it wrote before it, the interpreter's call leaves.
    [TestMethod]
    public async Task AProcedureThatFails_LeavesTheRecordAsTheInterpreterDoes()
        => StringAssert.Contains(await AssertAlikeAsync(Program(
            "Private Type TLine", "    Quantity As Long", "    Total As Long", "End Type",
            "Private A(1 To 50) As TLine",
            "Public Sub Main()", "    Go", "End Sub",
            "Private Sub Go()", "    Dim i As Long", "    For i = 1 To 50", "        Count A(i), i", "        Debug.Print A(i).Total;", "    Next", "End Sub",
            "Private Sub Count(ByRef L As TLine, ByVal n As Long)", "    L.Quantity = n", "    L.Total = 10 \\ (20 - n)", "End Sub"), bare: 18, givenUp: 1), "Count@");

    // a field given an address is the same variable, whichever way it is read and written.
    [TestMethod]
    public async Task AFieldGivenAnAddress_IsStillTheRecords()
        => await AssertAlikeAsync(Passes("If i = 3 Then k = CLng(VarPtr(R.Total) And 0): k = CLng(VarPtr(A(4).Total) And 0)|R.Quantity = i: Price R: Price A(i)", "k & Shown(R) & Shown(A(i))", []), bare: null);

    // a field the callee does not assign keeps its bytes: a Single that is a NaN is another once it is read and written.
    [TestMethod]
    public async Task AFieldNotAssigned_KeepsItsBytes()
        => StringAssert.Contains(await AssertAlikeAsync(Program(
            "Private Type TBits", "    Bits As Long", "End Type",
            "Private Type TSingle", "    X As Single", "End Type",
            "Public Sub Main()", "    Debug.Print Go()", "End Sub",
            "Private Function Go() As String",
            "    Dim i As Long, B As TBits, T As TSingle, S As TSingle",
            "    B.Bits = &H7FA00000",
            "    LSet T = B",
            "    S = T",
            "    For i = 1 To 3", "        Keep S, i", "    Next",
            "    LSet B = S",
            "    Go = Hex$(B.Bits)",
            "End Function",
            "Private Sub Keep(ByRef S As TSingle, ByVal n As Long)", "    If n > 3 Then S.X = n", "End Sub"), bare: 2), "| 7FA00000 |");

    // the type given another order of fields between two runs: the next run reads and writes the record as it then is.
    [TestMethod]
    public async Task ATypeEditedBetweenTwoRuns_IsReadAndWrittenAsItNowIs()
    {
        CompiledExecutionTests.RequirePayloads();
        static string Counting(params string[] fields) => Program([
            "Private Type TLine", .. fields, "End Type",
            "Public Sub Main()", "    Dim i As Long, A(1 To 4) As TLine", "    For i = 1 To 4", "        A(i).Quantity = i", "        Price A(i)", "    Next", "    Debug.Print A(4).Total", "End Sub",
            "Private Sub Price(ByRef L As TLine)", "    L.Total = L.Quantity * 2", "End Sub"]);
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            using var running = CompiledExecution.Running(engine);
            await ModuleWorkspace.InspectAsync([], Counting("    Quantity As Long", "    Total As Long"), async (provider, first, _) =>
            {
                StringAssert.Contains(Observed(first), "| 8 |", engine.ToString());
                StringAssert.Contains(Observed(await RunWithAsync(provider, Counting("    Total As Double", "    Quantity As Long"))), "| 8 |", engine.ToString());
            }, engine: engine);
        }
    }
}
