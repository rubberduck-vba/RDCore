using RDCore.Runtime.Compiled;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A statement that runs again is given what was decided of its own arguments the first time, whichever engine runs it: the name each dictionary access
/// gives the default member, and the order the arguments of an event are evaluated in.
/// </summary>
[TestClass]
public sealed class RepeatedStatementArgumentTests
{
    private static readonly (string, string)[] Classes =
    [
        ("Src", ClassModule("Src",
            "Public Event Two(ByVal A As Long, ByVal B As Long)",
            "Public Property Get Item(ByVal Key As String) As String",
            "Attribute Item.VB_UserMemId = 0",
            "Item = Key & \"+\"",
            "End Property",
            "Private Function F(ByVal N As Long) As Long",
            "Debug.Print \"F\" & N",
            "F = N",
            "End Function",
            "Public Sub Fire()",
            "RaiseEvent Two(F(1), F(2))",
            "End Sub")),
        ("Sink", ClassModule("Sink",
            "Public WithEvents S As Src",
            "Private Sub S_Two(ByVal A As Long, ByVal B As Long)",
            "Debug.Print A & \" \" & B",
            "End Sub")),
    ];

    [TestMethod]
    [DataRow("With o: Debug.Print !Alpha; !Beta; !Alpha: End With", "Alpha+Beta+Alpha+", DisplayName = "two names in one With block (MS-VBAL 5.6.14, 5.6.15)")]
    [DataRow("o.Fire", "F1,F2,1 2", DisplayName = "an event whose arguments each make a call (MS-VBAL 5.4.2.20)")]
    public async Task AStatementThatRunsAgain_IsGivenItsOwnArguments_InTheirOrder(string statement, string eachTime)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            ExecuteResult? result = null;
            using var running = CompiledExecution.Running(engine);
            await InspectAsync(Classes, string.Join("\r\n",
                "Attribute VB_Name = \"Program\"",
                "Public Sub Main()",
                "Dim o As New Src, heard As New Sink, i As Long",
                "Set heard.S = o",
                "For i = 1 To 2",
                statement,
                "Next",
                "End Sub") + "\r\n", (_, run, _) =>
                {
                    result = run;
                    return Task.CompletedTask;
                }, engine: engine);

            Assert.AreEqual(ExecutionOutcome.Completed, result!.Outcome, result.ErrorMessage);
            Assert.AreEqual($"{eachTime},{eachTime}", string.Join(",", result.Output.Select(line => line.Trim())), $"{engine}");
        }
    }
}
