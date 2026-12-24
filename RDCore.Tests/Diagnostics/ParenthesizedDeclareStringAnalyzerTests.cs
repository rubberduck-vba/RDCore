using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics;
using RDCore.Diagnostics.Analyzers;
using RDCore.Parsing;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.Tests.Cli;

namespace RDCore.Tests.Diagnostics;

/// <summary>
/// <c>RDC11059</c>: a <c>String</c> variable in parentheses given to a <c>Declare</c>'s <c>ByVal String</c> parameter, which takes what the function writes
/// as it does without them (observed in Excel): a hint on the outermost parentheses, and none where nothing is given back.
/// </summary>
[TestClass]
public sealed class ParenthesizedDeclareStringAnalyzerTests
{
    private static async Task<(AnalyzerFinding[] Findings, string[] Lines)> AnalyzeAsync(string body)
    {
        var program = string.Join("\r\n", [
            "Attribute VB_Name = \"Program\"",
            "Option Explicit",
            "Private Declare PtrSafe Function Fill Lib \"quack\" (ByVal Buffer As String, ByVal Size As Long) As Long",
            "Private Declare PtrSafe Function FillRef Lib \"quack\" (ByRef Buffer As String, ByVal Size As Long) As Long",
            "Private Declare PtrSafe Function FillAny Lib \"quack\" (Buffer As Any, ByVal Size As Long) As Long",
            "Private Declare PtrSafe Function Half Lib \"quack\" (ByVal Size As Long) As Long",
            "Private Type R",
            "    S As String",
            "    A(1) As String",
            "End Type",
            "Private Const K As String = \"duck\"",
            "Private Field As String",
            "Private Sub Own(ByVal Buffer As String, ByVal Size As Long)",
            "End Sub",
            "Private Function Made() As String",
            "End Function",
            "Private Function MadeRecord() As R",
            "End Function",
            "Public Sub Main()",
            "End Sub",
            "Public Function Result() As String",
            "    Dim s As String, b(1) As String, x As R, y(1) As R, f As String * 8, v As Variant, w(1) As Variant, n As Long, o As Box",
            body,
            "End Function",
            ""]);
        var payload = await ModuleWorkspace.SemanticsAsync([("Box", ModuleWorkspace.ClassModule("Box", "Public Name As String"))], program);
        var model = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == "Program");
        var uri = new Uri(Path.Combine(ModuleWorkspace.Root, "Program.bas"));
        return ([.. new ParenthesizedDeclareStringAnalyzer().Analyze(new ModuleAnalysisContext(uri, new ModuleParser().Parse(uri, program), model))],
            program.Split("\r\n"));
    }

    [TestMethod]
    [DataRow("Fill (s), 8", "(s)", "s", DisplayName = "a variable")]
    [DataRow("Fill ((s)), 8", "((s))", "s", DisplayName = "in two pairs: one finding, on the outer")]
    [DataRow("Call Fill((s), 8)", "(s)", "s", DisplayName = "in a Call statement")]
    [DataRow("n = Fill((s), 8)", "(s)", "s", DisplayName = "in an expression")]
    [DataRow("n = Fill(Size:=8, Buffer:=(s))", "(s)", "s", DisplayName = "a named argument")]
    [DataRow("Fill (Field), 8", "(Field)", "Field", DisplayName = "a module variable")]
    [DataRow("Fill (Program.Field), 8", "(Program.Field)", "Program.Field", DisplayName = "a module variable, qualified")]
    [DataRow("Fill (Result), 8", "(Result)", "Result", DisplayName = "the function's result variable")]
    [DataRow("Fill (b(1)), 8", "(b(1))", "b(1)", DisplayName = "an element of an array")]
    [DataRow("Fill (x.S), 8", "(x.S)", "x.S", DisplayName = "a field of a record")]
    [DataRow("Fill (y(0).A(1)), 8", "(y(0).A(1))", "y(0).A(1)", DisplayName = "an element of a field of an element")]
    [DataRow("Fill (f), 8", "(f)", "f", DisplayName = "a fixed-length String")]
    public async Task AStringVariableInParentheses_IsAHint_ThatNamesIt(string statement, string argument, string variable)
    {
        var (findings, lines) = await AnalyzeAsync(statement);

        Assert.HasCount(1, findings);
        var finding = findings[0];
        Assert.AreEqual(RDCoreDiagnosticId.ParenthesesDoNotProtectADeclareString.ToCode(), finding.Code);
        Assert.AreEqual(DiagnosticSeverity.Hint, finding.Severity);
        var line = Array.IndexOf(lines, statement);
        var start = statement.IndexOf(argument, StringComparison.Ordinal);
        Assert.AreEqual((line, start, line, start + argument.Length),
            (finding.Range.Start.Line, finding.Range.Start.Character, finding.Range.End.Line, finding.Range.End.Character));
        StringAssert.Contains(finding.Message, $"'{variable}'");
        StringAssert.Contains(finding.Message, $"{variable} & \"\"");
    }

    [TestMethod]
    public async Task AFieldOfTheRecordOfAWithBlock_InParentheses_IsAHint()
    {
        var (findings, _) = await AnalyzeAsync("With x\r\nFill (.S), 8\r\nEnd With");

        Assert.HasCount(1, findings);
        StringAssert.Contains(findings[0].Message, "'.S'");
    }

    [TestMethod]
    [DataRow("Fill s, 8", DisplayName = "no parentheses")]
    [DataRow("Fill (s & \"\"), 8", DisplayName = "a new value")]
    [DataRow("Fill s & \"\", 8", DisplayName = "a new value, with no parentheses")]
    [DataRow("Fill (\"duck\"), 8", DisplayName = "a literal")]
    [DataRow("Fill (K), 8", DisplayName = "a constant")]
    [DataRow("Fill (Made()), 8", DisplayName = "what a function returns")]
    [DataRow("Fill (MadeRecord().S), 8", DisplayName = "a field of what a function returns")]
    [DataRow("Fill (v), 8", DisplayName = "a Variant")]
    [DataRow("Fill (w(0)), 8", DisplayName = "an element of a Variant array")]
    [DataRow("Fill (o.Name), 8", DisplayName = "a public variable of an object")]
    [DataRow("Fill (n), 8", DisplayName = "a Long")]
    [DataRow("FillRef (s), 8", DisplayName = "a ByRef String parameter")]
    [DataRow("FillAny (s), 8", DisplayName = "an As Any parameter")]
    [DataRow("Half (n)", DisplayName = "a parameter of another type")]
    [DataRow("Own (s), 8", DisplayName = "a procedure of the project")]
    public async Task WhatIsNotGivenBack_IsNotReported(string statement)
    {
        var (findings, _) = await AnalyzeAsync(statement);

        Assert.IsEmpty(findings);
    }
}
