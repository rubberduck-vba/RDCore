using NSubstitute;
using RDCore.CLI.Host.Handlers;
using RDCore.External.Native;
using RDCore.Parsing;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;
using RDCore.Tests.Runtime.Libraries;

namespace RDCore.Tests.Cli;

/// <summary>
/// Code added to a session whose trusted libraries run in the process that runs the program, while the program waits: a watch or a statement that takes an
/// address of the session's own is not run, and an edit that adds one applies when the program runs again. A session whose trusted libraries run in the
/// external host runs both. These call the C library of the platform they run on.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.2.3.5 External Procedure Declaration")]
[TestCategory(TestCategories.Slow)]
public sealed class DeclareInProcessDebugTests
{
    // a cap on a hang, not a budget: each wait is on the event itself.
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(5);

    private static string CLibrary => OperatingSystem.IsWindows() ? "msvcrt" : OperatingSystem.IsMacOS() ? "libc.dylib" : "libc.so.6";

    private static string EntryPoint => OperatingSystem.IsWindows() ? "_getpid" : "getpid";

    private static string Lines(params string[] lines) => string.Join("\r\n", lines) + "\r\n";

    // the program calls the trusted library, which decides where the session's trusted libraries run, then waits.
    private static string Program(params string[] other) => Lines(
    [
        "Attribute VB_Name = \"Program\"",
        $"Private Declare PtrSafe Function ProcessId Lib \"{CLibrary}\" Alias \"{EntryPoint}\" () As Long",
        "Public Sub Main()",
        "Dim n As Long",
        "n = ProcessId",
        "Stop",
        "Debug.Print Other()",
        "End Sub",
        "Private Function Other() As Long",
        .. other,
        "Other = 1",
        "End Function",
    ]);

    private static Task DebugAsync(bool inProcess, Func<EnvironmentSessionProvider, Task> test, IReadOnlyList<(string Name, string Source)>? modules = null)
        => ModuleWorkspace.InspectAsync([], Program(), async (provider, stopped, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
            // the premise: the program called its library in the process the test runs in, or in the external host.
            var n = await Evaluate(provider, "n");
            Assert.AreEqual(inProcess, n.Value == $"{Environment.ProcessId}", n.Value);
            await test(provider);
        }, debug: true, libraries: Libraries(inProcess), environment: Trusted, modules: modules);

    private static ModuleWorkspace.WorkspaceLibraries Libraries(bool inProcess) => new([], new InMemoryLibrarySource(), Outside: MachineExternal.World,
        InProcessLibraries: inProcess ? new NativeCallService(UnsupportedNativePlatform.Instance) : null);

    private static RuntimeEnvironmentProfile Trusted(RuntimeEnvironmentProfile profile) => profile with
    {
        Is64Bit = Environment.Is64BitProcess,
        Policy = new SdkExecutionPolicyOptions { LibraryImports = new() { TrustedLibraries = [CLibrary] } }.ToPolicy(),
    };

