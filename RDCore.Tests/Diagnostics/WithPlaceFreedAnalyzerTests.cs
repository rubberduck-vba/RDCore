using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics;
using RDCore.Diagnostics.Analyzers;
using RDCore.Diagnostics.Model;
using RDCore.Parsing;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.Tests.Cli;

namespace RDCore.Tests.Diagnostics;

/// <summary>
/// <c>RDC11055</c>: a statement inside a <c>With</c> block that frees or replaces the dynamic array the block's place is in, where MS-VBA raises no
/// error 10 and keeps reading the memory it has freed (observed in Excel): a Warning on the statement, and none where MS-VBA raises 10.
/// </summary>
[TestClass]
public sealed class WithPlaceFreedAnalyzerTests
{
    private static async Task<(AnalyzerFinding[] Findings, string[] Lines)> FindingsAsync(params string[] body)
    {
        var program = string.Join("\r\n", [
            "Attribute VB_Name = \"Program\"",
            "Option Explicit",
            "Private Type Pair",
            "    X As Long",
            "    Y As Long",
            "End Type",
            "Private Type Row",
            "    N As Long",
            "    Dyn() As Pair",
            "    Fix(1) As Pair",
            "End Type",
            "Private f(1) As Row",
            "Public Sub Main()",
            "    Dim a() As Row, b() As Row, c() As Row, d As Row, e As Row, r As Row, f(1) As Row, g(1) As Row",
            .. body,
            "End Sub",
            ""]);
        return await AnalyzeAsync(program, []);
    }

