using System.IO.Abstractions;
using NSubstitute;
using RDCore.External.Automation;
using RDCore.Runtime.Compiled;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Server.Configuration;
using RDCore.Tests.Cli;
using RDCore.Tests.Runtime.Libraries;

namespace RDCore.Tests.Runtime.Execution;

/// <summary>
/// A program under an execution policy whose category allows, with a rule of the settings for one library, entry point or class under it: that rule
/// decides what it names, before the run where the bound code names it and when it runs otherwise, and the category decides the rest (RD-VBAL §2.6.3).
/// </summary>
[TestCategory(TestCategories.Slow)]
[TestClass]
public sealed class ExecutionPolicyRulesRunTests
{
    private static ModuleWorkspace.WorkspaceLibraries Referenced => new(
        ["IWshRuntimeLibrary"], new DirectoryLibrarySource(new FileSystem(), RDCore.Tests.Runtime.Libraries.ShippedLibrariesTests.Symbols),
        RDCore.External.Automation.UnavailableAutomationServer.Instance);

    private static readonly string Halted = VBCompileErrorInfo.GetErrorString(VBCompileErrorId.BlockedByExecutionPolicy);

    // the policy of settings that allow every call of the category, with a rule of the mode for the key.
    private static ExecutionPolicy Ruled(ExecutionCategory category, string key, ExecutionPolicyMode mode)
    {
        var options = new SdkExecutionPolicyOptions();
        var rule = category is ExecutionCategory.LibraryImports ? options.LibraryImports : options.Automation;
        rule.Rules[key] = new SdkExecutionChildRuleOptions { Mode = mode };
        var policy = options.ToPolicy(out var issues);
        Assert.IsEmpty(issues, string.Join("; ", issues));
        return policy;
    }

    private static string Program(string[] declarations, params string[] body) => string.Join("\r\n",
    [
        "Attribute VB_Name = \"Program\"",
        "Option Explicit",
        .. declarations,
        "Public Sub Main()",
        "    Dim n As Long, o As Object",
        "    On Error Resume Next",
        .. body.Select(line => "    " + line),
        "End Sub",
        "",
    ]);

    // two entry points of a library nothing has: a call of either raises the error of a library that is not there, where nothing refuses it.
    private static readonly string[] Quacks =
    [
        "Private Declare PtrSafe Function GetQuack Lib \"no-such-library-quack\" () As Long",
        "Private Declare PtrSafe Function GetDuck Lib \"no-such-library-quack.dll\" Alias \"GetDuckW\" () As Long",
    ];

    private static async Task<ExecuteResult> RanAsync(
        ExecutionPolicy policy, VBExecutionEngine engine, string program, ModuleWorkspace.WorkspaceLibraries? libraries = null)
    {
        if (engine is VBExecutionEngine.Compiled)
        {
            CompiledExecutionTests.RequirePayloads();
        }

        ExecuteResult? ran = null;
        using var running = CompiledExecution.Running(engine);
        await ModuleWorkspace.InspectAsync([], program, (_, run, _) =>
        {
            ran = run;
            return Task.CompletedTask;
        }, libraries: libraries ?? Referenced, engine: engine, environment: profile => profile with { Policy = policy });
        return ran!;
    }

    // a Declare the bound code calls, whose entry point a rule halts: a compile error at that call, naming the rule, so the program does not start; a call of
    // the library's other entry point is not one. The rule matches the entry point by the Declare's Alias, and the library by its file. Blocked, the module
    // loads, and the call raises error 70 when it runs.
    [TestMethod]
    [DataRow("no-such-library-quack!getquack", "'GetQuack'")]
    [DataRow("No-Such-Library-Quack!GETDUCKW", "'GetDuck'")]
    public async Task ADeclareARuleHalts_KeepsTheModuleFromLoading_AtItsCallOnly(string key, string called)
    {
        var program = Program(Quacks, "n = GetQuack", "n = GetDuck");

        var halted = await ModuleWorkspace.LoadErrorsAsync(program, Referenced,
            profile => profile with { Policy = Ruled(ExecutionCategory.LibraryImports, key, ExecutionPolicyMode.Halt) });
        var blocked = await ModuleWorkspace.LoadErrorsAsync(program, Referenced,
            profile => profile with { Policy = Ruled(ExecutionCategory.LibraryImports, key, ExecutionPolicyMode.Block) });

        Assert.HasCount(1, halted, string.Join("\n", halted));
        Assert.Contains(Halted, halted[0]);
        Assert.Contains(called, halted[0]);
        Assert.Contains($"LibraryImports ({key.ToLowerInvariant()})", halted[0]);
        Assert.IsEmpty(blocked, string.Join("\n", blocked));
    }

