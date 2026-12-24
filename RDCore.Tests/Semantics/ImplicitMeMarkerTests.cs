using RDCore.LanguageServer.Symbols;
using RDCore.Parsing;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Semantics;
using RDCore.Symbols;
using RDCore.Tests.Platform;

namespace RDCore.Tests.Semantics;

/// <summary>
/// The implicit <c>Me</c> of a class member is marked where a source symbol is built, and the mark survives a symbol's trip to the host as a descriptor:
/// <c>Me</c> is found by the mark (<see cref="VBParameterSymbol.IsImplicitMe"/>), not by its name.
/// </summary>
[TestClass]
public sealed class ImplicitMeMarkerTests
{
    private static readonly Uri WorkspaceRoot = new("file:///c:/ws/");

    private static IReadOnlyList<Symbol> Symbols(string name, ModuleType type, string source)
    {
        var moduleUri = new UriBuilder(WorkspaceRoot) { Fragment = name }.Uri;
        var parse = new ModuleParser().Parse(new Uri(WorkspaceRoot, $"{name}{(type == ModuleType.ClassModule ? ".cls" : ".bas")}"), source);
        Assert.IsTrue(parse.IsSuccess, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));
        var resolver = WorkspaceSymbolResolver.Compose(WorkspaceRoot, [(moduleUri, type, parse)], new IntrinsicSymbolResolver(), true);
        return [.. new SyntaxTreeSymbolProvider(WorkspaceRoot, moduleUri, type, parse, resolver).ProvideSymbols()];
    }

    private static VBTypeMemberSymbol Run(string name, ModuleType type, string source)
    {
        var symbols = Symbols(name, type, source);
        var module = symbols.OfType<VBClassModuleSymbol>().FirstOrDefault();
        return (module?.Members.OfType<Symbol>() ?? symbols).OfType<VBTypeMemberSymbol>().Single(member => member.Name == "Run");
    }

    private const string ClassSource =
        "VERSION 1.0 CLASS\r\nBEGIN\r\n  MultiUse = -1  'True\r\nEND\r\nAttribute VB_Name = \"Thing\"\r\nPublic Sub Run(ByVal a As Long)\r\nEnd Sub\r\n";
    private const string ModuleSource = "Attribute VB_Name = \"Mod1\"\r\nPublic Sub Run(ByVal a As Long)\r\nEnd Sub\r\n";

    [TestMethod]
    public void AClassMemberFromSource_HasTheImplicitMeMarked_AtParameterZero()
    {
        var parameters = MemberParameters.Of(Run("Thing", ModuleType.ClassModule, ClassSource));

        Assert.IsTrue(parameters[0].IsImplicitMe);
        Assert.IsFalse(parameters.Skip(1).Any(parameter => parameter.IsImplicitMe));
        CollectionAssert.AreEqual(new[] { "a" }, MemberParameters.WithoutMe(parameters).Select(parameter => parameter.Name).ToArray());
    }

    [TestMethod]
    public void AStandardModuleMemberFromSource_HasNoMe()
    {
        var parameters = MemberParameters.Of(Run("Mod1", ModuleType.StdModule, ModuleSource));

        Assert.IsFalse(parameters.Any(parameter => parameter.IsImplicitMe));
        Assert.AreEqual(1, parameters.Length);
    }

    // a foreign name, [Me], declares a parameter named Me (MS-VBAL §3.3.5.3): the mark tells it from the implicit Me, the name does not.
    [TestMethod]
    public void ADeclaredParameterNamedMe_IsNotMarked_AndWithoutMeKeepsIt()
    {
        var parameters = MemberParameters.Of(Run("Mod1", ModuleType.StdModule, ModuleSource.Replace("ByVal a", "ByVal [Me]")));

        Assert.AreEqual("Me", parameters.Single().Name);
        Assert.IsFalse(parameters.Single().IsImplicitMe);
        Assert.AreEqual(1, MemberParameters.WithoutMe(parameters).Length);
    }

    [TestMethod]
    public void TheMarkSurvivesTheTripToTheHostAsADescriptor()
    {
        var symbols = Symbols("Thing", ModuleType.ClassModule, ClassSource);
        var moduleUri = new UriBuilder(WorkspaceRoot) { Fragment = "Thing" }.Uri;

        var descriptors = Wire.RoundTrip(new DefineSymbolsParams
        {
            WorkspaceRoot = WorkspaceRoot,
            ModuleUri = moduleUri,
            ModuleName = "Thing",
            Symbols = SymbolDescriptorProjector.Project(symbols, moduleUri),
        });
        var read = SymbolDescriptorReader.Read(descriptors, name => IntrinsicVBTypes.TryResolve(name, is64Bit: true, out var type) ? type : null)
            .OfType<VBProcedureMemberSymbol>().Single(member => member.Name == "Run");

        Assert.IsTrue(read.Parameters[0].IsImplicitMe);
        Assert.IsFalse(read.Parameters[1].IsImplicitMe);
    }
}