    private static async Task<(AnalyzerFinding[] Findings, string[] Lines)> AnalyzeAsync(string program, IReadOnlyList<(string Name, string Source)> modules)
    {
        var payload = await ModuleWorkspace.SemanticsAsync([], program, modules: modules);
        var model = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == "Program");
        var uri = new Uri(Path.Combine(ModuleWorkspace.Root, "Program.bas"));
        return ([.. new WithPlaceFreedAnalyzer().Analyze(new ModuleAnalysisContext(uri, new ModuleParser().Parse(uri, program), model))
            .OrderBy(finding => finding.Range.Start)], program.Split("\r\n"));
    }

    // the type and the arrays are declared in another module: the module's own syntax has no declaration of them.
    [TestMethod]
    [DataRow("    With Fx(0)\r\n        With .Dyn(1)\r\n            Erase Fx\r\n        End With\r\n    End With", "Erase Fx", true,
        DisplayName = "Erase of a fixed array of another module")]
    [DataRow("    With Rz(0).Dyn(1)\r\n        Rz(0) = r\r\n    End With", "Rz(0) = r", true,
        DisplayName = "an element of a dynamic array of another module let a record")]
    [DataRow("    With Fx(0).Dyn(1)\r\n        Erase Fx\r\n    End With", "Erase Fx", false,
        DisplayName = "one block on a fixed array of another module: MS-VBA raises 10")]
    public async Task ATypeAndArraysOfAnotherModule_AreFollowedAsThoseOfTheModule(string body, string statement, bool isReported)
    {
        var program = $"Attribute VB_Name = \"Program\"\r\nOption Explicit\r\nPublic Sub Main()\r\n    Dim r As Row\r\n{body}\r\nEnd Sub\r\n";
        var shapes = ModuleWorkspace.StandardModule("Shapes",
            "Public Type Pair\r\n    X As Long\r\nEnd Type\r\nPublic Type Row\r\n    N As Long\r\n    Dyn() As Pair\r\nEnd Type\r\n"
            + "Public Fx(1) As Row\r\nPublic Rz() As Row");

        var (findings, lines) = await AnalyzeAsync(program, [("Shapes", shapes)]);

        Assert.AreEqual(isReported, findings.Length == 1, string.Join(", ", findings.Select(finding => finding.Message)));
        if (isReported)
        {
            Assert.AreEqual(lines[findings[0].Range.Start.Line].IndexOf(statement, StringComparison.Ordinal), findings[0].Range.Start.Character);
        }
    }

    // the shapes measured in Excel, where MS-VBA raises no error 10: an Erase through blocks nested in each other, and an assignment of the record that
    // holds the dynamic array, an element of a resizable or a fixed-size array or a record variable.
    [TestMethod]
    [DataRow(new[] { "    With f(0)", "        With .Dyn(1)", "            Erase f", "        End With", "    End With" }, "Erase f",
        DisplayName = "Erase of a fixed array, in a block on a field of its element nested in a block on the element")]
    [DataRow(new[] { "    With a(0).Dyn(1)", "        a(0) = r", "    End With" }, "a(0) = r",
        DisplayName = "an element of a dynamic array let a record, in a block on its Dyn(1)")]
    [DataRow(new[] { "    With d.Dyn(0)", "        d = r", "    End With" }, "d = r",
        DisplayName = "a record variable let a record, in a block on its Dyn(0)")]
    [DataRow(new[] { "    With f(0).Dyn(1)", "        f(0) = r", "    End With" }, "f(0) = r",
        DisplayName = "an element of a fixed array let a record, in a block on its Dyn(1)")]
    [DataRow(new[] { "    With f(0)", "        With .Dyn(1)", "            If d.N = 0 Then Erase f", "        End With", "    End With" }, "Erase f",
        DisplayName = "Erase in a block of the inner block")]
    public async Task AStatementThatFreesThePlaceOfTheBlock_IsAWarning(string[] body, string statement)
    {
        var (findings, lines) = await FindingsAsync(body);

        var finding = Assert.ContainsSingle(findings);
        Assert.AreEqual(RDCoreDiagnosticId.WithPlaceFreedInsideTheBlock.ToCode(), finding.Code);
        Assert.AreEqual(DiagnosticSeverity.Warning, finding.Severity);
        Assert.AreEqual(RDCoreDiagnosticsResources.WithPlaceFreedInsideTheBlock_Message, finding.Message);
        var line = lines[finding.Range.Start.Line];
        Assert.AreEqual(line.IndexOf(statement, StringComparison.Ordinal), finding.Range.Start.Character, "on the statement");
    }

    [TestMethod]
    [DataRow(new[] { "    With f(0).Dyn(1)", "        Erase f", "    End With" }, DisplayName = "one block on f(0).Dyn(1): MS-VBA raises 10 at Erase f")]
    [DataRow(new[] { "    With a(0).Dyn(1)", "        a = b", "    End With" }, DisplayName = "a dynamic array let another: MS-VBA raises 10")]
    [DataRow(new[] { "    With a(0).Dyn(1)", "        Erase a", "    End With" }, DisplayName = "a dynamic array erased: MS-VBA raises 10")]
    [DataRow(new[] { "    With a(0).Dyn(1)", "        a(1) = r", "    End With" }, DisplayName = "another element than the block's")]
    [DataRow(new[] { "    With d.Dyn(0)", "        e = r", "    End With" }, DisplayName = "another record than the block's")]
    [DataRow(new[] { "    With f(0)", "        With .Dyn(1)", "        End With", "        Erase f", "    End With" },
        DisplayName = "after the inner block's End With")]
    [DataRow(new[] { "    With f(0)", "        With .Dyn(1)", "        End With", "    End With", "    Erase f" }, DisplayName = "after both blocks")]
    [DataRow(new[] { "    With f(0)", "        With .Dyn(1)", "            Erase g", "        End With", "    End With" },
        DisplayName = "another fixed array")]
    [DataRow(new[] { "    With f(0)", "        With .Fix(1)", "            Erase f", "        End With", "    End With" },
        DisplayName = "a block on a fixed array field: nothing is freed under it")]
    [DataRow(new[] { "    Erase f", "    a(0) = r", "    d = r", "    f(0) = r" }, DisplayName = "no block")]
    [DataRow(new[] { "    With a(0).Dyn(1)", "        ReDim Preserve a(0).Dyn(3)", "    End With" }, DisplayName = "a ReDim: MS-VBA raises 10 there")]
    public async Task AnyOtherStatement_IsNotReported(string[] body)
    {
        var (findings, _) = await FindingsAsync(body);

        Assert.IsEmpty(findings);
    }

    // the block is on the module's array, which the qualified name reaches, and the Erase is of the local that has the same name: another array.
    [TestMethod]
    public async Task AnEraseOfALocalThatHasTheNameOfTheModuleArrayTheBlockIsOn_IsNotReported()
    {
        var (findings, _) = await FindingsAsync("    With Program.f(0)", "        With .Dyn(1)", "            Erase f", "        End With", "    End With");

        Assert.IsEmpty(findings);
    }
}
