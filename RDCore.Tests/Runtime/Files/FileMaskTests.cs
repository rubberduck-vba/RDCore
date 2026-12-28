using NSubstitute;
using System.IO.Abstractions.TestingHelpers;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.SDK.Model.Errors;
using static RDCore.Tests.Runtime.Files.FileSystemModuleTests;

namespace RDCore.Tests.Runtime.Files;

/// <summary>
/// <strong>MS-VBAL §6.1.2.5</strong> which names a pattern of <c>Dir</c>, <c>Kill</c> and <c>FileSystemObject</c> matches, against a fake file system.
/// Not <c>Wide</c>: nothing here asks the operating system, so Linux and Windows CI are enough.
/// </summary>
[TestClass]
public sealed class FileMaskTests
{
    private const string Five = "a.txt,ab.txt,abc.txt,anoext,long.html";

    // prints every name Dir gives for a mask, in brackets.
    private static string Listing(string mask)
        => $"s = \"\" ;; f = Dir(\"{mask}\") ;; Do While f <> \"\" ;; s = s & f & \" \" ;; f = Dir ;; Loop ;; P \"[\" & RTrim(s) & \"]\"";

    // MS-VBA (R5F5), but *.htm, which it matched by a short name. A relative mask is one a path function rewrites.
    [TestMethod]
    [DataRow("a?.txt", "[a.txt ab.txt]|")]
    [DataRow("a??.txt", "[a.txt ab.txt abc.txt]|")]
    [DataRow("a*.*", "[a.txt ab.txt abc.txt anoext]|")]
    [DataRow("*.", "[anoext]|")]
    [DataRow("a*.", "[anoext]|")]
    [DataRow("/ws/*.", "[anoext]|")]
    [DataRow("*.*", "[a.txt ab.txt abc.txt anoext long.html]|")]
    [DataRow("?", "[]|")]
    [DataRow("a.txt.", "[a.txt]|")]
    [DataRow("*.htm", "[]|")]
    public void Dir_MatchesWildcards_AsMsVbaDoes(string mask, string expected)
        => AssertPrinted(expected, Five, $"Dim f As String, s As String ;; {Listing(mask)}");

    // MS-VBA (KD3): a dot at the end of a mask that has another is dropped, and three dots are no name.
    [TestMethod]
    [DataRow("*.txt.", "[a.b.txt a.txt ab.txt]|")]
    [DataRow("a?.txt.", "[a.txt ab.txt]|")]
    [DataRow("a*.*.", "[a.b.txt a.txt ab.txt anoext]|")]
    [DataRow("*..", "[anoext]|")]
    [DataRow("...", "[]|")]
    public void Dir_OfAMaskThatEndsInADot_AsMsVbaDoes(string mask, string expected)
        => AssertPrinted(expected, "a.txt,ab.txt,a.b.txt,anoext", $"Dim f As String, s As String ;; {Listing(mask)}");

    // MS-VBA (KW3). It also took b.xlsx for *.??? and *.xls, by its 8.3 name, which a file here has not.
    [TestMethod]
    [DataRow("report.*", "[report report.txt]|")]
    [DataRow("*.xls?", "[b.xls b.xlsx]|")]
    [DataRow("b.xls?", "[b.xls b.xlsx]|")]
    [DataRow("*.???", "[a.x b.xls c.txt cd cd.txt report report.txt]|")]
    [DataRow("*.?", "[a.x cd report]|")]
    [DataRow("c?", "[cd]|")]
    [DataRow("c??", "[cd]|")]
    [DataRow("c??.txt", "[c.txt cd.txt]|")]
    [DataRow("*.*", "[a.x b.xls b.xlsx c.txt cd cd.txt report report.txt]|")]
    [DataRow("*.txt.", "[c.txt cd.txt report.txt]|")]
    [DataRow("*.xls", "[b.xls]|")]
    public void Dir_OfAnOrdinaryMask_AsMsVbaDoes(string mask, string expected)
        => AssertPrinted(expected, "a.x,b.xls,b.xlsx,c.txt,cd,cd.txt,report,report.txt", $"Dim f As String, s As String ;; {Listing(mask)}");

