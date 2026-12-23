using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Cli;

/// <summary>
/// MS-VBAL 5.5.1.2.3: a number that is no date's serial, assigned to a Date. MS-VBA raises error 13 for one a Variant holds, and 6 for one of a declared type.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.5.1.2.3 Let-coercion to and from Date")]
public sealed class VariantNumberPastTheDatesTests
{
    private static Task<string[]> RunMainAsync(VBExecutionEngine engine, params string[] lines)
        => ModuleWorkspace.RunAsync([], ModuleWorkspace.StandardModule("Program", ["Public Sub Main()", .. lines, "End Sub"]), engine);

    // Excel 16.0.20625, where the Variant holds what #12/31/9999# + 1 gives a Variant, the Double 2958466: "into a Date 0 err 13".
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ADoubleAVariantHolds_PastTheLastDate_IsATypeMismatch_AndTheDateKeepsItsValue(VBExecutionEngine engine)
        => CollectionAssert.AreEqual(new[] { "13", "0" }, await RunMainAsync(engine,
            "Dim e As Date, v As Variant",
            "v = 2958466#",
            "On Error Resume Next",
            "e = v",
            "Debug.Print Err.Number",
            "Debug.Print CDbl(e)"));

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ANumberOfADeclaredType_PastTheLastDate_IsAnOverflow(VBExecutionEngine engine)
        => CollectionAssert.AreEqual(new[] { "6" }, await RunMainAsync(engine,
            "Dim e As Date",
            "On Error Resume Next",
            "e = 3000000",
            "Debug.Print Err.Number"));

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ADoubleAVariantHolds_OfTheLastDate_IsThatDate(VBExecutionEngine engine)
        => CollectionAssert.AreEqual(new[] { "0", "2958465" }, await RunMainAsync(engine,
            "Dim e As Date, v As Variant",
            "v = 2958465#",
            "On Error Resume Next",
            "e = v",
            "Debug.Print Err.Number",
            "Debug.Print CDbl(e)"));
}
