using RDCore.Runtime.Compiled;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.SDK.Runtime.Abstract.Execution;
using System.IO.Abstractions.TestingHelpers;
using static RDCore.Tests.Cli.CompiledDirectCallTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// <c>Input #</c> and <c>Get</c> read into an element of an array, a field of a record and a variable named through its module
/// (<strong>MS-VBAL §5.4.5.10</strong>, <strong>§5.4.5.12</strong>). Each program that runs writes the file it reads, in the workspace's folder, and runs in
/// the interpreter and in compiled code alike. A member of an object is not a target, as MS-VBA has it (recorded in Excel).
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.4.5.10 Input")]
[TestCategory("MS-VBAL 5.4.5.12 Get")]
public sealed class FileReadTargetTests
{
    [TestMethod]
    public async Task InputReadsIntoAnElement()
        => await AssertPrintsAsync("1 2 3",
            "Public Sub Main()",
            "    Dim a(1 To 3) As Long, i As Long",
            WriteText("1,2,3"),
            "    Open P For Input As #1",
            "    For i = 1 To 3: Input #1, a(i): Next",
            "    Close #1",
            "    Debug.Print a(1) & \" \" & a(2) & \" \" & a(3)",
            "End Sub");

    [TestMethod]
    public async Task InputReadsIntoAFieldOfARecord_InAWithBlockAndOfAnElement()
        => await AssertPrintsAsync("7 8 abc x",
            "Private Type TR",
            "    N As Long",
            "    Title As String",
            "End Type",
            "Public Sub Main()",
            "    Dim r As TR, w As TR, rs(2) As TR, v(2) As Variant",
            WriteText("7,8,\"abc\",\"x\""),
            "    Open P For Input As #1",
            "    Input #1, r.N",
            "    With w",
            "        Input #1, .N",
            "    End With",
            "    Input #1, rs(2).Title, v(1)",
            "    Close #1",
            "    Debug.Print r.N & \" \" & w.N & \" \" & rs(2).Title & \" \" & v(1)",
            "End Sub");

    [TestMethod]
    public async Task InputAndGetReadIntoAVariableNamedThroughItsModule()
        => await AssertPrintsAsync("5 6 7", [("Module1", ModuleWorkspace.StandardModule("Module1", "Public X As Long", "Public Items(3) As Long"))],
            "Public Sub Main()",
            "    Dim n As Long",
            WriteText("5,6"),
            "    Open P For Input As #1",
            "    Input #1, Module1.X, Module1.Items(2)",
            "    Close #1",
            "    Dim first As String: first = Module1.X & \" \" & Module1.Items(2)",
            "    Open P For Binary As #1",
            "    n = 7: Put #1, 1, n",
            "    Get #1, 1, Module1.X",
            "    Close #1",
            "    Debug.Print first & \" \" & Module1.X",
            "End Sub");

    // QJ01: an item takes the line end after it, so EOF is True after the last one.
    [TestMethod]
    public async Task InputTakesTheLineEndWithTheItem_SoTheLoopStopsAtTheLastLine()
        => await AssertPrintsAsync("one 1 False 8; two 2 True 15;",
            "Public Sub Main()",
            "    Dim s As String, n As Long, r As String",
            "    Open P For Output As #1: Print #1, \"one,1\": Print #1, \"two,2\": Close #1",
            "    Open P For Input As #1",
            "    Do While Not EOF(1)",
            "        Input #1, s, n",
            "        r = r & s & \" \" & n & \" \" & EOF(1) & \" \" & Seek(1) & \"; \"",
            "    Loop",
            "    Close #1",
            "    Debug.Print RTrim(r)",
            "End Sub");

