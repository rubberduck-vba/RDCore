using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics;
using RDCore.Diagnostics.Analyzers;
using RDCore.Parsing;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.Tests.Cli;

namespace RDCore.Tests.Diagnostics;

/// <summary>
/// <c>RDC11060</c>: a <c>ByVal String</c> parameter of a <c>Declare</c>, whose <c>String</c> variable takes what the function writes (observed in Excel): a
/// hint on the parameter, once for each, and not at the calls.
/// </summary>
[TestClass]
public sealed class ByValStringOfADeclareAnalyzerTests
{
    // what is reported, as it is written in the source: each finding is on one line.
    private static string[] Reported(params string[] lines)
    {
        var program = string.Join("\r\n", ["Attribute VB_Name = \"Program\"", .. lines, ""]);
        var uri = new Uri(Path.Combine(ModuleWorkspace.Root, "Program.bas"));
        var source = program.Split("\r\n");
        var findings = new ByValStringOfADeclareAnalyzer().Analyze(new ModuleAnalysisContext(uri, new ModuleParser().Parse(uri, program), null)).ToArray();
        Assert.IsTrue(findings.All(finding => finding.Severity is DiagnosticSeverity.Hint
            && finding.Code == RDCoreDiagnosticId.ByValStringOfADeclareIsGivenBack.ToCode()));
        return [.. findings.OrderBy(finding => finding.Range.Start)
            .Select(finding => source[finding.Range.Start.Line][finding.Range.Start.Character..finding.Range.End.Character])];
    }

    [TestMethod]
    [DataRow("Declare PtrSafe Function Fill Lib \"quack\" (ByVal Buffer As String, ByVal Size As Long) As Long", "ByVal Buffer As String", DisplayName = "a Function")]
    [DataRow("Private Declare PtrSafe Sub Fill Lib \"quack\" (ByVal Buffer As String)", "ByVal Buffer As String", DisplayName = "a Sub")]
    [DataRow("Declare PtrSafe Sub Fill Lib \"quack\" (ByVal Buffer$)", "ByVal Buffer$", DisplayName = "a type-declaration character")]
    public void AByValStringParameterOfADeclare_IsAHint_OnTheParameter(string declare, string parameter)
        => CollectionAssert.AreEqual(new[] { parameter }, Reported(declare));

    [TestMethod]
    public void AParameterADefStrDirectiveCovers_IsAString()
        => CollectionAssert.AreEqual(new[] { "ByVal Buffer" }, Reported("DefStr B", "Declare PtrSafe Sub Fill Lib \"quack\" (ByVal Buffer, ByVal Other)"));

    [TestMethod]
    public void TwoOfThem_InOneDeclare_AreAHintEach_AndTheirCallsNone()
        => CollectionAssert.AreEqual(new[] { "ByVal D As String", "ByVal S As String" }, Reported(
            "Declare PtrSafe Sub Copy Lib \"quack\" (ByVal D As String, ByVal S As String)",
            "Public Sub Main()",
            "    Dim a As String, b As String",
            "    Copy a, b",
            "    Copy (a), b & \"\"",
            "End Sub"));

    [TestMethod]
    [DataRow("Declare PtrSafe Sub Fill Lib \"quack\" (ByRef Buffer As String)", DisplayName = "ByRef String")]
    [DataRow("Declare PtrSafe Sub Fill Lib \"quack\" (Buffer As String)", DisplayName = "String, ByRef with no keyword")]
    [DataRow("Declare PtrSafe Sub Fill Lib \"quack\" (ByVal Buffer As Long)", DisplayName = "ByVal Long")]
    [DataRow("Declare PtrSafe Sub Fill Lib \"quack\" (ByVal Buffer As Variant)", DisplayName = "ByVal Variant")]
    [DataRow("Declare PtrSafe Sub Fill Lib \"quack\" (ByVal Buffer)", DisplayName = "ByVal, with no type")]
    [DataRow("Declare PtrSafe Sub Fill Lib \"quack\" (Buffer As Any)", DisplayName = "As Any")]
    [DataRow("Public Sub Fill(ByVal Buffer As String)\r\nEnd Sub", DisplayName = "a procedure of the project")]
    public void AnyOtherParameter_IsNotReported(string declaration)
        => Assert.IsEmpty(Reported(declaration));

    [TestMethod]
    public void TheMessage_NamesTheParameter_AndSaysTheFunctionMayWrite()
    {
        var uri = new Uri(Path.Combine(ModuleWorkspace.Root, "Program.bas"));
        var program = "Attribute VB_Name = \"Program\"\r\nDeclare PtrSafe Sub Fill Lib \"quack\" (ByVal Buffer As String)\r\n";

        var finding = new ByValStringOfADeclareAnalyzer().Analyze(new ModuleAnalysisContext(uri, new ModuleParser().Parse(uri, program), null)).Single();

        StringAssert.StartsWith(finding.Message, "'Buffer' is ByVal, and the function may still write");
    }
}
