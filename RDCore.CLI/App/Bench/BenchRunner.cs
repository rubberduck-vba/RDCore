using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RDCore.Runtime.Support.Host.Handlers;
using RDCore.Runtime.Support.Host;
using RDCore.CLI.Host.Handlers;
using RDCore.External;
using RDCore.External.Interaction;
using RDCore.Parsing;
using RDCore.Runtime.Compiled;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Composer;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Server.Configuration;
using RDCore.Runtime.Semantics;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Symbols;
using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.IO.Abstractions;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Runtime;

namespace RDCore.CLI.App.Bench;

/// <summary>
/// What <c>rdc bench</c> is asked to do with a workspace.
/// </summary>
/// <param name="Runs">How many times each case is run.</param>
/// <param name="Filter">Only the cases whose <c>Module.Procedure</c> name contains this, without regard to case; every case when <see langword="null"/>.</param>
/// <param name="ListOnly">Whether the workspace is loaded and swept, and its cases listed, without running any of them.</param>
/// <param name="Engine">What runs the cases; the engine the environment says when <see langword="null"/>.</param>
/// <param name="WarmUp">How each case is warmed up before its timed runs; not at all when <see langword="null"/>.</param>
internal sealed record class BenchOptions(
    int Runs = 3, string? Filter = null, bool ListOnly = false, VBExecutionEngine? Engine = null, BenchWarmUp? WarmUp = null);

/// <summary>
/// How a case is warmed up before its timed runs: untimed runs, at least <paramref name="Runs"/> of them, until the JIT has compiled nothing for
/// <paramref name="Quiet"/>. The warm-up ends once <paramref name="Limit"/> has passed, after one run at least, whatever the JIT does.
/// </summary>
/// <remarks>
/// Tiered compilation recompiles a method at its optimized tier, with dynamic PGO, in the background, once it has been called 30 times and the JIT has been
/// idle for a while: a method called once a run is recompiled after 30 runs. Until then a run can take several times as long as the runs after it, for a
/// number of runs that differs from one process to the next. After it, the JIT goes on recompiling a few methods now and then; a short quiet spell ends the
/// warm-up.
/// </remarks>
/// <param name="Runs">The fewest warm-up runs.</param>
/// <param name="Quiet">How long the JIT compiles nothing before the warm-up ends.</param>
/// <param name="Limit">How long the warm-up of a case lasts at the most, whatever the JIT does and however few runs it made, after its first run.</param>
internal sealed record class BenchWarmUp(int Runs, TimeSpan Quiet, TimeSpan Limit)
{
    /// <summary>
    /// The warm-up of <c>rdc bench</c>: at least 31 runs, past the 30 calls that tier a method up, until the JIT has compiled nothing for 250 ms, for 5 seconds
    /// at the most.
    /// </summary>
    public static BenchWarmUp UntilTheJitIsQuiet { get; } = new(31, TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(5));

    /// <summary>
    /// What the report says of the warm-up, in English whatever the culture: the text is data the bench job and the reference file keep.
    /// </summary>
    public string Describe() => string.Create(CultureInfo.InvariantCulture,
        $"untimed runs of each case first, at least {Runs}, until the JIT compiles nothing for {Quiet.TotalMilliseconds:0} ms, "
        + $"for {Limit.TotalSeconds:0} s at the most");
}

/// <summary>
/// What a run of a benchmark case allocated, and the garbage collections made while it ran.
/// </summary>
/// <param name="Bytes">The bytes allocated while the run ran, on every thread of the process.</param>
/// <param name="Gen0">The collections of generation 0; a collection of generation 1 or 2 counts here too.</param>
/// <param name="Gen1">The collections of generation 1; a collection of generation 2 counts here too.</param>
/// <param name="Gen2">The collections of generation 2.</param>
internal readonly record struct BenchRunCost(long Bytes, int Gen0, int Gen1, int Gen2);