    // MS-VBA (KW4): where a ? follows a dot.
    [TestMethod]
    [DataRow("*.?", "[a.x cd d.e.f]|")]
    [DataRow("*.??", "[a.x b.xy cd d.e.f]|")]
    [DataRow("*.???", "[a.x b.xy c.xyz cd d.e.f d.e.fgh]|")]
    [DataRow("c*.?", "[cd]|")]
    [DataRow("*.?*", "[a.x b.xy c.xyz cd d.e.f d.e.fgh]|")]
    [DataRow("*.*.?", "[a.x b.xy c.xyz cd d.e.f d.e.fgh]|")]
    [DataRow("*.*.*", "[a.x b.xy c.xyz cd d.e.f d.e.fgh]|")]
    [DataRow("?.?", "[a.x]|")]
    [DataRow("?.*", "[a.x b.xy c.xyz d.e.f d.e.fgh]|")]
    [DataRow("*?.?", "[a.x b.xy c.xyz cd d.e.f d.e.fgh]|")]
    [DataRow("*.?y", "[b.xy]|")]
    [DataRow("*.x?", "[a.x b.xy]|")]
    [DataRow("*.e.?", "[d.e.f]|")]
    [DataRow("*.?.*", "[a.x cd d.e.f d.e.fgh]|")]
    [DataRow("d*", "[d.e.f d.e.fgh]|")]
    [DataRow("d?*", "[d.e.f d.e.fgh]|")]
    [DataRow("d.*", "[d.e.f d.e.fgh]|")]
    [DataRow("d.?", "[]|")]
    [DataRow("d.e", "[]|")]
    [DataRow("d.e?", "[]|")]
    [DataRow("d.e.?", "[d.e.f]|")]
    public void Dir_OfAQuestionMarkAfterADot_AsMsVbaDoes(string mask, string expected)
        => AssertPrinted(expected, "a.x,b.xy,c.xyz,cd,d.e.f,d.e.fgh", $"Dim f As String, s As String ;; {Listing(mask)}");

    // Windows' own answers: every dot at the end of a mask is dropped, and a * left there stops at the last dot.
    [TestMethod]
    [DataRow("*a.", "[a aa]|")]
    [DataRow("a?.", "[a aa]|")]
    [DataRow("?..", "[a b]|")]
    [DataRow("a.*.", "[a a.b]|")]
    public void Dir_OfAMaskThatEndsInADot_AsWindowsDoes(string mask, string expected)
        => AssertPrinted(expected, "a,aa,a.b,b,a..b", $"Dim f As String, s As String ;; {Listing(mask)}");

    // a name that ends in a dot, which Linux and macOS keep apart from the name without it. The paths are full, so the in-memory file system keeps the dot.
    [TestMethod]
    [DataRow("notes,notes.", "[notes.]|", DisplayName = "both names")]
    [DataRow("notes.", "[notes.]|", DisplayName = "the name with the dot alone")]
    [DataRow("notes", "[notes]|", DisplayName = "the name without it alone")]
    public void Dir_OfANameThatEndsInADot_IsTheFileOfThatNameWhereThereIsOne(string files, string expected)
        => AssertPrinted(expected, files, "P \"[\" & Dir(CurDir & \"\\notes.\") & \"]\"");

