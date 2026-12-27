using RDCore.Parsing;
using RDCore.Parsing.Syntax;

namespace RDCore.Tests.Parser;

/// <summary>
/// Slow parses keep what they predict for the next one, and never share it with another that runs at the same time.
/// </summary>
[TestClass]
public sealed class FullContextTablesTests
{
    [TestMethod]
    public void TablesThatAreLent_AreNoOneElses_UntilTheyAreReturned()
    {
        using var first = FullContextTables.Lend();
        var second = FullContextTables.Lend();
        var tables = second.Tables;

        Assert.AreNotSame(first.Tables, tables);

        // returned twice, they are still lent to one parse only, not to the next two.
        second.Dispose();
        second.Dispose();
        FullContextTables.Loan[] loans = [FullContextTables.Lend(), FullContextTables.Lend()];
        var lent = loans.Select(loan => loan.Tables).Append(first.Tables).ToHashSet(ReferenceEqualityComparer.Instance);
        Array.ForEach(loans, loan => loan.Dispose());

        Assert.HasCount(loans.Length + 1, lent);
        _ = Assert.ThrowsExactly<ObjectDisposedException>(() => second.Tables);
    }

    // the grammar's own tables are every parse's, on any thread.
    [TestMethod]
    public void ASlowParse_KeepsNothingItPredictsWithTheFullContext_InTheTablesEveryParseShares()
    {
        var parser = new ModuleParser();

        var parsed = parser.Parse(new Uri("file:///c:/ws/Module1.bas"),
            "Sub Main()\r\n    If q Then\r\n        Form1.Picture1.Scale (0, 0)-(100, 100)\r\n    End If\r\nEnd Sub\r\nSub Other()\r\nEnd Sub\r\n");

        Assert.IsEmpty(parsed.SyntaxErrors);
        Assert.AreEqual(1, parser.Statistics[SegmentationStatistics.Path.Stitched], "premise: the module was read the slow way");
        Assert.IsEmpty(VBAParser._ATN.decisionToDFA.Where(decision => decision.s0full.Get() is { } start && (!decision.IsPrecedenceDfa || start.EdgeMap.Count > 0)));
    }
}
