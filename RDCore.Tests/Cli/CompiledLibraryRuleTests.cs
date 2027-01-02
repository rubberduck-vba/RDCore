using RDCore.Runtime.Compiled;
using RDCore.Runtime.LanguageCore.StdLib;
using RDCore.Runtime.LanguageCore.StdLib.Abstract;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.CompiledDirectCallTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// The functions of the standard library compiled code calls, which their declarations state (<see cref="StdLibCompiledAttribute"/>): called with any number of
/// arguments, for a value, for a text, or for the whole value of a <c>Let</c>. A program runs the same either way.
/// </summary>
[TestClass]
public sealed class CompiledLibraryRuleTests
{
    private static async Task<(string Observed, IReadOnlyDictionary<string, CompilationResult> Compiled)> RunAsync(string program, VBExecutionEngine engine, int lcid, (string Name, string Source)[] classes)
    {
        (string Observed, IReadOnlyDictionary<string, CompilationResult> Compiled) made = default;
        using var running = CompiledExecution.Running(engine);
        await ModuleWorkspace.InspectAsync(classes, program, (provider, run, _) =>
        {
            made = (Observed(run), CompiledExecutionTests.ByName(provider));
            return Task.CompletedTask;
        }, engine: engine, environment: lcid == 0 ? null : profile => profile with { Lcid = lcid });
        return made;
    }

    // the program run both ways, alike; what it printed, and what compiled code made of each of its procedures.
    private static async Task<(string Observed, IReadOnlyDictionary<string, CompilationResult> Compiled)> AssertAlikeAsync(string program, int lcid = 0, params (string Name, string Source)[] classes)
    {
        CompiledExecutionTests.RequirePayloads();
        var interpreted = await RunAsync(program, VBExecutionEngine.Interpreter, lcid, classes);
        var run = await RunAsync(program, VBExecutionEngine.Compiled, lcid, classes);
        Assert.AreEqual(interpreted.Observed.Replace(" ; ", "\n"), run.Observed.Replace(" ; ", "\n"));
        return run;
    }

    private static string SteppedIn(CompilationResult result)
        => result.Body is null ? "not compiled: " + string.Join("; ", result.Reasons.Select(reason => $"{reason.Kind} {reason.Detail}"))
            : string.Join("; ", result.Stepped.Select(reason => $"{reason.Kind} {reason.Detail}"));

    // each statement in a procedure of its own, twice round a loop, under Resume Next: what it assigned, and the error, if any.
    private static string GridOf(string header, IEnumerable<string> statements)
        => header + Program(
            [
                "Public Sub Main()",
                .. statements.Select((_, i) => $"    Row{i}"),
                "End Sub",
                "Private Sub Show(ByVal Row As Long, ByVal V As Variant, ByVal S As String, ByVal L As Long, ByVal D As Double, ByVal Number As Long, ByVal Source As String, ByVal Text As String)",
                "    Dim Held As String, I As Long",
                "    If IsArray(V) Then",
                "        For I = LBound(V) To UBound(V)",
                "            Held = Held & V(I) & \",\"",
                "        Next",
                "    ElseIf IsNull(V) Then",
                "        Held = \"null\"",
                "    ElseIf IsError(V) Then",
                "        Held = \"error\"",
                "    Else",
                "        Held = V",
                "    End If",
                "    Debug.Print \"Row\" & Row & \"|\" & TypeName(V) & \"|\" & Held & \"|\" & S & \"|\" & L & \"|\" & D & \"|\" & Number & \"|\" & Source & \"|\" & Text",
                "End Sub",
                .. statements.SelectMany((statement, i) => new[]
                {
                    $"Private Sub Row{i}()",
                    "    Dim I As Long, V As Variant, S As String, L As Long, D As Double, Path As String, N As Long, At As Date, Six As Variant, Txt As Variant, Nil As Variant, Void As Variant",
                    "    Dim Parts() As String, Octets() As Byte",
                    "    On Error Resume Next",
                    "    Path = \"C:\\Data\\a.b.txt\"",
                    "    N = 255",
                    "    At = #3/15/2026 1:02:03 PM#",
                    "    Six = 6",
                    "    Txt = \"Hello\"",
                    "    Nil = Null",
                    "    For I = 1 To 2",
                    $"        {statement}",
                    "    Next",
                    $"    Show {i}, V, S, L, D, Err.Number, Err.Source, Err.Description",
                    "End Sub",
                }),
            ]);

