using RDCore.Runtime.LanguageCore.Services;
using RDCore.Runtime.LanguageCore.Symbols;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;

namespace RDCore.Tests.Symbols;

/// <summary>
/// <strong>MS-VBAL §5.2.4.2</strong>: the name an <c>Implements</c> directive gives is a <c>defined-type-expression</c>, which a qualified name binds to the
/// type of the project it is qualified with, as <c>As Lib.IFoo</c> does.
/// </summary>
[TestClass]
public sealed class ImplementedInterfaceResolutionTests
{
    private static readonly Uri WorkspaceRoot = new("file:///c:/rdcore-implemented-interfaces/ws/");
    private static readonly Uri LibraryRoot = new("file:///c:/rdcore-implemented-interfaces/lib/");

    private static VBClassModuleSymbol WorkspaceClass(string name, params string[] implemented)
        => new(WorkspaceRoot, WorkspaceRoot, name) { ImplementedInterfaceNames = [.. implemented] };

    private static VBClassModuleSymbol LibraryClass(string name)
        => (VBClassModuleSymbol)new VBClassModuleSymbol(LibraryRoot, LibraryRoot, name).With(SymbolProperties.Library, "Lib");

    // the names a type is bound from, as the session's composition has them: the workspace's project, and the project of the library.
    private static IReadOnlyDictionary<string, VBClassModuleSymbol> Resolve(params VBClassModuleSymbol[] classModules)
        => ImplementedInterfaceResolution.Resolve(classModules, new ScopeTreeSymbolResolver(ProjectVisibility.ScopeTreeOf(
        [
            new VBProjectSymbol(WorkspaceRoot, "Ws"), .. classModules,
            new VBProjectSymbol(LibraryRoot, "Lib").With(SymbolProperties.Library, "Lib"),
        ])));

    [TestMethod]
    public void AQualifiedName_BindsTheClassOfTheLibraryItNames_EvenWhenTheWorkspaceHasOneOfTheSameName()
    {
        var workspaceInterface = WorkspaceClass("IFoo");
        var libraryInterface = LibraryClass("IFoo");
        var implementing = WorkspaceClass("Class1", "Lib.IFoo");

        var resolved = Resolve(workspaceInterface, libraryInterface, implementing);

        var bound = NamedIFoo(resolved[implementing.Uri.AbsoluteUri]);
        Assert.AreEqual(libraryInterface.Uri.AbsoluteUri, bound.Uri.AbsoluteUri);
        Assert.AreEqual("Lib", bound.GetProperty(SymbolProperties.Library));
    }

    // the interfaces of a class also have the one every class implements, which is not what is under test.
    private static VBClassModuleSymbol NamedIFoo(VBClassModuleSymbol classModule)
        => classModule.ImplementedInterfaces.Single(implemented => implemented.Name == "IFoo");

    [TestMethod]
    public void ABareName_BindsTheWorkspaceClass()
    {
        var workspaceInterface = WorkspaceClass("IFoo");
        var libraryInterface = LibraryClass("IFoo");
        var implementing = WorkspaceClass("Class1", "IFoo");

        var resolved = Resolve(workspaceInterface, libraryInterface, implementing);

        Assert.AreEqual(workspaceInterface.Uri.AbsoluteUri, NamedIFoo(resolved[implementing.Uri.AbsoluteUri]).Uri.AbsoluteUri);
    }
}
