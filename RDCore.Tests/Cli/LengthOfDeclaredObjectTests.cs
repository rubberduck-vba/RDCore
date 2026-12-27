using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ObjectValueGrid;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §6.1.2.11.1.22</strong> <c>Len</c> of an object counts the characters of its value, whatever holds the object: <c>Len(g)</c> with
/// <c>Dim g As Range</c>, on a cell that holds 5, is 1, as with an <c>Object</c>, observed in Excel 16.0.20625, 64-bit. The automation server of
/// <see cref="ObjectValueGrid"/> stands in for the <c>Range</c>.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 6.1.2.11.1.22 Len / LenB")]
public sealed class LengthOfDeclaredObjectTests
{
    public TestContext TestContext { get; set; } = null!;

    // Excel answered 10 for a date it writes in 10 characters: this one has 10 in en-US, and not the 8 of a Date's size.
    [TestMethod]
    [DataRow("5#", 1, VBExecutionEngine.Interpreter)]
    [DataRow("5#", 1, VBExecutionEngine.Compiled)]
    [DataRow("#12/31/2026#", 10, VBExecutionEngine.Interpreter)]
    [DataRow("#12/31/2026#", 10, VBExecutionEngine.Compiled)]
    [DataRow("\"Total\"", 5, VBExecutionEngine.Interpreter)]
    [DataRow("\"Total\"", 5, VBExecutionEngine.Compiled)]
    [DataRow("Empty", 0, VBExecutionEngine.Interpreter)]
    [DataRow("Empty", 0, VBExecutionEngine.Compiled)]
    public Task LenAndLenB_OfAnObject_MeasureTheTextOfItsValue_HoweverItIsHeld(string literal, int characters, VBExecutionEngine engine)
        => AssertCells(
            [.. SubjectsOf(OfAServer, "Variant", literal), .. SubjectsOf(OfTheProject, "Variant", literal)],
            [Is("x = (Len({o}))", $"Long {characters}"), Is("x = (LenB({o}))", $"Long {2 * characters}")], engine, TestContext);
}
