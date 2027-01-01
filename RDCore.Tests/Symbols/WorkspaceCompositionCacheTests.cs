using RDCore.LanguageServer.Symbols;
using RDCore.Parsing;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Workspace;
using RDCore.Runtime.LanguageCore.Symbols;
using RDCore.Symbols;

namespace RDCore.Tests.Symbols;

/// <summary>
/// A composition of the workspace is reused for as long as it is made of the very same parses, libraries and resolver, and made again when any is another.
/// </summary>
[TestClass]
public sealed class WorkspaceCompositionCacheTests
{
    private static readonly Uri Root = new("file://rdcore-test");
    private static readonly IntrinsicSymbolResolver Fallback = new();

    private static (Uri, ModuleType, ModuleParseResult) Module(string name, string body = "", Uri? root = null)
        => (new UriBuilder(root ?? Root) { Fragment = name }.Uri, ModuleType.StdModule,
            new ModuleParser().Parse(new Uri($"file:///c:/ws/{name}.bas"), $"Attribute VB_Name = \"{name}\"\r\nPublic Sub Run{name}()\r\n{body}End Sub\r\n"));

    [TestMethod]
    public void TheSameParses_AreTheSameComposition()
    {
        var cache = new WorkspaceCompositionCache();
        var main = Module("Main");
        var other = Module("Other");

        var first = cache.GetOrCompose(Root, [main, other], Fallback, true);
        var again = cache.GetOrCompose(Root, [main, other], Fallback, true);

        Assert.AreSame(first.ScopeTree, again.ScopeTree);
        Assert.AreEqual(1, cache.Composed);
    }

    [TestMethod]
    public void AModuleParsedAgain_IsComposedAgain_EvenAsTheSameText()
    {
        var cache = new WorkspaceCompositionCache();
        var other = Module("Other");

        var first = cache.GetOrCompose(Root, [Module("Main"), other], Fallback, true);
        var again = cache.GetOrCompose(Root, [Module("Main", "    x = 1\r\n"), other], Fallback, true);

        Assert.AreNotSame(first.ScopeTree, again.ScopeTree, "a parse is the same parse, and not one equal to it");
        Assert.AreEqual(2, cache.Composed);
        Assert.IsNotNull(again.Resolver.ResolveValue("RunMain", ScopeKind.Global, Root).Symbol, "and the new one is composed of what was parsed");
    }

    // MS-VBAL §3.4: the branch that is live is another one once the arguments of the project change, with no edit of the text.
    [TestMethod]
    public void AModuleWhoseOtherBranchIsDead_IsComposedAgain_WithTheValuesOfTheLiveOne()
    {
        const string text = "#If C Then\r\nConst K = 11\r\n#Else\r\nConst K = 7\r\n#End If\r\nPublic S As String * K\r\n";
        var cache = new WorkspaceCompositionCache();
        var parse = new ModuleParser().Parse(new Uri("file:///c:/ws/Main.bas"), text);
        string LengthWithout(string dead) => cache.GetOrCompose(Root, [(new UriBuilder(Root) { Fragment = "Main" }.Uri, ModuleType.StdModule,
                parse.WithExcludedDirectives(TestDeadBranches.HoldingLine(parse, text, dead)))], Fallback, true)
            .Resolver.ResolveValue("S", ScopeKind.Global, Root).Symbol is BoundTypedSymbol { ResolvedType: RDCore.SDK.Model.Types.VBFixedStringType type } ? $"{type.Length}" : "none";

        Assert.AreEqual("7", LengthWithout("K = 11"));
        Assert.AreEqual("11", LengthWithout("K = 7"));
    }

    [TestMethod]
    public void OtherLibrariesOrAnotherResolver_AreAnotherComposition()
    {
        var cache = new WorkspaceCompositionCache();
        var main = Module("Main");

        cache.GetOrCompose(Root, [main], Fallback, true);
        cache.GetOrCompose(Root, [main], Fallback, true, libraries: []);
        cache.GetOrCompose(Root, [main], new IntrinsicSymbolResolver(), true);
        cache.GetOrCompose(Root, [main], Fallback, true, implicitScope: RDCore.SDK.Model.ImplicitDeclarationScope.Module);

        Assert.AreEqual(4, cache.Composed);
    }

    [TestMethod]
    public void TheSameParsesUnderAnotherProjectName_AreComposedForThatName()
    {
        var cache = new WorkspaceCompositionCache();
        var main = Module("Main");
        cache.GetOrCompose(Root, [main], Fallback, true, projectName: "Before");

        var renamed = cache.GetOrCompose(Root, [main], Fallback, true, projectName: "After");
        var again = cache.GetOrCompose(Root, [main], Fallback, true, projectName: "After");

        Assert.IsNotNull(renamed.Resolver.ResolveValue("After", ScopeKind.Global, Root).Symbol, "the new name is the project's");
        Assert.IsNull(renamed.Resolver.ResolveValue("Before", ScopeKind.Global, Root).Symbol, "and the old name is nothing's");
        Assert.AreSame(renamed.ScopeTree, again.ScopeTree, "the same name again is the kept composition");
    }

    [TestMethod]
    public void TheSameParsesWithOtherHostClasses_AreComposedForThoseHosts()
    {
        var cache = new WorkspaceCompositionCache();
        var (uri, _, parse) = Module("Sheet1");
        WorkspaceComposition Compose(DocClassType host) => cache.GetOrCompose(
            Root, [(uri, ModuleType.DocumentModule, parse)], Fallback, true,
            documentHosts: new Dictionary<string, DocClassType> { ["Sheet1"] = host });
        Compose(DocClassType.ExcelWorksheet);

        var rehosted = Compose(DocClassType.ExcelWorkbook);
        var again = Compose(DocClassType.ExcelWorkbook);

        var sheet = (VBClassModuleSymbol)rehosted.Resolver.ResolveType("Sheet1", ScopeKind.Global, Root).Symbol!;
        Assert.AreEqual(ModuleKinds.HostClassOf(DocClassType.ExcelWorkbook), sheet.HostClass, "the module is of the new host's class");
        Assert.AreSame(rehosted.ScopeTree, again.ScopeTree, "the same hosts again, said by another dictionary, are the kept composition");
    }

