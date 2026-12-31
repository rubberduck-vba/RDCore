using System.IO.Abstractions.TestingHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RDCore.Runtime.Support.Host.Handlers;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Host;
using RDCore.CLI.Host.Handlers;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Workspace;
using RDCore.SDK.Platform.Components;
using RDCore.Symbols;

namespace RDCore.Tests.Cli;

[TestClass]
public sealed class DefineSymbolsHandlerTests
{
    private static readonly Uri WorkspaceRoot = new("file:///c:/ws/");

    private static DefineSymbolsHandler NewHandler(bool compose = true, Microsoft.Extensions.Logging.ILogger<DefineSymbolsHandler>? logger = null)
    {
        var provider = new EnvironmentSessionProvider(
            new RuntimeEnvironmentProfile(Is64Bit: true, 0, 1252, false),
            new MockFileSystem(),
            NullLogger<EnvironmentSessionProvider>.Instance);

        if (compose)
        {
            provider.Compose(new RDCoreProject { Modules = [new RDCoreModule { RelativeUri = "src/Mod1.bas" }] }, WorkspaceRoot);
        }

        return new DefineSymbolsHandler(provider, NSubstitute.Substitute.For<RDCore.Runtime.Support.Host.IProjectAnalysisSessions>(), Substitute.For<IErrorDetailsRecorder>(), logger ?? NullLogger<DefineSymbolsHandler>.Instance);
    }

    private static DefineSymbolsParams Request(params SymbolDescriptor[] symbols) => new()
    {
        WorkspaceRoot = WorkspaceRoot,
        ModuleName = "Mod1",
        Symbols = [.. symbols],
    };

    private static SymbolDescriptor Procedure(string name) =>
        new() { Name = name, Kind = SymbolDescriptorKind.Procedure, Scope = ScopeKind.Module, AccessModifier = AccessModifier.Public };

    private static SymbolDescriptor Field(string name, string type) =>
        new() { Name = name, Kind = SymbolDescriptorKind.ModuleField, Scope = ScopeKind.Module, DeclaredTypeName = type };

    [TestMethod]
    public async Task DefinesSymbols_AndReportsUnresolvedTypeNames()
    {
        var handler = NewHandler();

        var result = await handler.Handle(
            Request(Procedure("DoWork"), Field("Total", "Long"), Field("Widget", "CWidget")),
            CancellationToken.None);

        Assert.AreEqual(3, result.Defined);
        Assert.AreEqual(0, result.Skipped.Count);
        CollectionAssert.AreEqual(new[] { "CWidget" }, result.UnresolvedTypeNames.ToArray());

        // the symbols really landed in the table: re-sending the same request now skips them all.
        var again = await handler.Handle(Request(Procedure("DoWork"), Field("Total", "Long")), CancellationToken.None);
        Assert.AreEqual(0, again.Defined);
        Assert.AreEqual(2, again.Skipped.Count);
    }

    [TestMethod]
    public async Task DuplicateSymbol_IsSkipped()
    {
        var handler = NewHandler();
        var request = Request(Procedure("DoWork"));

        await handler.Handle(request, CancellationToken.None);
        var second = await handler.Handle(request, CancellationToken.None);

        Assert.AreEqual(0, second.Defined);
        CollectionAssert.AreEqual(new[] { "DoWork" }, second.Skipped.ToArray());
    }

    // MS-VBAL §3.4: the reply names the branches the request's directives make dead, each by where its body is in the module's document.
    [TestMethod]
    [DataRow("0", 0, DisplayName = "#If 0: the If branch is dead")]
    [DataRow("1", 1, DisplayName = "#If 1: the Else branch is dead")]
    public async Task TheBranchTheDirectivesMakeDead_IsOnTheReply_AndHoldsItsDeclarationOnly(string condition, int dead)
    {
        var document = new Uri("file:///c:/ws/src/Mod1.bas");
        var parse = new RDCore.Parsing.ModuleParser().Parse(document,
            $"Option Explicit\r\n#If {condition} Then\r\nPublic Sub A()\r\nEnd Sub\r\n#Else\r\nPublic Sub A()\r\nEnd Sub\r\n#End If\r\n");
        var declarations = parse.SyntaxTree!.Children.OfType<MemberDeclarationNode>().ToArray();
        Assert.HasCount(2, declarations, "the parse holds the declaration of each branch");

        var result = await NewHandler().Handle(
            Request(Procedure("A")) with { ModuleUri = document, PrecompilerTriviaJson = DefineSymbolsParams.PrecompilerTriviaJsonOf(parse) },
            CancellationToken.None);

        var branch = result.DeadBranches.Single();
        Assert.AreEqual(document, branch.Uri);
        Assert.IsTrue(Holds(branch, declarations[dead]), $"{branch.Range} holds the declaration of the dead branch");
        Assert.IsFalse(Holds(branch, declarations[1 - dead]), $"{branch.Range} does not hold the declaration of the live branch");
    }

    [TestMethod]
    [DataRow("Option Explicit\r\n#If 1 Then\r\nPublic Sub A()\r\nEnd Sub\r\n#End If\r\n", DisplayName = "a block whose one branch is live")]
    [DataRow("Option Explicit\r\nPublic Sub A()\r\nEnd Sub\r\n", DisplayName = "no directive")]
    public async Task AModuleWhoseDirectivesMakeNoBranchDead_HasNoneOnTheReply(string text)
    {
        var document = new Uri("file:///c:/ws/src/Mod1.bas");
        var parse = new RDCore.Parsing.ModuleParser().Parse(document, text);

        var result = await NewHandler().Handle(
            Request(Procedure("A")) with { ModuleUri = document, PrecompilerTriviaJson = DefineSymbolsParams.PrecompilerTriviaJsonOf(parse) },
            CancellationToken.None);

        Assert.AreEqual(1, result.Defined, "the module was defined");
        Assert.IsEmpty(result.DeadBranches);
    }

    private static bool Holds(RDCore.SDK.Model.Source.SourceLocation branch, MemberDeclarationNode declaration)
        => branch.Range.Start <= declaration.SourceLocation.Range.Start && declaration.SourceLocation.Range.End <= branch.Range.End;

    [TestMethod]
    public async Task DuplicateDescriptors_MergeIntoOneSymbol_AndAreCounted()
    {
        var handler = NewHandler();

        // two descriptors for the same identity (a name declared in both #If branches) reach the
        // session as a single define; the collapsed one is reported in MergedDefinitions.
        var result = await handler.Handle(
            Request(Field("Flags", "Long"), Field("Flags", "Double")),
            CancellationToken.None);

        Assert.AreEqual(1, result.Defined);
        Assert.AreEqual(1, result.MergedDefinitions);
        Assert.AreEqual(0, result.Skipped.Count);
    }

    // the client's own module (DefineSymbolsParams.SessionModule) is a standard module of the session when the project does not list it; a module the project
    // does not list that is not the client's own is no module of the session, and its run is not found.
    [TestMethod]
    [DataRow(true, true, DisplayName = "the client's own module")]
    [DataRow(false, false, DisplayName = "a module the client does not say is its own")]
    public async Task AModuleTheProjectDoesNotList_IsAModuleOfTheSession_OnlyWhenItIsTheClientsOwn(bool sessionModule, bool expected)
    {
        var provider = new EnvironmentSessionProvider(
            new RuntimeEnvironmentProfile(Is64Bit: true, 0, 1252, false),
            new MockFileSystem(),
            NullLogger<EnvironmentSessionProvider>.Instance);
        provider.Compose(new RDCoreProject { Modules = [new RDCoreModule { RelativeUri = "src/Mod1.bas" }] }, WorkspaceRoot);
        var handler = new DefineSymbolsHandler(provider, NSubstitute.Substitute.For<RDCore.Runtime.Support.Host.IProjectAnalysisSessions>(), Substitute.For<IErrorDetailsRecorder>(), NullLogger<DefineSymbolsHandler>.Instance);

        await handler.Handle(Request(Procedure("Main")) with { ModuleName = "Program", SessionModule = sessionModule }, CancellationToken.None);

        Assert.AreEqual(expected, provider.Session.Symbols.TryGetModule("Program", out var module));
        if (expected)
        {
            Assert.IsInstanceOfType<RDCore.SDK.Model.Symbols.VBStandardModuleSymbol>(module);
            Assert.IsTrue(provider.Session.Symbols.DeclaredIn(module!.Uri).Any(symbol => symbol.Name == "Main"), "Main is a procedure of the module that was defined");
            Assert.IsTrue(provider.Session.Symbols.TryGetModule("Mod1", out _), "the project's own module is still the session's");
        }
    }

