using RDCore.Parsing;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.Source;
using RDCore.Symbols;
using RDCore.Tests.Symbols;

namespace RDCore.Tests.Parser;

/// <summary>
/// <c>Option Base</c> takes 0 or 1 (<strong>MS-VBAL §5.2.1.2</strong>): another whole number is a syntax error at the number, in MS-VBA's words.
/// </summary>
[TestClass]
[TestCategory("RD-VBAL 2.6.1 Syntax Errors")]
public sealed class OptionBaseValueTests
{
    private static ModuleParseResult Parse(string source, Uri? uri = null)
        => new ModuleParser().Parse(uri ?? TestUri.TestModuleUri(), source);

    [TestMethod]
    [DataRow("Option Base 2", 13)]
    [DataRow("Option Base 10", 14)]
    [DataRow("Option Base 99999999999", 23)]
    [DataRow("Option Base 2 ' two", 13)]
    public void AnotherWholeNumber_IsASyntaxError_AtTheNumber(string source, int end)
    {
        var error = Assert.ContainsSingle(Parse($"{source}\r\n").SyntaxErrors);

        Assert.AreEqual("Expected: 0 or 1", error.Verbose);
        Assert.AreEqual(new SourceRange(new SourcePosition(0, 12), new SourcePosition(0, end)), error.Location.Range);
    }

    [TestMethod]
    [DataRow("Option Base 0")]
    [DataRow("Option Base 1")]
    [DataRow("Option Base 1 ' one")]
    [DataRow("#If C Then\r\nOption Base 1\r\n#Else\r\nOption Base 0\r\n#End If")]
    public void ZeroOrOne_IsNoError(string source)
        => Assert.IsEmpty(Parse($"{source}\r\n").SyntaxErrors);

    [TestMethod]
    public void OptionBaseOne_InAClassModule_IsNoError()
        => Assert.IsEmpty(Parse("Option Base 1\r\n", new Uri("file:///c:/ws/Class1.cls")).SyntaxErrors);

    // the value is 1, written another way than a plain whole number.
    [TestMethod]
    [DataRow("Option Base 01")]
    [DataRow("Option Base 1&")]
    [DataRow("Option Base &H1")]
    [DataRow("Option Base 1.0")]
    public void OneWrittenAnotherWay_IsNoError(string source)
        => Assert.IsEmpty(Parse($"{source}\r\n").SyntaxErrors);

    // MS-VBAL §3.4: a line in a dead branch is not part of the module.
    [TestMethod]
    public void AnotherNumber_InADeadBranch_IsNoError()
    {
        const string text = "#If C Then\r\nOption Base 2\r\n#End If\r\n";
        var first = Parse(text);

        var chosen = LiveParse.Of(first, text, TestDeadBranches.HoldingLine(first, text, "Option Base 2"), live => Parse(live));

        Assert.IsEmpty(chosen.SyntaxErrors);
    }
}
