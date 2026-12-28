using OmniSharp.Extensions.JsonRpc;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.Tests.Platform;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// The run sessions of the environment host (<see cref="RunSessions"/>, <c>rdcore/host/runSession/*</c>): procedures of the project the host runs, each run
/// unattended in a session of its own, which keeps its module-level state from one run to the next until an <c>End</c> resets it.
/// </summary>
[TestClass]
public sealed class RunSessionsTests
{
    // a cap on a hang, not a budget: each wait is on the run itself.
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(2);

    private static readonly string[] TestsLines =
    [
        "Option Explicit",
        "Private count As Long",
        "Public Sub Bump()",
        "    count = count + 1",
        "End Sub",
        "Public Sub Show()",
        "    Debug.Print count",
        "End Sub",
        "Public Sub Twice(ByVal n As Long)",
        "    Debug.Print n * 2",
        "End Sub",
        "Public Sub Fail()",
        "    count = count + 10",
        "    Err.Raise 1001",
        "End Sub",
        "Public Sub Quit()",
        "    End",
        "End Sub",
        "Public Sub Marks()",
        "    Probe.Mark \"first\"",
        "    Probe.Mark \"second\"",
        "End Sub",
        "Public Sub Hold()",
        "    Probe.Hold",
        "End Sub",
        "Private Sub Hidden()",
        "    Debug.Print \"hidden\"",
        "End Sub",
        "Public Sub TakesObject(ByVal a As Object)",
        "    Debug.Print a Is Nothing",
        "End Sub",
        "Public Sub TakesObjectByRef(ByRef a As Object)",
        "    Debug.Print a Is Nothing",
        "End Sub",
        "Public Sub TakesCollection(ByVal a As Collection)",
        "    Debug.Print a Is Nothing",
        "End Sub",
        "Public Sub TakesThing(ByVal a As Thing)",
        "    Debug.Print a Is Nothing",
        "End Sub",
        "Public Sub TakesVariant(ByVal a As Variant)",
        "    Debug.Print a Is Nothing",
        "End Sub",
        "Public Sub TellsVariant(ByVal a As Variant)",
        "    Debug.Print VarType(a)",
        "    Debug.Print IsObject(a)",
        "End Sub",
        "Public Sub TakesLong(ByVal n As Long)",
        "    Debug.Print \"entered\"",
        "End Sub",
        "Public Sub Works()",
        "    Probe.CallBack",
        "End Sub",
        "Public Sub WorksThenFails()",
        "    Probe.CallBack",
        "    Err.Raise 1001",
        "End Sub",
        "Public Sub WorksThenEnds()",
        "    Probe.CallBack",
        "    End",
        "End Sub",
        "Public Sub WorksUntilCancelled()",
        "    Probe.CallBack",
        "    Do",
        "    Loop",
        "End Sub",
    ];

    private static readonly (string Name, string Source)[] Modules = [("Tests", StandardModule("Tests", TestsLines))];

    private static readonly string Program = StandardModule("Program", "Public Sub Main()", "End Sub");

    private static readonly (string Name, string Source)[] Classes = [("Thing", ClassModule("Thing", "Option Explicit"))];

    private static HostRunSessionExecuteParams Run(string session, string procedure, params RunValue[] arguments)
        => new() { SessionId = session, ModuleName = "Tests", EntryPoint = procedure, Arguments = arguments };

    private static Task WithRunSessionsAsync(Func<EnvironmentSessionProvider, RunSessions, Task> inspect, ProbeLibrary? probe = null)
        => ModuleWorkspace.WithRunSessionsAsync(Modules, Program, inspect, (probe ?? new ProbeLibrary()).Libraries, Classes);

    private static Task WithRunSessionsAsync(Func<RunSessions, Task> inspect, ProbeLibrary? probe = null)
        => WithRunSessionsAsync((_, runs) => inspect(runs), probe);

