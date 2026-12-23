using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RDCore.External;
using RDCore.External.Automation;
using RDCore.External.Native;
using RDCore.External.Protocol;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Hosting;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;
using RDCore.Tests.Platform;
using RDCore.Tests.Runtime.Libraries;
using System.Collections.Concurrent;
using System.IO.Abstractions.TestingHelpers;
using System.Text.Json.Nodes;

namespace RDCore.Tests.Cli;

/// <summary>
/// What makes a program's calls to the outside world is got ready as a program that may need it starts, before its first call, and never by a workspace that is
/// only opened. No process is started here: what is asked of the external host is recorded.
/// </summary>
[TestClass]
public sealed class ExternalHostStartTests
{
    // a cap on a hang, not a budget: each wait is on the run itself.
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(2);

    // what is asked of the native libraries of one process, in order.
    private sealed class RecordedLibraries : INativeLibraryHost
    {
        public ConcurrentQueue<string> Asked { get; } = [];

        public void Prepare() => Asked.Enqueue("prepare");

        public NativeCallResult Call(NativeCallParams call)
        {
            Asked.Enqueue("call");
            return new NativeCallResult { Lookup = NativeLookup.NoLibrary };
        }
    }

    // every way a program starts.
    public enum Start
    {
        Run,
        Debug,
        CommandLine,
        Invocation,
    }

    // a workspace opened in a host whose external host is recorded. The policy says of a library what its name says: "ours" is trusted, "refused" is
    // blocked, and "theirs" is neither.
    private sealed class Workspace : IDisposable
    {
        private readonly EnvironmentSessionProvider _provider;

        public Workspace(
            bool inProcess = false, bool otherBitness = false, bool importsBlocked = false, bool automationBlocked = false, bool library = false,
            ProjectOutputType output = ProjectOutputType.Application)
        {
            var policy = new SdkExecutionPolicyOptions
            {
                LibraryImports = new SdkLibraryImportsRuleOptions
                {
                    Mode = importsBlocked ? ExecutionPolicyMode.Block : ExecutionPolicyMode.Allow,
                    TrustedLibraries = ["ours"],
                    Rules = { ["refused"] = new SdkExecutionChildRuleOptions { Mode = ExecutionPolicyMode.Block } },
                },
            };
            _provider = new EnvironmentSessionProvider(
                new RuntimeEnvironmentProfile(
                    Environment.Is64BitProcess != otherBitness, 0, 1252, false, AllowAutomation: !automationBlocked, Policy: policy.ToPolicy()),
                new MockFileSystem(new Dictionary<string, MockFileData>
                {
                    [Path.Combine(ModuleWorkspace.Root, "Program.bas")] = new(ModuleWorkspace.StandardModule("Program")),
                    [Path.Combine(ModuleWorkspace.Root, "Other.bas")] = new(ModuleWorkspace.StandardModule("Other")),
                }),
                NullLogger<EnvironmentSessionProvider>.Instance, new InMemoryLibrarySource(LibraryFixtures.Widgets),
                ExternalWorld.None with { Automation = Automation, Libraries = External, InProcessLibraries = inProcess ? InProcess : null });
            _provider.Compose(
                new RDCoreProject
                {
                    Name = "Project1",
                    Modules = [new RDCoreModule { RelativeUri = "Program.bas" }, new RDCoreModule { RelativeUri = "Other.bas" }],
                    References = library ? [new RDCoreReference { Name = "Widgets" }] : [],
                    Build = new ProjectBuild { OutputType = output },
                },
                Wire.FileUri(ModuleWorkspace.Root));
        }

        public RecordedLibraries External { get; } = new();

        public RecordedLibraries InProcess { get; } = new();

        public IAutomationServer Automation { get; } = Substitute.For<IAutomationServer>();

        // defines and loads the named modules, as the workspace reads now.
        public async Task DefineAsync(string program, string other, params string[] only)
            => Assert.IsEmpty(await ModuleWorkspace.ReloadOnlyAsync(
                _provider, only, ("Program", ModuleType.StdModule, program), ("Other", ModuleType.StdModule, other)));