    // one row for each way an argument is given and a result is taken, on values, Null, Empty, a text and what is out of range.
    private static readonly string[] Called =
    [
        "S = Hex$(-1)", "S = Hex$(Six)", "S = Hex$(Nil)", "S = Space$(Void)", "S = Space$(Txt)", "S = String$(2, \"\")", "S = StrReverse(N)",
        "S = Replace(Path, \"A\", \"b\", 1, 1, vbTextCompare)", "S = Replace(Path, \"a\", \"b\", Nil)", "S = StrConv(Nil, vbUpperCase)",
        "D = PPmt(0.01, 13, 12, 1000, 0, 1)", "L = InStr(1, Nil, \"a\", vbTextCompare)", "L = Weekday(Nil)",
        "S = IIf(I = 1, \"one\", 2)", "S = IIf(True, 1.5, \"a\")", "S = IIf(True, Nil, \"a\")",
        "V = Split(Txt, \"L\", -1, vbTextCompare)", "V = Split(Nil, \",\")", "V = CDec(\"0.01\")", "V = CVErr(5)", "V = Hex(Nil)",
        "Parts = Hex(N): L = UBound(Parts)", "Octets = StrConv(Path, vbFromUnicode): L = UBound(Octets) * 1000 + Octets(1)", "Octets = Split(Path, \"\\\"): L = UBound(Octets)",
    ];

    // rows that go by the session's locale, or by the module's Option Compare when an argument is left out.
    private static readonly string[] ByLocale =
    [
        "S = FormatNumber(-1234.5, 1, vbFalse, vbTrue, vbFalse)", "S = MonthName(2, True)", "S = WeekdayName(1)", "D = CVDate(\"2026-03-15\")", "S = Str$(-0.5)",
        "L = InStrRev(Path, \"DATA\")", "L = InStrRev(Path, \"DATA\", 5, vbBinaryCompare)", "L = DateDiff(\"ww\", #1/1/2026#, At, vbMonday, vbFirstFourDays)",
    ];

    // rows the interpreter still makes: a function given an array, or any number of arguments, or an argument no payload holds; and one that reaches
    // outside the program.
    private static readonly string[] Left =
    [
        "S = Join(Split(Path, \"\\\"), \"/\")", "S = Choose(I, \"a\", \"b\")", "L = IsError(CVErr(5))", "L = FreeFile()",
    ];

    [TestMethod]
    [TestCategory("Slow")]
    public async Task AFunctionOfTheLibrary_GivesCompiledCodeWhatItGivesTheInterpreter()
    {
        var (_, compiled) = await AssertAlikeAsync(GridOf(string.Empty, [.. Called, .. Left]));
        Assert.AreEqual(string.Join("\n", Left), string.Join("\n", ((string[])[.. Called, .. Left]).Where((_, i) => SteppedIn(compiled[$"Row{i}"]).Length > 0)));
    }

    [TestMethod]
    [TestCategory("Slow")]
    public async Task AFunctionThatGoesByTheLocale_GivesCompiledCodeWhatItGivesTheInterpreter()
    {
        var (_, compiled) = await AssertAlikeAsync(GridOf("Option Compare Text\r\n", ByLocale), lcid: 3084);
        Assert.AreEqual(string.Empty, string.Join("\n", ByLocale.Where((_, i) => SteppedIn(compiled[$"Row{i}"]).Length > 0)));
    }