    // QJ08: a file Write # wrote.
    [TestMethod]
    public async Task InputReadsBackWhatWriteWroteInALoopUntilEOF()
        => await AssertPrintsAsync("one 1 37634 23; two 2 37635 45;",
            "Public Sub Main()",
            "    Dim s As String, n As Long, d As Date, r As String",
            "    Open P For Output As #1: Write #1, \"one\", 1, #1/13/2003#: Write #1, \"two\", 2, #1/14/2003#: Close #1",
            "    Open P For Input As #1",
            "    Do While Not EOF(1)",
            "        Input #1, s, n, d",
            "        r = r & s & \" \" & n & \" \" & CDbl(d) & \" \" & Seek(1) & \"; \"",
            "    Loop",
            "    Close #1",
            "    Debug.Print RTrim(r)",
            "End Sub");

    // QJ03, QJ04: whatever the last item is and is read into, EOF is True after it.
    [TestMethod]
    public async Task EOFIsTrueAfterTheLastItemOfEachKind()
        => await AssertPrintsAsync("True True True True True True True True True",
            "Private r As String",
            "Private Sub Note()",
            "    r = r & EOF(1) & \" \": Close #1",
            "End Sub",
            "Public Sub Main()",
            "    Dim s As String, n As Long, v As Variant",
            WriteText("7"),
            "    Open P For Input As #1: Input #1, s: Note",
            "    Open P For Input As #1: Input #1, n: Note",
            "    Open P For Input As #1: Input #1, v: Note",
            WriteText("\"7\""),
            "    Open P For Input As #1: Input #1, s: Note",
            "    Open P For Input As #1: Input #1, n: Note",
            "    Open P For Input As #1: Input #1, v: Note",
            WriteText("#TRUE#"),
            "    Open P For Input As #1: Input #1, v: Note",
            WriteText("#NULL#"),
            "    Open P For Input As #1: Input #1, v: Note",
            WriteText("#2003-01-13#"),
            "    Open P For Input As #1: Input #1, v: Note",
            "    Debug.Print RTrim(r)",
            "End Sub");

    // QJ02 1, QJ09: what follows the item's line end is what the next reader gets.
    [TestMethod]
    public async Task LineInputAndInputDollarAfterInput_StartOnTheNextLine()
        => await AssertPrintsAsync("cd cd",
            "Public Sub Main()",
            "    Dim s As String, l As String, t As String",
            "    Open P For Output As #1: Print #1, \"ab\": Print #1, \"cd\": Close #1",
            "    Open P For Input As #1: Input #1, s: Line Input #1, l: Close #1",
            "    Open P For Input As #1: Input #1, s: t = Input$(2, #1): Close #1",
            "    Debug.Print l & \" \" & t",
            "End Sub");

    // QJ11: an empty line is an empty item for a Long, a Date and a Variant too, and so is what follows a comma at the end of a line.
    [TestMethod]
    public async Task InputOfAnEmptyLine_GivesTheTypesDefault()
        => await AssertPrintsAsync("0 6; 0 6; Empty [] 6; [a][] 5 b",
            "Public Sub Main()",
            "    Dim n As Long, d As Date, v As Variant, s As String, u As String, r As String",
            "    Open P For Output As #1: Print #1, \"1\": Print #1, \"\": Print #1, \"2\": Close #1",
            "    Open P For Input As #1: Input #1, n: n = -1: Input #1, n: r = n & \" \" & Seek(1): Close #1",
            "    Open P For Input As #1: Input #1, n: d = 5: Input #1, d: r = r & \"; \" & CDbl(d) & \" \" & Seek(1): Close #1",
            "    Open P For Input As #1: Input #1, n: v = 5: Input #1, v: r = r & \"; \" & TypeName(v) & \" [\" & v & \"] \" & Seek(1): Close #1",
            "    Open P For Output As #1: Print #1, \"a,\": Print #1, \"b\": Close #1",
            "    Open P For Input As #1",
            "    Input #1, s, u: r = r & \"; [\" & s & \"][\" & u & \"] \" & Seek(1)",
            "    Input #1, s: r = r & \" \" & s",
            "    Close #1",
            "    Debug.Print r",
            "End Sub");

