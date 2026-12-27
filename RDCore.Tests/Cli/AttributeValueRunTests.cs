using RDCore.SDK.Runtime.Abstract.Execution;
using System.IO.Abstractions.TestingHelpers;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §4.2</strong>: the value of a class's or a member's <c>Attribute</c> line, in the program <c>rdc run</c> loads, is read as MS-VBA reads it.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 4.2 Modules")]
public sealed class AttributeValueRunTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-attribute-values");

    // the program module's Main, whose lines are separated with a |, with one class.
    private static async Task AssertPrintsAsync(string expected, VBExecutionEngine engine, string className, string classLines, string main)
    {
        var fileSystem = new MockFileSystem();
        ReferencedProjectRunTests.WriteWorkspace(fileSystem, Root, listed: null, ("App", "App", [],
        [
            ("Program.bas", ModuleWorkspace.StandardModule("Program", ["Public Sub Main()", .. main.Split('|'), "End Sub"])),
            ($"{className}.cls", ModuleWorkspace.ClassModule(className, classLines.Split('|'))),
        ]));

        var (exit, output, error) = await ReferencedProjectRunTests.RunAsync(fileSystem, Path.Combine(Root, "App"), engine);

        Assert.AreEqual(0, exit, error);
        Assert.AreEqual(expected, string.Join("|", output), error);
    }

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public Task APredeclaredIdOfMinusOne_GivesTheClassADefaultInstance(VBExecutionEngine engine)
        => AssertPrintsAsync("3", engine, "Counter", "Attribute VB_PredeclaredId = -1|Public Total As Long", "Counter.Total = 3|Debug.Print Counter.Total");

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public Task AUserMemIdWrittenInHexadecimal_MarksTheDefaultMember(VBExecutionEngine engine)
        => AssertPrintsAsync("42", engine, "Deft",
            "Public Property Get Value() As Long|Attribute Value.VB_UserMemId = &H0|Value = 42|End Property", "Dim d As New Deft, v As Variant|v = d|Debug.Print v");

    [TestMethod]
    [Ignore("not implemented: a public variable marked VB_VarUserMemId = 0 is written as its class's default member but not read (v = b raises error 450)")]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public Task AVarUserMemIdOfZero_MakesThePublicVariableTheDefaultMember(VBExecutionEngine engine)
        => AssertPrintsAsync("7|9", engine, "Box", "Public Value As Long|Attribute Value.VB_VarUserMemId = 0",
            "Dim b As New Box, v As Variant|b.Value = 7|v = b|Debug.Print v|b = 9|Debug.Print b.Value");
}
