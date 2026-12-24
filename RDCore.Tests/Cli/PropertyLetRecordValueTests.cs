using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// An assignment to a <c>Property Let</c> whose value parameter is a record of a user-defined type gives the procedure a copy of the record, whatever
/// gives it: what it does to the parameter does not reach the caller's record. Observed in Excel.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.4.3.8 Let Statement")]
[TestCategory("MS-VBAL 5.3.1.7 Property Declarations")]
public sealed class PropertyLetRecordValueTests
{
    private static readonly IReadOnlyList<(string Name, string Source)> Types =
    [
        ("Globals", StandardModule("Globals", "Option Explicit",
            "Public Type TRec", "    N As Long", "End Type",
            "Public Type TOuter", "    Inner As TRec", "End Type")),
    ];

    private static readonly IReadOnlyList<(string Name, string Source)> Holder =
    [
        ("Holder", ClassModule("Holder", "Option Explicit",
            "Private held As TRec",
            "Public Property Let P(v As TRec)",
            "    v.N = v.N + 1",
            "    held = v",
            "End Property",
            "Public Function Kept() As Long",
            "    Kept = held.N",
            "End Function")),
    ];

    // Program declares a Property Let R of its own, and Main runs the lines given.
    private static string Program(params string[] body)
        => StandardModule("Program",
        [
            "Option Explicit",
            "Private held As TRec",
            "Public Property Let R(v As TRec)",
            "    v.N = v.N + 1",
            "    held = v",
            "End Property",
            "Public Function Make() As TRec",
            "    Make.N = 5",
            "End Function",
            "Public Sub Main()",
            .. body,
            "End Sub",
        ]);

    private static async Task AssertPrintsAsync(string program, params string[] expected)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            CollectionAssert.AreEqual(expected, await RunAsync(Holder, Types, program, engine), engine.ToString());
        }
    }

    [TestMethod]
    [DataRow("Dim x As TRec: x.N = 5", "x", DisplayName = "a variable")]
    [DataRow("", "Make()", DisplayName = "a function's result")]
    [DataRow("Dim t(0) As TRec: t(0).N = 5", "t(0)", DisplayName = "an element of an array of records")]
    [DataRow("Dim o As TOuter: o.Inner.N = 5", "o.Inner", DisplayName = "a record inside a record")]
    public async Task APropertyLet_OfAStandardModule_IsGivenTheRecord(string declaration, string source)
        => await AssertPrintsAsync(Program(declaration, $"R = {source}", "Debug.Print held.N"), "6");

    [TestMethod]
    public async Task APropertyLet_OfAClass_IsGivenTheRecord()
        => await AssertPrintsAsync(Program("Dim h As Holder", "Set h = New Holder", "Dim x As TRec", "x.N = 5", "h.P = x", "Debug.Print h.Kept()"), "6");

    // RDCore gives the procedure a copy, as an assignment of a record does everywhere else. Observed in Excel.
    [TestMethod]
    [DataRow("Dim x As TRec: x.N = 5", "R = x", "x.N", DisplayName = "a variable, to a standard module")]
    [DataRow("Dim x As TRec, h As New Holder: x.N = 5", "h.P = x", "x.N", DisplayName = "a variable, to a class")]
    [DataRow("Dim t(0) As TRec: t(0).N = 5", "R = t(0)", "t(0).N", DisplayName = "an element of an array of records")]
    [DataRow("Dim o As TOuter: o.Inner.N = 5", "R = o.Inner", "o.Inner.N", DisplayName = "a record inside a record")]
    public async Task APropertyLet_ThatWritesItsRecord_LeavesTheCallersRecord(string declaration, string assignment, string read)
        => await AssertPrintsAsync(Program(declaration, assignment, $"Debug.Print {read}"), "5");

    // a record of a type the project declares is given to no late-bound member (VBC09382).
    [TestMethod]
    public async Task APropertyLet_ReachedLateBound_IsRefusedTheRecord_WhenCompiling()
    {
        var errors = await LoadErrorsAsync(Holder, Types,
            Program("Dim o As Object", "Set o = New Holder", "Dim x As TRec", "o.P = x"));

        Assert.HasCount(1, errors, string.Join(" | ", errors));
        Assert.StartsWith("Only user-defined types defined in public object modules", errors[0]);
    }
}
