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
/// The platform with its parser and its host in this process: the language server's own services, over the handlers of the host. Its workspace is that of a
/// file system in memory, under <see cref="Workspace"/>, a folder for each project.
/// </summary>
internal sealed class InProcessPlatform : IAsyncDisposable
{
    public static readonly string Workspace = ReferencedProjectRunTests.Root;

    private readonly MockFileSystem _files;
    private readonly string _root;
    private int _definedOfReferenced;

    /// <param name="files">The files of the workspace.</param>
    /// <param name="project">The folder of the project the host runs.</param>
    /// <param name="runsOneProgram">Whether the platform is a debug adapter's, and not a language server's.</param>
    /// <param name="libraries">Where the libraries are found; there is none when <see langword="null"/>.</param>
    /// <param name="language">The language the host is started with; the default profile's when <see langword="null"/>.</param>
    public InProcessPlatform(MockFileSystem files, string project, bool runsOneProgram, ILibrarySource? libraries = null, SupportedLanguage? language = null)
    {
        _files = files;
        _root = Path.Combine(Workspace, project);
        Options = Microsoft.Extensions.Options.Options.Create(
            new SdkAppOptions { Workspace = new SdkWorkspaceOptions { WorkspaceUri = _root } });
        Projects = TestProjectFileLoader.Of(files);
        var source = libraries ?? new DirectoryLibrarySource(files, string.Empty);
        var profile = RuntimeEnvironmentProfile.Default with { SourceLanguage = language };
        var details = Substitute.For<IErrorDetailsRecorder>();
        Session = new EnvironmentSessionProvider(
            profile, files, NullLogger<EnvironmentSessionProvider>.Instance, source, sessionFileSystem: files, options: Options);
        Analyses = new ProjectAnalysisSessions(profile, files, NullLogger<ProjectAnalysisSessions>.Instance, source, Options, Session);
        Runs = new RunSessions(Session, files, NullLoggerFactory.Instance, details, source, options: Options, analyses: Analyses, projects: Projects);

        var host = Substitute.For<IRDCoreClientApp>();
        var parser = Substitute.For<IRDCoreClientApp>();
        foreach (var component in new[] { host, parser })
        {
            component.WaitForReadyAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
            component.WaitForTerminalAsync().Returns(new TaskCompletionSource().Task);
        }

        host.PlatformInfo.Returns(new PlatformInitializeResult { Provided = [nameof(DefineSymbols), nameof(ProjectAnalysis), nameof(SessionExecute), nameof(SessionDiscard)] });
        parser.SendRequestAsync<ParseDocumentParams, PlatformJsonEnvelope>(default!, default).ReturnsForAnyArgs(call =>
        {
            var request = call.Arg<ParseDocumentParams>();
            return PlatformJsonEnvelope.Of(new ModuleParser().Parse(request.DocumentUri!, request.Fragment ?? string.Empty));
        });

        void Answer<TRequest, TResult>(Func<TRequest, CancellationToken, Task<TResult>> handle) where TRequest : class, MediatR.IRequest<TResult>
            => host.SendRequestAsync<TRequest, TResult>(default!, default).ReturnsForAnyArgs(call =>
            {
                _definedOfReferenced += call.Arg<TRequest>() is DefineSymbolsParams { Library: not null, DeclareTypesOnly: false, CodeOnly: false } ? 1 : 0;
                return handle(call.Arg<TRequest>(), CancellationToken.None);
            });
        Answer<DefineSymbolsParams, DefineSymbolsResult>(
            new DefineSymbolsHandler(Session, Analyses, details, NullLogger<DefineSymbolsHandler>.Instance, Runs).Handle);
        Answer<DeadBranchesParams, DeadBranchesResult>(
            new DeadBranchesHandler(Session, Analyses, details, NullLogger<DefineSymbolsHandler>.Instance).Handle);
        Answer<HostProjectAnalyzeParams, HostProjectAnalyzeResult>(
            new HostProjectAnalyzeHandler(Session, Analyses, Projects, Options, NullLogger<HostProjectAnalyzeHandler>.Instance).Handle);
        Answer<HostExecuteParams, ExecuteResult>(new HostExecuteHandler(Session, details, NullLogger<HostExecuteHandler>.Instance).Handle);
        Answer<HostDiscardParams, DiscardResult>(new HostDiscardHandler(Session, Analyses, NullLogger<HostDiscardHandler>.Instance, Runs).Handle);

        Orchestration = Substitute.For<IPlatformOrchestrationService>();
        Orchestration.ParsingService.Returns(parser);
        Orchestration.RuntimeEnvironment.Returns(host);
        Orchestration.Extensions.Returns([]);
        Orchestration.RegisterCoreComponent(default!).ReturnsForAnyArgs(Orchestration);

        var registered = new ServiceCollection().AddLogging()
            .AddSingleton<IOptions<SdkAppOptions>>(Options)
            .AddSingleton<IFileSystem>(files)
            .AddSingleton<IServerStateProvider>(State)
            .AddSingleton<IProjectFileLoader>(Projects)
            .AddSingleton<ILibrarySource>(source)
            .AddPlatformCoordination(new Version(0, 0, 0), runsOneProgram)
            .AddSingleton(Orchestration)
            .AddSingleton<WorkspacePrograms>();

        // what else the server's own classes are given by the SDK's hosting is not part of this.
        foreach (var type in SdkInterfaces.Where(type => registered.All(each => each.ServiceType != type)).ToList())
        {
            registered.AddSingleton(type, Substitute.For([type], []));
        }

        Services = registered.BuildServiceProvider();
    }

