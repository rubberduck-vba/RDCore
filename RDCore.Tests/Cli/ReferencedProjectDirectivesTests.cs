using System.IO.Abstractions.TestingHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RDCore.CLI.Host.Handlers;
using RDCore.LanguageServer.Symbols;
using RDCore.Parsing;
using RDCore.Runtime.Support.Host;
using RDCore.Runtime.Support.Host.Handlers;
using RDCore.Runtime.Semantics;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Workspace;
using RDCore.Symbols;
using RDCore.Tests.Platform;

namespace RDCore.Tests.Cli;

/// <summary>
/// MS-VBAL §3.4.1: a module of a project the session's project references is defined with the conditional-compilation constants of its own project, read
/// through <see cref="RDCore.Runtime.Semantics.Precompiler.ProjectConditionalConstants"/>: the branch its project makes live declares, and no other.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 3.4 Conditional Compilation")]
public sealed class ReferencedProjectDirectivesTests
{
    private static readonly Uri WorkspaceRoot = new("file:///c:/ws/");
    private static readonly Uri LibraryRoot = new("file:///c:/ws/NavalLib/");

    private const string Source = "#If BOnly Then\r\nPublic Sub Live()\r\nEnd Sub\r\n#Else\r\nPublic Sub Dead()\r\nEnd Sub\r\n#End If\r\n";

    private static async Task<(IRuntimeSession Session, DefineSymbolsResult Result)> DefineAsync(
        Dictionary<string, string> sessionConstants, Dictionary<string, string> libraryConstants)
    {
        var provider = new EnvironmentSessionProvider(
            new RuntimeEnvironmentProfile(Is64Bit: true, 0, 1252, false), new MockFileSystem(), NullLogger<EnvironmentSessionProvider>.Instance);
        // the session's project references NavalLib, as the workspace's project file says: a project's names are seen by the projects that reference it.
        var own = new RDCoreProject
        {
            Name = "Project1",
            Modules = [new RDCoreModule { RelativeUri = "src/Mod1.bas" }],
            References = [new RDCoreReference { Name = "NavalLib", IsProject = true }],
        };
        foreach (var (name, value) in sessionConstants)
        {
            own.PrecompilerConstants[name] = value;
        }

        var library = new RDCoreProject { Name = "NavalLib" };
        foreach (var (name, value) in libraryConstants)
        {
            library.PrecompilerConstants[name] = value;
        }

        provider.Compose(own, WorkspaceRoot, [new RDCore.Runtime.Support.Host.ReferencedProject("NavalLib", library)]);

        var moduleUri = SymbolUri.Member(LibraryRoot, "Lib1");
        var parse = new ModuleParser().Parse(new Uri(LibraryRoot, "Lib1.bas"), Source);
        var resolver = WorkspaceSymbolResolver.Compose(LibraryRoot, [(moduleUri, ModuleType.StdModule, parse)], new IntrinsicSymbolResolver(), true);
        var symbols = new SyntaxTreeSymbolProvider(LibraryRoot, moduleUri, ModuleType.StdModule, parse, resolver).ProvideSymbols();

        var result = await new DefineSymbolsHandler(provider, Substitute.For<IProjectAnalysisSessions>(), Substitute.For<IErrorDetailsRecorder>(),
                NullLogger<DefineSymbolsHandler>.Instance)
            .Handle(Wire.RoundTrip(new DefineSymbolsParams
            {
                WorkspaceRoot = WorkspaceRoot,
                ModuleUri = moduleUri,
                ModuleName = "Lib1",
                Library = "NavalLib",
                LibraryPriority = 1,
                ModuleType = ModuleType.StdModule,
                Symbols = SymbolDescriptorProjector.Project(symbols, moduleUri),
                PrecompilerTriviaJson = DefineSymbolsParams.PrecompilerTriviaJsonOf(parse),
                Replace = true,
            }), CancellationToken.None);
        return (provider.Session, result);
    }

    // the procedures of the referenced module that a module of the session's own project names.
    private static string[] Declared(IRuntimeSession session)
    {
        Assert.IsTrue(session.Symbols.TryGetModule("Mod1", out var own));
        return [.. new[] { "Live", "Dead" }.Where(name => session.Symbols.Resolver.ResolveValue(name, ScopeKind.Module, own.Uri).Symbol is not null).Order()];
    }

    [TestMethod]
    public async Task AConstantOnlyTheReferencedProjectDefines_MakesItsIfBranchTheOneDefined()
    {
        var (session, _) = await DefineAsync(new(), new() { ["BOnly"] = "1" });

        CollectionAssert.AreEqual(new[] { "Live" }, Declared(session));
    }

    [TestMethod]
    public async Task AConstantOnlyTheReferencedProjectDefines_LeavesNoDeadBranchOverItsLiveBranch()
    {
        var (_, result) = await DefineAsync(new(), new() { ["BOnly"] = "1" });

        var dead = result.DeadBranches.Single();
        Assert.IsGreaterThanOrEqualTo(3, dead.Range.Start.Line, "the dead branch is the Else, written below the #Else line");
    }

    [TestMethod]
    public async Task AConstantOnlyTheSessionsProjectDefines_IsNotSeenByTheReferencedProject()
    {
        var (session, _) = await DefineAsync(new() { ["BOnly"] = "1" }, new());

        CollectionAssert.AreEqual(new[] { "Dead" }, Declared(session));
    }
}
