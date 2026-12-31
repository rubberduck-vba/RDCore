using RDCore.SDK.Semantics;
using RDCore.SDK.Semantics.Flags;
using RDCore.Runtime.LanguageCore.Errors;
using NSubstitute;
using RDCore.CLI.Host.Handlers;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;

namespace RDCore.Tests.Cli;

/// <summary>
/// The environment host runs the semantic analysis pass when it loads the code of a module, and answers <c>rdcore/host/semantics</c> with what it found: the model
/// of a module, or of every module of the workspace.
/// </summary>
[TestClass]
[TestCategory("RD-VBAL 5.0.3 Semantic Analysis")]
public sealed class HostSemanticsTests
{
    private static string Program(params string[] lines)
        => $"Attribute VB_Name = \"Program\"\r\n{string.Join("\r\n", lines)}\r\n";

    private static readonly (string, string) Widget = ("Widget", ModuleWorkspace.ClassModule("Widget", "Public Size As Long"));

    [TestMethod]
    public async Task EveryModuleOfTheWorkspace_HasAModel_WhenNoneIsAskedFor()
    {
        var payload = await ModuleWorkspace.SemanticsAsync([Widget], Program("Public Sub Main()", "End Sub"));

        CollectionAssert.AreEquivalent(new[] { "Program", "Widget" }, payload.Modules.Select(model => model.Module.Fragment.TrimStart('#')).ToArray());
    }

    // a count makes new lists of declarations: the same ones are the same count.
    [TestMethod]
    public async Task TheProjectIsCountedOnce_ForAllItsModules()
    {
        (string, string) gadget = ("Gadget", ModuleWorkspace.ClassModule("Gadget", "Public Weight As Long"));
        await ModuleWorkspace.WithHostAsync([Widget, gadget], Program("Public Sub Main()", "End Sub"), provider =>
        {
            var first = provider.Image.ModelsAcrossProject(provider.Session).ToDictionary(model => model.Module.AbsoluteUri);
            var second = provider.Image.ModelsAcrossProject(provider.Session);

            Assert.HasCount(3, second);
            foreach (var model in second)
            {
                Assert.IsNotEmpty(model.Declarations);
                Assert.IsTrue(first[model.Module.AbsoluteUri].Declarations == model.Declarations, $"{model.Module.Fragment} was counted again");
            }

            return Task.CompletedTask;
        });
    }

    // one model asked for is one copied, and its declarations are counted over the whole project all the same.
    [TestMethod]
    public async Task OnlyTheModelsAskedFor_AreMade_CountedOverTheWholeProject()
        => await ModuleWorkspace.WithHostAsync([Widget], Program("Private W As Widget", "Public Sub Main()", "Set W = New Widget", "W.Size = 1", "End Sub"), provider =>
        {
            var all = provider.Image.ModelsAcrossProject(provider.Session);
            var widget = all.Single(model => model.Module.Fragment == "#Widget");

            var asked = provider.Image.ModelsAcrossProject(provider.Session, modules: [widget.Module, SymbolUri.Module(new Uri(widget.Module.GetLeftPart(UriPartial.Query)), "Nowhere")]);

            var only = Assert.ContainsSingle(asked);
            Assert.AreEqual(widget.Module, only.Module);
            Assert.IsNotNull(only.Declarations.Single(fact => fact.Name == "Size").References, "counted over the project");
            Assert.IsTrue(widget.Declarations == only.Declarations, "the declarations of the one count of the project");
            return Task.CompletedTask;
        });

    // the address of a module is asked for as the client's files spell it, which is not always as the model's is.
    [TestMethod]
    [DataRow("Widget")]
    [DataRow("WIDGET")]
    public async Task AModule_IsFoundByItsAddress_HoweverItsNameIsCased(string name)
        => await ModuleWorkspace.WithHostAsync([Widget], Program("Public Sub Main()", "End Sub"), async provider =>
        {
            var result = await new HostSemanticsHandler(provider, Substitute.For<IProjectAnalysisSessions>())
                .Handle(new HostSemanticsParams { ModuleName = name, ModuleUri = SymbolUri.Module(provider.WorkspaceRoot!, name) }, CancellationToken.None);

            Assert.AreEqual("#Widget", Assert.ContainsSingle(PlatformJson.Deserialize<SemanticsPayload>(result.Json)!.Modules).Module.Fragment);
        });

