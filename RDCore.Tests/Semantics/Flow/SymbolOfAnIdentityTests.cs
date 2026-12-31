using RDCore.Parsing;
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
/// The symbol an identity is of, as the scopes of a workspace composed from source and libraries find it: every symbol they declare, whatever is in its name and
/// whatever its address has after it.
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
            "Public Enum Shade", "    Light", "    [Very Dark]", "    [1.5 mm]", "End Enum",
            "Private Type Point", "    X As Long", "End Type",
            "Private mItem As Long",
            "Public Property Get Item(ByVal Index As Long) As Long", "End Property",
            "Public Property Let Item(ByVal Index As Long, ByVal Value As Long)", "End Property",
            "Public Property Set Item(ByVal Index As Long, ByVal Value As Object)", "End Property",
            "Public Property Get Moved() As Long", "End Property",
            "Public Sub Run(ByVal Index As Long)", "    Dim [My Field] As Long", "    Dim [2.5 mm] As Long", "    Const LIMIT = 2", "End Sub"));

        // what each scope of the tree declares: the global one and the project's, the module's, and those of its procedures.
        var module = scopes.ScopeFor(ModuleUri("Board"));
        var declared = module.SelfAndAncestors()
            .Concat(module.Declarations.Select(member => scopes.ScopeFor(member.Uri)))
            .Distinct().SelectMany(scope => scope.Declarations).ToList();

        CollectionAssert.IsSubsetOf(
            new[] { "Moved", "Shade", "Light", "Point", "mItem", "Item", "Index", "Value", "X", "LIMIT", "Board", "1.5 mm", "2.5 mm" },
            declared.Select(symbol => symbol.Name).ToList());
        Assert.AreEqual(string.Empty, string.Join("; ", declared
            .Where(symbol => scopes.SymbolOf(symbol.SemanticId)?.SemanticId != symbol.SemanticId).Select(symbol => symbol.Uri)));
    }
}
