using RDCore.Parsing;
using RDCore.Runtime.LanguageCore.Flow;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Runtime.StdLib;
using RDCore.Symbols;
using RDCore.Tests.Runtime.Libraries;

namespace RDCore.Tests.Semantics.Flow;

/// <summary>
/// The symbol an identity is of, found by the name its address ends with: every symbol the scopes of a workspace declare, whatever its address has after the
/// name, and without a look at what else the workspace declares.
/// </summary>
[TestClass]
public sealed class SymbolOfAnIdentityTests
{
    private static readonly Uri Root = new("file://rdcore-test");

    private static Uri ModuleUri(string name) => new UriBuilder(Root) { Fragment = name }.Uri;

    private static (Uri Uri, ModuleType ModuleType, ModuleParseResult Parse) Class(string name, params string[] lines)
    {
        var parse = new ModuleParser().Parse(new Uri($"file:///c:/ws/{name}.cls"), string.Join("\r\n", [$"Attribute VB_Name = \"{name}\"", .. lines]) + "\r\n");
        Assert.IsTrue(parse.IsSuccess, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));
        return (ModuleUri(name), ModuleType.ClassModule, parse);
    }

    private static ScopeTree ScopesOf(IReadOnlyList<Symbol>? libraries, params (Uri, ModuleType, ModuleParseResult)[] modules)
        => WorkspaceSymbolResolver.ComposeWithScopes(Root, modules, new IntrinsicSymbolResolver(), true, libraries: libraries).ScopeTree;

    [TestMethod]
    public void EachSymbolTheScopesDeclare_IsFoundByItsIdentity()
    {
        var libraries = new LibrarySymbolProvider(Root, ReferencedLibraries.Load(new InMemoryLibrarySource(), [], [StandardLibrary.LibraryName]), true)
            .ProvideSymbols().ToList();
        var scopes = ScopesOf(libraries, Class("Board",
            "Public Event Moved(ByVal X As Long)",
            "Public Enum Shade", "    Light", "    [Very Dark]", "End Enum",
            "Private Type Point", "    X As Long", "End Type",
            "Private mItem As Long",
            "Public Property Get Item(ByVal Index As Long) As Long", "End Property",
            "Public Property Let Item(ByVal Index As Long, ByVal Value As Long)", "End Property",
            "Public Property Set Item(ByVal Index As Long, ByVal Value As Object)", "End Property",
            "Public Property Get Moved() As Long", "End Property",
            "Public Sub Run(ByVal Index As Long)", "    Dim [My Field] As Long", "    Const LIMIT = 2", "End Sub"));

        // what each scope of the tree declares: the global one and the project's, the module's, and those of its procedures.
        var module = scopes.ScopeFor(ModuleUri("Board"));
        var declared = module.SelfAndAncestors()
            .Concat(module.Declarations.Select(member => scopes.ScopeFor(member.Uri)))
            .Distinct().SelectMany(scope => scope.Declarations).ToList();

        CollectionAssert.IsSubsetOf(
            new[] { "Moved", "Shade", "Light", "Point", "mItem", "Item", "Index", "Value", "X", "LIMIT", "Board" },
            declared.Select(symbol => symbol.Name).ToList());
        Assert.AreEqual(string.Empty, string.Join("; ", declared
            .Where(symbol => FlowSymbols.SymbolOf(scopes, symbol.SemanticId)?.SemanticId != symbol.SemanticId).Select(symbol => symbol.Uri)));
    }

    // Item]Let is the address of a Property Let, which this class does not have: the Property Get of the same name is not it.
    [TestMethod]
    public void AnAddressNoScopeDeclares_IsNoSymbol()
    {
        var scopes = ScopesOf(null, Class("Board", "Public Property Get Item() As Long", "End Property"));

        Assert.IsNull(FlowSymbols.SymbolOf(scopes, new SemanticId(ModuleUri("Board.Missing"))));
        Assert.IsNull(FlowSymbols.SymbolOf(scopes, new SemanticId(ModuleUri("Board.Item]Let"))));
    }

    [TestMethod]
    public void TheSymbolsLookedAt_AreThoseOfTheName_AndNotAllTheProjectDeclares()
    {
        var scopes = ScopesOf(null, [.. Enumerable.Range(0, 50).Select(index => Class($"Item{index}", "Public Sub Run()", "End Sub"))]);

        Assert.AreEqual("Item7", string.Join(", ", FlowSymbols.NamedAs(scopes, new SemanticId(ModuleUri("Item7"))).Select(symbol => symbol.Name).Distinct()));
        Assert.AreEqual(ModuleUri("Item7.Run").AbsoluteUri,
            string.Join(", ", FlowSymbols.NamedAs(scopes, new SemanticId(ModuleUri("Item7.Run"))).Select(symbol => symbol.Uri.AbsoluteUri)));
    }
}
