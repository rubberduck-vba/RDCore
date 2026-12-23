using NSubstitute;
using RDCore.CLI;
using RDCore.CLI.App.Bench;
using RDCore.CLI.App.Commands;
using RDCore.CLI.ConsoleIO;
using RDCore.CLI.ConsoleIO.Model;
using RDCore.SDK.Runtime;
using RDCore.SDK.Server.Configuration;
using System.IO.Abstractions.TestingHelpers;
using System.Text.Json;

namespace RDCore.Tests.Cli;

/// <summary>
/// <c>rdc bench-msvba</c>: the reference run of the benchmark, MS-VBA in Excel against RD-VBA. Excel is not run here: MS-VBA's side and RD-VBA's processes are
/// stand-ins that answer as Excel's harness and <c>rdc</c> answer, so what is tested is the harness the verb writes, how it reads both sides, the order of the
/// rounds, and the reference data it writes.
/// </summary>
[TestClass]
public sealed class BenchMsVbaCommandTests
{
    private static readonly string[] Cases = ["Arrays.BenchFill", "Calls.BenchRecursion"];

    [TestMethod]
    [TestCategory("CLI")]
    public void ExcelRefusal_CallRejectedAtProject_SaysExcelRefusedTheCall()
    {
        Assert.AreEqual(Resources.BenchMsVba_CallRejected, ExcelRefusal.Message(unchecked((int)0x80010001), atProject: true));
        Assert.AreNotEqual(Resources.BenchMsVba_ProjectNotTrusted, Resources.BenchMsVba_CallRejected);
    }

    [TestMethod]
    [TestCategory("CLI")]
    public void ExcelRefusal_CallRejectedElsewhere_SaysExcelRefusedTheCall()
    {
        Assert.AreEqual(Resources.BenchMsVba_CallRejected, ExcelRefusal.Message(unchecked((int)0x80010001), atProject: false));
    }

    [TestMethod]
    [TestCategory("CLI")]
    public void ExcelRefusal_OtherFailureAtProject_SaysAccessIsNotTrusted()
    {
        Assert.AreEqual(Resources.BenchMsVba_ProjectNotTrusted, ExcelRefusal.Message(unchecked((int)0x800A03EC), atProject: true));
    }

    [TestMethod]
    [TestCategory("CLI")]
    public void ExcelRefusal_OtherFailureElsewhere_SaysNothing()
    {
        Assert.IsNull(ExcelRefusal.Message(unchecked((int)0x800A03EC), atProject: false));
    }

    [TestMethod]
    [TestCategory("CLI")]
    public void Harness_CallsEachCaseByNameInOrder()
    {
        var text = MsVbaHarness.ModuleText(Cases);

        Assert.StartsWith("Attribute VB_Name = \"XlBench\"\r\n", text);
        Assert.Contains("Private Const CaseCount As Long = 2\r\n", text);
        Assert.Contains("        Case 1: CaseName = \"Arrays.BenchFill\"\r\n", text);
        Assert.Contains("        Case 2: CaseName = \"Calls.BenchRecursion\"\r\n", text);
        Assert.Contains("        Case 1: Arrays.BenchFill\r\n", text);
        Assert.Contains("        Case 2: Calls.BenchRecursion\r\n", text);
        foreach (var procedure in new[] { "TimeCorpus(ByVal Runs As Long)", "HostProcess()", "Bitness()", "StartTarget()", "TimeExcel(ByVal Runs As Long)",
            "TimeDeclare(ByVal Runs As Long)" })
        {
            Assert.Contains($"Public Function {procedure}", text);
        }

        CollectionAssert.AreEqual(new[] { "TimeCorpus", "TimeExcel", "TimeDeclare" }, ReferenceData.Sections.Select(MsVbaHarness.Function).ToArray());

        Assert.Contains("Public Sub StopTarget()", text);
        Assert.DoesNotContain("\r\r", text);
        Assert.DoesNotMatchRegex(new System.Text.RegularExpressions.Regex("[^\r]\n"), text);
    }

    [TestMethod]
    [TestCategory("CLI")]
    public void Harness_NeedsNoLineContinuationWhateverTheCases()
    {
        // a VBA statement continues over 24 lines at most, and a line holds 1,023 characters: the harness names each case on a line of its own.
        var many = Enumerable.Range(1, 500).Select(index => $"Module{index}.BenchCase{index}").ToArray();

        var lines = MsVbaHarness.ModuleText(many).Split("\r\n");

        Assert.IsFalse(lines.Any(line => line.EndsWith(" _", StringComparison.Ordinal)));
        Assert.IsTrue(lines.All(line => line.Length <= 1023));
    }

    [TestMethod]
    [TestCategory("CLI")]
    public void Importable_NamesLocalLocalCountAndEndsLinesWithCrLf()
    {
        var source = "    Dim Local As Long\n    Local = Local + 1\n    Debug.Print Locale, MyLocal\n";

        Assert.AreEqual("    Dim LocalCount As Long\r\n    LocalCount = LocalCount + 1\r\n    Debug.Print Locale, MyLocal\r\n", MsVbaHarness.Importable(source));
    }

    [TestMethod]
    [TestCategory("CLI")]
    public void ReadHarness_KeepsTheFastestRunOfAllTheRoundsInMilliseconds()
    {
        var fastest = new Dictionary<string, double>();
        var problems = new List<string>();

        BenchFigures.ReadHarness("Arrays.BenchFill|900;582;610;\nCalls.BenchRecursion|9000;8930;\n", fastest, problems);
        BenchFigures.ReadHarness("Arrays.BenchFill|700;650;\r\nCalls.BenchRecursion|8000;9100;\r\n", fastest, problems);

        Assert.IsEmpty(problems);
        Assert.AreEqual(0.582, fastest["Arrays.BenchFill"], 1e-9);
        Assert.AreEqual(8.0, fastest["Calls.BenchRecursion"], 1e-9);
    }

