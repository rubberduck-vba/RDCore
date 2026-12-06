using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics;
using RDCore.Diagnostics.Analyzers;
using RDCore.Parsing;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Semantics.Refactoring;
using RDCore.Tests.Cli;

namespace RDCore.Tests.Diagnostics;

/// <summary>
/// <c>RDC00319</c>: the accessors of a property written in an order other than <c>Get</c>, <c>Let</c>, <c>Set</c> are a hint, which is about how the module
/// reads and about nothing else. Its fix is to move the accessor up.
/// </summary>
[TestClass]
public sealed class PropertyAccessorOrderAnalyzerTests
{
    private static readonly Uri Document = new(Path.Combine(ModuleWorkspace.Root, "Accessors.bas"));

    // one accessor of a property: G is a Get, L a Let, S a Set.
    private static string Accessor(char kind, string name = "Value") => kind switch
    {
        'G' => $"Public Property Get {name}() As Long\r\n    {name} = 1\r\nEnd Property\r\n",
        'L' => $"Public Property Let {name}(ByVal v As Long)\r\nEnd Property\r\n",
        _ => $"Public Property Set {name}(ByVal o As Object)\r\nEnd Property\r\n",
    };

    private static string Module(params string[] parts) => "Attribute VB_Name = \"Accessors\"\r\n" + string.Join("\r\n", parts);

    private static AnalyzerFinding[] Findings(string module)
        => [.. new PropertyAccessorOrderAnalyzer().Analyze(new ModuleAnalysisContext(Document, new ModuleParser().Parse(Document, module), null))];

    private static void AssertIsAtTheHeaderOf(AnalyzerFinding finding, string module, int accessor)
    {
        var header = module.Split("\r\n").Select((line, index) => (line, index))
            .Where(item => item.line.StartsWith("Public Property", StringComparison.Ordinal)).ElementAt(accessor);
        Assert.AreEqual(header.index, finding.Range.Start.Line);
        Assert.AreEqual(header.line.IndexOf("Value", StringComparison.Ordinal), finding.Range.Start.Character);
    }

    [TestMethod]
    [DataRow("LG", 1, DisplayName = "Let before Get")]
    [DataRow("SG", 1, DisplayName = "Set before Get")]
    [DataRow("SL", 1, DisplayName = "Set before Let")]
    [DataRow("SLG", 1, DisplayName = "Set, Let, Get: at the first accessor out of place")]
    [DataRow("GSL", 2, DisplayName = "Get, Set, Let: the Let after the Set")]
    public void AccessorsOutOfOrder_AreAHint_AtTheFirstOneOutOfPlace(string written, int misplaced)
    {
        var module = Module([.. written.Select(kind => Accessor(kind))]);

        var finding = Assert.ContainsSingle(Findings(module));

        Assert.AreEqual(RDCoreDiagnosticId.PropertyAccessorOrder, finding.Id);
        Assert.AreEqual(DiagnosticSeverity.Hint, finding.Severity);
        AssertIsAtTheHeaderOf(finding, module, misplaced);
        StringAssert.Contains(finding.Message, "'Value'");
        Assert.AreEqual(RefactoringKinds.MoveMemberUp, finding.Fixes?.Refactoring?.Kind, "the fix moves the accessor up");
    }

    [TestMethod]
    [DataRow("GLS", DisplayName = "Get, Let, Set")]
    [DataRow("G", DisplayName = "a lone Get")]
    [DataRow("GS", DisplayName = "a Get with a Set and no Let, in order")]
    [DataRow("GL", DisplayName = "Get, Let")]
    [DataRow("LS", DisplayName = "Let, Set")]
    public void AccessorsInOrder_AreNotReported(string written)
    {
        Assert.IsEmpty(Findings(Module([.. written.Select(kind => Accessor(kind))])));
    }

    [TestMethod]
    public void EachProperty_IsJudgedOnItsOwnAccessors()
    {
        var module = Module(Accessor('G', "First"), Accessor('L', "Second"), Accessor('L', "First"), Accessor('G', "Second"));

        var finding = Assert.ContainsSingle(Findings(module));

        StringAssert.Contains(finding.Message, "'Second'");
    }

    // a comment line, or another member, between the accessors changes where they are written, and not the order they are in.
    [TestMethod]
    [DataRow("' a comment of its own\r\n", DisplayName = "a comment line between them")]
    [DataRow("Public Sub Other()\r\nEnd Sub\r\n", DisplayName = "another member between them")]
    public void AccessorsNotWrittenOneAfterAnother_AreAHint_AtTheOneOutOfPlace(string between)
    {
        var module = Module(Accessor('S'), between, Accessor('G'));

        var finding = Assert.ContainsSingle(Findings(module));

        AssertIsAtTheHeaderOf(finding, module, 1);
    }

    // two accessors in different branches of one #If block are alternatives: only one of them is compiled, and neither comes before the other.
    [TestMethod]
    public void AlternativeAccessors_AreNotJudgedAgainstEachOther()
    {
        var alternatives = Module("#If Win64 Then\r\n" + Accessor('S') + "#Else\r\n" + Accessor('G') + "#End If\r\n");
        var together = Module(Accessor('S') + Accessor('G'));

        Assert.IsEmpty(Findings(alternatives));
        Assert.ContainsSingle(Findings(together));
    }
}
