using NSubstitute;
using RDCore.Runtime.Execution;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Runtime.Abstract.Execution;
using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Tests.Runtime.Files;

/// <summary>
/// <strong>MS-VBAL §5.4.5.1</strong> the errors <c>Open</c> raises: what MS-VBA raises (recorded in Excel 16.0.20625).
/// </summary>
/// <remarks>
/// Against a fake file system; the one test on a real disk is <c>Slow</c>. Paths are rooted because the platform's CI runs on Linux.
/// </remarks>
[TestClass]
[TestCategory("RD-VBAL 5.4.5.1 Open")]
public sealed class FileOpenErrorTests
{
    private const string Root = "/ws";

    private static MockFileSystem Files()
    {
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [$"{Root}/a.txt"] = new("x"),
            [$"{Root}/readonly.txt"] = new("x") { Attributes = FileAttributes.ReadOnly },
        });
        fileSystem.AddDirectory($"{Root}/folder");
        return fileSystem;
    }

    private static RuntimeExecutionOutcome Run(IFileSystem fileSystem, params string[] body)
        => RuntimeSourceHarness.Run(fileSystem, [], body).Outcome;

    // Excel: Input err 76; Output err 76; Append err 76; Binary err 76; no file err 53. Read-only: Output 75, Append 75, Input ok. A folder: Input 75,
    // Output 75.
    [TestMethod]
    [DataRow("Input", "nodir/a.txt", VBRuntimeErrorId.PathNotFound, DisplayName = "Input, a missing folder")]
    [DataRow("Output", "nodir/a.txt", VBRuntimeErrorId.PathNotFound, DisplayName = "Output, a missing folder")]
    [DataRow("Append", "nodir/a.txt", VBRuntimeErrorId.PathNotFound, DisplayName = "Append, a missing folder")]
    [DataRow("Binary", "nodir/a.txt", VBRuntimeErrorId.PathNotFound, DisplayName = "Binary, a missing folder")]
    [DataRow("Random", "nodir/a.txt", VBRuntimeErrorId.PathNotFound, DisplayName = "Random, a missing folder")]
    [DataRow("Input", "none.txt", VBRuntimeErrorId.FileNotFound, DisplayName = "Input, a missing file")]
    [DataRow("Output", "readonly.txt", VBRuntimeErrorId.PathOrFileAccessError, DisplayName = "Output, a read-only file")]
    [DataRow("Append", "readonly.txt", VBRuntimeErrorId.PathOrFileAccessError, DisplayName = "Append, a read-only file")]
    [DataRow("Input", "folder", VBRuntimeErrorId.PathOrFileAccessError, DisplayName = "Input, a folder")]
    [DataRow("Output", "folder", VBRuntimeErrorId.PathOrFileAccessError, DisplayName = "Output, a folder")]
    public void Open_ThatCannotBeMade_RaisesVbasError(string mode, string name, VBRuntimeErrorId expected)
    {
        var outcome = Run(Files(), $"Open \"{Root}/{name}\" For {mode} As #1");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.Error, outcome.Kind);
        Assert.AreEqual((int)expected, outcome.ErrorInfo!.ErrorId);
    }

    [TestMethod]
    [DataRow("Input", "readonly.txt", DisplayName = "Input of a read-only file")]
    [DataRow("Append", "new.txt", DisplayName = "Append to a new file in a folder that exists")]
    public void Open_ThatTheFileAllows_Succeeds(string mode, string name)
    {
        var outcome = Run(Files(), $"Open \"{Root}/{name}\" For {mode} As #1");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
    }

    // Excel: Binary and Random open a read-only file, Get reads it, Put err 75.
    [TestMethod]
    [DataRow("Binary", DisplayName = "Binary")]
    [DataRow("Random", DisplayName = "Random")]
    public void AReadOnlyFile_OpenedWithNoAccessClause_IsRead_AndRefusesThePut(string mode)
    {
        var output = new RuntimeOutputBuffer();

        var (_, outcome) = RuntimeSourceHarness.Run(Files(), [], output, standardLibrary: true,
        [
            "On Error Resume Next",
            "Dim b As Byte",
            $"Open \"{Root}/readonly.txt\" For {mode} As #1 Len = 1",
            "Debug.Print Err.Number",
            "Get #1, 1, b",
            "Debug.Print b",
            "Put #1, 1, b",
            "Debug.Print Err.Number",
        ]);

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
        CollectionAssert.AreEqual(new[] { "0", "120", "75" }, output.Lines.Select(line => line.Trim()).ToArray());
    }

    // a file of one byte that is read-only: a position past its end is no reason to lengthen it.
    [TestMethod]
    public void AReadOnlyFile_OpenedWithNoAccessClause_IsReadPastItsEnd_WithoutAnError()
    {
        var outcome = Run(Files(), "Dim b As Byte", $"Open \"{Root}/readonly.txt\" For Random As #1 Len = 1", "Get #1, 5, b", "Seek #1, 9");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
    }

    // Excel was asked about a read-only file only: one that refuses to be written for another reason, as for lack of rights, is not opened.
    [TestMethod]
    [DataRow("Binary", DisplayName = "Binary")]
    [DataRow("Random", DisplayName = "Random")]
    public void AFileThatRefusesToBeWritten_ButIsNotReadOnly_IsPathOrFileAccessError(string mode)
    {
        var files = Files();
        var streams = Substitute.For<IFileStreamFactory>();
        streams.New(Arg.Any<string>(), Arg.Any<FileMode>(), Arg.Any<FileAccess>(), Arg.Any<FileShare>())
            .Returns(call => call.ArgAt<FileAccess>(2) is FileAccess.Read
                ? files.FileStream.New(call.ArgAt<string>(0), call.ArgAt<FileMode>(1), FileAccess.Read, call.ArgAt<FileShare>(3))
                : throw new UnauthorizedAccessException());
        var fileSystem = Substitute.For<IFileSystem>();
        fileSystem.Path.Returns(files.Path);
        fileSystem.File.Returns(files.File);
        fileSystem.Directory.Returns(files.Directory);
        fileSystem.FileStream.Returns(streams);

        var outcome = Run(fileSystem, $"Open \"{Root}/a.txt\" For {mode} As #1");

        Assert.AreEqual((int)VBRuntimeErrorId.PathOrFileAccessError, outcome.ErrorInfo?.ErrorId);
    }

    // Excel: Binary Access Read Write err 75; Binary Access Write err 75.
    [TestMethod]
    [DataRow("Binary Access Read Write", DisplayName = "Access Read Write")]
    [DataRow("Binary Access Write", DisplayName = "Access Write")]
    [DataRow("Random Access Read Write", DisplayName = "Random, Access Read Write")]
    public void AReadOnlyFile_OpenedWithAnAccessClauseThatWrites_IsPathOrFileAccessError(string mode)
    {
        var outcome = Run(Files(), $"Open \"{Root}/readonly.txt\" For {mode} As #1");

        Assert.AreEqual((int)VBRuntimeErrorId.PathOrFileAccessError, outcome.ErrorInfo?.ErrorId);
    }

    // a Put that the Access clause forbids is still the clause's error, read-only file or not.
    [TestMethod]
    public void Put_OfAChannelOpenedWithAccessRead_IsBadFileMode()
    {
        var outcome = Run(Files(), "Dim b As Byte", $"Open \"{Root}/readonly.txt\" For Binary Access Read As #1", "Put #1, 1, b");

        Assert.AreEqual((int)VBRuntimeErrorId.BadFileMode, outcome.ErrorInfo?.ErrorId);
    }

    // Excel: Output then Input, Append then Input, Input then Output, Output then Binary, Output then Random, Input then Binary, Input then Random, Binary
    // then Input: err 55. Input then Append follows them.
    [TestMethod]
    [DataRow("Output", "Input", DisplayName = "Output then Input")]
    [DataRow("Append", "Input", DisplayName = "Append then Input")]
    [DataRow("Output", "Binary", DisplayName = "Output then Binary")]
    [DataRow("Input", "Append", DisplayName = "Input then Append")]
    [DataRow("Output", "Random", DisplayName = "Output then Random")]
    [DataRow("Input", "Binary", DisplayName = "Input then Binary")]
    [DataRow("Input", "Random", DisplayName = "Input then Random")]
    [DataRow("Binary", "Input", DisplayName = "Binary then Input")]
    public void Open_OfAnOpenFile_InAModeThatDoesNotGoWithIt_IsFileAlreadyOpen(string first, string second)
    {
        var outcome = Run(Files(), $"Open \"{Root}/a.txt\" For {first} As #1", $"Open \"{Root}/a.txt\" For {second} As #2");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.Error, outcome.Kind);
        Assert.AreEqual((int)VBRuntimeErrorId.FileAlreadyOpen, outcome.ErrorInfo!.ErrorId);
    }

    // Excel: Input twice ok, Binary twice ok. Random twice follows them.
    [TestMethod]
    [DataRow("Binary", "Binary", DisplayName = "Binary twice")]
    [DataRow("Input", "Input", DisplayName = "Input twice")]
    [DataRow("Random", "Random", DisplayName = "Random twice")]
    public void Open_OfAnOpenFile_InAModeThatGoesWithIt_Succeeds(string first, string second)
    {
        var outcome = Run(Files(), $"Open \"{Root}/a.txt\" For {first} As #1", $"Open \"{Root}/a.txt\" For {second} As #2");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
    }

    [TestMethod]
    public void Open_OfAnOpenFile_BySpellingItsPathAnotherWay_IsFileAlreadyOpen()
    {
        var outcome = Run(Files(), $"Open \"{Root}/a.txt\" For Output As #1", $"Open \"{Root}/folder/../a.txt\" For Input As #2");

        Assert.AreEqual((int)VBRuntimeErrorId.FileAlreadyOpen, outcome.ErrorInfo!.ErrorId);
    }

    // a disk with no network shares reads such a path as one from its root, in folders that are not there.
    [TestMethod]
    [DataRow(@"\\server\share\a.txt", VBRuntimeErrorId.FileNotFound, DisplayName = "a share that is not there")]
    [DataRow(@"\\server\there\nodir\a.txt", VBRuntimeErrorId.PathNotFound, DisplayName = "a missing folder of a share that is there")]
    public void Open_ForInput_OnANetworkShare_RaisesTheErrorOfWhatIsMissing(string path, VBRuntimeErrorId expected)
    {
        var fileSystem = Files();
        if (fileSystem.Path.DirectorySeparatorChar != '\\')
        {
            Assert.Inconclusive("this file system has no network shares");
        }

        fileSystem.AddDirectory(@"\\server\there\folder");

        var outcome = Run(fileSystem, $"Open \"{path}\" For Input As #1");

        Assert.AreEqual((int)expected, outcome.ErrorInfo?.ErrorId);
    }

    // whether another spelling in capitals is the same file is the disk's to say, which each of the two systems the tests run on says differently.
    [TestMethod]
    public void Open_OfAnOpenFile_ByOtherCapitals_IsFileAlreadyOpen_WhereTheDiskSaysItIsTheFile()
    {
        var fileSystem = Files();
        var oneFile = fileSystem.File.Exists($"{Root}/A.TXT");

        var outcome = Run(fileSystem, $"Open \"{Root}/a.txt\" For Output As #1", $"Open \"{Root}/A.TXT\" For Output As #2");

        if (oneFile)
        {
            Assert.AreEqual((int)VBRuntimeErrorId.FileAlreadyOpen, outcome.ErrorInfo?.ErrorId);
        }
        else
        {
            Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
        }
    }

    [TestMethod]
    public void Open_OfTwoFilesWhoseNamesDifferByCapitalsAlone_Succeeds_WhereTheDiskKeepsThemApart()
    {
        var fileSystem = Files();
        if (fileSystem.File.Exists($"{Root}/A.TXT"))
        {
            Assert.Inconclusive("this file system cannot hold two files whose names differ by capitals alone");
        }

        fileSystem.AddFile($"{Root}/A.TXT", new MockFileData("y"));

        var outcome = Run(fileSystem, $"Open \"{Root}/a.txt\" For Output As #1", $"Open \"{Root}/A.TXT\" For Output As #2");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
    }

    // the proof that a disk raises what the fake one does. Whether a read-only file refuses the process is the disk's to say: it does not refuse root.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public void OnARealDisk_TheErrorsAreTheSame()
    {
        var folder = Directory.CreateTempSubdirectory("rdcore-open-").FullName;
        var readOnly = Path.Combine(folder, "readonly.txt");
        try
        {
            File.WriteAllText(readOnly, "x");
            File.SetAttributes(readOnly, FileAttributes.ReadOnly);
            var refused = IsRefused(readOnly);

            var output = new RuntimeOutputBuffer();
            var (_, outcome) = RuntimeSourceHarness.Run(new FileSystem(), [], output, standardLibrary: true,
            [
                "On Error Resume Next",
                $"Open \"{Path.Combine(folder, "nodir", "a.txt")}\" For Input As #1",
                "Debug.Print Err.Number",
                "Err.Clear",
                $"Open \"{folder}\" For Input As #1",
                "Debug.Print Err.Number",
                "Err.Clear",
                // a name a Windows disk cannot hold, and no file's name elsewhere.
                $"Open \"{Path.Combine(folder, "*.txt")}\" For Input As #1",
                "Debug.Print Err.Number",
                "Err.Clear",
                $"Open \"{readOnly}\" For Append As #1",
                "Debug.Print Err.Number",
                "Err.Clear",
                "Close",
                "Dim b As Byte",
                $"Open \"{readOnly}\" For Binary As #1",
                "Debug.Print Err.Number",
                "Put #1, 1, b",
                "Debug.Print Err.Number",
                "Err.Clear",
                "Close",
                $"Open \"{readOnly}\" For Random As #1 Len = 1",
                "Get #1, 5, b",
                "Seek #1, 9",
                "Debug.Print Err.Number",
                "Err.Clear",
                "Close",
                $"Open \"{Path.Combine(readOnly, "a.txt")}\" For Output As #1",
                "Debug.Print Err.Number",
                "Err.Clear",
                $"Debug.Print FileLen(\"{Path.Combine(readOnly, "a.txt")}\")",
                "Debug.Print Err.Number",
                // a file with a separator after its name is found by the in-memory file system, not by a disk (not asked of Excel: FX10).
                "Err.Clear",
                $"Debug.Print FileLen(\"{readOnly + Path.DirectorySeparatorChar}\")",
                "Debug.Print Err.Number",
                "Err.Clear",
                $"Debug.Print FileDateTime(\"{readOnly + Path.DirectorySeparatorChar}\")",
                "Debug.Print Err.Number",
                "Err.Clear",
                $"Open \"{readOnly + Path.DirectorySeparatorChar}\" For Input As #1",
                "Debug.Print Err.Number",
            ]);

            Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
            CollectionAssert.AreEqual(new[] { "76", "75", "53", refused ? "75" : "0", "0", refused ? "75" : "0", "0", "76", "5", "53", "53", "53" }, output.Lines.Select(line => line.Trim()).ToArray());
        }
        finally
        {
            File.SetAttributes(readOnly, FileAttributes.Normal);
            Directory.Delete(folder, recursive: true);
        }
    }

    private static bool IsRefused(string path)
    {
        try
        {
            File.Open(path, FileMode.Open, FileAccess.ReadWrite).Dispose();
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }
}