    private static async Task<HostRunSessionExecuteResult> CompletedAsync(RunSessions runs, HostRunSessionExecuteParams request)
    {
        var ran = await runs.ExecuteAsync(request, CancellationToken.None).WaitAsync(Patience);
        Assert.AreEqual(ExecutionOutcome.Completed, ran.Outcome, $"{request.EntryPoint}: {ran.ErrorMessage} {string.Join("; ", ran.Diagnostics ?? [])}");
        return ran;
    }

    // MS-VBAL §5.5.1.2: a data row's value is Let-coerced to the parameter's declared type, as an assignment of it would be.
    [TestMethod]
    public async Task ARunSession_RunsAProcedureOfTheProject_WithItsArgumentLetCoercedToTheParameter()
        => await WithRunSessionsAsync(async runs =>
        {
            var session = await runs.OpenAsync(ProjectUri, CancellationToken.None);

            var ran = await CompletedAsync(runs, Run(session, "Twice", new RunValue("String", "21")));

            CollectionAssert.AreEqual(new[] { "42" }, ran.Output.Select(line => line.Trim()).ToArray());
            Assert.IsFalse(ran.SessionReset);
        });

    // MS-VBAL §5.3.1.11: an argument is given to a parameter as a call in code gives it, and an object is Set-coerced: Nothing is one, of any class.
    [TestMethod]
    [DataRow("TakesObject", "Object", null, "True", DisplayName = "Nothing to ByVal As Object")]
    [DataRow("TakesObjectByRef", "Object", null, "True", DisplayName = "Nothing to ByRef As Object")]
    [DataRow("TakesCollection", "Object", null, "True", DisplayName = "Nothing to As Collection")]
    [DataRow("TakesThing", "Object", null, "True", DisplayName = "Nothing to a class of the project")]
    [DataRow("TakesVariant", "Object", null, "True", DisplayName = "Nothing to As Variant")]
    [DataRow("TellsVariant", "Object", null, "9|True", DisplayName = "Nothing to a Variant is an object")]
    [DataRow("TellsVariant", "Empty", null, "0|False", DisplayName = "Empty to a Variant")]
    [DataRow("TellsVariant", "Null", null, "1|False", DisplayName = "Null to a Variant")]
    public async Task ARunSession_GivesAnArgumentToItsParameter_AsACallDoes(string procedure, string typeName, string? text, string printed)
        => await WithRunSessionsAsync(async runs =>
        {
            var session = await runs.OpenAsync(ProjectUri, CancellationToken.None);

            var ran = await CompletedAsync(runs, Run(session, procedure, new RunValue(typeName, text)));

            Assert.AreEqual(printed, string.Join("|", ran.Output.Select(line => line.Trim())));
        });

    // MS-VBAL §5.3.1.11: a value the parameter cannot take raises the error before the procedure is entered. A class or Object parameter given a value
    // that is no object is 424, an Error value included, as observed in Excel.
    [TestMethod]
    [DataRow("TakesLong", "Object", null, VBRuntimeErrorId.ObjectVariableOrWithBlockVariableNotSet, DisplayName = "Nothing to As Long")]
    [DataRow("TakesObject", "Long", "5", VBRuntimeErrorId.ObjectRequired, DisplayName = "a number to As Object")]
    [DataRow("TakesObject", "Error", "5", VBRuntimeErrorId.ObjectRequired, DisplayName = "an Error value to As Object")]
    [DataRow("TakesLong", "Error", "5", VBRuntimeErrorId.TypeMismatch, DisplayName = "an Error value to As Long")]
    public async Task ARunGivenAnArgumentItsParameterCannotTake_IsAnError_BeforeTheProcedure(
        string procedure, string typeName, string? text, VBRuntimeErrorId error)
        => await WithRunSessionsAsync(async runs =>
        {
            var session = await runs.OpenAsync(ProjectUri, CancellationToken.None);

            var ran = await runs.ExecuteAsync(Run(session, procedure, new RunValue(typeName, text)), CancellationToken.None).WaitAsync(Patience);

            Assert.AreEqual(ExecutionOutcome.RuntimeError, ran.Outcome, ran.ErrorMessage);
            Assert.AreEqual((int)error, ran.ErrorNumber);
            Assert.IsEmpty(ran.Output);
        });