    // QJ08, QJ11: a file of numbers that ends with an empty line is read to its end, the last item being 0.
    [TestMethod]
    public async Task InputOfNumbersEndingWithAnEmptyLine_ReadsAZeroAndStops()
        => await AssertPrintsAsync("1;2;0;",
            "Public Sub Main()",
            "    Dim n As Long, r As String",
            "    Open P For Output As #1: Print #1, \"1\": Print #1, \"2\": Print #1, \"\": Close #1",
            "    Open P For Input As #1",
            "    Do While Not EOF(1)",
            "        n = -1: Input #1, n: r = r & n & \";\"",
            "    Loop",
            "    Close #1",
            "    Debug.Print r",
            "End Sub");

    // QJ12: a space before the comma, after a quoted item and after a bare one.
    [TestMethod]
    public async Task InputDropsASpaceBeforeTheComma()
        => await AssertPrintsAsync("[a][b] 11; [a][b] 7",
            "Public Sub Main()",
            "    Dim s As String, u As String, r As String",
            WriteText("\"a\" ,\"b\""),
            "    Open P For Input As #1: Input #1, s, u: r = \"[\" & s & \"][\" & u & \"] \" & Seek(1): Close #1",
            WriteText("a ,b"),
            "    Open P For Input As #1: Input #1, s, u: r = r & \"; [\" & s & \"][\" & u & \"] \" & Seek(1): Close #1",
            "    Debug.Print r",
            "End Sub");

    // MS-VBA's answer for `Input #1, i, a(i)` (recorded in Excel); the calls and the Variant follow from it.
    [TestMethod]
    public async Task InputResolvesEveryTargetBeforeItReadsTheFirstItem()
        => await AssertPrintsAsync("2 7 0 | 0 0 | 10 20 | 2 8 0",
            "Private Calls As Long, Seen As String, x(4) As Long",
            "Private Function Nxt() As Long",
            "    Calls = Calls + 1: Seen = Seen & x(1) & \" \": Nxt = Calls",
            "End Function",
            "Public Sub Main()",
            "    Dim a(3) As Long, i As Long, j As Long, v As Variant",
            WriteText("2,7,10,20,2,8"),
            "    i = 1: j = 1: v = Array(0, 0, 0)",
            "    Open P For Input As #1",
            "    Input #1, i, a(i)",
            "    Input #1, x(Nxt()), x(Nxt())",
            "    Input #1, j, v(j)",
            "    Close #1",
            "    Debug.Print i & \" \" & a(1) & \" \" & a(2) & \" | \" & Seen & \"| \" & x(1) & \" \" & x(2) & \" | \" & j & \" \" & v(1) & \" \" & v(2)",
            "End Sub");

    [TestMethod]
    public async Task GetReadsIntoAnElementAndAField()
        => await AssertPrintsAsync("11 22 33",
            "Private Type TR",
            "    N As Long",
            "End Type",
            "Public Sub Main()",
            "    Dim a(2) As Long, d() As Long, r As TR, x As Long",
            "    ReDim d(2)",
            "    Open P For Binary As #1",
            "    x = 11: Put #1, 1, x",
            "    x = 22: Put #1, , x",
            "    x = 33: Put #1, , x",
            "    Get #1, 1, a(1)",
            "    Get #1, , d(2)",
            "    Get #1, , r.N",
            "    Close #1",
            "    Debug.Print a(1) & \" \" & d(2) & \" \" & r.N",
            "End Sub");

    // a Binary-mode String is as long as what the target already holds; a fixed-length one is as long as it is declared.
    [TestMethod]
    public async Task GetReadsAsMuchIntoAStringTargetAsItHolds()
        => await AssertPrintsAsync("[ab] [cde] [fg ]",
            "Private Type TR",
            "    S As String",
            "    F As String * 3",
            "End Type",
            "Public Sub Main()",
            "    Dim s(1) As String, r As TR",
            WriteText("abcdefg "),
            "    s(1) = \"--\": r.S = \"---\"",
            "    Open P For Binary As #1",
            "    Get #1, 1, s(1)",
            "    Get #1, , r.S",
            "    Get #1, , r.F",
            "    Close #1",
            "    Debug.Print \"[\" & s(1) & \"] [\" & r.S & \"] [\" & r.F & \"]\"",
            "End Sub");