        public async Task RunAsync(Start start = Start.Invocation)
        {
            var errors = Substitute.For<IErrorDetailsRecorder>();
            if (start is Start.Invocation)
            {
                await using var machine = new ProgramMachine(_provider, errors, ownsSession: false);
                var invocation = new ProgramInvocation("Program", "Main", new Dictionary<string, JsonNode?>());
                var invoked = await machine.InvokeAsync(invocation, default).WaitAsync(Patience);
                Assert.AreEqual(ExecutionOutcome.Completed, invoked.Outcome, invoked.ErrorMessage);
                return;
            }

            var symbols = _provider.Session.Symbols;
            Assert.IsTrue(symbols.TryResolveValue("Program", GlobalSymbols.UnresolvedSymbol, out var module));
            Assert.IsTrue(symbols.TryResolveValue("Main", module!, out var entry));
            var main = (VBTypeMemberSymbol)entry!;
            RuntimeExecutionPipeline Compose(CancellationToken token)
                => RuntimeExecutionPipeline.Create(_provider.Session, _provider.Image, errors, token, outside: _provider.Outside);

            var running = start is Start.CommandLine
                ? _provider.Execution.RunAsync(Compose(default), main, [], _ => { }, default)
                : _provider.Execution.RunAsync(Compose, main, debug: start is Start.Debug, default);
            var ran = await running.WaitAsync(Patience);
            Assert.AreEqual(ExecutionOutcome.Completed, ran.Outcome, ran.ErrorMessage);
        }

        public void Dispose() => _provider.Dispose();
    }

    // a program that calls a function of each library, whatever comes of the call, and what else its module holds.
    private static string Calling(string[] libraries, params string[] more) => ModuleWorkspace.StandardModule("Program",
    [
        .. libraries.Select(Declare),
        "Public Sub Main()",
        "On Error Resume Next",
        .. libraries.Select(library => $"Reach_{library}"),
        "End Sub",
        .. more,
    ]);

    private static string Declare(string library) => $"Public Declare PtrSafe Function Reach_{library} Lib \"{library}\" () As Long";

    private static readonly string Empty = ModuleWorkspace.StandardModule("Other");

    [TestMethod]
    public async Task AWorkspaceThatIsOnlyOpened_GetsNothingReady()
    {
        using var workspace = new Workspace(library: true);

        await workspace.DefineAsync(Calling(["theirs"]), Empty, "Program", "Other");

        Assert.IsEmpty(workspace.External.Asked);
        workspace.Automation.DidNotReceive().Prepare();
    }

    [TestMethod]
    [DataRow(Start.Run)]
    [DataRow(Start.Debug)]
    [DataRow(Start.CommandLine)]
    [DataRow(Start.Invocation)]
    public async Task AProgramThatStarts_HasTheExternalHostGotReady_BeforeItsFirstCall(Start start)
    {
        using var workspace = new Workspace(library: true);
        await workspace.DefineAsync(Calling(["theirs"]), Empty, "Program", "Other");

        await workspace.RunAsync(start);

        CollectionAssert.AreEqual(new[] { "prepare", "call" }, workspace.External.Asked.ToArray());
        workspace.Automation.Received(1).Prepare();
    }

    // the external host is got ready for the programs whose calls go there, and for no other.
    [TestMethod]
    [DataRow("", true, false, false, DisplayName = "a program that declares nothing")]
    [DataRow("ours", true, false, false, DisplayName = "a trusted library")]
    [DataRow("refused", true, false, false, DisplayName = "a library a rule refuses")]
    [DataRow("theirs", true, false, true, DisplayName = "a library that is not trusted")]
    [DataRow("ours,theirs", true, false, true, DisplayName = "a trusted library, and one that is not")]
    [DataRow("ours,refused", true, false, true, DisplayName = "a trusted library, and one a rule refuses")]
    [DataRow("ours", false, false, true, DisplayName = "a trusted library, in a host that runs none in its process")]
    [DataRow("ours", true, true, true, DisplayName = "a trusted library, in a program of the other bitness")]
    public async Task TheExternalHost_IsGotReady_WhenTheProgramCallsThere(string libraries, bool inProcess, bool otherBitness, bool expected)
    {
        using var workspace = new Workspace(inProcess, otherBitness);
        await workspace.DefineAsync(Calling(libraries.Split(',', StringSplitOptions.RemoveEmptyEntries)), Empty, "Program", "Other");

        await workspace.RunAsync();

        Assert.AreEqual(expected, workspace.External.Asked.Contains("call"), "where the program's calls went");
        Assert.AreEqual(expected ? 1 : 0, workspace.External.Asked.Count(asked => asked == "prepare"));
    }

