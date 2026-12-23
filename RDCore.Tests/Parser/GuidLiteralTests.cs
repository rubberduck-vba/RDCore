using Antlr4.Runtime;
using RDCore.Parsing;
using RDCore.Parsing.Syntax;

namespace RDCore.Tests.Parser;

/// <summary>
/// A GUID in a form or class header is read in either case.
/// </summary>
[TestClass]
public sealed class GuidLiteralTests
{
    [TestMethod]
    [DataRow("{C62A69F0-16DC-11CE-9E98-00AA00574A4F}", DisplayName = "upper case")]
    [DataRow("{c62a69f0-16dc-11ce-9e98-00aa00574a4f}", DisplayName = "lower case")]
    [DataRow("{c62A69f0-16Dc-11cE-9e98-00aA00574a4F}", DisplayName = "mixed case")]
    public void AGuid_IsOneToken(string guid)
    {
        var token = Assert.ContainsSingle(new VBALexer(new AntlrInputStream(guid)).GetAllTokens());

        Assert.AreEqual(VBALexer.GUIDLITERAL, token.Type);
    }

    [TestMethod]
    public void AFormHeaderWithLowerCaseGuids_ParsesWithoutErrors()
    {
        var result = new ModuleParser().Parse(TestUri.TestModuleUri(), string.Join("\r\n",
            "VERSION 5.00",
            "Begin {c62a69f0-16dc-11ce-9e98-00aa00574a4f} Form1 ",
            "   Caption         =   \"{ab} is text\"",
            "   Shortcut        =   ^{F5}",
            "   BeginProperty Font {0be35203-8f91-11ce-9de3-00aa004bb851} ",
            "      Name            =   \"Tahoma\"",
            "   EndProperty",
            "End",
            "Attribute VB_Name = \"Form1\"",
            "Option Explicit",
            ""));

        Assert.IsEmpty(result.SyntaxErrors, string.Join("; ", result.SyntaxErrors.Select(error => error.Verbose)));
    }
}
