using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RDCore.Parsing;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Host;
using RDCore.Runtime.Support.Host.Handlers;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;

namespace RDCore.Tests.Cli;

/// <summary>
/// Which branches of a module's directives are dead (<strong>MS-VBAL §3.4</strong>), as the host answers it before the module is read from its live lines:
/// with the constants of the session the module is in, and never with another project's.
/// </summary>
[TestClass]
public sealed class DeadBranchesHandlerTests
{
    private const string Module = "Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\n#If C Then\r\n    Debug.Print 1\r\n" +
        "#Else\r\n    Debug.Print 2\r\n#End If\r\nEnd Sub\r\n";

    private static DeadBranchesParams Asked(Uri? root = null)
    {
        var parse = new ModuleParser().Parse(new Uri("file:///c:/ws/Program.bas"), Module);
        return new DeadBranchesParams { WorkspaceRoot = root, PrecompilerTriviaJson = DefineSymbolsParams.PrecompilerTriviaJsonOf(parse) };
    }

    private static DefineSymbolsHandler Handler(IEnvironmentSessionProvider provider, IProjectAnalysisSessions? analyses = null)
        => new(provider, analyses ?? Substitute.For<IProjectAnalysisSessions>(),
            Substitute.For<IErrorDetailsRecorder>(), NullLogger<DefineSymbolsHandler>.Instance);

    // the dead branch is the one the project's constant does not pick: the Else body when C holds, the first when it does not.
    [TestMethod]
    [DataRow("-1", 5, DisplayName = "C holds: the Else branch is dead")]
    [DataRow("0", 3, DisplayName = "C does not hold: the first branch is dead")]
    public async Task AComposedSession_AnswersTheDeadBranchesOfItsConstants(string value, int deadLine)
    {
        DeadBranchesResult? answer = null;
        await ModuleWorkspace.WithSessionAsync("Attribute VB_Name = \"Program\"\r\nPublic Sub Probe()\r\nEnd Sub\r\n", provider =>
        {
            answer = Handler(provider).DeadBranchesOf(Asked());
            return Task.CompletedTask;
        }, new Dictionary<string, string> { ["C"] = value });

        Assert.IsTrue(answer!.Composed);
        Assert.AreEqual(deadLine, answer.DeadBranches.Single().Range.Start.Line);
    }

    [TestMethod]
    public void AHostWithNoComposedSession_SaysSo_AndNoBranchIsLive_OrDead()
    {
        var provider = Substitute.For<IEnvironmentSessionProvider>();
        provider.IsComposed.Returns(false);

        var answer = Handler(provider).DeadBranchesOf(Asked());

        Assert.IsFalse(answer.Composed);
        Assert.IsEmpty(answer.DeadBranches);
    }

    // a project the host does not analyze (yet) has no constants of its own to evaluate with: the run session's are not its.
    [TestMethod]
    public async Task AProjectThatIsNotAnalyzed_IsNotComposed_WhateverTheRunSessionHolds()
    {
        DeadBranchesResult? answer = null;
        await ModuleWorkspace.WithSessionAsync("Attribute VB_Name = \"Program\"\r\nPublic Sub Probe()\r\nEnd Sub\r\n", provider =>
        {
            answer = Handler(provider).DeadBranchesOf(Asked(new Uri("file:///c:/other/")));
            return Task.CompletedTask;
        }, new Dictionary<string, string> { ["C"] = "-1" });

        Assert.IsFalse(answer!.Composed);
    }

    // a module of a referenced project is evaluated with that project's constants: the analysis session of the root the request names, which has its own C.
    [TestMethod]
    public async Task AnAnalyzedProject_IsAnsweredFromItsOwnSession_NotTheRunSessions()
    {
        DeadBranchesResult? answer = null;
        var other = new Uri("file:///c:/other/");
        await ModuleWorkspace.WithSessionAsync("Attribute VB_Name = \"Program\"\r\nPublic Sub Probe()\r\nEnd Sub\r\n", async runs =>
        {
            DeadBranchesResult? ofRunSession = null;
            await ModuleWorkspace.WithSessionAsync("Attribute VB_Name = \"Program\"\r\nPublic Sub Probe()\r\nEnd Sub\r\n", analyzed =>
            {
                var analyses = Substitute.For<IProjectAnalysisSessions>();
                var session = new ProjectAnalysisSession(other, "Other", analyzed.Session, analyzed.Image, 1);
                analyses.TryGet(other, out Arg.Any<ProjectAnalysisSession?>()).Returns(call =>
                {
                    call[1] = session;
                    return true;
                });
                answer = Handler(runs, analyses).DeadBranchesOf(Asked(other));
                ofRunSession = Handler(runs).DeadBranchesOf(Asked());
                return Task.CompletedTask;
            }, new Dictionary<string, string> { ["C"] = "0" });
            Assert.AreNotEqual(ofRunSession!.DeadBranches.Single().Range.Start.Line, answer!.DeadBranches.Single().Range.Start.Line);
        }, new Dictionary<string, string> { ["C"] = "-1" });

        Assert.IsTrue(answer!.Composed);
    }
}