    // an address the code gives, wherever it is written, keeps the trusted libraries in the external host.
    [TestMethod]
    public async Task TheExternalHost_IsGotReady_ForATrustedLibraryOfAProgramThatGivesAnAddress()
    {
        using var workspace = new Workspace(inProcess: true);
        await workspace.DefineAsync(
            Calling(["ours"], "Public Sub Gives()", "Dim n As Long", "Dim p As LongPtr", "p = VarPtr(n)", "End Sub"), Empty, "Program", "Other");

        await workspace.RunAsync();

        CollectionAssert.AreEqual(new[] { "prepare", "call" }, workspace.External.Asked.ToArray());
        Assert.IsEmpty(workspace.InProcess.Asked);
    }

    [TestMethod]
    public async Task AnEnvironmentThatRefusesEveryDeclare_GetsNothingReadyForOne()
    {
        using var workspace = new Workspace(importsBlocked: true);
        await workspace.DefineAsync(Calling(["theirs"]), Empty, "Program", "Other");

        await workspace.RunAsync();

        Assert.IsEmpty(workspace.External.Asked);
    }

    // each run asks it of the program as it reads then: the module that is edited holds nothing but its Declare.
    [TestMethod]
    public async Task ARunAfterAnEdit_GetsTheExternalHostReady_ForWhatTheProgramDeclaresThen()
    {
        var (program, declaring) = (Calling([]), ModuleWorkspace.StandardModule("Other", Declare("theirs")));
        using var workspace = new Workspace(inProcess: true);
        await workspace.DefineAsync(program, Empty, "Program", "Other");

        await workspace.RunAsync();
        Assert.IsEmpty(workspace.External.Asked, "it declares nothing");

        await workspace.DefineAsync(program, declaring, "Other");
        await workspace.RunAsync();
        Assert.HasCount(1, workspace.External.Asked, "it declares a function called there");

        await workspace.DefineAsync(program, Empty, "Other");
        await workspace.RunAsync();
        Assert.HasCount(1, workspace.External.Asked, "it declares nothing again");
    }

    // what makes the calls to a library's objects hosts the program's forms too: a console application's user interface is its console.
    [TestMethod]
    [DataRow(true, ProjectOutputType.Application, false, 1, DisplayName = "an RDForms application that references a library")]
    [DataRow(true, ProjectOutputType.ConsoleApplication, false, 0, DisplayName = "a console application that references a library")]
    [DataRow(true, ProjectOutputType.Application, true, 0, DisplayName = "an environment that refuses automation")]
    [DataRow(false, ProjectOutputType.Application, false, 0, DisplayName = "an RDForms application that references none")]
    public async Task WhatHostsTheObjectsOfALibraryAndTheForms_IsGotReadyByARun_UnlessTheProgramIsAConsoleApplication(
        bool library, ProjectOutputType output, bool automationBlocked, int expected)
    {
        using var workspace = new Workspace(library: library, output: output, automationBlocked: automationBlocked);
        await workspace.DefineAsync(Calling([]), Empty, "Program", "Other");

        await workspace.RunAsync();

        workspace.Automation.Received(expected).Prepare();
    }

    // a session an extension runs the project's procedures in, a test runner's for one.
    [TestMethod]
    public async Task ARunSession_HasTheExternalHostGotReady_WhenItRunsAProcedure_AndNotWhenItOpens()
    {
        var external = new RecordedLibraries();
        await ModuleWorkspace.WithRunSessionsAsync([], Calling(["theirs"]), async (_, runs) =>
        {
            var session = await runs.OpenAsync(ModuleWorkspace.ProjectUri, CancellationToken.None);
            Assert.IsEmpty(external.Asked, "it is only open");

            var main = new HostRunSessionExecuteParams { SessionId = session, ModuleName = "Program", EntryPoint = "Main" };
            var ran = await runs.ExecuteAsync(main, CancellationToken.None).WaitAsync(Patience);

            Assert.AreEqual(ExecutionOutcome.Completed, ran.Outcome, ran.ErrorMessage);
            CollectionAssert.AreEqual(new[] { "prepare", "call" }, external.Asked.ToArray());
        }, new ModuleWorkspace.WorkspaceLibraries([], new InMemoryLibrarySource(), Outside: ExternalWorld.None with { Libraries = external }));
    }
}
