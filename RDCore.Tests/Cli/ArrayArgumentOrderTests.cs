using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>RD-VBAL §6.1.2.13</strong>: where an argument of the <c>Array</c> keyword is read when a later one calls a procedure that changes it. The array
/// holds copies.
/// </summary>
/// <remarks>Each outcome is what Excel printed for the same code (64-bit), unless the test says otherwise.</remarks>
[TestClass]
[TestCategory("MS-VBAL 6.1.2.13 Hidden Module")]
public sealed class ArrayArgumentOrderTests
{
    private const string Declarations = "Private Type TRec ;; F As Long ;; End Type ;; Private G As Long ;; Private Calls As Long"
        + " ;; Private Type TList ;; L(1 To 3) As Long ;; End Type ;; Private Trail As String";

    private const string Procedures = "Private Function ChangeS(ByRef v As String) As String ;; v = \"two\" ;; ChangeS = \"zzz\" ;; End Function"
        + " ;; Private Function ChangeN(ByRef v As Long) As Long ;; v = 2 ;; ChangeN = 9 ;; End Function"
        + " ;; Private Function ChangeV(ByRef v As Variant) As String ;; v = \"two\" ;; ChangeV = \"zzz\" ;; End Function"
        + " ;; Private Function ChangeG() As Long ;; G = 2 ;; ChangeG = 9 ;; End Function"
        + " ;; Private Function ChangeA(ByRef v() As Long) As Long ;; v(0) = 2 ;; ChangeA = 9 ;; End Function"
        + " ;; Private Function Swap(ByRef c As Collection) As Long ;; Set c = New Collection ;; c.Add 1 ;; c.Add 2 ;; Swap = 9 ;; End Function"
        + " ;; Private Function SwapO(ByRef c As Object) As Long ;; Set c = New Collection ;; c.Add 1 ;; c.Add 2 ;; SwapO = 9 ;; End Function"
        + " ;; Private Function PickS(ByRef s As String) As String ;; Dim w As Variant ;; w = Array(s, ChangeS(s)) ;; PickS = w(0) & w(1) ;; End Function"
        + " ;; Private Function Fails(ByRef v As Long) As Long ;; Err.Raise 5 ;; End Function"
        + " ;; Private Function NextIndex() As Long ;; Calls = Calls + 1 ;; Trail = Trail & \" N\" ;; NextIndex = 1 ;; End Function"
        + " ;; Private Function First() As Long ;; Trail = Trail & \" F\" ;; First = 1 ;; End Function"
        + " ;; Private Function MakeRec() As TList ;; Trail = Trail & \" R\" ;; MakeRec.L(1) = 7 ;; End Function";

