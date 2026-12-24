using RDCore.External.Automation;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.Tests.Runtime.Libraries;
using System.Globalization;
using System.Reflection;
using System.Text;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// An object used where a value is wanted stands for what its default member returns (<strong>MS-VBAL §5.5.1.2.13</strong>), and that value keeps its own
/// kind: <c>Range("A1") = "Total"</c> compares the <c>Variant</c> the default member returns, so a number in it is unequal to the text and no error is raised.
/// Each place is tried with an object of a class of the project and with one an automation server holds, in a variable of its class, in an <c>Object</c> and
/// in a <c>Variant</c>, interpreted and compiled.
/// </summary>
/// <remarks>
/// A cell states what it expects where that is known (MS-VBA, observed in Excel 16.0.20625, 64-bit, en-US). Any other expects what the same statement gives
/// with the value in a variable: of the declared type of the default member for an object in a variable of its class, and a <c>Variant</c> for one reached
/// through <c>Object</c> or <c>Variant</c>. A failure lists every cell of its group that is wrong.
/// <para>
/// The groups take longer than continuous integration allows a test, and are <see cref="TestCategories.Slow"/>: it runs a few of the known answers.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("MS-VBAL 5.5.1.2.13 Let-coercion to and from a class")]
public sealed class ObjectUsedAsValueTests
{
    private const string OfTheProject = "class of the project";
    private const string OfAServer = "automation object";
    private const string HoldingNull = "Variant holding Null";

    // a statement or a few, where {o} is the object, {p} another one whose value is 5 and {n} a number of its own; it leaves its answer in x. Typed is the
    // answer when the value has the default member's declared type, Late when it is a Variant's; none, when the same code with a variable gives it.
    private sealed record class Cell(string Code, string? Typed = null, string? Late = null);

    // an object, or the variable that stands for its value: how it is written, and what declares and sets it. Twin is the variable an object is compared with.
    private sealed record class Subject(string Name, string Expression, string Other, string Setup, bool IsLate, Subject? Twin);

    private static Cell Is(string code, string expected) => new(code, expected, expected);

    private static IEnumerable<Cell> Expressions(params string[] expressions) => expressions.Select(expression => new Cell($"x = ({expression})"));

    private static readonly string[] Comparisons = ["=", "<>", "<", ">", "<=", ">="];