    [TestMethod]
    [TestCategory("CLI")]
    public void ReadHarness_NamesThePhaseOfAnExcelAutomationCase()
    {
        var fastest = new Dictionary<string, double>();
        var problems = new List<string>();

        BenchFigures.ReadHarness("Excel.Block1000x10|read|5097;6000;\nExcel.Block1000x10|total|69471;\nExcel.CellByCell1000x10|total|30689146;\n", fastest, problems);

        Assert.IsEmpty(problems);
        CollectionAssert.AreEqual(new[] { "Excel.Block1000x10.Read", "Excel.Block1000x10.Total", "Excel.CellByCell1000x10.Total" }, fastest.Keys.ToArray());
        Assert.AreEqual(30689.146, fastest["Excel.CellByCell1000x10.Total"], 1e-9);
    }

    [TestMethod]
    [TestCategory("CLI")]
    public void ReadHarness_SaysACaseThatRaised()
    {
        var fastest = new Dictionary<string, double>();
        var problems = new List<string>();

        BenchFigures.ReadHarness("Arrays.BenchFill|582;\nCalls.BenchRecursion|error 28 Out of stack space\n", fastest, problems);

        CollectionAssert.AreEqual(new[] { "Calls.BenchRecursion|error 28 Out of stack space" }, problems);
        CollectionAssert.AreEqual(new[] { "Arrays.BenchFill" }, fastest.Keys.ToArray());
    }

    [TestMethod]
    [TestCategory("CLI")]
    public void ReadRdcBench_ReadsTheFastestRunWithOrWithoutWhatItAllocated()
    {
        var fastest = new Dictionary<string, double>();
        var problems = new List<string>();
        const string report = """
            rdc bench · Release · .NET 11.0.0 · Microsoft Windows 10.0.26300 X64 · 12 cores
              running Arrays.BenchFill

            parse          760.4 ms
            fixed cost       13 KB  a run of an empty entry point, the smallest of 5 runs at least
            case                                     runs           min        median     allocated       net    gc 0/1/2
            Arrays.BenchFill                            7        4.5 ms        4.7 ms        120 KB    107 KB       0/0/0
            Numeric.BenchLong                           7        1.5 ms        1.6 ms         12 KB       0/0/0
            Calls.BenchRecursion                        7       17.3 ms       18.0 ms
            Calls.BenchFails                            7  Run-time error 5: Invalid procedure call or argument
            """;

        BenchFigures.ReadRdcBench(report, fastest, problems);

        Assert.AreEqual(4.5, fastest["Arrays.BenchFill"], 1e-9);
        Assert.AreEqual(1.5, fastest["Numeric.BenchLong"], 1e-9, "a build that measures no fixed cost writes no net");
        Assert.AreEqual(17.3, fastest["Calls.BenchRecursion"], 1e-9);
        Assert.HasCount(1, problems);
        Assert.StartsWith("Calls.BenchFails", problems[0]);
    }

    [TestMethod]
    [TestCategory("CLI")]
    public void CaseList_NamesTheCasesRdcBenchLists()
    {
        const string listing = """
            rdc bench · Release · .NET 11.0.0 · Microsoft Windows 10.0.26300 X64 · 12 cores
            engine     Compiled · Debug
            workspace  (built-in corpus) (12 modules)

            parse          760.4 ms
            symbols        160.4 ms

            Arrays.BenchFill
            Calls.BenchRecursion
            """;

        CollectionAssert.AreEqual(Cases, BenchFigures.CaseList(listing).ToArray());
    }

    [TestMethod]
    [TestCategory("CLI")]
    public void Method_SaysHowTheRoundsOfItsOwnSectionRan()
    {
        Assert.AreEqual("alternated rounds on one machine: 1 round (MS-VBA first); 3 runs a case, fastest run",
            ReferenceData.Method(ReferenceData.Corpus, 1, 3));
        Assert.AreEqual(
            "alternated rounds on one machine: 5 rounds (MS-VBA first in odd rounds, RD-VBA first in even rounds); 7 runs a case, fastest run; corpus cases "
            + "warmed up first: RD-VBA by untimed runs of each case first, at least 31, until the JIT compiles nothing for 250 ms, for 5 s at the most, MS-VBA "
            + "by 2 untimed runs",
            ReferenceData.Method(ReferenceData.Corpus, 5, 7, BenchWarmUp.UntilTheJitIsQuiet));
        Assert.AreEqual(
            "alternated rounds on one machine: 3 rounds (MS-VBA first in odd rounds, RD-VBA first in even rounds); 5 runs a case, fastest run; MS-VBA runs the "
            + "Excel automation cases from a second Excel instance, as RD-VBA runs them out of process, so both cross a process boundary",
            ReferenceData.Method(ReferenceData.Excel, 3, 5));
        Assert.AreEqual(
            "alternated rounds on one machine: 2 rounds (MS-VBA first in odd rounds, RD-VBA first in even rounds); 7 runs a case, fastest run; each case makes "
            + "one untimed call first, which checks its result; kernel32 trusted, called in process",
            ReferenceData.Method(ReferenceData.Declare, 2, 7));
    }

