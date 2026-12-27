using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RDCore.CLI.Host.Handlers;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Semantics;
using RDCore.SDK.Semantics.Facts;
using RDCore.SDK.Semantics.Flags;
using RDCore.Tests.Platform;
using RDCore.Tests.Semantics.Runtime;

namespace RDCore.Tests.Cli;

/// <summary>
/// What a declaration says its type is names a class of the workspace and holds none of its members, so whoever asks a declared type for a member takes the class
/// as it is now: whichever module was listed first, and after the class was edited.
/// </summary>
[TestClass]
public sealed class DeclaredClassReadersTests
{
    private static string Class(string name, params string[] body) => ModuleWorkspace.ClassModule(name, body);

    private static string Module(string name, params string[] body) => ModuleWorkspace.StandardModule(name, body);

    private static (string, ModuleType, string) Cls(string name, params string[] body) => (name, ModuleType.ClassModule, Class(name, body));

    private static (string, ModuleType, string) Bas(string name, params string[] body) => (name, ModuleType.StdModule, Module(name, body));

    private static string[] DefaultProperty(string name, string type, params string[] body)
        => [$"Public Property Get {name}() As {type}", $"Attribute {name}.VB_UserMemId = 0", .. body, "End Property"];

    // the models of Mod1, once the modules are loaded in the order given and again once they are loaded as they were edited.
    private static async Task<(ModuleSemanticsDto First, ModuleSemanticsDto Edited)> ModelsAsync(
        (string Name, ModuleType Type, string Source)[] modules, (string Name, ModuleType Type, string Source)[] edited, bool reversed)
    {
        ModuleSemanticsDto? first = null, after = null;
        await WithEmptyModulesAsync(modules, async provider =>
        {
            Assert.IsEmpty(await ModuleWorkspace.ReloadAsync(provider, reversed ? [.. modules.Reverse()] : modules));
            first = await ModelAsync(provider);
            Assert.IsEmpty(await ModuleWorkspace.ReloadAsync(provider, reversed ? [.. edited.Reverse()] : edited));
            after = await ModelAsync(provider);
        });

        return (first!, after!);
    }

    // a session that has a module of each name, with nothing in it yet.
    private static Task WithEmptyModulesAsync((string Name, ModuleType Type, string Source)[] modules, Func<EnvironmentSessionProvider, Task> inspect)
        => ModuleWorkspace.WithHostAsync(
            [.. modules.Where(module => module.Type == ModuleType.ClassModule).Select(module => (module.Name, Class(module.Name)))], Module("Program"), inspect,
            [.. modules.Where(module => module.Type == ModuleType.StdModule).Select(module => (module.Name, Module(module.Name)))]);

    private static async Task<ModuleSemanticsDto> ModelAsync(EnvironmentSessionProvider provider)
    {
        var result = await new HostSemanticsHandler(provider, Substitute.For<IProjectAnalysisSessions>())
            .Handle(new HostSemanticsParams { ModuleName = "Mod1" }, CancellationToken.None);
        return PlatformJson.Deserialize<SemanticsPayload>(result.Json)!.Modules.Single();
    }

    // an analysis is of the declarations as they were when it was composed, the members of a class among them, whatever is declared afterwards.
    [TestMethod]
    public async Task AnAnalysis_HasTheClassAsItWasWhenTheAnalysisWasComposed()
    {
        (string, ModuleType, string)[] Modules(string type) =>
        [
            Cls("Inner", DefaultProperty("Value", type)),
            Bas("Mod1", "Public Sub Main()", "Dim anInner As New Inner", "Dim x As Long", "x = anInner + 1", "End Sub"),
        ];

        string? before = null, after = null;
        await WithEmptyModulesAsync(Modules("String"), async provider =>
        {
            Assert.IsEmpty(await ModuleWorkspace.ReloadAsync(provider, Modules("String")));
            var analysis = RuntimeSessionComposer.ComposeForAnalysis(provider.Session);
            Assert.IsEmpty(await ModuleWorkspace.ReloadOnlyAsync(provider, ["Inner"], Modules("Long")));

            before = DestinationSwept(provider, analysis);
            after = DestinationSwept(provider, RuntimeSessionComposer.ComposeForAnalysis(provider.Session));
        });

        Assert.AreEqual("String", before, "composed before the edit");
        Assert.AreEqual("Long", after, "composed after it");
    }