    // a module the project does list is the project's, the client's own or not: nothing is defined beside it, and its members are its own.
    [TestMethod]
    [DataRow("src/Program.bas", DisplayName = "a standard module of the project")]
    [DataRow("src/Program.cls", DisplayName = "a class module of the project")]
    public async Task AModuleTheProjectLists_IsTheProjects_WhenTheClientSaysItIsItsOwn(string relativeUri)
    {
        var provider = new EnvironmentSessionProvider(
            new RuntimeEnvironmentProfile(Is64Bit: true, 0, 1252, false),
            new MockFileSystem(),
            NullLogger<EnvironmentSessionProvider>.Instance);
        provider.Compose(new RDCoreProject { Modules = [new RDCoreModule { RelativeUri = relativeUri }] }, WorkspaceRoot);
        var handler = new DefineSymbolsHandler(provider, NSubstitute.Substitute.For<RDCore.Runtime.Support.Host.IProjectAnalysisSessions>(), Substitute.For<IErrorDetailsRecorder>(), NullLogger<DefineSymbolsHandler>.Instance);
        Assert.IsTrue(provider.Session.Symbols.TryGetModule("Program", out var projects));

        await handler.Handle(Request(Procedure("Main")) with { ModuleName = "Program", SessionModule = true }, CancellationToken.None);

        Assert.IsTrue(provider.Session.Symbols.TryGetModule("Program", out var module));
        Assert.AreSame(projects, module, "the project's module, and no other");
        Assert.AreEqual(projects.GetType(), module.GetType());
        Assert.IsTrue(provider.Session.Symbols.DeclaredIn(module.Uri).Any(symbol => symbol.Name == "Main"), "Main is a procedure of the project's module");
    }

    // the project, the libraries it references and its procedural modules are matched in one tier (MS-VBAL §5.6.10): a module of the client's own named after one
    // would make the name match twice.
    [TestMethod]
    [DataRow("VBA", DisplayName = "the standard library")]
    [DataRow("Scripting", DisplayName = "a library the project references")]
    [DataRow("Project1", DisplayName = "the project")]
    public async Task AModuleOfTheClientsOwn_NamedAfterALibraryOrTheProject_IsNotDefined(string name)
    {
        var provider = new EnvironmentSessionProvider(
            new RuntimeEnvironmentProfile(Is64Bit: true, 0, 1252, false),
            new MockFileSystem(),
            NullLogger<EnvironmentSessionProvider>.Instance);
        provider.Compose(new RDCoreProject
        {
            Name = "Project1",
            Modules = [new RDCoreModule { RelativeUri = "src/Mod1.bas" }],
            References = [new RDCoreReference { Name = "Scripting" }],
        }, WorkspaceRoot);
        var handler = new DefineSymbolsHandler(provider, NSubstitute.Substitute.For<RDCore.Runtime.Support.Host.IProjectAnalysisSessions>(), Substitute.For<IErrorDetailsRecorder>(), NullLogger<DefineSymbolsHandler>.Instance);

        await handler.Handle(Request(Procedure("Main")) with { ModuleName = name, SessionModule = true }, CancellationToken.None);

        Assert.IsFalse(provider.Session.Symbols.TryGetModule(name, out _));
    }

    [TestMethod]
    public async Task BeforeSessionComposed_IsANoOp()
    {
        var result = await NewHandler(compose: false).Handle(Request(Procedure("DoWork")), CancellationToken.None);

        Assert.AreEqual(0, result.Defined);
        Assert.AreEqual(0, result.Skipped.Count);
    }

    private static readonly Uri NavalLibRoot = new("file:///c:/ws/NavalLib/");

    private static DefineSymbolsParams NavalLibRequest(string moduleName, ModuleType kind, ModuleDirectives directives, params SymbolDescriptor[] symbols)
        => Request(symbols) with
        {
            ModuleName = moduleName,
            ModuleUri = SymbolUri.Member(NavalLibRoot, moduleName),
            Library = "NavalLib",
            LibraryPriority = 1,
            ModuleType = kind,
            Directives = directives,
        };

    // a module of a referenced project named as one of the session's own is another module: each name resolves to its own module's member, and the
    // session's own module keeps the name.
    [TestMethod]
    public async Task AModuleOfAReferencedProject_StandsBesideTheSessionsOwnModuleOfTheSameName()
    {
        var provider = new EnvironmentSessionProvider(
            new RuntimeEnvironmentProfile(Is64Bit: true, 0, 1252, false),
            new MockFileSystem(),
            NullLogger<EnvironmentSessionProvider>.Instance);
        provider.Compose(new RDCoreProject { Modules = [new RDCoreModule { RelativeUri = "src/Mod1.bas" }] }, WorkspaceRoot);
        var handler = new DefineSymbolsHandler(provider, Substitute.For<IProjectAnalysisSessions>(), Substitute.For<IErrorDetailsRecorder>(),
            NullLogger<DefineSymbolsHandler>.Instance);
        var symbols = provider.Session.Symbols;
        Assert.IsTrue(symbols.TryGetModule("Mod1", out var own));

        var library = await handler.Handle(
            NavalLibRequest("Mod1", ModuleType.StdModule, ModuleDirectives.None, Procedure("PlaceShip")), CancellationToken.None);
        await handler.Handle(Request(Procedure("DoWork")), CancellationToken.None);

        Assert.AreEqual(3, library.Defined, "the project, its module and its procedure");
        Assert.IsTrue(symbols.TryGetModule("Mod1", out var named));
        Assert.AreSame(own, named, "the session's own module keeps its name");
        Assert.AreEqual(own!.Uri, symbols.Resolver.ResolveValue("DoWork", ScopeKind.Module, own.Uri).Symbol!.ParentUri);

        var placeShip = symbols.Resolver.ResolveValue("PlaceShip", ScopeKind.Module, own.Uri).Symbol;
        Assert.IsNotNull(placeShip, "a public procedure of a module of the referenced project is a name of the session's");
        Assert.AreEqual(SymbolUri.Member(NavalLibRoot, "Mod1"), placeShip.ParentUri);
        Assert.AreEqual("NavalLib", placeShip.GetProperty(SymbolProperties.Library));
        Assert.IsFalse(symbols.DeclaredIn(own.Uri).Any(symbol => symbol.Name == "PlaceShip"),
            "the referenced project's procedure is not a member of the session's module");
    }

    // the first request of a referenced project's module declares its types, which a module listed before it is then bound to.
    [TestMethod]
    public async Task TheFirstRequestOfAReferencedProjectsModule_DeclaresItsTypes()
    {
        var finish = new SymbolDescriptor
        {
            Name = "Finish", Kind = SymbolDescriptorKind.Enum, Scope = ScopeKind.Module, AccessModifier = AccessModifier.Public,
            Members = [new SymbolDescriptor { Name = "Glossy", Kind = SymbolDescriptorKind.EnumMember, Scope = ScopeKind.Module }],
        };

        var declared = await NewHandler().Handle(
            NavalLibRequest("Finishes", ModuleType.StdModule, ModuleDirectives.None, finish) with { DeclareTypesOnly = true }, CancellationToken.None);

        Assert.AreEqual(4, declared.Defined, "the project, its module, its Enum and the constant of it");
    }

    // the client's own module named as a module of a referenced project is the session's own module beside it, as the language server binds it: its members
    // and its directives are its own, and the referenced project's module is left as it was.
    [TestMethod]
    public async Task TheClientsOwnModule_NamedAsAReferencedProjectsModule_IsTheSessionsOwnBesideIt()
    {
        var provider = new EnvironmentSessionProvider(
            new RuntimeEnvironmentProfile(Is64Bit: true, 0, 1252, false),
            new MockFileSystem(),
            NullLogger<EnvironmentSessionProvider>.Instance);
        provider.Compose(new RDCoreProject { Modules = [new RDCoreModule { RelativeUri = "src/Mod1.bas" }] }, WorkspaceRoot);
        var handler = new DefineSymbolsHandler(provider, Substitute.For<IProjectAnalysisSessions>(), Substitute.For<IErrorDetailsRecorder>(),
            NullLogger<DefineSymbolsHandler>.Instance);
        var symbols = provider.Session.Symbols;
        await handler.Handle(NavalLibRequest("Program", ModuleType.StdModule, ModuleDirectives.None, Procedure("PlaceShip")), CancellationToken.None);
        Assert.IsTrue(symbols.TryGetModule(SymbolUri.Member(NavalLibRoot, "Program"), out var referenced), "the referenced project's module is defined");

        await handler.Handle(Request(Procedure("Main")) with
        {
            ModuleName = "Program",
            ModuleUri = SymbolUri.Module(WorkspaceRoot, "Program"),
            SessionModule = true,
            Directives = new ModuleDirectives(Explicit: true),
        }, CancellationToken.None);

        Assert.IsTrue(symbols.TryGetModule("Program", out var own));
        Assert.AreNotEqual(referenced!.Uri.AbsoluteUri, own!.Uri.AbsoluteUri, "the session's own module is another module than the referenced project's");
        Assert.IsNull(own.GetProperty(SymbolProperties.Library), "the name finds the session's own module first");
        Assert.IsTrue(symbols.DeclaredIn(own.Uri).Any(symbol => symbol.Name == "Main"), "Main is a procedure of the session's own module");
        Assert.IsTrue(own.Directives.Explicit, "the directives sent are the session's own module's");
        Assert.IsTrue(symbols.TryGetModule(referenced.Uri, out var after));
        Assert.IsFalse(after!.Directives.Explicit, "the referenced project's module keeps its own directives");
        Assert.IsFalse(symbols.DeclaredIn(referenced.Uri).Any(symbol => symbol.Name == "Main"), "Main is no procedure of the referenced project's module");
    }