    [TestMethod]
    public async Task ARunSession_KeepsItsModuleLevelState_FromOneRunToTheNext()
        => await WithRunSessionsAsync(async runs =>
        {
            var session = await runs.OpenAsync(ProjectUri, CancellationToken.None);
            _ = await CompletedAsync(runs, Run(session, "Bump"));
            _ = await CompletedAsync(runs, Run(session, "Bump"));

            var shown = await CompletedAsync(runs, Run(session, "Show"));

            CollectionAssert.AreEqual(new[] { "2" }, shown.Output.Select(line => line.Trim()).ToArray());
        });

    [TestMethod]
    public async Task TwoRunSessions_AreSessionsApart()
        => await WithRunSessionsAsync(async runs =>
        {
            var bumped = await runs.OpenAsync(ProjectUri, CancellationToken.None);
            var other = await runs.OpenAsync(ProjectUri, CancellationToken.None);
            _ = await CompletedAsync(runs, Run(bumped, "Bump"));

            var shown = await CompletedAsync(runs, Run(other, "Show"));

            CollectionAssert.AreEqual(new[] { "0" }, shown.Output.Select(line => line.Trim()).ToArray());
        });

    // the runner is the caller of the procedure, and handles its error: the module's state is as the procedure left it.
    [TestMethod]
    public async Task AnErrorNothingHandles_EndsOnlyTheProcedure_AndTheSessionIsKept()
        => await WithRunSessionsAsync(async runs =>
        {
            var session = await runs.OpenAsync(ProjectUri, CancellationToken.None);

            var failed = await runs.ExecuteAsync(Run(session, "Fail"), CancellationToken.None).WaitAsync(Patience);
            var shown = await CompletedAsync(runs, Run(session, "Show"));

            Assert.AreEqual(ExecutionOutcome.RuntimeError, failed.Outcome, failed.ErrorMessage);
            Assert.AreEqual(1001, failed.ErrorNumber);
            Assert.IsFalse(failed.SessionReset);
            CollectionAssert.AreEqual(new[] { "10" }, shown.Output.Select(line => line.Trim()).ToArray());
        });

    [TestMethod]
    public async Task AnEnd_HaltsTheRun_AndResetsTheSession()
        => await WithRunSessionsAsync(async runs =>
        {
            var session = await runs.OpenAsync(ProjectUri, CancellationToken.None);
            _ = await CompletedAsync(runs, Run(session, "Bump"));

            var ended = await runs.ExecuteAsync(Run(session, "Quit"), CancellationToken.None).WaitAsync(Patience);
            var shown = await CompletedAsync(runs, Run(session, "Show"));

            Assert.AreEqual(ExecutionOutcome.Halted, ended.Outcome, ended.ErrorMessage);
            Assert.IsTrue(ended.SessionReset);
            CollectionAssert.AreEqual(new[] { "0" }, shown.Output.Select(line => line.Trim()).ToArray());
        });

