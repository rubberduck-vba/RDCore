using System.Globalization;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Cli;

/// <summary>
/// Every call written in a statement is made once, and both engines make them in the same order, whatever is made ahead of what (RD-VBAL §5.6.9.2, MS-VBAL
/// §5.3.1.11): over statements generated from a fixed seed, in which no function is called twice and each writes its name.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.6.9.2 Simple Data Operators")]
public sealed class CallsMadeOnceTests
{
    private const int Statements = 160;

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    public async Task EveryCallOfAGeneratedStatement_IsMadeOnce_InTheSameOrderByBothEngines(int seed)
        => await AssertAsync(new Generator(seed).Statements().Take(Statements).ToArray());

    // IIf, Choose and Switch are functions: every argument is evaluated, the one they return or not.
    [TestMethod]
    [DataRow("v = IIf(FaLong() > 0, FbLong(), FcLong())")]
    [DataRow("v = ml + Choose(1, FaLong(), FbLong())")]
    [DataRow("v = md * Switch(FaLong() = 9, FbLong(), FcLong() > 0, FdLong())")]
    public async Task EveryArgumentOfAFunctionThatChoosesOne_IsEvaluatedOnce(string statement) => await AssertAsync([statement]);

    private static async Task AssertAsync(string[] statements)
    {
        var interpreted = await RunAsync(statements, VBExecutionEngine.Interpreter);
        var compiled = await RunAsync(statements, VBExecutionEngine.Compiled);

        var wrong = new List<string>();
        var completed = 0;
        for (var i = 0; i < statements.Length; i++)
        {
            // what a statement printed: the error it raised, the calls it made, then the values.
            var printed = interpreted[i].Split('|');
            var made = printed[1].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var written = Generator.CallsIn(statements[i]);
            completed += printed[0] == "0" ? 1 : 0;
            if (made.Distinct().Count() != made.Length || made.Except(written).Any() || printed[0] == "0" && made.Length != written.Length)
            {
                wrong.Add($"{statements[i]} -> made {printed[1]}");
            }
            else if (interpreted[i] != compiled[i])
            {
                wrong.Add($"{statements[i]} -> interpreted {interpreted[i]}, compiled {compiled[i]}");
            }
        }

        Assert.AreEqual("", string.Join("\n", wrong));
        Assert.IsGreaterThan(statements.Length * 3 / 4, completed, "most statements raise no error, and make all their calls");
    }

    private static async Task<string[]> RunAsync(string[] statements, VBExecutionEngine engine)
    {
        var program = string.Join("\r\n",
            ["Attribute VB_Name = \"Program\"", "Option Explicit", .. Generator.Declarations,
                .. statements.Select((statement, index) => string.Join("\r\n",
                    $"Private Sub T{index}()",
                    "    Dim v As Variant, n As Long, x As Double, t As String, c As Currency, o As Host, lo As Object",
                    "    Restore", "    Set o = New Host", "    Set lo = o", "    n = 3", "    x = 2.5", "    t = \"12\"", "    c = 1.25",
                    "    On Error Resume Next",
                    $"    {statement}",
                    "    Debug.Print Err.Number & \"|\" & Trail & \"|\" & v & \"|\" & n & \"|\" & x & \"|\" & t & \"|\" & c & \"|\" & State()",
                    "End Sub")),
                "Public Sub Main()", .. statements.Select((_, index) => $"    T{index}"), "End Sub", ""]);
        var output = await ModuleWorkspace.RunAsync([("Host", ModuleWorkspace.ClassModule("Host", Generator.Members))], program, engine);
        Assert.HasCount(statements.Length, output, string.Join("\n", output.Take(5)));
        return output;
    }

    // expressions by their type, of literals, variables, operators, elements of arrays, fields, functions of the library, and calls: of a function or a member,
    // early or late, its arguments by value and by reference.
    private sealed class Generator(int seed)
    {
        private static readonly string[] Names = ["Fa", "Fb", "Fc", "Fd", "Fe", "Ff"];
        private static readonly (string Name, string Type, string Parameters, string Value)[] Functions =
        [
            ("Long", "Long", "", "3"),
            ("Dbl", "Double", "", "2.5"),
            ("Str", "String", "", "\"7\""),
            ("Cur", "Currency", "", "1.5"),
            ("Var", "Variant", "", "4&"),
            ("One", "Long", "ByVal a As Long", "a Mod 5 + 1"),
            ("Two", "Long", "ByVal a As Long, ByVal b As Long", "(a Mod 5) * 3 + b Mod 5"),
            ("DTwo", "Double", "ByVal a As Double, ByVal b As Double", "a / 2 + b"),
            ("STwo", "String", "ByVal a As String, ByVal b As Long", "Left$(a, 2) & (b Mod 5)"),
            ("RTwo", "Long", "ByRef a As Long, ByRef b As Long", "a Mod 5 + b Mod 5"),
            ("Opt", "Long", "ByVal a As Long, Optional ByVal b As Long = 2", "a Mod 5 + b Mod 5"),
            ("Many", "Long", "ParamArray a() As Variant", "a(0) Mod 5 + a(UBound(a)) Mod 5"),
        ];

