using RDCore.Runtime.Compiled;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Cli;

/// <summary>
/// What a function returns is put where a Let assigns it by compiled code, as the value of an operation is: in an element of an array, a field of a record,
/// a property or a public variable of an object (<strong>RD-VBAL §5.4.3.8</strong>, Order of evaluation: the value first, then the target). Each row is a
/// procedure of one program, which either engine runs alike: the call is made once, and the interpreter is given none of the statements in the rows
/// that raise no error.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.4.3.8 Let Statement")]
public sealed class CompiledReturnedInPlaceTests
{
    private const string Module = """
        Option Explicit
        Private Type TInner
            Qty As Long
        End Type
        Private Type TItem
            Qty As Long
            Price As Double
            Small As Integer
            Name As String
            V As Variant
            In1 As TInner
            Cells(1 To 3) As Long
        End Type
        Private Type THeld
            O As Thing
        End Type
        Public Calls As Long
        Public mA() As Long
        Public mO As Thing
        Private mR As TItem
        Private Function L(ByVal n As Long) As Long
            Calls = Calls + 1
            L = n * 2
        End Function
        Private Function D(ByVal n As Long) As Double
            Calls = Calls + 1
            D = n + 0.5
        End Function
        Private Function S(ByVal n As Long) As String
            Calls = Calls + 1
            S = "s" & n
        End Function
        Private Function V(ByVal n As Long) As Variant
            Calls = Calls + 1
            V = n * 3
        End Function
        Private Function VS(ByVal text As String) As Variant
            Calls = Calls + 1
            VS = text
        End Function
        Private Function C(ByVal n As Long) As Currency
            Calls = Calls + 1
            C = n + 0.5
        End Function
        Private Function Seven() As Long
            Calls = Calls + 1
            Seven = 7
        End Function
        Private Function Big() As Double
            Calls = Calls + 1
            Big = 10000000000#
        End Function
        Private Function Fails() As Long
            Calls = Calls + 1
            Err.Raise 1234
        End Function
        Private Function FailsS() As String
            Calls = Calls + 1
            Err.Raise 1234
        End Function
        Private Function NextL(ByRef i As Long) As Long
            i = i + 1
            NextL = 7
        End Function
        Private Function NextD(ByRef i As Long) As Double
            i = i + 1
            NextD = 7.5
        End Function
        Private Function NextS(ByRef i As Long) As String
            i = i + 1
            NextS = "n"
        End Function
        Private Function NextV(ByRef i As Long) As Variant
            i = i + 1
            NextV = 8
        End Function
        Private Function Resized() As Long
            Calls = Calls + 1
            ReDim mA(0 To 1)
            Resized = 9
        End Function
        Private Function Erased() As Long
            Calls = Calls + 1
            Erase mA
            Erased = 9
        End Function
        Private Function Replaced() As Long
            Calls = Calls + 1
            Set mO = New Thing
            Replaced = 9
        End Function
        Private Function ReplacedS() As String
            Calls = Calls + 1
            Set mO = New Thing
            ReplacedS = "r"
        End Function
        Private Function Cleared() As Long
            Calls = Calls + 1
            Set mO = Nothing
            Cleared = 9
        End Function
        Private Function Mine() As Long
            Calls = Calls + 1
            mR.Qty = 100
            Mine = mR.Qty + 1
        End Function
        """;

    private static readonly (string Name, string Source)[] Classes =
    [
        ("IThing", ModuleWorkspace.ClassModule("IThing", "Option Explicit", "Public Property Get Qty() As Long", "End Property",
            "Public Property Let Qty(ByVal v As Long)", "End Property")),
        ("Thing", ModuleWorkspace.ClassModule("Thing", "Option Explicit", "Implements IThing",
            "Private mQty As Long, mPrice As Double, mLabel As String, mAny As Variant",
            "Public N As Long",
            "Public Title As String",
            "Public Property Get Qty() As Long", "    Qty = mQty", "End Property",
            "Public Property Let Qty(ByVal v As Long)", "    mQty = v", "End Property",
            "Public Property Get Price() As Double", "    Price = mPrice", "End Property",
            "Public Property Let Price(v As Double)", "    mPrice = v", "End Property",
            "Public Property Get Label() As String", "    Label = mLabel", "End Property",
            "Public Property Let Label(v As String)", "    mLabel = v", "End Property",
            "Public Property Get Any1() As Variant", "    Any1 = mAny", "End Property",
            "Public Property Let Any1(ByVal v As Variant)", "    mAny = v", "End Property",
            "Public Property Let Bad(ByVal v As Long)", "    Err.Raise 4321", "End Property",
            "Private Property Get IThing_Qty() As Long", "    IThing_Qty = mQty", "End Property",
            "Private Property Let IThing_Qty(ByVal v As Long)", "    mQty = v + 1000", "End Property",
            "Private Function Twice(ByVal x As Long) As Long", "    Calls = Calls + 1", "    Twice = x * 2", "End Function",
            "Private Function Text(ByVal x As Long) As String", "    Calls = Calls + 1", "    Text = \"t\" & x", "End Function",
            "Public Sub OfMe()", "    Me.Qty = Twice(4)", "    Me.Label = Text(4)", "    Me.N = Twice(5)", "End Sub",
            "Public Sub OfItself()", "    Qty = Twice(6)", "    Label = Text(6)", "    N = Twice(7)", "    Title = Text(7)", "End Sub")),
    ];

