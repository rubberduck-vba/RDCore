using RDCore.LanguageServer.Services.Refactoring;
using RDCore.Parsing;
using RDCore.Runtime.LanguageCore.Refactoring;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Semantics.Refactoring;
using RDCore.Symbols;
using RDCore.Tests.Symbols;

namespace RDCore.Tests.Semantics.Refactoring;

/// <summary>
/// A name declared in each branch of an <c>#If</c> block whose live branch is known (<strong>MS-VBAL §3.4</strong>): a rename and a search for references
/// reach every declaration, whichever they start from, and a navigation leads to the live one.
/// </summary>
[TestClass]
public sealed class DeadBranchNavigationTests
{
    private static readonly Uri Root = new("file://rdcore-test");

    private const string EachConstant = "#If Win32 Then|Public Const K = 7|#Else|Public Const K = 11|#End If|Public Sub Show()|    Debug.Print K|End Sub";

    private const string EachMember = "Public Enum E|    A1 = 5|#If Win32 Then|    K = 7|#Else|    K = 11|#End If|    C1|End Enum|Public Sub Show()|    Debug.Print K, E.K|End Sub";

    private const string EachField = "Public Type T|#If Win32 Then|    K As Integer '7|#Else|    K As Long '11|#End If|End Type|Public Sub Show()|    Dim R As T|    R.K = 1|End Sub";

    private const string UsesName = "Public Sub Main()|    Dim n As Long|    n = K + 1|End Sub";

    private const string UsesMember = "Public Sub Main()|    Dim n As Long|    n = K + E.K|End Sub";

    private const string UsesField = "Public Sub Main()|    Dim R As T|    R.K = 2|End Sub";

    private static string Text(string name, string lines) => $"Attribute VB_Name = \"{name}\"\r\nOption Explicit\r\n{lines.Replace("|", "\r\n")}\r\n";

    private static Uri ModuleUri(string name) => new UriBuilder(Root) { Fragment = name }.Uri;

