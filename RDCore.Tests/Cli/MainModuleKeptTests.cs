using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RDCore.CLI.Host.Handlers;
using RDCore.Parsing;
using RDCore.Runtime.Execution;
using RDCore.Runtime.LanguageCore.Instructions;
using RDCore.Runtime.Support.Host;
using RDCore.Runtime.Support.Host.Handlers;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.Runtime.Semantics;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Workspace;
using RDCore.SDK.Runtime;

namespace RDCore.Tests.Cli;

/// <summary>
/// When a run loads the module it starts in again: not when it is sent as it was last run and no symbol of the session changed since. Whether it was loaded is
/// told by the instruction lists of its procedures, which a load makes anew, and whether anything was compiled by what the compiler reports.
/// </summary>
[TestClass]
public sealed class MainModuleKeptTests
{
    private static readonly string Thing = ModuleWorkspace.ClassModule("Thing", "Public N As Long");

    private static (string, ModuleType, string) Shared(string limit = "3", string field = "A", string value = "7")
        => ("Shared", ModuleType.StdModule, ModuleWorkspace.StandardModule("Shared",
            $"Public Const Limit As Long = {limit}",
            "Public Type Pair",
            $"    {field}(1 To 2) As Long",
            "End Type",
            "Public Function Value() As Long",
            $"    Value = {value}",
            "End Function"));

    // what a run leaves behind it shows in the next one: a module variable, a Static local, an object, arrays sized by another module's constant, and an error
    // handled by On Error.
    private static string Program(string ends = "", string header = "Public Sub Main()", string text = "main")
        => ModuleWorkspace.StandardModule("Program",
            "Private Counter As Long",
            "Private Held As Thing",
            "Private Fixed(1 To Limit) As Long",
            "Private Rec As Pair",
            header,
            "    Static Times As Long",
            "    Dim I As Long, X As Long",
            "    For I = 1 To 5",
            "        Fixed(1) = Fixed(1) + 1",
            "    Next I",
            "    Counter = Counter + 1",
            "    Times = Times + 1",
            "    If Held Is Nothing Then Set Held = New Thing",
            "    Held.N = Held.N + 1",
            "    Rec.A(2) = Rec.A(2) + 1",
            "    On Error Resume Next",
            "    X = 1 / 0",
            $"    Debug.Print \"{text}\"; Counter; Times; Held.N; Fixed(1); UBound(Fixed); Rec.A(2); Value(); Err.Number",
            "    On Error GoTo 0",
            $"    {ends}",
            "End Sub");

    private static Task With(string program, Func<EnvironmentSessionProvider, ExecuteResult, Func<Task<ExecuteResult>>, Task> act, VBExecutionEngine engine,
        bool debug = false)
        => ModuleWorkspace.InspectAsync([("Thing", Thing)], program, act, engine: engine, debug: debug, modules: [(Shared().Item1, Shared().Item3)]);

    private static (string, ModuleType, string)[] All(string program, (string, ModuleType, string)? shared = null)
        => [shared ?? Shared(), ("Thing", ModuleType.ClassModule, Thing), ("Program", ModuleType.StdModule, program)];

    private static Uri ProgramUri(EnvironmentSessionProvider provider)
    {
        Assert.IsTrue(provider.Session.Symbols.TryGetModule("Program", out var module));
        return module.Uri;
    }

    private static InstructionList Loaded(EnvironmentSessionProvider provider) => provider.Image.BodiesOf(ProgramUri(provider)).Single();

    private static string Printed(ExecuteResult result) => string.Join("|", result.Output.Select(line => string.Join(' ', line.Split(' ', StringSplitOptions.RemoveEmptyEntries))));

    private static List<string> Compilations(EnvironmentSessionProvider provider)
    {
        var compiled = new List<string>();
        provider.Image.Compiler.Compiled += (procedure, _) => compiled.Add(procedure.Name);
        return compiled;
    }

    // the request a client sends for this text of the module, whose symbols the session already has.
    private static Task<ExecuteResult> ExecuteAsync(EnvironmentSessionProvider provider, string program)
    {
        var uri = ProgramUri(provider);
        var parse = new ModuleParser().Parse(new Uri(Path.Combine(Path.GetTempPath(), "Program.bas")), program);
        return new HostExecuteHandler(provider, Substitute.For<IErrorDetailsRecorder>(), NullLogger<HostExecuteHandler>.Instance)
            .Handle(new HostExecuteParams
            {
                Json = PlatformJson.Serialize(new HostExecutePayload(uri, parse)),
                ModuleName = "Program",
                EntryPoint = "Main",
            }, CancellationToken.None);
    }

