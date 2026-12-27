using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using RDCore.CLI.Host.Handlers;
using RDCore.LanguageServer;
using RDCore.LanguageServer.Debugging;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.Parsing;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Host;
using RDCore.Runtime.Support.Host.Handlers;
using RDCore.SDK.Client;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Server.Services.States;
using RDCore.SDK.Workspace;
using RDCore.Tests.Cli;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// A debugged program runs the live branch of each <c>#If</c> block of the projects it references, by the constants of the project that has the block
/// (MS-VBAL §3.4). The debugger's own services run over the handlers of the host, with the parser and the host in this process.
/// </summary>
[TestClass]
[TestCategory(TestCategories.Slow)] // each row starts the services of the server and of the host.
public sealed class DebuggedProjectBranchesTests
{
    private static readonly string Workspace = ReferencedProjectRunTests.Root;

    private static string Module(string name, string lines) => ModuleWorkspace.StandardModule(name, ["Option Explicit", .. lines.Split(" | ")]);

    // a project of the workspace: its name, what it references, its constant X, and its one module.
    private static MockFileSystem Projects(params (string Name, string[] References, string? X, string Module, string Source)[] projects)
    {
        var files = new MockFileSystem();
        ReferencedProjectRunTests.WriteWorkspace(files, Workspace, [.. projects.Select(project => project.Name)],
            [.. projects.Select(project => (project.Name, project.Name, project.References,
                new (string, string)[] { ($"{project.Module}.bas", Module(project.Module, project.Source)) }))]);
        foreach (var project in projects.Where(project => project.X is not null))
        {
            var path = Path.Combine(Workspace, project.Name, ProjectFile.FileName);
            var text = files.File.ReadAllText(path);
            var given = text.Replace("\"ProjectInfo\": {", $"\"ProjectInfo\": {{ \"PrecompilerConstants\": {{ \"X\": \"{project.X}\" }}, ");
            Assert.AreNotEqual(text, given, "the project file has the constant");
            files.File.WriteAllText(path, given);
        }

        return files;
    }