    // what each procedure of a row starts with: i is 2, and the objects of O, mO and Os are there.
    private static readonly string[] Locals =
    [
        "    Dim i As Long, La(0 To 5) As Long, Da(0 To 5) As Double, Sa(0 To 5) As String, Va(0 To 5) As Variant, Ga(1 To 3, 1 To 3) As Long",
        "    Dim Ba(0 To 5) As Byte, Bo(0 To 5) As Boolean, Ca(0 To 5) As Currency",
        "    Dim R As TItem, Rs(0 To 5) As TItem, Hs As THeld, O As Thing, Os(0 To 5) As Thing, X As IThing, None As Thing, H As Variant",
    ];

    private static readonly string[] Start = ["    i = 2 : Calls = 0", "    ReDim mA(0 To 5)",
        "    Set O = New Thing : Set mO = O : Set X = O : Set Hs.O = O", "    Set Os(2) = O : Set Os(3) = New Thing"];

    private static string Program((string Statements, string Printed, string Expected)[] rows, string? handling) => string.Join("\r\n",
    [
        .. Module.ReplaceLineEndings("\n").Split('\n'),
        .. rows.SelectMany((row, at) => new[] { $"Private Sub T{at}()" }.Concat(Locals).Concat(Start).Concat(handling is null ? [] : [handling])
            .Concat(row.Statements.Split(" : ").Select(static line => "    " + line)).Append($"    Show {row.Printed}").Append("End Sub")),
        "Private Sub Show(ParamArray values() As Variant)", "    Dim each1 As Variant, line As String", "    For Each each1 In values", "        line = line & each1 & \"|\"", "    Next",
        "    Debug.Print line", "End Sub",
        "Public Sub Main()", .. rows.Select((_, at) => $"    T{at}"), "End Sub", "",
    ]);

    // each row's procedure run by either engine, and what it printed beside what it should.
    private static async Task<IReadOnlyDictionary<string, CompilationResult>> AssertAlikeAsync((string Statements, string Printed, string Expected)[] rows,
        string? handling = null)
    {
        CompiledExecutionTests.RequirePayloads();
        IReadOnlyDictionary<string, CompilationResult> compiled = new Dictionary<string, CompilationResult>();
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var run = await CompiledNestedCallTests.RunAsync(Program(rows, handling), engine, Classes);
            var output = run.Observed.Split(" | ")[1].Split(" ; ");
            CollectionAssert.AreEqual(rows.Select(row => $"{row.Statements} -> {row.Expected}").ToArray(),
                rows.Select((row, at) => $"{row.Statements} -> {output.ElementAtOrDefault(at)}").ToArray(), $"{engine}: {run.Observed}");
            compiled = run.Compiled;
        }