    [TestMethod]
    public void OnlyTheCompositionsUsedLast_AreKept()
    {
        var cache = new WorkspaceCompositionCache(capacity: 2);
        var (a, b, c) = (Module("A"), Module("B"), Module("C"));

        cache.GetOrCompose(Root, [a], Fallback, true);
        cache.GetOrCompose(Root, [b], Fallback, true);
        cache.GetOrCompose(Root, [a], Fallback, true);
        cache.GetOrCompose(Root, [c], Fallback, true);
        cache.GetOrCompose(Root, [a], Fallback, true);
        cache.GetOrCompose(Root, [b], Fallback, true);

        Assert.AreEqual(4, cache.Composed, "a, b, c, and b again: b was the one used least when c came");
    }

    private static WorkspaceComposition AsItIs(
        WorkspaceCompositionCache cache, (Uri, ModuleType, ModuleParseResult) module, Uri? root = null, string? projectName = null)
        => cache.GetOrComposeAsItIs(root ?? Root, [module], Fallback, true, projectName, RDCore.SDK.Model.ImplicitDeclarationScope.Procedure, null, null, null);

    [TestMethod]
    public void OfAProjectAsItIs_OnlyTheLastCompositionIsHeld_AndItIsNotMadeAgain()
    {
        var cache = new WorkspaceCompositionCache();
        var main = Module("Main");
        var last = AsItIs(cache, main);
        for (var edit = 1; edit < 5; edit++)
        {
            main = Module("Main", $"    x = {edit}\r\n");
            last = AsItIs(cache, main);
        }

        Assert.AreEqual(1, cache.Held);
        Assert.AreSame(last.ScopeTree, cache.GetOrCompose(Root, [main], Fallback, true).ScopeTree, "a request for the same modules finds it");
        Assert.AreEqual(5, cache.Composed);

        AsItIs(cache, Module("Main"));
        Assert.AreEqual(1, cache.Held, "a request that found it leaves it what it was");
    }

    [TestMethod]
    [DataRow("file://rdcore-other", null, DisplayName = "another root")]
    [DataRow("file://rdcore-test", "Tools", DisplayName = "another project name")]
    public void EachProjectAsItIs_KeepsItsOwnComposition(string otherRoot, string? otherName)
    {
        var cache = new WorkspaceCompositionCache();
        var root = new Uri(otherRoot);
        AsItIs(cache, Module("Main"));
        AsItIs(cache, Module("Main", root: root), root, otherName);
        var main = Module("Main");
        var other = Module("Main", root: root);
        AsItIs(cache, main);
        AsItIs(cache, other, root, otherName);

        Assert.AreEqual(2, cache.Held);
        AsItIs(cache, main);
        AsItIs(cache, other, root, otherName);
        Assert.AreEqual(4, cache.Composed, "both are still there");
    }

    [TestMethod]
    public void ARequestsComposition_KeepsItsPlace_WhenTheProjectAsItIsIsComposedAgain()
    {
        var cache = new WorkspaceCompositionCache(capacity: 2);
        var main = Module("Main");
        var typed = Module("Main", "    x = Ma\r\n");
        AsItIs(cache, main);
        cache.GetOrCompose(Root, [typed], Fallback, true);
        cache.GetOrCompose(Root, [main], Fallback, true);

        AsItIs(cache, Module("Main", "    x = 1\r\n"));
        cache.GetOrCompose(Root, [typed], Fallback, true);

        Assert.AreEqual(3, cache.Composed, "the last one of the project as it was made its place free: the request's was not pushed out");
        Assert.AreEqual(2, cache.Held);
    }

    [TestMethod]
    public void ACompositionARequestMade_IsTakenAsTheProjectAsItIs_AndNotMadeAgain()
    {
        var cache = new WorkspaceCompositionCache();
        AsItIs(cache, Module("Main"));
        var edited = Module("Main", "    x = 1\r\n");
        var requested = cache.GetOrCompose(Root, [edited], Fallback, true);

        var synced = AsItIs(cache, edited);

        Assert.AreSame(requested.ScopeTree, synced.ScopeTree);
        Assert.AreEqual(2, cache.Composed);
        Assert.AreEqual(1, cache.Held, "the one before the edit is let go");
        AsItIs(cache, Module("Main", "    x = 2\r\n"));
        Assert.AreEqual(1, cache.Held, "and this one in turn");
    }

    [TestMethod]
    public void WhatIsKeptWithAComposition_IsLetGoOfWithIt_AndKeepsItWhileItIsUsed()
    {
        var cache = new WorkspaceCompositionCache(capacity: 2);
        cache.KeepWith(AsItIs(cache, Module("Main")), "made");
        cache.GetOrCompose(Root, [Module("Main", "    x = Ma\r\n")], Fallback, true);

        Assert.AreEqual("made", cache.Find<string>(_ => true));
        cache.GetOrCompose(Root, [Module("Main", "    x = Mai\r\n")], Fallback, true);
        Assert.AreEqual("made", cache.Find<string>(_ => true), "its composition was used after the other one");

        AsItIs(cache, Module("Main", "    x = 1\r\n"));
        Assert.IsNull(cache.Find<string>(_ => true), "the project was composed again");
    }
}
