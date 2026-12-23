using RDCore.Parsing;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §3.3.2</strong> the prefix and the digits of a hexadecimal or octal literal are read in either case, in code and in a directive, and digits that run on into a name are not a literal.
/// </summary>
[TestClass]
[TestCategory("RD-VBAL §3.2.0 Literal Expressions")]
public sealed class RadixLiteralCaseTests
{
    private static string Module(params string[] lines)
        => $"Attribute VB_Name = \"Program\"\r\n{string.Join("\r\n", lines)}\r\n";

    [TestMethod]
    public async Task ARadixLiteral_IsANumber_InEitherCase()
    {
        var source = Module(
            "Public Sub Main()",
            "Debug.Print &hff & \" \" & &o17 & \" \" & &HfF & \" \" & &hFF& & \" \" & &O17",
            "Debug.Print &hffff & \" \" & &hffff& & \" \" & TypeName(&hff&)",
            "Dim x&, hff$",
            "hff = \"z\"",
            "x& = &h10",
            "Debug.Print x& & \" \" & hff",
            "End Sub");

        CollectionAssert.AreEqual(new[] { "255 15 255 255 15", "-1 65535 Long", "16 z" }, await RunAsync([], source));
    }

    [TestMethod]
    public async Task ARadixLiteral_IsANumberInADirective_InEitherCase()
    {
        var source = Module(
            "#Const Mask = &o17",
            "Public Sub Main()",
            "#If Mask = 15 And &hfF& = 255 Then",
            "Debug.Print \"yes\"",
            "#Else",
            "Debug.Print \"no\"",
            "#End If",
            "End Sub");

        CollectionAssert.AreEqual(new[] { "yes" }, await RunAsync([], source));
    }

    // a variable's name that begins as a literal would: Excel runs s &hfoo as s & hfoo. The octal, underscore and capital H names are RD-VBA's same rule.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task DigitsThatRunOnIntoAName_AreTheNameAfterTheOperator(VBExecutionEngine engine)
    {
        var source = Module(
            "Public Sub Main()",
            "Dim s$, hfoo&, hff_&, o18&, o1x&",
            "s = \"x\": hfoo = 5: hff_ = 1: o18 = 2: o1x = 3",
            "Debug.Print s &hfoo",
            "Debug.Print s & hfoo",
            "Debug.Print s &Hfoo & s &hff_ & s &o18 & s &o1x",
            "Debug.Print &hff& & \" \" & TypeName(&hff&)",
            "End Sub");

        CollectionAssert.AreEqual(new[] { "x5", "x5", "x5x1x2x3", "255 Long" }, await RunAsync([], source, engine));
    }

    // Excel: a syntax error, since no name character follows the digits.
    [TestMethod]
    public void DigitsThatNoNameCharacterFollows_AreALiteral_WhateverAVariableIsNamed()
    {
        var source = Module(
            "Public Sub Main()",
            "Dim s$, hdc&",
            "Debug.Print s &hdc",
            "End Sub");

        Assert.IsFalse(new ModuleParser().Parse(new Uri("file:///c:/ws/Program.bas"), source).IsSuccess);
    }
}
