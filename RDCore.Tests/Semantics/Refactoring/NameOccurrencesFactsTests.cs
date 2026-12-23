using RDCore.Parsing;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Platform;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Symbols;
using RDCore.Tests.Runtime.Libraries;
using RDCore.Runtime.LanguageCore.Refactoring;
using RDCore.Runtime.LanguageCore.Static.Abstract;

namespace RDCore.Tests.Semantics.Refactoring;

/// <summary>
/// What the static pass finds of a module is found once for a composed workspace, whatever names are searched for, and never answers for anything other than
/// what it was found of.
/// </summary>
[TestClass]
public sealed class NameOccurrencesFactsTests
{
    private static readonly Uri Root = new("file://rdcore-test");
    private static readonly Uri Main = new UriBuilder(Root) { Fragment = "Main" }.Uri;

    // a cap on a hang, not a budget: each wait is on the event itself.
    private static readonly TimeSpan HangGuard = TimeSpan.FromMinutes(5);

    private const string Source = "Attribute VB_Name = \"Main\"\r\nOption Explicit\r\nPublic Total As Long\r\nPublic Count As Long\r\nPublic Price As Long\r\n"
        + "Public Sub Run()\r\n    Total = Count + 1\r\nEnd Sub\r\n";

    // counts what the static pass asks it. The first value it is asked for goes through onFirst.
    private sealed class CountingResolver(ISymbolResolver resolver, Action? onFirst = null) : ISymbolResolver
    {
        private int _values;

        public int Values => Volatile.Read(ref _values);

        public SymbolResolutionResult ResolveValue(string name, ScopeKind scope, Uri handle)
        {
            if (Interlocked.Increment(ref _values) == 1)
            {
                onFirst?.Invoke();
            }

            return resolver.ResolveValue(name, scope, handle);
        }

        public SymbolResolutionResult ResolveType(string name, ScopeKind scope, Uri handle) => resolver.ResolveType(name, scope, handle);
        public SymbolResolutionResult ResolveQualifier(string name, ScopeKind scope, Uri handle) => resolver.ResolveQualifier(name, scope, handle);
        public SymbolResolutionResult ResolveProjectType(VBProjectSymbol project, string name) => resolver.ResolveProjectType(project, name);
        public SymbolResolutionResult ResolveProjectType(VBProjectSymbol project, string name, Uri handle) => resolver.ResolveProjectType(project, name, handle);
        public SymbolResolutionResult ResolveConditionalConstant(string name, ScopeKind scope, Uri handle) => resolver.ResolveConditionalConstant(name, scope, handle);
        public SymbolResolutionResult ResolveMember(Symbol owner, string name, Uri handle) => resolver.ResolveMember(owner, name, handle);
    }

