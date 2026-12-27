using System.Text;
using System.Text.RegularExpressions;
using Antlr4.Runtime;
using RDCore.Parsing.Syntax;
using RDCore.SDK.Workspace;

namespace RDCore.Tests.Parser;

[TestClass]
public class NameLexingTests
{
    // a module's header is read with the pattern and its code with the lexer: a name only one of them takes is a control its form's code can't use.
    [TestMethod]
    public void AName_IsTheSameForTheLexerAndForTheHeadersPattern_WithEachCharacterOfWindows1252()
    {
        var pattern = new Regex($@"\A(?:{ModuleHeader.NamePattern})\z");
        var characters = CodePagesEncodingProvider.Instance.GetEncoding(1252)!.GetString([.. Enumerable.Range(128, 128).Select(code => (byte)code)]);

        // the line separators of Unicode are in no code page, and end a name for both
        foreach (var character in characters + "\u2028\u2029")
        {
            foreach (var text in new[] { $"{character}a", $"a{character}", $"a{character}1" })
            {
                Assert.AreEqual(IsIdentifier(text), pattern.IsMatch(text), $"U+{(int)character:X4} in a name of {text.Length} characters");
            }
        }
    }

    private static bool IsIdentifier(string text)
        => new VBALexer(new AntlrInputStream(text)).GetAllTokens() is [{ Type: VBALexer.IDENTIFIER } token] && token.Text == text;
}