    // the clock moves on while the procedure runs, and before the run too: the time of a run is the procedure's own, however it ends.
    [TestMethod]
    [DataRow("Works", ExecutionOutcome.Completed)]
    [DataRow("WorksThenFails", ExecutionOutcome.RuntimeError)]
    [DataRow("WorksThenEnds", ExecutionOutcome.Halted)]
    [DataRow("WorksUntilCancelled", ExecutionOutcome.Halted)]
    public async Task ARun_SaysHowLongTheProcedureRan(string procedure, ExecutionOutcome outcome)
    {
        var clock = new ManualClock();
        using var cancellation = new CancellationTokenSource();
        var probe = new ProbeLibrary
        {
            CalledBack = () =>
            {
                clock.Advance(TimeSpan.FromMilliseconds(8250));
                if (procedure == "WorksUntilCancelled")
                {
                    cancellation.Cancel();
                }
            },
        };
        await ModuleWorkspace.WithRunSessionsAsync(Modules, Program, async (_, runs) =>
        {
            var session = await runs.OpenAsync(ProjectUri, CancellationToken.None);
            clock.Advance(TimeSpan.FromMinutes(1));

            var ran = await runs.ExecuteAsync(Run(session, procedure), cancellation.Token).WaitAsync(Patience);

            Assert.AreEqual(outcome, ran.Outcome, ran.ErrorMessage);
            Assert.AreEqual(8250, ran.DurationMilliseconds);
        }, probe.Libraries, Classes, clock: clock);
    }

    // what a provider of an extension's library reports is the run's, in the order of the calls, where each call is written; the next run starts with none.
    [TestMethod]
    public async Task WhatALibraryReports_IsInTheRunsAnswer_InCallOrder_AtEachCallsLine()
        => await WithRunSessionsAsync(async runs =>
        {
            var session = await runs.OpenAsync(ProjectUri, CancellationToken.None);

            var marked = await CompletedAsync(runs, Run(session, "Marks"));
            var next = await CompletedAsync(runs, Run(session, "Show"));

            // the module's source starts with its name, then the lines the test writes.
            int LineOf(string text) => Array.FindIndex(TestsLines, line => line.Contains(text, StringComparison.Ordinal)) + 1;
            CollectionAssert.AreEqual(
                new[] { ("Passed", "first", "Tests", LineOf("\"first\"")), ("Passed", "second", "Tests", LineOf("\"second\"")) },
                marked.Reports.Select(report => (report.Kind, report.Message, report.ModuleName, report.Line)).ToArray());
            Assert.IsEmpty(next.Reports);
        });

    // MS-VBAL §5.3.1.1: a Private procedure is accessible only within its module, and the runner calls from outside it.
    [TestMethod]
    public async Task ARunOfAPrivateProcedure_IsRefused_NamingTheProcedure()
        => await WithRunSessionsAsync(async runs =>
        {
            var session = await runs.OpenAsync(ProjectUri, CancellationToken.None);

            var ran = await runs.ExecuteAsync(Run(session, "Hidden"), CancellationToken.None).WaitAsync(Patience);

            Assert.AreEqual(ExecutionOutcome.Refused, ran.Outcome, ran.ErrorMessage);
            StringAssert.Contains(ran.ErrorMessage, "Tests.Hidden");
            Assert.IsEmpty(ran.Output);
        });

    // the module's scope resolves the name of another module's public procedure too, and that procedure is not one of the module the run names.
    [TestMethod]
    public async Task ARunOfAnotherModulesProcedure_IsNotFound()
        => await WithRunSessionsAsync(async runs =>
        {
            var session = await runs.OpenAsync(ProjectUri, CancellationToken.None);

            var ran = await runs.ExecuteAsync(Run(session, "Bump") with { ModuleName = "Program" }, CancellationToken.None).WaitAsync(Patience);

            Assert.AreEqual(ExecutionOutcome.NotFound, ran.Outcome, ran.ErrorMessage);
            Assert.IsEmpty(ran.Output);
        });

    [TestMethod]
    public async Task ARunGivenMoreArgumentsThanTheProcedureTakes_IsAWrongNumberOfArguments()
        => await WithRunSessionsAsync(async runs =>
        {
            var session = await runs.OpenAsync(ProjectUri, CancellationToken.None);

            var ran = await runs.ExecuteAsync(Run(session, "Bump", new RunValue("Long", "1")), CancellationToken.None).WaitAsync(Patience);

            Assert.AreEqual(ExecutionOutcome.RuntimeError, ran.Outcome, ran.ErrorMessage);
            Assert.AreEqual((int)VBRuntimeErrorId.WrongNumberOfArgumentsOrInvalidPropertyAssignment, ran.ErrorNumber);
        });