    private static ModuleNode Parsed(string source)
    {
        var parse = new ModuleParser().Parse(new Uri("file:///c:/ws/Main.bas"), source);
        Assert.IsTrue(parse.IsSuccess, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));
        return parse.SyntaxTree!;
    }

    private static (RenameContext Context, CountingResolver Resolver) Compose(Action? onFirst = null)
    {
        var parse = new ModuleParser().Parse(new Uri("file:///c:/ws/Main.bas"), Source);
        Assert.IsTrue(parse.IsSuccess, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));
        var composition = WorkspaceSymbolResolver.ComposeWithScopes(Root, [(Main, ModuleType.StdModule, parse)], new IntrinsicSymbolResolver(), true);
        var resolver = new CountingResolver(composition.Resolver, onFirst);
        return (new RenameContext(resolver, composition.ScopeTree, [new RenameModule(Main, parse.SyntaxTree!, Source)], new StaticEnvironment(true))
        {
            Language = SupportedLanguages.RDVBA,
        }, resolver);
    }

    // the same workspace, as another request makes it: the tree, the resolver and the syntax are the same objects, and the rest is made again.
    private static RenameContext AskedAgain(RenameContext context) => context with
    {
        Modules = [.. context.Modules.Select(module => new RenameModule(module.Module, module.Syntax, module.Source, module.Designer))],
        Environment = new StaticEnvironment(true),
    };

    // the declaration of the name and its one use in Run, both bound to the field.
    private static void AssertDeclaredAndRead(NameOccurrences found, int line)
    {
        Assert.IsEmpty(found.Unknown);
        Assert.HasCount(2, found.Occurrences);
        Assert.IsNotNull(found.Occurrences[0].Binding);
        Assert.AreEqual(found.Occurrences[0].Binding, found.Occurrences[1].Binding);
        Assert.AreEqual(line, found.Occurrences[1].Range.Start.Line);
    }

    [TestMethod]
    public void ASearchForAnotherName_InTheNextRequest_DoesNotAnalyzeTheModuleAgain()
    {
        var (context, resolver) = Compose();
        _ = NameOccurrences.Find(context, "Total", context.Modules);
        var analyzed = resolver.Values;
        Assert.IsGreaterThan(0, analyzed, "the first search analyzes the module");

        var next = AskedAgain(context);
        var found = NameOccurrences.Find(next, "Count", next.Modules);

        AssertDeclaredAndRead(found, line: 6);
        Assert.AreEqual(analyzed, resolver.Values);
    }

    // a hover asks with the descriptions of the libraries, whose answers can change: it is analyzed for itself.
    [TestMethod]
    public void ASearchWithALibrarySource_IsAnalyzedForItself_AndLeavesTheFactsOfTheOthers()
    {
        var (context, resolver) = Compose();
        _ = NameOccurrences.Find(context, "Total", context.Modules);
        var hover = context with { Environment = new StaticEnvironment(true) { Libraries = new InMemoryLibrarySource() } };
        _ = NameOccurrences.Find(hover, "Total", hover.Modules);
        var once = resolver.Values;

        _ = NameOccurrences.Find(hover, "Total", hover.Modules);
        var twice = resolver.Values;
        _ = NameOccurrences.Find(context, "Count", context.Modules);

        Assert.IsGreaterThan(once, twice, "each search with a library source analyzes the module");
        Assert.AreEqual(twice, resolver.Values, "the search without one does not");
    }

    // the two trees have a name at the same place, whose nodes have the same identity.
    [TestMethod]
    public void AnotherSyntaxOfTheModule_WithTheSameScopes_IsBoundAsItIsWritten()
    {
        var (context, _) = Compose();
        AssertDeclaredAndRead(NameOccurrences.Find(context, "Count", context.Modules), line: 6);
        var text = Source.Replace("Total = Count + 1", "Total = Price + 1", StringComparison.Ordinal);
        var edited = context with { Modules = [new RenameModule(Main, Parsed(text), text)] };

        AssertDeclaredAndRead(NameOccurrences.Find(edited, "Price", edited.Modules), line: 6);
    }

    [TestMethod]
    [DataRow("resolver")]
    [DataRow("designer")]
    [DataRow("environment")]
    [DataRow("language")]
    public void AModuleAskedAboutWithAnother_IsAnalyzedAgain(string changed)
    {
        var (context, _) = Compose();
        _ = NameOccurrences.Find(context, "Count", context.Modules);
        var designer = new FormDescriptor("Main", FormDesignerKind.VisualBasic6, new FormControlClass("VB", "Form"), new Dictionary<string, string>(), []);
        var asked = changed switch
        {
            "resolver" => context with { Resolver = new CountingResolver(context.Resolver) },
            "designer" => context with { Modules = [context.Modules[0] with { Designer = designer }] },
            "environment" => context with { Environment = new StaticEnvironment(false) },
            "language" => context with { Language = SupportedLanguages.VB6 },
            _ => throw new ArgumentOutOfRangeException(nameof(changed)),
        };
        var resolver = (CountingResolver)asked.Resolver;
        var before = resolver.Values;

        _ = NameOccurrences.Find(asked, "Count", asked.Modules);

        Assert.IsGreaterThan(before, resolver.Values);
    }

    // the modules of a search, which says that it is about to analyze them.
    private static IEnumerable<RenameModule> Announced(RenameContext context, ManualResetEventSlim arrived)
    {
        arrived.Set();
        foreach (var module in context.Modules)
        {
            yield return module;
        }
    }

    [TestMethod]
    public async Task ASearchThatArrivesDuringThePassOfAnother_TakesItsFacts()
    {
        var (alone, counted) = Compose();
        _ = NameOccurrences.Find(alone, "Count", alone.Modules);

        using var started = new ManualResetEventSlim();
        using var arrived = new ManualResetEventSlim();
        var (context, resolver) = Compose(() =>
        {
            started.Set();
            Assert.IsTrue(arrived.Wait(HangGuard));
        });
        var first = LargeStackThread.RunAsync(() => NameOccurrences.Find(context, "Total", context.Modules), "first search");
        Assert.IsTrue(started.Wait(HangGuard));
        var second = LargeStackThread.RunAsync(() => NameOccurrences.Find(context, "Count", Announced(context, arrived)), "second search");

        _ = await first;
        AssertDeclaredAndRead(await second, line: 6);
        Assert.AreEqual(counted.Values, resolver.Values, "one pass for the two");
    }

    [TestMethod]
    public async Task ASearchThatArrivesDuringAPassThatIsCancelled_IsAnswered()
    {
        using var started = new ManualResetEventSlim();
        using var arrived = new ManualResetEventSlim();
        var (context, _) = Compose(() =>
        {
            started.Set();
            Assert.IsTrue(arrived.Wait(HangGuard));
            throw new OperationCanceledException();
        });
        var first = LargeStackThread.RunAsync(() => NameOccurrences.Find(context, "Total", context.Modules), "first search");
        Assert.IsTrue(started.Wait(HangGuard));
        var second = LargeStackThread.RunAsync(() => NameOccurrences.Find(context, "Count", Announced(context, arrived)), "second search");

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => first);
        AssertDeclaredAndRead(await second, line: 6);
    }
}