    [TestMethod]
    public async Task GetFillsARecordThatIsAnElement_AndAFixedArrayThatIsAField()
        => await AssertPrintsAsync("42 513 42 1 2",
            "Private Type TPair",
            "    A As Byte",
            "    B As Integer",
            "End Type",
            "Private Type THold",
            "    V(1 To 3) As Byte",
            "End Type",
            "Public Sub Main()",
            "    Dim rs(1 To 2) As TPair, h As THold, x As Byte, n As Integer",
            "    Open P For Binary As #1",
            "    x = 42: Put #1, 1, x",
            "    n = 513: Put #1, , n",
            "    Get #1, 1, rs(2)",
            "    Get #1, 1, h.V",
            "    Close #1",
            "    Debug.Print rs(2).A & \" \" & rs(2).B & \" \" & h.V(1) & \" \" & h.V(2) & \" \" & h.V(3)",
            "End Sub");

    // in Binary mode a resizable array is filled to its own bounds; in Random mode it is sized to the bounds the record gives.
    [TestMethod]
    public async Task GetReadsIntoAResizableArrayThatIsAField()
        => await AssertPrintsAsync("7 8 | 1 3 7 8 9",
            "Private Type THold",
            "    V() As Byte",
            "End Type",
            "Public Sub Main()",
            "    Dim b As THold, r As THold, src() As Byte",
            "    ReDim src(1 To 3): src(1) = 7: src(2) = 8: src(3) = 9",
            "    Open P For Random As #1 Len = 64",
            "    Put #1, 1, src",
            "    Get #1, 1, r.V",
            "    Close #1",
            "    Open P & \"b\" For Binary As #1",
            "    Put #1, 1, src",
            "    ReDim b.V(1 To 2)",
            "    Get #1, 1, b.V",
            "    Close #1",
            "    Debug.Print b.V(1) & \" \" & b.V(2) & \" | \" & LBound(r.V) & \" \" & UBound(r.V) & \" \" & r.V(1) & \" \" & r.V(2) & \" \" & r.V(3)",
            "End Sub");

    // Nxt is called once for each statement: MS-VBA recorded it for a Get into a Long and into a String.
    [TestMethod]
    public async Task ASubscriptOfATargetIsEvaluatedOnce()
        => await AssertPrintsAsync("1 1 1 1 | 5 5 2 5",
            "Private Type TR",
            "    N As Long",
            "End Type",
            "Private Calls As Long",
            "Private Function Nxt() As Long",
            "    Calls = Calls + 1: Nxt = Calls",
            "End Function",
            "Public Sub Main()",
            "    Dim a(4) As Long, g(4) As Long, s(4) As String, rs(4) As TR, x As Long, c As String",
            WriteText("5"),
            "    Open P For Input As #1",
            "    Input #1, a(Nxt())",
            "    Close #1",
            "    c = Calls",
            "    Open P For Binary As #1",
            "    x = 5: Put #1, 1, x",
            "    Calls = 0: Get #1, 1, g(Nxt()): c = c & \" \" & Calls",
            "    Calls = 0: s(1) = \"ab\": Get #1, 1, s(Nxt()): c = c & \" \" & Calls",
            "    Calls = 0: Get #1, 1, rs(Nxt()): c = c & \" \" & Calls",
            "    Close #1",
            "    Debug.Print c & \" | \" & a(1) & \" \" & g(1) & \" \" & Len(s(1)) & \" \" & rs(1).N",
            "End Sub");

