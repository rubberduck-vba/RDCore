using RDCore.Parsing;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Source;

namespace RDCore.Tests.Parser;

/// <summary>
/// What the grammar reads and the tree has no node for is a syntax error, where it is written: a statement, an argument or a clause is never left out of a
/// module that parses with no error. The value the tests write is a date literal to the lexer, and no date: its month and its day are both 13.
/// </summary>
[TestClass]
public sealed class NothingIsLeftOutSilentlyTests
{
    private static readonly Uri Uri = TestUri.TestModuleUri();

    private const string NoDate = "#13/13/2003#";

    private static ModuleParseResult Parse(string source, SourcePosition anchor = default)
        => new ModuleParser().Parse(Uri, source, anchor);

    private static ModuleParseResult ParseBody(string body) => Parse($"Sub S()\n{body}\nEnd Sub\n");

    private static string Told(ModuleParseResult result)
        => string.Join("; ", result.SyntaxErrors.Select(error => $"{error.ErrorId} {error.Location.Range.Start}: {error.Verbose}"));

    private static void AssertOneSyntaxErrorAt(string source, string where)
    {
        var result = Parse(source);

        Assert.HasCount(1, result.SyntaxErrors, Told(result));
        var error = result.SyntaxErrors[0];
        var before = source[..source.IndexOf(where, StringComparison.Ordinal)];
        Assert.AreEqual((int)VBCompileErrorId.SyntaxError, error.ErrorId);
        Assert.AreEqual(new SourcePosition(before.Count(character => character == '\n'), before.Length - (before.LastIndexOf('\n') + 1)), error.Location.Range.Start);
    }

    [TestMethod]
    [DataRow("d = " + NoDate)]
    [DataRow("Let d = " + NoDate)]
    [DataRow("d = 1 + " + NoDate)]
    [DataRow("d = " + NoDate + " + 1")]
    [DataRow("d = -(" + NoDate + ")")]
    [DataRow("Foo " + NoDate)]
    [DataRow("Foo 1, " + NoDate)]
    [DataRow("Foo a:=" + NoDate)]
    [DataRow("Call Foo(1, " + NoDate + ")")]
    [DataRow("d = Foo(" + NoDate + ")")]
    [DataRow("RaiseEvent E(" + NoDate + ")")]
    [DataRow("RaiseEvent E(1, " + NoDate + ")")]
    [DataRow("Const c = " + NoDate)]
    [DataRow("Dim a(" + NoDate + ")")]
    [DataRow("ReDim a(1 To " + NoDate + ")")]
    [DataRow("ReDim a(2, " + NoDate + ")")]
    [DataRow("If " + NoDate + " Then d = 1")]
    [DataRow("If " + NoDate + " Then\nd = 1\nEnd If")]
    [DataRow("If d Then\nd = 1\nElseIf " + NoDate + " Then\nd = 2\nEnd If")]
    [DataRow("While " + NoDate + "\nWend")]
    [DataRow("Do\nLoop Until " + NoDate)]
    [DataRow("With " + NoDate + "\nEnd With")]
    [DataRow("For i = " + NoDate + " To 3\nNext")]
    [DataRow("For i = 1 To " + NoDate + "\nNext")]
    [DataRow("For i = 1 To 3 Step " + NoDate + "\nNext")]
    [DataRow("For Each v In " + NoDate + "\nNext")]
    [DataRow("Select Case " + NoDate + "\nCase 1\nEnd Select")]
    [DataRow("Select Case d\nCase 1, " + NoDate + "\nEnd Select")]
    [DataRow("Select Case d\nCase 1 To " + NoDate + "\nEnd Select")]
    [DataRow("Select Case d\nCase Is > " + NoDate + "\nEnd Select")]
    [DataRow("Debug.Print 1; " + NoDate)]
    [DataRow("Write #1, 1; " + NoDate)]
    [DataRow("Put #1, , " + NoDate)]
    [DataRow("Put #1, 5, " + NoDate)]
    [DataRow("Lock #1, " + NoDate)]
    [DataRow("Seek #1, " + NoDate)]
    [DataRow("Open " + NoDate + " For Input As #1")]
    [DataRow("Mid$(s, 1) = " + NoDate)]
    [DataRow("Error " + NoDate)]
    public void AValueThatBuildsNothing_InAStatement_IsOneSyntaxError(string statement)
        => AssertOneSyntaxErrorAt($"Sub S()\n{statement}\nEnd Sub\n", NoDate);