/// <summary>
/// A case of a benchmark, and how long each of its runs took - or the error that stopped it.
/// </summary>
/// <param name="Name">The case: <c>Module.Procedure</c>.</param>
/// <param name="Runs">
/// How long the call of the case's procedure took in each run: read inside the run, just before the call and just after it returns, as MS-VBA's harness
/// times a call.
/// </param>
/// <param name="Error">What stopped the case, when something did; no run that follows it is made.</param>
/// <param name="Costs">What each run allocated and the collections made while it ran, in the order of <paramref name="Runs"/>.</param>
/// <param name="WarmUpRuns">The untimed runs made before <paramref name="Runs"/> (<see cref="BenchOptions.WarmUp"/>).</param>
internal sealed record class BenchCase(
    string Name, IReadOnlyList<TimeSpan> Runs, string? Error = null, IReadOnlyList<BenchRunCost>? Costs = null, int WarmUpRuns = 0)
{
    /// <summary>The fastest run, which is the least disturbed by anything else the machine did.</summary>
    public TimeSpan? Min => Runs.Count == 0 ? null : Runs.Min();

    /// <summary>The run in the middle.</summary>
    public TimeSpan? Median => Runs.Count == 0 ? null : Runs.Order().ElementAt(Runs.Count / 2);

    /// <summary>
    /// What the fastest run allocated, and the collections made while it ran; none without a cost for each run.
    /// </summary>
    public BenchRunCost? FastestCost
    {
        get
        {
            if (Runs.Count == 0 || Costs is not { } costs || costs.Count != Runs.Count)
            {
                return null;
            }

            var fastest = 0;
            for (var run = 1; run < Runs.Count; run++)
            {
                if (Runs[run] < Runs[fastest])
                {
                    fastest = run;
                }
            }

            return costs[fastest];
        }
    }
}

/// <summary>
/// What <c>rdc bench</c> measured of a workspace: how long it took to get the code ready to run, then each case.
/// </summary>
/// <param name="Workspace">The workspace.</param>
/// <param name="Parse">Parsing every module.</param>
/// <param name="Symbols">Building the symbols of every module and defining them in the session.</param>
/// <param name="Load">Loading the code of every module: lowered, and analyzed statically.</param>
/// <param name="Sweep">From the first module loaded until the facts of every module are evaluated: the analysis sweep, which runs in the background as modules load.</param>
/// <param name="Compile">Compiling the procedures the cases called to IL, when the engine is <see cref="VBExecutionEngine.Compiled"/>: each the first time it was
/// called, which is in the first run of its case, a warm-up run when there is one.</param>
/// <param name="Cases">The cases, in the order the modules declare them.</param>
/// <param name="Problems">What kept a module from being parsed or loaded. While there is any, no case is run: each is refused with it.</param>
/// <param name="Indent">
/// Indenting the shell's program of <see cref="BenchRunner.ProgramLines"/> lines as the shell does (<see cref="RDCore.SDK.Formatting.ProgramIndenter"/>), the
/// fastest of <see cref="BenchRunner.IndentRuns"/> runs: the same program whatever the workspace; none when the cases are only listed, or when the filter does
/// not select <see cref="BenchRunner.IndentName"/>.
/// </param>
/// <param name="DirectCalls">How many calls compiled code made of compiled procedures through their typed entries, over every run of every case.</param>
/// <param name="IndirectCalls">How many calls compiled code made through the invoker, over every run of every case.</param>
/// <param name="FixedCost">
/// The bytes a run allocates whatever its case does: the smallest cost of at least <see cref="BenchRunner.FixedCostRuns"/> runs of an empty entry point
/// (<see cref="BenchRunner.FixedCostModule"/>), composed, warmed up and run as a case is. None when no case was run.
/// </param>
internal sealed record class BenchReport(
    ProgramWorkspace Workspace, TimeSpan Parse, TimeSpan Symbols, TimeSpan Load, TimeSpan Sweep, TimeSpan Compile, IReadOnlyList<BenchCase> Cases,
    IReadOnlyList<string> Problems, TimeSpan? Indent = null, long DirectCalls = 0, long IndirectCalls = 0, long? FixedCost = null)
{
    /// <summary>
    /// What a run allocated less <see cref="FixedCost"/>, never below zero: a run that allocates no more than the fixed cost is 0, whatever the noise.
    /// </summary>
    /// <param name="cost">What the run allocated.</param>
    /// <returns>The net bytes; none without a fixed cost.</returns>
    public long? NetOf(BenchRunCost cost) => FixedCost is { } fixedCost ? Math.Max(0, cost.Bytes - fixedCost) : null;
}

