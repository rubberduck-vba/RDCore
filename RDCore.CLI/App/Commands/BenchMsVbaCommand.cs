using CommandLine;
using RDCore.CLI.App.Bench;
using RDCore.CLI.ConsoleIO;
using RDCore.CLI.ConsoleIO.Model;
using RDCore.SDK.Runtime;
using System.Globalization;
using System.IO.Abstractions;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace RDCore.CLI.App.Commands;

internal sealed class BenchMsVbaCommandOptions
{
    [Option('o', "out", Default = "msvba.json", HelpText = nameof(Resources.BenchMsVba_OutHelp), ResourceType = typeof(Resources))]
    public string Out { get; set; } = "msvba.json";

    [Option("only", Separator = ',', HelpText = nameof(Resources.BenchMsVba_OnlyHelp), ResourceType = typeof(Resources))]
    public IEnumerable<string> Only { get; set; } = [];

    [Option("rounds", Default = 5, HelpText = nameof(Resources.BenchMsVba_RoundsHelp), ResourceType = typeof(Resources))]
    public int Rounds { get; set; } = 5;

    [Option("excel-rounds", Default = 3, HelpText = nameof(Resources.BenchMsVba_ExcelRoundsHelp), ResourceType = typeof(Resources))]
    public int ExcelRounds { get; set; } = 3;

    [Option('r', "runs", Default = 7, HelpText = nameof(Resources.BenchMsVba_RunsHelp), ResourceType = typeof(Resources))]
    public int Runs { get; set; } = 7;

    [Option("excel-runs", Default = 5, HelpText = nameof(Resources.BenchMsVba_ExcelRunsHelp), ResourceType = typeof(Resources))]
    public int ExcelRuns { get; set; } = 5;
}