    private static Task<DebugEvaluateResult> Evaluate(EnvironmentSessionProvider provider, string expression)
    {
        var parse = new ModuleParser().Parse(new Uri("file:///c:/ws/Eval.bas"), $"Public Sub E()\r\n__e = {expression}\r\nEnd Sub\r\n");
        Assert.IsTrue(parse.IsSuccess, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));
        var assignment = Descendants(parse.SyntaxTree!).OfType<AssignmentStatementNode>().Single();
        return new HostDebugEvaluateHandler(provider, Substitute.For<IErrorDetailsRecorder>())
            .Handle(new HostDebugEvaluateParams { FrameId = 0, Json = PlatformJson.Serialize<ExpressionNode>(assignment.Value) }, CancellationToken.None)
            .WaitAsync(Patience);
    }

    private static Task<DebugEvaluateResult> Execute(EnvironmentSessionProvider provider, string text)
    {
        var parse = new ModuleParser().Parse(new Uri("file:///c:/ws/Execute.bas"), $"Public Sub E()\r\n{text}\r\nEnd Sub\r\n");
        Assert.IsTrue(parse.IsSuccess, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));
        var statement = parse.SyntaxTree!.Children.OfType<MemberDeclarationNode>().Single().Children.OfType<StatementNode>().Single();
        return new HostDebugExecuteHandler(provider, Substitute.For<IErrorDetailsRecorder>())
            .Handle(new HostDebugExecuteParams { FrameId = 0, Json = PlatformJson.Serialize<SyntaxNode>(statement) }, CancellationToken.None)
            .WaitAsync(Patience);
    }

    private static IEnumerable<SyntaxNode> Descendants(SyntaxNode node) => node.Children.SelectMany(Descendants).Prepend(node);

    // a condition reaches the host parsed, as the language server parses it: the value of an assignment in a procedure of its own.
    private static Task<DebugBreakpointsResult> SetCondition(EnvironmentSessionProvider provider, int line, string condition)
    {
        var parse = new ModuleParser().Parse(new Uri("file:///c:/ws/Condition.bas"), $"Public Sub C()\r\n__e = {condition}\r\nEnd Sub\r\n");
        Assert.IsTrue(parse.IsSuccess, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));
        var assignment = Descendants(parse.SyntaxTree!).OfType<AssignmentStatementNode>().Single();
        var breakpoint = new HostBreakpointLine { Line = line, ConditionJson = PlatformJson.Serialize<ExpressionNode>(assignment.Value) };
        return new HostDebugBreakpointsHandler(provider).Handle(new HostDebugBreakpointsParams { ModuleName = "Program", Breakpoints = [breakpoint] },
            CancellationToken.None).WaitAsync(Patience);
    }

    [TestMethod]
    [DataRow(true, "VarPtr(n)")]
    [DataRow(true, "VBA.VarPtr(n)")]
    [DataRow(false, "VarPtr(n)")]
    public async Task AWatchThatTakesAnAddress_IsRunOnlyWhereTheTrustedLibrariesRunInTheExternalHost(bool inProcess, string watch)
        => await DebugAsync(inProcess, async provider =>
        {
            var taken = await Evaluate(provider, watch);
            var other = await Evaluate(provider, "n + 1");

            Assert.AreEqual(!inProcess, taken.Success, taken.Error);
            if (inProcess)
            {
                StringAssert.Contains(taken.Error, "VarPtr");
            }

            Assert.IsTrue(other.Success, other.Error);
        });

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task AStatementThatTakesAnAddress_IsRunOnlyWhereTheTrustedLibrariesRunInTheExternalHost(bool inProcess)
        => await DebugAsync(inProcess, async provider =>
        {
            var taken = await Execute(provider, "Debug.Print StrPtr(\"a\")");
            var other = await Execute(provider, "n = 5");

            Assert.AreEqual(!inProcess, taken.Success, taken.Error);
            if (inProcess)
            {
                StringAssert.Contains(taken.Error, "StrPtr");
            }

            Assert.IsTrue(other.Success, other.Error);
        });

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task AnEditThatTakesAnAddress_AppliesWhenTheProgramRunsAgain_OnlyWhereTheTrustedLibrariesRunInProcess(bool inProcess)
        => await DebugAsync(inProcess, async provider =>
        {
            _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Program"],
                ("Program", ModuleType.StdModule, Program("Debug.Print ObjPtr(Nothing)")));
            var edits = provider.Execution.EditStatus().Edits;

            var listed = string.Join("; ", edits.Select(edit => $"{edit.Name} {edit.Kind} ({edit.Reason})"));
            Assert.AreEqual(inProcess, edits.Any(edit => edit is { Name: "Program.Other", Kind: DebugEditKind.Restart }), listed);
            if (inProcess)
            {
                StringAssert.Contains(edits.Single(edit => edit.Name == "Program.Other").Reason, "ObjPtr");
            }
        });

    private static string MathLibrary => OperatingSystem.IsWindows() ? "ucrtbase" : OperatingSystem.IsMacOS() ? "libm.dylib" : "libm.so.6";

    // a Declare of a library the settings do not trust, added while the program waits, with a call in a procedure the program is not in: the handles of the
    // trusted libraries would cross into the external host, which the run decided against.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task AnEditThatDeclaresALibraryNotTrusted_AppliesWhenTheProgramRunsAgain_OnlyWhereTheTrustedLibrariesRunInProcess(bool inProcess)
        => await DebugAsync(inProcess, async provider =>
        {
            var edited = Program("Debug.Print Ceiling(1.5)").Replace("Public Sub Main()",
                $"Private Declare PtrSafe Function Ceiling Lib \"{MathLibrary}\" Alias \"ceil\" (ByVal x As Double) As Double\r\nPublic Sub Main()");
            _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Program"], ("Program", ModuleType.StdModule, edited));
            var edits = provider.Execution.EditStatus().Edits;

            var listed = string.Join("; ", edits.Select(edit => $"{edit.Name} {edit.Kind} ({edit.Reason})"));
            var declared = edits.Where(edit => edit.Name.EndsWith("Ceiling", StringComparison.Ordinal)).ToList();
            Assert.AreEqual(inProcess, declared.Any(edit => edit.Kind == DebugEditKind.Restart), listed);
            if (inProcess)
            {
                StringAssert.Contains(declared.Single().Reason, MathLibrary);
            }
        });

    // a module that holds only a Private Declare of a library the settings don't trust: no code can call it, so the session runs its trusted libraries in
    // process (the premise). A procedure added there that calls it, and a call of that procedure, make it callable while the program waits.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task AnEditThatMakesADeclareNotTrustedCallable_AppliesWhenTheProgramRunsAgain_OnlyWhereTheTrustedLibrariesRunInProcess(bool inProcess)
    {
        var declared = Lines(
            "Attribute VB_Name = \"Maths\"",
            $"Private Declare PtrSafe Function Ceiling Lib \"{MathLibrary}\" Alias \"ceil\" (ByVal x As Double) As Double");
        await DebugAsync(inProcess, async provider =>
        {
            var callable = declared + Lines("Public Function Up(ByVal x As Double) As Double", "Up = Ceiling(x)", "End Function");
            _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Program", "Maths"],
                ("Program", ModuleType.StdModule, Program("Debug.Print Up(1.5)")), ("Maths", ModuleType.StdModule, callable));
            var edits = provider.Execution.EditStatus().Edits;

            var listed = string.Join("; ", edits.Select(edit => $"{edit.Name} {edit.Kind} ({edit.Reason})"));
            Assert.AreEqual(inProcess, edits.Any(edit => edit.Kind == DebugEditKind.Restart && edit.Reason.Contains(MathLibrary, StringComparison.Ordinal)),
                listed);
        }, modules: [("Maths", declared)]);
    }

    // an edit that applies when the program runs again lands, in an attached session, in the session that runs again, as a statement typed at its prompt
    // does: a run of a program that holds an address site is not started once the trusted libraries run in process. One with none runs.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ARunOfCodeThatTakesAnAddress_IsStartedOnlyWhereTheTrustedLibrariesRunInTheExternalHost(bool inProcess)
        => await DebugAsync(inProcess, async provider =>
        {
            // at the prompt nothing waits: the program ended, and the session is kept.
            _ = await new HostDebugTerminateHandler(provider).Handle(new HostDebugTerminateParams(), CancellationToken.None).WaitAsync(Patience);
            var edited = Program("Debug.Print ObjPtr(Nothing)");
            var errors = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Program"], ("Program", ModuleType.StdModule, edited));
            Assert.IsEmpty(errors, string.Join("; ", errors));
            var uri = new Uri("file:///c:/ws/Program.bas");
            var parse = new ModuleParser().Parse(uri, edited);

            var run = await new HostExecuteHandler(provider, Substitute.For<IErrorDetailsRecorder>(),
                    Microsoft.Extensions.Logging.Abstractions.NullLogger<HostExecuteHandler>.Instance)
                .Handle(new HostExecuteParams
                {
                    Json = PlatformJson.Serialize(new HostExecutePayload(uri, parse)),
                    ModuleName = "Program",
                    EntryPoint = "Main",
                    Debug = true,
                }, CancellationToken.None).WaitAsync(Patience);

            // a run that starts waits at the program's Stop.
            Assert.AreEqual(inProcess ? ExecutionOutcome.Refused : ExecutionOutcome.Suspended, run.Outcome, run.ErrorMessage);
            if (inProcess)
            {
                StringAssert.Contains(run.ErrorMessage, "ObjPtr");
            }
        });

    // a breakpoint's condition first evaluated after the trusted libraries were decided to run in process is not evaluated: the program waits, and says
    // why. Line 9 is Other's assignment.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ABreakpointConditionThatTakesAnAddress_IsEvaluatedOnlyWhereTheTrustedLibrariesRunInTheExternalHost(bool inProcess)
        => await DebugAsync(inProcess, async provider =>
        {
            var set = await SetCondition(provider, 9, "StrPtr(\"a\") <> 0");
            Assert.IsNull(set.Breakpoints.Single().ConditionError);

            var hit = await new HostDebugResumeHandler(provider, Microsoft.Extensions.Logging.Abstractions.NullLogger<HostDebugResumeHandler>.Instance)
                .Handle(new HostDebugResumeParams(), CancellationToken.None).WaitAsync(Patience);

            Assert.AreEqual(ExecutionOutcome.Suspended, hit.Outcome, hit.ErrorMessage);
            Assert.AreEqual(9, hit.ErrorLine);
            if (inProcess)
            {
                StringAssert.Contains(hit.ConditionError, "StrPtr");
            }
            else
            {
                Assert.AreEqual(string.Empty, hit.ConditionError, "the condition was evaluated, and was True");
            }
        });
}
