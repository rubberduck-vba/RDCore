using System.IO.Abstractions.TestingHelpers;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RDCore.CLI.App.Repl;
using RDCore.Runtime.Support.Host.Handlers;
using RDCore.Runtime.Support.Host;
using RDCore.CLI.Host.Handlers;
using RDCore.LanguageServer.Symbols;
using RDCore.Parsing;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.Runtime.Semantics;
using RDCore.SDK.Workspace;
using RDCore.Symbols;
using RDCore.Tests.Platform;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Semantics;

namespace RDCore.Tests.Cli;

/// <summary>
/// The environment host as the interactive shell uses it: the language of the shell, a program that is defined and run in the same session every time, and
/// lines typed at the prompt that are run in the module the program is in.
/// </summary>
/// <remarks>
/// Everything the platform does for a <c>RUN</c> except the two JSON-RPC hops: the language server's own symbol projection, then the host defining those
/// symbols, lowering the module and running a procedure of it.
/// </remarks>
internal sealed class ShellHost
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-shell-ws");
    private static readonly string ModuleName = ReplProgram.ModuleName;

    private readonly EnvironmentSessionProvider _provider;
    private readonly Uri _workspaceRoot;
    private readonly Uri _moduleUri;

    private ShellHost(EnvironmentSessionProvider provider, Uri workspaceRoot)
    {
        _provider = provider;
        _workspaceRoot = workspaceRoot;
        _moduleUri = new UriBuilder(workspaceRoot) { Fragment = ModuleName }.Uri;
        // where the session's output goes while no run has claimed it: what the user would see of anything that is not a run.
        _provider.Output.Target = Printed;
    }

    /// <summary>
    /// What the session's output channel was told outside the runs, each of which has the output of its own: what the user is shown by an analysis.
    /// </summary>
    public RuntimeOutputBuffer Printed { get; } = new();

    /// <summary>
    /// A host with a session composed for a project of the one module the shell's program is.
    /// </summary>
    public static ShellHost Compose() => Compose(listsTheProgram: true);

    /// <summary>
    /// A host with a session composed for the project the shell scaffolds (<c>ReplWorkspace</c>): one that lists no module, the program being the shell's own.
    /// </summary>
    public static ShellHost ComposeScaffold() => Compose(listsTheProgram: false);

    private static ShellHost Compose(bool listsTheProgram)
    {
        var project = new ProjectFile(Root, new RDCoreProject
        {
            Name = listsTheProgram ? ModuleName : RDCoreProject.DefaultName,
            Modules = listsTheProgram ? [new RDCoreModule { RelativeUri = $"{ModuleName}.bas" }] : [],
        });
        var fs = new MockFileSystem(new Dictionary<string, MockFileData> { [Path.Combine(Root, ProjectFile.FileName)] = new(JsonSerializer.Serialize(project)) });
        var provider = new EnvironmentSessionProvider(
            new RuntimeEnvironmentProfile(Is64Bit: true, 0, 1252, false, SourceLanguage: SupportedLanguages.BASIC), fs, NullLogger<EnvironmentSessionProvider>.Instance);
        var workspaceRoot = Wire.FileUri(Root);
        provider.Compose(project.ProjectInfo, workspaceRoot);

        return new ShellHost(provider, workspaceRoot);
    }

    /// <summary>The session's memory, as the allocator accounts for it.</summary>
    public SessionMemoryInfo Memory => _provider.Session.Memory.Info;

    /// <summary>The provider of the session, for whoever looks at the program that runs in it.</summary>
    public EnvironmentSessionProvider Provider => _provider;

    /// <summary>
    /// Whether the module declares a member of that name, for a name a line of the program assigned.
    /// </summary>
    public bool Declares(string name)
        => _provider.Session.Symbols.TryResolveValue(ModuleName, GlobalSymbols.UnresolvedSymbol, out var module)
            && module is not null
            && _provider.Session.Symbols.MembersOf(module.Uri).Any(member => string.Equals(member.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Runs the program, the way <c>RUN</c> does: defined in the session, then <c>Main</c> invoked.
    /// </summary>
    public Task<ExecuteResult> RunAsync(IEnumerable<(int Number, string Statement)> lines, bool debug = false, bool streamOutput = false)
        => ExecuteAsync(Program(lines).ToModuleSource(), BasicProgramText.EntryPointName, debug, streamOutput: streamOutput);

    /// <summary>
    /// Runs a line typed at the prompt, the way the shell does: the program and the line, as a second procedure of the module.
    /// </summary>
    public Task<ExecuteResult> ImmediateAsync(IEnumerable<(int Number, string Statement)> lines, string statement, bool debug = false)
        => ExecuteAsync(Program(lines).ToImmediateModuleSource(statement), ReplProgram.ImmediateEntryPointName, debug: debug);

    /// <summary>
    /// Runs a line typed at the prompt while the program waits, the way the shell does: the statement alone, in the activation the program waits in
    /// (<c>rdcore/host/debug/execute</c>).
    /// </summary>
    public Task<DebugEvaluateResult> AtAStopAsync(string statement)
        => new HostDebugExecuteHandler(_provider, Substitute.For<IErrorDetailsRecorder>())
            .Handle(new HostDebugExecuteParams { FrameId = 0, Json = PlatformJson.Serialize(Statement(statement)) }, CancellationToken.None);

    // how the language server turns a line into the statement the host runs: the one statement of a procedure written for the purpose.
    private static SyntaxNode Statement(string text)
    {
        var parse = new ModuleParser().Parse(new Uri("file:///c:/ws/Execute.bas"), $"Public Sub E()\r\n{text}\r\nEnd Sub\r\n");
        Assert.IsTrue(parse.IsSuccess, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));
        return parse.SyntaxTree!.Children.OfType<MemberDeclarationNode>().Single().Children.OfType<StatementNode>().Single();
    }

    /// <summary>
    /// Takes the program's module out of the session (<c>rdcore/host/discard</c>).
    /// </summary>
    public async Task<DiscardResult> DiscardAsync(string? moduleName = null)
        => await new HostDiscardHandler(_provider, NSubstitute.Substitute.For<IProjectAnalysisSessions>(), NullLogger<HostDiscardHandler>.Instance,
                ModuleWorkspace.NoRuns(_provider))
            .Handle(new HostDiscardParams
            {
                ModuleName = moduleName ?? ModuleName,
                ModuleUri = new UriBuilder(_workspaceRoot) { Fragment = moduleName ?? ModuleName }.Uri,
            }, CancellationToken.None);

    private static ReplProgram Program(IEnumerable<(int Number, string Statement)> lines)
    {
        var program = new ReplProgram();
        foreach (var (number, statement) in lines)
        {
            program.Store(number, statement);
        }

        return program;
    }

    /// <summary>
    /// What the host found out of the program, as the language server asks for it of a program it analyzes (<c>rdcore/session/analyze</c>): the module is
    /// defined, its code sent as the parse of the document the shell has the program as, and the semantics asked for by the module's address.
    /// </summary>
    public async Task<(RDCore.SDK.Model.AST.ModuleParseResult Parse, ModuleSemanticsDto? Semantics)> AnalyzeAsync(
        IEnumerable<(int Number, string Statement)> lines, string document = "Program.rdc")
    {
        var parse = ParseProgram(lines, document);
        await DefineAsync(parse);
        return (parse, await SemanticsOfAsync(new HostSemanticsParams { ModuleName = ModuleName, ModuleUri = _moduleUri, Phase = AnalysisPhase.All }));
    }

    /// <summary>
    /// The program as the module the shell has it as, parsed.
    /// </summary>
    public static RDCore.SDK.Model.AST.ModuleParseResult ParseProgram(IEnumerable<(int Number, string Statement)> lines, string document = "Program.rdc")
    {
        var parse = new ModuleParser().Parse(Wire.FileUri(Path.Combine(Root, document)), Program(lines).ToModuleSource());
        Assert.IsTrue(parse.IsSuccess, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));
        return parse;
    }

    /// <summary>
    /// What the host answers a request for the semantics of the module (<c>rdcore/host/semantics</c>), as the language server asks for it.
    /// </summary>
    public async Task<ModuleSemanticsDto?> SemanticsOfAsync(HostSemanticsParams request)
    {
        var answer = await new HostSemanticsHandler(_provider, Substitute.For<IProjectAnalysisSessions>()).Handle(request, CancellationToken.None);
        return PlatformJson.Deserialize<SemanticsPayload>(answer.Json).Modules.FirstOrDefault();
    }

    /// <summary>
    /// Tells the host of the program's module as the language server does of a session module (<c>DefineSymbolsParams.SessionModule</c>):
    /// its symbols, then its code.
    /// </summary>
    public async Task<Uri> DefineAsync(RDCore.SDK.Model.AST.ModuleParseResult parse)
    {
        var language = SupportedLanguages.BASIC.ImplicitDeclarationScope;
        var resolver = WorkspaceSymbolResolver.Compose(
            _workspaceRoot, [(_moduleUri, ModuleType.StdModule, parse)], new IntrinsicSymbolResolver(), true, implicitScope: language);
        var symbols = new SyntaxTreeSymbolProvider(
            _workspaceRoot, _moduleUri, ModuleType.StdModule, parse, resolver, withImplicitDeclarations: true, language).ProvideSymbols();
        var definition = new DefineSymbolsParams
        {
            WorkspaceRoot = _workspaceRoot,
            ModuleUri = _moduleUri,
            ModuleName = ModuleName,
            Symbols = SymbolDescriptorProjector.Project(symbols, _moduleUri),
            Directives = parse.SyntaxTree.GetModuleDirectives(),
            PrecompilerTriviaJson = DefineSymbolsParams.PrecompilerTriviaJsonOf(parse),
            Replace = true,
            SessionModule = true,
        };
        var define = new DefineSymbolsHandler(_provider, Substitute.For<IProjectAnalysisSessions>(), Substitute.For<IErrorDetailsRecorder>(),
            NullLogger<DefineSymbolsHandler>.Instance);
        await define.Handle(Wire.RoundTrip(definition), CancellationToken.None);
        var code = definition with { CodeOnly = true, ParseResultJson = PlatformJson.Serialize(parse) };
        var loaded = await define.Handle(Wire.RoundTrip(code), CancellationToken.None);
        Assert.AreEqual(0, loaded.CodeErrors.Count, string.Join("; ", loaded.CodeErrors));

        return _moduleUri;
    }

    private async Task<ExecuteResult> ExecuteAsync(string source, string entryPoint, bool debug = false, bool streamOutput = false)
    {
        // what the shell runs is written in no file: the language server parses it at the address of its module.
        var parse = new ModuleParser().Parse(_moduleUri, source);
        Assert.IsTrue(parse.IsSuccess, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));

        var language = SupportedLanguages.BASIC.ImplicitDeclarationScope;
        var resolver = WorkspaceSymbolResolver.Compose(
            _workspaceRoot, [(_moduleUri, ModuleType.StdModule, parse)], new IntrinsicSymbolResolver(), true, implicitScope: language);
        var symbols = new SyntaxTreeSymbolProvider(
            _workspaceRoot, _moduleUri, ModuleType.StdModule, parse, resolver, withImplicitDeclarations: true, language).ProvideSymbols();

        await new DefineSymbolsHandler(_provider, NSubstitute.Substitute.For<RDCore.Runtime.Support.Host.IProjectAnalysisSessions>(), Substitute.For<IErrorDetailsRecorder>(), NullLogger<DefineSymbolsHandler>.Instance)
            .Handle(Wire.RoundTrip(new DefineSymbolsParams
            {
                WorkspaceRoot = _workspaceRoot,
                ModuleUri = _moduleUri,
                ModuleName = ModuleName,
                Symbols = SymbolDescriptorProjector.Project(symbols, _moduleUri),
                Directives = parse.SyntaxTree.GetModuleDirectives(),
                PrecompilerTriviaJson = DefineSymbolsParams.PrecompilerTriviaJsonOf(parse),
                Replace = true,
            }), CancellationToken.None);

        return await new HostExecuteHandler(_provider, Substitute.For<IErrorDetailsRecorder>(), NullLogger<HostExecuteHandler>.Instance)
            .Handle(new HostExecuteParams
            {
                Json = PlatformJson.Serialize(new HostExecutePayload(_moduleUri, parse)),
                ModuleName = ModuleName,
                EntryPoint = entryPoint,
                Debug = debug,
                StreamOutput = streamOutput,
            }, CancellationToken.None);
    }
}