/// <summary>
/// <c>rdc bench-msvba</c>: the reference run of the benchmark. The sections of the reference data (<see cref="ReferenceData.Sections"/>: the built-in corpus,
/// the Excel automation cases and the Declare cases) are run in MS-VBA and in RD-VBA, each in alternated rounds of its own on this machine, and the fastest
/// run of each case on each side is written as the reference data the CI bench job reads (<see cref="ReferenceData"/>), each section with its own stamp.
/// </summary>
/// <remarks>
/// <para>
/// MS-VBA's side of a round is a new hidden Excel (<see cref="IMsVbaHost"/>): the corpus, the Excel automation cases, the Declare cases and a harness module
/// (<see cref="MsVbaHarness"/>) imported into a new workbook, and the harness function of the section called. RD-VBA's side is this <c>rdc</c> run again
/// (<see cref="IRdcProcess"/>): <c>rdc bench</c> on the built-in corpus with the compiled engine, or <c>rdc run</c> of the section's program. On both sides
/// the Excel automation cases automate an Excel instance of their own, in another process. The Declare cases need 64-bit Excel: on 32-bit, their section is
/// not run, and the others are. Their section is not run either unless the execution policy lets every <c>Declare</c> of theirs be called in process.
/// </para>
/// <para>
/// <c>--only</c> runs the sections it names and rewrites them in the existing file, which it needs; the others are kept as they are. Nothing is written unless
/// every case of every section run has a figure on both sides. Excel automation runs only on Windows: elsewhere the verb says so and runs nothing.
/// </para>
/// </remarks>
/// <param name="writer">Writes the platform's messages: what went wrong.</param>
/// <param name="fileSystem">The file system the modules and the reference data are written to.</param>
/// <param name="environment">The environment <c>rdc run</c> runs a program in: its execution policy says whether the Declare cases run in process.</param>
/// <param name="output">Where the progress is written; the console unless said otherwise.</param>
/// <param name="host">Runs MS-VBA's side; Excel when none is given.</param>
/// <param name="rdc">Runs RD-VBA's side; this <c>rdc</c> when none is given.</param>
/// <param name="isWindows">Whether this is Windows; the operating system says when none is given.</param>
/// <param name="clock">The date the reference data is stamped with.</param>
internal sealed partial class BenchMsVbaCommand(IConsoleMessageWriter writer, IFileSystem fileSystem, RuntimeEnvironmentProfile environment,
    TextWriter? output = null, IMsVbaHost? host = null, IRdcProcess? rdc = null, Func<bool>? isWindows = null, TimeProvider? clock = null)
    : CliCommand<BenchMsVbaCommandOptions>
{
    private const string MsVba = "MS-VBA";
    private const string RdVba = "RD-VBA";
    private const string Engine = "Compiled";

    // a case is said when the fastest run of its slowest round is more than this many times that of its fastest round, on either side.
    private const double SteadySpread = 1.15;

    private static readonly TimeSpan ListTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan BenchTimeout = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan ProgramTimeout = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan ExcelEndTimeout = TimeSpan.FromSeconds(30);

    private TextWriter Output => output ?? System.Console.Out;

    [GeneratedRegex("\\bDeclare PtrSafe (?:Function|Sub) (?<member>\\w+) Lib \"(?<library>\\w+)\"", RegexOptions.CultureInvariant)]
    private static partial Regex DeclareStatement();

    public override string Name => CommandNames.BenchMsVbaCommand.Name;
    public override IReadOnlyList<string> Aliases => [CommandNames.BenchMsVbaCommand.Alias];
    public override string Summary => Resources.BenchMsVba_Summary;
    public override bool RunsPrograms => true;

    protected override async Task<int> ExecuteAsync(BenchMsVbaCommandOptions options, CancellationToken token)
    {
        var only = options.Only.Select(name => name.Trim().ToLowerInvariant()).Where(name => name.Length > 0).ToArray();
        if (only.Except(ReferenceData.Sections).ToArray() is { Length: > 0 } unknown)
        {
            writer.Error(string.Format(CultureInfo.CurrentCulture, Resources.BenchMsVba_UnknownSection, string.Join(", ", unknown),
                string.Join(", ", ReferenceData.Sections)));
            return 2;
        }

        var sections = only.Length == 0 ? ReferenceData.Sections : [.. ReferenceData.Sections.Where(only.Contains)];
        if (sections.Any(section => Rounds(options, section) < 1 || Runs(options, section) < 1))
        {
            writer.Error(Resources.BenchMsVba_BadCounts);
            return 2;
        }

        // a section rewritten alone goes into the file the others are in: a file of that section only would have no corpus stamp for the CI bench job.
        var path = fileSystem.Path.GetFullPath(options.Out);
        if (only.Length > 0 && !fileSystem.File.Exists(path))
        {
            writer.Error(string.Format(CultureInfo.CurrentCulture, Resources.BenchMsVba_OnlyNeedsFile, path));
            return 2;
        }

        if (!(isWindows ?? OperatingSystem.IsWindows)())
        {
            writer.Error(Resources.BenchMsVba_NeedsWindows);
            return 1;
        }

        var msvba = host ?? (OperatingSystem.IsWindows() ? new ExcelMsVbaHost() : throw new PlatformNotSupportedException(Resources.BenchMsVba_NeedsWindows));
        var rdvba = rdc ?? new RdcProcess();

        // the cases, as this rdc runs them: the harness names them whatever the sections run.
        var (listed, listing) = await rdvba.RunAsync(["bench", "--list", "-e", Engine], ListTimeout, token);
        var cases = BenchFigures.CaseList(listing);
        if (listed != 0 || cases.Count == 0)
        {
            writer.Error(string.Format(CultureInfo.CurrentCulture, Resources.BenchMsVba_NoCaseList, listing.Trim()));
            return 1;
        }

        var corpus = BenchCommand.ExtractCorpus(fileSystem);
        var programs = new Dictionary<string, string>
        {
            [ReferenceData.Excel] = BenchCommand.ExtractResources(fileSystem, MsVbaHarness.ExcelResourcePrefix, "bench-excel"),
            [ReferenceData.Declare] = BenchCommand.ExtractResources(fileSystem, MsVbaHarness.DeclareResourcePrefix, "bench-declare"),
        };
        try
        {
            var modules = WriteModules(corpus, programs, cases);
            var written = new List<ReferenceSection>();
            var unsteady = new List<string>();
            foreach (var section in sections)
            {
                var figures = await RunSectionAsync(section, options, msvba, rdvba, corpus, modules, programs, token);
                if (figures is null)
                {
                    return 1;
                }

                if (figures.Skipped)
                {
                    continue;
                }

                IReadOnlyList<string> names = section == ReferenceData.Corpus ? cases : [.. figures.MsVba.Fastest.Keys.Union(figures.RdVba.Fastest.Keys)];
                if (Missing(names, figures))
                {
                    return 1;
                }

                var sectionFigures = names.Select(name => KeyValuePair.Create(name, new ReferenceFigure(
                    figures.MsVba.Fastest[name], figures.RdVba.Fastest[name], figures.MsVba.Spread(name), figures.RdVba.Spread(name)))).ToArray();
                unsteady.AddRange(sectionFigures
                    .Where(figure => figure.Value.MsVbaSpread > SteadySpread || figure.Value.RdVbaSpread > SteadySpread)
                    .Select(figure => string.Format(CultureInfo.CurrentCulture, Resources.BenchMsVba_SpreadCase, figure.Key,
                        figure.Value.MsVbaSpread, figure.Value.RdVbaSpread)));
                written.Add(new ReferenceSection(section, Stamp(section, options, figures.Excel ?? string.Empty), sectionFigures));
            }

            if (written.Count == 0)
            {
                return 1;
            }

            var exitCode = Write(path, written);
            if (unsteady.Count > 0)
            {
                await Output.WriteLineAsync(string.Format(CultureInfo.CurrentCulture, Resources.BenchMsVba_Spread, SteadySpread));
                foreach (var line in unsteady)
                {
                    await Output.WriteLineAsync(line);
                }
            }

            return exitCode;
        }
        catch (MsVbaHostException exception)
        {
            writer.Error($"{MsVba}: {exception.Message}");
            return 1;
        }
        finally
        {
            foreach (var folder in programs.Values.Prepend(corpus).Where(fileSystem.Directory.Exists))
            {
                fileSystem.Directory.Delete(folder, recursive: true);
            }
        }
    }

    private static int Rounds(BenchMsVbaCommandOptions options, string section) => section == ReferenceData.Excel ? options.ExcelRounds : options.Rounds;

    private static int Runs(BenchMsVbaCommandOptions options, string section) => section == ReferenceData.Excel ? options.ExcelRuns : options.Runs;

    // a section's alternated rounds: its figures, or null when a problem stopped it (and was said).
    private async Task<Figures?> RunSectionAsync(string section, BenchMsVbaCommandOptions options, IMsVbaHost msvba, IRdcProcess rdvba, string folder,
        IReadOnlyList<string> modules, IReadOnlyDictionary<string, string> programs, CancellationToken token)
    {
        var figures = new Figures();
        var rounds = Rounds(options, section);
        var runs = Runs(options, section);
        if (section == ReferenceData.Declare && !RunsDeclaresInProcess(programs[section]))
        {
            writer.Message(MessageKind.Warning, null, Resources.BenchMsVba_DeclareNotTrusted);
            figures.Skipped = true;
            return figures;
        }

        for (var round = 1; round <= rounds; round++)
        {
            await Output.WriteLineAsync(string.Format(CultureInfo.CurrentCulture, Resources.BenchMsVba_Round, round, rounds, section));
            var problems = new List<string>();
            foreach (var side in ReferenceData.MsVbaFirst(round) ? new[] { MsVba, RdVba } : [RdVba, MsVba])
            {
                await Output.WriteLineAsync($"  {side}");
                if (side == MsVba)
                {
                    var result = msvba.Run(folder, modules, MsVbaHarness.Function(section), runs, token);
                    if (section == ReferenceData.Declare && result.Bitness != 64)
                    {
                        writer.Message(MessageKind.Warning, null,
                            string.Format(CultureInfo.CurrentCulture, Resources.BenchMsVba_DeclareNeeds64Bit, result.Excel));
                        figures.Skipped = true;
                        return figures;
                    }

                    figures.Excel ??= result.Excel;
                    figures.MsVba.Round(fastest => BenchFigures.ReadHarness(result.Output, fastest, problems));
                }
                else if (section == ReferenceData.Corpus)
                {
                    string[] bench = ["bench", "--runs", Invariant(runs), "--engine", Engine];
                    var (benched, report) = await rdvba.RunAsync(bench, BenchTimeout, token);
                    figures.RdVba.Round(fastest => BenchFigures.ReadRdcBench(report, fastest, problems));
                    Ended(bench, benched, BenchTimeout, problems);
                }
                else
                {
                    var before = msvba.ExcelProcesses();
                    string[] run = ["run", programs[section], "--", Invariant(runs)];
                    var (ran, printed) = await rdvba.RunAsync(run, ProgramTimeout, token);
                    figures.RdVba.Round(fastest => BenchFigures.ReadHarness(printed, fastest, problems));
                    Ended(run, ran, ProgramTimeout, problems);
                    if (section == ReferenceData.Excel)
                    {
                        await WaitForExcelAsync(msvba, before, token);
                    }
                }

                if (problems.Count > 0)
                {
                    foreach (var problem in problems)
                    {
                        writer.Error($"{side}: {problem}");
                    }

                    return null;
                }
            }
        }

        return figures;
    }

    // whether rdc run would make the Declare cases' calls in its own process: one Declare the policy does not trust, or refuses, puts every call of the program
    // in the external host (RD-VBAL 2.3.4). The command only asks: the settings alone grant trust.
    private bool RunsDeclaresInProcess(string program)
    {
        var policy = environment.ExecutionPolicy;
        var source = fileSystem.File.ReadAllText(fileSystem.Path.Combine(program, MsVbaHarness.DeclareCasesFile));
        return DeclareStatement().Matches(source)
            .Select(declare => new ExecutionTarget(declare.Groups["library"].Value.ToLowerInvariant(), declare.Groups["member"].Value.ToLowerInvariant()))
            .All(target => policy.Trusts(target) && !policy.RuleFor(ExecutionCategory.LibraryImports, target).Refuses);
    }

    // what MS-VBA imports, beside the corpus in its folder: the corpus as MS-VBA reads it, the Excel automation cases, the Declare cases, and the harness;
    // in Excel's code page.
    private List<string> WriteModules(string corpus, IReadOnlyDictionary<string, string> programs, IReadOnlyList<string> cases)
    {
        var modules = new List<string>();
        foreach (var file in fileSystem.Directory.GetFiles(corpus).Order(StringComparer.OrdinalIgnoreCase))
        {
            fileSystem.File.WriteAllText(file, MsVbaHarness.Importable(fileSystem.File.ReadAllText(file)), Encoding.Latin1);
            modules.Add(fileSystem.Path.GetFileName(file));
        }

        foreach (var (program, file) in new[] { (ReferenceData.Excel, MsVbaHarness.ExcelCasesFile), (ReferenceData.Declare, MsVbaHarness.DeclareCasesFile) })
        {
            var source = fileSystem.File.ReadAllText(fileSystem.Path.Combine(programs[program], file));
            fileSystem.File.WriteAllText(fileSystem.Path.Combine(corpus, file), MsVbaHarness.Importable(source), Encoding.Latin1);
            modules.Add(file);
        }

        var harness = MsVbaHarness.ModuleName + ".bas";
        fileSystem.File.WriteAllText(fileSystem.Path.Combine(corpus, harness), MsVbaHarness.ModuleText(cases), Encoding.Latin1);
        modules.Add(harness);
        return modules;
    }

    private static void Ended(string[] arguments, int? exitCode, TimeSpan timeout, List<string> problems)
    {
        if (exitCode is null)
        {
            problems.Add(string.Format(CultureInfo.CurrentCulture, Resources.BenchMsVba_ProcessTimedOut, arguments[0], timeout.TotalMinutes));
        }
        else if (exitCode != 0 && problems.Count == 0)
        {
            problems.Add(string.Format(CultureInfo.CurrentCulture, Resources.BenchMsVba_ProcessFailed, arguments[0], exitCode));
        }
    }

    // an Excel the RD-VBA program started ends when the program quits it; one that is still there is said, and left alone.
    private async Task WaitForExcelAsync(IMsVbaHost msvba, IReadOnlySet<int> before, CancellationToken token)
    {
        var waited = TimeSpan.Zero;
        var left = msvba.ExcelProcesses().Except(before).ToArray();
        while (left.Length > 0 && waited < ExcelEndTimeout)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), token);
            waited += TimeSpan.FromSeconds(1);
            left = msvba.ExcelProcesses().Except(before).ToArray();
        }

        if (left.Length > 0)
        {
            writer.Message(MessageKind.Warning, null,
                string.Format(CultureInfo.CurrentCulture, Resources.BenchMsVba_ExcelLeftRunning, string.Join(", ", left)));
        }
    }

    // whether a case has no figure on a side: the corpus's listed cases, or every case either side of another section ran; each one missing is said.
    private bool Missing(IReadOnlyList<string> names, Figures figures)
    {
        var missing = false;
        foreach (var name in names)
        {
            foreach (var (side, sideFigures) in new[] { (MsVba, figures.MsVba.Fastest), (RdVba, figures.RdVba.Fastest) })
            {
                if (!sideFigures.ContainsKey(name))
                {
                    writer.Error(string.Format(CultureInfo.CurrentCulture, Resources.BenchMsVba_Missing, name, side));
                    missing = true;
                }
            }
        }

        return missing;
    }

    private ReferenceStamp Stamp(string section, BenchMsVbaCommandOptions options, string excel) =>
        new(Commit(), (clock ?? TimeProvider.System).GetLocalNow().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), excel, OperatingSystemName(),
            Environment.ProcessorCount, ReferenceData.Method(section, Rounds(options, section), Runs(options, section),
                section == ReferenceData.Corpus ? BenchWarmUp.UntilTheJitIsQuiet : null));

    private int Write(string path, IReadOnlyList<ReferenceSection> sections)
    {
        var json = ReferenceData.ToJson(fileSystem.File.Exists(path) ? fileSystem.File.ReadAllText(path) : null, sections);
        if (fileSystem.Path.GetDirectoryName(path) is { Length: > 0 } folder)
        {
            fileSystem.Directory.CreateDirectory(folder);
        }

        fileSystem.File.WriteAllText(path, json);
        Output.WriteLine(string.Format(CultureInfo.CurrentCulture, Resources.BenchMsVba_Written, path,
            string.Join(", ", sections.Select(section => $"{section.Name} ({section.Figures.Count})"))));
        return 0;
    }

    // the commit this rdc was built from: what its informational version says after the +.
    private static string Commit()
    {
        var version = typeof(BenchMsVbaCommand).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? string.Empty;
        return version.IndexOf('+', StringComparison.Ordinal) is var plus and >= 0 ? version[(plus + 1)..] : version;
    }

    // as the reference stamp names it: Windows 11 from build 22000 on.
    private static string OperatingSystemName() =>
        $"Windows {(Environment.OSVersion.Version.Build >= 22000 ? "11" : "10")} {RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant()}";

    private static string Invariant(int value) => value.ToString(CultureInfo.InvariantCulture);

    // a section's figures of each side; the Excel that ran MS-VBA; and whether the section was not run (the Declare cases on 32-bit Excel, or where their
    // calls would not be made in process).
    private sealed class Figures
    {
        public Side MsVba { get; } = new();
        public Side RdVba { get; } = new();
        public string? Excel { get; set; }
        public bool Skipped { get; set; }
    }

    // a side's fastest run of each case, in milliseconds, in the order the cases ran, over all the rounds; and the fastest run of its slowest round.
    private sealed class Side
    {
        private readonly Dictionary<string, double> _slowestRound = [];

        public OrderedDictionary<string, double> Fastest { get; } = [];

        // a round: what reads its report keeps the fastest run of each case in the dictionary it is given.
        public void Round(Action<IDictionary<string, double>> read)
        {
            var round = new OrderedDictionary<string, double>();
            read(round);
            foreach (var (name, milliseconds) in round)
            {
                Fastest[name] = Fastest.TryGetValue(name, out var fastest) ? Math.Min(fastest, milliseconds) : milliseconds;
                _slowestRound[name] = _slowestRound.TryGetValue(name, out var slowest) ? Math.Max(slowest, milliseconds) : milliseconds;
            }
        }

        // the slowest round's fastest run over the fastest round's, to two decimals; a case timed at 0 has no ratio, and is given 1.
        public double Spread(string name) => Fastest[name] > 0 ? Math.Round(_slowestRound[name] / Fastest[name], 2) : 1;
    }
}