    // when it runs, the call the rule blocks raises error 70, which a handler traps; the library's other entry point, called before it, is not refused:
    // it raises the error of a library that is not there. The interpreter and compiled code ask the policy alike.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ACallARuleBlocks_RaisesError70_AndTheLibrarysOtherCallIsNotRefused(VBExecutionEngine engine)
    {
        var ran = await RanAsync(Ruled(ExecutionCategory.LibraryImports, "no-such-library-quack!GetQuack", ExecutionPolicyMode.Block), engine,
            Program(Quacks, "n = GetDuck", "Debug.Print Err.Number", "Err.Clear", "n = GetQuack", "Debug.Print Err.Number"));

        var printed = ran.Output.Select(line => line.Trim()).ToArray();
        Assert.HasCount(2, printed, string.Join("|", printed) + ran.ErrorMessage);
        Assert.AreNotEqual("70", printed[0]);
        Assert.AreEqual("70", printed[1]);
    }

    // a New is decided by the class it creates: its library and class, and its ProgID. A rule on a ProgID refuses New of its class, and CreateObject of the
    // ProgID; another class of the library, made first, and CreateObject of its ProgID, are not refused (the server is not there: error 429).
    [TestMethod]
    public async Task ARuleOnAProgId_RefusesNewOfItsClass_AndCreateObjectOfIt_AndNotAnotherClassOfTheLibrary()
    {
        var ran = await RanAsync(Ruled(ExecutionCategory.Automation, "WScript.Shell", ExecutionPolicyMode.Block), VBExecutionEngine.Interpreter, Program([],
            "Set o = New IWshRuntimeLibrary.WshNetwork: Debug.Print Err.Number: Err.Clear",
            "Set o = New IWshRuntimeLibrary.WshShell: Debug.Print Err.Number: Err.Clear",
            "Set o = CreateObject(\"WScript.Shell\"): Debug.Print Err.Number: Err.Clear",
            "Set o = CreateObject(\"WScript.Network\"): Debug.Print Err.Number: Err.Clear"));

        CollectionAssert.AreEqual(new[] { "429", "70", "70", "429" }, ran.Output.Select(line => line.Trim()).ToArray(), ran.ErrorMessage);
    }

    // a ProgID with a null character is no class's: CreateObject, GetObject of a running object and of a file, and New of a class described with it, raise
    // error 429, and the server is asked for none. It is asked for the class no rule names.
    [TestMethod]
    public async Task AProgIdWithANullCharacter_IsNoClass_HoweverTheObjectIsAskedFor()
    {
        var server = Substitute.For<IAutomationServer>();
        server.IsAvailable.Returns(true);
        server.CreateObject(Arg.Any<string>()).Returns(_ => new object());
        server.GetObject(Arg.Any<ExternalObjectRequest>()).Returns(_ => new object());
        var kit = new LibraryDescription { Name = "Kit", Classes = [new ClassDescription { Name = "Rack", ProgId = "Lab.Shelf\0", IsCreatable = true }] };

        var ran = await RanAsync(Ruled(ExecutionCategory.Automation, "Lab.Shelf", ExecutionPolicyMode.Block), VBExecutionEngine.Interpreter, Program([],
            "Set o = CreateObject(\"Lab.Shelf\"): Debug.Print Err.Number: Err.Clear",
            "Set o = CreateObject(\"Lab.Shelf\" & Chr$(0)): Debug.Print Err.Number: Err.Clear",
            "Set o = GetObject(, \"Lab.Shelf\" & Chr$(0)): Debug.Print Err.Number: Err.Clear",
            "Set o = GetObject(\"a.shelf\", \"Lab.Shelf\" & Chr$(0)): Debug.Print Err.Number: Err.Clear",
            "Set o = New Kit.Rack: Debug.Print Err.Number: Err.Clear",
            "Set o = CreateObject(\"Lab.Table\"): Debug.Print Err.Number: Err.Clear"),
            new ModuleWorkspace.WorkspaceLibraries(["Kit"], new InMemoryLibrarySource(kit), server));

        Assert.AreEqual(ExecutionOutcome.Completed, ran.Outcome, ran.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "70", "429", "429", "429", "429", "0" }, ran.Output.Select(line => line.Trim()).ToArray(), ran.ErrorMessage);
        server.DidNotReceive().CreateObject(Arg.Any<string>());
        server.Received(1).GetObject(Arg.Any<ExternalObjectRequest>());
        server.Received(1).GetObject(Arg.Is<ExternalObjectRequest>(request => request.ProgId == "Lab.Table"));
    }
}
