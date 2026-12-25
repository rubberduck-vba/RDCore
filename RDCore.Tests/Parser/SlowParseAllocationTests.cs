using RDCore.Parsing;
using RDCore.SDK.Platform;

namespace RDCore.Tests.Parser;

/// <summary>
/// A slow parse uses what an earlier one predicted, so that reading again a module the fast prediction can't read allocates little.
/// </summary>
// another test that parses slowly between the two reads would take the tables that the first one filled.
[TestClass]
[DoNotParallelize]
public sealed class SlowParseAllocationTests
{
    private static readonly Uri Module = new("file:///c:/ws/Module1.bas");

    // ten indented functions: the fifth is followed by a declaration half typed, which the segments can't be found around.
    private static string ADeclarationBeingTyped() => string.Concat(Enumerable.Range(0, 10).Select(i =>
        $"Public Function F{i}(ByVal a As Long, ByVal b As Long) As Long\r\n" +
        "    Dim x As Long\r\n" +
        "    Dim y As Long\r\n" +
        "    x = a + b\r\n" +
        "    y = x * 2\r\n" +
        "    If x > y Then\r\n" +
        "        y = x - 1\r\n" +
        "    End If\r\n" +
        $"    F{i} = x + y\r\n" +
        "End Function\r\n" +
        (i == 4 ? "\r\nPrivate Function Fo\r\n\r\n" : "")));

    // valid VB6: a drawing statement on an object, which the fast prediction refuses, so the member it is in is read slowly.
    private static string AVB6DrawingStatement() =>
        "Public Sub Draw()\r\n" +
        "    Dim x As Long\r\n" +
        "    Dim y As Long\r\n" +
        string.Concat(Enumerable.Repeat(
            "    x = x + 1\r\n" +
            "    y = x * 2\r\n" +
            "    If x > y Then\r\n" +
            "        y = x - 1\r\n" +
            "    End If\r\n", 30)) +
        "    Form1.Picture1.Scale (0, 0)-(100, 100)\r\n" +
        "End Sub\r\n" +
        "Public Sub Other()\r\n" +
        "End Sub\r\n";

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow(true, "HeaderInAMember", DisplayName = "a declaration half typed between two procedures")]
    [DataRow(false, "Stitched", DisplayName = "a VB6 drawing statement")]
    public void AModuleTheFastPredictionRefuses_IsReadWithoutAllocatingHundredsOfMegabytes(bool typing, string path)
    {
        var source = typing ? ADeclarationBeingTyped() : AVB6DrawingStatement();
        var parser = new ModuleParser();

        // the parse moves to a large stack, so both are read there for the second one's bytes to be counted on the thread that parses.
        var (second, bytes) = LargeStackThread.Run(() =>
        {
            _ = parser.Parse(Module, source);
            var before = GC.GetAllocatedBytesForCurrentThread();
            var parsed = parser.Parse(Module, source);
            return (parsed, GC.GetAllocatedBytesForCurrentThread() - before);
        });

        TestContext.WriteLine($"{bytes:N0} bytes, {source.Length:N0} characters");
        Assert.AreEqual(2, parser.Statistics[Enum.Parse<SegmentationStatistics.Path>(path)], "the module was read the slow way");
        Assert.AreEqual(typing, !second.SyntaxErrors.IsEmpty, string.Join("; ", second.SyntaxErrors.Select(error => error.Verbose)));
        Assert.IsLessThan(30L * 1024 * 1024, bytes, "bytes allocated by a second parse");
    }
}
