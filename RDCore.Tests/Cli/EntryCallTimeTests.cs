using RDCore.Runtime.Semantics;
using NSubstitute;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using System.Diagnostics;

namespace RDCore.Tests.Cli;

/// <summary>
/// What a pipeline says of the call of the entry point it ran (<see cref="RuntimeExecutionPipeline.EntryCallTime"/>), which <c>rdc bench</c> reports as a case's
/// time: the call, as MS-VBA's harness times it, and not the run that makes it. Nothing here reads how long anything took: a test sees that the time is
/// there, and that it is nested in the run that was timed around it.
/// </summary>
[TestClass]
public sealed class EntryCallTimeTests
{
    private static readonly string Program = string.Join("\r\n",
        "Attribute VB_Name = \"Program\"",
        "Public Sub Main()",
        "End Sub",
        "Public Sub Fails()",
        "    Err.Raise 5",
        "End Sub") + "\r\n";

    private static VBTypeMemberSymbol Entry(EnvironmentSessionProvider provider, string name)
    {
        Assert.IsTrue(provider.Session.Symbols.TryResolveValue("Program", GlobalSymbols.UnresolvedSymbol, out var module));
        Assert.IsTrue(provider.Session.Symbols.TryResolveValue(name, module!, out var entry));
        return (VBTypeMemberSymbol)entry!;
    }

    private static RuntimeExecutionPipeline Compose(EnvironmentSessionProvider provider)
        => RuntimeExecutionPipeline.Create(provider.Session, provider.Image, Substitute.For<IErrorDetailsRecorder>());

    [TestMethod]
    public async Task APipelineThatRanNothing_HasNoCallTime_AndOneThatRanAProgram_HasThatCalls()
        => await ModuleWorkspace.InspectAsync([], Program, (provider, _, _) =>
        {
            var pipeline = Compose(provider);
            Assert.IsNull(pipeline.EntryCallTime, "nothing was called");

            var outcome = pipeline.RunProgram(Entry(provider, "Main"), provider.Session.Symbols.Resolver, []);

            Assert.IsTrue(outcome.IsSuccess, outcome.ErrorInfo?.Description);
            Assert.IsNotNull(pipeline.EntryCallTime, "the call of Main was timed");
            return Task.CompletedTask;
        });

    [TestMethod]
    public async Task ACallThatEndsInAnError_IsTimedToo()
        => await ModuleWorkspace.InspectAsync([], Program, (provider, _, _) =>
        {
            var pipeline = Compose(provider);

            var outcome = pipeline.RunProgram(Entry(provider, "Fails"), provider.Session.Symbols.Resolver, []);

            Assert.IsFalse(outcome.IsSuccess);
            Assert.IsNotNull(pipeline.EntryCallTime, "a case that raises is timed as the call it was");
            return Task.CompletedTask;
        });

    // the run of a program is the call and what surrounds it (the thread it starts on, the turn it takes, how it is reported): the call is a part of it, and
    // is what the bench keeps. A time that took the run's start in would be as long as the run, and the stopwatch of the run would not tell them apart; the
    // call is timed inside, so its stamps are after the run's first and before its last.
    [TestMethod]
    public async Task TheCallOfARunThroughTheHost_IsNestedInTheRun_AndIsReportedBackThroughThePipeline()
        => await ModuleWorkspace.InspectAsync([], Program, async (provider, _, _) =>
        {
            var pipeline = Compose(provider);

            var whole = Stopwatch.StartNew();
            var result = await provider.Execution.RunAsync(_ => pipeline, Entry(provider, "Main"), debug: false, CancellationToken.None);
            whole.Stop();

            Assert.AreEqual(ExecutionOutcome.Completed, result.Outcome, result.ErrorMessage);
            Assert.IsNotNull(pipeline.EntryCallTime, "the run reports back the time of its call");
            Assert.IsLessThanOrEqualTo(whole.Elapsed, pipeline.EntryCallTime!.Value, "the call is a part of the run, and not the run");
        });
}
