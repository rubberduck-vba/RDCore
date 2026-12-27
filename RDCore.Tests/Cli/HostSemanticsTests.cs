using RDCore.SDK.Semantics;
using RDCore.SDK.Semantics.Flags;
using RDCore.Runtime.LanguageCore.Errors;
using NSubstitute;
using RDCore.CLI.Host.Handlers;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Workspace.Forms;
using RDCore.Tests.Runtime.Libraries;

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

    [TestMethod]
    public async Task ASingleModule_CanBeAskedFor()
    {
        var payload = await ModuleWorkspace.SemanticsAsync([Widget], Program("Public Sub Main()", "End Sub"), "program");

        Assert.AreEqual("Program", payload.Modules.Single().Module.Fragment.TrimStart('#'));
    }

    // a module is defined again as the language server defines a file that changed on disk. The session keeps every name the module no longer declares
    // (ModuleUnloader), and the model of the module is of its code as it now reads.
    [TestMethod]
    [DataRow("Private Sub Unused()|End Sub", DisplayName = "a procedure")]
    [DataRow("Private Const Unused As Long = 1", DisplayName = "a constant")]
    [DataRow("Private Unused As Long", DisplayName = "a variable")]
    public async Task ADeclarationTheModuleNoLongerHas_IsNotInItsModel_OnceItIsDefinedAgain(string declaration)
    {
        string[] main = ["Public Sub Main()", "End Sub"];
        string[] before = [], after = [], kept = [];
        await ModuleWorkspace.WithHostAsync([], Program([.. declaration.Split('|'), .. main]), async provider =>
        {
            before = await DeclaredAsync(provider);
            _ = await ModuleWorkspace.ReloadAsync(provider, ("Program", ModuleType.StdModule, Program(main)));
            after = await DeclaredAsync(provider);
            kept = provider.Session.Symbols.TryGetModule("Program", out var module)
                ? [.. provider.Session.Symbols.MembersOf(module.Uri).Select(member => member.Name)]
                : [];
        });

        CollectionAssert.Contains(before, "Unused", "the module declared it");
        CollectionAssert.Contains(kept, "Unused", "the session keeps a name the module no longer declares");
        CollectionAssert.DoesNotContain(after, "Unused");
        CollectionAssert.Contains(after, "Main");
    }

    // the same, seen from another module: a fresh session refuses the caller, and one that had the name is to refuse it too once the module is defined again.
    [TestMethod]
    public async Task ASubAStandardModuleNoLongerHas_IsNotBoundByItsCaller_OnceBothAreDefinedAgain()
    {
        var caller = Program("Public Sub Main()", "End Sub", "Public Sub Calls()", "Module2.Gone", "End Sub");
        var with = ModuleWorkspace.StandardModule("Module2", "Public Sub Gone()", "End Sub");
        var without = ModuleWorkspace.StandardModule("Module2", "Public Sub Kept()", "End Sub");
        var fresh = await ModuleWorkspace.LoadErrorsAsync([], [("Module2", without)], caller);
        Assert.IsNotEmpty(fresh, "the premise: the caller of a sub nobody declares is refused");

        await ModuleWorkspace.WithHostAsync([], Program("Public Sub Main()", "End Sub"), async provider =>
        {
            Assert.IsEmpty(await ModuleWorkspace.ReloadAsync(provider, ("Module2", ModuleType.StdModule, with), ("Program", ModuleType.StdModule, caller)));

            var errors = await ModuleWorkspace.ReloadAsync(provider, ("Module2", ModuleType.StdModule, without), ("Program", ModuleType.StdModule, caller));

            Assert.IsNotEmpty(errors, $"still bound; a fresh session says: {string.Join("; ", fresh)}");
        });
    }

    [TestMethod]
    public async Task AControlAFormNoLongerHas_IsNotBoundByAnotherModule_OnceBothAreDefinedAgain()
    {
        const string form = "VERSION 5.00\r\nBegin VB.Form Form1 \r\n   Begin VB.TextBox Text1 \r\n   End\r\nEnd\r\n"
            + "Attribute VB_Name = \"Form1\"\r\nAttribute VB_PredeclaredId = True\r\nOption Explicit\r\n";
        var caller = Program("Public Sub Main()", "End Sub", "Public Sub Reads()", "Debug.Print Form1.Text1.Text", "End Sub");
        string[] errors = [];

        await ModuleWorkspace.InspectAsync([], caller, async (provider, _, _) =>
                errors = [.. await ModuleWorkspace.ReloadAsync(provider, ("Form1", ModuleType.ClassModule, form), ("Program", ModuleType.StdModule, caller))],
            libraries: new ModuleWorkspace.WorkspaceLibraries(["VB", "VBRUN"], ShippedLibrariesTests.Platform),
            forms: [("Form1", form, FormDesigner.Read(form)!)]);

        // defined again with no designer: the form has no Text1.
        Assert.IsNotEmpty(errors, "still bound");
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