    [TestMethod]
    [TestCategory("CLI")]
    public void Harness_RunsEachCaseUntimedTwice_BeforeItsTimedRuns()
    {
        var text = MsVbaHarness.ModuleText(Cases);

        Assert.Contains("Private Const WarmUpRuns As Long = 2\r\n", text);
        var warmUp = text.IndexOf("        For R = 1 To WarmUpRuns\r\n            RunCase I\r\n        Next\r\n", StringComparison.Ordinal);
        var timed = text.IndexOf("        For R = 1 To Runs\r\n            QueryPerformanceCounter T0\r\n", StringComparison.Ordinal);
        Assert.IsGreaterThan(0, warmUp);
        Assert.IsGreaterThan(warmUp, timed);
    }

    [TestMethod]
    [TestCategory("CLI")]
    public void MsVbaRunsFirstInOddRounds()
    {
        CollectionAssert.AreEqual(new[] { true, false, true, false, true }, Enumerable.Range(1, 5).Select(ReferenceData.MsVbaFirst).ToArray());
    }

    [TestMethod]
    [TestCategory("CLI")]
    public void ToJson_WritesTheShapeTheBenchJobReads()
    {
        var json = ReferenceData.ToJson(null, AllSections());

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        CollectionAssert.AreEqual(new[] { "reference", "cases", "excel", "declare" }, root.EnumerateObject().Select(property => property.Name).ToArray());
        var reference = root.GetProperty("reference");
        Assert.AreEqual("94aa5a36e", reference.GetProperty("commit").GetString());
        Assert.AreEqual("2026-11-17", reference.GetProperty("date").GetString());
        Assert.AreEqual("16.0 build 20527 (64-bit)", reference.GetProperty("excel").GetString());
        Assert.AreEqual("Windows 11 x64", reference.GetProperty("os").GetString());
        Assert.AreEqual(12, reference.GetProperty("cores").GetInt32());
        Assert.AreEqual("the corpus method", reference.GetProperty("method").GetString());
        Assert.AreEqual(0.582, root.GetProperty("cases").GetProperty("Arrays.BenchFill").GetProperty("msvba").GetDouble());
        Assert.AreEqual(4.5, root.GetProperty("cases").GetProperty("Arrays.BenchFill").GetProperty("rdvba").GetDouble());
        Assert.AreEqual(1.25, root.GetProperty("cases").GetProperty("Arrays.BenchFill").GetProperty("msvbaSpread").GetDouble());
        Assert.AreEqual(1.02, root.GetProperty("cases").GetProperty("Arrays.BenchFill").GetProperty("rdvbaSpread").GetDouble());

        // the sections measured locally only: each a stamp of its own and its cases.
        foreach (var (section, name, rdvba) in new[] { ("excel", "Excel.Block1000x10.Read", 33.531), ("declare", "Declare.NoArguments", 2.5) })
        {
            var local = root.GetProperty(section);
            CollectionAssert.AreEqual(new[] { "reference", "cases" }, local.EnumerateObject().Select(property => property.Name).ToArray());
            Assert.AreEqual($"the {section} method", local.GetProperty("reference").GetProperty("method").GetString());
            Assert.AreEqual(rdvba, local.GetProperty("cases").GetProperty(name).GetProperty("rdvba").GetDouble());
        }

        Assert.DoesNotContain("\r", json);
    }