    [TestMethod]
    [DoNotParallelize]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ARunWithNoEdit_NeitherLoadsNorCompilesItsModuleAgain(VBExecutionEngine engine)
    {
        if (engine is VBExecutionEngine.Compiled)
        {
            CompiledExecutionTests.RequirePayloads();
        }

        await With(Program(), async (provider, first, runAgain) =>
        {
            Assert.AreEqual("main 1 1 1 5 3 1 7 11", Printed(first), first.ErrorMessage);
            var loaded = Loaded(provider);
            var compiled = Compilations(provider);

            Assert.AreEqual("main 2 2 2 10 3 2 7 11", Printed(await runAgain()));
            Assert.AreEqual("main 3 3 3 15 3 3 7 11", Printed(await runAgain()));

            Assert.AreSame(loaded, Loaded(provider));
            Assert.IsEmpty(compiled);
        }, engine);
    }

    [TestMethod]
    [DataRow("End", false, "main 1 1 1 5 3 1 7 11", DisplayName = "End")]
    [DataRow("Err.Raise 5", false, "main 1 1 1 5 3 1 7 11", DisplayName = "an error that ends the program")]
    [DataRow("Stop", true, "main 2 2 2 10 3 2 7 11", DisplayName = "a Stop")]
    public async Task ARunAfterOneThatDidNotComeToItsEnd_StartsAsBefore_WithoutLoadingAgain(string ends, bool debug, string second)
        => await With(Program(ends), async (provider, first, runAgain) =>
        {
            Assert.AreEqual("main 1 1 1 5 3 1 7 11", Printed(first), first.ErrorMessage);
            var loaded = Loaded(provider);

            var again = await runAgain();

            Assert.AreEqual((first.Outcome, first.ErrorNumber, second), (again.Outcome, again.ErrorNumber, Printed(again)), again.ErrorMessage);
            Assert.AreSame(loaded, Loaded(provider));
            _ = await provider.Execution.TerminateAsync(wipe: true);
        }, VBExecutionEngine.Interpreter, debug);

    [TestMethod]
    public async Task AnotherTextOfTheModule_IsLoaded_ThoughNoSymbolChanged()
        => await With(Program(), async (provider, first, runAgain) =>
        {
            Assert.AreEqual("edited 2 2 2 10 3 2 7 11", Printed(await ExecuteAsync(provider, Program(text: "edited"))));
            Assert.AreEqual("main 3 3 3 15 3 3 7 11", Printed(await runAgain()));
        }, VBExecutionEngine.Interpreter);

    [TestMethod]
    public async Task AChangedSignatureOfMain_IsLoaded()
        => await With(Program(), async (provider, first, runAgain) =>
        {
            var loaded = Loaded(provider);
            var edited = Program(header: "Public Sub Main(ParamArray Args())", text: "args");
            Assert.IsEmpty(await ModuleWorkspace.ReloadOnlyAsync(provider, ["Program"], All(edited)));

            var result = await ExecuteAsync(provider, edited);

            StringAssert.StartsWith(Printed(result), "args ", result.ErrorMessage);
            Assert.AreNotSame(loaded, Loaded(provider));
        }, VBExecutionEngine.Interpreter);

    // what another module says is read by the load of this one: a symbol that changed loads it again.
    [TestMethod]
    [DataRow("3", "A", "9", "main 2 2 2 10 3 2 9 11", DisplayName = "a procedure's body")]
    [DataRow("4", "A", "7", "main 2 2 2 5 4 2 7 11", DisplayName = "a constant the module's array is sized by")]
    [DataRow("3", "B", "7", "main 2 2 2 10 3 2 7 11", DisplayName = "a record type the module uses")]
    public async Task AnEditOfAnotherModule_LoadsItAgain(string limit, string field, string value, string printed)
        => await With(Program(), async (provider, first, runAgain) =>
        {
            var loaded = Loaded(provider);
            var errors = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Shared"], All(Program(), Shared(limit, field, value)));
            Assert.IsEmpty(errors);

            var result = await runAgain();

            // the field the module names is gone: the load says so, where code kept from before would run.
            if (field is "B")
            {
                Assert.AreEqual(ExecutionOutcome.SyntaxError, result.Outcome, Printed(result));
                return;
            }

            Assert.AreEqual(printed, Printed(result), result.ErrorMessage);
            Assert.AreNotSame(loaded, Loaded(provider));
        }, VBExecutionEngine.Interpreter);

