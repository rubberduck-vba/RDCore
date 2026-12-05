using RDCore.SDK.Model.AST;
using RDCore.LanguageServer.Services.Refactoring;
using RDCore.LanguageServer.Symbols;
using RDCore.Parsing;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Semantics.Refactoring;
using RDCore.Symbols;
using RDCore.Tests.Parser;
using RDCore.Runtime.LanguageCore.Refactoring;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Tests.Semantics.Refactoring;

/// <summary>
/// A procedure whose header is written once in each branch of a <c>#If</c> block has the other headers as its alternatives (<see cref="MemberDeclarationNode.HeaderAlternatives"/>): an
/// expression nested past the limit in a parameter default of one of them is the syntax error <c>VBC00060</c> as in any header (<strong>RD-VBAL §2.6.1</strong>), and the module's
/// names are renamed and found with no tree deeper than the limit.
/// </summary>
[TestClass]
[TestCategory("RD-VBAL 2.6.1 Syntax Errors")]
public sealed class DeepHeaderAlternativeTests
{
    private static readonly Uri Root = new("file://rdcore-test");
    private static readonly Uri Main = new UriBuilder(Root) { Fragment = "Main" }.Uri;

    private static string[] Lines(string defaultOfTheAlternative) =>
    [
        "Attribute VB_Name = \"Main\"",
        "#If VBA7 Then",
        "Public Sub Work(Optional ByVal a As Variant = 1)",
        "#Else",
        $"Public Sub Work(Optional ByVal a As Variant = {defaultOfTheAlternative})",
        "#End If",
        "End Sub",
        "Public Sub Run()",
        "    Work",
        "End Sub",
    ];

    private static readonly SourcePosition Called = new(8, 5);

    private static string Parenthesized(int depth) => new string('(', depth) + "1" + new string(')', depth);

    private static (ModuleParseResult Parse, RenameContext Context) Workspace(string defaultOfTheAlternative)
    {
        var source = string.Join("\r\n", Lines(defaultOfTheAlternative)) + "\r\n";
        var parse = new ModuleParser().Parse(new Uri("file:///c:/ws/Main.bas"), source);
        var composition = WorkspaceSymbolResolver.ComposeWithScopes(Root, [(Main, ModuleType.StdModule, parse)], new IntrinsicSymbolResolver(), true);
        return (parse, new RenameContext(composition.Resolver, composition.ScopeTree, [new RenameModule(Main, parse.SyntaxTree!, source)]));
    }

    [TestMethod]
    public void AnExpressionPastTheLimit_InTheDefaultOfAnAlternativeHeader_IsExpressionNestedTooDeeply()
    {
        var (parse, _) = Workspace(Parenthesized(ModuleParser.MaxExpressionNesting + 1));

        var error = Assert.ContainsSingle(parse.SyntaxErrors, string.Join("; ", parse.SyntaxErrors.Select(e => $"{e.ErrorId} {e.Verbose}")));
        Assert.AreEqual(VBCompileErrorId.ExpressionNestedTooDeeply, (VBCompileErrorId)error.ErrorId);
        Assert.AreEqual(4, error.Location.Range.Start.Line, "in the alternative header");
    }

    [TestMethod]
    public void AProcedureWhoseAlternativeHeaderIsPastTheLimit_IsRenamedAndFoundOnASmallStack()
    {
        var (parse, context) = Workspace(Parenthesized(ModuleParser.MaxExpressionNesting + 1));
        Assert.IsTrue(parse.SyntaxErrors.Any(error => error.ErrorId == (int)VBCompileErrorId.ExpressionNestedTooDeeply), "the module is past the limit");

        RenamePreparation? preparation = null;
        int? lines = null;
        var thrown = SmallStack.Run(() =>
        {
            preparation = SymbolRename.Prepare(context, Main, Called);
            lines = SymbolNavigation.ReferencesAt(context, Main, Called)?.Sites.Select(site => site.Range.Start.Line).Distinct().Count();
        });

        Assert.IsNull(thrown, thrown?.ToString());
        Assert.IsNotNull(preparation?.Target, preparation?.Refusal?.ToMessage(culture: System.Globalization.CultureInfo.InvariantCulture));
        Assert.IsTrue(SymbolRename.Plan(context, preparation.Target, "Job").IsValid);
        Assert.AreEqual(3, lines, "its two headers, and the call");
    }
}