    [TestMethod]
    public async Task ASubscriptOutOfRangeIsError9()
        => await AssertPrintsAsync("9 9 9 9 0",
            "Private Type TR",
            "    N As Long",
            "End Type",
            "Public Sub Main()",
            "    Dim a(2) As Long, s(2) As String, rs(2) As TR, x As Long, i As Long, e As String",
            WriteText("5"),
            "    On Error Resume Next",
            "    Open P For Input As #1",
            "    Input #1, i, a(9)",
            "    e = Err.Number: Err.Clear",
            "    Close #1",
            "    Open P For Binary As #1",
            "    x = 5: Put #1, 1, x",
            "    Get #1, 1, a(9)",
            "    e = e & \" \" & Err.Number: Err.Clear",
            "    Get #1, 1, s(9)",
            "    e = e & \" \" & Err.Number: Err.Clear",
            "    Get #1, 1, rs(9)",
            "    e = e & \" \" & Err.Number: Err.Clear",
            "    Close #1",
            "    Debug.Print e & \" \" & i",
            "End Sub");

    [TestMethod]
    public async Task InputReadsIntoTheResultOfTheFunctionItIsWrittenIn()
        => await AssertPrintsAsync("12",
            "Public Sub Main()",
            WriteText("12"),
            "    Debug.Print Total(P)",
            "End Sub",
            "Private Function Total(ByVal path As String) As Long",
            "    Open path For Input As #1",
            "    Input #1, Total",
            "    Close #1",
            "End Function");

    [TestMethod]
    [DataRow("Input #1, c.Field", "the public variable Field of a class", DisplayName = "Input, a public variable")]
    [DataRow("Input #1, c.Name", "the property Name", DisplayName = "Input, a property")]
    [DataRow("Get #1, 1, c.Field", "the public variable Field of a class", DisplayName = "Get, a public variable")]
    [DataRow("Get #1, 1, c.Name", "the property Name", DisplayName = "Get, a property")]
    public async Task AMemberOfAnObjectAsATarget_IsVariableRequired(string statement, string what)
    {
        var model = await ModuleWorkspace.ModelAsync(Classes, Module("Dim c As New Class1", statement));

        var error = model.CompileErrors.Single();
        Assert.AreEqual((int)VBCompileErrorId.VariableRequired, error.ErrorId);
        StringAssert.Contains(error.Verbose, $"and this is {what}");
    }

    [TestMethod]
    [DataRow("Input #1, a(1), r.N, Program.MX", DisplayName = "Input")]
    [DataRow("With r\r\nInput #1, .N\r\nEnd With", DisplayName = "Input, in a With block on a record")]
    [DataRow("Get #1, 1, a(1)\r\nGet #1, , r.N\r\nGet #1, , Program.MX", DisplayName = "Get")]
    [DataRow("With r\r\nGet #1, 1, .N\r\nEnd With", DisplayName = "Get, in a With block on a record")]
    public async Task AnElement_AFieldAndAVariableByItsModulesName_AreTargets(string statements)
        => Assert.IsEmpty((await ModuleWorkspace.ModelAsync(Classes, Module("Dim a(1 To 2) As Long, r As TRec", statements))).CompileErrors);

    // Excel 16.0.20625: an item of an object a Variant holds is read, which makes a Dictionary's missing key, and what is read from the file is dropped.
    [TestMethod]
    public async Task InputIntoAnItemOfADictionaryInAVariant_ReadsTheItemAndDropsTheField()
        => await AssertPrintsAsync("0 1 Empty; 0 1 old two; 0 2 two",
            "Public Sub Main()",
            "    Dim d As Variant, s As String, r As String",
            "    On Error Resume Next",
            "    Set d = CreateObject(\"Scripting.Dictionary\")",
            WriteText("one,two"),
            "    Open P For Input As #1",
            "    Input #1, d(\"k\")",
            "    r = Err.Number & \" \" & d.Count & \" \" & TypeName(d(\"k\"))",
            "    Close #1",
            "    d(\"k\") = \"old\"",
            "    Open P For Input As #1",
            "    Input #1, d(\"k\"), s",
            "    r = r & \"; \" & Err.Number & \" \" & d.Count & \" \" & d(\"k\") & \" \" & s",
            "    Close #1",
            "    Open P For Input As #1",
            "    s = \"-\": Input #1, d(\"new\"), s",
            "    r = r & \"; \" & Err.Number & \" \" & d.Count & \" \" & s",
            "    Close #1",
            "    Debug.Print r",
            "End Sub");