    // composed as the language server composes it once the host has said which branch is dead: the one that has the line.
    private static RenameContext Compose(string declaring, string dead, string program)
    {
        var parsed = new[] { (Name: "Consts", Source: Text("Consts", declaring)), (Name: "Program", Source: Text("Program", program)) }.Select(module =>
        {
            var parse = new ModuleParser().Parse(new Uri($"file:///c:/ws/{module.Name}.bas"), module.Source);
            Assert.IsTrue(parse.IsSuccess, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));
            return (Uri: ModuleUri(module.Name), Parse: parse.WithExcludedDirectives(TestDeadBranches.HoldingLine(parse, module.Source, dead)), module.Source);
        }).ToList();
        var composition = WorkspaceSymbolResolver.ComposeWithScopes(
            Root, [.. parsed.Select(module => (module.Uri, ModuleType.StdModule, module.Parse))], new IntrinsicSymbolResolver(), true);
        return new RenameContext(composition.Resolver, composition.ScopeTree,
            [.. parsed.Select(module => new RenameModule(module.Uri, module.Parse.SyntaxTree!, module.Source))]);
    }

    private static string[] LinesOf(RenameContext context, string module)
        => context.Modules.Single(candidate => candidate.Module.Fragment == "#" + module).Source.Split("\r\n");

    private static (Uri Module, SourcePosition Position) At(RenameContext context, string line)
    {
        var module = line.StartsWith("    n =", StringComparison.Ordinal) || line == "    R.K = 2" ? "Program" : "Consts";
        var lines = LinesOf(context, module);
        var index = Array.FindIndex(lines, each => each.Contains(line, StringComparison.Ordinal));
        Assert.IsTrue(index >= 0, line);
        return (ModuleUri(module), new SourcePosition(index, lines[index].LastIndexOf('K')));
    }

    private static string Renamed(RenameContext context, IEnumerable<RenameEdit> edits, string module)
    {
        var lines = LinesOf(context, module);
        foreach (var edit in edits.Where(edit => edit.Module.Fragment == "#" + module).OrderByDescending(edit => edit.Range.Start))
        {
            var line = edit.Range.Start.Line;
            lines[line] = lines[line][..edit.Range.Start.Character] + edit.NewText + lines[line][edit.Range.End.Character..];
        }

        return string.Join("\r\n", lines);
    }

    private static string[] Shown(RenameContext context, IEnumerable<SymbolSite> sites)
        => [.. sites.Select(site => $"{site.Module.Fragment}: {LinesOf(context, site.Module.Fragment.TrimStart('#'))[site.SelectionRange.Start.Line].Trim()}")];

    // what is declared, where it is used, and the line of each branch, the live one first and then second.
    private static IEnumerable<object[]> Cases()
    {
        foreach (var (what, declaring, program, first, second, use) in new[]
        {
            ("a constant", EachConstant, UsesName, "Public Const K = 7", "Public Const K = 11", "    n = K + 1"),
            ("a member of an Enum", EachMember, UsesMember, "    K = 7", "    K = 11", "    n = K + E.K"),
            ("a field of a Type", EachField, UsesField, "    K As Integer '7", "    K As Long '11", "    R.K = 2"),
        })
        {
            yield return [$"{what}, the live branch first", declaring, program, first, second, use];
            yield return [$"{what}, the live branch second", declaring, program, second, first, use];
        }
    }

    public static string NameOf(System.Reflection.MethodInfo method, object[] data) => $"{method.Name}: {data[0]}";

    [TestMethod]
    [DynamicData(nameof(Cases), DynamicDataDisplayName = nameof(NameOf))]
    public void ARename_ReachesEachDeclarationAndEachUse_WhereverItStarts(string what, string declaring, string program, string live, string dead, string use)
    {
        var context = Compose(declaring, dead, program);
        foreach (var from in new[] { live, dead, use })
        {
            var (module, position) = At(context, from);
            var target = SymbolRename.Prepare(context, module, position).Target;
            Assert.IsNotNull(target, $"{what}, from '{from}'");
            var plan = SymbolRename.Plan(context, target, "Size");

            Assert.IsTrue(plan.IsValid, plan.Refusal?.ToMessage());
            Assert.AreEqual(Text("Consts", declaring).Replace("K", "Size"), Renamed(context, plan.Edits, "Consts"), $"{what}, from '{from}'");
            Assert.AreEqual(Text("Program", program).Replace("K", "Size"), Renamed(context, plan.Edits, "Program"), $"{what}, from '{from}'");
        }
    }

    [TestMethod]
    [DynamicData(nameof(Cases), DynamicDataDisplayName = nameof(NameOf))]
    public void ASearchForReferences_FindsEachDeclarationAndEachUse_WhereverItStarts(string what, string declaring, string program, string live, string dead, string use)
    {
        var context = Compose(declaring, dead, program);
        var written = new[] { "Consts", "Program" }.SelectMany(module => LinesOf(context, module)
            .SelectMany(line => line.Where(character => character == 'K').Select(_ => $"#{module}: {line.Trim()}"))).ToArray();
        foreach (var from in new[] { live, dead, use })
        {
            var (module, position) = At(context, from);

            CollectionAssert.AreEquivalent(written, Shown(context, SymbolNavigation.ReferencesAt(context, module, position)!.Sites), $"{what}, from '{from}'");
        }
    }

    [TestMethod]
    [DynamicData(nameof(Cases), DynamicDataDisplayName = nameof(NameOf))]
    public void ANavigationToTheDefinition_LeadsToTheLiveOne_AndFromTheDeadOneToItself(string what, string declaring, string program, string live, string dead, string use)
    {
        var context = Compose(declaring, dead, program);
        foreach (var (from, to) in new[] { (use, live), (live, live), (dead, dead) })
        {
            var (module, position) = At(context, from);

            CollectionAssert.AreEqual(new[] { $"#Consts: {to.Trim()}" }, Shown(context, SymbolNavigation.DefinitionsAt(context, module, position)!.Sites), $"{what}, from '{from}'");
        }
    }
}