    // MS-VBA (R5F5, KW1), but *.htm: Kill drops a dot at the end of its mask, on every platform.
    [TestMethod]
    [DataRow("*.", "0|[]|")]
    [DataRow("a*.", "0|[long.html]|")]
    [DataRow("/ws/*.", "0|[]|")]
    [DataRow("a?.txt", "0|[abc.txt anoext long.html]|")]
    [DataRow("a??.txt", "0|[anoext long.html]|")]
    [DataRow("a*.*", "0|[long.html]|")]
    [DataRow("*.*", "0|[]|")]
    [DataRow("a.txt.", "0|[ab.txt abc.txt anoext long.html]|")]
    [DataRow("anoext.", "0|[a.txt ab.txt abc.txt long.html]|")]
    [DataRow("?", "53|[a.txt ab.txt abc.txt anoext long.html]|")]
    [DataRow("*.htm", "53|[a.txt ab.txt abc.txt anoext long.html]|")]
    [DataRow("zz*.", "53|[a.txt ab.txt abc.txt anoext long.html]|")]
    public void Kill_DeletesItsMatches(string mask, string expected)
        => AssertPrinted(expected, Five, $"Dim f As String, s As String ;; Err.Clear ;; Kill \"{mask}\" ;; P Err.Number ;; {Listing("*")}");

    // the file of exactly the name given is the one deleted; the name without the dot only where there is none. The path is full, so the in-memory file
    // system keeps the dot.
    [TestMethod]
    [DataRow("notes,notes.", "0|[notes]|", DisplayName = "both names")]
    [DataRow("notes.", "0|[]|", DisplayName = "the name with the dot alone")]
    [DataRow("notes", "0|[]|", DisplayName = "the name without it alone")]
    public void Kill_OfANameThatEndsInADot_DeletesThatFileWhereThereIsOne(string files, string expected)
        => AssertPrinted(expected, files, $"Dim f As String, s As String ;; Err.Clear ;; Kill CurDir & \"\\notes.\" ;; P Err.Number ;; {Listing("*")}");

    [TestMethod]
    [DataRow("notes,notes.", "notes", DisplayName = "both names")]
    [DataRow("notes.", "", DisplayName = "the name with the dot alone")]
    [DataRow("notes", "", DisplayName = "the name without it alone")]
    public void DeleteFile_OfANameThatEndsInADot_DeletesThatFileWhereThereIsOne(string files, string left)
    {
        var (fileSystem, scripting) = FileSystemModuleTests.Scripting(files.Split(','));

        var raised = scripting.DeleteFile(Full(fileSystem, "notes."), force: false);

        Assert.IsNull(raised);
        Assert.AreEqual(left, FilesOf(fileSystem, Root));
    }

    // MS-VBA (KD2): the folder methods take a mask as Dir does.
    [TestMethod]
    [DataRow("a?", "a ab", "a.x b")]
    [DataRow("a*.*", "a a.x ab", "b")]
    [DataRow("a*.", "a ab", "a.x b")]
    [DataRow("a.", "a", "a.x ab b")]
    public void AFolderMask_TakesWhatMsVbaTakes(string mask, string taken, string left)
    {
        var copying = Folders();
        var moving = Folders();
        var deleting = Folders();

        Assert.IsNull(copying.Scripting.CopyFolder(Full(copying.Files, "s/" + mask), Full(copying.Files, "t/"), overwrite: true));
        Assert.IsNull(moving.Scripting.MoveFolder(Full(moving.Files, "s/" + mask), Full(moving.Files, "t/"), out _));
        Assert.IsNull(deleting.Scripting.DeleteFolder(Full(deleting.Files, "s/" + mask), force: false));

        Assert.AreEqual(taken, FoldersOf(copying.Files, "/ws/t"));
        Assert.AreEqual(taken, FoldersOf(moving.Files, "/ws/t"));
        Assert.AreEqual(left, FoldersOf(deleting.Files, "/ws/s"));
    }

    [TestMethod]
    [DataRow("m?.txt", "m.txt mn.txt")]
    [DataRow("m*.*", "m.txt mn.txt mno")]
    [DataRow("m*.", "mno")]
    [DataRow("m.txt.", "m.txt")]
    public void AFileMask_CopiesAndMovesWhatMsVbaDoes(string mask, string taken)
    {
        var copying = Folders();
        var moving = Folders();

        Assert.IsNull(copying.Scripting.CopyFile(Full(copying.Files, "s/" + mask), Full(copying.Files, "t/"), overwrite: true));
        Assert.IsNull(moving.Scripting.MoveFile(Full(moving.Files, "s/" + mask), Full(moving.Files, "t/"), out _));

        Assert.AreEqual(taken, FilesOf(copying.Files, "/ws/t"));
        Assert.AreEqual(taken, FilesOf(moving.Files, "/ws/t"));
    }

