using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RDCore.CLI.Host.Handlers;
using RDCore.Parsing;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Host;
using RDCore.Runtime.Support.Host.Handlers;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.Tests.Platform;

namespace RDCore.Tests.Cli;

/// <summary>
/// A class edited between two runs of a session while a module variable still holds an object of it: the object goes on, with the fields its class has now
/// (MS-VBA goes on with the object after the same edit at a stop, recorded in Excel).
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.2.3.1 Module Variable Declaration Lists")]
public sealed class ClassEditedBetweenRunsTests
{
    private const string Module2 = "Public Held As Ship";

    private static string ProgramOf(string line) => ModuleWorkspace.StandardModule("Program", ["Public Sub Main()", .. line.Split('|'), "End Sub"]);

    private static string Ship(string lines) => ModuleWorkspace.ClassModule("Ship", lines.Split('|'));

    // runs the first line with the class as it was, then gives the session the class as it is and does the rest in it.
    private static Task AfterTheEditAsync(string before, string after, string second, VBExecutionEngine engine, Func<EnvironmentSessionProvider, Task> then)
        => ModuleWorkspace.InspectAsync([("Ship", Ship(before))], ProgramOf("Set Held = New Ship|Held.A = 7"), async (provider, first, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.Completed, first.Outcome, first.ErrorMessage);
            Assert.IsEmpty(await ModuleWorkspace.ReloadAsync(provider,
            [
                ("Ship", ModuleType.ClassModule, Ship(after)),
                ("Module2", ModuleType.StdModule, ModuleWorkspace.StandardModule("Module2", Module2)),
                ("Program", ModuleType.StdModule, ProgramOf(second)),
            ]));
            await then(provider);
        }, engine: engine, modules: [("Module2", ModuleWorkspace.StandardModule("Module2", Module2))]);

    private static async Task<string> RunAsync(EnvironmentSessionProvider provider, string line)
    {
        var parse = new ModuleParser().Parse(Wire.FileUri(Path.Combine(ModuleWorkspace.Root, "Program.bas")), ProgramOf(line));
        var ran = await new HostExecuteHandler(provider, Substitute.For<IErrorDetailsRecorder>(), NullLogger<HostExecuteHandler>.Instance)
            .Handle(new HostExecuteParams
            {
                Json = PlatformJson.Serialize(new HostExecutePayload(new UriBuilder(Wire.FileUri(ModuleWorkspace.Root)) { Fragment = "Program" }.Uri, parse)),
                ModuleName = "Program",
                EntryPoint = "Main",
            }, CancellationToken.None);
        return $"{ran.Outcome}: {string.Join("|", ran.Output)}{ran.ErrorMessage}";
    }

    [TestMethod]
    [DataRow("Public A As Long|Public D As Long", "Held.D = Held.D + 5|Debug.Print Held.A & \" \" & Held.D", "7 5", DisplayName = "a number")]
    [DataRow("Public D As Long|Public A As Long", "Held.D = Held.D + 5|Debug.Print Held.A & \" \" & Held.D", "7 5", DisplayName = "a number, before the field it had")]
    [DataRow("Public A As Long|Public D As String", "Debug.Print Held.A & \" [\" & Held.D & \"]\"", "7 []", DisplayName = "a string")]
    [DataRow("Public A As Long|Public D As Object", "Debug.Print Held.A & \" \" & (Held.D Is Nothing)", "7 True", DisplayName = "an object")]
    [DataRow("Public A As Long|Private D(1 To 2) As Long|Public Function Sum() As Long|D(2) = D(2) + 4|Sum = D(1) + D(2)|End Function",
        "Debug.Print Held.A & \" \" & Held.Sum()", "7 4", DisplayName = "an array its own code uses")]
    public async Task AFieldAdded_IsTheObjectsThatAVariableHolds(string after, string second, string prints)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            await AfterTheEditAsync("Public A As Long", after, second, engine,
                async provider => Assert.AreEqual($"Completed: {prints}", await RunAsync(provider, second), engine.ToString()));
        }
    }

    // the object is let go of by a reset, with no run between the edit and it.
    [TestMethod]
    public async Task AFieldAdded_IsTheObjectsThatAResetLetsGoOf()
        => await AfterTheEditAsync("Public A As Long", "Public A As Long|Public D As Long|Private Sub Class_Terminate()|Debug.Print A & \" \" & D|End Sub",
            "Debug.Print 1", VBExecutionEngine.Compiled, async provider =>
            {
                var reset = await provider.ReleaseAsync(Substitute.For<IErrorDetailsRecorder>(), CancellationToken.None);

                Assert.AreEqual("Completed: 7 0", $"{reset.Outcome}: {string.Join("|", reset.Output)}{reset.ErrorMessage}");
            });

    // the field the class no longer has is named by nothing, and one it has as another type is a field of that type.
    [TestMethod]
    [DataRow("Public B As Long", "Held.B = Held.B + 1|Debug.Print Held.B", "1", DisplayName = "replaced by another")]
    [DataRow("Public A As String", "Held.A = Held.A & \"x\"|Debug.Print Held.A", "x", DisplayName = "given another type")]
    public async Task AFieldChanged_IsTheClassesField(string after, string second, string prints)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            await AfterTheEditAsync("Public A As Long", after, second, engine,
                async provider => Assert.AreEqual($"Completed: {prints}", await RunAsync(provider, second), engine.ToString()));
        }
    }
}