/// <summary>
/// What a build made of a workspace (<see cref="BenchRunner.BuildAsync"/>).
/// </summary>
/// <param name="Procedures">Each procedure compiled into the program's assembly, or found not to be, by module and in the order the module declares them.</param>
/// <param name="Problems">What kept a module from being parsed or loaded.</param>
/// <param name="Definitions">What was defined in the session, in order: what the built program defines in its own when it runs.</param>
/// <param name="Modules">The names of the modules that loaded.</param>
/// <param name="Provider">The session the workspace was loaded in, which the caller disposes.</param>
/// <param name="Environment">The environment the program was built for.</param>
/// <param name="Libraries">The descriptions of the libraries the project references, and of those they depend on: what the built program's session reads.</param>
internal sealed record class BuiltWorkspace(
    IReadOnlyList<(string Module, ProcedureCompilation Compilation)> Procedures, IReadOnlyList<string> Problems, IReadOnlyList<DefineSymbolsParams> Definitions,
    IReadOnlyList<string> Modules, EnvironmentSessionProvider Provider, RuntimeEnvironmentProfile Environment, IReadOnlyList<LibraryDescription> Libraries);

/// <summary>
/// Runs the benchmarks of a workspace in-process, the way the environment host runs a program: the session composed from the project, each module's symbols and
/// code defined in it, and each case run as a program of its own.
/// </summary>
/// <remarks>
/// <para>
/// A case is a <c>Public Sub</c> of a standard module whose name begins with <c>Bench</c> and that takes no arguments. It is timed from the moment it is started to
/// the moment it is over, with nothing else running: the analysis sweep that loading starts is waited for first. What it prints is discarded.
/// </para>
/// <para>
/// A benchmark reaches none of the outside world (<see cref="ExternalWorld.None"/>): a dialog answers itself, and nothing is called through COM or a
/// <c>Declare</c>. A benchmark measures the interpreter, and not what it waits for. A workspace that is compiled or built reaches none of it either. A
/// program loaded to be run (<see cref="LoadProgramAsync"/>) reaches the machine's outside world, as the program <c>rdc build</c> builds of it does.
/// </para>
/// </remarks>
/// <param name="environment">The environment the session is composed for.</param>
/// <param name="fileSystem">The file system the workspace is on.</param>
/// <param name="errorDetails">Records the details of the run-time errors raised.</param>
/// <param name="loggers">Makes the loggers of the host's parts.</param>
/// <param name="libraries">
/// Where the descriptions of the libraries a project references are found: the platform's, as the environment host has them, so that a workspace that
/// references Excel is benched with Excel's types.
/// </param>
/// <param name="options">
/// The workspace's settings: which of its documents may have statements outside their procedures (<see cref="SdkWorkspaceOptions.FileLevelStatements"/>).
/// The defaults when none are given, under which a script (a <c>.vbs</c> document) has them.
/// </param>
internal sealed class BenchRunner(
    RuntimeEnvironmentProfile environment, IFileSystem fileSystem, IErrorDetailsRecorder errorDetails, ILoggerFactory loggers, ILibrarySource libraries,
    IOptions<SdkAppOptions>? options = null)
{
    private readonly IOptions<SdkWorkspaceOptions> _workspace
        = Microsoft.Extensions.Options.Options.Create(options?.Value.Workspace ?? new SdkWorkspaceOptions());

    private readonly WorkspaceProgramLoader _loader = new(fileSystem, errorDetails, loggers, libraries, options);

    /// <summary>What the name of a case begins with.</summary>
    public const string CasePrefix = "Bench";

    /// <summary>The lines of the shell's program whose indentation is timed: as many as a long paste at the prompt.</summary>
    public const int ProgramLines = 5000;

    /// <summary>
    /// The name the indentation of the shell's program goes by: a filter selects it as it selects a case.
    /// </summary>
    public const string IndentName = "Indent.Program";

    /// <summary>
    /// How many times the shell's program is indented, whatever <c>--runs</c> says: the fastest run is reported.
    /// </summary>
    public const int IndentRuns = 10;

    /// <summary>
    /// The module the runner adds to the workspace it runs cases of: one empty <c>Sub</c> (<see cref="FixedCostProcedure"/>), whose runs are the fixed cost
    /// of a run (<see cref="BenchReport.FixedCost"/>).
    /// </summary>
    public const string FixedCostModule = "RdcBenchFixedCost";

    /// <summary>
    /// The empty <c>Sub</c> of <see cref="FixedCostModule"/>.
    /// </summary>
    public const string FixedCostProcedure = "RunNothing";

    /// <summary>
    /// The fewest runs of the empty entry point, whatever <c>--runs</c> says: the smallest of their costs is the fixed cost.
    /// </summary>
    public const int FixedCostRuns = 5;

    /// <summary>The environment the session is composed for: what runs the cases, and how they are built.</summary>
    public RuntimeEnvironmentProfile Environment => environment;

    /// <summary>
    /// The workspace's settings, which its modules are parsed and listed by (<see cref="ProgramWorkspace.LoadAsync"/>).
    /// </summary>
    public SdkWorkspaceOptions Workspace => _workspace.Value;

    /// <summary>
    /// Loads <paramref name="workspace"/>, waits for its analysis sweep, and runs its cases.
    /// </summary>
    /// <param name="workspace">The workspace.</param>
    /// <param name="options">How many runs, and of which cases.</param>
    /// <param name="progress">Told the name of each case as it is about to be run.</param>
    /// <param name="token">Stops the benchmark between two runs, and the run that is going on.</param>
    public async Task<BenchReport> RunAsync(
        ProgramWorkspace workspace, BenchOptions options, Action<string>? progress = null, CancellationToken token = default)
    {
        // whatever implements the environment: --engine is never ignored.
        var profile = options.Engine is { } engine ? environment with { ExecutionEngine = engine } : environment;

        // the module of the empty entry point, loaded with the workspace into its session, unless the workspace has a module of that name of its own.
        var withEmpty = !options.ListOnly
            && !workspace.Modules.Any(module => string.Equals(module.Name, FixedCostModule, StringComparison.OrdinalIgnoreCase));
        var load = await _loader.LoadAsync(withEmpty ? WithFixedCostModule(workspace) : workspace, profile, ExternalWorld.None, token);
        using var provider = load.Provider;

        // nothing of the project runs while a module of it does not load (RD-VBAL 2.6.1): each case is refused with what keeps the modules from loading.
        var refused = load.Problems.Count > 0 ? $"{ExecutionOutcome.SyntaxError} {string.Join("; ", load.Problems)}" : null;
        var selected = Cases(provider.Session, load.Loaded).Where(found => Selected(found.Name, options.Filter)).ToList();

        // what a run costs whatever its case does: the smallest of several runs of the empty entry point, warmed up and run as a case is.
        long? fixedCost = null;
        if (withEmpty && refused is null && selected.Count > 0 && FixedCostEntryPoint(provider.Session) is { } empty)
        {
            var measured = await RunCaseAsync(provider, FixedCostModule, empty, Math.Max(options.Runs, FixedCostRuns), options.WarmUp, token);
            fixedCost = measured.Error is null && measured.Costs is { Count: > 0 } costs ? costs.Min(cost => cost.Bytes) : null;
        }

        var cases = new List<BenchCase>();
        foreach (var (name, entryPoint) in selected)
        {
            if (options.ListOnly)
            {
                cases.Add(new BenchCase(name, []));
                continue;
            }

            if (refused is not null)
            {
                cases.Add(new BenchCase(name, [], refused));
                continue;
            }

            progress?.Invoke(name);
            cases.Add(await RunCaseAsync(provider, name, entryPoint, options.Runs, options.WarmUp, token));
        }

        // a bench of its own, run when the filter selects it: a run of one case does not wait for it, and it is run IndentRuns times whatever --runs says.
        var indent = options.ListOnly || !Selected(IndentName, options.Filter) ? (TimeSpan?)null : IndentProgram(IndentRuns);

        // how compiled code made its calls: what says which way a case that calls ran.
        var (direct, indirect) = provider.Image.CompiledCalls;
        return new BenchReport(workspace, load.Parse, load.Symbols, load.Load, load.Sweep, provider.Image.CompilationTime, cases, load.Problems, indent,
            direct, indirect, fixedCost);
    }

    // the workspace with the module of the empty entry point, in its project as in its files: a Sub that is not named for a case, and is never listed as one.
    private static ProgramWorkspace WithFixedCostModule(ProgramWorkspace workspace) => workspace with
    {
        Project = workspace.Project.WithModule(new RDCoreModule { RelativeUri = $"{FixedCostModule}.bas" }),
        Modules =
        [
            .. workspace.Modules,
            new ProgramWorkspaceModule(FixedCostModule, ModuleType.StdModule, $"{FixedCostModule}.bas",
                $"Attribute VB_Name = \"{FixedCostModule}\"\r\nPublic Sub {FixedCostProcedure}()\r\nEnd Sub\r\n"),
        ],
    };

    private static VBTypeMemberSymbol? FixedCostEntryPoint(IRuntimeSession session)
        => session.Symbols.TryResolveValue(FixedCostModule, GlobalSymbols.UnresolvedSymbol, out var module)
            ? session.Symbols.MembersOf(module.Uri).OfType<VBProcedureMemberSymbol>().SingleOrDefault(procedure => procedure.Name == FixedCostProcedure)
            : null;

    /// <summary>
    /// Indents the shell's program of <see cref="ProgramLines"/> lines - a quarter of them the openers of blocks - as the shell does before it lists the program,
    /// saves it or tells the language server of it: one parse of the program, and the indenter's edits made on its lines.
    /// </summary>
    /// <param name="runs">How many times it is indented, after once to have the parser ready.</param>
    /// <returns>The fastest of the runs.</returns>
    internal static TimeSpan IndentProgram(int runs)
    {
        string[] statements = [.. Enumerable.Range(1, ProgramLines).Select(line => (line % 4) switch
        {
            1 => $"If X > {line} Then",
            2 => $"X = X + {line}",
            3 => "End If",
            _ => $"Y = {line}",
        })];
        var parser = new ModuleParser();
        var uri = new Uri($"untitled:{CasePrefix}{SDK.Workspace.BasicProgramText.Extension}");
        Func<string, ModuleParseResult> parse = text => parser.Parse(uri, text);
        SDK.Formatting.ProgramIndenter.Indent(statements, parse, SDK.Formatting.CodeFormattingOptions.Default);

        var fastest = TimeSpan.MaxValue;
        for (var run = 0; run < Math.Max(1, runs); run++)
        {
            var stopwatch = Stopwatch.StartNew();
            SDK.Formatting.ProgramIndenter.Indent(statements, parse, SDK.Formatting.CodeFormattingOptions.Default);
            fastest = TimeSpan.FromTicks(Math.Min(fastest.Ticks, stopwatch.Elapsed.Ticks));
        }

        return fastest;
    }

    /// <summary>
    /// Binds the names of <paramref name="workspace"/>, with nothing loaded or run: what <c>rdc port</c> reads a form's code by.
    /// </summary>
    /// <param name="workspace">The workspace.</param>
    /// <returns>The modules and what their names are bound to; and what kept a module from being parsed.</returns>
    public (ComposedWorkspace Workspace, IReadOnlyList<string> Problems) Compose(ProgramWorkspace workspace)
    {
        var problems = new List<string>();
        return (_loader.Compose(workspace, environment, problems), problems);
    }

    /// <summary>
    /// Loads <paramref name="workspace"/>, and compiles each procedure of each module that loaded, as its first call would: whether it runs compiled, and
    /// what keeps it in the interpreter when it does not.
    /// </summary>
    /// <param name="workspace">The workspace.</param>
    /// <param name="token">Stops the load.</param>
    /// <returns>Each procedure, by module and in the order the module declares them; and what kept a module from being parsed or loaded.</returns>
    public async Task<(IReadOnlyList<(string Module, ProcedureCompilation Compilation)> Procedures, IReadOnlyList<string> Problems)> CompileAsync(
        ProgramWorkspace workspace, CancellationToken token = default)
    {
        var load = await _loader.LoadAsync(workspace, environment, ExternalWorld.None, token);
        using var provider = load.Provider;
        var session = provider.Session;
        var pipeline = RuntimeExecutionPipeline.Create(session, provider.Image, errorDetails, token, outside: provider.Outside);
        var procedures = new List<(string Module, ProcedureCompilation Compilation)>();
        foreach (var module in load.Loaded)
        {
            if (!session.Symbols.TryGetModule(module.Name, out var symbol))
            {
                continue;
            }

            foreach (var procedure in session.Symbols.MembersOf(symbol.Uri).OfType<VBTypeMemberSymbol>().OrderBy(member => member.Range.Start.Line))
            {
                if (ProcedureCompilation.Of(provider.Image, session, pipeline.Executor, procedure) is { } compilation)
                {
                    procedures.Add((module.Name, compilation));
                }
            }
        }

        return (procedures, load.Problems);
    }

    /// <summary>
    /// Loads <paramref name="workspace"/>, and compiles each procedure of each module that loaded into <paramref name="builder"/>, as its first call would:
    /// what <c>rdc build</c> makes of a workspace.
    /// </summary>
    /// <param name="workspace">The workspace.</param>
    /// <param name="builder">The program's assembly.</param>
    /// <param name="profile">The environment the program is built for; the runner's when omitted.</param>
    /// <param name="token">Stops the load.</param>
    public async Task<BuiltWorkspace> BuildAsync(ProgramWorkspace workspace, ProgramAssemblyBuilder builder, RuntimeEnvironmentProfile? profile = null,
        CancellationToken token = default)
    {
        var definitions = new List<DefineSymbolsParams>();
        // the program is built in the language it is loaded in, and runs in it (BuiltEnvironment).
        var built = WorkspaceProgramLoader.InTheLanguageOf(workspace, profile ?? environment);
        var load = await _loader.LoadAsync(workspace, built, ExternalWorld.None, token, definitions);
        var procedures = new List<(string Module, ProcedureCompilation Compilation)>();
        try
        {
            var session = load.Provider.Session;
            var pipeline = RuntimeExecutionPipeline.Create(session, load.Provider.Image, errorDetails, token, outside: load.Provider.Outside);
            foreach (var module in load.Loaded)
            {
                if (!session.Symbols.TryGetModule(module.Name, out var symbol))
                {
                    continue;
                }

                foreach (var procedure in session.Symbols.MembersOf(symbol.Uri).OfType<VBTypeMemberSymbol>().OrderBy(member => member.Range.Start.Line))
                {
                    if (builder.Add(load.Provider.Image, session, pipeline.Executor, procedure) is { } compilation)
                    {
                        procedures.Add((module.Name, compilation));
                    }
                }
            }
        }
        catch
        {
            await load.Provider.DisposeAsync(errorDetails);
            throw;
        }

        return new BuiltWorkspace(procedures, load.Problems, definitions, [.. load.Loaded.Select(loaded => loaded.Name)], load.Provider, built,
            load.Libraries);
    }

    /// <summary>
    /// Loads <paramref name="workspace"/> to run it, as <c>rdc run</c> does: the session composed for <paramref name="profile"/> and the outside world of the
    /// machine, every module defined and loaded, and the analysis sweep waited for.
    /// </summary>
    /// <param name="workspace">The workspace.</param>
    /// <param name="profile">The environment the program runs in; the runner's when omitted.</param>
    /// <param name="dialogs">Who answers the program's dialogs in place of the machine's own; the machine's when omitted.</param>
    /// <param name="token">Stops the load.</param>
    /// <returns>The session, which the caller disposes; the modules that loaded; and what kept a module from being parsed or loaded.</returns>
    public async Task<(EnvironmentSessionProvider Provider, IReadOnlyList<string> Modules, IReadOnlyList<string> Problems)> LoadProgramAsync(
        ProgramWorkspace workspace, RuntimeEnvironmentProfile? profile = null, IUserInteraction? dialogs = null, CancellationToken token = default)
    {
        // a program reaches the outside world of the machine, as the built program does: its automation servers, its native libraries and its dialogs; and it
        // calls the libraries its policy trusts in this process, which runs it alone.
        var outside = MachineExternal.InProcess(dialogs is null ? MachineExternal.World : MachineExternal.World with { Interaction = dialogs });
        var load = await _loader.LoadAsync(workspace, profile ?? environment, outside, token);
        return (load.Provider, [.. load.Loaded.Select(loaded => loaded.Name)], load.Problems);
    }

    private static bool Selected(string name, string? filter) => filter is not { Length: > 0 } || name.Contains(filter, StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<(string Name, VBTypeMemberSymbol EntryPoint)> Cases(IRuntimeSession session, IReadOnlyList<ParsedModule> modules)
    {
        foreach (var module in modules)
        {
            if (!session.Symbols.TryResolveValue(module.Name, GlobalSymbols.UnresolvedSymbol, out var symbol))
            {
                continue;
            }

            foreach (var procedure in CasesOf(module.Kind, session.Symbols.MembersOf(symbol.Uri)))
            {
                yield return ($"{module.Name}.{procedure.Name}", procedure);
            }
        }
    }

    // the cases of a module, among its members: every Public Sub of a standard module that is named for a case and takes nothing, in the order the module
    // declares them.
    internal static IEnumerable<VBProcedureMemberSymbol> CasesOf(ModuleType kind, IEnumerable<Symbol> members)
        => kind is not ModuleType.StdModule
            ? []
            : members.OfType<VBProcedureMemberSymbol>()
                .Where(procedure => procedure is not (VBPropertyLetMemberSymbol or VBPropertySetMemberSymbol)
                    && procedure.Name.StartsWith(CasePrefix, StringComparison.OrdinalIgnoreCase)
                    && procedure.AccessModifier is SDK.Model.AccessModifier.Public or SDK.Model.AccessModifier.Implicit
                    && procedure.Parameters.IsEmpty)
                .OrderBy(procedure => procedure.Range.Start.Line);

    private async Task<BenchCase> RunCaseAsync(
        EnvironmentSessionProvider provider, string name, VBTypeMemberSymbol entryPoint, int runs, BenchWarmUp? warmUp, CancellationToken token)
    {
        // a pipeline per run, as the host composes one per request: its cancellation is the run's. A timed run's is composed before its heap is collected
        // and its stopwatch starts, so neither the time it takes nor what it allocates is the run's.
        RuntimeExecutionPipeline Compose()
            => RuntimeExecutionPipeline.Create(provider.Session, provider.Image, errorDetails, token, outside: provider.Outside);
        Task<ExecuteResult> RunAsync(RuntimeExecutionPipeline pipeline) => provider.Execution.RunAsync(_ => pipeline, entryPoint, debug: false, token);

        var warmUpRuns = 0;
        if (warmUp is not null)
        {
            // untimed, and what they allocate and collect is not the case's.
            var elapsed = Stopwatch.StartNew();
            var quiet = Stopwatch.StartNew();
            var compiled = JitInfo.GetCompiledMethodCount(currentThread: false);
            // a case slow enough to reach the limit first has run its loops long enough for the JIT to have replaced them.
            while (warmUpRuns == 0 || (elapsed.Elapsed < warmUp.Limit && (warmUpRuns < warmUp.Runs || quiet.Elapsed < warmUp.Quiet)))
            {
                token.ThrowIfCancellationRequested();
                var result = await RunAsync(Compose());
                warmUpRuns++;
                if (result.Outcome is not ExecutionOutcome.Completed)
                {
                    return new BenchCase(name, [], Failure(result), [], warmUpRuns);
                }

                // the JIT's background thread counts: a method recompiled at a higher tier is compiled again.
                if (JitInfo.GetCompiledMethodCount(currentThread: false) is var now && now != compiled)
                {
                    compiled = now;
                    quiet.Restart();
                }
            }
        }

        var times = new List<TimeSpan>(runs);
        var costs = new List<BenchRunCost>(runs);
        for (var run = 0; run < runs; run++)
        {
            token.ThrowIfCancellationRequested();
            var pipeline = Compose();

            // every run starts from a collected heap, so a collection inside it depends on what the run allocates and keeps, not on the runs and
            // cases before it. The finalizers a collection queues run before the run starts: .NET's shared array pool trims itself on the finalizer
            // thread after each full collection, and what it allocates would otherwise be counted in the run's allocation, about 7 KB.
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            GC.WaitForPendingFinalizers();

            var bytes = GC.GetTotalAllocatedBytes(precise: true);
            int gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1), gen2 = GC.CollectionCount(2);
            var result = await RunAsync(pipeline);
            var cost = new BenchRunCost(GC.GetTotalAllocatedBytes(precise: true) - bytes,
                GC.CollectionCount(0) - gen0, GC.CollectionCount(1) - gen1, GC.CollectionCount(2) - gen2);

            if (result.Outcome is not ExecutionOutcome.Completed)
            {
                return new BenchCase(name, times, Failure(result), costs, warmUpRuns);
            }

            // the time of the call of the case's procedure, taken inside the run, as MS-VBA's harness times the call: the run's own start (its thread, its
            // pipeline's turn) is in the allocation above and in no time.
            if (pipeline.EntryCallTime is not { } called)
            {
                return new BenchCase(name, times, "the run reported no time for the call of the case", costs, warmUpRuns);
            }

            times.Add(called);
            costs.Add(cost);
        }

        return new BenchCase(name, times, Costs: costs, WarmUpRuns: warmUpRuns);
    }

    // what the error says beyond its description follows it: it is what says a Declare was not called because a benchmark reaches no library.
    private static string Failure(ExecuteResult result)
    {
        var said = result.Outcome is ExecutionOutcome.RuntimeError
            ? $"{result.ErrorCode} {result.ErrorMessage}"
            : $"{result.Outcome} {result.ErrorMessage}".Trim();
        return result.ErrorVerbose is { } verbose ? $"{said}: {verbose}" : said;
    }
}
