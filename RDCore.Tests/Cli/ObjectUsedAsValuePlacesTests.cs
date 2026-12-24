using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using System.Reflection;
using static RDCore.Tests.Cli.ObjectValueGrid;

namespace RDCore.Tests.Cli;

/// <summary>
/// An object stands for what its default member returns (<strong>MS-VBAL §5.5.1.2.13</strong>) in the places a value is wanted other than a condition, an
/// operator's operand, a <c>Select Case</c> and a variable (<see cref="ObjectUsedAsValueTests"/>): the bounds of a <c>For</c> and of a <c>ReDim</c>, an index,
/// an element, a field, a property, a function's argument, a printed item; when it holds a <c>Currency</c> or a <c>Decimal</c>; and when its default
/// member returns an object that has one of its own.
/// </summary>
/// <remarks>
/// A cell expects what the same statement gives with the value in a variable, unless it states its answer. The output of a compiled row, passed or failed,
/// lists what it left to the interpreter: a cell on that list proves nothing of compiled code.
/// </remarks>
[TestClass]
[TestCategory("MS-VBAL 5.5.1.2.13 Let-coercion to and from a class")]
public sealed class ObjectUsedAsValuePlacesTests
{
    public TestContext TestContext { get; set; } = null!;

    private const string Bounds = "a For's bounds, an index, a ReDim's bounds";
    private const string Targets = "let to an element, a field and a property, and printed";
    private const string Texts = "string functions";
    private const string Numbers = "date and number functions";
    private const string Operators = "operators and conversions";

    // an error is seen before the statements after it raise their own: the loop is left, and the bound is not read.
    private static Cell For(string header)
        => new($"x = 0\nDim i{{n}} As Long\nFor i{{n}} = {header}\nIf Err.Number <> 0 Then Exit For\nx = x + 1\nIf x > 9 Then Exit For\nNext");

    private static Cell ReDim(string bounds, string answer)
        => new($"Dim r{{n}}() As Long\nReDim r{{n}}({bounds})\nIf Err.Number = 0 Then x = {answer}(r{{n}})");

