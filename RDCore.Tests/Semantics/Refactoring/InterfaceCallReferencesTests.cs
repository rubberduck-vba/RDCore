using RDCore.LanguageServer.Services.Refactoring;
using RDCore.LanguageServer.Symbols;
using RDCore.Parsing;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Runtime.StdLib;
using RDCore.SDK.Semantics.Refactoring;
using RDCore.Symbols;
using RDCore.Tests.Runtime.Libraries;
using RDCore.Runtime.LanguageCore.Refactoring;

namespace RDCore.Tests.Semantics.Refactoring;

/// <summary>
/// A call through an interface (<strong>MS-VBAL §5.2.4.2</strong>) binds to the interface's member: it is a reference of that member, and of none of the
/// procedures that implement it. Go to Definition of the call leads to the member, and Go to Implementation to the procedures. The lenses say both: how many
/// procedures implement a member of an interface, and which member a procedure implements (<strong>MS-VBAL §5.3.1.9</strong>).
/// </summary>
[TestClass]
public sealed class InterfaceCallReferencesTests
{
    private static readonly Uri Root = new("file://rdcore-test");

    private static string Lines(params string[] lines) => string.Join("\r\n", lines) + "\r\n";

    private static string Class(string name, params string[] lines)
        => Lines(["VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", $"Attribute VB_Name = \"{name}\"", .. lines]);

    private static readonly string IShape = Class("IShape", "Option Explicit",
        "Public Function Area() As Double",
        "End Function",
        "Public Property Get Name() As String",
        "End Property",
        "Public Property Let Name(ByVal value As String)",
        "End Property");

    private static readonly string Square = Class("Square", "Option Explicit", "Implements IShape",
        "Private Function IShape_Area() As Double",
        "    IShape_Area = 4",
        "End Function",
        "Private Property Get IShape_Name() As String",
        "End Property",
        "Private Property Let IShape_Name(ByVal value As String)",
        "End Property");

    private static readonly string Disc = Class("Disc", "Option Explicit", "Implements IShape",
        "Private Function IShape_Area() As Double",
        "End Function",
        "Private Property Get IShape_Name() As String",
        "End Property",
        "Private Property Let IShape_Name(ByVal value As String)",
        "End Property");

    private static readonly string Program = Lines("Attribute VB_Name = \"Program\"", "Option Explicit",
        "Public Sub Main()",
        "    Dim s As IShape",
        "    Set s = New Square",
        "    Debug.Print s.Area",
        "    s.Name = \"sq\"",
        "    Debug.Print s.Name",
        "End Sub");

    private static RenameContext Workspace() => Workspace(("IShape", IShape), ("Square", Square), ("Disc", Disc), ("Program", Program));

    private static RenameContext Workspace(params (string Name, string Source)[] modules)
    {
        var parsed = modules.Select(module =>
        {
            var isClass = module.Source.StartsWith("VERSION", StringComparison.Ordinal);
            var parse = new ModuleParser().Parse(new Uri($"file:///c:/ws/{module.Name}{(isClass ? ".cls" : ".bas")}"), module.Source);
            Assert.IsTrue(parse.IsSuccess, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));
            return (Uri: ModuleUri(module.Name), Type: isClass ? ModuleType.ClassModule : ModuleType.StdModule, Parse: parse, module.Source);
        }).ToList();