    // the type the first operand of Mod1's Main, its object, is converted to, as a sweep of it in the analysis says.
    private static string DestinationSwept(EnvironmentSessionProvider provider, IRuntimeSession analysis)
    {
        Assert.IsTrue(provider.Session.Symbols.TryResolveValue("Mod1", GlobalSymbols.UnresolvedSymbol, out var module));
        Assert.IsTrue(provider.Session.Symbols.TryResolveValue("Main", module!, out var main));
        var observer = new RecordingAnalysisObserver();
        var pipeline = RuntimeExecutionPipeline.CreateForSweep(analysis, provider.Image, Substitute.For<IErrorDetailsRecorder>(), observer, CancellationToken.None);
        _ = pipeline.Sweeper!.Sweep((VBTypeMemberSymbol)main!);
        return observer.Conversions[0].Destination.Name;
    }

    [TestMethod]
    [DataRow(false, DisplayName = "the module listed before the class")]
    [DataRow(true, DisplayName = "the module listed after the class")]
    public async Task TheDefaultMemberAnAssignmentToACallGoesThrough_IsNamedAsItIsNow(bool reversed)
    {
        (string, ModuleType, string)[] Modules(string member) =>
        [
            Bas("Mod1", "Public Function Make() As Widget", "End Function", "Public Sub Main()", "Make() = 5", "End Sub"),
            Cls("Widget",
            [
                .. DefaultProperty(member, "Long"),
                $"Public Property Let {member}(ByVal value As Long)", "End Property",
                $"Public Property Get {(member == "Value" ? "Other" : "Value")}() As Long", "End Property",
                $"Public Property Let {(member == "Value" ? "Other" : "Value")}(ByVal value As Long)", "End Property",
            ]),
        ];

        var (first, edited) = await ModelsAsync(Modules("Value"), Modules("Other"), reversed);

        CollectionAssert.Contains(MembersAccessed(first), "Value", "as loaded");
        CollectionAssert.Contains(MembersAccessed(edited), "Other", "as edited");
    }

    private static string?[] MembersAccessed(ModuleSemanticsDto model)
        => [.. model.Procedures.SelectMany(procedure => procedure.Runtime?.Operations ?? [])
            .Where(operation => operation.MemberAccessOpSemanticFlags?.HasFlag(MemberAccessOperationSemanticFlags.Implicit) == true)
            .Select(operation => operation.Member)];

    // MS-VBAL §5.5.1.2.11: an object let-coerced to a Variant is its default member's value, through each default member that returns an object.
    [TestMethod]
    [DataRow(false, DisplayName = "the returned class listed second")]
    [DataRow(true, DisplayName = "the returned class listed first")]
    public async Task AnObjectWhoseDefaultMemberReturnsAnObject_IsAValueOfAVariant(bool reversed)
    {
        (string, string)[] classes =
        [
            ("Outer", Class("Outer", DefaultProperty("Part", "Inner", "Set Part = New Inner"))),
            ("Inner", Class("Inner", DefaultProperty("Value", "Long", "Value = 7"))),
        ];

        var output = await ModuleWorkspace.RunAsync(reversed ? [.. classes.Reverse()] : classes, Module("Program",
            "Public Sub Main()", "Dim anOuter As New Outer", "Dim v As Variant", "v = anOuter", "Debug.Print v", "End Sub"));

        CollectionAssert.AreEqual(new[] { "7" }, output);
    }

    [TestMethod]
    public async Task AnObjectWhoseDefaultMembersLeadBackToItsClass_IsNoValueOfAVariant()
    {
        (string, string)[] classes =
        [
            ("Ping", Class("Ping", DefaultProperty("Value", "Pong"))),
            ("Pong", Class("Pong", DefaultProperty("Value", "Ping"))),
        ];

        var errors = await ModuleWorkspace.LoadErrorsAsync(classes, Module("Program",
            "Public Sub Main()", "Dim aPing As New Ping", "Dim v As Variant", "v = aPing", "End Sub"));

        Assert.IsNotEmpty(errors);
    }

