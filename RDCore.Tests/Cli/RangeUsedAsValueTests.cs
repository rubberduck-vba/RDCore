using RDCore.SDK.Runtime.Abstract.Execution;
using System.Reflection;
using static RDCore.Tests.Cli.ObjectValueGrid;

namespace RDCore.Tests.Cli;

/// <summary>
/// What MS-VBA answers for a <c>Range</c> used as a value (<strong>MS-VBAL §5.5.1.2.13</strong>), observed in Excel 16.0.20625, 64-bit: with the cell
/// written <c>Range("A1")</c>, in an <c>Object</c> and in a <c>Variant</c>, which all answer the same; and for a class of the project whose default member
/// is declared of another type, or returns an object. The automation server of <see cref="ObjectValueGrid"/> stands in for the <c>Range</c>.
/// </summary>
/// <remarks>
/// Every cell states its answer. A date is compared as a date, not as its text, which is written in the culture. The groups are
/// <see cref="TestCategories.Slow"/>; continuous integration runs a few of the cells.
/// </remarks>
[TestClass]
[TestCategory("MS-VBAL 5.5.1.2.13 Let-coercion to and from a class")]
public sealed class RangeUsedAsValueTests
{
    public TestContext TestContext { get; set; } = null!;

    private const string Five = "5#";
    private const string Total = "\"Total\"";
    private const string ADate = "#1/2/2026#";
    private const string NotAvailable = "CVErr(2042)";
    private const string Mismatch = "error 13";

    private static IEnumerable<Cell> Are(string expected, params string[] expressions) => expressions.Select(expression => Is($"x = ({expression})", expected));

    private static IEnumerable<Cell> AreTrue(params string[] expressions) => Are("Boolean True", expressions);

    private static IEnumerable<Cell> AreFalse(params string[] expressions) => Are("Boolean False", expressions);

    private static Cell IsDate(string expression, string literal) => Is($"x = {expression}\nx = TypeName(x) & \" \" & (x = {literal})", "String Date True");

    // x is what a variable of the type holds once the object is assigned to it.
    private static Cell Let(string type, string expected) => Is($"Dim to{{n}} As {type}\nto{{n}} = {{o}}\nx = to{{n}}", expected);

    private static string Case(string selector, string clause) => $"Select Case {selector}\nCase {clause}\nx = \"yes\"\nCase Else\nx = \"else\"\nEnd Select";

    // the selects and the condition, in the order of the answers.
    private static IEnumerable<Cell> Conditions(params string[] answers) => new[]
    {
        "Select Case {o}\nCase \"Total\"\nx = \"total\"\nCase \"A\" To \"Z\"\nx = \"A to Z\"\nCase 1 To 9\nx = \"1 to 9\"\nCase Is > 1000\nx = \"big\"\n"
            + "Case Else\nx = \"else\"\nEnd Select",
        Case("{o}", "1 To 9"), Case("{o}", "Is > \"4\""), Case("5", "{o}"), Case("\"Total\"", "{o}"),
        "Select Case {o}\nCase \"Total\"\nx = \"total\"\nCase Is > 4\nx = \"over 4\"\nCase Else\nx = \"else\"\nEnd Select",
        "If {o} Then x = \"then\" Else x = \"else\"",
    }.Zip(answers, Is);

    // x is what the expression makes of k{n}, a Variant the object is assigned to.
    private static Cell Read(string expression, string expected) => Is($"Dim k{{n}} As Variant\nk{{n}} = {{o}}\nx = {expression}", expected);

    // where the program goes on once the error of a condition, a selector or a bound is skipped.
    private const string IfGoesOn = "If {o} Then\nx = \"then\"\nElse\nx = \"else\"\nEnd If\nErr.Clear";
    private const string SelectGoesOn = "Select Case {o}\nCase \"Total\"\nx = \"total\"\nCase 5\nx = \"5\"\nCase 1 To 20\nx = \"1 to 20\"\n"
        + "Case Else\nx = \"else\"\nEnd Select\nErr.Clear";
    private const string ForGoesOn = "Dim i{n} As Long\nx = 0\nFor i{n} = 1 To {o}\nx = x + 1\nIf x >= 50 Then Exit For\nNext\nErr.Clear";

