using NSubstitute;
using RDCore.CLI.App.Repl;
using RDCore.CLI.App.Repl.Commands;
using RDCore.Diagnostics.Analyzers;
using RDCore.Parsing;
using RDCore.SDK.Client;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Workspace;
using RDCore.Tests.Cli;
using System.IO.Abstractions.TestingHelpers;

namespace RDCore.Tests.Cli.Repl;

/// <summary>
/// The shell's program is one module of the host, whatever the file it is is named: the document the shell opens for it and the module it runs, analyzes and
/// sets breakpoints in are the same module, and not two copies of the same code that hide each other's members and say every finding twice.
/// </summary>
[TestClass]
public sealed class ReplBufferModuleTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-repl-buffer");

    private readonly MockFileSystem _files = new(
        new Dictionary<string, MockFileData> { [Path.Combine(Root, "FIZZBUZZ.rdc")] = new("10 Dim Left As Long\r\n20 Left = 1\r\n") }, Root);
    private readonly ReplProgram _program = new();
    private readonly IReplPlatformClient _platform = Substitute.For<IReplPlatformClient>();
    private ReplWorkspace? _workspace;
    private ReplDocument? _document;
    private ReplCommandContext? _context;

    [TestCleanup]
    public void Cleanup() => _workspace?.Dispose();

    // the shell as it is at a prompt: a program that was typed, which the language server holds as the scratch document, or one that was loaded; then it is
    // saved as another file, or not.
    private async Task StartAsync(string loaded, string savedAs)
    {
        _platform.Provides<SessionDiscard>().Returns(true);
        _platform.Provides<SessionExecute>().Returns(true);
        _platform.Provides<SessionAnalyze>().Returns(true);
        _platform.Provides<ProgramDebugging>().Returns(true);
        _platform.WillSaveDocumentAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<OmniSharp.Extensions.LanguageServer.Protocol.Models.TextEdit>>([]));
        _platform.SetBreakpointsAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<SessionBreakpointLine>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new DebugBreakpointsResult()));
        _platform.ExecuteAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new ExecuteResult { Outcome = ExecutionOutcome.Completed }));
        _platform.AnalyzeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new SessionAnalyzeResult { Diagnostics = [], Providers = 1 });

        _workspace = await ReplWorkspace.CreateAsync(new MockFileSystem(), Substitute.For<IProjectFileWriter>());
        _document = new ReplDocument(_program, _platform, _workspace);
        _context = new ReplCommandContext(_program, Substitute.For<IReplConsole>(), _platform, _document, []);

        if (loaded.Length > 0)
        {
            await new LoadReplCommand(_files).ExecuteAsync(_context, loaded, CancellationToken.None);
        }
        else
        {
            _program.Store(10, "Dim Left As Long");
            _program.Store(20, "Left = 1");
            _ = await _document.EnsureOpenAsync(CancellationToken.None);
        }

        if (savedAs.Length > 0)
        {
            await new SaveReplCommand(_files).ExecuteAsync(_context, savedAs, CancellationToken.None);
        }
    }

    // the name of the document the program is: what the language server has the module as.
    private string DocumentModule => Path.GetFileNameWithoutExtension(_document!.Uri!.LocalPath);

    private async Task UseTheProgramAsync()
    {
        await new RunReplCommand().ExecuteAsync(_context!, string.Empty, CancellationToken.None);
        await new AnalyzeReplCommand().ExecuteAsync(_context!, string.Empty, CancellationToken.None);
        await new BreakReplCommand().ExecuteAsync(_context!, "10", CancellationToken.None);
    }

    private IEnumerable<string> ModulesNamedTo(string method, int argument)
        => _platform.ReceivedCalls().Where(call => call.GetMethodInfo().Name == method).Select(call => (string)call.GetArguments()[argument]!);

    public static IEnumerable<(string, string)> TheWays { get; } =
    [
        ("", ""),
        ("FIZZBUZZ.rdc", ""),
        ("", "Renamed.rdc"),
        ("FIZZBUZZ.rdc", "Other.rdc"),
    ];

    [TestMethod]
    [Timeout(120_000)]
    [DynamicData(nameof(TheWays))]
    public async Task WhatIsRunAnalyzedAndStoppedAt_IsTheModuleOfTheDocument(string loaded, string savedAs)
    {
        await StartAsync(loaded, savedAs);

        await UseTheProgramAsync();

        var expected = DocumentModule;
        CollectionAssert.AreEquivalent(new[] { expected }, ModulesNamedTo(nameof(IReplPlatformClient.ExecuteAsync), 1).Distinct().ToArray());
        CollectionAssert.AreEquivalent(new[] { expected }, ModulesNamedTo(nameof(IReplPlatformClient.AnalyzeAsync), 1).Distinct().ToArray());
        CollectionAssert.Contains(ModulesNamedTo(nameof(IReplPlatformClient.SetBreakpointsAsync), 0).ToArray(), expected);
        Assert.AreEqual(expected, _program.Module);
    }

    // an error in the program's module is said by the line the user typed it at: it is the module the shell knows for its own.
    [TestMethod]
    [Timeout(120_000)]
    [DynamicData(nameof(TheWays))]
    public async Task AnErrorFrame_InTheModuleOfTheDocument_IsSaidByTheLineNumber(string loaded, string savedAs)
    {
        await StartAsync(loaded, savedAs);

        Assert.AreEqual("10", ReplExecution.Where(_program, DocumentModule, _program.SourceLineOf(10)));
    }

    [TestMethod]
    [Timeout(120_000)]
    [DynamicData(nameof(TheWays))]
    public async Task TheHost_HoldsTheProgramOnce_AndFindsWhatItHidesOnce(string loaded, string savedAs)
    {
        await StartAsync(loaded, savedAs);
        await UseTheProgramAsync();

        // what the host holds: the module the shell runs, and the document the language server has open, which are one module when they are named alike.
        var body = _program.ToModuleSource();
        var run = ModulesNamedTo(nameof(IReplPlatformClient.ExecuteAsync), 1).Last();
        var names = new[] { run, DocumentModule }.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var sources = names.ToDictionary(name => name, name => ModuleWorkspace.StandardModule(name, body), StringComparer.OrdinalIgnoreCase);
        const string workspacesOwn = "Program";
        var host = await ModuleWorkspace.SemanticsAsync([], sources.GetValueOrDefault(workspacesOwn) ?? ModuleWorkspace.StandardModule(workspacesOwn),
            modules: [.. sources.Where(module => module.Key != workspacesOwn).Select(module => (module.Key, module.Value))]);

        var declaring = host.Modules.Where(model => model.Declarations.Any(declaration => declaration.Name == BasicProgramText.EntryPointName)).ToArray();
        var findings = host.Modules.Where(model => sources.ContainsKey(SymbolUri.ModuleNameOf(model.Module))).SelectMany(model =>
        {
            var name = SymbolUri.ModuleNameOf(model.Module);
            var uri = new Uri(Path.Combine(ModuleWorkspace.Root, $"{name}.bas"));
            return new ShadowedDeclarationAnalyzer().Analyze(new ModuleAnalysisContext(uri, new ModuleParser().Parse(uri, sources[name]), model));
        }).ToArray();

        Assert.HasCount(1, declaring, string.Join(", ", declaring.Select(model => model.Module)));
        // the local that hides VBA's Left is the one finding, said once, and the entry point hides nothing.
        Assert.HasCount(1, findings, string.Join("; ", findings.Select(finding => finding.Message)));
        StringAssert.Contains(findings[0].Message, "Left");
    }

    // a module the buffer was, before a SAVE-as or a NEW, is not left in the host: it would be a second copy of the code.
    [TestMethod]
    [Timeout(120_000)]
    public async Task AModuleThatTheBufferWas_IsDiscarded_WhenTheDocumentIsRenamed()
    {
        await StartAsync(loaded: "", savedAs: "Renamed.rdc");

        await _platform.Received().DiscardAsync(ReplProgram.ModuleName, Arg.Any<CancellationToken>());
        await _platform.DidNotReceive().DiscardAsync("Renamed", Arg.Any<CancellationToken>());
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task TheModuleOfALoadedFile_IsDiscarded_WhenTheProgramIsNew()
    {
        await StartAsync(loaded: "FIZZBUZZ.rdc", savedAs: "");

        await new NewReplCommand().ExecuteAsync(_context!, string.Empty, CancellationToken.None);

        await _platform.Received().DiscardAsync("FIZZBUZZ", Arg.Any<bool>(), Arg.Any<CancellationToken>());
        Assert.AreEqual(ReplProgram.ModuleName, _program.Module);
    }
}