    [TestMethod]
    public void AMaskThatFindsNothing_IsScrrunsError()
    {
        var (files, scripting) = Folders();

        Assert.AreEqual(VBRuntimeErrorId.PathNotFound, scripting.DeleteFolder(Full(files, "s/zz*"), force: false));
        Assert.AreEqual(VBRuntimeErrorId.FileNotFound, scripting.CopyFile(Full(files, "s/zz.txt"), Full(files, "t/"), overwrite: true));
        Assert.AreEqual(VBRuntimeErrorId.FileNotFound, scripting.DeleteFile(Full(files, "s/zz*"), force: false));
    }

    [TestMethod]
    public void DeleteFolder_OfANameThatEndsInADot_DeletesThatFolderWhereThereIsOne()
    {
        var (fileSystem, scripting) = FileSystemModuleTests.Scripting([]);
        fileSystem.Directory.CreateDirectory(Full(fileSystem, "v1"));
        fileSystem.Directory.CreateDirectory(Full(fileSystem, "v1."));

        Assert.IsNull(scripting.DeleteFolder(Full(fileSystem, "v1."), force: false));

        Assert.AreEqual("v1", FoldersOf(fileSystem, Root));
    }

    // KD2's folders and files in s, and an empty t.
    private static (MockFileSystem Files, RDCore.Runtime.Execution.External.Scripting.ScriptingFileSystem Scripting) Folders()
    {
        var made = FileSystemModuleTests.Scripting(["s/m.txt", "s/mn.txt", "s/mno"]);
        foreach (var folder in new[] { "s/a", "s/ab", "s/a.x", "s/b", "t" })
        {
            made.Files.Directory.CreateDirectory($"{Root}/{folder}");
        }

        return made;
    }

    private static string FilesOf(MockFileSystem fileSystem, string folder) => Names(fileSystem, fileSystem.Directory.GetFiles(folder));

    private static string FoldersOf(MockFileSystem fileSystem, string folder) => Names(fileSystem, fileSystem.Directory.GetDirectories(folder));

    private static string Names(MockFileSystem fileSystem, string[] paths)
        => string.Join(" ", paths.Select(fileSystem.Path.GetFileName).Order(StringComparer.Ordinal));

    // MS-VBA (KW2, KD1), but *.htm and ?: DeleteFile matches as Dir does. MS-VBA raised nothing for ?, where RDCore raises 53 as before. a??.txt is as Kill's.
    [TestMethod]
    [DataRow("/ws/*.", "", "a.txt ab.txt abc.txt long.html")]
    [DataRow("/ws/a*.", "", "a.txt ab.txt abc.txt long.html")]
    [DataRow("*.", "", "a.txt ab.txt abc.txt long.html")]
    [DataRow("/ws/a?.txt", "", "abc.txt anoext long.html")]
    [DataRow("/ws/a??.txt", "", "anoext long.html")]
    [DataRow("/ws/a*.*", "", "long.html")]
    [DataRow("/ws/*.*", "", "")]
    [DataRow("/ws/a.txt.", "", "ab.txt abc.txt anoext long.html")]
    [DataRow("/ws/?", "FileNotFound", "a.txt ab.txt abc.txt anoext long.html")]
    [DataRow("/ws/*.htm", "FileNotFound", "a.txt ab.txt abc.txt anoext long.html")]
    public void DeleteFile_DeletesItsMatches(string spec, string error, string left)
    {
        var (fileSystem, scripting) = FileSystemModuleTests.Scripting(Five.Split(','));
        var given = spec.StartsWith('/') ? Full(fileSystem, spec[(Root.Length + 1)..]) : spec;

        var raised = scripting.DeleteFile(given, force: false);

        Assert.AreEqual(error, raised?.ToString() ?? string.Empty);
        Assert.AreEqual(left, string.Join(" ", fileSystem.Directory.GetFiles(Root).Select(fileSystem.Path.GetFileName).Order(StringComparer.Ordinal)));
    }