    // a class that names itself and classes that name each other answer the same after they were defined again as when they were first defined.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AProgramOfClassesDefinedAgain_DoesWhatItDidWhenTheyWereFirstDefined(VBExecutionEngine engine)
    {
        using var running = RDCore.Runtime.Compiled.CompiledExecution.Running(engine);
        (string, ModuleType, string)[] modules =
        [
            Cls("Node",
                "Public Tail As Node",
                "Public Function Self() As Node", "Set Self = Me", "End Function",
                "Public Function Made() As Leaf", "Set Made = New Leaf", "End Function"),
            Cls("Leaf",
            [
                .. DefaultProperty("Value", "Long", "Value = 7"),
                "Public Function Owner() As Node", "Set Owner = New Node", "End Function",
            ]),
            Bas("Program",
                "Public Sub Main()",
                "Dim n As New Node",
                "Dim o As Object",
                "Dim v As Variant",
                "Set n.Tail = n.Self.Self",
                "Set o = n.Tail",
                "v = n.Made.Owner.Made",
                "Debug.Print TypeOf o Is Node; n.Made + 1; v; n.Self Is n",
                "End Sub"),
        ];
        var expected = new[] { "True 8  7 True" };

        await ModuleWorkspace.WithHostAsync([("Node", modules[0].Item3), ("Leaf", modules[1].Item3)], modules[2].Item3, async provider =>
        {
            CollectionAssert.AreEqual(expected, await RunProgramAsync(provider, modules[2].Item3), "as loaded");
            Assert.IsEmpty(await ModuleWorkspace.ReloadAsync(provider, modules));
            Assert.IsEmpty(await ModuleWorkspace.ReloadAsync(provider, modules));
            CollectionAssert.AreEqual(expected, await RunProgramAsync(provider, modules[2].Item3), "as defined again");
        });
    }

    private static int ValueOf(string member) => member == "First" ? 7 : 9;

    // a module that is not defined again names a class that is: what its code does with the class is what the class is now, though it used it before.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AClassEditedBetweenTwoRuns_IsUsedAsEdited_ByAModuleThatIsNotDefinedAgain(VBExecutionEngine engine)
    {
        using var running = RDCore.Runtime.Compiled.CompiledExecution.Running(engine);
        (string, ModuleType, string)[] Modules(string type, string first, string second) =>
        [
            Cls("Outer", DefaultProperty("Part", "Inner", "Set Part = New Inner")),
            Cls("Inner",
            [
                .. DefaultProperty(first, type, $"{first} = {ValueOf(first)}"),
                $"Public Property Get {second}() As {type}", $"{second} = {ValueOf(second)}", "End Property",
            ]),
            Bas("Program",
                "Public Sub Main()", "Dim o As New Outer", "Dim v As Variant", "v = o.Part", "Debug.Print v; o.Part + 1; TypeName(o.Part + 0)", "End Sub"),
        ];
        var before = Modules("Long", "First", "Second");
        var after = Modules("Double", "Second", "First");

        await ModuleWorkspace.WithHostAsync([("Outer", before[0].Item3), ("Inner", before[1].Item3)], before[2].Item3, async provider =>
        {
            CollectionAssert.AreEqual(new[] { "7  8 Long" }, await RunProgramAsync(provider, before[2].Item3), "as loaded");
            Assert.IsEmpty(await ModuleWorkspace.ReloadOnlyAsync(provider, ["Inner"], after));
            CollectionAssert.AreEqual(new[] { "9  10 Double" }, await RunProgramAsync(provider, after[2].Item3), "as edited");
        });
    }

    private static async Task<string[]> RunProgramAsync(EnvironmentSessionProvider provider, string source)
    {
        var root = Wire.FileUri(ModuleWorkspace.Root);
        var parse = new RDCore.Parsing.ModuleParser().Parse(Wire.FileUri(Path.Combine(ModuleWorkspace.Root, "Program.bas")), source);
        var result = await new HostExecuteHandler(provider, Substitute.For<IErrorDetailsRecorder>(), NullLogger<HostExecuteHandler>.Instance)
            .Handle(new HostExecuteParams
            {
                Json = PlatformJson.Serialize(new HostExecutePayload(SymbolUri.Module(root, "Program"), parse)),
                ModuleName = "Program",
                EntryPoint = "Main",
            }, CancellationToken.None);

        Assert.AreEqual(ExecutionOutcome.Completed, result.Outcome, $"{result.ErrorMessage} {string.Join("; ", result.Diagnostics ?? [])}");
        return [.. result.Output.Select(line => line.Trim())];
    }
}