    // Excel 16.0.20625
    [TestMethod]
    public async Task InputIntoAnItemOfACollectionInAVariant_KeepsTheItemAndReadsTheNextTarget()
        => await AssertPrintsAsync("0 first two",
            "Public Sub Main()",
            "    Dim c As Variant, s As String",
            "    On Error Resume Next",
            "    Set c = New Collection: c.Add \"first\"",
            WriteText("one,two"),
            "    Open P For Input As #1",
            "    Input #1, c(1), s",
            "    Debug.Print Err.Number & \" \" & c(1) & \" \" & s",
            "    Close #1",
            "End Sub");

    // the Variant is a variable of a module, or a field of a record, in a With block too.
    [TestMethod]
    public async Task InputIntoAnItemOfADictionary_ThroughAModuleAndARecordsField()
        => await AssertPrintsAsync("0 1 1 1 Empty", [("Module1", ModuleWorkspace.StandardModule("Module1", "Public D As Variant"))],
            "Private Type TR",
            "    V As Variant",
            "End Type",
            "Public Sub Main()",
            "    Dim r As TR, w As TR",
            "    On Error Resume Next",
            "    Set Module1.D = CreateObject(\"Scripting.Dictionary\")",
            "    Set r.V = CreateObject(\"Scripting.Dictionary\")",
            "    Set w.V = CreateObject(\"Scripting.Dictionary\")",
            WriteText("1,2,3"),
            "    Open P For Input As #1",
            "    Input #1, Module1.D(\"k\"), r.V(\"k\")",
            "    With w",
            "        Input #1, .V(\"k\")",
            "    End With",
            "    Debug.Print Err.Number & \" \" & Module1.D.Count & \" \" & r.V.Count & \" \" & w.V.Count & \" \" & TypeName(w.V(\"k\"))",
            "    Close #1",
            "End Sub");

    // Excel 16.0.20625
    [TestMethod]
    public async Task LineInputIntoAnItemOfADictionary_ReadsTheLineAndStoresNothing()
        => await AssertPrintsAsync("0 1 Empty True",
            "Public Sub Main()",
            "    Dim d As Variant",
            "    On Error Resume Next",
            "    Set d = CreateObject(\"Scripting.Dictionary\")",
            WriteText("one,two"),
            "    Open P For Input As #1",
            "    Line Input #1, d(\"k\")",
            "    Debug.Print Err.Number & \" \" & d.Count & \" \" & TypeName(d(\"k\")) & \" \" & EOF(1)",
            "    Close #1",
            "End Sub");

    // Excel 16.0.20625: the two bytes read for a Variant's record describe no type.
    [TestMethod]
    public async Task GetIntoAnItemOfADictionary_OfBytesThatDescribeNoType_IsError458()
        => await AssertPrintsAsync("458 1 Empty",
            "Public Sub Main()",
            "    Dim d As Variant",
            "    On Error Resume Next",
            "    Set d = CreateObject(\"Scripting.Dictionary\")",
            WriteText("abcdefgh"),
            "    Open P For Binary As #1",
            "    Get #1, 1, d(\"k\")",
            "    Debug.Print Err.Number & \" \" & d.Count & \" \" & TypeName(d(\"k\"))",
            "    Close #1",
            "End Sub");

    [TestMethod]
    public async Task AnElementOfAVariantsArrayIsReadInto_AndALetStoresAnItem()
        => await AssertPrintsAsync("7 5",
            "Public Sub Main()",
            "    Dim v As Variant, d As Variant",
            "    Set d = CreateObject(\"Scripting.Dictionary\")",
            "    v = Array(0, 0)",
            WriteText("7"),
            "    Open P For Input As #1",
            "    Input #1, v(1)",
            "    Close #1",
            "    d(\"k\") = 5",
            "    Debug.Print v(1) & \" \" & d(\"k\")",
            "End Sub");

