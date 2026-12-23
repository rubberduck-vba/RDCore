using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Workspace;
using RDCore.Tests.Runtime.Libraries;
using System.IO.Abstractions;
using static RDCore.Tests.Runtime.Pictures.TestPictureFiles;

namespace RDCore.Tests.Cli;

/// <summary>
/// A <c>String</c> read as a number or a date is read by the session's regional settings (MS-VBAL §5.5.1.2.4) by the members of the libraries that read
/// one of a <c>Variant</c> argument, by <c>UBound</c> of its dimension, and by <c>JsonValue.Deserialize</c> of a JSON string.
/// </summary>
[TestClass]
public sealed class RegionalTextReadingTests
{
    [TestMethod]
    [DataRow(".", ",", VBExecutionEngine.Interpreter)]
    [DataRow(",", ".", VBExecutionEngine.Interpreter)]
    [DataRow(",", ".", VBExecutionEngine.Compiled)]
    public async Task AString_GivenToAMemberOrABound_IsReadByTheSessionsRegionalSettings(string decimalSymbol, string groupingSymbol, VBExecutionEngine engine)
    {
        var two = $"\"2{decimalSymbol}0\"";

        var printed = await RunAsync([], Program(
            "Dim a(3, 5) As Long",
            $"Debug.Print InStr({two}, \"abcabc\", \"a\")",
            $"Debug.Print Mid(\"abcdef\", 2, \"3{decimalSymbol}0\")",
            $"Debug.Print UBound(a, {two})",
            $"Debug.Print Year(\"40000{decimalSymbol}5\")",
            $"Debug.Print Hour(\"40000{decimalSymbol}5\")"), decimalSymbol, groupingSymbol, engine);

        CollectionAssert.AreEqual(new[] { "4", "bcd", "5", "2009", "12" }, printed, string.Join(" | ", printed));
    }

    [TestMethod]
    public async Task ALateBoundCompareMode_GivenAsAString_IsReadByTheSessionsRegionalSettings()
    {
        var printed = await RunAsync([], Program(
            "Dim d As Object",
            "Set d = CreateObject(\"Scripting.Dictionary\")",
            "d.CompareMode = \"1,0\"",
            "Debug.Print d.CompareMode"), ",", ".", libraries: new([], Source(), RDCore.External.Automation.UnavailableAutomationServer.Instance));

        CollectionAssert.AreEqual(new[] { "1" }, printed, string.Join(" | ", printed));
    }

    // "1.000.000,5" is no number at all by the default settings, which have "." once in a number.
    [TestMethod]
    [DataRow("Age", "3,0", "3")]
    [DataRow("Done", "1.000.000,5", "True")]
    public async Task AJsonString_ForANumberOrABoolean_IsReadByTheSessionsRegionalSettings(string member, string text, string expected)
    {
        (string Name, string Source)[] classes =
            [("Person", ModuleWorkspace.ClassModule("Person", "Public Age As Long", "Public Done As Boolean"))];

        var printed = await RunAsync(classes, Program(
            "Dim p As Person",
            $"Set p = JsonValue.Deserialize(\"{{\"\"{member}\"\":\"\"{text}\"\"}}\", New Person)",
            $"Debug.Print p.{member}"), ",", ".", libraries: new(["RDJson"], Source()));

        CollectionAssert.AreEqual(new[] { expected }, printed, string.Join(" | ", printed));
    }

    // Visual Basic 6.0's LoadPicture takes its sizes as Variants: 4 is vbLPCustom, and an icon at 16 by 16 is 423 wide. The program's file I/O is on the
    // real disk, so this is an integration test.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task VisualBasic6sLoadPicture_WithSizesAsStrings_ReadsARealFileAtTheSizeTheSessionsRegionalSettingsSay()
    {
        var folder = Directory.CreateTempSubdirectory("rdcore-regional-picture-").FullName;
        try
        {
            var path = Path.Combine(folder, "three.ico");
            File.WriteAllBytes(path, Icon(1, 16, 32, 48));

            var printed = await RunAsync([], Program(
                "Dim p As StdPicture",
                $"Set p = LoadPicture(\"{path}\", \"4,0\", , \"16,0\", \"16,0\")",
                "Debug.Print p.Width"), ",", ".", libraries: new([], ShippedLibrariesTests.Platform), language: SupportedLanguages.VB6);

            CollectionAssert.AreEqual(new[] { "423" }, printed, string.Join(" | ", printed));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static DirectoryLibrarySource Source() => new(new FileSystem(), ShippedLibrariesTests.Symbols);

    private static string Program(params string[] body)
        => ModuleWorkspace.StandardModule("Program", ["Option Explicit", "Public Sub Main()", .. body, "End Sub"]);

    private static async Task<string[]> RunAsync(
        IReadOnlyList<(string Name, string Source)> classes, string program, string decimalSymbol, string groupingSymbol,
        VBExecutionEngine engine = VBExecutionEngine.Interpreter, ModuleWorkspace.WorkspaceLibraries? libraries = null, SupportedLanguage? language = null)
    {
        ExecuteResult? ran = null;
        await ModuleWorkspace.InspectAsync(classes, program, (_, result, _) =>
        {
            ran = result;
            return Task.CompletedTask;
        }, libraries: libraries, language: language, engine: engine, environment: profile => profile with
        {
            RegionalSettings = RegionalSettings.Default with { DecimalSymbol = decimalSymbol, DigitGroupingSymbol = groupingSymbol },
        });

        Assert.AreEqual(ExecutionOutcome.Completed, ran!.Outcome, $"{ran.ErrorMessage} {string.Join("; ", ran.Diagnostics)}");
        return [.. ran.Output.Select(line => line.Trim())];
    }
}
