using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §5.5.1.2.7</strong> An array of an <c>Enum</c> and a <c>Long()</c> are let-assigned to each other, and so are the arrays of two <c>Enum</c>s,
/// as MS-VBA assigns them; an array parameter given one follows <strong>§5.3.1.11</strong>, a <c>Property Let</c>'s too (recorded in Excel).
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.5.1.2.7 Let-coercion to and from non-Byte arrays")]
public sealed class EnumArrayLetTests
{
    private static string Program(string body) => StandardModule("Program",
        ["Public Enum E", "    eA = 1", "    eB = 2", "End Enum", "Public Enum F", "    fA = 1", "End Enum",
         "Private Function Make() As E()", "    Dim r() As E", "    ReDim r(1)", "    r(0) = 7", "    Make = r", "End Function",
         "Public Sub Main()", .. body.Split(";;"), "End Sub"]);

    [TestMethod]
    [DataRow("Dim a() As E, b() As Long ;; ReDim a(1) ;; a(0) = 7 ;; b = a ;; Debug.Print b(0) ;; b(0) = 3 ;; Debug.Print a(0)", "7 7",
        DisplayName = "an Enum() to a Long(), a copy")]
    [DataRow("Dim a() As Long, b() As E ;; ReDim a(1) ;; a(0) = 7 ;; b = a ;; Debug.Print b(0)", "7", DisplayName = "a Long() to an Enum()")]
    [DataRow("Dim a() As E, b() As F ;; ReDim a(1) ;; a(0) = 7 ;; b = a ;; Debug.Print b(0)", "7", DisplayName = "an Enum() to another Enum()")]
    [DataRow("Dim a() As E, b() As Long, v As Variant ;; ReDim a(1) ;; a(0) = 7 ;; v = a ;; b = v ;; Debug.Print b(0)", "7",
        DisplayName = "a Variant holding an Enum() to a Long()")]
    [DataRow("Dim b() As Long, c() As E, v As Variant ;; ReDim b(1) ;; b(0) = 7 ;; v = b ;; c = v ;; Debug.Print c(0)", "7",
        DisplayName = "a Variant holding a Long() to an Enum()")]
    [DataRow("Dim b() As Long ;; b = Make() ;; Debug.Print b(0)", "7", DisplayName = "a function's Enum() to a Long()")]
    // MS-VBA 16.0.20625: 7.
    [DataRow("Dim a() As E, b() As F, v As Variant ;; ReDim a(1) ;; a(0) = 7 ;; v = a ;; b = v ;; Debug.Print b(0)", "7",
        DisplayName = "a Variant holding an Enum() to another Enum()")]
    public async Task AnArrayOfAnEnumOrLong_LetToAnother_IsCopied(string body, string expected)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var printed = await RunAsync([], Program(body), engine);

