using RDCore.Parsing;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Source;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Tests.Parser;

/// <summary>
/// A declaration is named with an <c>IDENTIFIER</c>, which is no reserved identifier (<strong>MS-VBAL §3.3.5.2</strong>): a reserved name (<c>Len</c>,
/// <c>Date</c>), a special form (<c>Array</c>, <c>LBound</c>), a statement keyword, a marker keyword or a literal identifier names no variable, constant,
/// procedure or Enum member. A member of a user-defined type can be named with one (<strong>MS-VBAL §5.2.3.3</strong> <c>reserved-name-member-dcl</c>), and so can a
/// name in brackets (<strong>MS-VBAL §3.3.5.3</strong>).
/// </summary>
[TestClass]
[TestCategory("RD-VBAL 2.6.1 Syntax Errors")]
public sealed class ReservedDeclarationNameTests
{
    private static readonly string[] Names =
        ["Len", "Array", "LBound", "Date", "String", "Me", "Input", "Open", "Then", "To", "True", "Nothing", "Decimal", "Attribute", "VB_Name", "LineInput"];

    // each kind of declaration, the name written where {0} is.
    private static readonly (string Kind, string[] Lines)[] Kinds =
    [
        ("a parameter", ["Public Sub S(ByVal {0} As Long)", "    x = 1", "End Sub"]),
        ("a local variable", ["Public Sub S()", "    Dim {0} As Long", "    x = 1", "End Sub"]),
        ("a Static variable", ["Public Sub S()", "    Static {0} As Long", "    x = 1", "End Sub"]),
        ("a local constant", ["Public Sub S()", "    Const {0} As Long = 1", "    x = 1", "End Sub"]),
        ("a module variable", ["Private {0} As Long", "Public Sub S()", "    x = 1", "End Sub"]),
        ("a module constant", ["Private Const {0} As Long = 1", "Public Sub S()", "    x = 1", "End Sub"]),
        ("a Sub", ["Public Sub {0}()", "    x = 1", "End Sub"]),
        ("a Function", ["Public Function {0}() As Long", "    x = 1", "End Function"]),
        ("a Property Get", ["Public Property Get {0}() As Long", "    x = 1", "End Property"]),
        ("an Enum member", ["Private Enum E", "    {0}", "End Enum"]),
        ("a Declare", ["Private Declare PtrSafe Sub {0} Lib \"x\" ()"]),
    ];

    // MS-VBA compiles an Enum member named Date, and so does RD-VBA (ANameMSVBAAcceptsThatTheSpecificationReserves_IsValid).
    public static IEnumerable<object[]> Declarations => Kinds.SelectMany(kind => Names
        .Where(name => !(kind.Kind == "an Enum member" && name == "Date"))
        .Select(name => new object[] { kind.Kind, name }));

    public static string DeclarationName(System.Reflection.MethodInfo method, object[] row) => $"{row[1]}, {row[0]}";

    [TestMethod]
    [DynamicData(nameof(Declarations), DynamicDataDisplayName = nameof(DeclarationName))]
    public void AReservedIdentifierAsTheNameOfADeclaration_IsOneSyntaxErrorAtTheName_AndTheModuleIsRead(string kind, string name)
    {
        var template = Kinds.Single(row => row.Kind == kind).Lines;
        var lines = template.Select(line => string.Format(line, name)).ToArray();
        var line = Array.FindIndex(template, text => text.Contains("{0}", StringComparison.Ordinal));
        var at = template[line].IndexOf("{0}", StringComparison.Ordinal);
        var after = lines.Length;
        var module = string.Join("\r\n", lines) + "\r\nPublic Sub T()\r\n    y = 2\r\nEnd Sub\r\n";

        var parse = new ModuleParser().Parse(new Uri("file:///c:/ws/Mod1.bas"), module);

        var said = string.Join(" | ", parse.SyntaxErrors.Select(error => $"{error.Location.Range}: {error.Verbose}"));
        var error = Assert.ContainsSingle(parse.SyntaxErrors, said);
        Assert.AreEqual((int)VBCompileErrorId.SyntaxError, error.ErrorId, said);
        var message = kind == "a parameter" ? RDCore.Parsing.Exceptions.VBCompileError_ReservedParameterName_Verbose : RDCore.Parsing.Exceptions.VBCompileError_ReservedDeclarationName_Verbose;

        // MS-VBA reads the body of a procedure line by line: the line is the syntax error. It reads the rest token by token: an identifier is expected,
        // at the name.
        var inABody = kind is "a local variable" or "a Static variable" or "a local constant";
        var wording = inABody
            ? RDCore.Parsing.Exceptions.VBCompileError_SyntaxError_Verbose
            : RDCore.Parsing.Exceptions.VBCompileError_ExpectedIdentifier_Verbose;
        Assert.AreEqual(string.Format(message, wording, name), error.Verbose, "the error says the name is reserved");
        var range = inABody
            ? new SourceRange(new SourcePosition(line, 0), new SourcePosition(line, lines[line].Length))
            : new SourceRange(new SourcePosition(line, at), new SourcePosition(line, at + name.Length));
        Assert.AreEqual(range, error.Location.Range, inABody ? "the error is the line" : "the error is the name");

        var next = Assert.ContainsSingle(parse.SyntaxTree!.Children.OfType<MemberDeclarationNode>().Where(member => member.Name == "T"), "the procedure after it is read");
        Assert.AreEqual(after, next.SourceLocation.Range.Start.Line, "the procedure after it begins at its header");
        Assert.IsTrue(next.Children.OfType<AssignmentStatementNode>().Any(node => node.SourceLocation.Range.Start.Line == after + 1), "its body is its own");
    }