    [TestMethod]
    [TestCategory("CLI")]
    public void ToJson_KeepsTheSectionsItIsNotGiven_AsTheyWere()
    {
        var before = ReferenceData.ToJson(null, AllSections()[..2]);
        var declare = AllSections()[2];

        var after = ReferenceData.ToJson(before, [declare]);

        // the file as it was, byte for byte, up to its closing brace; the new section after it.
        var kept = before[..before.LastIndexOf("\n}", StringComparison.Ordinal)];
        Assert.StartsWith(kept + ",\n  \"declare\": {\n", after);
        var rewritten = ReferenceData.ToJson(after, [AllSections()[1] with { Stamp = AllSections()[1].Stamp with { Date = "2026-12-10" } }]);
        using var document = JsonDocument.Parse(rewritten);
        CollectionAssert.AreEqual(new[] { "reference", "cases", "excel", "declare" },
            document.RootElement.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.AreEqual("2026-12-10", document.RootElement.GetProperty("excel").GetProperty("reference").GetProperty("date").GetString());
        Assert.AreEqual("2026-11-17", document.RootElement.GetProperty("reference").GetProperty("date").GetString());
    }

    [TestMethod]
    [TestCategory("CLI")]
    public void TheExcelAutomationCasesAreBuiltIn()
    {
        var fileSystem = new MockFileSystem();

        var folder = BenchCommand.ExtractResources(fileSystem, MsVbaHarness.ExcelResourcePrefix, "bench-excel-test");

        CollectionAssert.AreEquivalent(new[] { MsVbaHarness.ExcelCasesFile, MsVbaHarness.ExcelProgramFile },
            fileSystem.Directory.GetFiles(folder).Select(fileSystem.Path.GetFileName).ToArray());
        Assert.Contains("Public Function RunExcelCases(ByVal Xl As Object, ByVal Runs As Long) As String",
            fileSystem.File.ReadAllText(fileSystem.Path.Combine(folder, MsVbaHarness.ExcelCasesFile)));
        Assert.Contains("RunExcelCases(Xl, CLng(Command$))", fileSystem.File.ReadAllText(fileSystem.Path.Combine(folder, MsVbaHarness.ExcelProgramFile)));
    }

    [TestMethod]
    [TestCategory("CLI")]
    public void TheDeclareCasesAreBuiltIn_And64BitOnly()
    {
        var fileSystem = new MockFileSystem();

        var folder = BenchCommand.ExtractResources(fileSystem, MsVbaHarness.DeclareResourcePrefix, "bench-declare-test");

        CollectionAssert.AreEquivalent(new[] { MsVbaHarness.DeclareCasesFile, "Program.bas" },
            fileSystem.Directory.GetFiles(folder).Select(fileSystem.Path.GetFileName).ToArray());
        var cases = fileSystem.File.ReadAllText(fileSystem.Path.Combine(folder, MsVbaHarness.DeclareCasesFile));
        // the resource keeps the line endings of the checkout it was built from (CRLF on Windows, LF on Linux).
        var lines = cases.Split(["\r\n", "\n"], StringSplitOptions.None);
        var function = Array.IndexOf(lines, "Public Function RunDeclareCases(ByVal Runs As Long) As String");
        var (win64, end) = (Array.IndexOf(lines, "#If Win64 Then"), Array.IndexOf(lines, "#End If"));
        Assert.IsGreaterThanOrEqualTo(0, function);
        Assert.AreEqual("#If Win64 Then", lines[function + 1]);
        // every Declare statement is under #If Win64: on 32-bit the module has no case and nothing to compile.
        var declares = Enumerable.Range(0, lines.Length).Where(index => lines[index].StartsWith("Private Declare ", StringComparison.Ordinal)).ToArray();
        Assert.IsNotEmpty(declares);
        Assert.IsTrue(declares.All(index => index > win64 && index < end), "a Declare statement outside #If Win64");
        Assert.Contains("RunDeclareCases(CLng(Command$))", fileSystem.File.ReadAllText(fileSystem.Path.Combine(folder, "Program.bas")));
    }

    [TestMethod]
    [TestCategory("CLI")]
    public async Task RunsNothingOffWindows()
    {
        var (command, _, writer, host, rdc) = Command(new MockFileSystem(), isWindows: false);

        var exitCode = await command.ExecuteAsync([], CancellationToken.None);

        Assert.AreEqual(1, exitCode);
        Assert.AreEqual(CLI.Resources.BenchMsVba_NeedsWindows, Body(writer.Written.Single()));
        Assert.IsEmpty(host.Rounds);
        Assert.IsEmpty(rdc.Calls);
    }

    [TestMethod]
    [TestCategory("CLI")]
    [DataRow("--rounds", "0")]
    [DataRow("--runs", "0")]
    [DataRow("--excel-runs", "0")]
    [DataRow("--excel-rounds", "0")]
    public async Task RefusesCountsThatCannotRun(string option, string value)
    {
        var (command, _, writer, host, rdc) = Command(new MockFileSystem());

        var exitCode = await command.ExecuteAsync([option, value], CancellationToken.None);

        Assert.AreEqual(2, exitCode);
        Assert.AreEqual(CLI.Resources.BenchMsVba_BadCounts, Body(writer.Written.Single()));
        Assert.IsEmpty(host.Rounds);
        Assert.IsEmpty(rdc.Calls);
    }

    [TestMethod]
    [TestCategory("CLI")]
    public async Task RefusesASectionThereIsNone()
    {
        var (command, _, writer, host, rdc) = Command(new MockFileSystem());

        var exitCode = await command.ExecuteAsync(["--only", "declare,cases"], CancellationToken.None);

        Assert.AreEqual(2, exitCode);
        Assert.AreEqual(string.Format(CLI.Resources.BenchMsVba_UnknownSection, "cases", "corpus, excel, declare"), Body(writer.Written.Single()));
        Assert.IsEmpty(host.Rounds);
        Assert.IsEmpty(rdc.Calls);
    }

    [TestMethod]
    [TestCategory("CLI")]
    public async Task Only_RefusesAFileThatDoesNotExist()
    {
        var fileSystem = new MockFileSystem();
        var (command, _, writer, host, rdc) = Command(fileSystem);
        var output = Path.Combine(Path.GetTempPath(), "rdcore-bench-msvba", "none.json");

        var exitCode = await command.ExecuteAsync(["--only", "declare", "--out", output], CancellationToken.None);

        Assert.AreEqual(2, exitCode);
        Assert.AreEqual(string.Format(CLI.Resources.BenchMsVba_OnlyNeedsFile, output), Body(writer.Written.Single()));
        Assert.IsEmpty(host.Rounds);
        Assert.IsEmpty(rdc.Calls);
        Assert.IsFalse(fileSystem.File.Exists(output));
    }

    [TestMethod]
    [TestCategory("CLI")]
    public async Task AlternatesTheSidesOfEachSection_AndWritesTheFastestRunOfEachCase()
    {
        var fileSystem = new MockFileSystem();
        var (command, _, writer, host, rdc) = Command(fileSystem);
        var output = Path.Combine(Path.GetTempPath(), "rdcore-bench-msvba", "msvba.json");

        var exitCode = await command.ExecuteAsync(["--rounds", "3", "--excel-rounds", "2", "--runs", "2", "--excel-runs", "1", "--out", output], CancellationToken.None);

        Assert.AreEqual(0, exitCode, string.Join(Environment.NewLine, writer.Written.Select(Body)));
        // each section its own rounds, MS-VBA first in odd rounds and RD-VBA first in even ones: 3 of the corpus, 2 of Excel automation, 3 of Declare.
        CollectionAssert.AreEqual(
            new[]
            {
                "list",
                "MS-VBA TimeCorpus", "bench", "bench", "MS-VBA TimeCorpus", "MS-VBA TimeCorpus", "bench",
                "MS-VBA TimeExcel", "run excel", "run excel", "MS-VBA TimeExcel",
                "MS-VBA TimeDeclare", "run declare", "run declare", "MS-VBA TimeDeclare", "MS-VBA TimeDeclare", "run declare",
            },
            host.Log.ToArray());
        CollectionAssert.AreEqual(new[] { 2, 2, 2, 1, 1, 2, 2, 2 }, host.Rounds.Select(round => round.Runs).ToArray());
        CollectionAssert.AreEqual(new[] { "bench", "--runs", "2", "--engine", "Compiled" }, rdc.Calls[1].ToArray());
        CollectionAssert.AreEqual(new[] { "--", "1" }, rdc.Calls.First(call => call[0] == "run").Skip(2).ToArray());
        CollectionAssert.AreEqual(new[] { "--", "2" }, rdc.Calls.Last(call => call[0] == "run").Skip(2).ToArray());

        // what MS-VBA imported: the corpus, the Excel automation cases, the Declare cases, and the harness last, which names the listed cases.
        var modules = host.Rounds[0].Modules;
        Assert.Contains("Slots.bas", modules);
        CollectionAssert.AreEqual(new[] { MsVbaHarness.ExcelCasesFile, MsVbaHarness.DeclareCasesFile, "XlBench.bas" }, modules.TakeLast(3).ToArray());
        Assert.Contains("Case 2: Calls.BenchRecursion", host.Rounds[0].Harness);
        Assert.DoesNotMatchRegex(new System.Text.RegularExpressions.Regex(@"\bLocal\b"), host.Rounds[0].Slots);

        using var document = JsonDocument.Parse(fileSystem.File.ReadAllText(output));
        var root = document.RootElement;
        CollectionAssert.AreEqual(new[] { "reference", "cases", "excel", "declare" }, root.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.AreEqual("16.0 build 20527 (64-bit)", root.GetProperty("reference").GetProperty("excel").GetString());
        Assert.AreEqual("2026-11-17", root.GetProperty("reference").GetProperty("date").GetString());
        Assert.AreEqual(ReferenceData.Method(ReferenceData.Corpus, 3, 2, BenchWarmUp.UntilTheJitIsQuiet),
            root.GetProperty("reference").GetProperty("method").GetString());
        Assert.AreEqual(ReferenceData.Method(ReferenceData.Excel, 2, 1), root.GetProperty("excel").GetProperty("reference").GetProperty("method").GetString());
        Assert.AreEqual(ReferenceData.Method(ReferenceData.Declare, 3, 2),
            root.GetProperty("declare").GetProperty("reference").GetProperty("method").GetString());
        CollectionAssert.AreEqual(Cases, root.GetProperty("cases").EnumerateObject().Select(property => property.Name).ToArray());
        // the fastest of the rounds on each side: MS-VBA's third round and RD-VBA's second.
        Assert.AreEqual(0.1, root.GetProperty("cases").GetProperty("Arrays.BenchFill").GetProperty("msvba").GetDouble(), 1e-9);
        Assert.AreEqual(2.0, root.GetProperty("cases").GetProperty("Arrays.BenchFill").GetProperty("rdvba").GetDouble(), 1e-9);
        var excel = root.GetProperty("excel").GetProperty("cases").GetProperty("Excel.Block1000x10.Read");
        Assert.AreEqual(5.0, excel.GetProperty("msvba").GetDouble(), 1e-9);
        Assert.AreEqual(30.0, excel.GetProperty("rdvba").GetDouble(), 1e-9);
        var declare = root.GetProperty("declare").GetProperty("cases").GetProperty("Declare.NoArguments");
        Assert.AreEqual(1.0, declare.GetProperty("msvba").GetDouble(), 1e-9);
        Assert.AreEqual(2.5, declare.GetProperty("rdvba").GetDouble(), 1e-9);
    }

    [TestMethod]
    [TestCategory("CLI")]
    public async Task Only_RunsTheRoundsOfItsSection_AndKeepsTheOtherSectionsOfTheFile()
    {
        var fileSystem = new MockFileSystem();
        var (command, _, writer, host, _) = Command(fileSystem);
        var output = Path.Combine(Path.GetTempPath(), "rdcore-bench-msvba", "only.json");
        var before = ReferenceData.ToJson(null, AllSections()[..2]);
        fileSystem.AddFile(output, new MockFileData(before));

        var exitCode = await command.ExecuteAsync(["--only", "declare", "--rounds", "2", "--out", output], CancellationToken.None);

        Assert.AreEqual(0, exitCode, string.Join(Environment.NewLine, writer.Written.Select(Body)));
        CollectionAssert.AreEqual(new[] { "list", "MS-VBA TimeDeclare", "run declare", "run declare", "MS-VBA TimeDeclare" }, host.Log.ToArray());
        var after = fileSystem.File.ReadAllText(output);
        Assert.StartsWith(before[..before.LastIndexOf("\n}", StringComparison.Ordinal)] + ",\n  \"declare\": {\n", after);
        using var document = JsonDocument.Parse(after);
        Assert.AreEqual(ReferenceData.Method(ReferenceData.Declare, 2, 7),
            document.RootElement.GetProperty("declare").GetProperty("reference").GetProperty("method").GetString());
    }

    [TestMethod]
    [TestCategory("CLI")]
    public async Task On32BitExcel_SkipsTheDeclareSection_WritesTheOthers_AndKeepsTheFilesDeclareSection()
    {
        var fileSystem = new MockFileSystem();
        var (command, _, writer, host, rdc) = Command(fileSystem);
        host.Bitness = 32;
        var output = Path.Combine(Path.GetTempPath(), "rdcore-bench-msvba", "x86.json");
        fileSystem.AddFile(output, new MockFileData(ReferenceData.ToJson(null, AllSections())));

        var exitCode = await command.ExecuteAsync(["--rounds", "1", "--excel-rounds", "1", "--out", output], CancellationToken.None);

        Assert.AreEqual(0, exitCode, string.Join(Environment.NewLine, writer.Written.Select(Body)));
        var warning = writer.Written.Single();
        Assert.AreEqual(MessageKind.Warning, warning.Kind);
        Assert.AreEqual(string.Format(CLI.Resources.BenchMsVba_DeclareNeeds64Bit, "16.0 build 20527 (32-bit)"), Body(warning));
        Assert.IsFalse(rdc.Calls.Any(call => call[0] == "run" && call[1].Contains("bench-declare", StringComparison.Ordinal)));
        using var document = JsonDocument.Parse(fileSystem.File.ReadAllText(output));
        Assert.AreEqual("2026-11-17", document.RootElement.GetProperty("declare").GetProperty("reference").GetProperty("date").GetString());
        Assert.AreEqual("the declare method", document.RootElement.GetProperty("declare").GetProperty("reference").GetProperty("method").GetString());
        Assert.AreEqual(ReferenceData.Method(ReferenceData.Excel, 1, 5),
            document.RootElement.GetProperty("excel").GetProperty("reference").GetProperty("method").GetString());
    }

    [TestMethod]
    [TestCategory("CLI")]
    public async Task WritesNothingWhenACaseRaises()
    {
        var fileSystem = new MockFileSystem();
        var (command, _, writer, host, _) = Command(fileSystem);
        host.Raises = "Calls.BenchRecursion";
        var output = Path.Combine(Path.GetTempPath(), "rdcore-bench-msvba", "raises.json");

        var exitCode = await command.ExecuteAsync(["--rounds", "1", "--excel-rounds", "1", "--out", output], CancellationToken.None);

        Assert.AreEqual(1, exitCode);
        Assert.AreEqual("MS-VBA: Calls.BenchRecursion|error 28 Out of stack space", Body(writer.Written.Single()));
        Assert.IsFalse(fileSystem.File.Exists(output));
    }

    [TestMethod]
    [TestCategory("CLI")]
    public async Task WritesNothingWhenADeclareCaseFailsItsCheck()
    {
        var fileSystem = new MockFileSystem();
        var (command, _, writer, host, _) = Command(fileSystem);
        host.Raises = "Declare.StringArgument";
        var output = Path.Combine(Path.GetTempPath(), "rdcore-bench-msvba", "declare-raises.json");

        var exitCode = await command.ExecuteAsync(["--rounds", "1", "--excel-rounds", "1", "--out", output], CancellationToken.None);

        Assert.AreEqual(1, exitCode);
        Assert.AreEqual("MS-VBA: Declare.StringArgument|error 5 lstrlenA did not read the String", Body(writer.Written.Single()));
        Assert.IsFalse(fileSystem.File.Exists(output));
    }

    [TestMethod]
    [TestCategory("CLI")]
    public async Task WritesNothingWhenACaseHasNoFigureOnOneSide()
    {
        var fileSystem = new MockFileSystem();
        var (command, _, writer, _, rdc) = Command(fileSystem);
        rdc.Leaves = "Calls.BenchRecursion";
        var output = Path.Combine(Path.GetTempPath(), "rdcore-bench-msvba", "missing.json");

        var exitCode = await command.ExecuteAsync(["--rounds", "1", "--excel-rounds", "1", "--out", output], CancellationToken.None);

        Assert.AreEqual(1, exitCode);
        Assert.AreEqual(string.Format(CLI.Resources.BenchMsVba_Missing, "Calls.BenchRecursion", "RD-VBA"), Body(writer.Written.Single()));
        Assert.IsFalse(fileSystem.File.Exists(output));
    }

    [TestMethod]
    [TestCategory("CLI")]
    [DataRow(null, null, ExecutionPolicyMode.Allow, DisplayName = "kernel32 not trusted")]
    [DataRow("kernel32", "kernel32!rtlmovememory", ExecutionPolicyMode.Allow, DisplayName = "the trust of one of its functions withdrawn")]
    [DataRow("kernel32", null, ExecutionPolicyMode.Block, DisplayName = "trusted, and refused by the policy")]
    public async Task WhereTheDeclaresWouldNotRunInProcess_SkipsTheirSection_AndKeepsTheFilesDeclareSection(
        string? trusted, string? withdrawn, ExecutionPolicyMode mode)
    {
        var fileSystem = new MockFileSystem();
        var (command, _, writer, host, rdc) = Command(fileSystem, environment: Profile(trusted, withdrawn, mode));
        var output = Path.Combine(Path.GetTempPath(), "rdcore-bench-msvba", "untrusted.json");
        fileSystem.AddFile(output, new MockFileData(ReferenceData.ToJson(null, AllSections())));

        var exitCode = await command.ExecuteAsync(["--rounds", "1", "--excel-rounds", "1", "--out", output], CancellationToken.None);

        Assert.AreEqual(0, exitCode, string.Join(Environment.NewLine, writer.Written.Select(Body)));
        var warning = writer.Written.Single();
        Assert.AreEqual(MessageKind.Warning, warning.Kind);
        Assert.AreEqual(CLI.Resources.BenchMsVba_DeclareNotTrusted, Body(warning));
        Assert.IsFalse(host.Log.Contains("MS-VBA TimeDeclare"));
        Assert.IsFalse(rdc.Calls.Any(call => call[0] == "run" && call[1].Contains("bench-declare", StringComparison.Ordinal)));
        using var document = JsonDocument.Parse(fileSystem.File.ReadAllText(output));
        Assert.AreEqual("the declare method", document.RootElement.GetProperty("declare").GetProperty("reference").GetProperty("method").GetString());
        Assert.AreEqual("2026-11-17", document.RootElement.GetProperty("declare").GetProperty("reference").GetProperty("date").GetString());
    }

    // the runs of each round, ';' between runs and '/' between rounds, in microseconds; MS-VBA's and RD-VBA's.
    [TestMethod]
    [TestCategory("CLI")]
    [DataRow("10000;30000;/12000;13000;/11000;", "2000;/2000;/2000;", 10.0, 1.2, 1.0, true, DisplayName = "MS-VBA's rounds are apart")]
    [DataRow("10000;/10000;/10000;", "2000;9000;/2320;/2100;", 10.0, 1.0, 1.16, true, DisplayName = "RD-VBA's rounds are apart")]
    [DataRow("10000;/11500;30000;/11000;", "2000;/2300;/2100;", 10.0, 1.15, 1.15, false, DisplayName = "1.15 apart is not over it")]
    public async Task WritesHowFarApartTheRoundsOfEachSideWere_AndSaysTheCasesThatAreOver(
        string msvbaRounds, string rdvbaRounds, double msvba, double msvbaSpread, double rdvbaSpread, bool said)
    {
        var fileSystem = new MockFileSystem();
        var (command, printed, writer, host, rdc) = Command(fileSystem);
        host.DeclareRounds = msvbaRounds.Split('/');
        rdc.DeclareRounds = rdvbaRounds.Split('/');
        var output = Path.Combine(Path.GetTempPath(), "rdcore-bench-msvba", "spread.json");
        fileSystem.AddFile(output, new MockFileData(ReferenceData.ToJson(null, AllSections())));

        var exitCode = await command.ExecuteAsync(["--only", "declare", "--rounds", "3", "--out", output], CancellationToken.None);

        Assert.AreEqual(0, exitCode, string.Join(Environment.NewLine, writer.Written.Select(Body)));
        using var document = JsonDocument.Parse(fileSystem.File.ReadAllText(output));
        var figure = document.RootElement.GetProperty("declare").GetProperty("cases").GetProperty("Declare.NoArguments");
        Assert.AreEqual(msvba, figure.GetProperty("msvba").GetDouble(), 1e-9);
        Assert.AreEqual(2.0, figure.GetProperty("rdvba").GetDouble(), 1e-9);
        Assert.AreEqual(msvbaSpread, figure.GetProperty("msvbaSpread").GetDouble());
        Assert.AreEqual(rdvbaSpread, figure.GetProperty("rdvbaSpread").GetDouble());
        var line = string.Format(CLI.Resources.BenchMsVba_SpreadCase, "Declare.NoArguments", msvbaSpread, rdvbaSpread);
        Assert.AreEqual(said, printed.ToString().Contains(line, StringComparison.Ordinal), printed.ToString());
        Assert.AreEqual(said, printed.ToString().Contains(string.Format(CLI.Resources.BenchMsVba_Spread, 1.15), StringComparison.Ordinal), printed.ToString());
    }

    [TestMethod]
    [TestCategory("CLI")]
    public void TheRdcItStartsIsGivenThePlatformRootOfThisOne()
    {
        CollectionAssert.AreEqual(new[] { "run", "--platform-root=C:/Platform", "Folder", "--", "7" },
            RdcProcess.Arguments(["run", "Folder", "--", "7"], "C:/Platform").ToArray());
    }

    [TestMethod]
    [TestCategory("CLI")]
    public async Task SaysWhatStoppedExcel()
    {
        var (command, _, writer, host, _) = Command(new MockFileSystem());
        host.Stops = "Excel showed a dialog";

        var exitCode = await command.ExecuteAsync(["--rounds", "1", "--excel-rounds", "1"], CancellationToken.None);

        Assert.AreEqual(1, exitCode);
        Assert.AreEqual("MS-VBA: Excel showed a dialog", Body(writer.Written.Single()));
    }

    private static string Body(ConsoleMessageBuilder message) => message.Parts.OfType<ConsoleMessageBodyPart>().Single().Body;

    private static (BenchMsVbaCommand Command, StringWriter Output, CapturingWriter Writer, StandInExcel Host, StandInRdc Rdc) Command(
        MockFileSystem fileSystem, bool isWindows = true, RuntimeEnvironmentProfile? environment = null)
    {
        var output = new StringWriter();
        var writer = new CapturingWriter();
        var log = new List<string>();
        var host = new StandInExcel(fileSystem, log);
        var rdc = new StandInRdc(log);
        var clock = Substitute.For<TimeProvider>();
        clock.GetUtcNow().Returns(new DateTimeOffset(2026, 11, 17, 12, 0, 0, TimeSpan.Zero));
        clock.LocalTimeZone.Returns(TimeZoneInfo.Utc);
        return (new BenchMsVbaCommand(writer, fileSystem, environment ?? Profile("kernel32"), output, host, rdc, () => isWindows, clock),
            output, writer, host, rdc);
    }

    // the profile rdc run would compose from settings that grant and refuse these.
    private static RuntimeEnvironmentProfile Profile(string? trusted, string? withdrawn = null, ExecutionPolicyMode mode = ExecutionPolicyMode.Allow) =>
        RuntimeEnvironmentProfile.Default with
        {
            Policy = new SdkExecutionPolicyOptions
            {
                LibraryImports = new()
                {
                    Mode = mode,
                    TrustedLibraries = trusted is null ? [] : [trusted],
                    UntrustedFunctions = withdrawn is null ? [] : [withdrawn],
                },
            }.ToPolicy(),
        };

    private sealed class CapturingWriter : IConsoleMessageWriter
    {
        public List<ConsoleMessageBuilder> Written { get; } = [];

        public IConsoleMessageWriter WriteMessage(ConsoleMessageBuilder builder)
        {
            Written.Add(builder);
            return this;
        }

        public IConsoleMessageWriter Clear() => this;
        public IConsoleMessageWriter WriteException(Exception exception) => this;
        public IConsoleMessageWriter WriteAssemblyInfo() => this;
        public IConsoleMessageWriter WriteSlogan(int indent = 0) => this;
        public IConsoleMessageWriter WriteLegalNotice() => this;
    }

    // a file's sections as a run writes them, each stamped "the <section> method" on 2026-11-17.
    private static ReferenceSection[] AllSections()
    {
        ReferenceStamp Stamp(string section) => new("94aa5a36e", "2026-11-17", "16.0 build 20527 (64-bit)", "Windows 11 x64", 12, $"the {section} method");
        return
        [
            new(ReferenceData.Corpus, Stamp(ReferenceData.Corpus), [KeyValuePair.Create("Arrays.BenchFill", new ReferenceFigure(0.58249, 4.5, 1.25, 1.02))]),
            new(ReferenceData.Excel, Stamp(ReferenceData.Excel), [KeyValuePair.Create("Excel.Block1000x10.Read", new ReferenceFigure(5.097, 33.531, 1, 1))]),
            new(ReferenceData.Declare, Stamp(ReferenceData.Declare), [KeyValuePair.Create("Declare.NoArguments", new ReferenceFigure(1.2, 2.5, 1, 1))]),
        ];
    }

    // what Excel's harness returns: each corpus case's runs, faster each corpus round (round 3: 0.1 ms and 0.2 ms); each Excel phase at 5 ms; the Declare
    // case at 1 ms, or the case that raised.
    private sealed class StandInExcel(MockFileSystem fileSystem, List<string> log) : IMsVbaHost
    {
        public List<(IReadOnlyList<string> Modules, string Function, int Runs, string Harness, string Slots)> Rounds { get; } = [];
        public List<string> Log => log;
        public string? Raises { get; set; }
        public string? Stops { get; set; }
        public int Bitness { get; set; } = 64;
        public string[]? DeclareRounds { get; set; }

        public MsVbaRound Run(string folder, IReadOnlyList<string> modules, string function, int runs, CancellationToken token)
        {
            Rounds.Add((modules, function, runs, fileSystem.File.ReadAllText(Path.Combine(folder, "XlBench.bas")),
                fileSystem.File.ReadAllText(Path.Combine(folder, "Slots.bas"))));
            log.Add($"MS-VBA {function}");
            if (Stops is { } stops)
            {
                throw new MsVbaHostException(stops);
            }

            var round = Rounds.Count(each => each.Function == function);
            var output = function switch
            {
                "TimeCorpus" => string.Join("\n", Cases.Select((name, index) => name == Raises
                    ? $"{name}|error 28 Out of stack space"
                    : $"{name}|{(4 - round) * 100 + index * 100};{(4 - round) * 100 + 50 + index * 100};")),
                "TimeExcel" => "Excel.Block1000x10|read|5000;",
                _ when Raises is { } raises && raises.StartsWith("Declare.", StringComparison.Ordinal) => $"{raises}|error 5 lstrlenA did not read the String",
                _ => $"Declare.NoArguments|{DeclareRounds?[round - 1] ?? "1500;1000;"}",
            };
            return new MsVbaRound($"16.0 build 20527 ({Bitness}-bit)", Bitness, output + "\n");
        }

        public IReadOnlySet<int> ExcelProcesses() => new HashSet<int>();
    }

    // what rdc answers: the listed cases, then each bench's runs (fastest in the second bench, 2 ms), each Excel phase at 30 ms, and the Declare case at
    // 2.5 ms.
    private sealed class StandInRdc(List<string> log) : IRdcProcess
    {
        public List<IReadOnlyList<string>> Calls { get; } = [];
        public string? Leaves { get; set; }
        public string[]? DeclareRounds { get; set; }

        public Task<(int? ExitCode, string Output)> RunAsync(IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken token)
        {
            Calls.Add(arguments);
            if (arguments.Contains("--list"))
            {
                log.Add("list");
                return Task.FromResult<(int?, string)>((0, "parse   1.0 ms\n\n" + string.Join("\n", Cases) + "\n"));
            }

            if (arguments[0] == "run")
            {
                var declare = arguments[1].Contains("bench-declare", StringComparison.Ordinal);
                log.Add(declare ? "run declare" : "run excel");
                var runs = declare ? DeclareRounds?[log.Count(entry => entry == "run declare") - 1] ?? "2500;" : "";
                return Task.FromResult<(int?, string)>((0, declare ? $"Declare.NoArguments|{runs}\n" : "Excel.Block1000x10|read|30000;\n"));
            }

            log.Add(arguments[0]);

            var benches = Calls.Count(call => call[0] == "bench" && !call.Contains("--list"));
            var milliseconds = benches == 2 ? 2.0 : 3.0;
            var report = string.Join("\n", Cases.Where(name => name != Leaves)
                .Select(name => $"{name,-40}    7 {milliseconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)} ms    9.9 ms"));
            return Task.FromResult<(int?, string)>((0, report + "\n"));
        }
    }
}
