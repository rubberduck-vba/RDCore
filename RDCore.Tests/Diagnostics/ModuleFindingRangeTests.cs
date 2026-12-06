using RDCore.Diagnostics.Analyzers;
using RDCore.Parsing;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Workspace;
using RDCore.Tests.Cli;

namespace RDCore.Tests.Diagnostics;

/// <summary>
/// A finding of a module as a whole is reported on the module's first line, and its range never ends past the last line of the document: an empty document
/// has the one line, and nothing of it (<c>RDC00101</c> and <c>RDC01010</c>).
/// </summary>
[TestClass]
public sealed class ModuleFindingRangeTests
{
    private static readonly Uri Program = new(Path.Combine(ModuleWorkspace.Root, "Program.bas"));

    private static SourceRange RangeOf(IModuleAnalyzer analyzer, string source)
    {
        var parsed = new ModuleParser().Parse(Program, source);
        var semantics = new ModuleSemanticsDto(Program, false, [], [], []);
        return analyzer.Analyze(new ModuleAnalysisContext(Program, parsed, semantics)).Single().Range;
    }

    private static SourceRange Range(int line, int character, int endLine, int endCharacter)
        => new(new SourcePosition(line, character), new SourcePosition(endLine, endCharacter));

    public static IEnumerable<object[]> Analyzers => [[new OptionExplicitAnalyzer()], [new EmptyModuleAnalyzer()]];

    [TestMethod]
    [DynamicData(nameof(Analyzers))]
    public void AnEmptyDocument_IsReportedOnItsOnlyLine_AndNothingPastIt(IModuleAnalyzer analyzer)
        => Assert.AreEqual(Range(0, 0, 0, 0), RangeOf(analyzer, string.Empty));

    [TestMethod]
    [DynamicData(nameof(Analyzers))]
    public void AOneLineDocumentWithNoNewline_IsReportedWithinItsLine(IModuleAnalyzer analyzer)
        => Assert.AreEqual(Range(0, 0, 0, "' hi".Length), RangeOf(analyzer, "' hi"));

    [TestMethod]
    [DynamicData(nameof(Analyzers))]
    public void AModuleWithALineAfterTheFirst_IsReportedOnItsFirstLineWhole(IModuleAnalyzer analyzer)
        => Assert.AreEqual(Range(0, 0, 1, 0), RangeOf(analyzer, "' hi\r\n"));

    // a block's code is the lines between its header and its end: with none, the module's text is empty and ends where it starts, on the line after the header.
    [TestMethod]
    [DynamicData(nameof(Analyzers))]
    public void ABlockWithAnEmptyBody_EndsWhereItsOwnTextEnds(IModuleAnalyzer analyzer)
    {
        var file = new Uri(Path.Combine(ModuleWorkspace.Root, "Shapes.cls"));
        var parse = FileLevelStatementsOn.Parser().Parse(file, "Public Sub Main()\r\nEnd Sub\r\nModule Helpers\r\nEnd Module\r\n");
        var uri = RDCoreDocument.BlockUri(file, "Helpers");
        var block = new RDCoreDocument(file, parse).ParseOf(uri)!;
        var semantics = new ModuleSemanticsDto(uri, false, [], [], []);

        var range = analyzer.Analyze(new ModuleAnalysisContext(uri, block, semantics)).Single().Range;

        var own = block.SyntaxTree!.SourceLocation.Range;
        Assert.AreEqual(new SourceRange(new SourcePosition(own.Start.Line, 0), own.End), range);
        Assert.IsLessThan(0, range.End.CompareTo(new SourcePosition(own.Start.Line + 1, 0)), "it ends before the line after it, where the block's own end is");
    }
}
