using System.Collections.Immutable;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RDCore.CLI.Host.Handlers;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Extensibility.Annotations;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Semantics;
using RDCore.SDK.Semantics.Facts;

namespace RDCore.Tests.Cli;

/// <summary>
/// The environment host counts the references of a project once for all its modules, and says of each module what is so after another one changes: each test
/// asks before the change, so that a count is there, and again after it.
/// </summary>
[TestClass]
[TestCategory("RD-VBAL 5.0.3 Semantic Analysis")]
public sealed class ProjectCountAfterAChangeTests
{
    // only a hang guard: what is waited for is due.
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(5);

    private static readonly string Counter = ModuleWorkspace.ClassModule("Counter",
        "Friend Sub Add()", "End Sub",
        "Public Sub Reset()", "End Sub");

    private static string Program(params string[] main) => Module("Program", ["Public Sub Main()", "Dim c As New Counter", .. main, "End Sub"]);

    private static string Module(string name, params string[] lines) => ModuleWorkspace.StandardModule(name, lines);

    private static async Task<ModuleSemanticsDto> AskAsync(EnvironmentSessionProvider provider, string module, AnnotationCatalogue? annotations = null)
    {
        var result = await new HostSemanticsHandler(provider, Substitute.For<IProjectAnalysisSessions>(), annotations)
            .Handle(new HostSemanticsParams { ModuleName = module }, CancellationToken.None).WaitAsync(Patience);
        return PlatformJson.Deserialize<SemanticsPayload>(result.Json)!.Modules.Single();
    }

    private static async Task<DeclarationFactDto> AskAsync(
        EnvironmentSessionProvider provider, string module, string declaration, AnnotationCatalogue? annotations = null)
        => (await AskAsync(provider, module, annotations)).Declarations.Single(fact => fact.Name == declaration);

    // the module is edited, and no other is defined or loaded again.
    private static async Task EditAsync(EnvironmentSessionProvider provider, string edited, params (string Name, ModuleType Type, string Source)[] modules)
        => Assert.IsEmpty(await ModuleWorkspace.ReloadOnlyAsync(provider, [edited], modules));

    [TestMethod]
    public async Task ACallAnotherModuleGainsOrLoses_IsCounted()
        => await ModuleWorkspace.WithHostAsync([("Counter", Counter)], Program("c.Add"), async provider =>
        {
            Assert.AreEqual(new DeclarationReferences(1, 0, 0), (await AskAsync(provider, "Counter", "Add")).References);

            await EditAsync(provider, "Program", ("Counter", ModuleType.ClassModule, Counter), ("Program", ModuleType.StdModule, Program("c.Add", "c.Add")));
            Assert.AreEqual(new DeclarationReferences(2, 0, 0), (await AskAsync(provider, "Counter", "Add")).References);

            await EditAsync(provider, "Program", ("Counter", ModuleType.ClassModule, Counter), ("Program", ModuleType.StdModule, Program("c.Add")));
            Assert.AreEqual(new DeclarationReferences(1, 0, 0), (await AskAsync(provider, "Counter", "Add")).References);
        });

    // the project still has the module, and nothing says what its code refers to.
    [TestMethod]
    public async Task AModuleTakenOutOfTheSession_LeavesNoCount()
        => await ModuleWorkspace.WithHostAsync([("Counter", Counter)], Program("c.Add"), async provider =>
        {
            Assert.AreEqual(new DeclarationReferences(1, 0, 0), (await AskAsync(provider, "Counter", "Add")).References);

            Assert.IsTrue(provider.Session.Symbols.TryGetModule("Other", out var other));
            _ = await new HostDiscardHandler(provider, Substitute.For<IProjectAnalysisSessions>(), NullLogger<HostDiscardHandler>.Instance,
                ModuleWorkspace.NoRuns(provider)).Handle(new HostDiscardParams { ModuleUri = other.Uri, ModuleName = "Other" }, CancellationToken.None);

            Assert.IsNull((await AskAsync(provider, "Counter", "Add")).References);
        }, modules: [("Other", Module("Other", "Public Sub Helper()", "End Sub"))]);

    [TestMethod]
    public async Task ACallByNameAnotherModuleGains_LeavesNoCountOfAClasssMembers()
        => await ModuleWorkspace.WithHostAsync([("Counter", Counter)], Program("c.Reset"), async provider =>
        {
            Assert.AreEqual(new DeclarationReferences(1, 0, 0), (await AskAsync(provider, "Counter", "Reset")).References);

            await EditAsync(provider, "Program", ("Counter", ModuleType.ClassModule, Counter),
                ("Program", ModuleType.StdModule, Program("c.Reset", "CallByName c, \"Re\" & \"set\", vbMethod")));

            Assert.IsNull((await AskAsync(provider, "Counter", "Reset")).References);
        });