    [TestMethod]
    [DataRow("Public Const D = " + NoDate)]
    [DataRow("Private a(1 To " + NoDate + ") As Long")]
    [DataRow("Enum E\nA = " + NoDate + "\nEnd Enum")]
    [DataRow("Type T\nA(" + NoDate + ") As Long\nEnd Type")]
    [DataRow("Sub S(Optional ByVal d As Date = " + NoDate + ")\nEnd Sub")]
    [DataRow("Property Get P() As Date\nP = " + NoDate + "\nEnd Property")]
    public void AValueThatBuildsNothing_InADeclaration_IsOneSyntaxError(string source)
        => AssertOneSyntaxErrorAt(source + "\n", NoDate);

    // the literals the lexer reads and MS-VBA refuses (recorded in Excel).
    [TestMethod]
    [DataRow("#1.2.2003#", DisplayName = "#1.2.2003#, a dot is a time separator")]
    [DataRow("#12#", DisplayName = "#12#, one number")]
    [DataRow("#2Jan2003#", DisplayName = "#2Jan2003#, no separator")]
    [DataRow("#2/29/2003#", DisplayName = "#2/29/2003#, no such day")]
    public void ALiteralThatIsNoDate_IsTheSameSyntaxError(string literal)
    {
        AssertOneSyntaxErrorAt($"Sub S()\nd = {literal}\nEnd Sub\n", literal);

        Assert.AreEqual(ParseBody($"d = {NoDate}").SyntaxErrors.Single().Verbose, ParseBody($"d = {literal}").SyntaxErrors.Single().Verbose);
    }

    [TestMethod]
    [DataRow("For i To 3\nNext", "i To", DisplayName = "a For that assigns no control variable")]
    [DataRow("ReDim a(1, n:=2)", "n:=", DisplayName = "a dimension written as a named argument")]
    [DataRow("ReDim a(, 2)", ", 2", DisplayName = "a dimension left out before another")]
    [DataRow("ReDim a(AddressOf F)", "AddressOf", DisplayName = "a dimension that is no expression")]
    [DataRow("Debug.Assert(x) = 0, 1", "Debug", DisplayName = "a Debug.Assert of two arguments")]
    [DataRow("Foo (1, 2)-(3, 4)", "Foo", DisplayName = "the coordinates of a statement that is not Line")]
    public void AStatementTheTreeCannotHold_IsOneSyntaxError(string statement, string where)
        => AssertOneSyntaxErrorAt($"Sub S()\n{statement}\nEnd Sub\n", where);

    // the lexer reads `#1, 5#` as a date, so the statement has no file number: MS-VBA refuses Seek, Write and Put (recorded in Excel), and Get is refused by the same rule.
    [TestMethod]
    [DataRow("Seek #1, 5#")]
    [DataRow("Seek #1, 5# + 1")]
    [DataRow("Write #1, 2#")]
    [DataRow("Put #1, 2, 3#")]
    [DataRow("Get #1, 2, 3#")]
    public void AFileStatementWhoseFileNumberIsInADate_IsOneSyntaxError(string statement)
        => AssertOneSyntaxErrorAt($"Sub S()\n{statement}\nEnd Sub\n", statement);

    [TestMethod]
    [DataRow("Seek #1, 5")]
    [DataRow("Write #1, #1/2/2020#")]
    [DataRow("Print #1, 1, 2, 3#")]
    [DataRow("Debug.Print #1/2/2020#")]
    [DataRow("x = Seek(1)")]
    [DataRow("Call F(#1/2/2020#)")]
    [DataRow("Show #1/2/2020#", DisplayName = "a call of a procedure with a date")]
    [DataRow("f.Write #1/2/2020#", DisplayName = "a call of a member named as a statement is")]
    public void ADateOrAFileNumberInItsPlace_IsNoSyntaxError(string statement)
    {
        var result = ParseBody(statement);

        Assert.IsTrue(result.IsSuccess, Told(result));
    }