    // the procedures the project declares are listed once for all its modules, and again once a module that declares one is.
    [TestMethod]
    public async Task ACallOfADeclaredProcedure_IsOfThePlatformsItIsDeclaredOnNow()
    {
        const string declare = "Public Declare PtrSafe Function Ticks Lib \"kernel32\" () As Long";
        var program = Program("Public Sub Main()", "Debug.Print Ticks()", "End Sub");
        var everywhere = ModuleWorkspace.StandardModule("Api", declare);
        var guarded = ModuleWorkspace.StandardModule("Api", "#If Is64BitEnv Then", declare, "#End If");
        await ModuleWorkspace.WithHostAsync([], program, async provider =>
        {
            var before = await DeclaredOnAsync(provider);
            Assert.AreEqual(before, await DeclaredOnAsync(provider));

            _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Api"], ("Api", ModuleType.StdModule, guarded), ("Program", ModuleType.StdModule, program));

            Assert.AreNotEqual(before, await DeclaredOnAsync(provider), "the platforms of the declaration that is there no more");
        }, modules: [("Api", everywhere)]);
    }

    // the platforms of the one procedure Program calls.
    private static async Task<CompiledPlatforms> DeclaredOnAsync(EnvironmentSessionProvider provider)
    {
        var payload = await ModuleWorkspace.SemanticsAsync(provider, "Program");
        return payload.Modules.Single().Procedures.SelectMany(procedure => procedure.Expressions)
            .Select(fact => fact.NativeCall).OfType<NativeCallPlatforms>().Select(call => call.Declared).Distinct().Single();
    }

    [TestMethod]
    public async Task ASingleModule_CanBeAskedFor()
    {
        var payload = await ModuleWorkspace.SemanticsAsync([Widget], Program("Public Sub Main()", "End Sub"), "program");

        Assert.AreEqual("Program", payload.Modules.Single().Module.Fragment.TrimStart('#'));
    }

    // a module is defined again as the language server defines a file that changed on disk. Neither the session nor the model of the module has a name it no
    // longer declares.
    [TestMethod]
    [DataRow("Private Sub Unused()|End Sub", DisplayName = "a procedure")]
    [DataRow("Private Const Unused As Long = 1", DisplayName = "a constant")]
    [DataRow("Private Unused As Long", DisplayName = "a variable")]
    public async Task ADeclarationTheModuleNoLongerHas_IsNotInItsModel_OnceItIsDefinedAgain(string declaration)
    {
        string[] main = ["Public Sub Main()", "End Sub"];
        string[] before = [], after = [], members = [];
        await ModuleWorkspace.WithHostAsync([], Program([.. declaration.Split('|'), .. main]), async provider =>
        {
            before = await DeclaredAsync(provider);
            _ = await ModuleWorkspace.ReloadAsync(provider, ("Program", ModuleType.StdModule, Program(main)));
            after = await DeclaredAsync(provider);
            members = provider.Session.Symbols.TryGetModule("Program", out var module)
                ? [.. provider.Session.Symbols.MembersOf(module.Uri).Select(member => member.Name)]
                : [];
        });

        CollectionAssert.Contains(before, "Unused", "the module declared it");
        CollectionAssert.DoesNotContain(members, "Unused", "the session has a name the module no longer declares");
        CollectionAssert.DoesNotContain(after, "Unused");
        CollectionAssert.Contains(after, "Main");
    }

    private static async Task<string[]> DeclaredAsync(EnvironmentSessionProvider provider)
    {
        var result = await new HostSemanticsHandler(provider, Substitute.For<IProjectAnalysisSessions>())
            .Handle(new HostSemanticsParams { ModuleName = "Program" }, CancellationToken.None);
        var model = PlatformJson.Deserialize<SemanticsPayload>(result.Json)!.Modules.Single();
        return [.. model.Declarations.Select(fact => fact.Name)];
    }

    [TestMethod]
    public async Task AModuleThatIsNotThere_HasNoModel()
        => Assert.IsEmpty((await ModuleWorkspace.SemanticsAsync([Widget], Program("Public Sub Main()", "End Sub"), "Nowhere")).Modules);

    [TestMethod]
    public async Task TheModelOfAModule_SaysWhatIsWrongWithIt_EvenWhenItDoesNotLoad()
    {
        var payload = await ModuleWorkspace.SemanticsAsync([], Program("Public Total As Long", "Public Sub total()", "End Sub"));

        var model = payload.Modules.Single();
        Assert.HasCount(1, model.DeclarationErrors);
        Assert.AreEqual(RDCore.Runtime.LanguageCore.Errors.VBCompileErrorId.AmbiguousName, model.DeclarationErrors[0].Id);
    }