    [TestMethod]
    public async Task ASubMainAnotherModuleGains_LeavesTheProjectWithNoEntryPoint()
    {
        const string program = "Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\nEnd Sub\r\n";
        await ModuleWorkspace.WithHostAsync([], program, async provider =>
        {
            Assert.AreEqual(DeclarationRole.EntryPoint, (await AskAsync(provider, "Program", "Main")).Role);

            await EditAsync(provider, "Other", ("Program", ModuleType.StdModule, program),
                ("Other", ModuleType.StdModule, Module("Other", "Public Sub Main()", "End Sub")));

            Assert.AreEqual(DeclarationRole.None, (await AskAsync(provider, "Program", "Main")).Role);
        }, modules: [("Other", Module("Other", "Public Sub Helper()", "End Sub"))]);
    }

    // MS-VBAL §5.2.1.4: nothing outside the project refers to a Public variable of a private module.
    [TestMethod]
    public async Task ThePublicVariablesOfAModuleThatBecomesPrivate_AreCounted()
    {
        var program = Module("Program", "Public Sub Report()", "Debug.Print Total", "End Sub");
        await ModuleWorkspace.WithHostAsync([], program, async provider =>
        {
            Assert.IsNull((await AskAsync(provider, "Shared", "Total")).References);

            await EditAsync(provider, "Shared", ("Program", ModuleType.StdModule, program),
                ("Shared", ModuleType.StdModule, Module("Shared", "Option Private Module", "Public Total As Long")));

            Assert.AreEqual(new DeclarationReferences(1, 0, 0), (await AskAsync(provider, "Shared", "Total")).References);
        }, modules: [("Shared", Module("Shared", "Public Total As Long"))]);
    }

    [TestMethod]
    public async Task AnEntryPointAnnotationAMemberGains_IsSaid()
    {
        var annotations = ExtensionEntryPointRoleTests.UnitTesting();
        var program = Module("Program", "Public Sub Main()", "End Sub");
        await ModuleWorkspace.WithHostAsync([], program, async provider =>
        {
            Assert.AreEqual(DeclarationRole.None, (await AskAsync(provider, "Tests", "Adds", annotations)).Role);

            await EditAsync(provider, "Tests", ("Program", ModuleType.StdModule, program),
                ("Tests", ModuleType.StdModule, Module("Tests", "'@TestMethod", "Public Sub Adds()", "End Sub")));

            Assert.AreEqual(DeclarationRole.ExtensionEntryPoint, (await AskAsync(provider, "Tests", "Adds", annotations)).Role);
            Assert.AreEqual(DeclarationRole.None, (await AskAsync(provider, "Tests", "Adds")).Role, "asked with no annotations");
        }, modules: [("Tests", Module("Tests", "Public Sub Adds()", "End Sub"))]);
    }

    // the facts that come of evaluating the code are not counted: the count stands, and the models have the facts as soon as they are ready.
    [TestMethod]
    public async Task TheFactsOfACodeEvaluatedAfterTheCount_AreInTheModels_AndTheProjectIsNotCountedAgain()
        => await ModuleWorkspace.WithHostAsync([("Counter", Counter)], Program("c.Add"), async provider =>
        {
            var image = provider.Image;
            await image.Semantics.WhenAllEvaluatedAsync().WaitAsync(Patience);
            var program = image.Semantics.All.Single(model => SymbolUri.ModuleNameOf(model.Module) == "Program");
            using var release = new ManualResetEventSlim();
            image.Semantics.Store(
                program with { Procedures = [.. program.Procedures.Select(procedure => procedure with { Runtime = null })] },
                token =>
                {
                    release.Wait();
                    return program.Procedures.ToImmutableDictionary(procedure => procedure.Procedure, _ => RuntimeFacts.None);
                });
            try
            {
                var before = image.ModelsAcrossProject(provider.Session).ToDictionary(model => SymbolUri.ModuleNameOf(model.Module));
                Assert.IsNull(before["Program"].Procedures.Single().Runtime);

                release.Set();
                await image.Semantics.WhenAllEvaluatedAsync().WaitAsync(Patience);
                var after = image.ModelsAcrossProject(provider.Session).ToDictionary(model => SymbolUri.ModuleNameOf(model.Module));

                Assert.IsNotNull(after["Program"].Procedures.Single().Runtime);
                Assert.IsTrue(before["Counter"].Declarations == after["Counter"].Declarations, "the project was counted again");
                Assert.AreEqual(new DeclarationReferences(1, 0, 0), after["Counter"].Declarations.Single(fact => fact.Name == "Add").References);
            }
            finally
            {
                release.Set();
            }
        });
}