    private static readonly IReadOnlyDictionary<string, Cell[]> Families = new Dictionary<string, Cell[]>
    {
        [Bounds] =
        [
            For("1 To {o}"), For("{o} To 7"), For("1 To 20 Step {o}"),
            new("Dim c{n} As Variant\nFor c{n} = {o} To 9\nx = TypeName(c{n})\nExit For\nNext"),
            new("Dim a{n}(-1 To 9) As Long\na{n}(5) = 55\na{n}(0) = 1\nx = a{n}({o})"),
            new("Dim a{n}(-1 To 9) As Long\na{n}({o}) = 7\nx = a{n}(5)"),
            new("Dim a{n}(1 To 2, -1 To 9) As Long\na{n}(2, 5) = 25\nx = a{n}(2, {o})"),
            new("Dim a{n} As Variant\na{n} = Array(0, 10, 20, 30, 40, 50, 60)\nx = a{n}({o})"),
            ReDim("1 To {o}", "UBound"), ReDim("{o}", "UBound"), ReDim("{o} To 50000", "LBound"),
        ],
        [Targets] =
        [
            new("Dim a{n}(0 To 1) As Long\na{n}(1) = {o}\nx = a{n}(1)"), new("Dim a{n}(0 To 1) As String\na{n}(1) = {o}\nx = a{n}(1)"),
            new("Dim a{n}(0 To 1) As Variant\na{n}(1) = {o}\nx = a{n}(1)"),
            new("Dim r{n} As Rec\nr{n}.Number = {o}\nx = r{n}.Number"), new("Dim r{n} As Rec\nr{n}.Text = {o}\nx = r{n}.Text"),
            new("Dim r{n} As Rec\nr{n}.Moment = {o}\nx = r{n}.Moment"), new("Dim r{n} As Rec\nr{n}.Anything = {o}\nx = r{n}.Anything"),
            new("Dim t{n} As New Taker\nt{n}.Number = {o}\nx = t{n}.Seen"), new("Dim t{n} As New Taker\nt{n}.Text = {o}\nx = t{n}.Seen"),
            new("Debug.Print \"{id}|\"; {o}"), new("Debug.Print \"{id}|\"; {o}; {p}; \"end\""),
        ],
        [Texts] =
        [
            .. Expressions("Left({o}, 2)", "Right({o}, 2)", "Mid({o}, 2, 1)", "Left$(\"abcdefgh\", {o})", "UCase$({o})", "LCase$({o})", "Trim$({o})",
                "InStr({o}, \"t\")", "InStr(\"a5Total\", {o})", "Replace({o}, \"t\", \"x\")", "StrReverse({o})", "Len(Space$({o}))", "Len(String$({o}, \"a\"))",
                "Val({o})", "StrComp({o}, \"Total\")"),
            new("Dim text{n} As String\ntext{n} = \"abcdefgh\"\nMid(text{n}, {o}, 1) = \"X\"\nx = text{n}"),
        ],
        [Numbers] =
        [
            .. Expressions("Year({o})", "Month({o})", "Day({o})", "Weekday({o})", "DateAdd(\"d\", {o}, #1/2/2026#)", "DateAdd(\"d\", 1, {o})",
                "DateDiff(\"d\", {o}, #1/2/2026#)", "DateSerial(2026, {o}, 1)", "Format$({o}, \"0.0\")", "Abs({o})", "Int({o})", "Sgn({o})", "Sqr({o})"),
        ],
        [Operators] =
        [
            .. Expressions("{o} = 5.5", "{o} = \"5.5\"", "{o} > \"Total\"", "\"Total\" = {o}", "{o} < 6", "{o} = CDec(\"5.123456\")", "{o} = {p}", "{o} = Null",
                "{o} + 1", "{o} * 2", "{o} / 2", "{o} \\ 2", "2 - {o}", "-{o}", "{o} + CDec(1)", "{o} + CCur(1)", "{o} & \"x\"", "Not {o}",
                "TakeLong({o})", "TakeString({o})", "CDbl({o})", "CDec({o})"),
            new("If {o} = \"Total\" Then x = \"then\" Else x = \"else\""),
            new("Select Case {o}\nCase \"Total\"\nx = \"total\"\nCase 5 To 6\nx = \"5 to 6\"\nCase Else\nx = \"else\"\nEnd Select"),
        ],
    };

    // what the default member is declared to return, what it holds, and what is tried with it. A function of the library given an object whose value is Null
    // does not always do as it does with Null itself, so those are not compared with a variable.
    private static readonly IReadOnlyDictionary<string, (string Type, string Literal, string[] Families)> Values
        = new Dictionary<string, (string, string, string[])>
    {
        ["Variant holding 5"] = ("Variant", "5", [Bounds, Targets, Texts, Numbers]),
        ["Variant holding Total"] = ("Variant", "\"Total\"", [Bounds, Targets, Texts, Numbers]),
        ["Variant holding a date"] = ("Variant", "#1/2/2026#", [Bounds, Targets, Texts, Numbers]),
        ["Variant holding Empty"] = ("Variant", "Empty", [Bounds, Targets, Texts, Numbers]),
        ["Variant holding Null"] = ("Variant", "Null", [Bounds, Targets]),
        ["String holding 5"] = ("String", "\"5\"", [Bounds, Targets, Texts, Numbers]),
        ["Currency holding 5.5"] = ("Currency", "5.5", [Bounds, Targets, Operators]),
        ["Variant holding a Currency"] = ("Variant", "CCur(5.5)", [Bounds, Targets, Operators]),
        ["Variant holding a Decimal"] = ("Variant", "CDec(\"5.123456\")", [Bounds, Targets, Operators]),
    };

    private static readonly VBExecutionEngine[] Engines = [VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled];
    private static readonly string[] Sides = [OfTheProject, OfAServer];

    public static IEnumerable<object[]> Grid()
        => from engine in Engines
           from side in Sides
           from value in Values
           from family in value.Value.Families
           select new object[] { family, value.Key, side, engine };

