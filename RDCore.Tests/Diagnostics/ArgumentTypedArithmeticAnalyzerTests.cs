using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics.Analyzers;
using RDCore.Parsing;
using RDCore.Tests.Cli;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.Diagnostics;

namespace RDCore.Tests.Diagnostics;

/// <summary>
/// <c>RDC11018</c>: integer arithmetic of <c>Abs</c>, <c>Int</c> or <c>Fix</c> of a typed number, which MS-VBA types as the number's type where MS-VBAL declares
/// <c>Variant</c>: it can overflow where a <c>Variant</c> operation would widen (observed in Excel).
/// </summary>
[TestClass]
public sealed class ArgumentTypedArithmeticAnalyzerTests
{
    private static async Task<AnalyzerFinding[]> FindingsAsync(string statement, bool is64Bit = true)
    {
        var program = "Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\nDim n As Integer, b As Byte, l As Long, d As Double, v As Variant, x As Variant, p As LongPtr\r\n"
            + statement + "\r\nEnd Sub\r\n";
        var payload = await ModuleWorkspace.SemanticsAsync([], program, environment: profile => profile with { Is64Bit = is64Bit });
        var model = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == "Program");
        var uri = new Uri(Path.Combine(ModuleWorkspace.Root, "Program.bas"));
        return [.. new ArgumentTypedArithmeticAnalyzer().Analyze(new ModuleAnalysisContext(uri, new ModuleParser().Parse(uri, program), model))];
    }

    [TestMethod]
    [DataRow("x = Fix(n) * 7000", "Integer", DisplayName = "Fix of an Integer, times an Integer")]
    [DataRow("x = Int(n) + 32000", "Integer", DisplayName = "Int of an Integer, plus an Integer")]
    [DataRow("x = 1 - Abs(n)", "Integer", DisplayName = "Abs of an Integer, as the right operand")]
    [DataRow("x = Abs(b) + b", "Byte", DisplayName = "Abs of a Byte, plus a Byte")]
    [DataRow("x = Fix(l) * l", "Long", DisplayName = "Fix of a Long, times a Long")]
    [DataRow("x = Abs(Len(CStr(v))) * 7000", "Long", DisplayName = "Abs of the length of a String, a Long")]
    public async Task IntegerArithmeticOfACallTypedByItsArgument_IsAWarning(string statement, string type)
    {
        var finding = Assert.ContainsSingle(await FindingsAsync(statement));

        Assert.AreEqual(RDCoreDiagnosticId.ArgumentTypedArithmeticOverflow, finding.Id);
        Assert.AreEqual(DiagnosticSeverity.Warning, finding.Severity);
        StringAssert.Contains(finding.Message, type);
    }

    // MS-VBAL §2.2: a 32-bit LongPtr is a Long, and Fix of one is; a 64-bit one is a LongLong, which the finding leaves out.
    [TestMethod]
    [DataRow(false, 1, DisplayName = "32-bit")]
    [DataRow(true, 0, DisplayName = "64-bit")]
    public async Task IntegerArithmeticOfFixOfALongPtr_IsAWarningWhereItIsALong(bool is64Bit, int expected)
        => Assert.HasCount(expected, await FindingsAsync("x = Fix(p) * 7000", is64Bit));

    [TestMethod]
    [DataRow("x = Fix(v) * 7000", DisplayName = "a Variant argument: the call is a Variant, as declared")]
    [DataRow("x = Fix(d) * 7000", DisplayName = "a Double: Double arithmetic overflows as a Variant's does")]
    [DataRow("x = Fix(n) / 7", DisplayName = "a division is a Double")]
    [DataRow("x = VBA.Fix(n) * 7000", DisplayName = "qualified by the library: the call is a Variant, as declared")]
    [DataRow("x = Sgn(n) * 7000", DisplayName = "Sgn is an Integer whatever it is given")]
    [DataRow("x = Len(CStr(v)) * 7000", DisplayName = "the length of a String")]
    [DataRow("x = Asc(\"A\") * 700", DisplayName = "Asc returns an Integer, as MS-VBAL declares it")]
    [DataRow("x = Fix(n)", DisplayName = "no operation")]
    public async Task AnythingElse_IsNotReported(string statement)
        => Assert.IsEmpty(await FindingsAsync(statement));

    // the two operations of the chain begin at the same position: each is located at its own operator.
    [TestMethod]
    public async Task EachOperationOfAChain_IsReportedAtItsOperator()
    {
        var findings = await FindingsAsync("x = Fix(n) * 7000 + Fix(n)");

        CollectionAssert.AreEquivalent(
            new[] { (3, 11, 3, 12), (3, 18, 3, 19) },
            findings.Select(finding => (finding.Range.Start.Line, finding.Range.Start.Character, finding.Range.End.Line, finding.Range.End.Character)).ToArray());
    }
}