    // MS-VBA's own words for a reserved name as a declaration's name (oracle s76, grid.txt): a parameter, a Property Let parameter and a module variable of
    // Scale are "Expected: identifier"; a Dim is "Syntax error". One error each; the id is the SyntaxError.
    private const string ParameterOf = "Private Function F(ByVal {0} As Double) As Double\r\n    F = {1}\r\nEnd Function";
    private const string ParameterUnused = "Private Function F(ByVal {0} As Double) As Double\r\n    F = 1\r\nEnd Function";
    private const string LetParameter = "Public Property Let Size(ByVal {0} As Double)\r\nEnd Property";
    private const string DimOf = "Private Sub S()\r\n    Dim {0} As Double\r\n    {0} = 1\r\nEnd Sub";
    private const string DimUnused = "Private Sub S()\r\n    Dim {0} As Double\r\nEnd Sub";
    private const string ModuleLevel = "Private {0} As Double";

    [TestMethod]
    [DataRow("S02", "Scale", ParameterOf, "Expected: identifier")]
    [DataRow("C02", "Circle", ParameterOf, "Expected: identifier")]
    [DataRow("K02", "Next", ParameterUnused, "Expected: identifier")]
    [DataRow("K03", "Mod", ParameterUnused, "Expected: identifier")]
    [DataRow("S06", "Scale", ModuleLevel, "Expected: identifier")]
    [DataRow("S03", "Scale", DimUnused, "Syntax error")]
    [DataRow("C03", "Circle", DimUnused, "Syntax error")]
    [DataRow("A03", "Array", DimUnused, "Syntax error")]
    [DataRow("A04", "Array", DimOf, "Syntax error")]
    [DataRow("I03", "Input", DimUnused, "Syntax error")]
    [DataRow("I04", "Input", DimOf, "Syntax error")]
    [DataRow("L03", "LBound", DimUnused, "Syntax error")]
    [DataRow("L04", "LBound", DimOf, "Syntax error")]
    [DataRow("U03", "UBound", DimUnused, "Syntax error")]
    [DataRow("U04", "UBound", DimOf, "Syntax error")]
    [DataRow("R02", "PSet", DimUnused, "Syntax error")]
    [DataRow("R04", "Len", DimUnused, "Syntax error")]
    [DataRow("R06", "Abs", DimUnused, "Syntax error")]
    [DataRow("U01", "UBound", ParameterUnused, "Expected: identifier")]
    [DataRow("U02", "UBound", ParameterOf, "Expected: identifier")]
    [DataRow("U05", "UBound", LetParameter, "Expected: identifier")]
    [DataRow("R01", "PSet", ParameterUnused, "Expected: identifier")]
    [DataRow("R05", "Abs", ParameterUnused, "Expected: identifier")]
    [DataRow("A05", "Array", LetParameter, "Expected: identifier")]
    [DataRow("s76 S04", "Scale", DimOf, "Syntax error")]
    [DataRow("s76m D01", "Circle", DimOf, "Syntax error")]
    [DataRow("s76m D02", "Array", DimOf, "Syntax error")]
    [DataRow("s76m D03", "Len", DimOf, "Syntax error")]
    [DataRow("s76m M01", "Circle", ModuleLevel, "Expected: identifier")]
    [DataRow("s76m M02", "Next", ModuleLevel, "Expected: identifier")]
    [DataRow("s76m M03", "Mod", ModuleLevel, "Expected: identifier")]
    [DataRow("s76m M04", "Array", ModuleLevel, "Expected: identifier")]
    [DataRow("s76m M05", "Input", ModuleLevel, "Expected: identifier")]
    [DataRow("s76m M06", "UBound", ModuleLevel, "Expected: identifier")]
    [DataRow("s76m M07", "Len", ModuleLevel, "Expected: identifier")]
    [DataRow("s76m M08", "Abs", ModuleLevel, "Expected: identifier")]
    [DataRow("s76m M09", "PSet", ModuleLevel, "Expected: identifier")]
    public void AReservedNameAsADeclaration_IsOneErrorWithMSVBAsWords(string gridRow, string name, string template, string words)
    {
        var module = string.Format(template, name, name) + "\r\n";

        var parse = new ModuleParser().Parse(new Uri("file:///c:/ws/Mod1.bas"), module);

        var said = string.Join(" | ", parse.SyntaxErrors.Select(error => $"{error.Location.Range}: {error.Verbose}"));
        var error = Assert.ContainsSingle(parse.SyntaxErrors, $"{gridRow}: {said}");
        Assert.AreEqual((int)VBCompileErrorId.SyntaxError, error.ErrorId, $"{gridRow}: {said}");
        Assert.StartsWith(words, error.Verbose, $"{gridRow}: {said}");
    }