    // the statement has one error, whoever finds it: the grammar, or the pass that builds the tree.
    [TestMethod]
    [DataRow("d = " + NoDate + " + #14/14/2004#", DisplayName = "two values that build nothing")]
    [DataRow("d = " + NoDate + " +", DisplayName = "an operator the grammar reads, with no right operand")]
    [DataRow("d = " + NoDate + " -", DisplayName = "an operator the grammar leaves unread")]
    [DataRow("Foo 1 +, " + NoDate, DisplayName = "an error before the value")]
    public void AStatement_HasOneSyntaxError(string statement)
    {
        var result = ParseBody(statement);

        Assert.HasCount(1, result.SyntaxErrors, Told(result));
    }

    // the error of one statement hides no other's, on its line or on the next.
    [TestMethod]
    [DataRow("d = " + NoDate + ": e = " + NoDate)]
    [DataRow("d = 1 +\ne = " + NoDate)]
    public void EachStatement_HasItsOwnSyntaxError(string statements)
    {
        var result = ParseBody(statements);

        Assert.HasCount(2, result.SyntaxErrors, Told(result));
    }

    [TestMethod]
    public void AFragmentOfADocument_HasOneSyntaxErrorAtItsPlaceInTheDocument()
    {
        var result = Parse($"Public Const D = {NoDate} + #14/14/2004#", new SourcePosition(3, 4));

        Assert.HasCount(1, result.SyntaxErrors, Told(result));
        Assert.AreEqual(new SourcePosition(3, 21), result.SyntaxErrors[0].Location.Range.Start);
    }

    // the value is kept as the text it is, and what is written before it stays where it is.
    [TestMethod]
    public void AValueThatBuildsNothing_StaysInItsStatement()
    {
        var result = ParseBody($"Print #1, 1; 2 + {NoDate}");

        var print = result.SyntaxTree!.Descendants().OfType<PrintStatementNode>().Single();
        Assert.HasCount(3, print.Items);
        var sum = Assert.IsInstanceOfType<VBBinaryOperatorExpressionNode>(print.Items[2].Value);
        Assert.AreEqual(NoDate, Assert.IsInstanceOfType<UnbuiltExpressionTriviaNode>(sum.Right).Source);
    }

    // neither an annotation, which is a comment, nor the designer's part of a form module is code; ReDim a() leaves nothing out.
    [TestMethod]
    [DataRow("'@Foo " + NoDate + "\nSub S()\nEnd Sub\n", DisplayName = "an argument of an annotation")]
    [DataRow("VERSION 5.00\nBegin VB.Form Form1\n  Value = " + NoDate + "\nEnd\nAttribute VB_Name = \"Form1\"\n", DisplayName = "a property of a designer")]
    [DataRow("Sub S()\nReDim a()\nEnd Sub\n", DisplayName = "a ReDim with nothing in its parentheses")]
    public void WhatIsNoCode_IsNoSyntaxError(string source)
    {
        var result = Parse(source);

        Assert.IsTrue(result.IsSuccess, Told(result));
    }

    // MS-VBAL §5.4.2.3: the value a For starts at is any expression, and the first = is the assignment of the control variable.
    [TestMethod]
    [DataRow("a Or b", Tokens.LogicalOrOp)]
    [DataRow("a = b", Tokens.CompareEqualOp)]
    [DataRow("a < b And c", Tokens.LogicalAndOp)]
    public void TheStartOfAFor_IsAllThatIsWrittenAfterItsFirstEquals(string start, string token)
    {
        var result = ParseBody($"For i = {start} To 3\nNext");

        Assert.IsTrue(result.IsSuccess, Told(result));
        var loop = result.SyntaxTree!.Descendants().OfType<ForStatementNode>().Single();
        Assert.AreEqual("i", Assert.IsInstanceOfType<SimpleNameExpressionNode>(loop.ControlExpression).IdentifierName);
        var value = Assert.IsInstanceOfType<VBBinaryOperatorExpressionNode>(loop.StartExpression);
        Assert.AreEqual(token, value.Token);
        Assert.AreEqual(new SourceRange(new SourcePosition(1, 8), new SourcePosition(1, 8 + start.Length)), value.SourceLocation.Range);
    }
}