    [TestMethod]
    public async Task TheModelOfAModule_HasTheFactsOfItsExpressions_AndOfItsDeclarations()
    {
        var payload = await ModuleWorkspace.SemanticsAsync([], Program("Option Explicit", "Public Sub Main()", "Dim n As Long", "n = 5", "Debug.Print n", "End Sub"));

        var model = payload.Modules.Single();
        Assert.IsTrue(model.OptionExplicit);
        var main = model.Procedures.Single();
        Assert.IsTrue(main.IsFullyAnalyzed);
        Assert.IsTrue(main.Expressions.Any(fact => fact.Flags.HasFlag(ValueExpressionSemanticFlags.Literal)));
        Assert.IsTrue(main.Expressions.Any(fact => fact.Flags.HasFlag(ValueExpressionSemanticFlags.AssignmentTarget) && fact.Classification == ExpressionClassification.Variable));
        var n = model.Declarations.Single(declaration => declaration.Name == "n");
        Assert.AreEqual(new DeclarationReferences(1, 1, 0), n.References);
    }

    // with a block a branch splits, the module is read from its live lines, and what the excluded branch names is still read from the text as written.
    [TestMethod]
    [DataRow(false, DisplayName = "no block is split")]
    [DataRow(true, DisplayName = "an If is opened in each branch and closed after them")]
    public async Task ADeclarationThatAnExcludedBranchNames_HasNoCount_ItCanBeUsedInAnotherConfiguration(bool splitBlock)
    {
        var payload = await ModuleWorkspace.SemanticsAsync([], Program(
            "Option Explicit",
            "#Const FEATURE = 0",
            "Private mOnlyThere As Long",
            "Private mHere As Long",
            "Private mUnused As Long",
            "Public Sub Main()",
            "    Dim a As Variant: a = 1",
            "#If FEATURE Then",
            "    Debug.Print mOnlyThere",
            splitBlock ? "    If a = 1 Then" : "    If a = 1 Then a = 2",
            "#Else",
            "    Debug.Print mHere",
            splitBlock ? "    If a = 2 Then" : "    If a = 2 Then a = 3",
            "#End If",
            splitBlock ? "    End If" : "    a = 4",
            "End Sub"));

        var declarations = payload.Modules.Single().Declarations.ToDictionary(declaration => declaration.Name, declaration => declaration.References);
        Assert.IsNull(declarations["mOnlyThere"], "a variable that only the excluded branch reads");
        Assert.AreEqual(new DeclarationReferences(1, 0, 0), declarations["mHere"], "the live branch's read is counted");
        Assert.AreEqual(new DeclarationReferences(0, 0, 0), declarations["mUnused"], "a name no branch writes is counted in a module with an excluded branch");
    }

    [TestMethod]
    [DataRow("vba", "Option Explicit", true)]
    [DataRow("vba", "", false)]
    [DataRow("vb6", "", false)]
    public async Task OptionExplicit_IsAFactOfALanguageThatHasIt(string language, string directive, bool stated)
    {
        var payload = await ModuleWorkspace.SemanticsAsync(
            [], Program(directive, "Public Sub Main()", "End Sub"), language: RDCore.SDK.Workspace.SupportedLanguages.Get(language));

        Assert.AreEqual(stated, payload.Modules.Single().OptionExplicit);
    }

    // what an analyzer reads of the module's options is the host's model of it, which the directives of the module's symbol are (ModuleAssembly).
    [TestMethod]
    public async Task TheModelOfAModule_HasTheDirectivesItIsUnder()
    {
        var payload = await ModuleWorkspace.SemanticsAsync([], Program(
            "Option Explicit", "Option Base 1", "Option Compare Text", "Option Private Module", "Public Sub Main()", "End Sub"));

        var directives = payload.Modules.Single().Directives;
        Assert.IsNotNull(directives);
        Assert.AreEqual((true, 1, RDCore.SDK.Model.Symbols.OptionCompare.Text, true),
            (directives.Value.Explicit, directives.Value.Base, directives.Value.Compare, directives.Value.PrivateModule));
    }

    [TestMethod]
    public async Task OptionExplicit_IsNotIssuedForALanguageThatHasNone()
    {
        // a BASIC has no way to state it: that it is not stated is not something to say.
        var payload = await ModuleWorkspace.SemanticsAsync(
            [], Program("Public Sub Main()", "End Sub"), language: RDCore.SDK.Workspace.SupportedLanguages.BASIC);

        Assert.IsNull(payload.Modules.Single().OptionExplicit);
    }
}