    // reserved identifiers the grammar reads as no name at all: a marker keyword, a literal identifier, a statement keyword, a future-reserved word.
    [TestMethod]
    [DataRow("Each")]
    [DataRow("Empty")]
    [DataRow("EndIf")]
    [DataRow("CDecl")]
    public void AReservedIdentifierTheGrammarReadsAsNoName_AsTheNameOfAParameter_IsOneSyntaxErrorAtTheName_AndTheProcedureIsWhole(string name)
    {
        var module = $"Public Sub S(ByVal {name} As Long)\r\n    x = 1\r\nEnd Sub\r\nPublic Sub T()\r\n    y = 2\r\nEnd Sub\r\n";

        var parse = new ModuleParser().Parse(new Uri("file:///c:/ws/Mod1.bas"), module);

        var said = string.Join(" | ", parse.SyntaxErrors.Select(error => $"{error.Location.Range}: {error.Verbose}"));
        var error = Assert.ContainsSingle(parse.SyntaxErrors, said);
        Assert.AreEqual(new SourceRange(new SourcePosition(0, 19), new SourcePosition(0, 19 + name.Length)), error.Location.Range, "the error is the name");
        var members = parse.SyntaxTree!.Children.OfType<MemberDeclarationNode>().ToList();
        var procedure = Assert.ContainsSingle(members.Where(member => member.Name == "S"), "the procedure is read");
        Assert.AreEqual(2, procedure.SourceLocation.Range.End.Line, "the procedure ends at its end");
        Assert.IsTrue(procedure.Children.OfType<AssignmentStatementNode>().Any(node => node.SourceLocation.Range.Start.Line == 1), "its body is its own");
        Assert.ContainsSingle(members.Where(member => member.Name == "T"), "the procedure after it is read");
    }

    // MS-VBA refuses these, where MS-VBAL §3.3.5.2 reads an IDENTIFIER: a reserved-type-identifier is no reserved-identifier, a reserved-member-name can be a
    // reserved-name, and Name is no reserved-identifier. RD-VBA reads them as the specification does, and a warning says MS-VBA refuses them (RDC11034).
    [TestMethod]
    [DataRow("Public Sub S()\r\n    Dim Long As Long\r\nEnd Sub", DisplayName = "a variable named Long")]
    [DataRow("Private Type T\r\n    Me As Long\r\nEnd Type", DisplayName = "a member of a user-defined type named Me")]
    [DataRow("Private Enum E\r\n    Name\r\nEnd Enum", DisplayName = "an Enum member named Name")]
    public void ANameMSVBARefusesThatTheSpecificationAllows_IsValid(string module)
    {
        var parse = new ModuleParser().Parse(new Uri("file:///c:/ws/Mod1.bas"), module + "\r\n");

        Assert.IsEmpty(parse.SyntaxErrors, string.Join(" | ", parse.SyntaxErrors.Select(error => $"{error.Location.Range}: {error.Verbose}")));
    }