    // what an Error and an array both refuse, and what runs next.
    private static readonly Cell[] RefusedAsAnOperand =
    [
        .. Are(Mismatch, "{o} = \"Total\"", "\"Total\" = {o}", "{o} < \"Z\"", "\"Z\" > {o}", "{o} = 5", "5 = {o}", "{o} < 10", "10 > {o}",
            "{o} + 1", "1 + {o}", "{o} + \"x\"", "\"x\" + {o}", "{o} & \"x\"", "\"x\" & {o}", "Format({o}, \"0.0\")"),
        Let("Long", Mismatch), Let("Double", Mismatch), Let("String", Mismatch),
        Is(IfGoesOn.Replace("\nErr.Clear", string.Empty), Mismatch), Is(IfGoesOn, "String then"),
        Is(SelectGoesOn.Replace("\nErr.Clear", string.Empty), Mismatch), Is(SelectGoesOn, "String total"),
        Is(ForGoesOn.Replace("\nErr.Clear", string.Empty), Mismatch), Is(ForGoesOn, "Integer 1"),
    ];

    // the value of a block of cells: an array of two dimensions, each from 1.
    private static readonly Cell[] ReadAsAnArray =
    [
        Read("TypeName(k{n})", "String Variant()"), Read("LBound(k{n}, 1)", "Long 1"), Read("LBound(k{n}, 2)", "Long 1"),
        Read("UBound(k{n}, 1)", "Long 2"), Read("UBound(k{n}, 2)", "Long 2"), Read("k{n}(1, 1)", "Double 1"), Read("k{n}(1, 2)", "String Total"),
        Read("TypeName(k{n}(2, 1)) & \" \" & (k{n}(2, 1) = #1/2/2026#)", "String Date True"),
        Read("TypeName(k{n}(2, 2)) & \" \" & CStr(k{n}(2, 2))", "String Error Error 2042"), Read("k{n}(0, 0)", "error 9"),
    ];

    // what each conversion, parameter and variable makes of the value; a type's answer is an error, or the value it has.
    private static IEnumerable<Cell> Conversions(string integer, string text, string boolean)
        => new[]
        {
            ("Integer", "CInt", integer), ("Long", "CLng", integer), ("Double", "CDbl", integer), ("Currency", "CCur", integer),
            ("String", "CStr", text), ("Boolean", "CBool", boolean),
        }.SelectMany(row =>
        {
            var expected = row.Item3.StartsWith("error", StringComparison.Ordinal) ? row.Item3 : $"{row.Item1} {row.Item3}".Trim();
            return new[] { Is($"x = Take{row.Item1}({{o}})", expected), Is($"x = {row.Item2}({{o}})", expected), Let(row.Item1, expected) };
        });