    public static string NameOf(MethodInfo method, object[] row) => $"{row[0]}: {row[2]}, {row[1]}, {row[3]}";

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DynamicData(nameof(Grid), DynamicDataDisplayName = nameof(NameOf))]
    public Task AnObject_StandsForTheValueOfItsDefaultMember(string family, string value, string side, VBExecutionEngine engine)
        => AssertCells(SubjectsOf(side, Values[value].Type, Values[value].Literal), Families[family], engine, TestContext);

    public static IEnumerable<object[]> NestedGrid()
        => from engine in Engines
           from side in Sides
           from literal in new[] { "5", "\"Total\"" }
           from family in new[] { Bounds, Targets, Operators }
           select new object[] { family, literal, side, engine };

    public static string NestedNameOf(MethodInfo method, object[] row) => $"{row[0]}: {row[2]} that returns an object, {row[1]}, {row[3]}";

    // MS-VBAL §5.5.1.2.13: the simple data value of an object whose default member returns an object is that object's.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DynamicData(nameof(NestedGrid), DynamicDataDisplayName = nameof(NestedNameOf))]
    public Task AnObjectWhoseDefaultMemberReturnsAnObject_StandsForTheValueOfThatOne(string family, string literal, string side, VBExecutionEngine engine)
        => AssertCells(NestedSubjectsOf(side, literal), Families[family], engine, TestContext);

    // Nothing has no value to give: error 91. An object with no default member: error 438. One whose default member takes an argument: error 450.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("91", VBExecutionEngine.Interpreter)]
    [DataRow("91", VBExecutionEngine.Compiled)]
    [DataRow("438", VBExecutionEngine.Interpreter)]
    [DataRow("438", VBExecutionEngine.Compiled)]
    [DataRow("450", VBExecutionEngine.Interpreter)]
    [DataRow("450", VBExecutionEngine.Compiled)]
    public Task AnObjectWithNoValue_IsAnError(string number, VBExecutionEngine engine)
    {
        static Subject Bare(string name, string expression, string setup) => new(name, expression, "p", setup, IsLate: true, Twin: null);
        Subject[] subjects = number switch
        {
            "91" =>
            [
                Bare("Nothing in a class variable", "h", "Dim h As VariantBox"),
                Bare("Nothing in an Object", "o", "Dim o As Object"),
                Bare("Nothing in a Variant", "v", "Dim v As Variant\nSet v = Nothing"),
            ],
            "438" =>
            [
                Bare("no default member, class variable", "h", "Dim h As New PlainBox"),
                Bare("no default member, Object", "o", "Dim o As Object\nSet o = New PlainBox"),
                Bare("no default member, Variant", "v", "Dim v As Variant\nSet v = New PlainBox"),
            ],
            // in a variable of its class, it is a compile error.
            _ =>
            [
                Bare("a Collection in an Object", "o", "Dim o As Object\nSet o = New Collection"),
                Bare("a Collection in a Variant", "v", "Dim v As Variant\nSet v = New Collection"),
            ],
        };
        Cell[] places =
        [
            For("1 To {o}"), ReDim("1 To {o}", "UBound"), new("Dim a{n}(0 To 9) As Long\nx = a{n}({o})"),
            new("Dim a{n}(0 To 1) As Long\na{n}(1) = {o}\nx = a{n}(1)"), new("Dim r{n} As Rec\nr{n}.Text = {o}\nx = r{n}.Text"),
            new("Dim t{n} As New Taker\nt{n}.Number = {o}\nx = t{n}.Seen"),
            new("Dim text{n} As String\ntext{n} = \"abc\"\nMid(text{n}, {o}, 1) = \"X\"\nx = text{n}"),
            .. Expressions("{o} = \"Total\"", "{o} + 1", "{o} & \"x\"", "-{o}", "TakeLong({o})", "CStr({o})"),
            new("If {o} Then x = 1"), new("Select Case {o}\nCase 5\nx = 1\nEnd Select"),
        ];

        return AssertCells(subjects, [.. places.Select(cell => Is(cell.Code, $"error {number}"))], engine, TestContext);
    }
}