    // what the referenced project keeps to itself is defined, since its own code runs in the session, and the project's code does not see it by name: a
    // class it does not expose (MS-VBAL §5.2.4.1.1), and a private procedure (MS-VBAL §5.3.1.1).
    [TestMethod]
    public async Task WhatAReferencedProjectDoesNotExpose_IsDefined_AndIsNoNameOfTheProject()
    {
        var provider = new EnvironmentSessionProvider(
            new RuntimeEnvironmentProfile(Is64Bit: true, 0, 1252, false),
            new MockFileSystem(),
            NullLogger<EnvironmentSessionProvider>.Instance);
        provider.Compose(new RDCoreProject { Modules = [new RDCoreModule { RelativeUri = "src/Mod1.bas" }] }, WorkspaceRoot);
        var handler = new DefineSymbolsHandler(provider, Substitute.For<IProjectAnalysisSessions>(), Substitute.For<IErrorDetailsRecorder>(),
            NullLogger<DefineSymbolsHandler>.Instance);
        var privateProcedure = Procedure("Clear") with { AccessModifier = AccessModifier.Private };

        var hidden = await handler.Handle(
            NavalLibRequest("Board", ModuleType.ClassModule, ModuleDirectives.None, Procedure("Reset")), CancellationToken.None);
        var exposed = await handler.Handle(
            NavalLibRequest("Grid", ModuleType.ClassModule, new ModuleDirectives(Exposed: true), Procedure("Fire"), privateProcedure),
            CancellationToken.None);

        var symbols = provider.Session.Symbols;
        Assert.IsTrue(symbols.TryGetModule("Mod1", out var mod1));
        Assert.IsTrue(hidden.Defined > 0 && exposed.Defined > 0);
        Assert.IsTrue(symbols.TryGetModule(SymbolUri.Member(NavalLibRoot, "Board"), out var board), "a class the project does not expose is defined");
        Assert.IsTrue(symbols.TryGetModule(SymbolUri.Member(NavalLibRoot, "Grid"), out var grid));
        Assert.IsNull(symbols.Resolver.ResolveType("Board", ScopeKind.Module, mod1.Uri).Symbol, "and is no type name of the project's");
        Assert.AreSame(grid, symbols.Resolver.ResolveType("Grid", ScopeKind.Module, mod1.Uri).Symbol, "an exposed class is");
        Assert.AreEqual(grid.Uri, symbols.Resolver.ResolveValue("Clear", ScopeKind.Module, grid.Uri).Symbol?.ParentUri, "a private procedure is defined");
        Assert.AreEqual(board.Uri, symbols.Resolver.ResolveValue("Reset", ScopeKind.Module, board.Uri).Symbol?.ParentUri);
    }

    // a declaration names its class and holds none of it (MS-VBAL §5.2.3.1), so a class sent again leaves nothing of its earlier versions held by a
    // declaration of itself or of another class.
    [TestMethod]
    [DataRow("Public Sub M()|Dim x As A|End Sub", null, DisplayName = "a local")]
    [DataRow("Public Function M() As A|End Function", null, DisplayName = "a function result")]
    [DataRow("Public Sub M(ByVal p As A)|End Sub", null, DisplayName = "a parameter")]
    [DataRow("Public F As A", null, DisplayName = "a field")]
    [DataRow("Private WithEvents F As B", "Public Event E()|Public Function M() As A|End Function", DisplayName = "a WithEvents field")]
    [DataRow("Private F(1 To 2) As A", null, DisplayName = "an array")]
    [DataRow("Private Type T|N As A|End Type|Private R As T", null, DisplayName = "a field of a Private Type")]
    [DataRow("Public F As B", "Public F As A", DisplayName = "two classes that name each other")]
    [DataRow("Public Function M() As B|End Function", "Public Function M() As A|End Function", DisplayName = "two classes whose functions return each other")]
    public async Task AClassDefinedAgain_KeepsNoOlderVersionOfItself(string a, string? b)
    {
        (string Name, string Source)[] modules = b is null
            ? [("A", ModuleWorkspace.ClassModule("A", a.Split('|')))]
            : [("A", ModuleWorkspace.ClassModule("A", a.Split('|'))), ("B", ModuleWorkspace.ClassModule("B", b.Split('|')))];

        foreach (var order in new[] { modules, [.. modules.Reverse()] })
        {
            var (provider, handler) = WithClassModules([.. order.Select(module => module.Name)]);
            for (var definition = 0; definition < 5; definition++)
            {
                Assert.AreEqual(string.Empty, string.Join("; ", await DefineAgainAsync(handler, sessionModules: false, order)));
            }

            AssertNoOtherVersionIsHeld(provider, order);

            foreach (var alone in order)
            {
                foreach (var request in RequestsOf(order).Where(request => request.ModuleName == alone.Name))
                {
                    _ = await handler.Handle(request, CancellationToken.None);
                }

                AssertNoOtherVersionIsHeld(provider, order);
            }
        }
    }

    [TestMethod]
    public async Task AClassOfAReferencedProjectDefinedAgain_KeepsNoOlderVersionOfItself()
    {
        var (provider, handler) = WithOwnModules(OwnMod1);
        var fleet = NavalLibRequest("Fleet", ModuleType.ClassModule, new ModuleDirectives(Exposed: true), Field("Next", "Fleet"), Procedure("Reset"));
        for (var definition = 0; definition < 3; definition++)
        {
            _ = await handler.Handle(fleet with { Replace = true }, CancellationToken.None);
        }

        var composed = (VBClassModuleSymbol)ModuleAt(provider, SymbolUri.Member(NavalLibRoot, "Fleet"));
        Assert.IsTrue(provider.Session.Symbols.DeclaredIn(composed.Uri).OfType<ITypedSymbol>().Any(member => member.ResolvedType is VBClassType), "premise: it names itself");
        CollectionAssert.AreEqual(new[] { composed }, ClassesHeldBy(provider, composed).ToArray(), ReferenceComparer.Instance);
    }

