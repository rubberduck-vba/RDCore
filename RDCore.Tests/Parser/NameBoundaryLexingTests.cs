using Antlr4.Runtime;
using RDCore.Parsing;
using RDCore.Parsing.Syntax;
using RDCore.SDK.Model.Source;

namespace RDCore.Tests.Parser;

/// <summary>
/// Which ASCII characters a name holds, letters, digits and the underscore, and what the other ones are when they touch one.
/// </summary>
[TestClass]
public class NameBoundaryLexingTests
{
    private static readonly char[] NoNameCharacters =
        [.. Enumerable.Range(0, 128).Select(code => (char)code).Where(character => !char.IsAsciiLetterOrDigit(character) && character != '_')];

    private static IList<IToken> Lex(string text)
    {
        var lexer = new VBALexer(new AntlrInputStream(text));
        lexer.RemoveErrorListeners();
        return lexer.GetAllTokens();
    }

    [TestMethod]
    public void AName_EndsAtAnyAsciiCharacterThatIsNoLetterDigitOrUnderscore_AndNoCharacterIsLost()
    {
        foreach (var character in NoNameCharacters)
        {
            var text = $"ab{character}cd";
            var tokens = Lex(text);

            Assert.AreEqual((VBALexer.IDENTIFIER, "ab"), (tokens[0].Type, tokens[0].Text), $"U+{(int)character:X4}");
            Assert.AreEqual(text, string.Concat(tokens.Select(token => token.Text)), $"U+{(int)character:X4}");
        }
    }

    [TestMethod]
    public void NoName_BeginsWithAnAsciiCharacterThatIsNoLetterDigitOrUnderscore()
    {
        foreach (var character in NoNameCharacters)
        {
            Assert.AreNotEqual(VBALexer.IDENTIFIER, Lex($"{character}ab")[0].Type, $"U+{(int)character:X4}");
        }
    }

    [TestMethod]
    [DataRow("/", VBALexer.DIV)]
    [DataRow("\\", VBALexer.INTDIV)]
    [DataRow("<", VBALexer.LT)]
    [DataRow(">", VBALexer.GT)]
    [DataRow("<>", VBALexer.NEQ)]
    [DataRow("><", VBALexer.NEQ)]
    [DataRow("<=", VBALexer.LEQ)]
    [DataRow("=<", VBALexer.LEQ)]
    [DataRow(">=", VBALexer.GEQ)]
    [DataRow("=>", VBALexer.GEQ)]
    public void AnOperatorBetweenTwoNames_IsOneToken_WithNoSpaces(string text, int type)
    {
        CollectionAssert.AreEqual(new[] { VBALexer.IDENTIFIER, type, VBALexer.IDENTIFIER }, Lex($"ab{text}cd").Select(token => token.Type).ToArray());
    }

    // what is in no name and is no operator is refused where it is, in a procedure and in a declaration.
    [TestMethod]
    [DataRow("~")]
    [DataRow("`")]
    [DataRow("?")]
    [DataRow("\u0001")]
    [DataRow("\u007F")]
    public void ACharacterNoCodeHas_IsASyntaxError_OnItsLine(string character)
    {
        var statement = new ModuleParser().Parse(new Uri("file:///ws/Module1.bas"),
            $"Public Sub S()\r\n    Dim ab, cd, x\r\n    x = ab{character}cd\r\n    x = 1\r\nEnd Sub\r\n");
        var declaration = new ModuleParser().Parse(new Uri("file:///ws/Module1.bas"), $"Private ab{character}cd As Long\r\nPrivate x As Long\r\n");

        Assert.AreEqual(new SourcePosition(2, 0), Assert.ContainsSingle(statement.SyntaxErrors).Location.Range.Start);
        Assert.AreEqual(new SourcePosition(0, 10), Assert.ContainsSingle(declaration.SyntaxErrors).Location.Range.Start);
    }
}