    // the reserved type identifiers that are no reserved name, and Local, which is no reserved identifier: MS-VBAL §3.3.5.2 reads each as an IDENTIFIER, which
    // names any declaration. MS-VBA refuses them except as the name of a member of a user-defined type, and a warning says so (RDC11034).
    private static readonly string[] TypeNames = ["Boolean", "Byte", "Currency", "Double", "Integer", "Long", "LongLong", "LongPtr", "Single", "Variant", "Local"];

    public static IEnumerable<object[]> TypeNameDeclarations => Kinds.SelectMany(kind => TypeNames.Select(name => new object[] { kind.Kind, name }));

    [TestMethod]
    [DynamicData(nameof(TypeNameDeclarations), DynamicDataDisplayName = nameof(DeclarationName))]
    public void AReservedTypeIdentifierAsTheNameOfADeclaration_IsValid(string kind, string name)
    {
        var module = string.Join("\r\n", Kinds.Single(row => row.Kind == kind).Lines.Select(line => string.Format(line, name))) + "\r\n";

        var parse = new ModuleParser().Parse(new Uri("file:///c:/ws/Mod1.bas"), module);

        Assert.IsEmpty(parse.SyntaxErrors, string.Join(" | ", parse.SyntaxErrors.Select(error => $"{error.Location.Range}: {error.Verbose}")));
        var declared = parse.SyntaxTree!.Descendants().Select(node => node switch
        {
            ConstantDeclarationNode constant => constant.Name,
            VariableDeclarationNode variable => variable.Name,
            ParameterDeclarationNode parameter => parameter.Name,
            MemberDeclarationNode member => member.Name,
            _ => null,
        }).ToList();
        Assert.Contains(name, declared, "the declaration has the name");
    }

    // MS-VBA compiles these, which MS-VBAL §3.3.5.2 reserves: RD-VBA compiles them too, and a warning says the specification reserves the name (RDC11033).
    [TestMethod]
    [DataRow("Date")]
    [DataRow("DoEvents")]
    [DataRow("CDec")]
    public void ANameMSVBAAcceptsThatTheSpecificationReserves_IsValid(string name)
    {
        var parse = new ModuleParser().Parse(new Uri("file:///c:/ws/Mod1.bas"), $"Private Enum E\r\n    {name}\r\nEnd Enum\r\n");

        Assert.IsEmpty(parse.SyntaxErrors, string.Join(" | ", parse.SyntaxErrors.Select(error => $"{error.Location.Range}: {error.Verbose}")));
        Assert.ContainsSingle(parse.SyntaxTree!.Descendants().OfType<ConstantDeclarationNode>().Where(member => member.Name == name), "the member is declared");
    }

    [TestMethod]
    [DataRow("Private Type T\r\n    Len As Long\r\n    Date As Date\r\n    Then As Long\r\nEnd Type", DisplayName = "the members of a user-defined type")]
    [DataRow("Private [Len] As Long", DisplayName = "a name in brackets")]
    [DataRow("Public Sub S()\r\n    Dim [Array] As Long\r\nEnd Sub", DisplayName = "a local name in brackets")]
    [DataRow("Public Sub S(ByVal Step As Long)\r\nEnd Sub", DisplayName = "Step, which is no reserved identifier")]
    [DataRow("Public Sub S()\r\n    Dim Name As String, Text As String\r\nEnd Sub", DisplayName = "Name and Text, which are no reserved identifiers")]
    [DataRow("Public Sub S()\r\n    Dim Lenient As Long\r\nEnd Sub", DisplayName = "a name a reserved name starts")]
    public void ANameThatIsNoReservedIdentifier_IsValid(string module)
    {
        var parse = new ModuleParser().Parse(new Uri("file:///c:/ws/Mod1.bas"), module + "\r\n");

        Assert.IsEmpty(parse.SyntaxErrors, string.Join(" | ", parse.SyntaxErrors.Select(error => $"{error.Location.Range}: {error.Verbose}")));
    }
}