    // MS-VBA (KW3), in its folder. It also took b.xlsx for *.??? and *.xls, by its 8.3 name, which a file here has not.
    [TestMethod]
    [DataRow("report.*", "0|[a.x b.xls b.xlsx c.txt cd cd.txt]|")]
    [DataRow("*.xls?", "0|[a.x c.txt cd cd.txt report report.txt]|")]
    [DataRow("b.xls?", "0|[a.x c.txt cd cd.txt report report.txt]|")]
    [DataRow("*.???", "0|[b.xlsx]|")]
    [DataRow("*.?", "0|[b.xls b.xlsx c.txt cd.txt report.txt]|")]
    [DataRow("c?", "0|[a.x b.xls b.xlsx c.txt cd.txt report report.txt]|")]
    [DataRow("c??", "0|[a.x b.xls b.xlsx c.txt cd.txt report report.txt]|")]
    [DataRow("c??.txt", "0|[a.x b.xls b.xlsx cd report report.txt]|")]
    [DataRow("*.*", "0|[]|")]
    [DataRow("*.txt.", "0|[a.x b.xls b.xlsx cd report]|")]
    [DataRow("*.xls", "0|[a.x b.xlsx c.txt cd cd.txt report report.txt]|")]
    public void Kill_OfAnOrdinaryMask_DeletesWhatMsVbaDeletes(string mask, string expected)
        => AssertPrinted(expected, "a.x,b.xls,b.xlsx,c.txt,cd,cd.txt,report,report.txt",
            $"Dim f As String, s As String ;; Err.Clear ;; Kill \"{mask}\" ;; P Err.Number ;; {Listing("*")}");

    // MS-VBA (KW3), in its folder. It also took b.xlsx for *.??? and *.xls, by its 8.3 name, which a file here has not.
    [TestMethod]
    [DataRow("report.*", "a.x b.xls b.xlsx c.txt cd cd.txt")]
    [DataRow("*.xls?", "a.x c.txt cd cd.txt report report.txt")]
    [DataRow("b.xls?", "a.x c.txt cd cd.txt report report.txt")]
    [DataRow("*.???", "b.xlsx")]
    [DataRow("*.?", "b.xls b.xlsx c.txt cd.txt report.txt")]
    [DataRow("c?", "a.x b.xls b.xlsx c.txt cd.txt report report.txt")]
    [DataRow("c??", "a.x b.xls b.xlsx c.txt cd.txt report report.txt")]
    [DataRow("c??.txt", "a.x b.xls b.xlsx cd report report.txt")]
    [DataRow("*.*", "")]
    [DataRow("*.txt.", "a.x b.xls b.xlsx cd report")]
    [DataRow("*.xls", "a.x b.xlsx c.txt cd cd.txt report report.txt")]
    public void DeleteFile_OfAnOrdinaryMask_DeletesWhatMsVbaDeletes(string mask, string left)
    {
        var (fileSystem, scripting) = FileSystemModuleTests.Scripting(["a.x", "b.xls", "b.xlsx", "c.txt", "cd", "cd.txt", "report", "report.txt"]);

        Assert.IsNull(scripting.DeleteFile(Full(fileSystem, mask), force: false));

        Assert.AreEqual(left, FilesOf(fileSystem, Root));
    }

    // a drive's colon ends the folder before a name; where paths have no drives, C:*. is a name, and takes nothing from the current folder.
    [TestMethod]
    [DataRow(':', "*.")]
    [DataRow('/', "C:*.")]
    public void TheLastPartOfAPath_StartsAfterAColonOnlyWherePathsHaveDrives(char volumeSeparator, string expected)
    {
        var paths = Substitute.For<System.IO.Abstractions.IPath>();
        paths.VolumeSeparatorChar.Returns(volumeSeparator);

        Assert.AreEqual(expected, RDCore.Runtime.Execution.Files.FileMask.LastPart(paths, "C:*."));
    }
}