    private static readonly IReadOnlyDictionary<string, Cell[]> Families = new Dictionary<string, Cell[]>
    {
        ["compared with text"] =
        [
            .. Expressions([.. Comparisons.Select(op => $"{{o}} {op} \"Total\"")]),
            .. Expressions("{o} = \"5\"", "{o} = \"5.0\"", "{o} > \"10\"", "{o} = \"\"", "{o} = s5", "{o} > s10", "{o} = vText", "{o} < vText"),
        ],
        ["compared with a number"] =
        [
            .. Expressions([.. Comparisons.Select(op => $"{{o}} {op} 5")]),
            .. Expressions("{o} = 0", "{o} < 10.5", "{o} = 5&", "{o} = 5@", "{o} = CDec(5)", "{o} = n5", "{o} = d5", "{o} = v5"),
        ],
        ["compared with a date, a Boolean, Empty, Null, an object"] =
        [
            .. Expressions([.. Comparisons.Select(op => $"{{o}} {op} #1/2/2026#")]),
            .. Expressions("{o} = True", "{o} = Empty", "{o} <> Empty", "{o} = Null", "{o} = vDate", "{o} = {p}", "{o} < {p}"),
        ],
        ["on the right of a comparison"] =
        [
            .. Expressions([.. Comparisons.Select(op => $"\"Total\" {op} {{o}}")]),
            .. Expressions("5 = {o}", "10 > {o}", "\"5\" = {o}", "\"10\" < {o}", "#1/2/2026# = {o}", "Empty = {o}", "Null = {o}", "vText > {o}", "v5 = {o}"),
        ],
        ["arithmetic"] =
        [
            .. Expressions("{o} + 2", "{o} - 2", "{o} * 2", "{o} / 2", "{o} \\ 2", "{o} Mod 2", "{o} ^ 2", "-{o}",
                "2 + {o}", "2 - {o}", "2 * {o}", "{o} + \"2\"", "{o} + \"a\"", "{o} + Null", "{o} + Empty", "{o} + {p}"),
        ],
        ["text and logic"] =
        [
            .. Expressions("{o} & \"x\"", "\"x\" & {o}", "{o} & Null", "{o} & {p}", "{o} Like \"T*\"", "{o} Like \"5\"", "\"Total\" Like {o}",
                "Not {o}", "{o} And 6", "{o} Or 2", "{o} Xor 1", "{o} Eqv 5", "{o} Imp 5", "6 And {o}", "True Or {o}"),
        ],
        ["conditions"] =
        [
            new("If {o} = \"Total\" Then\nx = \"then\"\nElse\nx = \"else\"\nEnd If"),
            new("If {o} = 5 Then x = \"then\" Else x = \"else\""),
            new("If {o} Then x = \"then\" Else x = \"else\""),
            new("If False Then\nx = \"if\"\nElseIf {o} = \"Total\" Then\nx = \"elseif\"\nElse\nx = \"else\"\nEnd If"),
            new("If False Then\nx = \"if\"\nElseIf {o} Then\nx = \"elseif\"\nElse\nx = \"else\"\nEnd If"),
            new("x = IIf({o} = \"Total\", \"yes\", \"no\")"),
            new("x = 0\nWhile {o} = \"Total\"\nx = x + 1\nIf x > 2 Then GoTo Out{n}\nWend\nOut{n}:"),
            new("x = 0\nDo While {o} = 5\nx = x + 1\nIf x > 2 Then Exit Do\nLoop"),
            new("x = 0\nDo Until {o} = \"Total\"\nx = x + 1\nIf x > 2 Then Exit Do\nLoop"),
            new("x = 0\nDo\nx = x + 1\nIf x > 2 Then Exit Do\nLoop While {o} = \"Total\""),
            new("x = 0\nDo\nx = x + 1\nIf x > 2 Then Exit Do\nLoop Until {o} = 5"),
        ],
        ["Select Case"] =
        [
            new("Select Case {o}\nCase \"Total\"\nx = \"total\"\nCase 5\nx = \"five\"\nCase Else\nx = \"else\"\nEnd Select"),
            new("Select Case {o}\nCase 1 To 9\nx = \"1 to 9\"\nCase Else\nx = \"else\"\nEnd Select"),
            new("Select Case {o}\nCase \"A\" To \"Z\"\nx = \"A to Z\"\nCase Else\nx = \"else\"\nEnd Select"),
            new("Select Case {o}\nCase Is > 4\nx = \"over 4\"\nCase Else\nx = \"else\"\nEnd Select"),
            new("Select Case {o}\nCase Is < \"Z\"\nx = \"under Z\"\nCase Else\nx = \"else\"\nEnd Select"),
            new("Select Case {o}\nCase {p}\nx = \"the other object\"\nCase Else\nx = \"else\"\nEnd Select"),
            new("Select Case 5\nCase {o}\nx = \"case\"\nCase Else\nx = \"else\"\nEnd Select"),
            new("Select Case \"Total\"\nCase {o}\nx = \"case\"\nCase Else\nx = \"else\"\nEnd Select"),
            new("Select Case v5\nCase {o}\nx = \"case\"\nCase Else\nx = \"else\"\nEnd Select"),
            new("Select Case 7\nCase {o} To 9\nx = \"case\"\nCase Else\nx = \"else\"\nEnd Select"),
            new("Select Case 7\nCase Is > {o}\nx = \"case\"\nCase Else\nx = \"else\"\nEnd Select"),
        ],
        ["let to a variable"] =
        [
            .. new[] { "Byte", "Integer", "Long", "Single", "Double", "Currency", "String", "Date", "Boolean", "Variant" }
                .Select(type => new Cell($"Dim to{type} As {type}\nto{type} = {{o}}\nx = to{type}")),
            new("x = {o}"),
        ],
        ["given to a typed parameter or a conversion"] =
        [
            .. new[] { "Integer", "Long", "Double", "Currency", "String", "Date", "Boolean" }.Select(type => new Cell($"x = Take{type}({{o}})")),
            .. new[] { "CInt", "CLng", "CDbl", "CCur", "CStr", "CDate", "CBool" }.Select(function => new Cell($"x = {function}({{o}})")),
        ],
    };