        return compiled;
    }

    // the same, and no statement of a row is the interpreter's, and neither is a call, made through its invoker.
    private static async Task AssertInPlaceAsync(params (string Statements, string Printed, string Expected)[] rows)
    {
        var compiled = await AssertAlikeAsync(rows);
        var handed = rows.Select((row, at) => (row.Statements, Result: compiled[$"T{at}"]))
            .Select(each => each.Result switch
            {
                { Body: null } => $"{each.Statements}: {string.Join("; ", each.Result.Reasons.Select(reason => $"{reason.Kind} {reason.Detail}"))}",
                { Stepped.Count: > 0 } => $"{each.Statements}: stepped, {string.Join("; ", each.Result.Stepped.Select(reason => $"{reason.Kind} {reason.Detail}"))}",
                { Body: var body } when !CompiledExecution.HandsOverAtRandom && (body.Recoveries, body.WalkBacks, body.IndirectCalls) is not (0, 0, 0)
                    => $"{each.Statements}: {body.Recoveries} recoveries, {body.WalkBacks} walk-backs, {body.IndirectCalls} calls through the invoker",
                _ => null,
            })
            .OfType<string>().ToArray();
        Assert.IsEmpty(handed, string.Join("\r\n", handed));
    }

    [TestMethod]
    public Task AnElement_TakesWhatAFunctionReturns() => AssertInPlaceAsync(
        ("La(i) = L(i)", "La(2), Calls", "4|1|"),
        ("La(i) = L(La(i) + 1) : La(i) = L(La(i))", "La(2), Calls", "4|2|"),
        ("La(i) = D(i)", "La(2), Calls", "2|1|"),
        ("La(i) = V(i)", "La(2), Calls", "6|1|"),
        ("La(i) = Seven", "La(2), Calls", "7|1|"),
        ("La(i) = O.Qty + 1 : La(i + 1) = O.Qty", "La(2), La(3)", "1|0|"),
        ("Da(i) = D(i)", "Da(2), Calls", "2.5|1|"),
        ("Da(i) = L(i)", "Da(2), Calls", "4|1|"),
        ("Ba(i) = L(i)", "Ba(2), Calls", "4|1|"),
        ("Bo(i) = L(i)", "Bo(2), Calls", "True|1|"),
        ("Ca(i) = C(i)", "Ca(2), Calls", "2.5|1|"),
        ("Ga(i, i + 1) = L(i)", "Ga(2, 3), Calls", "4|1|"),
        ("Sa(i) = S(i)", "Sa(2), Calls", "s2|1|"),
        ("Sa(i) = \"<\" & S(i) & \">\"", "Sa(2), Calls", "<s2>|1|"),
        ("Sa(i) = L(i)", "Sa(2), Calls", "4|1|"),
        ("Va(i) = L(i)", "Va(2), TypeName(Va(2)), Calls", "4|Long|1|"),
        ("Va(i) = D(i)", "Va(2), TypeName(Va(2)), Calls", "2.5|Double|1|"),
        ("Va(i) = S(i)", "Va(2), TypeName(Va(2)), Calls", "s2|String|1|"),
        ("Va(i) = V(i)", "Va(2), TypeName(Va(2)), Calls", "6|Long|1|"),
        ("mA(i) = L(i)", "mA(2), Calls", "4|1|"),
        ("R.Cells(i) = L(i)", "R.Cells(2), Calls", "4|1|"));

    [TestMethod]
    public Task AFieldOfARecord_TakesWhatAFunctionReturns() => AssertInPlaceAsync(
        ("R.Qty = L(i)", "R.Qty, Calls", "4|1|"),
        ("R.Qty = L(R.Qty + 1)", "R.Qty, Calls", "2|1|"),
        ("R.Qty = D(i)", "R.Qty, Calls", "2|1|"),
        ("R.Qty = V(i)", "R.Qty, Calls", "6|1|"),
        ("R.Price = D(i)", "R.Price, Calls", "2.5|1|"),
        ("R.Name = S(i)", "R.Name, Calls", "s2|1|"),
        ("R.Name = S(i) & \"!\"", "R.Name, Calls", "s2!|1|"),
        ("R.V = L(i)", "R.V, TypeName(R.V), Calls", "4|Long|1|"),
        ("R.In1.Qty = L(i)", "R.In1.Qty, Calls", "4|1|"),
        ("With R : .Qty = L(.Qty + i) : .Name = S(.Qty) : End With", "R.Qty, R.Name, Calls", "4|s4|2|"),
        ("mR.Qty = 1 : mR.Qty = Mine()", "mR.Qty, Calls", "101|1|"),
        ("Rs(i).Qty = L(i)", "Rs(2).Qty, Calls", "4|1|"),
        ("Rs(i).Price = D(i)", "Rs(2).Price, Calls", "2.5|1|"),
        ("Rs(i).Name = S(i)", "Rs(2).Name, Calls", "s2|1|"),
        ("Rs(i).V = L(i)", "Rs(2).V, Calls", "4|1|"));

    [TestMethod]
    public async Task AMemberOfAnObject_TakesWhatAFunctionReturns()
    {
        await AssertInPlaceAsync(
            ("O.Qty = L(i)", "O.Qty, Calls", "4|1|"),
            ("O.Qty = D(i)", "O.Qty, Calls", "2|1|"),
            ("O.Price = D(i)", "O.Price, Calls", "2.5|1|"),
            ("O.Label = S(i)", "O.Label, Calls", "s2|1|"),
            ("O.Label = \"\" & S(i)", "O.Label, Calls", "s2|1|"),
            ("O.N = L(i)", "O.N, Calls", "4|1|"),
            ("X.Qty = L(i)", "O.Qty, Calls", "1004|1|"),
            ("With O : .Qty = L(i) : .Label = S(i) : End With", "O.Qty, O.Label, Calls", "4|s2|2|"),
            ("Hs.O.Qty = L(i)", "O.Qty, Calls", "4|1|"),
            ("Os(i).Qty = L(i)", "O.Qty, Calls", "4|1|"),
            ("Os(i).Label = S(i)", "O.Label, Calls", "s2|1|"),
            ("O.OfMe", "O.Qty, O.Label, O.N, Calls", "8|t4|10|3|"),
            ("O.OfItself", "O.Qty, O.Label, O.N, O.Title, Calls", "12|t6|14|t7|4|"));
    }

    // what the interpreter assigns still, the same value in both engines.
    [TestMethod]
    public Task ATargetCompiledCodeDoesNotGiveTheValue_IsAssignedTheSame() => AssertAlikeAsync(
    [
        ("La(i) = C(i)", "La(2), Calls", "2|1|"),
        ("La(i) = VS(\"12\")", "La(2), Calls", "12|1|"),
        ("Va(i) = VS(\"ab\")", "Va(2), Calls", "ab|1|"),
        ("Sa(1) = S(i) & VS(\"x\")", "Sa(1), Calls", "s2x|2|"),
        ("R.Name = S(i) & VS(\"x\")", "R.Name, Calls", "s2x|2|"),
        ("R.Qty = VS(\"12\")", "R.Qty, Calls", "12|1|"),
        ("R.Qty = C(i)", "R.Qty, Calls", "2|1|"),
        ("R.V = VS(\"ab\")", "R.V, Calls", "ab|1|"),
        ("R.Qty = S(i) = \"s2\"", "R.Qty, Calls", "-1|1|"),
        ("O.Any1 = L(i)", "O.Any1, Calls", "4|1|"),
        ("O.Any1 = VS(\"ab\")", "O.Any1, Calls", "ab|1|"),
        ("O.Qty = V(i)", "O.Qty, Calls", "6|1|"),
        ("O.Qty = C(i)", "O.Qty, Calls", "2|1|"),
        ("O.Title = S(i)", "O.Title, Calls", "s2|1|"),
        ("O.N = VS(\"12\")", "O.N, Calls", "12|1|"),
    ]);

    // the target is found once the function returned: the index, the array and the object are what it left.
    [TestMethod]
    public Task TheTarget_IsFoundAfterTheFunctionReturns() => AssertInPlaceAsync(
        ("La(i) = NextL(i)", "La(2), La(3), i", "0|7|3|"),
        ("Da(i) = NextD(i)", "Da(2), Da(3), i", "0|7.5|3|"),
        ("Sa(i) = NextS(i)", "Sa(2), Sa(3), i", "|n|3|"),
        ("Va(i) = NextV(i)", "Va(2), Va(3), i", "|8|3|"),
        ("Va(i) = NextS(i)", "Va(2), Va(3), i", "|n|3|"),
        ("Ga(i, i) = NextL(i)", "Ga(2, 2), Ga(3, 3), i", "0|7|3|"),
        ("Rs(i).Qty = NextL(i)", "Rs(2).Qty, Rs(3).Qty, i", "0|7|3|"),
        ("Rs(i).Price = NextD(i)", "Rs(2).Price, Rs(3).Price, i", "0|7.5|3|"),
        ("Rs(i).Name = NextS(i)", "Rs(2).Name, Rs(3).Name, i", "|n|3|"),
        ("Os(i).Qty = NextL(i)", "Os(2).Qty, Os(3).Qty, i", "0|7|3|"),
        ("Os(i).Price = NextD(i)", "Os(2).Price, Os(3).Price, i", "0|7.5|3|"),
        ("mA(1) = Resized()", "UBound(mA), mA(1), Calls", "1|9|1|"),
        ("mO.Qty = Replaced()", "O.Qty, mO.Qty, Calls", "0|9|1|"),
        ("mO.N = Replaced()", "O.N, mO.N, Calls", "0|9|1|"),
        ("mO.Label = ReplacedS()", "O.Label, mO.Label, Calls", "|r|1|"));

    // an error of the function, of the conversion, or of the target, each after the call, which is made once, and nothing is assigned.
    private static readonly (string Statements, string Printed, string Expected)[] Failing =
    [
        ("La(9) = L(i)", "Err.Number, Calls", "9|1|"),
        ("Da(9) = D(i)", "Err.Number, Calls", "9|1|"),
        ("Sa(9) = S(i)", "Err.Number, Calls", "9|1|"),
        ("Va(9) = L(i)", "Err.Number, Calls", "9|1|"),
        ("Va(9) = S(i)", "Err.Number, Calls", "9|1|"),
        ("Rs(9).Qty = L(i)", "Err.Number, Calls", "9|1|"),
        ("Rs(9).Name = S(i)", "Err.Number, Calls", "9|1|"),
        ("mA(1) = Erased()", "Err.Number, Calls", "9|1|"),
        ("mA(5) = Resized()", "Err.Number, Calls", "9|1|"),
        ("La(1) = 3 : La(1) = Big()", "Err.Number, La(1), Calls", "6|3|1|"),
        ("R.Small = 3 : R.Small = Big()", "Err.Number, R.Small, Calls", "6|3|1|"),
        ("O.Qty = 3 : O.Qty = Big()", "Err.Number, O.Qty, Calls", "6|3|1|"),
        ("O.N = 3 : O.N = Big()", "Err.Number, O.N, Calls", "6|3|1|"),
        ("La(1) = 3 : La(1) = VS(\"x\")", "Err.Number, La(1), Calls", "13|3|1|"),
        ("R.Qty = 3 : R.Qty = VS(\"x\")", "Err.Number, R.Qty, Calls", "13|3|1|"),
        ("La(1) = 3 : La(1) = Fails()", "Err.Number, La(1), Calls", "1234|3|1|"),
        ("Sa(1) = \"a\" : Sa(1) = FailsS()", "Err.Number, Sa(1), Calls", "1234|a|1|"),
        ("R.Name = \"a\" : R.Name = FailsS()", "Err.Number, R.Name, Calls", "1234|a|1|"),
        ("O.Qty = 3 : O.Qty = Fails()", "Err.Number, O.Qty, Calls", "1234|3|1|"),
        ("None.Qty = L(i)", "Err.Number, Calls", "91|1|"),
        ("None.Label = S(i)", "Err.Number, Calls", "91|1|"),
        ("None.N = L(i)", "Err.Number, Calls", "91|1|"),
        ("mO.Qty = Cleared()", "Err.Number, Calls", "91|1|"),
        ("O.Bad = L(i)", "Err.Number, Calls", "4321|1|"),
    ];

    [TestMethod]
    public Task AnErrorUnderResumeNext_IsRaisedAfterTheCall_WhichIsMadeOnce() => AssertAlikeAsync(Failing, "    On Error Resume Next");

    // the same in a procedure that handles no error, which the interpreter goes on with: its caller's Resume Next is given the error.
    [TestMethod]
    public async Task AnErrorNobodyHandlesInTheProcedure_IsRaisedAfterTheCall_WhichIsMadeOnce()
    {
        var program = string.Join("\r\n",
        [
            .. Module.ReplaceLineEndings("\n").Split('\n'),
            .. Failing.SelectMany((row, at) => new[] { $"Private Sub T{at}()" }.Concat(Locals).Concat(Start)
                .Concat(row.Statements.Split(" : ").Select(static line => "    " + line)).Append("End Sub")),
            "Public Sub Main()", "    On Error Resume Next",
            .. Failing.SelectMany((_, at) => new[] { "    Err.Clear", $"    Call T{at}", "    Debug.Print Err.Number & \" \" & Calls" }), "End Sub", "",
        ]);
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var run = await CompiledNestedCallTests.RunAsync(program, engine, Classes);
            var output = run.Observed.Split(" | ")[1].Split(" ; ");
            CollectionAssert.AreEqual(Failing.Select(row => $"{row.Statements} -> {row.Expected.Split('|')[0]} 1").ToArray(),
                Failing.Select((row, at) => $"{row.Statements} -> {output.ElementAtOrDefault(at)}").ToArray(), $"{engine}: {run.Observed}");
        }
    }
}