    private static readonly IReadOnlyDictionary<string, (string Literal, Cell[] Cells)> Cells = new Dictionary<string, (string, Cell[])>
    {
        ["5, compared"] = (Five,
        [
            .. AreTrue("{o} < \"Total\"", "{o} <> \"Total\"", "\"Total\" > {o}", "{o} = s5", "{o} < vText", "{o} = 5", "{o} < 10.5", "{o} = CDec(5)",
                "{o} < #1/2/2026#", "{o} = {p}", "5 = {o}", "\"10\" < {o}"),
            .. AreFalse("{o} = \"Total\"", "\"Total\" = {o}", "{o} = vText", "{o} = #1/2/2026#", "{o} = True", "{o} = Empty", "{o} < {p}", "Empty = {o}"),
            .. Are("Null", "{o} = Null", "Null = {o}"),
        ]),
        ["Total, compared"] = (Total,
        [
            .. AreTrue("{o} > 5", "5 < {o}", "{o} < \"Z\"", "{o} = vText", "{o} > v5"),
            .. AreFalse("{o} = \"TOTAL\"", "{o} = #1/2/2026#", "{o} = True", "{o} = Empty", "{o} = {p}"),
        ]),
        ["a date, compared"] = (ADate,
        [
            .. AreTrue("{o} = #1/2/2026#", "{o} > #1/1/2026#", "{o} = 46024", "{o} = vDate"),

            // a text that the culture does not write the date as.
            .. AreFalse("{o} = \"Total\"", "{o} = \"2026-01-02\""),
        ]),
        ["True, compared"] = ("True", [.. AreTrue("{o} = True", "{o} = -1", "{o} = \"True\""), .. AreFalse("{o} = \"Total\"")]),
        ["blank, compared"] = ("Empty",
        [
            .. AreTrue("{o} = Empty", "{o} = False", "{o} < 1", "{o} < \"a\"", "{o} = \"\"", "{o} = 0"),
            .. AreFalse("{o} = #1/2/2026#", "{o} = \"Total\""), .. Are("Null", "{o} = Null"),
        ]),

        ["5, conditions"] = (Five,
        [
            .. Conditions("String 1 to 9", "String yes", "String yes", "String yes", "String else", "String over 4", "String then"),
            Is("x = IIf({o}, \"t\", \"f\")", "String t"), Is("x = IIf({o} = \"Total\", \"t\", \"f\")", "String f"),
        ]),
        ["Total, conditions"] = (Total,
            [.. Conditions("String total", "String else", "String yes", Mismatch, "String yes", "String total", Mismatch)]),
        ["a date, conditions"] = (ADate,
            [.. Conditions("String big", "String else", "String else", "error 6", "String else", "String over 4", "String then")]),
        ["blank, conditions"] = ("Empty",
            [.. Conditions("String else", "String else", "String else", "String else", "String else", "String else", "String else")]),
        ["True, conditions"] = ("True",
            [.. Conditions("String A to Z", "String else", "String yes", "String else", "String else", "String else", "String then")]),

        ["5, operators"] = (Five,
        [
            .. Are("Double 7", "{o} + 2", "{o} + \"2\""), .. Are("Double -3", "2 - {o}"), .. Are("Double 25", "{o} * {p}", "{o} ^ 2"),
            .. Are("Double 2.5", "{o} / 2"), .. Are("Long 2", "{o} \\ 2"), .. Are("Long 1", "{o} Mod 2"), .. Are("Double -5", "-{o}"),
            .. Are(Mismatch, "{o} + \"a\""), .. Are("Null", "{o} + Null"), .. Are("String 5x", "{o} & \"x\""), .. Are("String x5", "\"x\" & {o}"),
            .. Are("String 55", "{o} & {p}"), .. Are("String 5", "{o} & Null"), .. AreTrue("{o} Like \"5\""), .. Are("Long -6", "Not {o}"),
            .. Are("Long 4", "{o} And 6", "{o} Xor 1"), .. Are("Long 5", "{o} Or Null"),
        ]),
        ["Total, operators"] = (Total,
        [
            .. Are(Mismatch, "{o} + 1", "{o} + {p}", "Not {o}", "-{o}"), .. Are("String Totalx", "{o} + \"x\""), .. Are("String Total1", "{o} & 1"),
            .. AreTrue("{o} Like \"T*\"", "\"Total\" Like {o}"),
        ]),
        ["a date, operators"] = (ADate,
            [IsDate("{o} + 1", "#1/3/2026#"), IsDate("-{o}", "#12/26/1773#"), .. Are("Double 0", "{o} - {o}"), .. AreTrue("({o} & \"\") = CStr(#1/2/2026#)")]),
        ["blank, operators"] = ("Empty",
        [
            .. Are("Integer 1", "{o} + 1"), .. Are("String x", "{o} + \"x\"", "{o} & \"x\""), .. Are("Integer 0", "-{o}", "{o} + {o}"),
            .. Are("Integer -1", "Not {o}"),
        ]),

        ["5, converted"] = (Five,
        [
            .. Conversions("5", "5", "True"), IsDate("CDate({o})", "#1/4/1900#"), IsDate("TakeDate({o})", "#1/4/1900#"),
            Is("x = CDec({o})", "Decimal 5"), Is("x = CVar({o})", "Double 5"), Let("Variant", "Double 5"),
        ]),
        ["Total, converted"] = (Total,
        [
            .. Conversions(Mismatch, "Total", Mismatch), .. new[] { "CDate", "TakeDate", "CDec" }.Select(function => Is($"x = {function}({{o}})", Mismatch)),
            Is("x = CVar({o})", "String Total"), Let("Date", Mismatch), Let("Variant", "String Total"),
        ]),
        ["blank, converted"] = ("Empty",
        [
            .. Conversions("0", "", "False"), IsDate("CDate({o})", "#12/30/1899#"), IsDate("TakeDate({o})", "#12/30/1899#"),
            Is("x = CVar({o})", "Empty"), Let("Variant", "Empty"),
        ]),

        ["5, functions"] = (Five,
        [
            .. Are("String 5", "Left({o}, 2)", "UCase$({o})", "Replace({o}, \"t\", \"x\")"), .. Are("String", "Mid({o}, 2, 2)"),
            .. Are("Long 0", "InStr({o}, \"t\")"), .. Are("Double 5", "Abs({o})", "Round({o}, 1)", "Int({o})", "Val({o})"),
            .. Are("String 5.0", "Format({o}, \"0.0\")"), .. Are("Integer 1900", "Year({o})"), .. AreTrue("IsNumeric({o})"),
            .. AreFalse("IsDate({o})", "IsEmpty({o})", "IsNull({o})"), .. Are("Long 5", "VarType({o})"),
        ]),
        ["Total, functions"] = (Total,
        [
            .. Are("String To", "Left({o}, 2)"), .. Are("String TOTAL", "UCase$({o})"), .. Are("String ot", "Mid({o}, 2, 2)"),
            .. Are("Long 3", "InStr({o}, \"t\")"), .. Are("String Toxal", "Replace({o}, \"t\", \"x\")"),
            .. Are(Mismatch, "Abs({o})", "Round({o}, 1)", "Int({o})", "Year({o})"), .. Are("Double 0", "Val({o})"),
            .. Are("String Total", "Format({o}, \"0.0\")"), .. AreFalse("IsNumeric({o})", "IsDate({o})", "IsEmpty({o})", "IsNull({o})"),
            .. Are("Long 8", "VarType({o})"),
        ]),
        ["a date, functions"] = (ADate,
        [
            .. AreTrue("Left({o}, 2) = Left(CStr(#1/2/2026#), 2)", "Replace({o}, \"2\", \"x\") = Replace(CStr(#1/2/2026#), \"2\", \"x\")", "IsDate({o})"),
            IsDate("Abs({o})", ADate), IsDate("Round({o}, 1)", ADate), IsDate("Int({o})", ADate),
            .. Are("String 46024.0", "Format({o}, \"0.0\")"), .. Are("Integer 2026", "Year({o})"),
            .. AreFalse("IsNumeric({o})", "IsEmpty({o})", "IsNull({o})"), .. Are("Long 7", "VarType({o})"),
        ]),
        ["blank, functions"] = ("Empty",
        [
            .. Are("String", "Left({o}, 2)", "UCase$({o})", "Mid({o}, 2, 2)", "Replace({o}, \"t\", \"x\")", "Format({o}, \"0.0\")"),
            .. Are("Long 0", "InStr({o}, \"t\")", "VarType({o})"), .. Are("Integer 0", "Abs({o})", "Round({o}, 1)", "Int({o})"),
            .. Are("Double 0", "Val({o})"), .. Are("Integer 1899", "Year({o})"), .. AreTrue("IsNumeric({o})", "IsEmpty({o})"),
            .. AreFalse("IsDate({o})", "IsNull({o})"),
        ]),
        ["the date of 5, functions"] = ("#1/4/1900#",
        [
            IsDate("Abs({o})", "#1/4/1900#"), IsDate("DateAdd(\"d\", {o}, #1/2/2026#)", "#1/7/2026#"), IsDate("Choose(1, {o}, 2)", "#1/4/1900#"),
            .. Are("String aaaaa", "String$({o}, \"a\")"), .. AreTrue("Space$({o}) & \"x\" = \"     x\""), .. Are("String A", "Chr$({o} + 60)"),
        ]),

        ["5, indexes, bounds and places"] = (Five,
        [
            Is("Dim a{n}(0 To 9) As Long\na{n}(5) = 55\nx = a{n}({o})", "Long 55"), Is("Dim a{n}(0 To 9) As Long\na{n}({o}) = 7\nx = a{n}(5)", "Long 7"),

            // the fifth member, and not the one with the key "5".
            Is("Dim c{n} As New Collection, i{n} As Long\nFor i{n} = 1 To 7\nc{n}.Add i{n} * 10, CStr(8 - i{n})\nNext\nx = c{n}({o})", "Long 50"),
            Is("Dim c{n} As New Collection, i{n} As Long\nFor i{n} = 1 To 7\nc{n}.Add i{n} * 10\nNext\nc{n}.Remove {o}\nx = c{n}(5)", "Long 60"),
            Is("Dim i{n} As Long\nx = 0\nFor i{n} = 1 To {o}\nx = x + 1\nNext", "Integer 5"),
            Is("Dim i{n} As Long\nx = 0\nFor i{n} = {o} To 7\nx = x + 1\nNext", "Integer 3"),
            Is("Dim i{n} As Long\nx = 0\nFor i{n} = 1 To 20 Step {o}\nx = x + 1\nNext", "Integer 4"),
            Is("Dim r{n}() As Long\nReDim r{n}(1 To {o})\nx = UBound(r{n})", "Long 5"),
            Is("Dim a{n}(0 To 1) As Variant\na{n}(1) = {o}\nx = TypeName(a{n}(1))", "String Double"),
            Is("Dim r{n} As Rec\nr{n}.Number = {o}\nx = r{n}.Number", "Long 5"), Is("Dim r{n} As Rec\nr{n}.Text = {o}\nx = r{n}.Text", "String 5"),
            Is("Dim r{n} As Rec\nr{n}.Anything = {o}\nx = TypeName(r{n}.Anything)", "String Double"),
            Is("Dim t{n} As New Taker\nt{n}.Number = {o}\nx = t{n}.Seen", "Long 5"),

            // a Variant parameter is given the object itself.
            Is("Dim t{n} As New Taker\nt{n}.Anything = {o}\nx = t{n}.Seen", "Boolean True"),
            Is("Dim text{n} As String\ntext{n} = \"abcdefgh\"\nMid(text{n}, {o}, 1) = \"X\"\nx = text{n}", "String abcdXfgh"),
        ]),
        ["Total, an index and a bound"] = (Total,
        [
            Is("Dim a{n}(0 To 9) As Long\nx = a{n}({o})", Mismatch),
            Is("Dim i{n} As Long\nFor i{n} = 1 To {o}\nIf Err.Number <> 0 Then Exit For\nNext", Mismatch),
            Is(IfGoesOn, "String then"), Is(ForGoesOn, "Integer 1"),
        ]),
        ["blank, an index"] = ("Empty", [Is("Dim a{n}(0 To 9) As Long\na{n}(0) = 3\nx = a{n}({o})", "Long 3")]),

        // the answers for an Error and for a block of cells were recorded with an Object.
        ["#N/A, refused"] = (NotAvailable, RefusedAsAnOperand),
        ["#N/A, read"] = (NotAvailable,
        [
            Read("TypeName(k{n}) & \" \" & CStr(k{n})", "String Error Error 2042"),
            .. AreTrue("CVErr(2042) = {o}", "{o} = CVErr(2042)", "IsError({o})"), .. AreFalse("{o} = CVErr(2015)", "IsEmpty({o})", "IsArray({o})"),
            Read("({o} = k{n})", "Boolean True"), Read("(k{n} = {o})", "Boolean True"), Read("(k{n} = CVErr(2042))", "Boolean True"),
            Read("IsError(k{n})", "Boolean True"), Read("IsEmpty(k{n})", "Boolean False"), Read("IsArray(k{n})", "Boolean False"),
        ]),
    };