    private static readonly Type[] SdkInterfaces =
    [
        .. typeof(CoreLanguageServerApp).Assembly.GetTypes().Where(type => type is { IsClass: true, IsAbstract: false })
            .SelectMany(type => type.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            .SelectMany(constructor => constructor.GetParameters()).Select(parameter => parameter.ParameterType)
            .Concat([typeof(ILiveSettings), typeof(RDCore.SDK.Platform.IPlatformEnvironment)])
            .Where(type => type is { IsInterface: true, IsGenericType: false } && type.Namespace?.StartsWith("RDCore.SDK", StringComparison.Ordinal) == true)
            .Distinct(),
    ];

    public IOptions<SdkAppOptions> Options { get; }

    public MockFileSystem Files => _files;

    public IProjectFileLoader Projects { get; }

    public EnvironmentSessionProvider Session { get; }

    public ProjectAnalysisSessions Analyses { get; }

    public RunSessions Runs { get; }

    public ServerStateProvider State { get; } = new(Microsoft.Extensions.Options.Options.Create(new SdkServerOptions()));

    public IPlatformOrchestrationService Orchestration { get; }

    public ServiceProvider Services { get; }

    /// <summary>
    /// How often a module of a referenced project was defined in the session of the project the host runs.
    /// </summary>
    public int DefinedOfReferenced => _definedOfReferenced;

    /// <summary>
    /// Composes the session of the project the host runs, as the host does when it is initialized.
    /// </summary>
    public async Task ComposeHostAsync()
    {
        var project = await Projects.LoadAsync(_root, CancellationToken.None);
        var referenced = await RDCore.Symbols.ProjectReferenceTree.OfHostAsync(_files, Projects, _root, project.ProjectInfo, NullLogger.Instance);
        Session.Compose(project.ProjectInfo, SymbolUri.Root(project.Uri), [.. referenced.Select(each => new ReferencedProject(each.Name, each.Project))]);
    }

    public async ValueTask DisposeAsync()
    {
        await Runs.DisposeAsync();
        await Services.DisposeAsync();
    }

    /// <summary>
    /// The files of projects of one standard module each: its name, what it references, its constant <c>X</c>, and its module.
    /// </summary>
    public static MockFileSystem ProjectsOf(params (string Name, string[] References, string? X, string Module, string Source)[] projects)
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

    /// <summary>
    /// The source of a standard module, its lines separated by <c>" | "</c>.
    /// </summary>
    public static string Module(string name, string lines) => ModuleWorkspace.StandardModule(name, ["Option Explicit", .. lines.Split(" | ")]);
}
