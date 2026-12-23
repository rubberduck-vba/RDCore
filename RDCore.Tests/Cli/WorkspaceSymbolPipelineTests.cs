using System.IO.Abstractions.TestingHelpers;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RDCore.Runtime.Support.Host.Handlers;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Host;
using RDCore.CLI.Host.Handlers;
using RDCore.LanguageServer.Symbols;
using RDCore.Parsing;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Runtime;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Workspace;
using RDCore.Symbols;
using RDCore.SDK.Platform.Components;

namespace RDCore.Tests.Cli;

/// <summary>
/// End-to-end over the whole symbol path minus the JSON-RPC transport: load a <c>.rdproj</c>, compose
/// the environment-host session, then for each module parse it, extract its symbols, project them to
/// descriptors, and hand them to the <c>rdcore/host/symbols/define</c> handler.
/// </summary>
[TestClass]
public sealed class WorkspaceSymbolPipelineTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-pipeline-ws");

    private const string Mod1 = "Attribute VB_Name = \"Mod1\"\r\n"
        + "Public Const MaxItems As Long = 10\r\n"
        + "Public Function Add(ByVal a As Long, ByVal b As Long) As Long\r\n"
        + "End Function\r\n";

    // Event is a declarations-section-only construct, so it must precede the Property block. The
    // VERSION header is what makes this a class module now that module kind comes from the source,
    // not the .cls extension (RDCore.SDK.Workspace.ModuleHeader).
    private const string Class1 = "VERSION 1.0 CLASS\r\n"
        + "BEGIN\r\n"
        + "  MultiUse = -1  'True\r\n"
        + "END\r\n"
        + "Attribute VB_Name = \"Class1\"\r\n"
        + "Private mWidget As Object\r\n"
        + "Public Event Changed(ByVal NewValue As Long)\r\n"
        + "Public Property Get Widget() As Object\r\n"
        + "End Property\r\n";

    // the file name (oldName.bas) and the VB_Name (Utilities) deliberately disagree.
    private const string Utilities = "Attribute VB_Name = \"Utilities\"\r\n"
        + "Public Sub Reset()\r\n"
        + "End Sub\r\n";

    private static MockFileSystem FileSystem()
    {
        var project = new ProjectFile(Root, new RDCoreProject
        {
            Modules =
            [
                new RDCoreModule { RelativeUri = "src/Mod1.bas" },
                new RDCoreModule { RelativeUri = "src/Class1.cls" },
                new RDCoreModule { RelativeUri = "src/legacy/oldName.bas" },
            ],
        });

        return new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [Path.Combine(Root, ProjectFile.FileName)] = new(JsonSerializer.Serialize(project)),
            [Path.Combine(Root, "src", "Mod1.bas")] = new(Mod1),
            [Path.Combine(Root, "src", "Class1.cls")] = new(Class1),
            [Path.Combine(Root, "src", "legacy", "oldName.bas")] = new(Utilities),
        });
    }

    [TestMethod]
    public async Task LoadsComposesExtractsAndDefinesEveryModuleSymbol()
    {
        var fs = FileSystem();
        var project = await TestProjectFileLoader.Of(fs).LoadAsync(Root);

        var sessionProvider = new EnvironmentSessionProvider(
            new RuntimeEnvironmentProfile(Is64Bit: true, 0, 1252, false),
            fs,
            NullLogger<EnvironmentSessionProvider>.Instance);
        sessionProvider.Compose(project.ProjectInfo, new Uri(project.Uri));

        var handler = new DefineSymbolsHandler(sessionProvider, NSubstitute.Substitute.For<RDCore.Runtime.Support.Host.IProjectAnalysisSessions>(), Substitute.For<IErrorDetailsRecorder>(), NullLogger<DefineSymbolsHandler>.Instance);
        var resolver = new IntrinsicSymbolResolver();
        var parser = new ModuleParser();

        var results = new Dictionary<string, DefineSymbolsResult>();
        foreach (var module in project.ProjectInfo.Modules)
        {
            var path = Path.Combine(Root, module.RelativeUri);
            var source = fs.File.ReadAllText(path);
            // module kind is a fact of the source (the VERSION header), not the file extension.
            var moduleType = ModuleHeader.IsClassModule(source) == true ? ModuleType.ClassModule : ModuleType.StdModule;
            var workspaceRoot = new Uri(project.Uri);

            var parseResult = parser.Parse(new Uri(path), source);

            // the language server names a module by its parsed VB_Name; the environment host resolved
            // the same name when it composed the module symbol above.
            var name = parseResult.SyntaxTree?.GetDeclaredName() ?? module.DefaultName;
            var moduleUri = new UriBuilder(workspaceRoot) { Fragment = name }.Uri;

            var symbols = new SyntaxTreeSymbolProvider(workspaceRoot, moduleUri, moduleType, parseResult, resolver).ProvideSymbols();
            var descriptors = SymbolDescriptorProjector.Project(symbols, moduleUri);

            results[name] = await handler.Handle(new DefineSymbolsParams
            {
                WorkspaceRoot = workspaceRoot,
                ModuleUri = moduleUri,
                ModuleName = name,
                ModuleType = moduleType,
                Symbols = descriptors,
            }, CancellationToken.None);
        }

        // Mod1: the Const and the Function.
        Assert.AreEqual(2, results["Mod1"].Defined);
        Assert.AreEqual(0, results["Mod1"].Skipped.Count);

        // Class1: the field, the Property Get, and the Event.
        Assert.AreEqual(3, results["Class1"].Defined,
            $"skipped=[{string.Join(",", results["Class1"].Skipped)}]");
        Assert.AreEqual(0, results["Class1"].Skipped.Count);

        // the third module is keyed on its VB_Name (Utilities), not its file name (oldName), on both
        // sides of the pipeline; its Sub lands against the module symbol the host composed.
        Assert.IsFalse(results.ContainsKey("oldName"));
        Assert.AreEqual(1, results["Utilities"].Defined);
        Assert.AreEqual(0, results["Utilities"].Skipped.Count);
    }
}