    private static async Task<string> RunAsync(VBExecutionEngine engine, string body, string options = "Option Explicit")
    {
        var program = string.Join("\r\n",
            "Attribute VB_Name = \"Program\"",
            options,
            string.Join("\r\n", Declarations.Split(" ;; ")),
            string.Join("\r\n", Procedures.Split(" ;; ")),
            "Public Sub Main()",
            "    Dim w As Variant",
            "    " + string.Join("\r\n    ", body.Split(" ;; ")),
            "End Sub",
            string.Empty);

        return string.Join("|", await ModuleWorkspace.RunAsync([], program, engine));
    }

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, "Dim s As String ;; s = \"one\" ;; w = Array(s, ChangeS(s))", "[two][zzz] String, then two")]
    [DataRow(VBExecutionEngine.Compiled, "Dim s As String ;; s = \"one\" ;; w = Array(s, ChangeS(s))", "[two][zzz] String, then two")]
    [DataRow(VBExecutionEngine.Interpreter, "Dim s As Long ;; s = 1 ;; w = Array(s, ChangeN(s))", "[2][9] Long, then 2")]
    [DataRow(VBExecutionEngine.Compiled, "Dim s As Long ;; s = 1 ;; w = Array(s, ChangeN(s))", "[2][9] Long, then 2")]
    [DataRow(VBExecutionEngine.Interpreter, "Dim s As Variant ;; s = \"one\" ;; w = Array(s, ChangeV(s))", "[two][zzz] String, then two")]
    [DataRow(VBExecutionEngine.Compiled, "Dim s As Variant ;; s = \"one\" ;; w = Array(s, ChangeV(s))", "[two][zzz] String, then two")]
    public async Task AVariable_BeforeACallThatChangesIt_IsWhatTheCallLeft(VBExecutionEngine engine, string body, string expected)
        => Assert.AreEqual(expected, await RunAsync(engine, body + " ;; Debug.Print \"[\" & w(0) & \"][\" & w(1) & \"] \" & TypeName(w(0)) & \", then \" & s"));

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AStringParameter_BeforeACallThatChangesIt_IsWhatTheCallLeft(VBExecutionEngine engine)
        => Assert.AreEqual("twozzz, then two", await RunAsync(engine, "Dim o As String ;; o = \"one\" ;; Debug.Print PickS(o) & \", then \" & o"));

    [TestMethod]
    [DataRow("Dim n As Long ;; n = 1 ;; w = Array((n), ChangeN(n)) ;; Debug.Print w(0)", "1", DisplayName = "a variable in parentheses")]
    [DataRow("Dim n As Long ;; n = 1 ;; w = Array(n + 0, ChangeN(n)) ;; Debug.Print w(0)", "1", DisplayName = "an expression")]
    [DataRow("Dim a(1 To 3) As Long ;; Dim i As Long ;; a(1) = 10 ;; i = 1 ;; w = Array(a(i), ChangeN(i)) ;; Debug.Print w(0) & \" \" & w(1)", "10 9",
        DisplayName = "an element, its index read at its place")]
    [DataRow("Dim a(1 To 1) As Long ;; a(1) = 1 ;; w = Array(a(1), ChangeN(a(1))) ;; Debug.Print w(0)", "2", DisplayName = "an element of an array")]
    [DataRow("Dim t As TRec ;; t.F = 1 ;; w = Array(t.F, ChangeN(t.F)) ;; Debug.Print w(0)", "2", DisplayName = "a field of a record")]
    [DataRow("G = 1 ;; w = Array(G, ChangeG()) ;; Debug.Print w(0)", "2", DisplayName = "a module variable")]
    [DataRow("Dim a() As Long ;; ReDim a(0 To 1) ;; a(0) = 1 ;; w = Array(a, ChangeA(a)) ;; a(0) = 5 ;; Debug.Print w(0)(0)", "2",
        DisplayName = "a whole array, copied once read")]
    [DataRow("Dim o As Object ;; Set o = New Collection ;; w = Array(o, SwapO(o)) ;; Debug.Print w(0).Count", "2", DisplayName = "a variable declared As Object")]
    public async Task EachArgument_IsReadWhereExcelReadsIt(string body, string expected)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            Assert.AreEqual(expected, await RunAsync(engine, body), engine.ToString());
        }
    }

    // the element is Excel's; the variable is not: Excel puts the old value back in it, and RD-VBA keeps what the call did (RD-VBAL §5.3.1.5).
    [TestMethod]
    [DataRow("Dim f As String * 3 ;; f = \"one\" ;; w = Array(f, ChangeS(f)) ;; Debug.Print w(0) & \" \" & f", "one two", DisplayName = "a fixed-length String")]
    [DataRow("Dim c As Collection ;; Set c = New Collection ;; w = Array(c, Swap(c)) ;; Debug.Print w(0).Count & \" \" & c.Count & \" \" & (w(0) Is c)",
        "0 2 False", DisplayName = "an object variable")]
    public async Task AVariableReadWhereItIsWritten_KeepsWhatTheLaterCallDidToIt(string body, string expected)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            Assert.AreEqual(expected, await RunAsync(engine, body), engine.ToString());
        }
    }

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task APublicVariableOfItsOwnClass_IsReadLate_AndNamedThroughMeAtItsPlace(VBExecutionEngine engine)
    {
        var box = ModuleWorkspace.ClassModule("Box", "Option Explicit", "Public X As Long",
            "Private Function ChangeX() As Long", "    X = 2", "End Function",
            "Public Function Own() As String", "    Dim w As Variant", "    X = 1", "    w = Array(Me.X, ChangeX())", "    Own = w(0)",
            "    X = 1", "    w = Array(X, ChangeX())", "    Own = Own & \" \" & w(0)", "End Function");

        var printed = await ModuleWorkspace.RunAsync([("Box", box)],
            "Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\n    Dim b As Box\r\n    Set b = New Box\r\n    Debug.Print b.Own()\r\nEnd Sub\r\n", engine);

        Assert.AreEqual("1 2", string.Join("|", printed));
    }

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task TheElementsStartAtTheOptionBase_WhenOneIsReadLate(VBExecutionEngine engine)
        => Assert.AreEqual("1 2 9", await RunAsync(engine,
            "Dim s As Long ;; s = 1 ;; w = Array(s, ChangeN(s)) ;; Debug.Print LBound(w) & \" \" & w(1) & \" \" & w(2)", "Option Explicit\r\nOption Base 1"));

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task TheArray_HoldsCopies_OfWhatIsReadLate(VBExecutionEngine engine)
        => Assert.AreEqual("two|x", await RunAsync(engine,
            "Dim s As String ;; s = \"one\" ;; w = Array(s, ChangeS(s)) ;; s = \"x\" ;; Debug.Print w(0) ;; w(0) = \"y\" ;; Debug.Print s"));

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task VBAArray_ReadsAVariableAfterALaterCall(VBExecutionEngine engine)
        => Assert.AreEqual("two zzz", await RunAsync(engine,
            "Dim s As String ;; s = \"one\" ;; w = VBA.Array(s, ChangeS(s)) ;; Debug.Print w(0) & \" \" & w(1)"));

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AnErrorInALaterElement_LeavesTheTargetAsItWas(VBExecutionEngine engine)
        => Assert.AreEqual("5 5", await RunAsync(engine,
            "Dim s As Long ;; w = 5 ;; On Error Resume Next ;; w = Array(s, Fails(s)) ;; Debug.Print w & \" \" & Err.Number"));

    // a fixed-length String element is tried as a variable and read at its place: its subscript is not evaluated a second time.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, "Dim a(1 To 1) As Long")]
    [DataRow(VBExecutionEngine.Compiled, "Dim a(1 To 1) As Long")]
    [DataRow(VBExecutionEngine.Interpreter, "Dim a(1 To 1) As String * 3")]
    [DataRow(VBExecutionEngine.Compiled, "Dim a(1 To 1) As String * 3")]
    public async Task ASubscript_BeforeALaterCall_IsEvaluatedOnce(VBExecutionEngine engine, string declaration)
        => Assert.AreEqual("1", await RunAsync(engine,
            declaration + " ;; Dim s As Long ;; w = Array(a(NextIndex()), ChangeN(s)) ;; Debug.Print Calls"));

    // the calls among an element's subscripts come first, then those that reach the array, once each (observed in Excel for such an element given ByRef).
    [TestMethod]
    [DataRow("w = Array(MakeRec().L(NextIndex()), ChangeG()) ;; Debug.Print w(0) & Trail", "7 N R", DisplayName = "of a record a function returns")]
    [DataRow("Dim r(1 To 2) As TList ;; r(1).L(1) = 7 ;; w = Array(r(First).L(NextIndex), ChangeG()) ;; Debug.Print w(0) & Trail", "7 N F",
        DisplayName = "of a record in an array")]
    public async Task AnElement_BeforeALaterCall_CallsForItsSubscriptsThenItsArray(string body, string expected)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            Assert.AreEqual(expected, await RunAsync(engine, body), engine.ToString());
        }
    }

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AVariable_BeforeANewObject_IsWhatItsClassInitializeLeft(VBExecutionEngine engine)
    {
        var thing = ModuleWorkspace.ClassModule("Thing", "Option Explicit", "Private Sub Class_Initialize()", "    G = 2", "End Sub");
        var program = string.Join("\r\n",
            "Attribute VB_Name = \"Program\"", "Option Explicit", "Public G As Long",
            "Public Sub Main()", "    Dim w As Variant", "    G = 1", "    w = Array(G, New Thing)", "    Debug.Print w(0) & \",\" & G", "End Sub", string.Empty);

        Assert.AreEqual("2,2", string.Join("|", await ModuleWorkspace.RunAsync([("Thing", thing)], program, engine)));
    }

    // the array holds the object a call replaces after it was read, and lets go of it with the array: Class_Terminate runs then, and once.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, "Set x = New Thing", "a t7 end t0")]
    [DataRow(VBExecutionEngine.Compiled, "Set x = New Thing", "a t7 end t0")]
    [DataRow(VBExecutionEngine.Interpreter, "Set x = Nothing", "a t7 end")]
    [DataRow(VBExecutionEngine.Compiled, "Set x = Nothing", "a t7 end")]
    public async Task AnObjectTheLaterCallReplaces_IsLetGoOfWithTheArray(VBExecutionEngine engine, string replace, string expected)
    {
        var thing = ModuleWorkspace.ClassModule("Thing", "Option Explicit", "Public N As Long",
            "Private Sub Class_Terminate()", "    Trail = Trail & \"t\" & N & \" \"", "End Sub");
        var program = string.Join("\r\n",
            "Attribute VB_Name = \"Program\"", "Option Explicit", "Public Trail As String",
            "Private Function Replace1(ByRef x As Thing) As Long", "    " + replace, "End Function",
            "Private Sub Body()", "    Dim w As Variant, x As Thing", "    Set x = New Thing", "    x.N = 7", "    w = Array(x, Replace1(x))",
            "    Trail = Trail & \"a \"", "    w = Empty", "    Trail = Trail & \"end \"", "End Sub",
            "Public Sub Main()", "    Body", "    Debug.Print Trail", "End Sub", string.Empty);

        Assert.AreEqual(expected, string.Join("|", await ModuleWorkspace.RunAsync([("Thing", thing)], program, engine)));
    }
}