    // Excel 16.0.20625: MS-VBA refuses, at the variable's name, an item of a variable declared Object or as a class.
    [TestMethod]
    [DataRow("Dim d As Object", "Input #1, d(\"k\")", DisplayName = "an Object")]
    [DataRow("Dim d As New Collection", "Input #1, d(1)", DisplayName = "a Collection")]
    public async Task AnItemOfAnObjectVariableAsAnInputTarget_IsVariableRequired(string declaration, string statement)
    {
        var model = await ModuleWorkspace.ModelAsync(Classes, Module(declaration, statement));

        var error = model.CompileErrors.Single();
        Assert.AreEqual((int)VBCompileErrorId.VariableRequired, error.ErrorId);
        Assert.AreEqual("Input #1, ".Length, error.Location.Range.Start.Character);
        Assert.AreEqual("Input #1, d".Length, error.Location.Range.End.Character);
    }

    [TestMethod]
    [DataRow("Input #1, v(\"k\")", DisplayName = "an item of what a Variant holds")]
    [DataRow("Input #1, a(1)", DisplayName = "an element of an array")]
    public async Task AnItemOfAVariantAndAnElement_AreInputTargets(string statement)
        => Assert.IsEmpty((await ModuleWorkspace.ModelAsync(Classes, Module("Dim v As Variant, a(1) As Long", statement))).CompileErrors);

    // Excel 16.0.20625: the item is read before the file is, so its key is made when the read then runs past the end.
    [TestMethod]
    public async Task AnItemOfAnObject_IsReadBeforeTheFile_ByInputAndByLineInput()
        => await AssertPrintsAsync("62 1; 62 2",
            "Public Sub Main()",
            "    Dim d As Variant, s As String, r As String",
            "    On Error Resume Next",
            "    Set d = CreateObject(\"Scripting.Dictionary\")",
            WriteText("one"),
            "    Open P For Input As #1",
            "    Input #1, s",
            "    Input #1, d(\"k\")",
            "    r = Err.Number & \" \" & d.Count",
            "    Err.Clear",
            "    Close #1",
            "    Open P For Input As #1",
            "    Line Input #1, s",
            "    Line Input #1, d(\"m\")",
            "    Debug.Print r & \"; \" & Err.Number & \" \" & d.Count",
            "    Close #1",
            "End Sub");

    // Excel 16.0.20625: the error of the read of the item is the statement's, and it comes before anything is read from the file.
    [TestMethod]
    [DataRow("Set o = Nothing", "o(\"k\")", "91 -", DisplayName = "Nothing")]
    [DataRow("Set o = New Collection", "o(\"none\")", "5 -", DisplayName = "no such item")]
    public async Task AnItemThatCantBeRead_IsTheStatementsError(string set, string item, string printed)
        => await AssertPrintsAsync(printed,
            "Public Sub Main()",
            "    Dim o As Variant, s As String",
            "    On Error Resume Next",
            "    " + set,
            WriteText("one,two"),
            "    Open P For Input As #1",
            "    s = \"-\": Input #1, s, " + item,
            "    Debug.Print Err.Number & \" \" & s",
            "    Close #1",
            "End Sub");

    // Excel 16.0.20625: a record that can be read, and an item whose key is a number, are dropped with no error.
    [TestMethod]
    public async Task ANumberAsTheKeyAndAGoodRecord_AreReadAndDropped()
        => await AssertPrintsAsync("0 old 5; 0 one y",
            "Public Sub Main()",
            "    Dim d As Variant, v As Variant, s As String, r As String",
            "    On Error Resume Next",
            "    Set d = CreateObject(\"Scripting.Dictionary\")",
            "    d(\"k\") = \"old\": d(1) = \"one\"",
            "    Open P For Binary As #1",
            "    v = 7: Put #1, 1, v",
            "    Get #1, 1, d(\"k\")",
            "    r = Err.Number & \" \" & d(\"k\") & \" \" & Seek(1)",
            "    Close #1",
            WriteText("x,y"),
            "    Open P For Input As #1",
            "    Input #1, d(1), s",
            "    Debug.Print r & \"; \" & Err.Number & \" \" & d(1) & \" \" & s",
            "    Close #1",
            "End Sub");

