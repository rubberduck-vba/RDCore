using RDCore.SDK.Runtime.Abstract.Execution;
using System.Reflection;
using static RDCore.Tests.Cli.ObjectValueGrid;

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
    public TestContext TestContext { get; set; } = null!;

    private const string HoldingNull = "Variant holding Null";
    private const string HoldingTheText5 = "String holding 5";
    private const string ACaseOfAVariant = "Select Case v5\nCase {o}\nx = \"case\"\nCase Else\nx = \"else\"\nEnd Select";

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
            new(ACaseOfAVariant),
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
        [HoldingTheText5] = ("String", "\"5\""),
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
        => AssertCells(SubjectsOf(side, Values[value].Type, Values[value].Literal), [.. CellsOf(family, value)], engine, TestContext);

    // If and ElseIf raise error 94 for an object whose value is Null, where a variable that holds Null is no error and the condition is not met (MS-VBA,
    // observed in Excel 16.0.20625). An object given as a Case of a Variant is a Variant's even in a variable of its class, where a String variable that
    // holds "5" matches the number (observed in Excel too).
    private static IEnumerable<Cell> CellsOf(string family, string value) => value switch
    {
        HoldingNull => Families[family].Select(cell => cell.Code.Contains("If {o} Then", StringComparison.Ordinal) ? Is(cell.Code, "error 94") : cell),
        HoldingTheText5 => Families[family].Select(cell => cell.Code == ACaseOfAVariant ? Is(cell.Code, "String else") : cell),
        _ => Families[family],
    };

    // the comparisons are MS-VBA's answers for an object of a class of the project, and for a Range holding the number; the dates are its answers for a
    // variable of the default member's declared type and for a Variant. The sum past an Integer is MS-VBA's answer for a class
    // variable and for an Object; RD-VBA gives a Variant that holds the object the Long it gives an Object.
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
            [Is("Dim day As Date\nday = {o}\nx = day", "error 13"), Is("x = CDate({o})", "error 13"), Is("x = TakeDate({o})", "error 13"),
                Is("x = Year({o})", "error 13")]),
        ["Double holding a number past the dates"] = ("Double", "3000000",
        [
            new("Dim day As Date\nday = {o}\nx = day", "error 6", "error 13"), new("x = CDate({o})", "error 6", "error 13"),
            new("x = TakeDate({o})", "error 6", "error 13"), Is("x = Year({o})", "error 13"),

            // the error is the inner CDate's, whose argument decides it.
            new("x = CDate(IIf(True, CDate({o}), 1))", "error 6", "error 13"),
        ]),
        ["the text 5 as a Case"] = ("String", "\"5\"",
            [Is("Select Case v5\nCase {o}\nx = \"yes\"\nCase Else\nx = \"else\"\nEnd Select", "String else")]),
        ["5 as a Case"] = ("Variant", "5",
        [
            Is("Select Case 5\nCase {o}\nx = \"yes\"\nCase Else\nx = \"else\"\nEnd Select", "String yes"),
            Is("Select Case \"Total\"\nCase {o}\nx = \"yes\"\nCase Else\nx = \"else\"\nEnd Select", "String else"),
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
        => AssertCells(SubjectsOf(side, Known[value].Type, Known[value].Literal), Known[value].Cells, engine, TestContext);

    // a few of the known answers, in groups small enough for continuous integration.
    private static readonly IReadOnlyDictionary<string, (string Type, string Literal, Cell[] Cells)> Few = new Dictionary<string, (string, string, Cell[])>
    {
        ["5 compared with text"] = ("Variant", "5",
            [Is("x = ({o} = \"Total\")", "Boolean False"), Is("If {o} = \"Total\" Then x = \"yes\" Else x = \"no\"", "String no")]),
        ["5 as a selector"] = ("Variant", "5",
            [Is("Select Case {o}\nCase \"Total\"\nx = \"total\"\nCase 5\nx = \"five\"\nCase Else\nx = \"else\"\nEnd Select", "String five")]),
        ["Total compared with a number"] = ("Variant", "\"Total\"", [Is("x = ({o} = 5)", "Boolean False"), Is("x = (5 < {o})", "Boolean True")]),
        ["an Integer that overflows"] = ("Integer", "32767", [new("x = ({o} + 1)", "error 6", "Long 32768")]),
        ["the text 20 as a selector"] = ("String", "\"20\"",
        [
            new("Select Case {o}\nCase 1 To 9\nx = \"yes\"\nCase Else\nx = \"else\"\nEnd Select", "String yes", "String else"),
            new("Select Case {o}\nCase Is > 4\nx = \"yes\"\nCase Else\nx = \"else\"\nEnd Select", "String else", "String yes"),
        ]),
        ["the text Total as a selector"] = ("String", "\"Total\"",
        [
            Is("Select Case {o}\nCase 1 To 9\nx = \"yes\"\nCase Else\nx = \"else\"\nEnd Select", "String else"),
            Is("Select Case {o}\nCase Is > 4\nx = \"yes\"\nCase Else\nx = \"else\"\nEnd Select", "String yes"),
            Is("Select Case {o}\nCase 5\nx = \"yes\"\nCase Else\nx = \"else\"\nEnd Select", "String else"),
        ]),
        ["a number past the dates"] = ("Double", "3000000",
        [
            new("x = CDate({o})", "error 6", "error 13"), new("Dim day As Date\nday = {o}\nx = day", "error 6", "error 13"),
            Is("x = Year({o})", "error 13"),
        ]),
    };

    public static IEnumerable<object[]> FewGrid()
        => from engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled }
           from side in new[] { OfTheProject, OfAServer }
           from cells in Few.Keys
           select new object[] { cells, side, engine };

    public static string FewNameOf(MethodInfo method, object[] row) => $"{row[0]}: {row[1]}, {row[2]}";

    [TestMethod]
    [DynamicData(nameof(FewGrid), DynamicDataDisplayName = nameof(FewNameOf))]
    public Task AnObject_GivesAFewOfTheKnownAnswers(string cells, string side, VBExecutionEngine engine)
        => AssertCells(SubjectsOf(side, Few[cells].Type, Few[cells].Literal), Few[cells].Cells, engine, TestContext);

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
            ], engine, TestContext);
    }
}
