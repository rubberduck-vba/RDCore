using RDCore.Runtime.Execution.External.Scripting;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Runtime.Abstract.Execution;
using System.IO.Abstractions.TestingHelpers;

namespace RDCore.Tests.Runtime.Files;

/// <summary>
/// The FileSystemObject's <c>MoveFolder</c> and <c>CopyFolder</c> of a source whose last part names nothing, as observed in Excel, against a
/// fake file system.
/// </summary>
[TestCategory(TestCategories.Wide)]
[TestClass]
public sealed class CopyAndMoveFolderNamesNothingTests
{
    private const string Root = "/ws";

    [TestMethod]
    [DataRow("sub\\", DisplayName = "KD7 D\\")]
    [DataRow("sub\\ ", DisplayName = "KD7 D\\ and a space")]
    [DataRow("sub\\.", DisplayName = "KD7 D\\.")]
    [DataRow("sub\\..", DisplayName = "KD7 D\\..")]
    [DataRow("sub\\...", DisplayName = "KD7 D\\...")]
    public void CopyFolderAndMoveFolder_OfAPathThatNamesNothing_AreError76AndChangeNothing(string source)
    {
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>(), currentDirectory: new MockFileSystem().Path.GetFullPath(Root));
        fileSystem.AddFile($"{Root}/a.txt", new MockFileData("a"));
        fileSystem.AddFile($"{Root}/sub/b.txt", new MockFileData("b"));
        fileSystem.Directory.CreateDirectory($"{Root}/copy");
        var (session, _) = RuntimeSourceHarness.Run(fileSystem, [], new RuntimeOutputBuffer(), standardLibrary: true, []);
        var scripting = ScriptingFileSystem.Of(session)!;
        var before = fileSystem.AllPaths.Order().ToArray();

        Assert.AreEqual(VBRuntimeErrorId.PathNotFound, scripting.CopyFolder(source, "copy", overwrite: true));
        Assert.AreEqual(VBRuntimeErrorId.PathNotFound, scripting.MoveFolder(source, "moved", out _));

        CollectionAssert.AreEqual(before, fileSystem.AllPaths.Order().ToArray());
    }

    // a root was not observed in Excel, so it goes on as any source does: here to the file that is at the destination, which ends both before
    // anything is copied or moved.
    [TestMethod]
    public void CopyFolderAndMoveFolder_OfARoot_AreNotRefusedByItsName()
    {
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>(), currentDirectory: new MockFileSystem().Path.GetFullPath(Root));
        fileSystem.AddFile($"{Root}/a.txt", new MockFileData("a"));
        var (session, _) = RuntimeSourceHarness.Run(fileSystem, [], new RuntimeOutputBuffer(), standardLibrary: true, []);
        var scripting = ScriptingFileSystem.Of(session)!;
        var root = fileSystem.Path.GetPathRoot(fileSystem.Path.GetFullPath(Root))!;

        Assert.AreEqual(VBRuntimeErrorId.FileAlreadyExists, scripting.CopyFolder(root, "a.txt", overwrite: true));
        Assert.AreEqual(VBRuntimeErrorId.FileAlreadyExists, scripting.MoveFolder(root, "a.txt", out _));
    }
}