    // a module of a referenced project is what its last definition says, and a module of the session's own that has the name is as it was.
    [TestMethod]
    public async Task ADeclarationAModuleOfAReferencedProjectNoLongerHas_IsGone_AndNoOtherModulesIs()
    {
        var (provider, handler) = WithOwnModules(OwnMod1);
        _ = await handler.Handle(Request(Procedure("Gone")), CancellationToken.None);
        DefineSymbolsParams Lib(params SymbolDescriptor[] symbols) => NavalLibRequest("Mod1", ModuleType.StdModule, new ModuleDirectives(), symbols) with { Replace = true };
        string[] Names(Uri module) => [.. provider.Session.Symbols.MembersOf(module).Select(member => member.Name)];
        var library = SymbolUri.Member(NavalLibRoot, "Mod1");
        _ = await handler.Handle(Lib(Procedure("Gone"), Procedure("Kept")), CancellationToken.None);
        CollectionAssert.AreEquivalent(new[] { "Gone", "Kept" }, Names(library), "premise: it declares both");

        _ = await handler.Handle(Lib(Procedure("Kept")), CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "Kept" }, Names(library));
        CollectionAssert.Contains(Names(SymbolUri.Module(WorkspaceRoot, "Mod1")), "Gone");
    }

    // an interface is held by the class that implements it, as it was composed: as many versions of it after ten definitions as after five.
    [TestMethod]
    public async Task AClassWithAnInterfaceDefinedAgain_KeepsNoMoreVersionsOfItAsItIsDefinedAgain()
    {
        (string Name, string Source)[] modules =
        [
            ("IShip", ModuleWorkspace.ClassModule("IShip", "Public Sub Sail()", "End Sub")),
            ("Boat", ModuleWorkspace.ClassModule("Boat", "Implements IShip", "Public Other As Boat", "Public Mate As IShip",
                "Private Sub IShip_Sail()", "End Sub")),
        ];
        var (provider, handler) = WithClassModules("IShip", "Boat");
        List<int> held = [];
        for (var definition = 1; definition <= 10; definition++)
        {
            Assert.IsEmpty(await DefineAgainAsync(handler, sessionModules: false, modules));
            if (definition % 5 == 0)
            {
                var boat = (VBClassModuleSymbol)ModuleAt(provider, SymbolUri.Module(WorkspaceRoot, "Boat"));
                var classes = ClassesHeldBy(provider, boat);
                Assert.AreEqual(1, classes.Count(found => found.Uri.AbsoluteUri == boat.Uri.AbsoluteUri), "Boat");
                held.Add(classes.Count);
            }
        }

        Assert.AreEqual(held[0], held[1]);
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task TheFirstVersionOfAClassThatNamesItself_IsCollected_OnceItIsDefinedTwiceMore()
    {
        (string Name, string Source)[] modules = [("A", ModuleWorkspace.ClassModule("A", "Public Function M() As A", "Dim x As A", "End Function"))];
        var (provider, handler) = WithClassModules("A");
        var first = await FirstVersionAsync(provider, handler, modules);
        _ = await DefineAgainAsync(handler, sessionModules: false, modules);
        _ = await DefineAgainAsync(handler, sessionModules: false, modules);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.IsFalse(first.IsAlive);
        GC.KeepAlive(provider);
    }

    private static async Task<WeakReference> FirstVersionAsync(EnvironmentSessionProvider provider, DefineSymbolsHandler handler,
        (string Name, string Source)[] modules)
    {
        _ = await DefineAgainAsync(handler, sessionModules: false, modules);
        return VersionNow(provider);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static WeakReference VersionNow(EnvironmentSessionProvider provider) => new(ModuleAt(provider, SymbolUri.Module(WorkspaceRoot, "A")));
    }

    // the types of a referenced project's modules are declared before their members are bound: a class of it that was composed is still the class it was
    // until it is composed again, for whoever reads the type of a declaration in that time.
    [TestMethod]
    public async Task AClassOfAReferencedProject_HasItsMembers_WhileItsTypesAloneAreDeclaredAgain()
    {
        var (provider, handler) = WithOwnModules(OwnMod1);
        var fleet = NavalLibRequest("Fleet", ModuleType.ClassModule, new ModuleDirectives(Exposed: true), Field("Next", "Fleet"), Procedure("Reset"));
        _ = await handler.Handle(fleet, CancellationToken.None);
        var composed = (VBClassModuleSymbol)ModuleAt(provider, SymbolUri.Member(NavalLibRoot, "Fleet"));
        var next = (VBClassType)provider.Session.Symbols.DeclaredIn(composed.Uri).OfType<ITypedSymbol>().Single(member => ((Symbol)member).Name == "Next").ResolvedType;
        Assert.IsTrue(next.Members.Any(member => member.Name == "Reset"), "premise: composed");

        _ = await handler.Handle(fleet with { Replace = true, DeclareTypesOnly = true }, CancellationToken.None);

        Assert.IsTrue(next.Members.Any(member => member.Name == "Reset"));
    }

    // a declared type asks for its class by the composed classes of the session that declared it, and keeps those, not the session.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ASessionWhoseClassesNameEachOther_IsHeldByNothing_OnceItIsLetGoOf()
    {
        var (session, held) = await SessionLetGoOfAsync();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.IsFalse(session.IsAlive);
        CollectionAssert.AreEqual(new[] { "F", "M" }, held.Members.Select(member => member.Name).ToArray(), "the type that was kept");
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static async Task<(WeakReference Session, VBClassType Held)> SessionLetGoOfAsync()
    {
        (string Name, string Source)[] modules =
        [
            ("A", ModuleWorkspace.ClassModule("A", "Public F As B", "Public Function M() As A", "End Function")),
            ("B", ModuleWorkspace.ClassModule("B", "Public F As A")),
        ];
        var (provider, handler) = WithClassModules("A", "B");
        Assert.IsEmpty(await DefineAgainAsync(handler, sessionModules: false, modules));
        var a = (VBClassModuleSymbol)ModuleAt(provider, SymbolUri.Module(WorkspaceRoot, "A"));
        Assert.IsNotEmpty(ClassesHeldBy(provider, a), "premise: its types were read");
        var held = provider.Session.Symbols.DeclaredIn(SymbolUri.Module(WorkspaceRoot, "B")).OfType<ITypedSymbol>().Single(member => ((Symbol)member).Name == "F");
        return (new WeakReference(provider.Session), (VBClassType)held.ResolvedType);
    }

    private static (EnvironmentSessionProvider Provider, DefineSymbolsHandler Handler) WithClassModules(params string[] names)
        => WithOwnModules([.. names.Select(name => ($"src/{name}.cls", name, ModuleType.ClassModule))]);

    private static void AssertNoOtherVersionIsHeld(EnvironmentSessionProvider provider, (string Name, string Source)[] modules)
    {
        var composed = modules.Select(module => (VBClassModuleSymbol)ModuleAt(provider, SymbolUri.Module(WorkspaceRoot, module.Name))).ToArray();
        foreach (var from in composed)
        {
            foreach (var held in ClassesHeldBy(provider, from))
            {
                Assert.IsTrue(composed.Any(current => ReferenceEquals(current, held)), $"{from.Name} holds another version of {held.Name}");
            }
        }
    }

    // every class module symbol that has declarations, reached from a class of the session through what its symbols hold: members, parameters, locals
    // and the types of each.
    private static List<VBClassModuleSymbol> ClassesHeldBy(EnvironmentSessionProvider provider, VBClassModuleSymbol from)
    {
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var classes = new List<VBClassModuleSymbol>();
        var pending = new Queue<object>([from]);
        var declaring = new Queue<Uri>([from.Uri]);
        while (declaring.TryDequeue(out var scope))
        {
            foreach (var declared in provider.Session.Symbols.DeclaredIn(scope))
            {
                pending.Enqueue(declared);
                if (declared.Uri != scope)
                {
                    declaring.Enqueue(declared.Uri);
                }
            }
        }

        void Add(IEnumerable<object> found)
        {
            foreach (var item in found)
            {
                pending.Enqueue(item);
            }
        }

        while (pending.TryDequeue(out var next))
        {
            if (!seen.Add(next))
            {
                continue;
            }

            switch (next)
            {
                case VBClassType type:
                    Add([type.Symbol, .. type.Members]);
                    break;
                case VBArrayType array:
                    Add([array.ItemType]);
                    break;
                case VBUserDefinedType record:
                    Add(record.Fields());
                    break;
                case VBClassModuleSymbol classModule:
                    // the lifecycle interface is the language's, the same for every class.
                    if (classModule.Members.Length > 0 && classModule.Uri.AbsoluteUri != ClassLifecycleInterface.Interface.Uri.AbsoluteUri)
                    {
                        classes.Add(classModule);
                    }

                    Add([.. classModule.Members, .. classModule.DefaultInterfaceMembers, .. classModule.ImplementedInterfaces]);
                    break;
                case VBReturningMemberSymbol returning:
                    Add([returning.ResolvedType, .. returning.Parameters]);
                    break;
                case VBProcedureMemberSymbol procedure:
                    Add([procedure.ResolvedType, .. procedure.Parameters]);
                    break;
                case Symbol symbol:
                    Add([((ITypedSymbol)symbol).ResolvedType]);
                    break;
            }
        }

        return classes;
    }

    private sealed class ReferenceComparer : System.Collections.IComparer
    {
        public static ReferenceComparer Instance { get; } = new();

        public int Compare(object? x, object? y) => ReferenceEquals(x, y) ? 0 : 1;
    }


    private static readonly (string File, string Name, ModuleType Kind) OwnMod1 = ("src/Mod1.bas", "Mod1", ModuleType.StdModule);

    // the session's own modules, of the kinds given: their source is not read.
    private static (EnvironmentSessionProvider Provider, DefineSymbolsHandler Handler) WithOwnModules(
        params (string File, string Name, ModuleType Kind)[] modules)
    {
        var provider = new EnvironmentSessionProvider(
            new RuntimeEnvironmentProfile(Is64Bit: true, 0, 1252, false),
            new MockFileSystem(),
            NullLogger<EnvironmentSessionProvider>.Instance);
        provider.Compose(
            new RDCoreProject { Modules = [.. modules.Select(module => new RDCoreModule { RelativeUri = module.File })] },
            WorkspaceRoot,
            modules.ToDictionary(module => module.File,
                IReadOnlyList<DeclaredModule> (module) => [new DeclaredModule(module.Name, module.Kind, IsBlock: false)]));
        var handler = new DefineSymbolsHandler(provider, Substitute.For<IProjectAnalysisSessions>(), Substitute.For<IErrorDetailsRecorder>(),
            NullLogger<DefineSymbolsHandler>.Instance);
        return (provider, handler);
    }

    // a predeclared class the referenced project exposes has its default instance, a name of the session's: the class's name binds to it, and the members
    // of the class are reached through it.
    [TestMethod]
    public async Task TheDefaultInstanceOfAnExposedPredeclaredClassOfAReferencedProject_IsANameOfTheSession()
    {
        var (provider, handler) = WithOwnModules(OwnMod1);
        var mod1 = provider.Session.Symbols.TryGetModule("Mod1", out var own) ? own! : throw new AssertFailedException("Mod1");

        var fleet = await handler.Handle(
            NavalLibRequest("Fleet", ModuleType.ClassModule, new ModuleDirectives(PredeclaredId: true, Exposed: true), Procedure("Reset")),
            CancellationToken.None);

        Assert.AreEqual(4, fleet.Defined, "the project, the class, its default instance and its procedure");
        var instance = provider.Session.Symbols.Resolver.ResolveValue("Fleet", ScopeKind.Module, mod1.Uri).Symbol as VBPredeclaredInstanceSymbol;
        Assert.IsNotNull(instance, "the class's name binds to its default instance");
        Assert.AreEqual("NavalLib", instance.GetProperty(SymbolProperties.Library));
        Assert.AreEqual(SymbolUri.Member(NavalLibRoot, "Fleet"), instance.ClassModule.Uri);
    }

    // the session's own predeclared class of the same name keeps the name, as the session's own module does; the referenced one's default instance is
    // another variable beside it.
    [TestMethod]
    public async Task TheSessionsOwnDefaultInstance_ShadowsAReferencedProjectsOfTheSameName()
    {
        var (provider, handler) = WithOwnModules(OwnMod1, ("src/Board.cls", "Board", ModuleType.ClassModule));
        var predeclared = new ModuleDirectives(PredeclaredId: true, Exposed: true);
        await handler.Handle(
            Request() with { ModuleName = "Board", ModuleType = ModuleType.ClassModule, Directives = predeclared }, CancellationToken.None);
        var mod1 = provider.Session.Symbols.TryGetModule("Mod1", out var own) ? own! : throw new AssertFailedException("Mod1");

        var library = await handler.Handle(
            NavalLibRequest("Board", ModuleType.ClassModule, predeclared, Procedure("Reset")), CancellationToken.None);

        Assert.AreEqual(4, library.Defined, "the project, the class, its default instance and its procedure: none takes the place of the session's own");
        var resolution = provider.Session.Symbols.Resolver.ResolveValue("Board", ScopeKind.Module, mod1.Uri);
        var bound = resolution.Symbol as VBPredeclaredInstanceSymbol;
        Assert.IsNotNull(bound, $"{resolution.Symbol?.Uri} {resolution.ErrorCode}");
        Assert.IsNull(bound.GetProperty(SymbolProperties.Library), "the session's own default instance");
        Assert.AreEqual(SymbolUri.Member(WorkspaceRoot, "Board"), bound.ClassModule.Uri);
    }

    // a class sent again as no longer predeclared, or no longer exposed, has no default instance in the session; one that still is keeps its own.
    [TestMethod]
    [DataRow(false, true, DisplayName = "no longer predeclared")]
    [DataRow(true, false, DisplayName = "no longer exposed")]
    public async Task AReferencedClassThatNoLongerHasADefaultInstance_LeavesNoneInTheSession(bool predeclared, bool exposed)
    {
        var (provider, handler) = WithOwnModules(OwnMod1);
        var mod1 = provider.Session.Symbols.TryGetModule("Mod1", out var own) ? own! : throw new AssertFailedException("Mod1");
        await handler.Handle(
            NavalLibRequest("Fleet", ModuleType.ClassModule, new ModuleDirectives(PredeclaredId: true, Exposed: true)), CancellationToken.None);
        var before = provider.Session.Symbols.Resolver.ResolveValue("Fleet", ScopeKind.Module, mod1.Uri).Symbol;
        await handler.Handle(
            NavalLibRequest("Fleet", ModuleType.ClassModule, new ModuleDirectives(PredeclaredId: true, Exposed: true)) with { Replace = true },
            CancellationToken.None);
        Assert.AreSame(before, provider.Session.Symbols.Resolver.ResolveValue("Fleet", ScopeKind.Module, mod1.Uri).Symbol, "sent again, it stays");

        await handler.Handle(
            NavalLibRequest("Fleet", ModuleType.ClassModule, new ModuleDirectives(PredeclaredId: predeclared, Exposed: exposed)) with { Replace = true },
            CancellationToken.None);

        Assert.IsNotInstanceOfType<VBPredeclaredInstanceSymbol>(provider.Session.Symbols.Resolver.ResolveValue("Fleet", ScopeKind.Module, mod1.Uri).Symbol);
    }

    // a request that names its module only means the session's own module of that name: a standard module of the session's composes nothing, and the
    // referenced project's class of the same name keeps what its own request composed.
    [TestMethod]
    public async Task TheSessionsOwnStandardModule_NamedOnly_DoesNotComposeAReferencedClassOfTheSameName()
    {
        var (provider, handler) = WithOwnModules(OwnMod1, ("src/Fleet.bas", "Fleet", ModuleType.StdModule));
        var libraryUri = SymbolUri.Member(NavalLibRoot, "Fleet");
        var library = NavalLibRequest("Fleet", ModuleType.ClassModule, new ModuleDirectives(Exposed: true), Procedure("Reset"));
        await handler.Handle(library with { ImplementedInterfaceNames = ["IShip"] }, CancellationToken.None);
        var symbols = provider.Session.Symbols;
        Assert.IsTrue(symbols.TryGetModule(libraryUri, out var composed) && composed is VBClassModuleSymbol);
        CollectionAssert.AreEqual(new[] { "IShip" }, ((VBClassModuleSymbol)composed).ImplementedInterfaceNames.ToArray(),
            "premise: its own request composed it");
        Assert.IsTrue(symbols.TryGetModule("Fleet", out var own) && own is not VBClassModuleSymbol, "premise: the session's own Fleet is a standard module");

        await handler.Handle(Request(Procedure("Run")) with { ModuleName = "Fleet" }, CancellationToken.None);

        Assert.IsTrue(symbols.TryGetModule(libraryUri, out var after));
        CollectionAssert.AreEqual(new[] { "IShip" }, ((VBClassModuleSymbol)after).ImplementedInterfaceNames.ToArray());
    }

    // the modules, whose texts are given, defined again in the session and their code loaded, as the language server does it: what their code failed with.
    private static async Task<string[]> DefineAgainAsync(DefineSymbolsHandler handler, bool sessionModules, params (string Name, string Source)[] modules)
    {
        var errors = new List<string>();
        foreach (var request in RequestsOf(modules))
        {
            var defined = await handler.Handle(request with { SessionModule = sessionModules }, CancellationToken.None);
            errors.AddRange(defined.CodeErrors.Select(error => $"{request.ModuleName}: {error}"));
        }

        return [.. errors];
    }

    // what the language server sends to define the modules again, in the order it sends it.
    private static IReadOnlyList<DefineSymbolsParams> RequestsOf(params (string Name, string Source)[] modules)
    {
        ParsedModule[] parsed = [.. modules.Select(module =>
        {
            var parse = new RDCore.Parsing.ModuleParser().Parse(new Uri(WorkspaceRoot, $"src/{module.Name}.bas"), module.Source);
            Assert.IsTrue(parse.IsSuccess, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));
            return new ParsedModule(SymbolUri.Module(WorkspaceRoot, module.Name), module.Name, ModuleKinds.Of(parse, path: null), parse);
        })];
        var resolver = WorkspaceSymbolResolver.Compose(
            WorkspaceRoot, parsed.Select(module => (module.Uri, module.Kind, module.Parse)), new IntrinsicSymbolResolver(), true);

        return [.. SessionDefinitions.Of(WorkspaceRoot, parsed, resolver, ImplicitDeclarationScope.Procedure, replace: true)
            .Select(definition => definition.ToRequest()).OfType<DefineSymbolsParams>()];
    }

    private static VBModuleSymbol ModuleAt(EnvironmentSessionProvider provider, Uri uri)
        => provider.Session.Symbols.TryGetModule(uri, out var module) ? module : throw new AssertFailedException($"no module at {uri}");

    private static (EnvironmentSessionProvider Provider, DefineSymbolsHandler Handler) WithStandardModules(params string[] names)
        => WithOwnModules([.. names.Select(name => ($"src/{name}.bas", name, ModuleType.StdModule))]);

    private static string Module(string name, params string[] lines) => ModuleWorkspace.StandardModule(name, lines);

    // the type the session has a Type of a module declared as.
    private static VBUserDefinedTypeMemberSymbol TypeIn(EnvironmentSessionProvider provider, string module, string name)
        => provider.Session.Symbols.DeclaredIn(SymbolUri.Module(WorkspaceRoot, module)).OfType<VBUserDefinedTypeMemberSymbol>().Single(type => type.Name == name);

    private static VBModuleFieldVariableMemberSymbol VariableIn(EnvironmentSessionProvider provider, string module)
        => provider.Session.Symbols.DeclaredIn(SymbolUri.Module(WorkspaceRoot, module)).OfType<VBModuleFieldVariableMemberSymbol>().Single();

    // every field a type has, at any depth, as Record.Field: the name of its type, or of its elements'.
    private static IEnumerable<string> FieldsOf(VBType type) => type switch
    {
        VBArrayType array => FieldsOf(array.ItemType),
        VBUserDefinedType record => record.Fields().SelectMany(field =>
            FieldsOf(field.ResolvedType).Prepend($"{record.Name}.{field.Name}: {TypeNameOf(field.ResolvedType)}")),
        _ => [],
    };

    private static string TypeNameOf(VBType type) => type switch
    {
        VBArrayType array => TypeNameOf(array.ItemType),
        VBUnresolvedType => "unresolved",
        _ => type.Name,
    };

    // the types of every module are bound with the first module's declarations: its variable has the fields of its Type at any depth, and a Private Enum is the
    // one of the module that declares the Type. A name that is not a type's is reported by its own module.
    [TestMethod]
    public async Task TheTypesOfEveryModule_AreBound_BeforeTheVariablesOfTheFirst()
    {
        var (provider, handler) = WithStandardModules("Mod1", "Shapes", "Points");
        var requests = RequestsOf(
            ("Mod1", Module("Mod1", "Private Enum Kind", "    A = 1", "End Enum", "Public R() As Item")),
            ("Shapes", Module("Shapes", "Public Type Item", "    P(0 To 1) As Point", "    K As Kind", "End Type", "Public Type Lost", "    M As Missing", "End Type",
                "Private Enum Kind", "    B = 1", "End Enum")),
            ("Points", Module("Points", "Public Type Point", "    K As Kind", "End Type", "Private Enum Kind", "    C = 1", "End Enum")));
        foreach (var request in requests.Where(request => request.DeclareTypesOnly))
        {
            _ = await handler.Handle(request, CancellationToken.None);
        }

        var first = await handler.Handle(requests.Single(request => !request.DeclareTypesOnly && !request.CodeOnly && request.ModuleName == "Mod1"), CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "Item.P: Point", "Point.K: Kind", "Item.K: Kind" }, FieldsOf(VariableIn(provider, "Mod1").ResolvedType).ToArray());
        foreach (var (module, name) in new[] { ("Shapes", "Item"), ("Points", "Point") })
        {
            var kind = (VBEnumType)TypeIn(provider, module, name).Members.Single(field => field.Name == "K").ResolvedType;
            Assert.AreEqual(SymbolUri.Module(WorkspaceRoot, module).AbsoluteUri, kind.Symbol.ParentUri.AbsoluteUri, $"the Kind of {name} is its module's");
        }

        Assert.IsEmpty(first.UnresolvedTypeNames, "Missing is a name of another module");
        var shapes = await handler.Handle(requests.Single(request => !request.DeclareTypesOnly && !request.CodeOnly && request.ModuleName == "Shapes"), CancellationToken.None);
        CollectionAssert.AreEqual(new[] { "Missing" }, shapes.UnresolvedTypeNames.ToArray());
    }

    // a Type that contains itself through an array, on its own or by way of a Type of another module: binding it ends, and its field is of the Type it names.
    [TestMethod]
    [DataRow("Kids() As Node", "Node", DisplayName = "directly")]
    [DataRow("Kids() As Branch", "Branch", DisplayName = "through a Type of another module")]
    public async Task ATypeThatContainsItselfThroughAnArray_IsBound(string field, string of)
    {
        var (provider, handler) = WithStandardModules("Mod1", "Nodes", "Branches");

        var errors = await DefineAgainAsync(handler, sessionModules: false,
            ("Mod1", Module("Mod1", "Public Root As Node")),
            ("Nodes", Module("Nodes", "Public Type Node", $"    {field}", "End Type")),
            ("Branches", Module("Branches", "Public Type Branch", "    Nodes() As Node", "End Type")));

        Assert.IsEmpty(errors, string.Join("; ", errors));
        Assert.AreEqual($"Node.Kids: {of}", FieldsOf(VariableIn(provider, "Mod1").ResolvedType).First());
    }

    // a shell's own program is defined by one request, which no request for its types alone comes before: its Types have their fields at any depth the first
    // time, declared before the Types and the Enum they name.
    [TestMethod]
    public async Task TheTypesOfAShellsProgram_AreBound_TheFirstTimeItIsDefined()
    {
        var (provider, handler) = WithOwnModules();
        var program = RequestsOf(("Mod1", Module("Mod1", "Public Type Outer", "    M As Middle", "End Type", "Public Type Middle", "    I As Inner", "End Type",
            "Public Type Inner", "    K As Kind", "End Type", "Public Enum Kind", "    A = 1", "End Enum", "Public R As Outer")))
            .Single(request => !request.DeclareTypesOnly && !request.CodeOnly);

        _ = await handler.Handle(program with { SessionModule = true }, CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "Outer.M: Middle", "Middle.I: Inner", "Inner.K: Kind" }, FieldsOf(VariableIn(provider, "Mod1").ResolvedType).ToArray());
    }

    // a variable declared as it was keeps its storage, and with it what it holds, whichever module its Type's fields are of.
    [TestMethod]
    public async Task ModulesSentAgainAsTheyWere_ReplaceNoStorage()
    {
        (string, string)[] modules =
        [
            ("Mod1", Module("Mod1", "Public R As Item")),
            ("Shapes", Module("Shapes", "Public Type Item", "    P As Point", "    Ps(0 To 1) As Point", "End Type")),
            ("Points", Module("Points", "Public Type Point", "    X As Long", "End Type")),
        ];
        var (provider, handler) = WithStandardModules("Mod1", "Shapes", "Points");
        _ = await DefineAgainAsync(handler, sessionModules: false, modules);
        var symbols = (RDCore.Runtime.Execution.SessionSymbols)provider.Session.Symbols;
        Assert.IsTrue(symbols.TryGetSessionCell(VariableIn(provider, "Mod1"), out var before), "premise: the variable has storage");

        _ = await DefineAgainAsync(handler, sessionModules: false, modules);

        Assert.IsTrue(symbols.TryGetSessionCell(VariableIn(provider, "Mod1"), out var after));
        Assert.AreSame(before, after);
        Assert.IsEmpty(symbols.ValuesReset);
    }

    // an edit of a Type, whose module alone is sent again, is one of the Types of other modules that have a field of it, listed before it or after.
    [TestMethod]
    [DataRow("Shapes", "Points", DisplayName = "listed after the Type that names it")]
    [DataRow("Points", "Shapes", DisplayName = "listed before the Type that names it")]
    public async Task ATypeGivenAnotherField_HasIt_InATypeOfAModuleThatIsNotSentAgain(string first, string second)
    {
        (string Name, string Source)[] Modules(params string[] added) =>
        [
            .. new[]
            {
                ("Shapes", Module("Shapes", "Public Type Item", "    P As Point", "End Type")),
                ("Points", Module("Points", ["Public Type Point", "    X As Long", .. added, "End Type"])),
            }.OrderBy(module => module.Item1 == first ? 0 : 1),
        ];
        var (provider, handler) = WithStandardModules(first, second);
        _ = await DefineAgainAsync(handler, sessionModules: false, Modules());

        foreach (var request in RequestsOf(Modules("    Y As Long")).Where(request => request.ModuleName == "Points"))
        {
            _ = await handler.Handle(request, CancellationToken.None);
        }

        CollectionAssert.AreEqual(new[] { "Item.P: Point", "Point.X: Long", "Point.Y: Long" },
            FieldsOf(DeclaredTypes.Of(TypeIn(provider, "Shapes", "Item"))!).ToArray());
        var field = provider.Session.Symbols.DeclaredIn(SymbolUri.Module(WorkspaceRoot, "Shapes")).OfType<VBUserDefinedTypeFieldSymbol>().Single();
        CollectionAssert.AreEqual(new[] { "Point.X: Long", "Point.Y: Long" }, FieldsOf(field.ResolvedType).ToArray(), "the field's own symbol");
    }

    // Points is edited and sent again alone, so Mod1's array still names the Type as it was: its elements are of the Type as it is now.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AnArrayOfATypeOfAModuleSentAgain_HasElementsOfTheTypeAsItIsNow(VBExecutionEngine engine)
    {
        var (_, output) = await RunMod1AfterPointsIsSentAgainAsync(engine,
            points: ["Public Type Point", "    X As Long", "End Type"],
            edited: ["Public Type Point", "    X As Long", "    Y As Long", "End Type"],
            mod1: ["Public Sub Main()", "    Dim a(1 To 1) As Point", "    Debug.Print LenB(a(1))", "End Sub"]);

        CollectionAssert.AreEqual(new[] { "8" }, output);
    }

    // the same edit, of the order of the fields: compiled code of Mod1 writes a field where a procedure of Points reads it.
    [TestMethod]
    public async Task ACompiledRecordOfATypeOfAModuleSentAgain_HasItsFieldsWhereTheTypeNowHasThem()
    {
        CompiledExecutionTests.RequirePayloads();
        string[] xOf = ["Public Function XOf(p As Point) As Long", "    XOf = p.X", "End Function"];

        var (provider, output) = await RunMod1AfterPointsIsSentAgainAsync(VBExecutionEngine.Compiled,
            points: ["Public Type Point", "    X As Long", "End Type", .. xOf],
            edited: ["Public Type Point", "    Y As Long", "    X As Long", "End Type", .. xOf],
            mod1: ["Public Sub Main()", "    Dim p As Point", "    p.X = 5", "    Debug.Print XOf(p); p.X", "End Sub"]);

        CollectionAssert.AreEqual(new[] { "5  5" }, output);
        Assert.IsNotNull(CompiledExecutionTests.ByName(provider)["Main"].Body, "premise: Main ran compiled");
    }

    // Points and Mod1 are defined, then Points alone is sent again as edited, and Mod1.Main runs: what it printed.
    private static async Task<(EnvironmentSessionProvider Provider, string[] Output)> RunMod1AfterPointsIsSentAgainAsync(
        VBExecutionEngine engine, string[] points, string[] edited, string[] mod1)
    {
        using var running = RDCore.Runtime.Compiled.CompiledExecution.Running(engine);
        var source = Module("Mod1", mod1);
        var (provider, handler) = WithStandardModules("Points", "Mod1");
        Assert.IsEmpty(await DefineAgainAsync(handler, sessionModules: false, ("Points", Module("Points", points)), ("Mod1", source)));
        foreach (var request in RequestsOf(("Points", Module("Points", edited)), ("Mod1", source)).Where(request => request.ModuleName == "Points"))
        {
            Assert.IsEmpty((await handler.Handle(request, CancellationToken.None)).CodeErrors);
        }

        var parse = new RDCore.Parsing.ModuleParser().Parse(new Uri(WorkspaceRoot, "src/Mod1.bas"), source);
        var result = await new HostExecuteHandler(provider, Substitute.For<IErrorDetailsRecorder>(), NullLogger<HostExecuteHandler>.Instance)
            .Handle(new HostExecuteParams
            {
                Json = PlatformJson.Serialize(new HostExecutePayload(SymbolUri.Module(WorkspaceRoot, "Mod1"), parse)),
                ModuleName = "Mod1",
                EntryPoint = "Main",
            }, CancellationToken.None);

        Assert.AreEqual(ExecutionOutcome.Completed, result.Outcome, $"{result.ErrorMessage} {string.Join("; ", result.Diagnostics ?? [])}");
        return (provider, [.. result.Output.Select(line => line.Trim())]);
    }

    // while a program waits, a module sent again, for an edit of its code, is not an edit of the Types of the others: none of them is held, and a held one
    // would refuse to resume the program.
    [TestMethod]
    public async Task WhileAProgramIsInProgress_AModuleSentAgain_IsNoEditOfTheTypesOfTheOthers()
    {
        (string Name, string Source)[] modules =
        [
            ("Kinds", Module("Kinds", "Public Enum Kind", "    A = 1", "End Enum")),
            ("Shapes", Module("Shapes", "Public Type Item", "    P As Point", "End Type")),
            ("Points", Module("Points", "Public Type Point", "    K As Kind", "End Type")),
            ("Mod1", Module("Mod1", "Public R As Item")),
        ];
        var (provider, handler) = WithStandardModules("Kinds", "Shapes", "Points", "Mod1");
        _ = await DefineAgainAsync(handler, sessionModules: false, modules);
        provider.Session.Symbols.HoldsStoredValues = true;

        foreach (var request in RequestsOf(modules).Where(request => request.ModuleName == "Mod1" && !request.CodeOnly))
        {
            _ = await handler.Handle(request, CancellationToken.None);
        }

        Assert.IsEmpty(provider.Session.Symbols.HeldDefinitions);
    }

    // while a program waits, Mod1 is written against a class the program has not, and the class is then given a member Mod1 does not write: every module is
    // defined again, and the code of the class alone is loaded again. Once the program is over, Mod1 is loaded with the class, as in a new session.
    [TestMethod]
    [DataRow(false, DisplayName = "a class the project gained")]
    [DataRow(true, DisplayName = "a module that was given a class header")]
    public async Task ACodeRequestOlderThanTheDefinitions_IsMadeAfterThem_OnceTheProgramIsOver(bool ofAnotherKind)
    {
        var mod1 = Module("Mod1", "Option Explicit", "Public Sub Uses()", "    Dim One As Added", "    Set One = New Added", "    One.Hello",
            "    With New Added", "        .Hello", "    End With", "End Sub");
        var added = ModuleWorkspace.ClassModule("Added", "Public Sub Hello()", "End Sub");
        var edited = ModuleWorkspace.ClassModule("Added", "Public Sub Hello()", "End Sub", "Public Sub Bye()", "End Sub");
        var (fresh, freshHandler) = WithOwnModules(OwnMod1, ("src/Added.cls", "Added", ModuleType.ClassModule));
        Assert.IsEmpty(await DefineAgainAsync(freshHandler, sessionModules: false, ("Mod1", mod1), ("Added", edited)), "premise: a new session loads both");
        const string Empty = "Option Explicit\r\n";
        var (provider, handler) = ofAnotherKind ? WithOwnModules(OwnMod1, ("src/Added.bas", "Added", ModuleType.StdModule)) : WithOwnModules(OwnMod1);
        _ = await DefineAgainAsync(handler, sessionModules: false, ofAnotherKind ? [("Mod1", Empty), ("Added", Empty)] : [("Mod1", Empty)]);

        HeldDefinitions.Hold(provider.Session);
        if (!ofAnotherKind)
        {
            // the class as the project says it is, before anything is defined in it.
            var project = WithOwnModules(("src/Added.cls", "Added", ModuleType.ClassModule)).Provider;
            HeldDefinitions.Added(provider.Session, ModuleAt(project, SymbolUri.Module(WorkspaceRoot, "Added")));
        }

        _ = await DefineAgainAsync(handler, sessionModules: false, ("Mod1", mod1), ("Added", added));
        foreach (var request in RequestsOf(("Mod1", mod1), ("Added", edited)).Where(request => !(request.CodeOnly && request.ModuleName == "Mod1")))
        {
            _ = await handler.Handle(request, CancellationToken.None);
        }

        _ = HeldDefinitions.Release(provider.Session);

        Assert.IsEmpty(HeldDefinitions.FailedToLoad(provider.Session), string.Join("; ", HeldDefinitions.FailedToLoad(provider.Session)));
        Assert.AreEqual(await ModelOfMod1Async(fresh), await ModelOfMod1Async(provider));

        static async Task<string> ModelOfMod1Async(EnvironmentSessionProvider provider)
            => PlatformJson.Serialize((await ModuleWorkspace.SemanticsAsync(provider)).Modules.Single(module => SymbolUri.ModuleNameOf(module.Module) == "Mod1"));
    }

    // a file opened empty is a standard module; pasted a class into, it is a class: its code names Me, and the code of another module, which is defined
    // before it, names it as a type and makes an object of it.
    [TestMethod]
    [DataRow(false, DisplayName = "a module of the project")]
    [DataRow(true, DisplayName = "a module of a document of no project")]
    public async Task AModuleGivenAClassHeader_IsAClassOfTheSession(bool ofNoProject)
    {
        const string Uses = "Attribute VB_Name = \"Mod1\"\r\nPublic Last As Foo\r\nPublic Sub Run()\r\n    Set Last = New Foo\r\nEnd Sub\r\n";
        var pasted = ModuleWorkspace.ClassModule("Foo", "Public Function Self() As Foo", "    Set Self = Me", "End Function");
        var (provider, handler) = ofNoProject ? WithOwnModules() : WithOwnModules(OwnMod1, ("src/Foo.bas", "Foo", ModuleType.StdModule));
        _ = await DefineAgainAsync(handler, ofNoProject, ("Mod1", "Option Explicit\r\n"), ("Foo", "Option Explicit\r\n"));
        Assert.IsNotInstanceOfType<VBClassModuleSymbol>(ModuleAt(provider, SymbolUri.Module(WorkspaceRoot, "Foo")), "premise: it has no header yet");

        var errors = await DefineAgainAsync(handler, ofNoProject, ("Mod1", Uses), ("Foo", pasted));

        Assert.IsEmpty(errors, string.Join("; ", errors));
        Assert.IsInstanceOfType<VBClassModuleSymbol>(ModuleAt(provider, SymbolUri.Module(WorkspaceRoot, "Foo")));
    }

    [TestMethod]
    public async Task AClassThatLosesItsHeader_IsAStandardModule_WithNoDefaultInstanceAndNoMe()
    {
        const string Code = "Attribute VB_Name = \"Foo\"\r\nAttribute VB_PredeclaredId = True\r\nPrivate Own As Object\r\n"
            + "Public Sub Keep()\r\n    Set Own = Me\r\nEnd Sub\r\n";
        const string Header = "VERSION 1.0 CLASS\r\nBEGIN\r\n  MultiUse = -1  'True\r\nEND\r\n";
        var (provider, handler) = WithOwnModules(OwnMod1, ("src/Foo.cls", "Foo", ModuleType.ClassModule));
        var mod1 = ModuleAt(provider, SymbolUri.Module(WorkspaceRoot, "Mod1")).Uri;
        Symbol? Named() => provider.Session.Symbols.Resolver.ResolveValue("Foo", ScopeKind.Module, mod1).Symbol;
        Assert.IsEmpty(await DefineAgainAsync(handler, sessionModules: false, ("Foo", Header + Code)), "premise: the class loads");
        Assert.IsInstanceOfType<VBPredeclaredInstanceSymbol>(Named(), "premise: the class has a default instance");

        var errors = await DefineAgainAsync(handler, sessionModules: false, ("Foo", Code));

        Assert.IsNotInstanceOfType<VBClassModuleSymbol>(ModuleAt(provider, SymbolUri.Module(WorkspaceRoot, "Foo")));
        Assert.IsNotInstanceOfType<VBPredeclaredInstanceSymbol>(Named());
        Assert.IsNotEmpty(errors, "a standard module has no Me");
    }

    // what the module declared as what it was is not declared by what it is now: nothing of the first is left beside the second.
    [TestMethod]
    [DataRow(ModuleType.StdModule, ModuleType.ClassModule, false, DisplayName = "the project's, to a class")]
    [DataRow(ModuleType.ClassModule, ModuleType.StdModule, false, DisplayName = "the project's, from a class")]
    [DataRow(ModuleType.StdModule, ModuleType.ClassModule, true, DisplayName = "a referenced project's, to a class")]
    [DataRow(ModuleType.ClassModule, ModuleType.StdModule, true, DisplayName = "a referenced project's, from a class")]
    public async Task AModuleOfAnotherKind_LeavesNothingOfWhatItWas(ModuleType was, ModuleType becomes, bool referenced)
    {
        var (provider, handler) = referenced ? WithOwnModules(OwnMod1) : WithOwnModules(OwnMod1, ("src/Fleet.bas", "Fleet", was));
        var uri = referenced ? SymbolUri.Member(NavalLibRoot, "Fleet") : SymbolUri.Module(WorkspaceRoot, "Fleet");
        var exposed = new ModuleDirectives(Exposed: true);
        DefineSymbolsParams Fleet(ModuleType kind, params SymbolDescriptor[] symbols) => (referenced
            ? NavalLibRequest("Fleet", kind, exposed, symbols)
            : Request(symbols) with { ModuleName = "Fleet", ModuleUri = uri, ModuleType = kind, Directives = exposed }) with { Replace = true };
        await handler.Handle(Fleet(was, Procedure("Old"), Field("Count", "Long")), CancellationToken.None);
        Assert.AreEqual(was == ModuleType.ClassModule, ModuleAt(provider, uri) is VBClassModuleSymbol, "premise: what it was");

        await handler.Handle(Fleet(becomes, Procedure("Fresh")), CancellationToken.None);

        Assert.AreEqual(becomes == ModuleType.ClassModule, ModuleAt(provider, uri) is VBClassModuleSymbol);
        var declared = provider.Session.Symbols.DeclaredIn(uri).Select(symbol => symbol.Name).ToArray();
        CollectionAssert.Contains(declared, "Fresh");
        CollectionAssert.DoesNotContain(declared, "Old");
        CollectionAssert.DoesNotContain(declared, "Count");
    }

    // the project says what a document module is, and its text does not: exported with no header, it reads as a standard module.
    [TestMethod]
    public async Task ADocumentModule_StaysOne_WhateverKindItIsSentAs()
    {
        var provider = new EnvironmentSessionProvider(
            new RuntimeEnvironmentProfile(Is64Bit: true, 0, 1252, false),
            new MockFileSystem(),
            NullLogger<EnvironmentSessionProvider>.Instance);
        provider.Compose(
            new RDCoreProject { Modules = [new RDCoreModule { RelativeUri = "src/Sheet1.doccls", Super = DocClassType.ExcelWorksheet }] }, WorkspaceRoot);
        var handler = new DefineSymbolsHandler(provider, Substitute.For<IProjectAnalysisSessions>(), Substitute.For<IErrorDetailsRecorder>(),
            NullLogger<DefineSymbolsHandler>.Instance);

        await handler.Handle(Request(Procedure("Go")) with { ModuleName = "Sheet1", ModuleType = ModuleType.StdModule }, CancellationToken.None);

        Assert.IsTrue(ModuleAt(provider, SymbolUri.Module(WorkspaceRoot, "Sheet1")) is VBClassModuleSymbol { IsDocument: true });
    }

    private sealed class RecordingLogger : Microsoft.Extensions.Logging.ILogger<DefineSymbolsHandler>
    {
        public List<(Microsoft.Extensions.Logging.LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }

    [TestMethod]
    public async Task AModuleItRefusesTheSameWay_EachTimeItIsSent_IsLoggedOnce_AndOnceAgainWhenItLoads()
    {
        // a standard module that names Me, sent as an editor sends it - at every edit.
        var logger = new RecordingLogger();
        var handler = NewHandler(logger: logger);
        await handler.Handle(Request(Procedure("Foo")), CancellationToken.None);

        DefineSymbolsParams Code(string body) => Request() with
        {
            CodeOnly = true,
            ParseResultJson = PlatformJson.Serialize(new RDCore.Parsing.ModuleParser().Parse(new Uri("file:///c:/ws/src/Mod1.bas"), $"Public Sub Foo()\r\n{body}\r\nEnd Sub\r\n")),
        };

        for (var edit = 0; edit < 3; edit++)
        {
            Assert.AreNotEqual(0, (await handler.Handle(Code("    Debug.Print TypeName(Me)"), CancellationToken.None)).CodeErrors.Count);
        }

        Assert.AreEqual(1, logger.Entries.Count(entry => entry.Level == Microsoft.Extensions.Logging.LogLevel.Warning && entry.Message.Contains("was not loaded")),
            string.Join("\n", logger.Entries.Select(entry => entry.Message)));

        Assert.AreEqual(0, (await handler.Handle(Code("    Debug.Print 1"), CancellationToken.None)).CodeErrors.Count);
        Assert.AreEqual(1, logger.Entries.Count(entry => entry.Message.Contains("loads again")));
    }

    private static DefineSymbolsParams CodeOf(string module, bool declareTypesOnly = false) => Request() with
    {
        ModuleName = module,
        CodeOnly = !declareTypesOnly,
        DeclareTypesOnly = declareTypesOnly,
        ParseResultJson = PlatformJson.Serialize(
            new RDCore.Parsing.ModuleParser().Parse(new Uri($"file:///c:/ws/src/{module}.bas"), "Public Sub Foo()\r\nEnd Sub\r\n")),
    };

    private static List<string> MissingModuleWarnings(RecordingLogger logger, string module)
        => [.. logger.Entries
            .Where(entry => entry.Level == Microsoft.Extensions.Logging.LogLevel.Warning && entry.Message.StartsWith($"{module} was not loaded"))
            .Select(entry => entry.Message)];

    private static void AssertNoWarnings(RecordingLogger logger)
        => Assert.IsEmpty(logger.Entries.Where(entry => entry.Level >= Microsoft.Extensions.Logging.LogLevel.Warning),
            string.Join("\n", logger.Entries.Select(entry => entry.Message)));

    // the code of a module the session does not have is not analyzed or run, which nothing else says: it is said once for each module.
    [TestMethod]
    public async Task TheCodeOfAModuleTheSessionDoesNotHave_IsWarnedOfOnce_ForEachModule()
    {
        var logger = new RecordingLogger();
        var handler = NewHandler(logger: logger);
        string[] sent = ["Ghost", "Phantom", "Ghost", "Phantom", "Ghost"];

        foreach (var module in sent)
        {
            var result = await handler.Handle(CodeOf(module), CancellationToken.None);
            Assert.AreEqual(0, result.CodeErrors.Count, "it still loads nothing, and refuses nothing");
        }

        foreach (var module in sent.Distinct())
        {
            Assert.HasCount(1, MissingModuleWarnings(logger, module), string.Join("\n", logger.Entries.Select(entry => entry.Message)));
        }

        StringAssert.Contains(MissingModuleWarnings(logger, "Ghost")[0], "no module of that name");
    }

    // what the request says it does not load: the phase that declares types alone reads no code, whatever it carries.
    [TestMethod]
    public async Task ARequestThatDeclaresTypesAlone_ForAModuleTheSessionDoesNotHave_WarnsOfNothing()
    {
        var logger = new RecordingLogger();

        await NewHandler(logger: logger).Handle(CodeOf("Ghost", declareTypesOnly: true), CancellationToken.None);

        AssertNoWarnings(logger);
    }

    // a request that has no code to load is not one that finds its module missing.
    [TestMethod]
    public async Task ARequestWithoutAParse_ForAModuleTheSessionDoesNotHave_WarnsOfNothing()
    {
        var logger = new RecordingLogger();

        await NewHandler(logger: logger).Handle(Request(Procedure("Foo")) with { ModuleName = "Ghost" }, CancellationToken.None);

        AssertNoWarnings(logger);
    }

    [TestMethod]
    public async Task AModuleThatLoads_AndIsThenMissingAgain_IsWarnedOfAgain()
    {
        var logger = new RecordingLogger();
        var provider = new EnvironmentSessionProvider(
            new RuntimeEnvironmentProfile(Is64Bit: true, 0, 1252, false),
            new MockFileSystem(),
            NullLogger<EnvironmentSessionProvider>.Instance);
        provider.Compose(new RDCoreProject { Modules = [new RDCoreModule { RelativeUri = "src/Mod1.bas" }] }, WorkspaceRoot);
        var handler = new DefineSymbolsHandler(
            provider, Substitute.For<RDCore.Runtime.Support.Host.IProjectAnalysisSessions>(), Substitute.For<IErrorDetailsRecorder>(), logger);

        await handler.Handle(CodeOf("Ghost"), CancellationToken.None);
        Assert.HasCount(1, MissingModuleWarnings(logger, "Ghost"), "premise: missing the first time");

        await handler.Handle(Request(Procedure("Foo")) with { ModuleName = "Ghost", SessionModule = true }, CancellationToken.None);
        await handler.Handle(CodeOf("Ghost"), CancellationToken.None);
        Assert.AreEqual(1, logger.Entries.Count(entry => entry.Message == "Ghost loads again."), "premise: it loaded");

        Assert.IsTrue(provider.Session.Symbols.TryGetModule("Ghost", out var ghost));
        Assert.IsTrue(provider.Session.Symbols.TryUndefine(ghost, ghost.ScopeKind));
        Assert.IsFalse(provider.Session.Symbols.TryGetModule("Ghost", out _), "premise: missing again");

        await handler.Handle(CodeOf("Ghost"), CancellationToken.None);
        await handler.Handle(CodeOf("Ghost"), CancellationToken.None);

        Assert.HasCount(2, MissingModuleWarnings(logger, "Ghost"), string.Join("\n", logger.Entries.Select(entry => entry.Message)));
    }
}
