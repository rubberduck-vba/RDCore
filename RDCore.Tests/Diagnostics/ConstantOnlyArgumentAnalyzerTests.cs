using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics;
using RDCore.Diagnostics.Analyzers;
using RDCore.Parsing;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.Tests.Cli;

namespace RDCore.Tests.Diagnostics;

/// <summary>
/// <c>RDC11056</c>: an argument given to a parameter its library marks constant-only (<c>Shelf.Run</c>'s and <c>Box.Run</c>'s <c>Sql</c>) that is not a
/// constant expression (<strong>MS-VBAL §5.6.16.1</strong>), as the static pass decides it and states it of the argument.
/// </summary>
[TestClass]
public sealed class ConstantOnlyArgumentAnalyzerTests
{
    private static readonly (string Name, string Source)[] Modules =
    [
        ("Queries", ModuleWorkspace.StandardModule("Queries", ["Option Explicit", "Public Const Common As String = \"SELECT 2\"",
            "Public Enum Kind", "    kindOne = 1", "End Enum"])),
    ];

    private static async Task<(AnalyzerFinding[] Findings, SDK.Semantics.ArgumentFact[] Facts)> AnalyzeAsync(string body)
    {
        var program = "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\nPrivate Const Sql As String = \"SELECT 1\"\r\nPrivate Field As String\r\n"
            + "Private Function Text() As String\r\nText = \"SELECT 3\"\r\nEnd Function\r\n"
            + "Public Sub Main(Optional ByVal Given As String)\r\nDim v As String\r\nDim b As Shelf.Box\r\nDim o As Object\r\n"
            + body.Replace(" ;; ", "\r\n") + "\r\nEnd Sub\r\n";
        var payload = await ModuleWorkspace.SemanticsAsync([], program, libraries: new ShelfLibrary().Libraries, modules: Modules);
        var model = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == "Program");
        var uri = new Uri(Path.Combine(ModuleWorkspace.Root, "Program.bas"));
        var findings = new ConstantOnlyArgumentAnalyzer().Analyze(new ModuleAnalysisContext(uri, new ModuleParser().Parse(uri, program), model)).ToArray();
        return (findings, [.. model.Procedures.SelectMany(procedure => procedure.Arguments ?? [])]);
    }

    [TestMethod]
    [DataRow("Shelf.Run v", "v", DisplayName = "a variable")]
    [DataRow("Shelf.Run Given", "Given", DisplayName = "a parameter")]
    [DataRow("Shelf.Run Field", "Field", DisplayName = "a module variable")]
    [DataRow("Shelf.Run Text()", "Text()", DisplayName = "a function of the workspace")]
    [DataRow("Shelf.Run Replace(Sql, \"1\", \"2\")", "Replace(Sql, \"1\", \"2\")", DisplayName = "a function of the standard library")]
    [DataRow("Shelf.Run Chr(65)", "Chr(65)", DisplayName = "Chr of a literal")]
    [DataRow("Shelf.Run Sql & v", "Sql & v", DisplayName = "a constant joined with a variable")]
    [DataRow("Shelf.Run Sql:=v", "v", DisplayName = "a named argument")]
    [DataRow("Set b = Shelf.Labelled(\"x\") ;; b.Run v", "v", DisplayName = "a member of a library's class")]
    public async Task AnArgumentThatIsNotAConstantExpression_IsReported(string body, string argument)
    {
        var (findings, _) = await AnalyzeAsync(body);

        var finding = Assert.ContainsSingle(findings);
        Assert.AreEqual(RDCoreDiagnosticId.ArgumentOfAConstantOnlyParameterNotConstant.ToCode(), finding.Code);
        Assert.AreEqual(DiagnosticSeverity.Warning, finding.Severity);
        StringAssert.Contains(finding.Message, "'Sql'");
        var line = body.Split(" ;; ")[^1];
        var start = line.LastIndexOf(argument, StringComparison.Ordinal);
        Assert.AreEqual(start, finding.Range.Start.Character, "the finding is on the argument");
        Assert.AreEqual(start + argument.Length, finding.Range.End.Character);
    }

    [TestMethod]
    [DataRow("Shelf.Run \"SELECT 1\"", DisplayName = "a literal")]
    [DataRow("Shelf.Run Sql", DisplayName = "a Const")]
    [DataRow("Shelf.Run Common", DisplayName = "a Public Const of another module")]
    [DataRow("Shelf.Run Queries.Common", DisplayName = "a qualified Public Const")]
    [DataRow("Shelf.Run Sql & \" WHERE 1 = \" & kindOne & vbCrLf", DisplayName = "constants, an enum member and vbCrLf joined")]
    [DataRow("Shelf.Run CStr(kindOne)", DisplayName = "a conversion function of a constant")]
    [DataRow("Shelf.Run (Sql)", DisplayName = "a constant in parentheses")]
    [DataRow("Shelf.Run Sql:=Sql", DisplayName = "a named argument")]
    [DataRow("Shelf.Labelled v", DisplayName = "a parameter that is not marked")]
    [DataRow("Set o = Shelf.Labelled(\"x\") ;; o.Run v", DisplayName = "a late-bound call")]
    public async Task AConstantExpression_OrAnArgumentWithNoMarkedParameter_IsNotReported(string body)
    {
        var (findings, _) = await AnalyzeAsync(body);

        Assert.IsEmpty(findings);
    }

    // the static pass states the mark of the parameter, and whether the argument is a constant expression only where it is marked.
    [TestMethod]
    [DataRow("Shelf.Run Sql", true, true)]
    [DataRow("Shelf.Run v", true, false)]
    [DataRow("Shelf.Labelled \"x\"", false, false)]
    public async Task TheStaticPass_StatesTheMarkAndTheConstantOfEachArgument(string body, bool constantOnly, bool constant)
    {
        var (_, facts) = await AnalyzeAsync(body);

        var fact = Assert.ContainsSingle(facts.Where(fact => fact.IsLibrary));
        Assert.AreEqual(constantOnly, fact.IsConstantOnly);
        Assert.AreEqual(constant, fact.IsConstantExpression);
    }
}