    // a load that fails keeps the code the module had, but what was made with it is the failed text's.
    [TestMethod]
    public async Task ARunAfterAnotherLoadOfTheModuleFailed_LoadsItAgain()
        => await With(Program(), async (provider, first, runAgain) =>
        {
            var loaded = Loaded(provider);
            Assert.IsTrue(provider.Session.Symbols.TryGetModule("Program", out var module));
            var broken = new ModuleParser().Parse(new Uri(Path.Combine(Path.GetTempPath(), "Program.bas")), Program(text: "broken") + "Sub (\r\n");
            Assert.IsNotEmpty(new ModuleLoader(provider.Session, provider.Image, Substitute.For<IErrorDetailsRecorder>()).Load(module, broken));

            Assert.AreEqual("main 2 2 2 10 3 2 7 11", Printed(await runAgain()));

            Assert.AreNotSame(loaded, Loaded(provider));
        }, VBExecutionEngine.Interpreter);

    [TestMethod]
    public async Task ARunAfterAnotherLoadOfTheModule_RunsTheRequestsText()
        => await With(Program(), async (provider, first, runAgain) =>
        {
            Assert.IsTrue(provider.Session.Symbols.TryGetModule("Program", out var module));
            var other = new ModuleParser().Parse(new Uri(Path.Combine(Path.GetTempPath(), "Program.bas")), Program(text: "other"));
            Assert.IsEmpty(new ModuleLoader(provider.Session, provider.Image, Substitute.For<IErrorDetailsRecorder>()).Load(module, other));

            Assert.AreEqual("main 2 2 2 10 3 2 7 11", Printed(await runAgain()));
        }, VBExecutionEngine.Interpreter);

    [TestMethod]
    [DataRow(true, DisplayName = "unloaded")]
    [DataRow(false, DisplayName = "given other code")]
    public async Task ARunAfterTheModulesCodeWasTakenAway_LoadsItAgain(bool unload)
        => await With(Program(), async (provider, first, runAgain) =>
        {
            if (unload)
            {
                Assert.IsTrue(provider.Image.Unload(ProgramUri(provider)));
            }
            else
            {
                provider.Image.Load(ProgramUri(provider), []);
            }

            var result = await runAgain();

            Assert.AreEqual("main 2 2 2 10 3 2 7 11", Printed(result), result.ErrorMessage);
        }, VBExecutionEngine.Interpreter);

    // what the project file says of references and constants is composed into a new session, with code of its own.
    [TestMethod]
    public async Task ARunAfterTheSessionWasComposedAgain_ReadsTheNewConstants()
    {
        var program = ModuleWorkspace.StandardModule("Program",
            "Public Sub Main()", "#If Fast Then", "    Debug.Print \"fast\"", "#Else", "    Debug.Print \"slow\"", "#End If", "End Sub");
        await With(program, async (provider, first, runAgain) =>
        {
            Assert.AreEqual("slow", Printed(first), first.ErrorMessage);
            var composed = provider.Composed!;
            provider.Compose(composed.Project with { PrecompilerConstants = new Dictionary<string, string> { ["Fast"] = "1" } }, composed.WorkspaceRoot);
            Assert.IsEmpty(await ModuleWorkspace.ReloadAsync(provider, All(program)));

            Assert.AreEqual("fast", Printed(await runAgain()));
        }, VBExecutionEngine.Interpreter);
    }

    [TestMethod]
    public async Task ABreakpointSetBetweenTwoRuns_IsWaitedAt_WithoutLoadingAgain()
        => await With(Program(), async (provider, first, runAgain) =>
        {
            var loaded = Loaded(provider);
            _ = await new HostDebugBreakpointsHandler(provider).Handle(new HostDebugBreakpointsParams
            {
                ModuleName = "Program",
                Breakpoints = [new HostBreakpointLine { Line = 15 }],
            }, CancellationToken.None);

            var result = await runAgain();

            Assert.AreEqual((ExecutionOutcome.Suspended, 15), (result.Outcome, result.ErrorLine), result.ErrorMessage);
            Assert.AreSame(loaded, Loaded(provider));
            _ = await provider.Execution.TerminateAsync(wipe: true);
        }, VBExecutionEngine.Interpreter, debug: true);
}