    // arguments past the third, named ones in another order and one call given another's result: each parameter is given its own.
    [TestMethod]
    public async Task AFunctionGivenMoreThanThreeArguments_IsGivenEachInItsPlace()
    {
        var (observed, compiled) = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Replaced(\"aabbaa\", 2)",
            "    Debug.Print Replaced(\"abab\", Null)",
            "End Sub",
            "Private Function Replaced(ByVal S As String, ByVal Start As Variant) As String",
            "    On Error Resume Next",
            "    Replaced = Replace(Replace(S, \"B\", \"c\", 1, 1, vbTextCompare), Count:=2, Find:=\"a\", Start:=Start, Replace:=Replace(\"xyx\", \"x\", \"z\", 1, 1))",
            "    Replaced = Replaced & Err.Number & InStrRev(S, \"B\", -1, vbTextCompare) & InStr(1, S, \"B\", vbBinaryCompare)",
            "End Function"));
        StringAssert.Contains(observed, "| zyxcbzyxa040 ; 9440 |");
        Assert.AreEqual(string.Empty, SteppedIn(compiled["Replaced"]));
    }

    // InStr and Replace with Compare left out, in a module that compares Text, where they have no typed form, and in one that compares Binary: compiled code
    // makes each call, under the module's own comparison.
    [TestMethod]
    [DataRow("Text", "xxbBxxbB3132")]
    [DataRow("Binary", "axbBaxbB4242")]
    public async Task InStrAndReplace_GoByTheModulesComparison_InCompiledCode(string compare, string expected)
    {
        var (observed, compiled) = await AssertAlikeAsync(Program(
            $"Option Compare {compare}",
            "Public Sub Main()",
            "    Debug.Print Work(\"aAbB\")",
            "End Sub",
            "Private Function Work(ByVal S As String) As String",
            "    Dim I As Long, N As Long, R As String",
            "    For I = 1 To 2",
            "        N = N * 100 + InStr(S, \"B\") * 10 + InStr(I, S, \"A\")",
            "        R = R & Replace(S, \"A\", \"x\")",
            "    Next",
            "    Work = R & N",
            "End Function"));
        StringAssert.Contains(observed, $"| {expected} |");
        Assert.AreEqual(string.Empty, SteppedIn(compiled["Work"]));
        if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.AreEqual((0L, 0L), (compiled["Work"].Body!.WalkBacks, compiled["Work"].Body!.Recoveries));
        }
    }

    // an object given to a function, past the third argument too, is read for its default member, which is called once; IsObject does not read it.
    [TestMethod]
    public async Task AnObjectGivenToAFunction_IsReadOnce()
    {
        var (observed, _) = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Dim V As Variant, S As String, D As Double",
            "    Set V = New Counter",
            "    S = Space$(V) & \"|\": Debug.Print S",
            "    S = Replace(\"aaaaaa\", \"a\", \"b\", 1, V): Debug.Print S",
            "    D = SLN(V, 0, 1): Debug.Print D",
            "    V = IIf(IsObject(V), V, 0): Debug.Print V",
            "End Sub"), classes: [("Counter", ModuleWorkspace.ClassModule("Counter", "Private Reads As Long",
            "Public Property Get Value() As Long", "Attribute Value.VB_UserMemId = 0", "    Reads = Reads + 1", "    Value = Reads", "End Property"))]);
        StringAssert.Contains(observed, "| | ; bbaaaa ; 3 ; 4 |");
    }

    // a procedure of the workspace with the name of a function of the library is the one called, as many times as the interpreter calls it.
    [TestMethod]
    public async Task AProcedureThatHidesAFunction_IsTheOneCalled()
    {
        var (observed, _) = await AssertAlikeAsync(Program(
            "Private Calls As Long",
            "Public Sub Main()",
            "    Dim S As String, V As Variant",
            "    S = Hex(10): V = Hex(11): Debug.Print S & V & VBA.Hex(12) & Calls",
            "    V = Split(\"a\", 1): Debug.Print V & Calls",
            "End Sub",
            "Private Function Hex(ByVal N As Long) As String",
            "    Calls = Calls + 1",
            "    Hex = \"mine\" & N",
            "End Function",
            "Private Function Split(ByVal S As String, ByVal N As Long) As Variant",
            "    Calls = Calls + 1",
            "    Split = S & N",
            "End Function"));
        StringAssert.Contains(observed, "| mine10mine11C2 ; a13 |");
    }

    // each error raised with no handler: its number, its text and where, as the interpreter raises it, once.
    [TestMethod]
    [DataRow("S = S & Space$(-1)")]
    [DataRow("S = String$(2, \"\")")]
    [DataRow("V = Split(V, \",\")")]
    [DataRow("Parts = CDec(1)")]
    [DataRow("If Hex$(V) = \"A\" Then L = 1")]
    public async Task AnErrorOfTheFunction_IsRaisedWhereTheInterpreterRaisesIt(string statement)
    {
        var (observed, compiled) = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Work Null",
            "End Sub",
            "Private Sub Work(ByVal V As Variant)",
            "    Dim I As Long, S As String, L As Long, Parts() As String",
            "    For I = 1 To 3",
            "        Debug.Print \"pass\" & I",
            $"        {statement}",
            "    Next",
            "End Sub"));
        StringAssert.StartsWith(observed, "RuntimeError | pass1 | ");
        Assert.AreEqual(string.Empty, SteppedIn(compiled["Work"]));
    }

    // Hex of Null is Null, which a condition takes as False: compiled code hands the interpreter that statement alone, each time, and goes on after it.
    [TestMethod]
    public async Task AConditionOfATextThatIsNull_CostsOneStatement()
    {
        var (observed, compiled) = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Counted(Null, 3)",
            "End Sub",
            "Private Function Counted(ByVal V As Variant, ByVal N As Long) As Long",
            "    Dim I As Long",
            "    For I = 1 To N",
            "        If \"x\" & Hex(V) = \"x\" Then Counted = Counted + 1",
            "    Next",
            "End Function"));
        StringAssert.Contains(observed, "| 3 |");
        if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.AreEqual((0L, 3L), (compiled["Counted"].Body!.WalkBacks, compiled["Counted"].Body!.Recoveries));
        }
    }

    // an argument left out, given, and passed on: IsMissing of each.
    [TestMethod]
    public async Task IsMissing_OfAnArgumentLeftOutAndPassedOn()
    {
        var (observed, compiled) = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Outer(); Outer(1); Outer(Null); Inner(Empty)",
            "End Sub",
            "Private Function Outer(Optional ByVal V As Variant) As Long",
            "    If IsMissing(V) Then Outer = 10",
            "    Outer = Outer + Inner(V)",
            "End Function",
            "Private Function Inner(Optional V As Variant) As Long",
            "    If IsMissing(V) Then Inner = 1 Else Inner = 2",
            "End Function"));
        StringAssert.Contains(observed, "| 11  2  2  2 |");
        Assert.AreEqual(string.Empty, SteppedIn(compiled["Outer"]) + SteppedIn(compiled["Inner"]));
    }

    // a String array assigned what Split returns, over the array it was split from, under a second name, and one a For Each walks, which is locked.
    [TestMethod]
    public async Task AnArray_IsAssignedWhatSplitReturns()
    {
        var (_, compiled) = await AssertAlikeAsync(Program(
            "Private Kept() As String",
            "Public Sub Main()",
            "    Dim I As Long, Texts() As String, Each1 As Variant",
            "    On Error Resume Next",
            "    For I = 1 To 3",
            "        Cut Texts, \"a,b,c,\" & I",
            "        Debug.Print UBound(Texts) & Texts(I) & UBound(Kept) & Kept(0)",
            "    Next",
            "    Cut Kept, \"d,e,f,g\"",
            "    Debug.Print UBound(Kept) & Kept(0)",
            "    For Each Each1 In Texts",
            "        Texts = Split(\"x y\")",
            "        Debug.Print Err.Number & Each1 & Texts(1)",
            "        Err.Clear",
            "    Next",
            "End Sub",
            "Private Sub Cut(ByRef Into() As String, ByVal Line As String)",
            "    Into = Split(Line, \",\")",
            "    Into = Split(Into(0) & \"-\" & Into(1) & \"-\" & Into(2) & \"-\" & Into(3), \"-\")",
            "    Kept = Split(Into(3) & \" z\")",
            "End Sub"));
        Assert.AreEqual(string.Empty, SteppedIn(compiled["Cut"]));
    }

    // a function of the workspace called in an argument is called once, whatever fails after it, and the arguments are evaluated in the interpreter's order.
    [TestMethod]
    public async Task AFunctionOfTheWorkspaceGivenAsAnArgument_IsCalledOnce()
        => await AssertAlikeAsync(Program(
            "Private Calls As Long",
            "Public Sub Main()",
            "    Dim S As String, L As Long, V As Variant, I As Long",
            "    On Error Resume Next",
            "    For I = 1 To 2",
            "        S = Space$(Noted(-1)): Debug.Print Calls; Err.Number: Err.Clear",
            "        S = Hex$(Noted(10)) & Hex$(Noted(11)): Debug.Print Calls; S",
            "        L = DateDiff(\"d\", Noted(1), Noted(3)) + InStrRev(\"abc\", \"c\", Noted(3)): Debug.Print Calls; L",
            "        V = Split(\"a b c\", \" \", Noted(2)): Debug.Print Calls; UBound(V)",
            "        V = IIf(Noted(0), Noted(1), Noted(2)): Debug.Print Calls; V",
            "        L = Weekday(Null) + Noted(1): Debug.Print Calls; Err.Number: Err.Clear",
            "    Next",
            "End Sub",
            "Private Function Noted(ByVal N As Long) As Long",
            "    Calls = Calls + 1",
            "    Debug.Print \"n\" & N",
            "    Noted = N",
            "End Function"));

    // the functions compiled code calls, by what the library declares each returns: one added to a module later fails here until someone decides that the
    // interpreter may call it again.
    [TestMethod]
    public void EachFunctionOfTheLibrary_IsDeclaredForCompiledCode()
    {
        var declared = new StdLibSymbolReader(new Uri("file:///c:/ws/")).Read().OfType<VBReturningMemberSymbol>()
            .GroupBy(static member => member.GetProperty(StdLibSymbolProperties.Result))
            .Where(static group => group.Key is not StdLibResult.Interpreted)
            .OrderBy(static group => group.Key)
            .Select(static group => $"{group.Key}: {string.Join(" ", group.Select(static member => member.Name).Order(StringComparer.Ordinal))}");
        Assert.AreEqual(
            """
            Declared: Abs Asc AscB AscW Atn CBool CByte CCur CDate CDbl CInt CLng CLngLng CLngPtr CSng CStr CVDate Calendar Chr Chr$ ChrB ChrB$ ChrW ChrW$ Cos DDB Date Date$ DateAdd DateDiff DatePart DateSerial DateValue Day Erl Error Error$ Exp FV Fix Format Format$ FormatCurrency FormatDateTime FormatNumber FormatPercent Hex Hex$ Hour IMEStatus IPmt IRR InStr InStrB InStrRev Int IsArray IsDate IsEmpty IsError IsMissing IsNull IsNumeric IsObject Join LCase LCase$ LTrim LTrim$ Left Left$ LeftB LeftB$ Len LenB Log MIRR Mid Mid$ MidB MidB$ Minute Month MonthName NPV NPer Now Oct Oct$ PPmt PV Pmt QBColor RGB RTrim RTrim$ Rate Replace Right Right$ RightB RightB$ Round SLN SYD Second Sgn Sin Space Space$ Sqr Str Str$ StrComp StrReverse String String$ Tan Time Time$ TimeSerial TimeValue Timer Trim Trim$ TypeName UCase UCase$ Val VarType Weekday WeekdayName Year
            Text: Partition StrConv
            Argument: CVar IIf
            Other: CDec CVErr Filter Split
            DrawnOnce: Rnd
            """.ReplaceLineEndings("\n"), string.Join("\n", declared));
    }
}