    // what the debugged program prints, one space for any run of them, and how often a module of a referenced project was defined in the program's session.
    private static async Task<(string Printed, int Defined)> DebugAsync(MockFileSystem files)
    {
        var root = Path.Combine(Workspace, "Main");
        var options = Options.Create(new SdkAppOptions { Workspace = new SdkWorkspaceOptions { WorkspaceUri = root } });
        var loader = TestProjectFileLoader.Of(files);
        var source = new DirectoryLibrarySource(files, string.Empty);
        var profile = RuntimeEnvironmentProfile.Default;
        var details = Substitute.For<IErrorDetailsRecorder>();
        var session = new EnvironmentSessionProvider(
            profile, files, NullLogger<EnvironmentSessionProvider>.Instance, source, sessionFileSystem: files, options: options);
        var analyses = new ProjectAnalysisSessions(profile, files, NullLogger<ProjectAnalysisSessions>.Instance, source, options, session);

        var host = Substitute.For<IRDCoreClientApp>();
        var parser = Substitute.For<IRDCoreClientApp>();
        foreach (var component in new[] { host, parser })
        {
            component.WaitForReadyAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
            component.WaitForTerminalAsync().Returns(new TaskCompletionSource().Task);
        }

        host.PlatformInfo.Returns(new PlatformInitializeResult { Provided = [nameof(DefineSymbols), nameof(ProjectAnalysis), nameof(SessionExecute)] });
        parser.SendRequestAsync<ParseDocumentParams, PlatformJsonEnvelope>(default!, default).ReturnsForAnyArgs(call =>
        {
            var request = call.Arg<ParseDocumentParams>();
            return PlatformJsonEnvelope.Of(new ModuleParser().Parse(request.DocumentUri!, request.Fragment ?? string.Empty));
        });

        var defined = 0;
        void Answer<TRequest, TResult>(Func<TRequest, CancellationToken, Task<TResult>> handle) where TRequest : class, MediatR.IRequest<TResult>
            => host.SendRequestAsync<TRequest, TResult>(default!, default).ReturnsForAnyArgs(call =>
            {
                defined += call.Arg<TRequest>() is DefineSymbolsParams { Library: not null, DeclareTypesOnly: false, CodeOnly: false } ? 1 : 0;
                return handle(call.Arg<TRequest>(), CancellationToken.None);
            });
        Answer<DefineSymbolsParams, DefineSymbolsResult>(
            new DefineSymbolsHandler(session, analyses, details, NullLogger<DefineSymbolsHandler>.Instance).Handle);
        Answer<DeadBranchesParams, DeadBranchesResult>(
            new DeadBranchesHandler(session, analyses, details, NullLogger<DefineSymbolsHandler>.Instance).Handle);
        Answer<HostProjectAnalyzeParams, HostProjectAnalyzeResult>(
            new HostProjectAnalyzeHandler(session, analyses, loader, options, NullLogger<HostProjectAnalyzeHandler>.Instance).Handle);
        Answer<HostExecuteParams, ExecuteResult>(new HostExecuteHandler(session, details, NullLogger<HostExecuteHandler>.Instance).Handle);

        var orchestration = Substitute.For<IPlatformOrchestrationService>();
        orchestration.ParsingService.Returns(parser);
        orchestration.RuntimeEnvironment.Returns(host);
        orchestration.Extensions.Returns([]);
        orchestration.RegisterCoreComponent(default!).ReturnsForAnyArgs(orchestration);

        var state = new ServerStateProvider(Options.Create(new SdkServerOptions()));
        var registered = new ServiceCollection().AddLogging()
            .AddSingleton<IOptions<SdkAppOptions>>(options)
            .AddSingleton<IFileSystem>(files)
            .AddSingleton<IServerStateProvider>(state)
            .AddSingleton<IProjectFileLoader>(loader)
            .AddSingleton<ILibrarySource>(source)
            .AddPlatformCoordination(new Version(0, 0, 0), runsOneProgram: true)
            .AddSingleton(orchestration)
            .AddSingleton<WorkspacePrograms>();

        // what else the server's own classes are given by the SDK's hosting is not part of this.
        foreach (var type in typeof(CoreLanguageServerApp).Assembly.GetTypes().Where(type => type is { IsClass: true, IsAbstract: false })
            .SelectMany(type => type.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            .SelectMany(constructor => constructor.GetParameters()).Select(parameter => parameter.ParameterType)
            .Concat([typeof(ILiveSettings), typeof(RDCore.SDK.Platform.IPlatformEnvironment)])
            .Where(type => type is { IsInterface: true, IsGenericType: false } && type.Namespace?.StartsWith("RDCore.SDK", StringComparison.Ordinal) == true)
            .Distinct().Where(type => registered.All(each => each.ServiceType != type)).ToList())
        {
            registered.AddSingleton(type, Substitute.For([type], []));
        }

        await using var services = registered.BuildServiceProvider();

        // the host composes the program's session as it is initialized.
        var project = await loader.LoadAsync(root, CancellationToken.None);
        var referenced = await RDCore.Symbols.ProjectReferenceTree.OfHostAsync(files, loader, root, project.ProjectInfo, NullLogger.Instance);
        session.Compose(project.ProjectInfo, SymbolUri.Root(project.Uri),
            [.. referenced.Select(each => new RDCore.Runtime.Support.Host.ReferencedProject(each.Name, each.Project))]);

        var debugged = new PlatformDebugWorkspace(services, state, orchestration, services.GetRequiredService<IWorkspaceService>(),
            services.GetRequiredService<IParsingClientService>(), services.GetRequiredService<ISymbolSyncService>(), services.GetRequiredService<WorkspacePrograms>(),
            options, new WorkspaceSettled(), files, loader, NullLogger<PlatformDebugWorkspace>.Instance);
        await debugged.OpenAsync(CancellationToken.None);
        var result = await debugged.StartAsync("Program", "Main", CancellationToken.None);

        Assert.AreEqual(ExecutionOutcome.Completed, result.Outcome, $"{result.ErrorMessage} {string.Join("; ", result.Diagnostics)}");
        return (string.Join('|', result.Output.Select(line => string.Join(' ', line.Split(' ', StringSplitOptions.RemoveEmptyEntries)))), defined);
    }

    private static (string, string[], string?, string, string) Program(string print, string? x = null, string first = "")
        => ("Main", ["Lib"], x, "Program", $"{first}Public Sub Main() | Debug.Print {print} | End Sub");

    [TestMethod]
    [DataRow("#If Mac Then | Public Const K = 11 | #Else | Public Const K = 7 | #End If", "K", "7", DisplayName = "a constant")]
    [DataRow("#If Mac Then | Public Const K = 11 | #Else | Public Const K = 7 | #End If | Public Function F() As Long | Dim S As String * K | F = Len(S) | End Function",
        "F()", "7", DisplayName = "the length of a string")]
    [DataRow("Public Enum E | A1 = 5 | #If Mac Then | B1 = 100 | #End If | D1 | End Enum", "D1", "6", DisplayName = "a member of an Enum, after a dead one")]
    [DataRow("Public Enum E | #If Mac Then | H1 = 1 | #Else | H1 = 2 | #End If | I1 | End Enum", "H1; I1", "2 3", DisplayName = "a member of an Enum in each branch")]
    [DataRow("#If Mac Then | Option Base 1 | #End If | Public Function F() As Long | Dim A(3) As Long | F = LBound(A) | End Function", "F()", "0",
        DisplayName = "a dead Option Base")]
    [DataRow("#If Mac Then | Option Compare Text | #End If | Public Function F() As Boolean | F = (\"a\" = \"A\") | End Function", "F()", "False",
        DisplayName = "a dead Option Compare")]
    [DataRow("#If Mac Then | Public V As String | #Else | Public V As Long | #End If", "TypeName(V)", "Long", DisplayName = "the type of a variable")]
    [DataRow("#If Mac Then | Public Function F(Optional ByVal N As Long = 11) As Long | F = N | End Function | #Else | Public Function F(Optional ByVal N As Long = 7) As Long | F = N | End Function | #End If",
        "F()", "7", DisplayName = "the default of a parameter")]
    [DataRow("Public Type T | #If Mac Then | A As String | #Else | A As Long | #End If | End Type | Public Function F() As String | Dim R As T | F = TypeName(R.A) | End Function",
        "F()", "Long", DisplayName = "the type of a field")]
    public async Task TheLiveBranchOfAReferencedProject_IsWhatRuns(string source, string print, string expected)
        => Assert.AreEqual(expected, (await DebugAsync(Projects(Program(print), ("Lib", [], null, "Sizes", source)))).Printed);

    // the program's own module was right as it was parsed, and is defined again with what it takes of the other project.
    [TestMethod]
    public async Task ADeclarationOfTheProgram_HasTheConstantOfTheLiveBranch()
        => Assert.AreEqual("7", (await DebugAsync(Projects(Program("Len(S)", first: "Private S As String * K | "),
            ("Lib", [], null, "Sizes", "#If Mac Then | Public Const K = 11 | #Else | Public Const K = 7 | #End If")))).Printed);

    private const string OnX = "#If X Then | Public Const K = 11 | #Else | Public Const K = 7 | #End If";

    // the constants are those of the project that has the block, however far it is from the program.
    [TestMethod]
    [DataRow("1", "0", "7")]
    [DataRow("0", "1", "11")]
    public async Task TheConstantsOfTheProjectThatHasTheBlock_ChooseTheBranch(string elsewhere, string there, string expected)
    {
        Assert.AreEqual(expected, (await DebugAsync(Projects(Program("K", elsewhere), ("Lib", [], there, "Sizes", OnX)))).Printed);
        Assert.AreEqual(expected, (await DebugAsync(Projects(Program("Deep()", elsewhere),
            ("Lib", ["Far"], elsewhere, "Fleet", "Public Function Deep() As Long | Deep = K | End Function"),
            ("Far", [], there, "Sizes", OnX)))).Printed);
    }

    [TestMethod]
    [DataRow("Public Const K = 7", 1, DisplayName = "no block")]
    [DataRow("#If Win32 Then | Public Const K = 7 | #End If", 1, DisplayName = "a block that is live as written")]
    [DataRow("#If Mac Then | Public Const K = 11 | #Else | Public Const K = 7 | #End If", 2, DisplayName = "another branch is live")]
    public async Task TheProgram_IsDefinedAgain_OnlyWhenAnotherBranchIsLive(string source, int times)
    {
        // the program's own dead branch was chosen as its module was parsed, and is no reason to define it again.
        const string own = "#If Mac Then | Private Unused As Long | #End If | ";

        Assert.AreEqual(("7", times), await DebugAsync(Projects(Program("K"), ("Lib", [], null, "Sizes", source))));
        Assert.AreEqual(("7", times), await DebugAsync(Projects(Program("K", first: own), ("Lib", [], null, "Sizes", source))));
    }
}