        var libraries = new LibrarySymbolProvider(Root, ReferencedLibraries.Load(new InMemoryLibrarySource(), [], [StandardLibrary.LibraryName]), true)
            .ProvideSymbols();
        var composition = WorkspaceSymbolResolver.ComposeWithScopes(Root, [.. parsed.Select(module => (module.Uri, module.Type, module.Parse))],
            new IntrinsicSymbolResolver(), true, libraries: [.. libraries]);
        return new RenameContext(composition.Resolver, composition.ScopeTree,
            [.. parsed.Select(module => new RenameModule(module.Uri, module.Parse.SyntaxTree!, module.Source))]);
    }

    private static Uri ModuleUri(string name) => new UriBuilder(Root) { Fragment = name }.Uri;

    // where `text` begins on the first line of the module that has `line`.
    private static SourcePosition At(RenameContext context, string module, string line, string text)
    {
        var lines = context.Modules.Single(candidate => SymbolUri.ModuleNameOf(candidate.Module) == module).Source.Split("\r\n");
        var index = Array.FindIndex(lines, candidate => candidate.Contains(line, StringComparison.Ordinal));
        Assert.IsTrue(index >= 0, $"no line has '{line}'");
        return new SourcePosition(index, lines[index].IndexOf(text, StringComparison.Ordinal));
    }

    // each site as the module and the trimmed line it is on.
    private static string[] Described(RenameContext context, IEnumerable<SymbolSite> sites)
        => [.. sites.Select(site =>
            {
                var source = context.Modules.Single(candidate => candidate.Module.AbsoluteUri == site.Module.AbsoluteUri).Source.Split("\r\n");
                return $"{SymbolUri.ModuleNameOf(site.Module)}: {source[site.Range.Start.Line].Trim()}";
            })
            .Order(StringComparer.Ordinal)];

    private static string[] LensOf(RenameContext context, string module, string line, string text)
        => Described(context, SymbolLenses.ReferencesOf(context, ModuleUri(module), At(context, module, line, text)));

    private static string[] ReferencesOf(RenameContext context, string module, string line, string text, bool includeDeclaration = true)
        => Described(context, Found(
            (at, module, position, declared) => SymbolNavigation.ReferencesAt(at, module, position, declared),
            context, module, line, text, includeDeclaration).Sites);

    private static SymbolNavigationTarget Found(Func<RenameContext, Uri, SourcePosition, bool, SymbolNavigationTarget?> navigate, RenameContext context,
        string module, string line, string text, bool includeDeclaration = true)
    {
        var position = At(context, module, line, text);
        var found = navigate(context, ModuleUri(module), new SourcePosition(position.Line, position.Character + 1), includeDeclaration);
        Assert.IsNotNull(found, $"'{text}' on '{line}' names nothing");
        return found;
    }

    // each lens of a module as the trimmed line of its member, what it is, and of an Implements lens, the member and where it is declared.
    private static string[] LensesOf(RenameContext context, string module)
    {
        var source = context.Modules.Single(candidate => SymbolUri.ModuleNameOf(candidate.Module) == module);
        var lines = source.Source.Split("\r\n");
        return [.. SymbolLenses.In(context, source).Select(lens => $"{lines[lens.NameRange.Start.Line].Trim()}: {lens.Kind}"
            + (lens.Implemented is { } implemented
                ? $" {implemented.Interface}.{implemented.Member}, at {Described(context, [implemented.Declaration]).Single()}"
                : string.Empty))];
    }

    [TestMethod]
    public void TheReferencesOfAnInterfaceMember_AreTheCallsThroughIt_AndItsDeclaration_AndNoImplementation()
    {
        var context = Workspace();

        CollectionAssert.AreEqual(new[] { "IShape: Public Function Area() As Double", "Program: Debug.Print s.Area" },
            ReferencesOf(context, "Program", "Debug.Print s.Area", "Area"));
        CollectionAssert.AreEqual(new[] { "Program: Debug.Print s.Area" },
            ReferencesOf(context, "Program", "Debug.Print s.Area", "Area", includeDeclaration: false));
    }

    [TestMethod]
    [DataRow("Square", "Square: IShape_Area = 4", DisplayName = "the implementation of the class the variable is set to, which assigns its result")]
    [DataRow("Disc", null, DisplayName = "another implementation")]
    public void TheReferencesOfAnImplementation_AreItsOwn_AndNoCallThroughItsInterface(string implementation, string? result)
    {
        var context = Workspace();

        CollectionAssert.AreEqual(new[] { $"{implementation}: Private Function IShape_Area() As Double" }.Concat(result is null ? [] : [result])
                .Order(StringComparer.Ordinal).ToArray(),
            ReferencesOf(context, implementation, "Private Function IShape_Area", "IShape_Area"), "its declaration, and the result its body assigns");
        Assert.IsEmpty(LensOf(context, implementation, "Private Function IShape_Area", "IShape_Area"));
    }

    [TestMethod]
    public void TheLensOfAnInterfaceMember_CountsTheCallsThroughIt()
    {
        var context = Workspace();

        CollectionAssert.AreEqual(new[] { "Program: Debug.Print s.Area" }, LensOf(context, "IShape", "Public Function Area", "Area"));
    }

    [TestMethod]
    public void TheLensesOfAPropertyOfAnInterface_CountTheCallsOfEachOfItsProcedures_Apart()
    {
        var context = Workspace();

        CollectionAssert.AreEqual(new[] { "Program: Debug.Print s.Name" }, LensOf(context, "IShape", "Public Property Get Name", "Name"));
        CollectionAssert.AreEqual(new[] { "Program: s.Name = \"sq\"" }, LensOf(context, "IShape", "Public Property Let Name", "Name"));
    }

    [TestMethod]
    public void GoToDefinition_OfACallThroughAnInterface_LeadsToTheInterfaceMember()
    {
        var context = Workspace();

        var found = Found((context, module, position, _) => SymbolNavigation.DefinitionsAt(context, module, position), context,
            "Program", "Debug.Print s.Area", "Area");

        CollectionAssert.AreEqual(new[] { "IShape: Public Function Area() As Double" }, Described(context, found.Sites));
    }

    [TestMethod]
    [DataRow("Program", "Debug.Print s.Area", "Area", DisplayName = "of a call through the interface")]
    [DataRow("IShape", "Public Function Area", "Area", DisplayName = "of the interface member")]
    public void GoToImplementation_ListsTheProcedureOfEachClassThatImplementsTheMember(string module, string line, string text)
    {
        var context = Workspace();

        var found = Found((context, module, position, _) => SymbolNavigation.ImplementationsAt(context, module, position), context, module, line, text);

        CollectionAssert.AreEqual(new[] { "Disc: Private Function IShape_Area() As Double", "Square: Private Function IShape_Area() As Double" },
            Described(context, found.Sites));
    }

    [TestMethod]
    public void EachMemberOfAnInterface_HasALensOfItsReferences_AndALensOfItsImplementations()
    {
        var context = Workspace();

        CollectionAssert.AreEqual(new[]
        {
            "Public Function Area() As Double: References", "Public Function Area() As Double: Implementations",
            "Public Property Get Name() As String: References", "Public Property Get Name() As String: Implementations",
            "Public Property Let Name(ByVal value As String): References", "Public Property Let Name(ByVal value As String): Implementations",
        }, LensesOf(context, "IShape"));
        var area = At(context, "IShape", "Public Function Area", "Area");
        CollectionAssert.AreEqual(new[] { "Disc: Private Function IShape_Area() As Double", "Square: Private Function IShape_Area() As Double" },
            Described(context, SymbolLenses.ImplementationsOf(context, ModuleUri("IShape"), area)));
    }

    [TestMethod]
    public void EachProcedureThatImplementsAMember_HasALensOfTheMemberItImplements_ThatLeadsToItsDeclaration()
    {
        var context = Workspace();

        CollectionAssert.AreEqual(new[]
        {
            "Private Function IShape_Area() As Double: References",
            "Private Function IShape_Area() As Double: Implements IShape.Area, at IShape: Public Function Area() As Double",
            "Private Property Get IShape_Name() As String: References",
            "Private Property Get IShape_Name() As String: Implements IShape.Name, at IShape: Public Property Get Name() As String",
            "Private Property Let IShape_Name(ByVal value As String): References",
            "Private Property Let IShape_Name(ByVal value As String): Implements IShape.Name, at IShape: Public Property Let Name(ByVal value As String)",
        }, LensesOf(context, "Square"));
    }

    [TestMethod]
    public void AProcedureOfAClassNoClassImplements_HasALensOfItsReferences_Only()
        => CollectionAssert.AreEqual(new[] { "Public Sub Main(): References" }, LensesOf(Workspace(), "Program"));

    // an interface of members written in every way: a property of two accessors, an Event, an Enum and a Type, a field and a constant.
    private static readonly string IBase = Class("IBase", "Option Explicit",
        "Public Event Changed()",
        "Public Enum Colors",
        "    Red",
        "End Enum",
        "Public Type Pt",
        "    X As Long",
        "End Type",
        "Public Const Limit As Long = 3",
        "Public Total As Long",
        "Public Sub Run()",
        "End Sub",
        "Public Property Get Item() As Object",
        "End Property",
        "Public Property Set Item(ByVal v As Object)",
        "End Property");

    // implements the interface, and is implemented by the next: the lenses of both.
    private static readonly string Mid = Class("Mid", "Option Explicit", "Implements IBase",
        "Public Sub Own()",
        "End Sub",
        "Private Sub IBase_Run()",
        "End Sub",
        "Private Property Get IBase_Item() As Object",
        "End Property",
        "Private Property Set IBase_Item(ByVal v As Object)",
        "End Property");

    private static readonly string Leaf = Class("Leaf", "Option Explicit", "Implements Mid",
        "Private Sub Mid_Own()",
        "End Sub");

    // a member written in both branches of an #If has one header the lens is above, as many as the compiled one declares.
    private static readonly string IBranch = Class("IBranch", "Option Explicit",
        "#If VBA7 Then",
        "Public Sub Go()",
        "#Else",
        "Public Sub Go()",
        "#End If",
        "End Sub",
        "Public Sub Other()",
        "End Sub");

    private static readonly string Branched = Class("Branched", "Option Explicit", "Implements IBranch",
        "#If VBA7 Then",
        "Private Sub IBranch_Go()",
        "#Else",
        "Private Sub IBranch_Go()",
        "#End If",
        "    Debug.Print 1",
        "End Sub");

    // a class no class implements and that implements none: Enum, Type and Event have the lenses of any member.
    private static readonly string Plain = Class("Plain", "Option Explicit",
        "Public Enum Kinds",
        "    A",
        "End Enum",
        "Public Type T",
        "    F As Long",
        "End Type",
        "Public Event E(ByVal n As Long)",
        "Private m As Long",
        "Public Sub Hello()",
        "End Sub");

    // two interfaces whose names make one procedure name the member of each: IA's B_X and IA_B's X are both implemented by IA_B_X.
    private static readonly string IA = Class("IA", "Option Explicit", "Public Sub B_X()", "End Sub");

    private static readonly string IAB = Class("IA_B", "Option Explicit", "Public Sub X()", "End Sub");

    private static readonly string Twin = Class("Twin", "Option Explicit", "Implements IA", "Implements IA_B", "Private Sub IA_B_X()", "End Sub");

    // members whose parameter or local has their own name: the name at the declaration is the member, as any other's.
    private static readonly string Hidden = Class("Hidden", "Option Explicit",
        "Public Property Let Name(ByVal Name As String)",
        "End Property",
        "Public Sub Move()",
        "    Dim Move As Long",
        "End Sub",
        "Public Sub Visible()",
        "End Sub");

    private static readonly string HiddenImpl = Class("HiddenImpl", "Option Explicit", "Implements Hidden",
        "Private Property Let Hidden_Name(ByVal Name As String)",
        "End Property",
        "Private Sub Hidden_Move()",
        "End Sub",
        "Private Sub Hidden_Visible()",
        "End Sub");

    private static readonly (string Name, string Source)[] Hierarchy =
        [("IBase", IBase), ("Mid", Mid), ("Leaf", Leaf), ("IBranch", IBranch), ("Branched", Branched), ("Plain", Plain), ("IA", IA), ("IA_B", IAB), ("Twin", Twin), ("Hidden", Hidden), ("HiddenImpl", HiddenImpl)];

    // the lenses are written as they are, the whole list at once: a mismatch shows both.
    private static void AreLenses(string[] expected, string[] actual)
        => Assert.AreEqual(string.Join("\n", expected), string.Join("\n", actual));

    [TestMethod]
    public void AClassThatImplementsAnInterface_AndIsImplementedItself_HasTheLensesOfBoth()
        => AreLenses(
        [
            "Public Sub Own(): References",
            "Public Sub Own(): Implementations",
            "Private Sub IBase_Run(): References",
            "Private Sub IBase_Run(): Implementations",
            "Private Sub IBase_Run(): Implements IBase.Run, at IBase: Public Sub Run()",
            "Private Property Get IBase_Item() As Object: References",
            "Private Property Get IBase_Item() As Object: Implementations",
            "Private Property Get IBase_Item() As Object: Implements IBase.Item, at IBase: Public Property Get Item() As Object",
            "Private Property Set IBase_Item(ByVal v As Object): References",
            "Private Property Set IBase_Item(ByVal v As Object): Implementations",
            "Private Property Set IBase_Item(ByVal v As Object): Implements IBase.Item, at IBase: Public Property Set Item(ByVal v As Object)",
        ], LensesOf(Workspace(Hierarchy), "Mid"));

    [TestMethod]
    public void TheAccessorsOfAProperty_AndTheMembersOfAnInterface_EachHaveTheLensesOfTheirOwnSymbol()
        => AreLenses(
        [
            "Public Event Changed(): References",
            "Public Event Changed(): Implementations",
            "Public Enum Colors: References",
            "Public Enum Colors: Implementations",
            "Public Type Pt: References",
            "Public Type Pt: Implementations",
            "Public Sub Run(): References",
            "Public Sub Run(): Implementations",
            "Public Property Get Item() As Object: References",
            "Public Property Get Item() As Object: Implementations",
            "Public Property Set Item(ByVal v As Object): References",
            "Public Property Set Item(ByVal v As Object): Implementations",
        ], LensesOf(Workspace(Hierarchy), "IBase"));

    [TestMethod]
    public void AMemberWrittenInEachBranchOfAnIf_HasOneSetOfLenses_AndImplementsOnce()
        => AreLenses(
        [
            "Public Sub Go(): References",
            "Public Sub Go(): Implementations",
            "Public Sub Other(): References",
            "Public Sub Other(): Implementations",
            "Private Sub IBranch_Go(): References",
            "Private Sub IBranch_Go(): Implements IBranch.Go, at IBranch: Public Sub Go()",
        ], [.. LensesOf(Workspace(Hierarchy), "IBranch"), .. LensesOf(Workspace(Hierarchy), "Branched")]);

    [TestMethod]
    public void AClassOfNoInterface_HasALensOfItsReferencesAtEachMember_AnEnumATypeAndAnEventIncluded()
        => AreLenses(
        [
            "Public Enum Kinds: References",
            "Public Type T: References",
            "Public Event E(ByVal n As Long): References",
            "Public Sub Hello(): References",
            "Private Sub Mid_Own(): References",
            "Private Sub Mid_Own(): Implements Mid.Own, at Mid: Public Sub Own()",
        ], [.. LensesOf(Workspace(Hierarchy), "Plain"), .. LensesOf(Workspace(Hierarchy), "Leaf")]);

    // the names a body reads, resolved one by one: the static pass of a procedure looks each up.
    private sealed class CountingResolver(ISymbolResolver resolver) : ISymbolResolver
    {
        public int Values { get; private set; }

        public SymbolResolutionResult ResolveValue(string name, ScopeKind scope, Uri handle)
        {
            Values++;
            return resolver.ResolveValue(name, scope, handle);
        }

        public SymbolResolutionResult ResolveType(string name, ScopeKind scope, Uri handle) => resolver.ResolveType(name, scope, handle);
        public SymbolResolutionResult ResolveQualifier(string name, ScopeKind scope, Uri handle) => resolver.ResolveQualifier(name, scope, handle);
        public SymbolResolutionResult ResolveProjectType(VBProjectSymbol project, string name) => resolver.ResolveProjectType(project, name);
        public SymbolResolutionResult ResolveProjectType(VBProjectSymbol project, string name, Uri handle) => resolver.ResolveProjectType(project, name, handle);
        public SymbolResolutionResult ResolveConditionalConstant(string name, ScopeKind scope, Uri handle) => resolver.ResolveConditionalConstant(name, scope, handle);
        public SymbolResolutionResult ResolveMember(Symbol owner, string name, Uri handle) => resolver.ResolveMember(owner, name, handle);
    }

    // a Square whose procedures read several names, each statement written `times` times.
    private static string SquareReading(int times)
    {
        string[] body = [.. Enumerable.Repeat("    IShape_Area = Abs(w) + Sqr(Abs(w)) + Len(s) + Total", times)];
        return Class("Square", ["Option Explicit", "Implements IShape", "Private Total As Double",
            "Private Function IShape_Area() As Double", "    Dim w As Double, s As String", .. body, "End Function",
            "Private Property Get IShape_Name() As String", "    Dim s As String", .. Enumerable.Repeat("    IShape_Name = s & s", times), "End Property",
            "Private Property Let IShape_Name(ByVal value As String)", .. Enumerable.Repeat("    Total = Len(value) + Total", times), "End Property"]);
    }

    // the lenses are at the names of the declarations: the bodies are not analyzed to make them, so what is asked of the resolver does not grow with them.
    [TestMethod]
    public void TheLensesOfAClass_AnalyzeNoProcedure()
    {
        int Lookups(int times, Func<RenameContext, RenameModule, object> ask)
        {
            var context = Workspace(("IShape", IShape), ("Square", SquareReading(times)), ("Disc", Disc), ("Program", Program));
            var counting = new CountingResolver(context.Resolver);
            var counted = context with { Resolver = counting };
            ask(counted, counted.Modules.Single(module => SymbolUri.ModuleNameOf(module.Module) == "Square"));
            return counting.Values;
        }

        // the premise: a name search over a module does analyze the bodies, and what it asks grows with them.
        var searchOnce = Lookups(1, (context, module) => NameOccurrences.Find(context, "Total", [module]));
        var searchTenfold = Lookups(10, (context, module) => NameOccurrences.Find(context, "Total", [module]));
        Assert.IsGreaterThan(searchOnce, searchTenfold, "the control: a search analyzes each body");

        var once = Lookups(1, SymbolLenses.In);
        var tenfold = Lookups(10, SymbolLenses.In);
        Assert.AreEqual(once, tenfold);
    }

    [TestMethod]
    public void AProcedureThatImplementsAMemberOfEachOfTwoInterfaces_HasALensForEach_InTheOrderOfTheInterfaces()
        => AreLenses(
        [
            "Private Sub IA_B_X(): References",
            "Private Sub IA_B_X(): Implements IA.B_X, at IA: Public Sub B_X()",
            "Private Sub IA_B_X(): Implements IA_B.X, at IA_B: Public Sub X()",
        ], LensesOf(Workspace(Hierarchy), "Twin"));

    [TestMethod]
    public void AMemberWithAParameterOrALocalOfItsOwnName_HasItsImplementationsLens_AsTheOthersDo()
        => AreLenses(
        [
            "Public Property Let Name(ByVal Name As String): References",
            "Public Property Let Name(ByVal Name As String): Implementations",
            "Public Sub Move(): References",
            "Public Sub Move(): Implementations",
            "Public Sub Visible(): References",
            "Public Sub Visible(): Implementations",
        ], LensesOf(Workspace(Hierarchy), "Hidden"));
}