    // what the default member is declared to return, and what it holds.
    private static readonly IReadOnlyDictionary<string, (string Type, string Literal)> Values = new Dictionary<string, (string, string)>
    {
        ["Variant holding 5"] = ("Variant", "5"),
        ["Variant holding Total"] = ("Variant", "\"Total\""),
        ["Variant holding the text 5"] = ("Variant", "\"5\""),
        ["Variant holding a date"] = ("Variant", "#1/2/2026#"),
        ["Variant holding True"] = ("Variant", "True"),
        ["Variant holding Empty"] = ("Variant", "Empty"),
        [HoldingNull] = ("Variant", "Null"),
        ["String holding Total"] = ("String", "\"Total\""),
        ["String holding 5"] = ("String", "\"5\""),
        ["Integer holding 5"] = ("Integer", "5"),
    };

    public static IEnumerable<object[]> Grid()
        => from engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled }
           from side in new[] { OfTheProject, OfAServer }
           from value in Values.Keys
           from family in Families.Keys
           select new object[] { family, value, side, engine };

    public static string NameOf(MethodInfo method, object[] row) => $"{row[0]}: {row[2]}, {row[1]}, {row[3]}";

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DynamicData(nameof(Grid), DynamicDataDisplayName = nameof(NameOf))]
    public Task AnObject_StandsForTheValueOfItsDefaultMember(string family, string value, string side, VBExecutionEngine engine)
        => AssertCells(SubjectsOf(side, Values[value].Type, Values[value].Literal), [.. CellsOf(family, value)], engine);

    // If and ElseIf raise error 94 for an object whose value is Null, where a variable that holds Null is no error and the condition is not met (MS-VBA,
    // observed in Excel 16.0.20625).
    private static IEnumerable<Cell> CellsOf(string family, string value)
        => value == HoldingNull
            ? Families[family].Select(cell => cell.Code.Contains("If {o} Then", StringComparison.Ordinal) ? Is(cell.Code, "error 94") : cell)
            : Families[family];

    // the comparisons are MS-VBA's answers for an object of a class of the project, and for a Range holding the number; the dates are its answers for a variable
    // of the default member's declared type and for a Variant. The sum past an Integer is MS-VBA's answer for a class variable and for an Object; RD-VBA gives
    // a Variant that holds the object the Long it gives an Object.
    private static readonly IReadOnlyDictionary<string, (string Type, string Literal, Cell[] Cells)> Known = new Dictionary<string, (string, string, Cell[])>
    {
        ["Variant holding 5"] = ("Variant", "5",
        [
            Is("x = ({o} = \"Total\")", "Boolean False"), Is("x = ({o} = \"5.0\")", "Boolean False"), Is("x = ({o} = \"5\")", "Boolean True"),
            Is("x = ({o} > \"10\")", "Boolean True"), Is("x = ({o} = \"\")", "Boolean False"),
            Is("If {o} = \"Total\" Then x = \"yes\" Else x = \"no\"", "String no"),
            Is("Select Case {o}\nCase \"Total\"\nx = \"total\"\nCase 5\nx = \"five\"\nCase Else\nx = \"else\"\nEnd Select", "String five"),
        ]),
        ["Variant holding Total"] = ("Variant", "\"Total\"",
            [Is("x = ({o} = 5)", "Boolean False"), Is("x = ({o} < 5)", "Boolean False"), Is("x = ({o} = \"Total\")", "Boolean True")]),
        ["Variant holding Empty"] = ("Variant", "Empty", [Is("x = ({o} = \"\")", "Boolean True"), Is("x = ({o} = 0)", "Boolean True")]),
        [HoldingNull] = ("Variant", "Null", [Is("x = ({o} = \"Total\")", "Null")]),

        // an Integer that overflows is a Long when the operation is a Variant's, and error 6 when both operands are declared Integer.
        ["Integer holding 32767"] = ("Integer", "32767",
            [new("x = ({o} + 1)", "error 6", "Long 32768"), Is("x = (-{o})", "Integer -32767")]),

        // a number past the last date is error 13 when a Variant holds it, and error 6 when its declared type is a number's.
        ["Variant holding a number past the dates"] = ("Variant", "3000000",
            [Is("Dim day As Date\nday = {o}\nx = day", "error 13"), Is("x = CDate({o})", "error 13"), Is("x = TakeDate({o})", "error 13")]),
        ["Double holding a number past the dates"] = ("Double", "3000000",
        [
            new("Dim day As Date\nday = {o}\nx = day", "error 6", "error 13"), new("x = CDate({o})", "error 6", "error 13"),
            new("x = TakeDate({o})", "error 6", "error 13"),
        ]),
    };

    public static IEnumerable<object[]> KnownGrid()
        => from engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled }
           from side in new[] { OfTheProject, OfAServer }
           from value in Known.Keys
           select new object[] { value, side, engine };

    public static string KnownNameOf(MethodInfo method, object[] row) => $"known answer: {row[1]}, {row[0]}, {row[2]}";

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DynamicData(nameof(KnownGrid), DynamicDataDisplayName = nameof(KnownNameOf))]
    public Task AnObject_GivesTheKnownAnswer(string value, string side, VBExecutionEngine engine)
        => AssertCells(SubjectsOf(side, Known[value].Type, Known[value].Literal), Known[value].Cells, engine);

    // a few of the known answers, in groups small enough for continuous integration.
    private static readonly IReadOnlyDictionary<string, (string Type, string Literal, Cell[] Cells)> Few = new Dictionary<string, (string, string, Cell[])>
    {
        ["5 compared with text"] = ("Variant", "5",
            [Is("x = ({o} = \"Total\")", "Boolean False"), Is("If {o} = \"Total\" Then x = \"yes\" Else x = \"no\"", "String no")]),
        ["5 as a selector"] = ("Variant", "5",
            [Is("Select Case {o}\nCase \"Total\"\nx = \"total\"\nCase 5\nx = \"five\"\nCase Else\nx = \"else\"\nEnd Select", "String five")]),
        ["Total compared with a number"] = ("Variant", "\"Total\"", [Is("x = ({o} = 5)", "Boolean False"), Is("x = (5 < {o})", "Boolean True")]),
        ["an Integer that overflows"] = ("Integer", "32767", [new("x = ({o} + 1)", "error 6", "Long 32768")]),
    };

    public static IEnumerable<object[]> FewGrid()
        => from engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled }
           from side in new[] { OfTheProject, OfAServer }
           from group in Few.Keys
           select new object[] { group, side, engine };

    public static string FewNameOf(MethodInfo method, object[] row) => $"{row[0]}: {row[1]}, {row[2]}";

    [TestMethod]
    [DynamicData(nameof(FewGrid), DynamicDataDisplayName = nameof(FewNameOf))]
    public Task AnObject_GivesAFewOfTheKnownAnswers(string cells, string side, VBExecutionEngine engine)
        => AssertCells(SubjectsOf(side, Few[cells].Type, Few[cells].Literal), Few[cells].Cells, engine);

    // Nothing has no value to give: error 91. An object with no default member: error 438.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public Task AnObjectWithNoValue_IsAnError(VBExecutionEngine engine)
    {
        Cell[] CellsFor(string error) =>
        [
            Is("x = ({o} = \"Total\")", error), Is("x = ({o} + 1)", error), Is("x = ({o} & \"x\")", error), Is("x = -{o}", error), Is("x = Not {o}", error),
            Is("If {o} = 5 Then x = 1", error), Is("If {o} Then x = 1", error), Is("Select Case {o}\nCase 5\nx = 1\nEnd Select", error),
            Is("Dim number As Long\nnumber = {o}\nx = number", error), Is("x = TakeLong({o})", error), Is("x = CStr({o})", error),
        ];
        static Subject Bare(string name, string expression, string setup) => new(name, expression, "p", setup, IsLate: true, Twin: null);

        Subject[] nothing =
        [
            Bare("Nothing in a class variable", "h", "Dim h As VariantBox"),
            Bare("Nothing in an Object", "o", "Dim o As Object"),
            Bare("Nothing in a Variant", "v", "Dim v As Variant\nSet v = Nothing"),
            Bare("Nothing in a library class variable", "c", "Dim c As Lab.VariantCell"),
        ];
        Subject[] plain =
        [
            Bare("no default member, class variable", "h", "Dim h As New PlainBox"),
            Bare("no default member, Object", "o", "Dim o As Object\nSet o = New PlainBox"),
            Bare("no default member, Variant", "v", "Dim v As Variant\nSet v = New PlainBox"),
            Bare("no default member, automation Object", "o", "Dim o As Object\nSet o = CreateObject(\"Lab.Shelf\")"),
        ];
        return AssertPairs(
            [
                .. from subject in nothing from cell in CellsFor("error 91") select (subject, cell),
                .. from subject in plain from cell in CellsFor("error 438") select (subject, cell),
            ], engine);
    }

    private static Subject[] SubjectsOf(string side, string type, string literal)
    {
        const string OtherObject = "\nDim p As New VariantBox\np.Hold 5";
        const string OtherValue = "\nDim wp As Variant\nwp = 5";
        var late = new Subject("a Variant", "w", "wp", $"Dim held As {type}, w As Variant\nheld = {literal}\nw = held{OtherValue}", IsLate: true, Twin: null);
        var typed = type == "Variant"
            ? late
            : new Subject($"a variable As {type}", "w", "wp", $"Dim w As {type}\nw = {literal}{OtherValue}", IsLate: false, Twin: null);

        if (side == OfTheProject)
        {
            var made = $"Dim h As {type}Box\nSet h = New {type}Box\nh.Hold {literal}{OtherObject}";
            return
            [
                new("class variable", "h", "p", made, IsLate: false, typed),
                new("Object", "o", "p", $"{made}\nDim o As Object\nSet o = h", IsLate: true, late),
                new("Variant", "v", "p", $"{made}\nDim v As Variant\nSet v = h", IsLate: true, late),
            ];
        }

        var shelf = $"Dim t As Lab.Shelf\nSet t = CreateObject(\"Lab.Shelf\")\nt.Hold {literal}{OtherObject}";
        var range = $"t.{type}Range(\"A1\")";
        return
        [
            new("what a property returns", range, "p", shelf, IsLate: false, typed),
            new("library class variable", "c", "p", $"{shelf}\nDim c As Lab.{type}Cell\nSet c = {range}", IsLate: false, typed),
            new("automation Object", "o", "p", $"{shelf}\nDim o As Object\nSet o = {range}", IsLate: true, late),
            new("automation object in a Variant", "v", "p", $"{shelf}\nDim v As Variant\nSet v = {range}", IsLate: true, late),
        ];
    }

    private static Task AssertCells(Subject[] subjects, Cell[] cells, VBExecutionEngine engine)
        => AssertPairs([.. from subject in subjects from cell in cells select (subject, cell)], engine);

    // every pair in one program, with the variables they are compared with, and every wrong one in the message.
    private static async Task AssertPairs((Subject Subject, Cell Cell)[] pairs, VBExecutionEngine engine)
    {
        if (engine is VBExecutionEngine.Compiled)
        {
            CompiledExecutionTests.RequirePayloads();
        }

        var twins = pairs.Where(pair => ExpectedOf(pair.Subject, pair.Cell) is null).Select(pair => (pair.Subject.Twin!, pair.Cell)).Distinct();
        var answers = new Dictionary<(Subject, Cell), string>();
        var notCompiled = new List<string>();
        var compiled = await AnswerAsync([.. pairs, .. twins], engine, answers, notCompiled);

        var wrong = new List<string>();
        foreach (var (subject, cell) in pairs)
        {
            var got = answers[(subject, cell)];
            var known = ExpectedOf(subject, cell);
            var expected = known ?? answers[(subject.Twin!, cell)];
            if (got != expected || expected.StartsWith(Refused, StringComparison.Ordinal))
            {
                var source = known is null ? $", as {subject.Twin!.Name} gives" : string.Empty;
                wrong.Add($"CELL {subject.Name}: {Written(cell, subject, 0).Replace("\n", " : ")} -> got [{got}], expected [{expected}]{source}");
            }
        }

        var message = $"{wrong.Count} of {pairs.Length} cells are wrong ({engine}):\n{string.Join("\n", wrong)}\n";
        Assert.IsEmpty(wrong, message);
        Assert.IsTrue(engine is VBExecutionEngine.Interpreter || compiled > 0, $"nothing ran compiled: {string.Join("; ", notCompiled)}");
    }

    private static string? ExpectedOf(Subject subject, Cell cell) => subject.IsLate ? cell.Late : cell.Typed;

    private const string Refused = "refused: ";

    private static string Written(Cell cell, Subject subject, int number)
        => cell.Code.Replace("{o}", subject.Expression).Replace("{p}", subject.Other).Replace("{n}", number.ToString(CultureInfo.InvariantCulture));

    // runs the pairs in one program; when it does not load or does not end, each half in its own, down to the pair that is refused: the others still answer.
    // How many of the procedures ran compiled.
    private static async Task<int> AnswerAsync(
        IReadOnlyList<(Subject Subject, Cell Cell)> pairs, VBExecutionEngine engine, Dictionary<(Subject, Cell), string> answers, List<string> notCompiled)
    {
        string failure;
        try
        {
            return await RunPairsAsync(pairs, engine, answers, notCompiled);
        }
        catch (Exception exception)
        {
            failure = exception.Message.ReplaceLineEndings(" ");
        }

        if (pairs.Count == 1)
        {
            answers[pairs[0]] = Refused + failure;
            return 0;
        }

        var half = pairs.Count / 2;
        return await AnswerAsync([.. pairs.Take(half)], engine, answers, notCompiled) + await AnswerAsync([.. pairs.Skip(half)], engine, answers, notCompiled);
    }

    private static async Task<int> RunPairsAsync(
        IReadOnlyList<(Subject Subject, Cell Cell)> pairs, VBExecutionEngine engine, Dictionary<(Subject, Cell), string> answers, List<string> notCompiled)
    {
        var procedures = pairs.GroupBy(pair => pair.Subject, pair => pair.Cell).Select(group => (Subject: group.Key, Cells: group.ToArray())).ToArray();
        var program = new StringBuilder("Attribute VB_Name = \"Program\"\nOption Explicit\n");
        foreach (var type in new[] { "Integer", "Long", "Double", "Currency", "String", "Date", "Boolean" })
        {
            program.Append($"Private Function Take{type}(ByVal given As {type}) As {type}\nTake{type} = given\nEnd Function\n");
        }

        program.Append("""
            Private Sub Say(ByVal cell As String, ByVal number As Long, ByVal x As Variant)
            If number <> 0 Then
            Debug.Print cell & "|error " & number
            Else
            Debug.Print cell & "|" & TypeName(x) & " " & x
            End If
            End Sub

            """.ReplaceLineEndings("\n"));
        for (var index = 0; index < procedures.Length; index++)
        {
            var (subject, cells) = procedures[index];
            program.Append($"Private Sub Check{index}()\n{subject.Setup}\n")
                .Append("Dim x As Variant, s5 As String, s10 As String, vText As Variant, n5 As Long, d5 As Double, v5 As Variant, vDate As Variant\n")
                .Append("s5 = \"5\"\ns10 = \"10\"\nvText = \"Total\"\nn5 = 5\nd5 = 5\nv5 = 5\nvDate = #1/2/2026#\nOn Error Resume Next\n");
            for (var number = 0; number < cells.Length; number++)
            {
                program.Append($"x = \"none\"\nErr.Clear\n{Written(cells[number], subject, number)}\nSay \"{index}.{number}\", Err.Number, x\n");
            }

            program.Append("End Sub\n");
        }

        program.Append("Public Sub Main()\n");
        for (var index = 0; index < procedures.Length; index++)
        {
            program.Append($"Check{index}\n");
        }

        program.Append("End Sub\n");

        var printed = new Dictionary<string, string>();
        var compiled = 0;
        await InspectAsync(Classes, program.Replace("\n", "\r\n").ToString(), (provider, run, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.Completed, run.Outcome, run.ErrorMessage);
            foreach (var line in run.Output.Select(line => line.Trim()))
            {
                var bar = line.IndexOf('|');
                printed[bar < 0 ? line : line[..bar]] = line[(bar + 1)..];
            }

            if (engine is VBExecutionEngine.Compiled)
            {
                var results = CompiledExecutionTests.ByName(provider);
                for (var index = 0; index < procedures.Length; index++)
                {
                    if (results.TryGetValue($"Check{index}", out var result) && result.Body is not null)
                    {
                        compiled++;
                    }
                    else
                    {
                        var reasons = result?.Reasons.Select(reason => $"{reason.Kind} {reason.Detail}") ?? [];
                        notCompiled.Add($"{procedures[index].Subject.Name}: {string.Join(", ", reasons)}");
                    }
                }
            }

            return Task.CompletedTask;
        }, libraries: new WorkspaceLibraries(["Lab"], new InMemoryLibrarySource(Lab), new CellServer(), true), engine: engine);

        for (var index = 0; index < procedures.Length; index++)
        {
            for (var number = 0; number < procedures[index].Cells.Length; number++)
            {
                answers[(procedures[index].Subject, procedures[index].Cells[number])] = printed.GetValueOrDefault($"{index}.{number}", Refused + "no answer");
            }
        }

        return compiled;
    }

    private static readonly string[] HeldTypes = ["Variant", "String", "Integer", "Double"];

    private static readonly (string Name, string Source)[] Classes =
    [
        .. HeldTypes.Select(type => ($"{type}Box", ClassModule($"{type}Box", "Option Explicit", $"Private mHeld As {type}",
            $"Public Property Get Value() As {type}", "Attribute Value.VB_UserMemId = 0", "    Value = mHeld", "End Property",
            $"Public Sub Hold(ByVal given As {type})", "    mHeld = given", "End Sub"))),
        ("PlainBox", ClassModule("PlainBox", "Option Explicit", "Public Size As Long")),
    ];

    // a shelf gives a cell for each type its default member may be declared to return, as Excel's Range gives a Range, whose default member returns a Variant.
    private static readonly LibraryDescription Lab = new()
    {
        Name = "Lab",
        Classes =
        [
            new ClassDescription
            {
                Name = "Shelf",
                ProgId = "Lab.Shelf",
                IsCreatable = true,
                Members =
                [
                    new MemberDescription
                    {
                        Name = "Hold", Kind = MemberKind.Method,
                        Parameters = [new ParameterDescription { Name = "Given", Type = "Variant", IsByVal = true }],
                    },
                    .. HeldTypes.Select(type => new MemberDescription
                    {
                        Name = $"{type}Range", Kind = MemberKind.PropertyGet, Type = $"{type}Cell",
                        Parameters = [new ParameterDescription { Name = "Address", Type = "String", IsByVal = true }],
                    }),
                ],
            },
            .. HeldTypes.Select(type => new ClassDescription
            {
                Name = $"{type}Cell",
                Members = [new MemberDescription { Name = "Value", Kind = MemberKind.PropertyGet, Type = type, DispId = 0 }],
            }),
        ],
    };

    private sealed class Shelf
    {
        public object? Held { get; set; }
    }

    private sealed record class HeldCell(string ClassName, object? Held);

    private sealed class CellServer : IAutomationServer
    {
        private const string RangeSuffix = "Range";

        public bool IsAvailable => true;

        public object CreateObject(string progId) => new Shelf();

        public object? Invoke(object target, string member, AutomationInvocation invocation, object?[] arguments, bool[] byReference, CultureInfo culture)
        {
            switch (target)
            {
                case Shelf shelf when string.Equals(member, "Hold", StringComparison.OrdinalIgnoreCase):
                    shelf.Held = arguments[0];
                    return null;
                case Shelf shelf when member.EndsWith(RangeSuffix, StringComparison.OrdinalIgnoreCase):
                    return new HeldCell($"{member[..^RangeSuffix.Length]}Cell", shelf.Held);
                case HeldCell cell when member is "[DISPID=0]" || string.Equals(member, "Value", StringComparison.OrdinalIgnoreCase):
                    return cell.Held;
                default:
                    // DISP_E_MEMBERNOTFOUND
                    throw new AutomationException(unchecked((int)0x80020003), $"no member {member}");
            }
        }

        public string? ClassNameOf(object target) => target is HeldCell cell ? $"Lab.{cell.ClassName}" : "Lab.Shelf";

        public bool? IsInstanceOf(object target, string library, string className)
            => string.Equals(ClassNameOf(target), $"{library}.{className}", StringComparison.OrdinalIgnoreCase);

        public void Release(object handle)
        {
        }

        public bool MoveNext(object enumerator, out object? current)
        {
            current = null;
            return false;
        }

        public void Reset(object enumerator)
        {
        }

        public void Advise(object source, IAutomationEventSink sink)
        {
        }

        public void Unadvise(object source)
        {
        }
    }
}