            Assert.AreEqual(expected, string.Join(" ", printed), engine.ToString());
        }
    }

    [TestMethod]
    public async Task AnEnumArray_GivenLateBoundToAByRefLongArray_IsTheArrayItself()
    {
        var filler = ClassModule("Filler", "Public Sub Fill(ByRef v() As Long)", "    v(0) = 9", "End Sub");
        var program = Program("Dim a() As E, o As Object ;; ReDim a(1) ;; a(0) = 7 ;; Set o = New Filler ;; o.Fill a ;; Debug.Print a(0)");

        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var printed = await RunAsync([("Filler", filler)], program, engine);

            Assert.AreEqual("9", string.Join(" ", printed), engine.ToString());
        }
    }

    // MS-VBA 16.0.20625: 9, late bound to a Long() and early bound to another Enum's array.
    [TestMethod]
    [DataRow("Dim o As Object ;; Set o = New Filler ;; o.Fill x.A", DisplayName = "late bound, to a Long()")]
    [DataRow("Fill x.A", DisplayName = "early bound, to another Enum()")]
    public async Task ARecordsEnumArrayField_GivenToAByRefArray_IsTheFieldItself(string call)
    {
        var filler = ClassModule("Filler", "Public Sub Fill(ByRef v() As Long)", "    v(0) = 9", "End Sub");
        var program = StandardModule("Program",
            ["Private Enum E", "    eA = 1", "End Enum", "Private Enum F", "    fA = 1", "End Enum", "Private Type R", "    A() As E", "End Type",
             "Private Sub Fill(ByRef v() As F)", "    v(0) = 9", "End Sub",
             "Public Sub Main()", "    Dim x As R", "    ReDim x.A(1)", "    x.A(0) = 7", .. call.Split(";;"), "    Debug.Print x.A(0)", "End Sub"]);

        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var printed = await RunAsync([("Filler", filler)], program, engine);

            Assert.AreEqual("9", string.Join(" ", printed), engine.ToString());
        }
    }

    // MS-VBA 16.0.20625: "Type mismatch: array or user-defined type expected", on the Enum array and on an Integer().
    [TestMethod]
    [DataRow("MoveNone b, a, 0", DisplayName = "a variable")]
    [DataRow("MoveNone b, x.A, 0", DisplayName = "a record's field")]
    public async Task AnEnumArray_GivenToADeclaresLongArray_IsACompileError(string call)
        => StringAssert.Contains(
            string.Join(" | ", await LoadErrorsAsync([], StandardModule("Program",
                "Private Enum E", "    eA = 1", "End Enum", "Private Type R", "    A() As E", "End Type",
                "Private Declare PtrSafe Sub MoveNone Lib \"kernel32\" Alias \"RtlMoveMemory\" (v() As Long, w() As Long, ByVal n As LongPtr)",
                "Public Sub Main()", "    Dim a() As E, b() As Long, x As R", "    " + call, "End Sub"))),
            "Type mismatch: array or user-defined type expected");

    // MS-VBA 16.0.20625: compiled, no error, and the callee reads the 7 and writes 8.
    [TestMethod]
    public async Task AnEnumArrayField_OfAFunctionsRecord_GivenToAnotherEnumsArray_IsGivenItsElements()
    {
        var program = StandardModule("Program",
            "Private Got As Long", "Private Enum E", "    eA = 1", "End Enum", "Private Enum F", "    fA = 1", "End Enum",
            "Private Type R", "    A() As E", "End Type",
            "Private Function GetRec() As R", "    Dim x As R", "    ReDim x.A(1)", "    x.A(0) = 7", "    GetRec = x", "End Function",
            "Private Sub Fill(ByRef v() As F)", "    v(0) = v(0) + 1", "    Got = v(0)", "End Sub",
            "Public Sub Main()", "    Fill GetRec().A", "    Debug.Print Got", "End Sub");

        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var printed = await RunAsync([], program, engine);

            Assert.AreEqual("8", string.Join(" ", printed), engine.ToString());
        }
    }

    [TestMethod]
    public async Task AnEnumArray_GivenToAPropertyLetOfALongArray_IsACompileError()
        => StringAssert.Contains(
            string.Join(" | ", await LoadErrorsAsync([], StandardModule("Program",
                "Public Enum E", "    eA = 1", "End Enum",
                "Private Property Let Take(ByRef v() As Long)", "End Property",
                "Public Sub Main()", "    Dim a() As E", "    Take = a", "End Sub"))),
            "Type mismatch: array or user-defined type expected");

    // MS-VBA 16.0.20625: the callee reads the 7 and writes 8. A function's result and a Property Let's value are copies, so the caller's array keeps its 7.
    [TestMethod]
    [DataRow("Takes Make() ;; Debug.Print Got", "8", DisplayName = "a function's result")]
    [DataRow("Dim a() As E ;; ReDim a(1) ;; a(0) = 7 ;; Take = a ;; Debug.Print Got; a(0)", "8  7", DisplayName = "a Property Let's value")]
    public async Task AnEnumArray_GivenToAParameterOfAnotherEnumsArray_IsGivenItsElements(string body, string expected)
    {
        var program = StandardModule("Program",
            ["Private Got As Long", "Private Enum E", "    eA = 1", "End Enum", "Private Enum F", "    fA = 1", "End Enum",
             "Private Function Make() As E()", "    Dim r() As E", "    ReDim r(1)", "    r(0) = 7", "    Make = r", "End Function",
             "Private Sub Takes(ByRef v() As F)", "    v(0) = v(0) + 1", "    Got = v(0)", "End Sub",
             "Private Property Let Take(ByRef v() As F)", "    v(0) = v(0) + 1", "    Got = v(0)", "End Property",
             "Public Sub Main()", .. body.Split(";;"), "End Sub"]);

        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var printed = await RunAsync([], program, engine);

            Assert.AreEqual(expected, string.Join(" ", printed).Trim(), engine.ToString());
        }
    }

    // MS-VBA 16.0.20625: 8, then 6.
    [TestMethod]
    public async Task AFunctionsEnumArray_AndItsRecordsField_GivenLateBoundToALongArray_AreGivenTheirElements()
    {
        var filler = ClassModule("Filler", "Public Got As Long", "Public Sub Fill(ByRef v() As Long)", "    v(0) = v(0) + 1", "    Got = v(0)", "End Sub");
        var program = StandardModule("Program",
            "Private Enum E", "    eA = 1", "End Enum", "Private Type R", "    A() As E", "End Type",
            "Private Function Make() As E()", "    Dim r() As E", "    ReDim r(1)", "    r(0) = 7", "    Make = r", "End Function",
            "Private Function GetRec() As R", "    Dim x As R", "    ReDim x.A(1)", "    x.A(0) = 5", "    GetRec = x", "End Function",
            "Public Sub Main()", "    Dim o As Object, h As New Filler", "    Set o = h", "    o.Fill Make()", "    Debug.Print h.Got",
            "    o.Fill GetRec().A", "    Debug.Print h.Got", "End Sub");

        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var printed = await RunAsync([("Filler", filler)], program, engine);

            Assert.AreEqual("8 6", string.Join(" ", printed), engine.ToString());
        }
    }

    // MS-VBA 16.0.20625: 9.
    [TestMethod]
    public async Task AnotherModulesEnumArray_GivenToAnotherEnumsArray_IsTheArrayItself()
    {
        var sizes = StandardModule("M1", "Public Enum E", "    eA = 1", "End Enum", "Public A() As E",
            "Public Sub Size()", "    ReDim A(1)", "    A(0) = 7", "End Sub");
        var program = StandardModule("Program",
            "Private Enum F", "    fA = 1", "End Enum", "Private Sub Fill(ByRef v() As F)", "    v(0) = 9", "End Sub",
            "Public Sub Main()", "    M1.Size", "    Fill M1.A", "    Debug.Print M1.A(0)", "End Sub");

        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var printed = await RunAsync([], [("M1", sizes)], program, engine);

            Assert.AreEqual("9", string.Join(" ", printed), engine.ToString());
        }
    }

    // MS-VBA 16.0.20625: 9.
    [TestMethod]
    public async Task ALongArray_GivenLateBoundToAnEnumsArray_IsTheArrayItself()
    {
        var filler = ClassModule("Filler", "Public Enum G", "    gA = 1", "End Enum", "Public Sub Fill(ByRef v() As G)", "    v(0) = 9", "End Sub");
        var program = Program("Dim a() As Long, o As Object ;; ReDim a(1) ;; a(0) = 7 ;; Set o = New Filler ;; o.Fill a ;; Debug.Print a(0)");

        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var printed = await RunAsync([("Filler", filler)], program, engine);

            Assert.AreEqual("9", string.Join(" ", printed), engine.ToString());
        }
    }

    // MS-VBA 16.0.20625: 13.
    [TestMethod]
    [DataRow("G", DisplayName = "to another Enum()")]
    [DataRow("Long", DisplayName = "to a Long()")]
    public async Task AVariantHoldingAnEnumArray_GivenLateBoundToAnArray_IsATypeMismatch(string elementType)
    {
        var filler = ClassModule("Filler", "Public Enum G", "    gA = 1", "End Enum", $"Public Sub Fill(ByRef v() As {elementType})", "End Sub");
        var program = Program("Dim a() As E, v As Variant, o As Object ;; ReDim a(1) ;; v = a ;; Set o = New Filler ;; "
            + "On Error Resume Next ;; o.Fill v ;; Debug.Print Err.Number");

        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var printed = await RunAsync([("Filler", filler)], program, engine);

            Assert.AreEqual("13", string.Join(" ", printed), engine.ToString());
        }
    }

    // the Enum's module and the caller's are sent again, so the caller holds another type object of the one Enum than the parameter's module does.
    [TestMethod]
    public async Task AnEnumArray_GivenToItsOwnEnumsArray_AfterTheEnumIsReadAgain_IsAccepted()
    {
        var kinds = StandardModule("Kinds", "Public Enum E", "    eA = 1", "End Enum");
        var taker = StandardModule("Taker", "Public Sub Takes(ByRef v() As E)", "End Sub");
        var program = StandardModule("Program", "Private Function Make() As E()", "End Function", "Public Sub Main()", "    Takes Make()", "End Sub");

        await InspectWithModulesAsync([("Kinds", kinds), ("Taker", taker)], program, async (provider, first, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Completed, first.Outcome, first.ErrorMessage);

            var errors = await ReloadOnlyAsync(provider, ["Kinds", "Program"],
                ("Kinds", ModuleType.StdModule, kinds), ("Taker", ModuleType.StdModule, taker), ("Program", ModuleType.StdModule, program));

            Assert.IsEmpty(errors, string.Join(" | ", errors));
        });
    }

    // MS-VBA 16.0.20625: "Type mismatch: array or user-defined type expected", on the Enum array and on an Integer().
    [TestMethod]
    [DataRow("K", true, DisplayName = "an Enum()")]
    [DataRow("Integer", true, DisplayName = "an Integer()")]
    [DataRow("Long", false, DisplayName = "a Long()")]
    public async Task AnArray_GivenByRaiseEventToALongArray_IsRefusedForAnotherElementType(string elementType, bool isRefused)
    {
        var source = ClassModule("Src", "Public Event Fired(v() As Long)", "Private Enum K", "    kA = 1", "End Enum",
            "Public Sub Go()", $"    Dim v() As {elementType}", "    RaiseEvent Fired(v)", "End Sub");

        var errors = await LoadErrorsAsync([("Src", source)], Program(""));

        if (isRefused)
        {
            StringAssert.Contains(string.Join(" | ", errors), "Type mismatch: array or user-defined type expected");
        }
        else
        {
            Assert.IsEmpty(errors, string.Join(" | ", errors));
        }
    }

    [TestMethod]
    public async Task AnArrayOfAnEnum_LetToAnIntegerArray_IsATypeMismatch()
        => StringAssert.Contains(
            string.Join(" | ", await LoadErrorsAsync([], Program("Dim a(1) As E, b() As Integer ;; b = a"))),
            "Type mismatch");
}
