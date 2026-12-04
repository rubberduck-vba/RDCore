using RDCore.Parsing;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.Runtime.LanguageCore.Symbols;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Semantics;
using RDCore.Symbols;

namespace RDCore.Tests.Semantics.Static;

/// <summary>
/// <strong>MS-VBAL §5.2.4.2</strong>, §5.6.4, §4.1: the name an <c>Implements</c> directive gives is bound from the project of the class that has it, the same
/// way wherever it is bound: the interfaces the class holds, and the declarations that implement their members. A class of a referenced source project
/// implements the interface of its own project, which the project does not expose, whatever class the session has of the same name; a qualified name is
/// the class of the project it names.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.2.4.2 Implements Directive")]
public sealed class ImplementsReferencedProjectTests
{
    private static readonly Uri LibRoot = new("file:///c:/rdcore-implements-referenced/Lib/");
    private static readonly Uri SessionRoot = new("file:///c:/rdcore-implements-referenced/Session/");

    private static (Uri, ModuleType, ModuleParseResult) Class(Uri root, string name, params string[] lines)
        => (SymbolUri.Member(root, name), ModuleType.ClassModule, new ModuleParser().Parse(
            new Uri($"file:///c:/rdcore-implements-referenced/{name}.cls"), $"Attribute VB_Name = \"{name}\"\r\n{string.Join("\r\n", lines)}\r\n"));

    private static (Uri, ModuleType, ModuleParseResult) Interface(Uri root, bool exposed)
        => Class(root, "IFoo", $"Attribute VB_Exposed = {exposed}", "Public Sub Run()", "End Sub");

    private static (Uri, ModuleType, ModuleParseResult) Implementer(Uri root, string name, string implemented, bool exposed)
        => Class(root, name, $"Attribute VB_Exposed = {exposed}", $"Implements {implemented}", "Private Sub IFoo_Run()", "End Sub");

    // the session's own project references Lib, whose classes the session defines as the environment host does: every one, exposed or not, tagged with the
    // project's name.
    private static (IReadOnlyList<VBClassModuleSymbol> Classes, ISymbolResolver Resolver) Session(
        (Uri, ModuleType, ModuleParseResult)[] lib, (Uri, ModuleType, ModuleParseResult)[] session)
    {
        var libSymbols = WorkspaceSymbolResolver.ComposeWithScopes(LibRoot, lib, new IntrinsicSymbolResolver(), true, "Lib").Symbols!;
        var composed = WorkspaceSymbolResolver.ComposeWithScopes(
            SessionRoot, session, new IntrinsicSymbolResolver(), true, "Session",
            libraries: ReferencedProjectSymbols.Defined(SessionRoot, "Lib", libSymbols, 1));
        return ([.. composed.Symbols!.OfType<VBClassModuleSymbol>()], composed.Resolver);
    }

    private static VBClassModuleSymbol ClassOf(IReadOnlyList<VBClassModuleSymbol> classes, string name, string? library)
        => classes.Single(each => each.Name == name && each.GetProperty(SymbolProperties.Library) == library);

    private static VBTypeMemberSymbol Member(VBClassModuleSymbol module, string name) => module.Members.Single(each => each.Name == name);

    // what the implementing class holds as the interface, and what its IFoo_Run is bound to.
    private static (VBClassModuleSymbol? Held, DeclarationBinding? Binding) Binding(
        ISymbolResolver resolver, VBClassModuleSymbol implementing)
    {
        var held = implementing.ImplementedInterfaces.SingleOrDefault(each => each.Name == "IFoo");
        var bindings = MemberRoles.BindingsOf(implementing, resolver, designer: null);
        return (held, bindings.GetValueOrDefault(Member(implementing, "IFoo_Run").SemanticId));
    }

    [TestMethod]
    public void AClassOfAReferencedProject_ImplementsTheInterfaceItsProjectDoesNotExpose()
    {
        var (classes, resolver) = Session(
            [Interface(LibRoot, exposed: false), Implementer(LibRoot, "Widget", "IFoo", exposed: true)],
            [Class(SessionRoot, "Other", "Public Sub Go()", "End Sub")]);
        var widget = ClassOf(classes, "Widget", "Lib");
        var libraryInterface = ClassOf(classes, "IFoo", "Lib");

        var (held, binding) = Binding(resolver, widget);

        Assert.AreEqual(libraryInterface.Uri.AbsoluteUri, held?.Uri.AbsoluteUri, "the interface it holds");
        Assert.IsNotNull(binding, "IFoo_Run is bound");
        Assert.AreEqual(DeclarationRole.InterfaceImplementation, binding.Role);
        Assert.AreEqual(Member(libraryInterface, "Run").SemanticId, binding.Bound);
    }

    [TestMethod]
    public void AClassOfAReferencedProject_NeverImplementsTheSessionsClassOfTheSameName()
    {
        var (classes, resolver) = Session(
            [Interface(LibRoot, exposed: false), Implementer(LibRoot, "Widget", "IFoo", exposed: true)],
            [Interface(SessionRoot, exposed: true)]);
        var widget = ClassOf(classes, "Widget", "Lib");
        var libraryInterface = ClassOf(classes, "IFoo", "Lib");
        var sessionInterface = ClassOf(classes, "IFoo", null);
        Assert.AreNotEqual(Member(libraryInterface, "Run").SemanticId, Member(sessionInterface, "Run").SemanticId, "the two interfaces are two classes");

        var (held, binding) = Binding(resolver, widget);

        Assert.AreEqual(libraryInterface.Uri.AbsoluteUri, held?.Uri.AbsoluteUri, "the interface it holds");
        Assert.AreEqual(Member(libraryInterface, "Run").SemanticId, binding?.Bound);
    }

    [TestMethod]
    public void AClassOfTheSession_ImplementsItsOwnInterface_WhenTheReferencedProjectExposesOneOfTheSameName()
    {
        var (classes, resolver) = Session(
            [Interface(LibRoot, exposed: true)],
            [Interface(SessionRoot, exposed: false), Implementer(SessionRoot, "Impl", "IFoo", exposed: false)]);
        var impl = ClassOf(classes, "Impl", null);
        var sessionInterface = ClassOf(classes, "IFoo", null);

        var (held, binding) = Binding(resolver, impl);

        Assert.AreEqual(sessionInterface.Uri.AbsoluteUri, held?.Uri.AbsoluteUri, "the interface it holds");
        Assert.AreEqual(Member(sessionInterface, "Run").SemanticId, binding?.Bound);
    }

    [TestMethod]
    public void AQualifiedName_IsTheClassOfTheProjectItNames_WhateverTheSessionHasOfTheSameName()
    {
        var (classes, resolver) = Session(
            [Interface(LibRoot, exposed: true)],
            [Interface(SessionRoot, exposed: false), Implementer(SessionRoot, "Impl", "Lib.IFoo", exposed: false)]);
        var impl = ClassOf(classes, "Impl", null);
        var libraryInterface = ClassOf(classes, "IFoo", "Lib");

        var (held, binding) = Binding(resolver, impl);

        Assert.AreEqual(libraryInterface.Uri.AbsoluteUri, held?.Uri.AbsoluteUri, "the interface it holds");
        Assert.AreEqual(Member(libraryInterface, "Run").SemanticId, binding?.Bound);
    }
}