        private uint _state = (uint)seed * 2654435761;
        private readonly Dictionary<string, int> _used = [];

        // every function writes its name, and adds 1 to what an operand beside it may read; one given a variable by reference adds 1 to it too.
        public static IEnumerable<string> Declarations { get; } =
        [
            "Private Type TRec", "    A(0 To 7) As Long", "    D As Double", "End Type",
            "Public Trail As String",
            "Private ml As Long, md As Double, ms As String, mc As Currency, mv As Variant, la(0 To 7) As Long, da(0 To 7) As Double, sa(0 To 7) As String, r As TRec",
            "Public Sub Hit(ByVal called As String)", "    Trail = Trail & called & \" \"", "    ml = ml + 1 : md = md + 1 : mc = mc + 1 : mv = mv + 1", "    la(3) = la(3) + 1",
            "    da(3) = da(3) + 1", "    r.D = r.D + 1", "End Sub",
            "Private Sub Restore()", "    Dim i As Long", "    Trail = \"\" : ml = 1 : md = 1.5 : ms = \"34\" : mc = 2 : mv = 5&", "    For i = 0 To 7",
            "        la(i) = i : da(i) = i : sa(i) = CStr(i) : r.A(i) = i", "    Next", "    r.D = 2", "End Sub",
            "Private Function State() As String", "    Dim i As Long", "    State = ml & \" \" & md", "    For i = 0 To 7", "        State = State & \" \" & la(i) & \" \" & sa(i)",
            "    Next", "End Function",
            .. Names.SelectMany(static name => Functions.Select(function => Declared($"{name}{function.Name}", "Private", "Hit", function))),
        ];

        public static string[] Members { get; } =
            [.. Names.SelectMany(static name => Functions.Select(function => Declared($"{name}M{function.Name}", "Public", "Program.Hit", function)))];

        private static string Declared(string name, string access, string hit, (string Name, string Type, string Parameters, string Value) function)
            => string.Join("\r\n", [$"{access} Function {name}({function.Parameters}) As {function.Type}", $"    {hit} \"{name}\"",
                .. function.Name is "RTwo" ? new[] { "    a = a + 1" } : [], $"    {name} = {function.Value}", "End Function"]);

        // the functions a statement calls, by their names in it.
        public static string[] CallsIn(string statement)
            => [.. statement.Split([' ', '(', ')', ',', '.', '-'], StringSplitOptions.RemoveEmptyEntries).Where(Called.Contains)];

        private static readonly HashSet<string> Called =
            [.. Names.SelectMany(static name => Functions.SelectMany(function => new[] { name + function.Name, $"{name}M{function.Name}" }))];

        public IEnumerable<string> Statements()
        {
            while (true)
            {
                _used.Clear();
                var statement = Next(12) switch
                {
                    0 => $"n = {Long(3)}",
                    1 => $"x = {Double(3)}",
                    2 => $"t = {Text(3)}",
                    3 => $"c = {Currency(3)}",
                    4 => $"t = t & {Text(2)}",
                    5 => $"If {Truth(3)} Then v = 1 Else v = 2",
                    6 => $"la({Index(1)}) = {Long(3)}",
                    7 => $"ml = ml + {Long(3)}",
                    _ => $"v = {Any(4)}",
                };

                // one call has no other to be made before.
                if (CallsIn(statement).Length > 1)
                {
                    yield return statement;
                }
            }
        }

        private int Next(int below)
        {
            _state = _state * 1664525 + 1013904223;
            return (int)((_state >> 16) % (uint)below);
        }

        private string OneOf(params string[] of) => of[Next(of.Length)];

        private string Any(int depth) => Next(5) switch
        {
            0 => Long(depth),
            1 or 2 => Double(depth),
            3 => Text(depth),
            _ => Currency(depth),
        };

        // a call of the function or the member, of a name the statement does not call yet; a literal when it calls them all.
        private string Call(string function, string literal, params string[] arguments)
        {
            var member = Next(4);
            var called = (member is 0 or 1 ? "M" : "") + function;
            var at = _used.GetValueOrDefault(called);
            if (at == Names.Length)
            {
                return literal;
            }

            _used[called] = at + 1;
            return $"{(member is 0 ? "o." : member is 1 ? "lo." : "")}{Names[at]}{called}({string.Join(", ", arguments)})";
        }

        private string Index(int depth) => $"{Long(depth)} And 7";

