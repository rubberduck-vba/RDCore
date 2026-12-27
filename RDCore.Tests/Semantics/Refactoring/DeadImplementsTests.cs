using RDCore.LanguageServer.Services.Refactoring;
using RDCore.Parsing;
using RDCore.Runtime.LanguageCore.Refactoring;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Semantics.Refactoring;
using RDCore.Symbols;
using RDCore.Tests.Cli;
using RDCore.Tests.Symbols;

namespace RDCore.Tests.Semantics.Refactoring;

/// <summary>
/// A class that implements an interface only in a branch of an <c>#If</c> block that is not live (<strong>MS-VBAL §3.4</strong>): the program implements no
/// such interface, but what binds, navigates and edits the code as it is written still reads the directive, alone or beside a live one.
/// </summary>
[TestClass]
public sealed class DeadImplementsTests
{
    private static readonly Uri Root = new("file://rdcore-test");

    private static readonly string Hook = ModuleWorkspace.ClassModule("IHook", "Public Sub Run(ByVal n As Long)", "End Sub");

    private static readonly string Sized = ModuleWorkspace.ClassModule("ISized", "Public Sub Size()", "End Sub");

    private static string Orders(bool besideLive) => ModuleWorkspace.ClassModule("Orders",
        [.. besideLive ? new[] { "Implements ISized" } : [], "#If DEBUGMODE Then", "Implements IHook", "#End If", "#If DEBUGMODE Then",
            "Private Sub IHook_Run(ByVal n As Long)", "End Sub", "#End If", .. besideLive ? new[] { "Private Sub ISized_Size()", "End Sub" } : []]);

