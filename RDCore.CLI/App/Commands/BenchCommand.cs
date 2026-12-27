using CommandLine;
using RDCore.CLI.App.Bench;
using RDCore.CLI.ConsoleIO;
using RDCore.Runtime.Composer;
using RDCore.SDK.Formatting;
using RDCore.SDK.Workspace;
using System.Diagnostics;
using System.Globalization;
using System.IO.Abstractions;
using System.Reflection;
using System.Runtime.InteropServices;

namespace RDCore.CLI.App.Commands;

internal sealed class BenchCommandOptions
{
    [Value(0, MetaName = "path", Required = false, HelpText = nameof(Resources.Bench_PathHelp), ResourceType = typeof(Resources))]
    public string? Path { get; set; }

    [Option('r', "runs", Default = 3, HelpText = nameof(Resources.Bench_RunsHelp), ResourceType = typeof(Resources))]
    public int Runs { get; set; } = 3;

    [Option('f', "filter", HelpText = nameof(Resources.Bench_FilterHelp), ResourceType = typeof(Resources))]
    public string? Filter { get; set; }

    [Option('l', "list", HelpText = nameof(Resources.Bench_ListHelp), ResourceType = typeof(Resources))]
    public bool List { get; set; }

    [Option('e', "engine", HelpText = nameof(Resources.Bench_EngineHelp), ResourceType = typeof(Resources))]
    public RDCore.SDK.Runtime.Abstract.Execution.VBExecutionEngine? Engine { get; set; }

    [Option("no-warm-up", HelpText = nameof(Resources.Bench_NoWarmUpHelp), ResourceType = typeof(Resources))]
    public bool NoWarmUp { get; set; }

    [Option("format", HelpText = nameof(Resources.Bench_FormatHelp), ResourceType = typeof(Resources))]
    public bool Format { get; set; }
}

