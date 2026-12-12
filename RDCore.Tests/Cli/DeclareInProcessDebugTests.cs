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

    private static Task DebugAsync(bool inProcess, Func<EnvironmentSessionProvider, Task> test)
        => ModuleWorkspace.InspectAsync([], Program(), async (provider, stopped, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
            // the premise: the program called its library in the process the test runs in, or in the external host.
            var n = await Evaluate(provider, "n");
            Assert.AreEqual(inProcess, n.Value == $"{Environment.ProcessId}", n.Value);
            await test(provider);
        }, debug: true, libraries: Libraries(inProcess), environment: Trusted);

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
}
