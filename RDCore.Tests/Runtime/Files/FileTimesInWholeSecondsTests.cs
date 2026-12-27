using RDCore.Runtime.Semantics.Conversion;
using RDCore.Runtime.StdLib;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Runtime.Shared;
using RDCore.Tests.Cli;
using System.Globalization;
using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;

namespace RDCore.Tests.Runtime.Files;

/// <summary>
/// <strong>MS-VBAL §6.1.2.5.1.5</strong> a file's time is in whole seconds, the fraction cut (observed in Excel), against a fake file system with the times
/// each test sets.
/// </summary>
[TestClass]
public sealed class FileTimesInWholeSecondsTests
{
    private const string Root = "/ws";
    private const int SecondsOfADay = 86400;

    // every 307th second of a day reaches each hour, minute and second.
    private const int Step = 307;

    private static MockFileSystem FileSystem()
    {
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>(), currentDirectory: new MockFileSystem().Path.GetFullPath(Root));
        fileSystem.Directory.CreateDirectory($"{Root}/sub");
        fileSystem.AddFile($"{Root}/a.txt", new MockFileData("a"));
        return fileSystem;
    }

    private static DateTime Moment(string time) => DateTime.Parse(time, CultureInfo.InvariantCulture);

    private static string WholeSecond(DateTime moment) => moment.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    // the Date a program builds of the same second: before 1899-12-30 the time of day of a serial counts away from zero, so it is taken away.
    private static string OfItsParts(DateTime moment)
        => $"DateSerial({moment.Year}, {moment.Month}, {moment.Day}) {(moment < new DateTime(1899, 12, 30) ? "-" : "+")} TimeSerial({moment.Hour}, {moment.Minute}, {moment.Second})";

    [TestMethod]
    [DataRow("2026-12-01 10:20:30.000", DisplayName = "no fraction")]
    [DataRow("2026-12-01 10:20:30.100", DisplayName = ".100")]
    [DataRow("2026-12-01 10:20:30.500", DisplayName = ".500")]
    [DataRow("2026-12-01 10:20:30.900", DisplayName = ".900, not the next second")]
    [DataRow("2026-12-01 23:59:59.900", DisplayName = "nor the next day")]
    [DataRow("2051-07-04 00:00:00.500", DisplayName = "after 2050")]
    [DataRow("1969-12-31 23:59:59.900", DisplayName = "before 1970")]
    [DataRow("1890-06-15 10:20:30.900", DisplayName = "before 1899-12-30, a negative serial")]
    [DataRow("1601-01-01 00:00:00.700", DisplayName = "1601")]
    [DataRow("1970-01-01 00:00:00.700", DisplayName = "1970")]
    public void FileDateTime_IsTheWholeSecond_OfAFileAndOfAFolder(string time)
    {
        var moment = Moment(time);
        var fileSystem = FileSystem();
        fileSystem.File.SetLastWriteTime($"{Root}/a.txt", moment);
        fileSystem.Directory.SetLastWriteTime($"{Root}/sub", moment);

        var output = new RuntimeOutputBuffer();
        var (_, outcome) = RuntimeSourceHarness.Run(fileSystem, [], output, standardLibrary: true,
            $"Debug.Print FileDateTime(\"/ws/a.txt\") = CDate(\"{WholeSecond(moment)}\")",
            $"Debug.Print FileDateTime(\"/ws/a.txt\") = {OfItsParts(moment)}",
            $"Debug.Print FileDateTime(\"/ws/sub\") = CDate(\"{WholeSecond(moment)}\")");

        Assert.AreNotEqual(RDCore.Runtime.Execution.RuntimeExecutionOutcomeKind.Error, outcome.Kind, outcome.ErrorInfo?.Verbose);
        CollectionAssert.AreEqual(new[] { "True", "True", "True" }, output.Lines.Select(line => line.Trim()).ToArray());
    }

    // equal to the last bit, not only as printed: with the Date CDate reads, and with the sum of DateSerial and TimeSerial.
    [TestMethod]
    [DataRow("1601-01-01")]
    [DataRow("1890-06-15")]
    [DataRow("1899-12-30")]
    [DataRow("1969-12-31")]
    [DataRow("2026-12-01")]
    [DataRow("2051-07-04")]
    [DataRow("9998-12-31")]
    public void FileDateTime_IsTheSameDate_AsCDateAndTimeSerialMake(string date)
    {
        var day = Moment(date);
        var fileSystem = FileSystem();
        var (session, _) = RuntimeSourceHarness.Run(fileSystem, [], new RuntimeOutputBuffer(), standardLibrary: true, "Debug.Print 1");
        var files = new StdFileSystem(session);
        var dates = new StdDateTime(session);
        var ofTheDay = Serial(dates.DateSerial(Integer(day.Year), Integer(day.Month), Integer(day.Day)));
        var different = new List<string>();

        for (var second = 0; second < SecondsOfADay; second += Step)
        {
            var moment = day.AddSeconds(second);
            fileSystem.File.SetLastWriteTime($"{Root}/a.txt", moment.AddMilliseconds(900));
            var actual = Serial(files.FileDateTime(new VBStringValue($"{Root}/a.txt")));

            Assert.IsTrue(ValueConversions.TryInterpretDate(WholeSecond(moment), out var read));
            var ofTheTime = Serial(dates.TimeSerial(Integer(moment.Hour), Integer(moment.Minute), Integer(moment.Second)));
            if (actual != read.SerialValue ||actual != (ofTheDay < 0 ? ofTheDay - ofTheTime : ofTheDay + ofTheTime))
            {
                different.Add(WholeSecond(moment));
            }
        }

        Assert.IsEmpty(different, string.Join(", ", different.Take(5)));
    }

    private static VBIntegerValue Integer(int value) => new((short)value);

    private static double Serial(RuntimeSemanticsEvaluationResult<VBVariantValue> result)
    {
        Assert.IsTrue(result.IsSuccess, result.ErrorInfo?.Verbose);
        return ((VBDateValue)result.Result!.TypedValue!).SerialValue;
    }

    // DateLastModified is recorded in Excel as cut and equal to FileDateTime; DateCreated and DateLastAccessed follow it.
    [TestMethod]
    [DataRow("GetFile", "/ws/a.txt", DisplayName = "a File")]
    [DataRow("GetFolder", "/ws/sub", DisplayName = "a Folder")]
    public async Task AScriptingFileOrFolder_HasItsDatesInWholeSeconds(string get, string path)
    {
        var fileSystem = FileSystem();
        if (get == "GetFile")
        {
            fileSystem.File.SetCreationTime(path, Moment("2026-12-01 08:00:01.900"));
            fileSystem.File.SetLastWriteTime(path, Moment("2026-12-01 10:20:30.900"));
            fileSystem.File.SetLastAccessTime(path, Moment("2026-12-01 11:30:02.500"));
        }
        else
        {
            fileSystem.Directory.SetCreationTime(path, Moment("2026-12-01 08:00:01.900"));
            fileSystem.Directory.SetLastWriteTime(path, Moment("2026-12-01 10:20:30.900"));
            fileSystem.Directory.SetLastAccessTime(path, Moment("2026-12-01 11:30:02.500"));
        }

        var program = string.Join("\r\n",
            "Attribute VB_Name = \"Program\"",
            "Public Sub Main()",
            "    Dim fso As Object, f As Object",
            "    Set fso = CreateObject(\"Scripting.FileSystemObject\")",
            $"    Set f = fso.{get}(\"{path}\")",
            "    Debug.Print f.DateCreated = CDate(\"2026-12-01 08:00:01\")",
            "    Debug.Print f.DateLastModified = CDate(\"2026-12-01 10:20:30\")",
            "    Debug.Print f.DateLastModified = FileDateTime(f.Path)",
            "    Debug.Print f.DateLastAccessed = CDate(\"2026-12-01 11:30:02\")",
            "End Sub");
        var libraries = new ModuleWorkspace.WorkspaceLibraries(
            [], new DirectoryLibrarySource(new FileSystem(), Libraries.ShippedLibrariesTests.Symbols), RDCore.External.Automation.UnavailableAutomationServer.Instance);

        await ModuleWorkspace.InspectAsync([], program, (_, run, _) =>
        {
            CollectionAssert.AreEqual(new[] { "True", "True", "True", "True" }, run.Output.Select(line => line.Trim()).ToArray(), run.ErrorMessage);
            return Task.CompletedTask;
        }, libraries: libraries, sessionFileSystem: fileSystem);
    }
}