        private string Variable() => OneOf("n", "ml", $"la({Next(8).ToString(CultureInfo.InvariantCulture)})");

        private string Long(int depth) => depth == 0 || Next(6) == 0
            ? Next(3) switch { 0 => Call("Long", "2"), 1 => Variable(), _ => OneOf("1", "4", "n", "ml") }
            : Next(20) switch
            {
                0 or 1 or 2 => $"({Long(depth - 1)} {OneOf("+", "-", "*")} {Long(depth - 1)})",
                3 => $"({Long(depth - 1)} {OneOf("\\", "Mod")} (1 + Abs({Long(depth - 1)})))",
                4 => $"({Long(depth - 1)} {OneOf("And", "Or", "Xor")} {Long(depth - 1)})",
                5 => $"-{Long(depth - 1)}",
                6 or 7 => $"CLng({Double(depth - 1)})",
                8 => $"{OneOf("Len", "Asc")}({Text(depth - 1)} & \"1\")",
                9 => $"{OneOf("InStr", "InStrRev")}({Text(depth - 1)}, {Text(depth - 1)})",
                10 => OneOf($"la({Index(depth - 1)})", $"r.A({Index(depth - 1)})"),
                11 => $"IIf({Truth(depth - 1)}, {Long(depth - 1)}, {Long(depth - 1)})",
                12 => $"Choose(1 + Abs({Long(depth - 1)}) Mod 2, {Long(depth - 1)}, {Long(depth - 1)})",
                13 => $"CLng({Call("Var", "4")})",
                14 => Call("One", "1", Long(depth - 1)),
                15 => Call("RTwo", "2", Variable(), Long(depth - 1)),
                16 => Call("Opt", "3", Long(depth - 1)),
                17 => Call("Many", "4", Long(depth - 1), Long(depth - 1)),
                _ => Call("Two", "5", Long(depth - 1), Long(depth - 1)),
            };

        private string Double(int depth) => depth == 0 || Next(6) == 0
            ? OneOf("1.5", "x", "md", "r.D", Call("Dbl", "0.5"))
            : Next(12) switch
            {
                0 or 1 or 2 => $"({Double(depth - 1)} {OneOf("+", "-", "*")} {Any(depth - 1)})",
                3 => $"(1.5 {OneOf("+", "*")} {Long(depth - 1)})",
                4 => $"({Any(depth - 1)} / (1 + Abs({Long(depth - 1)})))",
                5 => $"Sqr(Abs({Double(depth - 1)}))",
                6 => $"CDbl({Long(depth - 1)})",
                7 => $"Val({Text(depth - 1)})",
                8 => $"da({Index(depth - 1)})",
                9 or 10 => $"(1.5 {OneOf("+", "*")} {Truth(depth - 1)})",
                _ => Call("DTwo", "0.25", Double(depth - 1), Any(depth - 1)),
            };

        private string Currency(int depth) => depth == 0 || Next(5) == 0
            ? OneOf("1.25@", "c", "mc", Call("Cur", "2@"))
            : $"({OneOf(Currency(depth - 1), Long(depth - 1))} {OneOf("+", "-")} {Currency(depth - 1)})";

        private string Text(int depth) => depth == 0 || Next(6) == 0
            ? OneOf("\"2\"", "t", "ms", Call("Str", "\"8\""))
            : Next(9) switch
            {
                0 or 1 => $"({Text(depth - 1)} & {Any(depth - 1)})",
                2 => $"(ml & {Long(depth - 1)})",
                3 => $"CStr({Any(depth - 1)})",
                4 => $"Left$({Text(depth - 1)}, 1 + ({Long(depth - 1)} And 3))",
                5 => $"Mid$({Text(depth - 1)}, 1, 1 + ({Long(depth - 1)} And 3))",
                6 => $"Replace({Text(depth - 1)}, \"1\", {Text(depth - 1)})",
                7 => $"sa({Index(depth - 1)})",
                _ => Call("STwo", "\"6\"", Text(depth - 1), Long(depth - 1)),
            };

        private string Truth(int depth)
        {
            var compared = OneOf("<", ">=", "=", "<>");
            return Next(4) switch
            {
                0 when depth > 0 => $"({Truth(depth - 1)} {OneOf("And", "Or")} {Truth(depth - 1)})",
                1 => $"({Text(Math.Max(0, depth - 1))} {compared} {Text(Math.Max(0, depth - 1))})",
                2 => $"({Double(Math.Max(0, depth - 1))} {compared} {Any(Math.Max(0, depth - 1))})",
                _ => $"({Long(Math.Max(0, depth - 1))} {compared} {OneOf(Long(Math.Max(0, depth - 1)), Currency(Math.Max(0, depth - 1)))})",
            };
        }
    }
}