    public static IEnumerable<object[]> Grid()
        => from engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled }
           from cells in Cells.Keys
           select new object[] { cells, engine };

    public static string NameOf(MethodInfo method, object[] row) => $"{method.Name}: {row[0]}, {row[1]}";

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DynamicData(nameof(Grid), DynamicDataDisplayName = nameof(NameOf))]
    public Task ARange_IsTheValueOfItsCell(string group, VBExecutionEngine engine)
        => AssertCells(SubjectsOf(OfAServer, "Variant", Cells[group].Literal), Cells[group].Cells, engine, TestContext);

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public Task ABlockOfCells_IsTheArrayOfItsValues(VBExecutionEngine engine)
        => AssertCells(SubjectsOf(OfAServer, "Variant", "Empty", FourCells),
            [
                .. RefusedAsAnOperand, .. ReadAsAnArray, Read("({o} = k{n})", Mismatch), Read("(k{n} = {o})", Mismatch),
                .. AreTrue("IsArray({o})"), .. AreFalse("IsError({o})", "IsEmpty({o})"),
                Read("IsArray(k{n})", "Boolean True"), Read("IsError(k{n})", "Boolean False"), Read("IsEmpty(k{n})", "Boolean False"),
            ], engine, TestContext);

    // the default member is declared of a type, which the value has in a class variable and not in an Object or a Variant.
    private static readonly IReadOnlyDictionary<string, (string Type, string Literal, Cell[] Cells)> Declared = new Dictionary<string, (string, string, Cell[])>
    {
        ["a String member, Total"] = ("String", Total,
        [
            new("x = ({o} = 5)", Mismatch, "Boolean False"), .. AreTrue("{o} > v5", "{o} = vText"), .. Are(Mismatch, "{o} + 1"),
            .. Are("String Total1", "{o} & 1"),
        ]),
        ["a String member, 5"] = ("String", "\"5\"",
        [
            .. AreTrue("{o} = 5"), new("x = ({o} = v5)", "Boolean True", "Boolean False"), .. AreFalse("5 < {o}"), .. Are("Double 6", "{o} + 1"),
            .. Are("String 51", "{o} + \"1\""),
        ]),
        ["an Integer member, 5"] = ("Integer", "5",
        [
            new("x = ({o} = \"5.0\")", "Boolean True", "Boolean False"), .. AreTrue("{o} < vText"),
            new("x = ({o} > \"10\")", "Boolean False", "Boolean True"), new(Case("{o}", "\"Total\""), Mismatch, "String else"),
        ]),
        ["an Integer member, 32767"] = ("Integer", "32767",
            [new("x = ({o} * 2)", "error 6", "Long 65534"), new("x = ({o} + {o})", "error 6", "Long 65534")]),
        ["a Long member, 2147483647"] = ("Long", "2147483647", [new("x = ({o} + 1)", "error 6", "Double 2147483648")]),
    };

    public static IEnumerable<object[]> DeclaredGrid()
        => from engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled }
           from cells in Declared.Keys
           select new object[] { cells, engine };

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DynamicData(nameof(DeclaredGrid), DynamicDataDisplayName = nameof(NameOf))]
    public Task AnObject_HasTheTypeOfItsDefaultMember_InAClassVariableOnly(string group, VBExecutionEngine engine)
        => AssertCells(SubjectsOf(OfTheProject, Declared[group].Type, Declared[group].Literal), Declared[group].Cells, engine, TestContext);

    // a Variant is given the object the default member returned; everything else reads that object's value in turn. MS-VBA loses the operation in h + 1 and
    // h & "x", which give 5 there, and raises 13 for v + 1 and -v of a Variant that holds the object; RD-VBA computes them all.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public Task AnObjectWhoseDefaultMemberReturnsAnObject(VBExecutionEngine engine)
    {
        Cell[] five =
        [
            .. AreFalse("{o} = \"Total\""), .. AreTrue("{o} = 5", "\"Total\" > {o}"), .. Are("Integer -5", "-{o}"), .. Are("Integer 6", "{o} + 1"),
            .. Are("String 5x", "{o} & \"x\""), Is(Case("{o}", "5"), "String yes"), Let("Long", "Long 5"), Is("x = TakeLong({o})", "Long 5"),
            Is("x = CStr({o})", "String 5"), Is("Dim a{n}(0 To 9) As Long\na{n}(5) = 55\nx = a{n}({o})", "Long 55"),
            Is("Dim k{n} As Variant\nk{n} = {o}\nx = TypeName(k{n})", "String VariantBox"),
        ];
        Cell[] total = [.. AreFalse("{o} = 5"), .. AreTrue("{o} = \"Total\""), .. Are(Mismatch, "{o} + 1")];
        return AssertPairs(
            [
                .. from subject in NestedSubjectsOf(OfTheProject, "5") from cell in five select (subject, cell),
                .. from subject in NestedSubjectsOf(OfTheProject, Total) from cell in total select (subject, cell),
            ], engine, TestContext);
    }

    // a default member that returns a Collection, whose own default member takes an argument.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public Task AnObjectWhoseDefaultMemberReturnsACollection(VBExecutionEngine engine)
        => AssertCells(
            [new("Object", "o", "p", "Dim o As Object\nSet o = New OuterObjectBox\nSet o.Inner = New Collection", IsLate: true, Twin: null)],
            [
                Let("Long", "error 450"), Is("Dim k{n} As Variant\nk{n} = {o}\nx = TypeName(k{n})", "String Collection"), .. Are("error 438", "1 + {o}"),
                Is("Dim w{n} As Variant\nSet w{n} = {o}\nx = 1 + w{n}", Mismatch),
                Is("If {o} Then x = 1", Mismatch), .. Are("error 450", "{o} = 1", "{o} & \"x\""),
                Is("Dim h{n} As New OuterVariantBox\nSet h{n}.Inner = New Collection\nx = 1 + h{n}", "error 438"),
                Is("Dim h{n} As New OuterVariantBox\nSet h{n}.Inner = New Collection\nx = (h{n} < 1)", "error 450"),
            ], engine, TestContext);

    // the error depends on the operator, and not on the side the object is on: for a variable of its class and for an Object, and not for a Variant.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public Task AnObjectWhoseDefaultMemberReturnsACollection_IsTheErrorOfTheOperator(VBExecutionEngine engine)
    {
        const string made = "Dim h As New OuterVariantBox\nSet h.Inner = New Collection";
        string[] compared = ["{o} = 1", "1 = {o}", "{o} <> 1", "{o} < 1", "{o} Like \"a\"", "{o} & \"x\"", "\"x\" & {o}"];
        string[] computed =
        [
            "{o} + 1", "1 + {o}", "{o} - 1", "1 - {o}", "{o} * 2", "{o} / 2", "{o} \\ 2", "{o} Mod 2", "{o} ^ 2", "{o} And 1", "1 Or {o}", "Not {o}", "-{o}",
        ];

        // by the same rule: no answer of MS-VBA was recorded for these.
        string[] comparedToo = ["{o} > 1", "{o} <= 1", "{o} >= 1"];
        string[] computedToo = ["{o} Xor 1", "{o} Eqv 1", "{o} Imp 1"];

        Cell condition = Is("If {o} Then x = 1", Mismatch);
        Cell[] byOperator = [.. Are("error 450", [.. compared, .. comparedToo]), .. Are("error 438", [.. computed, .. computedToo]), condition];
        Cell[] always13 = [.. Are(Mismatch, [.. compared, .. computed]), condition];
        Subject inAVariant = new("Variant", "v", "p", $"{made}\nDim v As Variant\nSet v = h", IsLate: true, Twin: null);
        return AssertPairs(
            [
                .. from subject in new Subject[]
                   {
                       new("class variable", "h", "p", made, IsLate: true, Twin: null),
                       new("Object", "o", "p", $"{made}\nDim o As Object\nSet o = h", IsLate: true, Twin: null),
                   }
                   from cell in byOperator
                   select (subject, cell),
                .. from cell in always13 select (inAVariant, cell),
            ], engine, TestContext);
    }

    // a function raises what reading the object raises; an index that has no value is a type mismatch.
    [TestMethod]
    [DataRow("Nothing", "error 91", VBExecutionEngine.Interpreter)]
    [DataRow("Nothing", "error 91", VBExecutionEngine.Compiled)]
    [DataRow("New PlainBox", "error 438", VBExecutionEngine.Interpreter)]
    [DataRow("New PlainBox", "error 438", VBExecutionEngine.Compiled)]
    [DataRow("New Collection", "error 450", VBExecutionEngine.Interpreter)]
    [DataRow("New Collection", "error 450", VBExecutionEngine.Compiled)]
    public Task AnObjectWithNoValue_GivenToAFunctionOrAnIndex(string held, string error, VBExecutionEngine engine)
        => AssertCells(
            [
                new("Object", "o", "p", $"Dim o As Object\nSet o = {held}", IsLate: true, Twin: null),
                new("Variant", "v", "p", $"Dim v As Variant\nSet v = {held}", IsLate: true, Twin: null),
            ],
            [
                .. Are(error, "Year({o})", "CDate({o})", "Left({o}, 1)"),
                Is("Dim c{n} As New Collection\nc{n}.Add 10\nx = c{n}({o})", Mismatch),
            ], engine, TestContext);

    // a loop reads the cell again for each pass.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public Task ALoop_ReadsTheCellForEachPass(VBExecutionEngine engine)
        => AssertCells([SubjectsOf(OfAServer, "Variant", Five)[0]],
            [
                Is("Dim m{n} As Long\nt.Hold 5\nDo While {o} = 5\nm{n} = m{n} + 1\nIf m{n} > 2 Then t.Hold 6\nIf m{n} > 9 Then Exit Do\n"
                    + "Loop\nx = m{n}", "Long 3"),
                Is("Dim m{n} As Long\nt.Hold 5\nDo\nm{n} = m{n} + 1\nIf m{n} > 2 Then t.Hold \"Total\"\nIf m{n} > 9 Then Exit Do\n"
                    + "Loop Until {o} = \"Total\"\nx = m{n}", "Long 3"),
            ], engine, TestContext);

    // the places that read an object for themselves, in a row small enough for continuous integration.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public Task AFunctionAndAnIndex_ReadTheValueOfTheCell(VBExecutionEngine engine)
        => AssertCells(SubjectsOf(OfAServer, "Variant", "2"),
            [
                .. Are("Integer 1900", "Year({o})"), .. Are("String 2", "Left({o}, 3)"),
                Is("Dim c{n} As New Collection\nc{n}.Add \"a\", \"2\"\nc{n}.Add \"b\", \"1\"\nx = c{n}({o})", "String b"),
            ], engine, TestContext);

    // an Error and a block of cells, in an Object, in a few rows.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public Task AnErrorInTheCell_IsReadAndRefusedAsAnError(VBExecutionEngine engine)
        => AssertCells([ObjectOf(SubjectsOf(OfAServer, "Variant", NotAvailable))],
            [
                .. AreTrue("{o} = CVErr(2042)", "IsError({o})"), .. AreFalse("{o} = CVErr(2015)"), .. Are(Mismatch, "{o} = 5", "{o} & \"x\""),
                Let("String", Mismatch), Is(IfGoesOn, "String then"), Is(SelectGoesOn, "String total"), Is(ForGoesOn, "Integer 1"),
            ], engine, TestContext);

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public Task ABlockOfCells_IsReadAsAnArray(VBExecutionEngine engine)
        => AssertCells([ObjectOf(SubjectsOf(OfAServer, "Variant", "Empty", FourCells))],
            [.. ReadAsAnArray, .. AreTrue("IsArray({o})"), .. Are(Mismatch, "{o} = 5", "{o} + 1")], engine, TestContext);

    private static Subject ObjectOf(Subject[] subjects) => subjects.Single(subject => subject.Expression == "o");
}
