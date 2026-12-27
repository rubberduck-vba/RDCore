using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics;
using RDCore.Diagnostics.Analyzers;
using RDCore.Parsing;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.Tests.Cli;

namespace RDCore.Tests.Diagnostics;

/// <summary>
/// <c>RDC11061</c>: a <c>Variant</c> written <c>ByVal</c> for a <c>Declare</c>'s <c>As Any</c> parameter, where MS-VBA gives the library the <c>Variant</c>'s
/// type number (observed in Excel): a hint on the argument, once per call, and none for a <c>Variant</c> that surely holds an object.
/// </summary>
[TestClass]
public sealed class ByValVariantToAsAnyAnalyzerTests
{
    private static async Task<(AnalyzerFinding[] Findings, string[] Lines)> AnalyzeAsync(string body)
    {
        var program = string.Join("\r\n", [
            "Attribute VB_Name = \"Program\"",
            "Option Explicit",
            "Private Declare PtrSafe Sub Fill Lib \"quack\" (A As Any)",
            "Private Declare PtrSafe Sub FillByVal Lib \"quack\" (ByVal A As Any)",
            "Private Declare PtrSafe Sub FillTwo Lib \"quack\" (A As Any, B As Any)",
            "Private Declare PtrSafe Function Half Lib \"quack\" (A As Any) As Long",
            "Private Declare PtrSafe Sub FillLong Lib \"quack\" (ByVal A As Long)",
            "Private Declare PtrSafe Sub FillRef Lib \"quack\" (A As Long)",
            "Private Declare PtrSafe Sub FillVariant Lib \"quack\" (A As Variant)",
            "Private Type R",
            "    V As Variant",
            "End Type",
            "Private Const K As Variant = 5",
            "Private Field As Variant",
            "Private Function Made() As Variant",
            "End Function",
            "Public Sub Main()",
            "End Sub",
            "Public Function Result(Optional p As Variant) As Variant",
            "    Dim v As Variant, w(1) As Variant, x As R, n As Long, o As Box",
            body,
            "End Function",
            ""]);
        var payload = await ModuleWorkspace.SemanticsAsync([("Box", ModuleWorkspace.ClassModule("Box", "Public Name As Variant"))], program);
        var model = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == "Program");
        var uri = new Uri(Path.Combine(ModuleWorkspace.Root, "Program.bas"));
        return ([.. new ByValVariantToAsAnyAnalyzer().Analyze(new ModuleAnalysisContext(uri, new ModuleParser().Parse(uri, program), model))],
            program.Split("\r\n"));
    }

    [TestMethod]
    [DataRow("Fill ByVal v", "ByVal v", "v", DisplayName = "a variable")]
    [DataRow("Call Fill(ByVal v)", "ByVal v", "v", DisplayName = "in a Call statement")]
    [DataRow("n = Half(ByVal v)", "ByVal v", "v", DisplayName = "in an expression")]
    [DataRow("Fill A:=ByVal v", "ByVal v", "v", DisplayName = "a named argument")]
    [DataRow("FillByVal ByVal v", "ByVal v", "v", DisplayName = "a ByVal As Any parameter")]
    [DataRow("Fill ByVal p", "ByVal p", "p", DisplayName = "a parameter")]
    [DataRow("Fill ByVal Field", "ByVal Field", "Field", DisplayName = "a module variable")]
    [DataRow("Fill ByVal w(0)", "ByVal w(0)", "w(0)", DisplayName = "an element of an array")]
    [DataRow("Fill ByVal x.V", "ByVal x.V", "x.V", DisplayName = "a field of a record")]
    [DataRow("Fill ByVal o.Name", "ByVal o.Name", "o.Name", DisplayName = "a public variable of an object")]
    [DataRow("Fill ByVal Made()", "ByVal Made()", "Made()", DisplayName = "a function result")]
    [DataRow("Fill ByVal Result", "ByVal Result", "Result", DisplayName = "the function's result variable")]
    [DataRow("v = 5\r\nFill ByVal v", "ByVal v", "v", DisplayName = "a local that holds a number")]
    [DataRow("If n > 0 Then Set v = New Box Else v = 1\r\nFill ByVal v", "ByVal v", "v", DisplayName = "a local that may hold an object or a number")]
    [DataRow("If n > 0 Then Set v = New Box Else Set v = Made()\r\nFill ByVal v", "ByVal v", "v", DisplayName = "a local whose values are not all known")]
    public async Task AVariantWrittenByVal_ToAnAsAnyParameter_IsAHint_ThatNamesIt(string body, string argument, string variant)
    {
        var (findings, lines) = await AnalyzeAsync(body);

        Assert.HasCount(1, findings);
        var finding = findings[0];
        Assert.AreEqual(RDCoreDiagnosticId.ByValVariantGivenToAsAny.ToCode(), finding.Code);
        Assert.AreEqual(DiagnosticSeverity.Hint, finding.Severity);
        var statement = body.Split("\r\n")[^1];
        var line = Array.IndexOf(lines, statement);
        var start = statement.IndexOf(argument, StringComparison.Ordinal);
        Assert.AreEqual((line, start, line, start + argument.Length),
            (finding.Range.Start.Line, finding.Range.Start.Character, finding.Range.End.Line, finding.Range.End.Character));
        StringAssert.Contains(finding.Message, $"CLng({variant})");
    }

    [TestMethod]
    public async Task TwoSuchArguments_OfOneCall_AreOneHint_OnTheFirst()
    {
        var (findings, _) = await AnalyzeAsync("FillTwo ByVal v, ByVal p");

        Assert.HasCount(1, findings);
        StringAssert.Contains(findings[0].Message, "CLng(v)");
    }

    [TestMethod]
    public async Task TwoCalls_AreAHintEach()
    {
        var (findings, _) = await AnalyzeAsync("n = Half(ByVal v) + Half(ByVal v)");

        Assert.HasCount(2, findings);
    }

    [TestMethod]
    [DataRow("Fill v", DisplayName = "without ByVal")]
    [DataRow("Fill ByVal CLng(v)", DisplayName = "converted")]
    [DataRow("Fill ByVal n", DisplayName = "a Long")]
    [DataRow("Fill ByVal o", DisplayName = "an object variable")]
    [DataRow("Fill ByVal K", DisplayName = "a constant")]
    [DataRow("Fill ByVal w", DisplayName = "a whole Variant array")]
    [DataRow("Fill ByVal v + 1", DisplayName = "an operation")]
    [DataRow("Fill ByVal (v)", DisplayName = "in parentheses")]
    [DataRow("FillLong ByVal v", DisplayName = "a ByVal Long parameter")]
    [DataRow("FillRef ByVal v", DisplayName = "a ByRef Long parameter")]
    [DataRow("FillVariant ByVal v", DisplayName = "a Variant parameter")]
    [DataRow("Set v = New Box\r\nFill ByVal v", DisplayName = "a local that holds a new object")]
    [DataRow("Set v = o\r\nFill ByVal v", DisplayName = "a local Set from an object variable")]
    [DataRow("Set v = Nothing\r\nFill ByVal v", DisplayName = "a local that holds Nothing")]
    public async Task WhatIsNotCovered_IsNotReported(string body)
    {
        var (findings, _) = await AnalyzeAsync(body);

        Assert.IsEmpty(findings);
    }
}