/// <summary>
/// <c>rdc bench [path]</c>: times the interpreter on a workspace - parsing, loading and sweeping it, then each of its cases - and prints what it measured.
/// </summary>
/// <remarks>
/// A case is a <c>Public Sub Bench*()</c> of a standard module (<see cref="BenchRunner"/>). Nothing is asserted: the numbers are for comparing one build with
/// another, and a case that raises an error says so instead. With no path, the corpus built into <c>rdc</c> is run: arithmetic loops over <c>Long</c>,
/// <c>Double</c> and <c>Variant</c>, strings, arrays, and calls to procedures, objects and the standard library. The <c>indent</c> row is the shell's: a program of
/// <see cref="BenchRunner.ProgramLines"/> numbered lines indented as the shell indents it before it lists it (<see cref="BenchRunner.IndentProgram"/>), the same
/// whatever the workspace: the fastest of <see cref="BenchRunner.IndentRuns"/> runs, whatever <c>--runs</c> says. A filter selects it by its name,
/// <see cref="BenchRunner.IndentName"/>, as it selects a case.
/// </remarks>
/// <param name="writer">Writes the platform's messages: what went wrong.</param>
/// <param name="fileSystem">The file system the workspace is on.</param>
/// <param name="projects">Reads a <c>.rdproj</c>.</param>
/// <param name="runner">Runs the benchmark.</param>
/// <param name="output">Where the report is written; the console unless said otherwise.</param>
internal sealed class BenchCommand(IConsoleMessageWriter writer, IFileSystem fileSystem, IProjectFileLoader projects, BenchRunner runner, TextWriter? output = null)
    : CliCommand<BenchCommandOptions>
{
    /// <summary>The prefix of the names of the corpus files embedded in the assembly.</summary>
    public const string CorpusResourcePrefix = "Bench/Corpus/";

    private TextWriter Output => output ?? System.Console.Out;

    public override string Name => CommandNames.BenchCommand.Name;
    public override IReadOnlyList<string> Aliases => [CommandNames.BenchCommand.Alias];
    public override string Summary => Resources.Bench_Summary;
    public override bool RunsPrograms => true;

    protected override async Task<int> ExecuteAsync(BenchCommandOptions options, CancellationToken token)
    {
        if (options.Runs < 1)
        {
            writer.Error(Resources.Bench_RunsMustBePositive);
            return 2;
        }

        var corpus = options.Path is null ? ExtractCorpus() : null;
        try
        {
            var (workspace, failure) = await ProgramWorkspace.TryLoadAsync(fileSystem, projects, corpus ?? options.Path!, token,
                runner.Environment.AnsiCodePage, inItsProject: false, runner.Workspace);
            if (workspace is null)
            {
                writer.Error(failure!);
                return 1;
            }

            WriteHeader(workspace, corpus is not null, options.Engine ?? runner.Environment.ExecutionEngine);
            if (options.Format)
            {
                WriteFormatting(workspace, options.Runs, token);
                return 0;
            }

            // tiered compilation settles a case's code over its first runs, for a number of them that differs from one process to the next.
            var warmUp = options.NoWarmUp ? null : BenchWarmUp.UntilTheJitIsQuiet;
            var report = await runner.RunAsync(
                workspace, new BenchOptions(options.Runs, options.Filter, options.List, options.Engine, warmUp), name => Output.WriteLine($"  running {name}"),
                token);
            WriteReport(report, options.List, warmUp);
            return report.Problems.Count > 0 || report.Cases.Any(benchCase => benchCase.Error is not null) ? 1 : 0;
        }
        finally
        {
            if (corpus is not null && fileSystem.Directory.Exists(corpus))
            {
                fileSystem.Directory.Delete(corpus, recursive: true);
            }
        }
    }

    private string ExtractCorpus() => ExtractCorpus(fileSystem);

    /// <summary>
    /// Writes the corpus built into <c>rdc</c> to a folder of its own for a session to read, as any workspace is.
    /// </summary>
    /// <returns>The folder, which the caller deletes.</returns>
    internal static string ExtractCorpus(IFileSystem fileSystem) => ExtractResources(fileSystem, CorpusResourcePrefix, "bench");

    /// <summary>
    /// Writes the files embedded in <c>rdc</c> under <paramref name="prefix"/> to a folder of their own, named for <paramref name="name"/> and this process.
    /// </summary>
    /// <param name="fileSystem">The file system the folder is made on.</param>
    /// <param name="prefix">The prefix of the names of the embedded files; each file is written under its name without it.</param>
    /// <param name="name">The folder's parent, under the <c>RDCore</c> folder of the temporary folder.</param>
    /// <returns>The folder, which the caller deletes.</returns>
    internal static string ExtractResources(IFileSystem fileSystem, string prefix, string name)
    {
        var folder = fileSystem.Path.Combine(fileSystem.Path.GetTempPath(), "RDCore", name, Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        fileSystem.Directory.CreateDirectory(folder);

        var assembly = typeof(BenchCommand).Assembly;
        foreach (var resource in assembly.GetManifestResourceNames().Where(each => each.StartsWith(prefix, StringComparison.Ordinal)))
        {
            using var stream = assembly.GetManifestResourceStream(resource)!;
            using var reader = new StreamReader(stream);
            fileSystem.File.WriteAllText(fileSystem.Path.Combine(folder, resource[prefix.Length..]), reader.ReadToEnd());
        }

        return folder;
    }

    private void WriteHeader(ProgramWorkspace workspace, bool builtIn, RDCore.SDK.Runtime.Abstract.Execution.VBExecutionEngine engine)
    {
        var runtime = typeof(Runtime.Execution.RuntimeExecutionPipeline).Assembly;
        var configuration = runtime.GetCustomAttribute<DebuggableAttribute>()?.IsJITOptimizerDisabled == true ? "Debug" : "Release";
        Output.WriteLine($"rdc bench · {configuration} · {RuntimeInformation.FrameworkDescription} · {RuntimeInformation.OSDescription} {RuntimeInformation.ProcessArchitecture} · {Environment.ProcessorCount} cores");
        Output.WriteLine($"engine     {engine} · {runner.Environment.Configuration}");
        Output.WriteLine($"workspace  {(builtIn ? Resources.Bench_BuiltInCorpus : workspace.Root)} ({workspace.Modules.Count} modules)");
    }

    private void WriteReport(BenchReport report, bool listOnly, BenchWarmUp? warmUp)
    {
        Output.WriteLine();
        Output.WriteLine($"{"parse",-10}{Milliseconds(report.Parse),12}");
        Output.WriteLine($"{"symbols",-10}{Milliseconds(report.Symbols),12}");
        Output.WriteLine($"{"load",-10}{Milliseconds(report.Load),12}");
        Output.WriteLine($"{"sweep",-10}{Milliseconds(report.Sweep),12}");
        Output.WriteLine($"{"compile",-10}{Milliseconds(report.Compile),12}");
        if (report.DirectCalls + report.IndirectCalls > 0)
        {
            Output.WriteLine($"{"calls",-10}{report.DirectCalls.ToString("N0", CultureInfo.InvariantCulture),12} direct, "
                + $"{report.IndirectCalls.ToString("N0", CultureInfo.InvariantCulture)} through the invoker");
        }

        if (report.Indent is { } indent)
        {
            Output.WriteLine($"{"indent",-10}{Milliseconds(indent),12}  ({BenchRunner.ProgramLines.ToString("N0", CultureInfo.InvariantCulture)} lines)");
        }

        if (!listOnly)
        {
            // the untimed runs made before the timed ones, over every case: no figure of the cases' comes from them.
            var warmUpRuns = report.Cases.Sum(benchCase => benchCase.WarmUpRuns).ToString("N0", CultureInfo.InvariantCulture);
            Output.WriteLine(warmUp is null ? $"{"warm-up",-10}{"none",12}" : $"{"warm-up",-10}{warmUpRuns,12} runs: {warmUp.Describe()}");
        }

        // what every run allocates whatever its case does, once; each case's net is what its fastest run allocated less it.
        if (report.FixedCost is { } fixedCost)
        {
            Output.WriteLine($"{"fixed cost",-10}{Kilobytes(fixedCost),12}  a run of an empty entry point, "
                + $"the smallest of {BenchRunner.FixedCostRuns} runs at least");
            Output.WriteLine($"{"net",-10}{"",12}  allocated less the fixed cost, 0 at the least; a first growth of the runtime's caches stays in it");
        }

        foreach (var problem in report.Problems)
        {
            writer.Error(problem);
        }

        if (report.Cases.Count == 0)
        {
            Output.WriteLine();
            Output.WriteLine(Resources.Bench_NoCases);
            return;
        }

        var width = Math.Max(30, report.Cases.Max(benchCase => benchCase.Name.Length) + 2);
        Output.WriteLine();
        if (listOnly)
        {
            foreach (var benchCase in report.Cases)
            {
                Output.WriteLine(benchCase.Name);
            }

            return;
        }

        // allocated and gc 0/1/2: what the fastest run allocated, and the collections of each generation made while it ran; net, what it allocated less the
        // fixed cost, never below zero, when there is one (BenchReport.NetOf).
        var net = report.FixedCost is null ? string.Empty : $"{"net",10}";
        Output.WriteLine($"{"case".PadRight(width)}{"runs",6}{"min",14}{"median",14}{"allocated",14}{net}{"gc 0/1/2",12}");
        foreach (var benchCase in report.Cases)
        {
            Output.WriteLine(benchCase.Error is { } error
                ? $"{benchCase.Name.PadRight(width)}{benchCase.Runs.Count,6}  {error}"
                : $"{benchCase.Name.PadRight(width)}{benchCase.Runs.Count,6}{Milliseconds(benchCase.Min!.Value),14}{Milliseconds(benchCase.Median!.Value),14}{Cost(benchCase.FastestCost, report)}");
        }
    }

    private static string Cost(BenchRunCost? cost, BenchReport report) => cost is { } each
        ? $"{Kilobytes(each.Bytes),14}{(report.NetOf(each) is { } net ? $"{Kilobytes(net),10}" : string.Empty)}{$"{each.Gen0}/{each.Gen1}/{each.Gen2}",12}"
        : string.Empty;

    private static string Kilobytes(long bytes) => (bytes / 1024.0).ToString("0", CultureInfo.InvariantCulture) + " KB";

    // each module's parse, indentation and edits applied with the default settings, the slowest first; then the totals, and those with every alignment on. The
    // first time every module is formatted, before the code is compiled to its fastest, is the cold total; what is measured after it is a server's that is warm.
    private void WriteFormatting(ProgramWorkspace workspace, int runs, CancellationToken token)
    {
        var aligned = CodeFormattingOptions.Default with { AlignDims = true, AlignContinuations = true, AlignCommentsWithCode = true };
        var cold = FormattingBench.Run(workspace, aligned, 1, token);
        var cases = FormattingBench.Run(workspace, CodeFormattingOptions.Default, runs, token);
        var alignedCases = FormattingBench.Run(workspace, aligned, runs, token);

        var width = Math.Max(30, cases.Max(each => each.Module.RelativePath.Length) + 2);
        Output.WriteLine();
        Output.WriteLine($"{"module".PadRight(width)}{"lines",7}{"edits",7}{"parse",12}{"indent",12}{"apply",12}{"both, median",14}");
        foreach (var each in cases.OrderByDescending(each => each.IndentMin + each.ApplyMin))
        {
            Output.WriteLine($"{each.Module.RelativePath.PadRight(width)}{each.Lines,7}{each.Edits,7}{Milliseconds(each.ParseMin),12}{Milliseconds(each.IndentMin),12}{Milliseconds(each.ApplyMin),12}{Milliseconds(each.Median),14}");
        }

        Output.WriteLine();
        foreach (var (name, measured) in new[] { ("total", cases), ("every alignment on", alignedCases), ("cold, every alignment on", cold) })
        {
            Output.WriteLine($"{name.PadRight(width)}{measured.Sum(each => each.Lines),7}{measured.Sum(each => each.Edits),7}{Milliseconds(Total(measured, each => each.ParseMin)),12}{Milliseconds(Total(measured, each => each.IndentMin)),12}{Milliseconds(Total(measured, each => each.ApplyMin)),12}{Milliseconds(Total(measured, each => each.Median)),14}");
        }
    }

    private static TimeSpan Total(IEnumerable<FormattingCase> cases, Func<FormattingCase, TimeSpan> time) => cases.Aggregate(TimeSpan.Zero, (sum, each) => sum + time(each));

    private static string Milliseconds(TimeSpan time) => time.TotalMilliseconds.ToString("0.000", CultureInfo.InvariantCulture) + " ms";
}