    // the refusal says what is wrong with this call, beside the error's own message: the procedure, and the arguments it takes and is given.
    [TestMethod]
    public async Task ARunGivenMoreArgumentsThanTheProcedureTakes_SaysWhichProcedure()
        => await WithRunSessionsAsync(async runs =>
        {
            var session = await runs.OpenAsync(ProjectUri, CancellationToken.None);

            var ran = await runs.ExecuteAsync(Run(session, "Bump", new RunValue("Long", "1")), CancellationToken.None).WaitAsync(Patience);

            Assert.AreEqual(ExecutionOutcome.RuntimeError, ran.Outcome, ran.ErrorMessage);
            Assert.IsNotNull(ran.ErrorVerbose, "the refusal carries its verbose text");
            StringAssert.Contains(ran.ErrorVerbose, "Bump");
        });

    [TestMethod]
    public async Task ARunSession_IsUnknown_OnceTheProjectIsComposedAgain()
        => await WithRunSessionsAsync(async (shell, runs) =>
        {
            var session = await runs.OpenAsync(ProjectUri, CancellationToken.None);

            shell.Compose(shell.Composed!.Project, shell.Composed.WorkspaceRoot);
            var refused = await Assert.ThrowsExactlyAsync<RpcErrorException>(() => runs.ExecuteAsync(Run(session, "Show"), CancellationToken.None));

            Assert.AreEqual(RDCoreComponentErrors.UnknownSession, refused.Code);
        });

    [TestMethod]
    public async Task AClosedRunSession_IsUnknown()
        => await WithRunSessionsAsync(async runs =>
        {
            var session = await runs.OpenAsync(ProjectUri, CancellationToken.None);

            Assert.IsTrue(await runs.CloseAsync(session));
            var refused = await Assert.ThrowsExactlyAsync<RpcErrorException>(() => runs.ExecuteAsync(Run(session, "Show"), CancellationToken.None));

            Assert.AreEqual(RDCoreComponentErrors.UnknownSession, refused.Code);
            Assert.IsFalse(await runs.CloseAsync(session));
        });

    [TestMethod]
    public async Task AProjectTheHostDoesNotRun_IsNotLoaded()
        => await WithRunSessionsAsync(async runs =>
        {
            var elsewhere = Wire.FileUri(Path.Combine(Root, "elsewhere", Path.GetFileName(ProjectUri.LocalPath)));

            var refused = await Assert.ThrowsExactlyAsync<RpcErrorException>(() => runs.OpenAsync(elsewhere, CancellationToken.None));

            Assert.AreEqual(RDCoreComponentErrors.ProjectNotLoaded, refused.Code);
        });

    // one program runs on the host at a time: a run while another run session's waits on a library is refused, and the first goes on.
    [TestMethod]
    public async Task ARunWhileAnotherRuns_IsRefused_AsTheHostIsBusy()
    {
        var probe = new ProbeLibrary();
        await WithRunSessionsAsync(async runs =>
        {
            var holding = await runs.OpenAsync(ProjectUri, CancellationToken.None);
            var other = await runs.OpenAsync(ProjectUri, CancellationToken.None);
            var held = Task.Run(() => runs.ExecuteAsync(Run(holding, "Hold"), CancellationToken.None));
            RpcErrorException refused;
            try
            {
                await probe.Held.Task.WaitAsync(Patience);
                refused = await Assert.ThrowsExactlyAsync<RpcErrorException>(() => runs.ExecuteAsync(Run(other, "Show"), CancellationToken.None));
            }
            finally
            {
                // the held run goes on whatever the test found, so that nothing is left waiting.
                probe.Release.Set();
            }

            Assert.AreEqual(RDCoreComponentErrors.HostBusy, refused.Code);
            Assert.AreEqual(ExecutionOutcome.Completed, (await held.WaitAsync(Patience)).Outcome);
        }, probe);
    }
}
