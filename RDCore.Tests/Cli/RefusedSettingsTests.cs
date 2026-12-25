using NSubstitute;
using RDCore.CLI.App.Commands;
using RDCore.CLI.ConsoleIO;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Hosting;
using RDCore.SDK.Server.Configuration;
using System.Text.Json;

namespace RDCore.Tests.Cli;

/// <summary>
/// The platform's settings file refused (<see cref="ExecutionPolicy.RefusedSettings"/>): nothing that runs code runs any, each says why, and what runs none
/// goes on.
/// </summary>
[TestClass]
public sealed class RefusedSettingsTests
{
    private const string File = "platform-settings.json";

    // a policy whose rules allow everything: what refuses is the file, and no rule.
    private static readonly PlatformSettingsRefusal Refusal =
        JsonSerializer.Deserialize<PlatformSettingsRefusal>($$"""{ "Reason": "SettingsFile_NotAnObject", "Arguments": [ "{{File}}" ] }""")!;

    private static readonly string Program = ModuleWorkspace.StandardModule("Program",
        "Public Ran As Long",
        "Public Sub Main()",
        "    Ran = Ran + 1",
        "    Debug.Print \"ran\"",
        "End Sub",
        "Public Function Runs() As Long",
        "    Runs = Ran",
        "End Function");

    private static RuntimeEnvironmentProfile Refused(RuntimeEnvironmentProfile profile)
        => profile with { Policy = ExecutionPolicy.Default with { RefusedSettings = Refusal } };

    private static void AssertRefused(ExecutionOutcome outcome, string? message)
    {
        Assert.AreEqual(ExecutionOutcome.Refused, outcome, message);
        Assert.AreEqual(Refusal.Message, message);
        Assert.Contains(File, message!);
    }

    // a program, or a statement of a console, which the host runs the same way: under the debugger and not.
    [TestMethod]
    [DataRow(false, DisplayName = "a run")]
    [DataRow(true, DisplayName = "a run under the debugger")]
    public async Task TheHost_RunsNoProgram(bool debug)
        => await ModuleWorkspace.InspectAsync([], Program, (provider, result, _) =>
        {
            AssertRefused(result.Outcome, result.ErrorMessage);
            Assert.IsEmpty(result.Output);
            Assert.AreEqual(ProgramState.Idle, provider.Execution.State);
            return Task.CompletedTask;
        }, debug: debug, environment: Refused);

    // what a test runner and the assistant run a procedure in.
    [TestMethod]
    public async Task ARunSession_RunsNoProcedure()
        => await ModuleWorkspace.WithRunSessionsAsync([], Program, async (_, runs) =>
        {
            var session = await runs.OpenAsync(ModuleWorkspace.ProjectUri, CancellationToken.None);

            var ran = await runs.ExecuteAsync(
                new HostRunSessionExecuteParams { SessionId = session, ModuleName = "Program", EntryPoint = "Main" }, CancellationToken.None);

            AssertRefused(ran.Outcome, ran.ErrorMessage);
            Assert.IsEmpty(ran.Output);
        }, environment: Refused);

    [TestMethod]
    public async Task AMachineOfAProgram_RunsNoProcedure()
        => await ModuleWorkspace.WithRunSessionsAsync([], Program, async (provider, _) =>
        {
            await using var machine = new ProgramMachine(provider, Substitute.For<IErrorDetailsRecorder>(), ownsSession: false);

            var ran = await machine.InvokeAsync(
                new ProgramInvocation("Program", "Runs", new Dictionary<string, System.Text.Json.Nodes.JsonNode?>()), CancellationToken.None);

            AssertRefused(ran.Outcome, ran.ErrorMessage);
        }, environment: Refused);

    // the refused file is what allows the extensions of the platform to load: a verb of one that didn't is not said to be unknown.
    [TestMethod]
    public async Task AVerbNobodyProvides_IsAnsweredWithTheRefusal()
    {
        var writer = Substitute.For<IConsoleMessageWriter>();
        var error = new StringWriter();
        var commands = Substitute.For<ICliCommandProvider>();
        commands.GetCommands().Returns([]);

        var exit = await new CliCommandDispatcher([commands], writer, Refused(RuntimeEnvironmentProfile.Default), error)
            .DispatchAsync("test", [], CancellationToken.None);

        Assert.AreEqual(2, exit);
        Assert.AreEqual(Refusal.Message, error.ToString().TrimEnd());
        writer.DidNotReceiveWithAnyArgs().WriteMessage(default!);
    }

    // a verb that runs a program, or makes one, writes why on the error stream and is not started; any other verb is.
    [TestMethod]
    [DataRow(true, true, 2)]
    [DataRow(true, false, 0)]
    [DataRow(false, true, 0)]
    public async Task AVerbThatRunsPrograms_IsNotStarted(bool runsPrograms, bool isRefused, int expected)
    {
        var command = Substitute.For<ICliCommand>();
        command.Name.Returns("verb");
        command.Aliases.Returns([]);
        command.RunsPrograms.Returns(runsPrograms);
        command.ExecuteAsync(default!, default).ReturnsForAnyArgs(0);
        var commands = Substitute.For<ICliCommandProvider>();
        commands.GetCommands().Returns([command]);
        var error = new StringWriter();
        var environment = isRefused ? Refused(RuntimeEnvironmentProfile.Default) : RuntimeEnvironmentProfile.Default;

        var exit = await new CliCommandDispatcher([commands], Substitute.For<IConsoleMessageWriter>(), environment, error)
            .DispatchAsync("verb", [], CancellationToken.None);

        Assert.AreEqual(expected, exit);
        Assert.AreEqual(expected == 2 ? Refusal.Message : string.Empty, error.ToString().TrimEnd());
        await command.ReceivedWithAnyArgs(expected == 2 ? 0 : 1).ExecuteAsync(default!, default);
    }

    // the verbs that run a program or make one: a new one says so too.
    [TestMethod]
    [DataRow(typeof(RunCommand))]
    [DataRow(typeof(BuildCommand))]
    [DataRow(typeof(ComposeCommand))]
    [DataRow(typeof(BenchCommand))]
    [DataRow(typeof(BenchMsVbaCommand))]
    public void TheVerbsThatRunPrograms_SaySo(Type command)
    {
        // made without its services, which what it says of itself doesn't use.
        var made = (ICliCommand)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(command);

        Assert.IsTrue(made.RunsPrograms);
    }
}