    // composed as the language server composes it: the directives of the dead branch are marked.
    private static RenameContext Compose(bool besideLive)
    {
        var parsed = new[] { ("IHook", Hook), ("ISized", Sized), ("Orders", Orders(besideLive)) }.Select(module =>
        {
            var parse = new ModuleParser().Parse(new Uri($"file:///c:/ws/{module.Item1}.cls"), module.Item2);
            Assert.IsTrue(parse.IsSuccess, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));
            if (module.Item1 == "Orders")
            {
                parse = parse.WithExcludedDirectives(TestDeadBranches.HoldingLine(parse, module.Item2, "Implements IHook"));
            }

            return (Uri: ModuleUri(module.Item1), Parse: parse, Source: module.Item2);
        }).ToList();
        var composition = WorkspaceSymbolResolver.ComposeWithScopes(Root, [.. parsed.Select(module => (module.Uri, ModuleType.ClassModule, module.Parse))],
            new IntrinsicSymbolResolver(), true);
        return new RenameContext(composition.Resolver, composition.ScopeTree,
            [.. parsed.Select(module => new RenameModule(module.Uri, module.Parse.SyntaxTree!, module.Source, module.Parse.Designer))]);
    }

    private static Uri ModuleUri(string name) => new UriBuilder(Root) { Fragment = name }.Uri;

    private static string[] LinesOf(RenameContext context, string module)
        => context.Modules.Single(candidate => SymbolUri.ModuleNameOf(candidate.Module) == module).Source.Split("\r\n");

    private static SourcePosition At(RenameContext context, string module, string line, string text)
    {
        var lines = LinesOf(context, module);
        var index = Array.FindIndex(lines, each => each.Contains(line, StringComparison.Ordinal));
        return new SourcePosition(index, lines[index].IndexOf(text, StringComparison.Ordinal) + 1);
    }

    private static string Edited(RenameContext context, IEnumerable<RenameEdit> edits)
    {
        var lines = LinesOf(context, "Orders");
        foreach (var edit in edits.Where(edit => SymbolUri.ModuleNameOf(edit.Module) == "Orders").OrderByDescending(edit => edit.Range.Start))
        {
            lines[edit.Range.Start.Line] = lines[edit.Range.Start.Line][..edit.Range.Start.Character] + edit.NewText + lines[edit.Range.End.Line][edit.Range.End.Character..];
        }

        return string.Join('\n', lines);
    }

    [TestMethod]
    [DataRow(false, "IHook", "Implements IHook", "IHook", "IRunner", "IRunner_Run(", DisplayName = "the interface")]
    [DataRow(true, "IHook", "Implements IHook", "IHook", "IRunner", "IRunner_Run(", DisplayName = "the interface, beside a live one")]
    [DataRow(false, "IHook", "Public Sub Run", "Run", "Go", "IHook_Go(", DisplayName = "its member")]
    [DataRow(true, "IHook", "Public Sub Run", "Run", "Go", "IHook_Go(", DisplayName = "its member, beside a live one")]
    [DataRow(true, "ISized", "Public Sub Size", "Size", "Length", "ISized_Length(", DisplayName = "a member of the live one")]
    public void ARename_RenamesTheImplementingProcedures(bool besideLive, string interfaceName, string line, string text, string newName, string expected)
    {
        var context = Compose(besideLive);
        var module = line.StartsWith("Implements", StringComparison.Ordinal) ? "Orders" : interfaceName;

        var target = SymbolRename.Prepare(context, ModuleUri(module), At(context, module, line, text)).Target!;
        var plan = SymbolRename.Plan(context, target, newName);

        Assert.IsTrue(plan.IsValid, plan.Refusal?.ToMessage());
        Assert.Contains(expected, Edited(context, plan.Edits));
    }

    [TestMethod]
    [DataRow(false, DisplayName = "alone")]
    [DataRow(true, DisplayName = "beside a live one")]
    public void RemovingAParameterOfTheInterfaceMember_RemovesItFromTheImplementingProcedure(bool besideLive)
    {
        var context = Compose(besideLive);

        var target = ParameterRemoval.Prepare(context, ModuleUri("IHook"), At(context, "IHook", "Public Sub Run", "n As")).Target!;
        var plan = ParameterRemoval.Plan(context, target);

        Assert.IsTrue(plan.IsValid, plan.Refusal?.ToMessage());
        Assert.Contains("Private Sub IHook_Run()", Edited(context, plan.Edits));
    }

    [TestMethod]
    [DataRow(false, DisplayName = "alone")]
    [DataRow(true, DisplayName = "beside a live one")]
    public void TheInterface_IsNavigatedTo_AsASupertype_AndItsImplementationIsTheDirective(bool besideLive)
    {
        var context = Compose(besideLive);
        var hook = SymbolHierarchy.PrepareTypes(context, ModuleUri("Orders"), At(context, "Orders", "Implements IHook", "IHook"))!;

        var orders = SymbolHierarchy.Subtypes(context, hook).Single();
        Assert.AreEqual("Orders", orders.Symbol.Name);
        CollectionAssert.Contains(SymbolHierarchy.Supertypes(context, orders).Select(item => item.Symbol.Name).ToArray(), "IHook");
        var implementations = SymbolNavigation.ImplementationsAt(context, ModuleUri("Orders"), At(context, "Orders", "Implements IHook", "IHook"))!;
        Assert.AreEqual(Array.IndexOf(LinesOf(context, "Orders"), "Implements IHook"), implementations.Sites.Single().Range.Start.Line);
    }

    [TestMethod]
    public void TheLenses_SayWhatTheProcedureImplements_AndHowManyImplementTheMember()
    {
        var context = Compose(besideLive: false);
        RenameModule Module(string name) => context.Modules.Single(candidate => SymbolUri.ModuleNameOf(candidate.Module) == name);

        var implements = SymbolLenses.In(context, Module("Orders")).Single(lens => lens.Kind == SymbolLensKind.Implements);
        var implementations = SymbolLenses.In(context, Module("IHook")).Count(lens => lens.Kind == SymbolLensKind.Implementations);

        Assert.AreEqual("IHook", implements.Implemented!.Interface);
        Assert.AreEqual(1, implementations);
    }
}