    // Excel 16.0.20625: an item reached through an element is read and dropped as any other.
    [TestMethod]
    [Ignore("not implemented: an item of an object reached through an index is still error 13")]
    public async Task InputIntoAnItemReachedThroughAnElement_ReadsTheItemAndDropsTheField()
        => await AssertPrintsAsync("0 old two; 0 old two; 0 2 two",
            "Public Sub Main()",
            "    Dim a(1) As Variant, v As Variant, d As Object, r As String, s As String",
            "    On Error Resume Next",
            "    Set d = CreateObject(\"Scripting.Dictionary\"): d(\"k\") = \"old\"",
            "    Set a(0) = d: v = Array(d, 0)",
            WriteText("one,two"),
            "    Open P For Input As #1: s = \"-\": Input #1, a(0)(\"k\"), s: r = Err.Number & \" \" & d(\"k\") & \" \" & s: Close #1",
            "    Open P For Input As #1: s = \"-\": Input #1, v(0)(\"k\"), s: r = r & \"; \" & Err.Number & \" \" & d(\"k\") & \" \" & s: Close #1",
            "    Open P For Input As #1: s = \"-\": Input #1, v(0)(\"n\"), s: r = r & \"; \" & Err.Number & \" \" & d.Count & \" \" & s: Close #1",
            "    Debug.Print r",
            "End Sub");

    private static readonly (string, string)[] Classes =
    [
        ("Class1", ModuleWorkspace.ClassModule("Class1",
            "Public Field As Long",
            "Private mName As Long",
            "Public Property Get Name() As Long", "    Name = mName", "End Property",
            "Public Property Let Name(ByVal Value As Long)", "    mName = Value", "End Property")),
    ];

    private static string Module(params string[] body)
        => ModuleWorkspace.StandardModule("Program",
            ["Private Type TRec", "    N As Long", "End Type", "Public MX As Long", "Public Sub Main()", .. body, "End Sub"]);

    // the lines of a procedure that write text to the file the program reads.
    private static string WriteText(string text)
        => $"    Open P For Output As #1: Print #1, \"{text.Replace("\"", "\"\"")}\": Close #1";

    private static Task AssertPrintsAsync(string expected, params string[] program)
        => AssertPrintsAsync(expected, [], program);

    // the program run in both engines, the name of the file it reads being the constant P: what each prints, or how it ends, is in the message of a failure.
    private static async Task AssertPrintsAsync(string expected, (string Name, string Source)[] modules,
        params string[] program)
    {
        var source = Program(["Private Const P As String = \"read-target.dat\"", .. program]);
        var interpreted = await RunAsync(source, VBExecutionEngine.Interpreter, modules);
        CompiledExecutionTests.RequirePayloads();
        var compiled = await RunAsync(source, VBExecutionEngine.Compiled, modules);

        var message = $"interpreter: {interpreted}; compiled: {compiled}";
        StringAssert.Contains(interpreted, $"Completed | {expected} |", message);
        StringAssert.Contains(compiled, $"Completed | {expected} |", message);
    }

    private static async Task<string> RunAsync(string program, VBExecutionEngine engine,
        (string Name, string Source)[] modules)
    {
        var observed = string.Empty;
        using var running = CompiledExecution.Running(engine);
        // the programs' files are in memory, in a directory of its own that is the session's current one.
        var disk = new MockFileSystem(new Dictionary<string, MockFileData>(), OperatingSystem.IsWindows() ? @"C:\" : "/");
        await ModuleWorkspace.InspectAsync([], program, (_, run, _) =>
        {
            observed = Observed(run);
            return Task.CompletedTask;
        }, engine: engine, modules: modules, sessionFileSystem: disk);
        return observed;
    }
}
