using NSubstitute;
using RDCore.SDK.Runtime.Abstract.Execution;
using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.SDK.Model.Errors;

namespace RDCore.Tests.Runtime.Files;

/// <summary>
/// <strong>MS-VBAL §6.1.2.5</strong> the FileSystem module, and <c>GetAttr</c>: what MS-VBA gives and raises, observed in Excel, against
/// a fake file system. Paths are rooted because the platform's CI runs on Linux.
/// </summary>
[TestCategory(TestCategories.Wide)]
[TestClass]
public sealed class FileSystemModuleTests
{
    private const string Root = "/ws";

    // a file system holding the files given, as "name=content" under Root, whose current directory is Root; P x prints x, and what the body prints is the
    // printed values, each followed by |.
    private static (string Printed, MockFileSystem FileSystem) Run(string files, string body)
    {
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>(), currentDirectory: new MockFileSystem().Path.GetFullPath(Root));
        fileSystem.Directory.CreateDirectory(Root);
        foreach (var file in files.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var (name, content) = (file.Split('=')[0], file.Split('=').ElementAtOrDefault(1) ?? string.Empty);
            if (name.EndsWith('/'))
            {
                fileSystem.Directory.CreateDirectory($"{Root}/{name}");
                continue;
            }

            fileSystem.AddFile($"{Root}/{name}", new MockFileData(content));
        }

        var output = new RuntimeOutputBuffer();
        var lines = body.Split(" ;; ").Select(line => line.StartsWith("P ") ? "Debug.Print " + line[2..] : line).Prepend("On Error Resume Next");
        var (_, outcome) = RuntimeSourceHarness.Run(fileSystem, [], output, standardLibrary: true, [.. lines]);
        Assert.AreNotEqual(RDCore.Runtime.Execution.RuntimeExecutionOutcomeKind.Error, outcome.Kind, outcome.ErrorInfo?.Verbose);
        return (string.Concat(output.Lines.Select(line => line.Trim() + "|")), fileSystem);
    }

    private static void AssertPrinted(string expected, string files, string body) => Assert.AreEqual(expected, Run(files, body).Printed);

    // C01, C02: the current directory, the drive's own; a letter that is no drive, a drive that is no letter.
    [TestMethod]
    public void CurDir_IsTheCurrentDirectory()
    {
        var (printed, fileSystem) = Run("", "P CurDir ;; P TypeName(CurDir) ;; P TypeName(CurDir$) ;; P (CurDir(\"\") = CurDir) ;; Err.Clear ;; P CurDir(\"Q\") ;; P Err.Number ;; Err.Clear ;; P CurDir(\"1\") ;; P Err.Number");

        Assert.AreEqual($"{fileSystem.Directory.GetCurrentDirectory()}|String|String|True|68|5|", printed);
    }

    // D01-D07, D11, D12: the names that match, one by one; then a zero-length String; then error 5.
    [TestMethod]
    [DataRow("b.txt,a.txt,c.log", "P Dir(\"/ws/*.txt\") ;; P Dir() ;; P \"[\" & Dir() & \"]\" ;; Err.Clear ;; P Dir() ;; P Err.Number", "a.txt|b.txt|[]|5|", DisplayName = "one by one, then none, then error 5")]
    [DataRow("", "Err.Clear ;; P Dir() ;; P Err.Number", "5|", DisplayName = "no pattern to go on with")]
    [DataRow("", "P \"[\" & Dir(\"/ws/nope.txt\") & \"]\" ;; Err.Clear ;; P \"[\" & Dir(\"/ws/nodir/*.*\") & \"]\" ;; P Err.Number", "[]|[]|0|", DisplayName = "what matches nothing")]
    [DataRow("a.txt,sub/", "P Dir(\"/ws/*\", vbDirectory) ;; P Dir() ;; P Dir() ;; P Dir() ;; P \"[\" & Dir() & \"]\"", ".|..|a.txt|sub|[]|", DisplayName = "directories, with vbDirectory")]
    [DataRow("a.txt,sub/", "P Dir(\"/ws/\") ;; P \"[\" & Dir() & \"]\" ;; P Dir(\"/ws/sub\", vbDirectory) ;; P \"[\" & Dir(\"/ws/sub\") & \"]\"", "a.txt|[]|sub|[]|", DisplayName = "what is in a directory")]
    [DataRow("a.txt", "P Dir(\"/ws/A.TXT\") ;; P Dir(\"/ws/?.txt\") ;; P TypeName(Dir(\"/ws/a.txt\"))", "a.txt|a.txt|String|", DisplayName = "whatever the case, ? a character")]
    [DataRow("B.TXT,a.txt,_c.txt,10.txt,9.txt", "P Dir(\"/ws/*.txt\") ;; P Dir() ;; P Dir() ;; P Dir() ;; P Dir()", "10.txt|9.txt|a.txt|B.TXT|_c.txt|", DisplayName = "in the order of their upper-case spelling")]
    // the name matches whatever its case; the directory is found as the file system finds it, which on Linux is by its case - so this spells it as it is.
    [DataRow("sub/,sub/x.txt", "P Dir(\"/ws/sub/\") ;; P Dir(\"/ws/sub/*.*\") ;; P Dir(\"/ws/sub/X.TXT\")", "x.txt|x.txt|x.txt|", DisplayName = "in a directory")]
    public void Dir_IsTheNamesThatMatch(string files, string body, string expected) => AssertPrinted(expected, files, body);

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
        var (fileSystem, scripting) = Scripting(files.Split(','));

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
        var (fileSystem, scripting) = Scripting([]);
        fileSystem.Directory.CreateDirectory(Full(fileSystem, "v1"));
        fileSystem.Directory.CreateDirectory(Full(fileSystem, "v1."));

        Assert.IsNull(scripting.DeleteFolder(Full(fileSystem, "v1."), force: false));

        Assert.AreEqual("v1", FoldersOf(fileSystem, Root));
    }

    // KD2's folders and files in s, and an empty t.
    private static (MockFileSystem Files, RDCore.Runtime.Execution.External.Scripting.ScriptingFileSystem Scripting) Folders()
    {
        var made = Scripting(["s/m.txt", "s/mn.txt", "s/mno"]);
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
        var (fileSystem, scripting) = Scripting(Five.Split(','));
        var given = spec.StartsWith('/') ? Full(fileSystem, spec[(Root.Length + 1)..]) : spec;

        var raised = scripting.DeleteFile(given, force: false);

        Assert.AreEqual(error, raised?.ToString() ?? string.Empty);
        Assert.AreEqual(left, string.Join(" ", fileSystem.Directory.GetFiles(Root).Select(fileSystem.Path.GetFileName).Order(StringComparer.Ordinal)));
    }

    // recorded in Excel (KD1, KD5): a path whose last part is empty, or of dots and spaces alone, names no file. Windows' path functions would make a folder of
    // it. A name that starts with > is after CurDir, so a full path on every platform.
    [TestMethod]
    [DataRow("...")]
    [DataRow("....")]
    [DataRow(".")]
    [DataRow("..")]
    [DataRow(" ")]
    [DataRow(". ")]
    [DataRow(" .")]
    [DataRow(". .")]
    [DataRow("... ")]
    [DataRow("sub\\...")]
    [DataRow("sub/. ")]
    [DataRow("sub\\")]
    [DataRow("sub/")]
    [DataRow("sub\\\\")]
    [DataRow("sub\\ ")]
    [DataRow("/ws/sub/")]
    [DataRow("\\ws\\sub\\")]
    [DataRow(">\\sub\\")]
    [DataRow(">/sub/")]
    [DataRow(">\\sub\\...")]
    public void Kill_OfAPathThatNamesNothing_DeletesNothing(string name)
    {
        var path = name.StartsWith('>') ? $"CurDir & \"{name[1..]}\"" : $"\"{name}\"";

        var (printed, fileSystem) = Run("a.txt,anoext,sub/,sub/b.txt", $"Err.Clear ;; Kill {path} ;; P Err.Number");

        Assert.AreEqual("53|", printed);
        Assert.AreEqual(3, fileSystem.Directory.GetFiles(Root, "*", SearchOption.AllDirectories).Length);
    }

    // recorded in Excel (KD4, KD5, KD6; a drive alone is not): nor to a FileSystemObject.
    [TestMethod]
    [DataRow("...")]
    [DataRow("....")]
    [DataRow(".")]
    [DataRow("..")]
    [DataRow("sub/.")]
    [DataRow("sub/..")]
    [DataRow(">sub/.")]
    [DataRow("C:")]
    [DataRow(" ")]
    [DataRow(". ")]
    [DataRow("... ")]
    [DataRow("sub/...")]
    [DataRow("sub\\")]
    [DataRow("sub/")]
    [DataRow("sub\\\\")]
    [DataRow("sub\\ ")]
    [DataRow(">sub/")]
    [DataRow(">sub/...")]
    public void AFileSystemObject_OfAPathThatNamesNothing_DeletesNothing(string name)
    {
        var (fileSystem, scripting) = Scripting(["a.txt", "anoext", "sub/b.txt"]);
        var path = name.StartsWith('>') ? Full(fileSystem, name[1..]) : name;

        Assert.AreEqual(VBRuntimeErrorId.PathNotFound, scripting.DeleteFolder(path, force: false));
        Assert.AreEqual(VBRuntimeErrorId.FileNotFound, scripting.DeleteFile(path, force: false));

        Assert.AreEqual(3, fileSystem.Directory.GetFiles(Root, "*", SearchOption.AllDirectories).Length);
    }

    // what names something is still deleted.
    [TestMethod]
    [DataRow("sub\\b.txt", 2)]
    [DataRow("sub/*", 2)]
    public void Kill_OfAFileInAFolder_DeletesIt(string name, int left)
    {
        var (printed, fileSystem) = Run("a.txt,anoext,sub/,sub/b.txt", $"Err.Clear ;; Kill \"{name}\" ;; P Err.Number");

        Assert.AreEqual("0|", printed);
        Assert.AreEqual(left, fileSystem.Directory.GetFiles(Root, "*", SearchOption.AllDirectories).Length);
    }

    [TestMethod]
    public void DeleteFolder_OfAFolder_DeletesIt()
    {
        var (fileSystem, scripting) = Scripting(["a.txt", "sub/b.txt"]);

        Assert.IsNull(scripting.DeleteFolder("sub", force: false));

        Assert.IsFalse(fileSystem.Directory.Exists($"{Root}/sub"));
    }

    // CopyFolder has no row for these paths, and takes a folder written with a separator at its end as it did.
    [TestMethod]
    public void CopyFolder_OfAFolderWrittenWithASeparatorAtItsEnd_CopiesIt()
    {
        var (fileSystem, scripting) = Scripting(["sub/b.txt"]);

        Assert.IsNull(scripting.CopyFolder("sub\\", "copy", overwrite: true));

        Assert.IsTrue(fileSystem.File.Exists($"{Root}/copy/b.txt"));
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
        var (fileSystem, scripting) = Scripting(["a.x", "b.xls", "b.xlsx", "c.txt", "cd", "cd.txt", "report", "report.txt"]);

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

    // a FileSystemObject's file system, of a session whose current directory is Root, which holds the files given.
    private static (MockFileSystem Files, RDCore.Runtime.Execution.External.Scripting.ScriptingFileSystem Scripting) Scripting(string[] files)
    {
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>(), currentDirectory: new MockFileSystem().Path.GetFullPath(Root));
        fileSystem.Directory.CreateDirectory(Root);
        foreach (var name in files)
        {
            fileSystem.AddFile($"{Root}/{name}", new MockFileData(name));
        }

        var (session, _) = RuntimeSourceHarness.Run(fileSystem, [], new RuntimeOutputBuffer(), standardLibrary: true, []);
        return (fileSystem, RDCore.Runtime.Execution.External.Scripting.ScriptingFileSystem.Of(session)!);
    }

    // a full path, with the platform's separators, which is taken as it is written: the in-memory file system then keeps a dot at its end.
    private static string Full(MockFileSystem fileSystem, string name)
        => fileSystem.Path.GetFullPath(Root) + fileSystem.Path.DirectorySeparatorChar + name.Replace('/', fileSystem.Path.DirectorySeparatorChar);

    // D06: a hidden file only with vbHidden.
    [TestMethod]
    public void Dir_OfAHiddenFile_IsOnlyWithvbHidden()
        => AssertPrinted("[]|a.txt|", "a.txt", "SetAttr \"/ws/a.txt\", vbHidden ;; P \"[\" & Dir(\"/ws/*.txt\") & \"]\" ;; P Dir(\"/ws/*.txt\", vbHidden)");

    // Excel: Dir reads the directory again at its second call, for what comes after the first name; under *.* it has read it whole at the first.
    [TestMethod]
    [DataRow("*.txt", "If n = 1 Then Open \"/ws/zz.txt\" For Output As #1: Close #1", "a1.txt a2.txt a3.txt a4.txt zz.txt|", DisplayName = "added on the first turn")]
    [DataRow("*.txt", "If n = 2 Then Open \"/ws/zz.txt\" For Output As #1: Close #1", "a1.txt a2.txt a3.txt a4.txt|", DisplayName = "added on the second turn")]
    [DataRow("*.txt", "If n = 1 Then Kill \"/ws/a3.txt\"", "a1.txt a2.txt a4.txt|", DisplayName = "deleted ahead on the first turn")]
    [DataRow("*.txt", "Name \"/ws/\" & f As \"/ws/z\" & f", "a1.txt a2.txt a3.txt a4.txt za1.txt|", DisplayName = "each renamed")]
    [DataRow("*.*", "Name \"/ws/\" & f As \"/ws/z\" & f", "a1.txt a2.txt a3.txt a4.txt|", DisplayName = "each renamed, under *.*")]
    public void ADirLoopThatChangesTheDirectory_FindsWhatExcelFinds(string mask, string change, string expected)
        => AssertPrinted(expected, "a1.txt,a2.txt,a3.txt,a4.txt",
            $"Dim f As String, s As String, n As Long ;; f = Dir(\"/ws/{mask}\") ;; Do While f <> \"\" And n < 20 ;; n = n + 1 ;; s = s & f & \" \" ;; {change} ;; f = Dir ;; Loop ;; P s");

    [TestMethod]
    public void Dir_AfterItsDirectoryIsRemoved_RaisesNothing()
        => AssertPrinted("0|0|", "wd/,wd/a.txt,wd/b.txt",
            "Dim f As String ;; f = Dir(\"/ws/wd/*.txt\") ;; Err.Clear ;; Kill \"/ws/wd/*.txt\" ;; RmDir \"/ws/wd\" ;; P Err.Number ;; f = Dir ;; P Err.Number");

    [TestMethod]
    public void Close_DoesNotEndADirLoop()
        => AssertPrinted("b.txt|", "a.txt,b.txt", "Dim f As String ;; f = Dir(\"/ws/*.txt\") ;; Open \"/ws/a.txt\" For Input As #1 ;; Close ;; P Dir()");

    // a run that follows another in the same session starts with no search, as in a new session.
    [TestMethod]
    public void AWipedSession_HasNoSearchToGoOnWith()
    {
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData> { [$"{Root}/a.txt"] = new("a"), [$"{Root}/b.txt"] = new("b") });
        var (session, _) = RuntimeSourceHarness.Run(fileSystem, [], new RuntimeOutputBuffer(), standardLibrary: true,
            ["Dim f As String", $"f = Dir(\"{Root}/*.txt\")"]);

        RDCore.Runtime.Execution.SessionWipe.End(session);

        Assert.AreEqual(VBRuntimeErrorId.InvalidProcedureCallOrArgument.ToCode(), session.Files.TryFindNext(out _));
    }

    // E01-E05: EOF of Input once nothing is left; always for Output and Append; for Binary and Random once a Get could not read a whole record.
    [TestMethod]
    [DataRow("a.txt=l1\r\nl2", "Dim s As String ;; Open \"/ws/a.txt\" For Input As #1 ;; P EOF(1) ;; Line Input #1, s ;; P EOF(1) ;; Line Input #1, s ;; P EOF(1)", "False|False|True|", DisplayName = "Input")]
    [DataRow("", "Open \"/ws/o.txt\" For Output As #1 ;; P EOF(1) ;; Close #1 ;; Open \"/ws/o.txt\" For Append As #1 ;; P EOF(1)", "True|True|", DisplayName = "Output, Append")]
    [DataRow("a.txt=ab", "Dim b As Byte ;; Open \"/ws/a.txt\" For Binary As #1 ;; P EOF(1) ;; Get #1, , b ;; Get #1, , b ;; P EOF(1) ;; Get #1, , b ;; P EOF(1)", "False|False|True|", DisplayName = "Binary")]
    [DataRow("", "Dim l As Long ;; Open \"/ws/r.dat\" For Random As #1 Len = 4 ;; P EOF(1) ;; Put #1, 1, 7& ;; Get #1, 1, l ;; P EOF(1) ;; Get #1, 2, l ;; P EOF(1)", "False|False|True|", DisplayName = "Random")]
    [DataRow("e.txt", "Err.Clear ;; P EOF(9) ;; P Err.Number ;; Open \"/ws/e.txt\" For Input As #1 ;; P EOF(1)", "52|True|", DisplayName = "not open; an empty file")]
    public void EOF_IsTheEndOfTheFile(string files, string body, string expected) => AssertPrinted(expected, files, body);

    // A01, A02: the mode; only ReturnType 1.
    [TestMethod]
    public void FileAttr_IsTheMode()
        => AssertPrinted("1|1|5|2|8|32|4|52|", "a.txt",
            "Open \"/ws/a.txt\" For Input As #1 ;; P FileAttr(1) ;; P FileAttr(1, 1) ;; Err.Clear ;; P FileAttr(1, 2) ;; P Err.Number ;; Close #1"
            + " ;; Open \"/ws/o.txt\" For Output As #1 ;; P FileAttr(1) ;; Close #1 ;; Open \"/ws/o.txt\" For Append As #1 ;; P FileAttr(1) ;; Close #1"
            + " ;; Open \"/ws/o.txt\" For Binary As #1 ;; P FileAttr(1) ;; Close #1 ;; Open \"/ws/o.txt\" For Random As #1 ;; P FileAttr(1) ;; Close #1"
            + " ;; Err.Clear ;; P FileAttr(9) ;; P Err.Number");

    // T01, L01, L03, L11: what does not exist is 53, a pattern 52, a directory's length 0; an open file's is what the file system has.
    [TestMethod]
    [DataRow("a.txt=hello", "P TypeName(FileDateTime(\"/ws/a.txt\")) ;; Err.Clear ;; P FileDateTime(\"/ws/nope.txt\") ;; P Err.Number", "Date|53|", DisplayName = "FileDateTime")]
    [DataRow("a.txt=hello", "P FileLen(\"/ws/a.txt\") ;; P TypeName(FileLen(\"/ws/a.txt\")) ;; Err.Clear ;; P FileLen(\"/ws/nope.txt\") ;; P Err.Number ;; P FileLen(\"/ws\")", "5|Long|53|0|", DisplayName = "FileLen")]
    [DataRow("a.txt=x", "Err.Clear ;; P FileLen(\"/ws/*.txt\") ;; P Err.Number", "52|", DisplayName = "a pattern")]
    [DataRow("a.txt=hello", "Open \"/ws/a.txt\" For Output As #1 ;; Print #1, \"longer\"; ;; P FileLen(\"/ws/a.txt\") ;; P LOF(1) ;; Close #1 ;; Open \"/ws/a.txt\" For Append As #1 ;; Print #1, \"more\"; ;; P FileLen(\"/ws/a.txt\") ;; P LOF(1)", "0|6|6|10|", DisplayName = "an open file")]
    public void FileLenAndFileDateTime_AreTheFileSystems(string files, string body, string expected) => AssertPrinted(expected, files, body);

    // O01-O05, Q01-Q04: LOF, Loc and Seek by mode.
    [TestMethod]
    [DataRow("a.txt=abcdef", "Dim b As Byte ;; Open \"/ws/a.txt\" For Binary As #1 ;; P Loc(1) ;; P Seek(1) ;; Get #1, , b ;; P Loc(1) ;; P Seek(1) ;; Get #1, 4, b ;; P Loc(1) ;; P Seek(1) ;; P LOF(1)", "0|1|1|2|4|5|6|", DisplayName = "Binary")]
    [DataRow("", "Dim l As Long ;; Open \"/ws/r.dat\" For Random As #1 Len = 4 ;; P Loc(1) ;; P Seek(1) ;; Put #1, , 1& ;; Put #1, , 2& ;; P Loc(1) ;; P Seek(1) ;; Get #1, 1, l ;; P Loc(1) ;; P Seek(1) ;; P LOF(1)", "0|1|2|3|1|2|8|", DisplayName = "Random")]
    [DataRow("", "Dim i As Long ;; Open \"/ws/o.txt\" For Output As #1 ;; P Loc(1) ;; For i = 1 To 127: Print #1, \"x\"; : Next ;; P Seek(1) ;; P Loc(1) ;; Print #1, \"x\"; ;; P Seek(1) ;; P Loc(1) ;; For i = 1 To 172: Print #1, \"x\"; : Next ;; P Loc(1) ;; P LOF(1)", "0|128|0|129|1|2|300|", DisplayName = "Output")]
    [DataRow("a.txt=line1\r\nline2", "Dim s As String ;; Open \"/ws/a.txt\" For Input As #1 ;; P LOF(1) ;; P Loc(1) ;; P Seek(1) ;; Line Input #1, s ;; P Loc(1) ;; P Seek(1)", "12|1|1|1|8|", DisplayName = "Input")]
    [DataRow("", "Err.Clear ;; P LOF(9) ;; P Err.Number ;; Err.Clear ;; P Loc(9) ;; P Err.Number ;; Err.Clear ;; P Seek(9) ;; P Err.Number", "52|52|52|", DisplayName = "not open")]
    public void LocAndSeek_AreThePosition(string files, string body, string expected) => AssertPrinted(expected, files, body);

    // where Input # leaves the file after an item, and what the next Line Input # reads.
    // The rows with a line feed alone are RDCore's own rule: MS-VBA ends no line there.
    [TestMethod]
    [DataRow("a.txt=ab\r\ncd", "s", "ab|5|[cd]|", DisplayName = "CR LF")]
    [DataRow("a.txt=\"ab\"\r\ncd", "s", "ab|7|[cd]|", DisplayName = "quoted")]
    [DataRow("a.txt=ab\r\n\r\ncd", "s", "ab|5|[]|", DisplayName = "one line end only")]
    [DataRow("a.txt=ab  \r\ncd", "s", "ab|7|[cd]|", DisplayName = "spaces, then the line end")]
    [DataRow("a.txt=\"ab\" \r\ncd", "s", "ab|8|[cd]|", DisplayName = "quoted, a space, then the line end")]
    [DataRow("a.txt=ab\r\n  cd", "s", "ab|5|[  cd]|", DisplayName = "the next line's spaces stay")]
    [DataRow("a.txt=#2003-01-13#\r\ncd", "CDbl(v)", "37634|15|[cd]|", DisplayName = "a date")]
    [DataRow("a.txt=#TRUE#  \r\ncd", "v", "True|11|[cd]|", DisplayName = "#TRUE#, spaces")]
    [DataRow("a.txt=ab\ncd", "s", "ab|4|[cd]|", DisplayName = "LF")]
    [DataRow("a.txt=ab  \ncd", "s", "ab|6|[cd]|", DisplayName = "spaces, then LF")]
    [DataRow("a.txt=\"ab\"\ncd", "s", "ab|6|[cd]|", DisplayName = "quoted, LF")]
    [DataRow("a.txt=7\ncd", "v", "7|3|[cd]|", DisplayName = "a number, LF")]
    public void Input_TakesTheLineEndAfterAnItem(string files, string printed, string expected)
        => AssertPrinted(expected, files, $"Dim s As String, v As Variant, l As String ;; Open \"/ws/a.txt\" For Input As #1 ;; Input #1, {(printed == "s" ? "s" : "v")}"
            + $" ;; P {printed} ;; P Seek(1) ;; Line Input #1, l ;; P \"[\" & l & \"]\"");

    // the CR alone, and the position after it.
    [TestMethod]
    [DataRow("a.txt=ab\rcd", "ab|4|cd|", DisplayName = "text")]
    [DataRow("a.txt=7\rcd", "7|3|cd|", DisplayName = "a number")]
    public void Input_TakesACarriageReturnAlone(string files, string expected)
        => AssertPrinted(expected, files, "Dim s As String, l As String ;; Open \"/ws/a.txt\" For Input As #1 ;; Input #1, s ;; P s ;; P Seek(1) ;; Line Input #1, l ;; P l");

    // a comma ends the item, and the line end after it stays.
    [TestMethod]
    public void Input_AfterAComma_TakesNoLineEnd()
        => AssertPrinted("7|3|[]|", "", "Dim s As String, l As String ;; Open \"/ws/c.txt\" For Output As #1 ;; Print #1, \"7,\" ;; Print #1, \"cd\" ;; Close #1"
            + " ;; Open \"/ws/c.txt\" For Input As #1 ;; Input #1, s ;; P s ;; P Seek(1) ;; Line Input #1, l ;; P \"[\" & l & \"]\"");

    // EOF after the last item.
    [TestMethod]
    [DataRow("a.txt=7", "True|", DisplayName = "no line end")]
    [DataRow("a.txt=7 \r\n", "True|", DisplayName = "a space, the line end")]
    [DataRow("a.txt=7\r\n\r\n", "False|", DisplayName = "an empty line is left")]
    public void EOF_AfterInput(string files, string expected)
        => AssertPrinted(expected, files, "Dim s As String ;; Open \"/ws/a.txt\" For Input As #1 ;; Input #1, s ;; P EOF(1)");

    // an empty line is an empty item, in the middle and at the end. The rows with a line feed alone are RDCore's own rule.
    [TestMethod]
    [DataRow("a.txt=a\r\n\r\nb\r\n", "[a]|4|[]|6|[b]|9|0|", DisplayName = "in the middle")]
    [DataRow("a.txt=a\r\nb\r\n\r\n", "[a]|4|[b]|7|[]|9|0|", DisplayName = "at the end")]
    [DataRow("a.txt=a\r\nb", "[a]|4|[b]|5|0|", DisplayName = "no last line end")]
    [DataRow("a.txt=a\nb\n", "[a]|3|[b]|5|0|", DisplayName = "LF")]
    [DataRow("a.txt=a\nb", "[a]|3|[b]|4|0|", DisplayName = "LF, no last line end")]
    [DataRow("a.txt=a\n\nb\n", "[a]|3|[]|4|[b]|6|0|", DisplayName = "LF, in the middle")]
    public void Input_AnEmptyLine_IsAnEmptyItem(string files, string expected)
        => AssertPrinted(expected, files, "Dim s As String ;; Open \"/ws/a.txt\" For Input As #1 ;; Do While Not EOF(1) ;; s = \"-\" ;; Input #1, s"
            + " ;; P \"[\" & s & \"]\" ;; P Seek(1) ;; Loop ;; P Err.Number");

    // Input # on a Binary file; the Get after it reads the byte that follows the line end. A line feed alone is RDCore's own rule.
    [TestMethod]
    [DataRow("a.txt=ab\r\ncd", "ab|5|99|", DisplayName = "CR LF")]
    [DataRow("a.txt=ab\rcd", "ab|4|99|", DisplayName = "CR alone")]
    [DataRow("a.txt=ab\ncd", "ab|4|99|", DisplayName = "LF alone")]
    public void Input_OfABinaryFile_TakesTheLineEnd(string files, string expected)
        => AssertPrinted(expected, files, "Dim s As String, b As Byte ;; Open \"/ws/a.txt\" For Binary As #1 ;; Input #1, s ;; P s ;; P Seek(1) ;; Get #1, , b ;; P b");

    // an Input file's Loc is the 128-byte blocks read, the first one read when it is opened.
    [TestMethod]
    public void TheLocOfAnInputFile_IsTheBlocksRead()
        => AssertPrinted("440|1|133|2|287|3|441|4|True|", "a.txt=" + string.Concat(Enumerable.Repeat("123456789\r\n", 40)),
            "Dim s As String, i As Long ;; Open \"/ws/a.txt\" For Input As #1 ;; P LOF(1) ;; P Loc(1) ;; For i = 1 To 12: Line Input #1, s: Next ;; P Seek(1) ;; P Loc(1)"
            + " ;; For i = 1 To 14: Line Input #1, s: Next ;; P Seek(1) ;; P Loc(1) ;; For i = 1 To 14: Line Input #1, s: Next ;; P Seek(1) ;; P Loc(1) ;; P EOF(1)");

    // an Append file's Seek and Loc count from where the appending began.
    [TestMethod]
    public void TheSeekOfAnAppendFile_CountsFromWhereItBegan()
        => AssertPrinted("1|0|2|0|201|", "a.txt=" + new string('a', 200), "Open \"/ws/a.txt\" For Append As #1 ;; P Seek(1) ;; P Loc(1) ;; Print #1, \"x\"; ;; P Seek(1) ;; P Loc(1) ;; P LOF(1)");

    // H01, H02: ChDir, ChDrive.
    [TestMethod]
    public void ChDir_ChangesTheCurrentDirectory()
    {
        var (printed, fileSystem) = Run("sub/", "ChDir \"/ws/sub\" ;; P CurDir ;; Err.Clear ;; ChDir \"/ws/nope\" ;; P Err.Number ;; Err.Clear ;; ChDir \"\" ;; P Err.Number"
            + " ;; Err.Clear ;; ChDrive \"\" ;; P Err.Number ;; Err.Clear ;; ChDrive \"Q\" ;; P Err.Number");

        Assert.AreEqual($"{fileSystem.Path.GetFullPath("/ws/sub")}|76|76|0|68|", printed);
    }

    // Y01-Y03, Y11: FileCopy replaces the destination; an open source but for Input, an open destination, are 55.
    [TestMethod]
    [DataRow("a.txt=hello,c.txt=hi", "FileCopy \"/ws/a.txt\", \"/ws/b.txt\" ;; P FileLen(\"/ws/b.txt\") ;; FileCopy \"/ws/c.txt\", \"/ws/b.txt\" ;; P FileLen(\"/ws/b.txt\") ;; Err.Clear ;; FileCopy \"/ws/nope.txt\", \"/ws/d.txt\" ;; P Err.Number", "5|2|53|", DisplayName = "copies, replaces")]
    [DataRow("a.txt=hello", "Open \"/ws/a.txt\" For Input As #1 ;; Err.Clear ;; FileCopy \"/ws/a.txt\", \"/ws/b.txt\" ;; P Err.Number ;; Err.Clear ;; FileCopy \"/ws/b.txt\", \"/ws/a.txt\" ;; P Err.Number", "0|55|", DisplayName = "an open source for Input, an open destination")]
    [DataRow("a.txt=hello", "Open \"/ws/a.txt\" For Binary Access Read As #1 ;; Err.Clear ;; FileCopy \"/ws/a.txt\", \"/ws/b.txt\" ;; P Err.Number", "55|", DisplayName = "an open source in any other mode")]
    [DataRow("a.txt=x,sub/", "Err.Clear ;; FileCopy \"/ws/*.txt\", \"/ws/b.txt\" ;; P Err.Number ;; Err.Clear ;; FileCopy \"/ws/a.txt\", \"/ws/nodir/b.txt\" ;; P Err.Number ;; Err.Clear ;; FileCopy \"/ws/a.txt\", \"/ws/sub\" ;; P Err.Number", "52|76|75|", DisplayName = "a pattern, no directory, a directory")]
    public void FileCopy_CopiesAFile(string files, string body, string expected) => AssertPrinted(expected, files, body);

    // K01-K03, K11: Kill deletes the files that match, not directories, nor hidden ones.
    [TestMethod]
    [DataRow("a.txt,b.txt,c.log", "Kill \"/ws/*.txt\" ;; P Dir(\"/ws/*.*\") ;; Err.Clear ;; Kill \"/ws/*.txt\" ;; P Err.Number ;; Err.Clear ;; Kill \"/ws/nope.log\" ;; P Err.Number", "c.log|53|53|", DisplayName = "what matches")]
    [DataRow("a.txt,sub/", "Open \"/ws/a.txt\" For Input As #1 ;; Err.Clear ;; Kill \"/ws/a.txt\" ;; P Err.Number ;; Close #1 ;; Err.Clear ;; Kill \"/ws/sub\" ;; P Err.Number ;; Err.Clear ;; Kill \"/ws/nodir/a.txt\" ;; P Err.Number", "55|53|53|", DisplayName = "open, a directory, no directory")]
    [DataRow("a.txt,h.txt", "SetAttr \"/ws/a.txt\", vbReadOnly ;; Err.Clear ;; Kill \"/ws/a.txt\" ;; P Err.Number ;; SetAttr \"/ws/a.txt\", vbNormal ;; SetAttr \"/ws/h.txt\", vbHidden ;; Err.Clear ;; Kill \"/ws/*.txt\" ;; P Err.Number ;; P Dir(\"/ws/*.txt\", vbHidden)", "75|0|h.txt|", DisplayName = "read-only, hidden")]
    [DataRow("a.txt,sub/,sub/x.txt", "Err.Clear ;; Kill \"/ws/*\" ;; P Err.Number ;; P Dir(\"/ws/*\", vbDirectory) ;; P Dir() ;; P Dir() ;; P \"[\" & Dir() & \"]\"", "0|.|..|sub|[]|", DisplayName = "not directories")]
    public void Kill_DeletesFiles(string files, string body, string expected) => AssertPrinted(expected, files, body);

    // M01-M03: MkDir, RmDir.
    [TestMethod]
    [DataRow("a.txt", "MkDir \"/ws/sub\" ;; P GetAttr(\"/ws/sub\") ;; Err.Clear ;; MkDir \"/ws/sub\" ;; P Err.Number ;; Err.Clear ;; MkDir \"/ws/nodir/sub\" ;; P Err.Number ;; Err.Clear ;; MkDir \"/ws/a.txt\" ;; P Err.Number", "16|75|76|75|", DisplayName = "MkDir")]
    [DataRow("a.txt,sub/,sub/x.txt", "Err.Clear ;; RmDir \"/ws/sub\" ;; P Err.Number ;; Kill \"/ws/sub/x.txt\" ;; Err.Clear ;; RmDir \"/ws/sub\" ;; P Err.Number ;; Err.Clear ;; RmDir \"/ws/sub\" ;; P Err.Number ;; Err.Clear ;; RmDir \"/ws/a.txt\" ;; P Err.Number", "75|0|76|76|", DisplayName = "RmDir")]
    [DataRow("sub/,sub/deep/", "Err.Clear ;; RmDir \"/ws/sub\" ;; P Err.Number ;; RmDir \"/ws/sub/deep\" ;; Err.Clear ;; RmDir \"/ws/su*\" ;; P Err.Number", "75|76|", DisplayName = "a directory in it, a pattern")]
    public void MkDirAndRmDir_MakeAndRemoveDirectories(string files, string body, string expected) => AssertPrinted(expected, files, body);

    // G01-G03, G11: SetAttr sets exactly the attributes given, GetAttr reads them.
    [TestMethod]
    [DataRow("a.txt", "SetAttr \"/ws/a.txt\", vbReadOnly ;; P GetAttr(\"/ws/a.txt\") ;; SetAttr \"/ws/a.txt\", vbHidden + vbSystem ;; P GetAttr(\"/ws/a.txt\") ;; SetAttr \"/ws/a.txt\", vbNormal ;; P GetAttr(\"/ws/a.txt\") ;; SetAttr \"/ws/a.txt\", vbArchive ;; P GetAttr(\"/ws/a.txt\")", "1|6|0|32|", DisplayName = "exactly the attributes given")]
    [DataRow("a.txt", "Err.Clear ;; P GetAttr(\"/ws/nope.txt\") ;; P Err.Number ;; Err.Clear ;; SetAttr \"/ws/nope.txt\", vbNormal ;; P Err.Number ;; Err.Clear ;; SetAttr \"/ws/a.txt\", vbDirectory ;; P Err.Number ;; Err.Clear ;; SetAttr \"/ws/a.txt\", 64 ;; P Err.Number", "53|53|5|5|", DisplayName = "what does not exist, what cannot be set")]
    [DataRow("a.txt", "Open \"/ws/a.txt\" For Input As #1 ;; Err.Clear ;; SetAttr \"/ws/a.txt\", vbReadOnly ;; P Err.Number ;; P GetAttr(\"/ws/a.txt\") ;; Close #1 ;; SetAttr \"/ws/a.txt\", vbNormal ;; Err.Clear ;; SetAttr \"/ws/*.txt\", vbNormal ;; P Err.Number ;; Err.Clear ;; P GetAttr(\"/ws/*.txt\") ;; P Err.Number", "0|1|52|52|", DisplayName = "open for Input, a pattern")]
    [DataRow("a.txt", "Open \"/ws/a.txt\" For Binary As #1 ;; Err.Clear ;; SetAttr \"/ws/a.txt\", vbHidden ;; P Err.Number", "55|", DisplayName = "open in any other mode")]
    public void SetAttrAndGetAttr_AreTheAttributes(string files, string body, string expected) => AssertPrinted(expected, files, body);

    // a path's \ is a separator on every platform: VBA written with Windows paths finds the same files on Linux, where the file system's own separator is /.
    [TestMethod]
    [DataRow("sub/,sub/a.txt", "P Dir(\"\\ws\\sub\\a.txt\") ;; P Dir(\"\\ws\\sub\\*.txt\") ;; P Dir(\"\\ws\\sub\\\")", "a.txt|a.txt|a.txt|", DisplayName = "Dir")]
    [DataRow("sub/", "Open \"\\ws\\sub\\o.txt\" For Output As #1 ;; Print #1, \"hi\"; ;; Err.Clear ;; Kill \"/ws/sub/o.txt\" ;; P Err.Number ;; Close #1 ;; P FileLen(\"/ws/sub/o.txt\")", "55|2|", DisplayName = "Open")]
    [DataRow("sub/,sub/a.txt,sub/b.log", "Kill \"\\ws\\sub\\*.txt\" ;; P Dir(\"/ws/sub/*.*\") ;; P \"[\" & Dir() & \"]\"", "b.log|[]|", DisplayName = "Kill")]
    [DataRow("sub/", "MkDir \"\\ws\\sub\\new\" ;; P GetAttr(\"/ws/sub/new\") ;; RmDir \"\\ws\\sub\\new\" ;; P \"[\" & Dir(\"/ws/sub/new\", vbDirectory) & \"]\"", "16|[]|", DisplayName = "MkDir, RmDir")]
    [DataRow("sub/,sub/a.txt=hello", "FileCopy \"\\ws\\sub\\a.txt\", \"\\ws\\sub\\b.txt\" ;; P FileLen(\"/ws/sub/b.txt\")", "5|", DisplayName = "FileCopy")]
    [DataRow("sub/,sub/a.txt", "Name \"\\ws\\sub\\a.txt\" As \"\\ws\\sub\\c.txt\" ;; P Dir(\"/ws/sub/c.txt\") ;; P \"[\" & Dir(\"/ws/sub/a.txt\") & \"]\"", "c.txt|[]|", DisplayName = "Name")]
    [DataRow("sub/,sub/a.txt=hello", "SetAttr \"\\ws\\sub\\a.txt\", vbReadOnly ;; P GetAttr(\"\\ws\\sub\\a.txt\") ;; P FileLen(\"\\ws\\sub\\a.txt\") ;; P TypeName(FileDateTime(\"\\ws\\sub\\a.txt\"))", "1|5|Date|", DisplayName = "SetAttr, GetAttr, FileLen, FileDateTime")]
    [DataRow("sub/,sub/deep/", "Err.Clear ;; ChDir \"\\ws\\sub\\deep\" ;; P Err.Number ;; Err.Clear ;; ChDir \"\\ws\\sub\\nope\" ;; P Err.Number", "0|76|", DisplayName = "ChDir")]
    public void ABackslash_IsAPathSeparator_OnEveryPlatform(string files, string body, string expected) => AssertPrinted(expected, files, body);

    // Excel: a file that is not there is 53; one in a folder that is not there either is 76, but to SetAttr, which says 53.
    [TestMethod]
    [DataRow("P FileLen(\"/ws/nope.txt\")", "P FileLen(\"/ws/nodir/a.txt\")", "53|76|", DisplayName = "FileLen")]
    [DataRow("P FileDateTime(\"/ws/nope.txt\")", "P FileDateTime(\"/ws/nodir/a.txt\")", "53|76|", DisplayName = "FileDateTime")]
    [DataRow("P GetAttr(\"/ws/nope.txt\")", "P GetAttr(\"/ws/nodir/a.txt\")", "53|76|", DisplayName = "GetAttr")]
    [DataRow("FileCopy \"/ws/nope.txt\", \"/ws/b.txt\"", "FileCopy \"/ws/nodir/a.txt\", \"/ws/b.txt\"", "53|76|", DisplayName = "FileCopy")]
    [DataRow("SetAttr \"/ws/nope.txt\", vbNormal", "SetAttr \"/ws/nodir/a.txt\", vbNormal", "53|53|", DisplayName = "SetAttr")]
    public void WhatIsNotThere_RaisesTheStatementsError(string missingFile, string missingFolder, string expected)
        => AssertPrinted(expected, "", $"Err.Clear ;; {missingFile} ;; P Err.Number ;; Err.Clear ;; {missingFolder} ;; P Err.Number");

    // Excel: FileCopy of a folder 75, of a file onto itself 70, onto a read-only file 75.
    [TestMethod]
    [DataRow("FileCopy \"/ws/sub\", \"/ws/b.txt\"", "75|", DisplayName = "a folder")]
    [DataRow("FileCopy \"/ws/a.txt\", \"/ws/a.txt\"", "70|", DisplayName = "a file onto itself")]
    [DataRow("SetAttr \"/ws/a.txt\", vbReadOnly ;; FileCopy \"/ws/a.txt\", \"/ws/a.txt\"", "75|", DisplayName = "a read-only file onto itself")]
    [DataRow("SetAttr \"/ws/b.txt\", vbReadOnly ;; FileCopy \"/ws/a.txt\", \"/ws/b.txt\"", "75|", DisplayName = "onto a read-only file")]
    public void FileCopy_ThatExcelRefuses_RaisesItsError(string body, string expected)
        => AssertPrinted(expected, "a.txt=a,b.txt=b,sub/", $"Err.Clear ;; {body} ;; P Err.Number");

    // Excel: the copy of a read-only file has vbArchive, not vbReadOnly; the source keeps its own.
    [TestMethod]
    public void FileCopy_OfAReadOnlyFile_MakesACopyThatIsNot()
        => AssertPrinted("0|32|1|", "a.txt=hello",
            "SetAttr \"/ws/a.txt\", vbReadOnly ;; Err.Clear ;; FileCopy \"/ws/a.txt\", \"/ws/b.txt\" ;; P Err.Number ;; P GetAttr(\"/ws/b.txt\") ;; P GetAttr(\"/ws/a.txt\")");

    // Excel: RmDir of the current directory is 75, whatever the file system and however it is written; once the session has left it, it is removed.
    [TestMethod]
    [DataRow("\"/ws/sub\"", DisplayName = "by its path")]
    [DataRow("\"/ws/sub/\"", DisplayName = "with a separator at its end")]
    [DataRow("CurDir & \"\\\"", DisplayName = "CurDir and a backslash")]
    public void RmDir_OfTheCurrentDirectory_IsPathOrFileAccessError(string path)
        => AssertPrinted("75|0|", "sub/", $"ChDir \"/ws/sub\" ;; Err.Clear ;; RmDir {path} ;; P Err.Number ;; ChDir \"/ws\" ;; Err.Clear ;; RmDir \"/ws/sub\" ;; P Err.Number");

    // Excel: a separator at the end of a missing folder's path is 53 to GetAttr and to Open For Input, 76 to FileLen and FileDateTime.
    [TestMethod]
    [DataRow("P GetAttr(\"/ws/nodir/\")", "53|", DisplayName = "GetAttr")]
    [DataRow("P FileLen(\"/ws/nodir/\")", "76|", DisplayName = "FileLen")]
    [DataRow("P FileDateTime(\"/ws/nodir/\")", "76|", DisplayName = "FileDateTime")]
    [DataRow("Open \"/ws/nodir/\" For Input As #1", "53|", DisplayName = "Open For Input")]
    public void AMissingFolderWrittenWithASeparatorAtItsEnd_RaisesTheFunctionsError(string body, string expected)
        => AssertPrinted(expected, "", $"Err.Clear ;; {body} ;; P Err.Number");

    // Excel: a path under a file is 5 to FileLen, 76 to GetAttr and FileCopy, and to Open in the two modes asked.
    [TestMethod]
    [DataRow("P FileLen(\"/ws/a.txt/b.txt\")", "5|", DisplayName = "FileLen")]
    [DataRow("P GetAttr(\"/ws/a.txt/b.txt\")", "76|", DisplayName = "GetAttr")]
    [DataRow("FileCopy \"/ws/a.txt/b.txt\", \"/ws/c.txt\"", "76|", DisplayName = "FileCopy")]
    [DataRow("Open \"/ws/a.txt/b.txt\" For Input As #1", "76|", DisplayName = "Open For Input")]
    [DataRow("Open \"/ws/a.txt/b.txt\" For Output As #1", "76|", DisplayName = "Open For Output")]
    public void APathUnderAFile_RaisesTheStatementsError(string body, string expected)
        => AssertPrinted(expected, "a.txt=x", $"Err.Clear ;; {body} ;; P Err.Number");

    // not asked of Excel (FX10): these are as they were before.
    [TestMethod]
    [DataRow("P FileDateTime(\"/ws/a.txt/b.txt\")", "53|", DisplayName = "FileDateTime under a file")]
    public void WhatExcelWasNotAsked_RaisesWhatItDid(string body, string expected)
        => AssertPrinted(expected, "a.txt=x", $"Err.Clear ;; {body} ;; P Err.Number");

    [TestMethod]
    public void FileCopy_OfAHiddenFile_MakesAHiddenCopy()
        => AssertPrinted("2|", "a.txt=hello", "SetAttr \"/ws/a.txt\", vbHidden ;; FileCopy \"/ws/a.txt\", \"/ws/b.txt\" ;; P GetAttr(\"/ws/b.txt\") And vbHidden");

    // Excel: a drive that is not there is 76.
    [TestMethod]
    [DataRow("P FileLen(\"Q:\\a.txt\")", DisplayName = "FileLen")]
    [DataRow("P FileDateTime(\"Q:\\a.txt\")", DisplayName = "FileDateTime")]
    [DataRow("P GetAttr(\"Q:\\a.txt\")", DisplayName = "GetAttr")]
    [DataRow("FileCopy \"Q:\\a.txt\", \"/ws/b.txt\"", DisplayName = "FileCopy")]
    public void AFileOnADriveThatIsNotThere_IsPathNotFound(string body) => AssertPrinted("76|", "", $"Err.Clear ;; {body} ;; P Err.Number");

    // Excel: so is the drive itself. Where there are no drives, "Q:\" is a missing name written with a separator, which is 53.
    [TestMethod]
    public void ADriveThatIsNotThere_IsPathNotFound_WhereTheDiskHasDrives()
    {
        if (new MockFileSystem().Path.DirectorySeparatorChar != '\\')
        {
            Assert.Inconclusive("this file system has no drives");
        }

        AssertPrinted("76|", "", "Err.Clear ;; P GetAttr(\"Q:\\\") ;; P Err.Number");
    }

    // Excel: the copy of a hidden, read-only file has vbArchive alone.
    [TestMethod]
    public void FileCopy_OfAHiddenReadOnlyFile_MakesACopyThatIsNeither()
        => AssertPrinted("0|32|", "a.txt=hello",
            "SetAttr \"/ws/a.txt\", vbReadOnly + vbHidden ;; Err.Clear ;; FileCopy \"/ws/a.txt\", \"/ws/b.txt\" ;; P Err.Number ;; P GetAttr(\"/ws/b.txt\")");

    // an empty path is an error of the statement's, never an exception. Open, MkDir, FileCopy to it and Name to it raise the one they raise for a missing
    // folder; Name from it is 75 (Excel).
    [TestMethod]
    [DataRow("Open \"\" For Input As #1", "76|", DisplayName = "Open For Input")]
    [DataRow("Open \"\" For Output As #1", "76|", DisplayName = "Open For Output")]
    [DataRow("MkDir \"\"", "76|", DisplayName = "MkDir")]
    [DataRow("RmDir \"\"", "76|", DisplayName = "RmDir")]
    [DataRow("FileCopy \"/ws/a.txt\", \"\"", "76|", DisplayName = "FileCopy to it")]
    [DataRow("Name \"/ws/a.txt\" As \"\"", "53|", DisplayName = "Name to it")]
    [DataRow("Name \"\" As \"/ws/n.txt\"", "75|", DisplayName = "Name from it")]
    [DataRow("FileCopy \"\", \"/ws/b.txt\"", "53|", DisplayName = "FileCopy from it")]
    [DataRow("P FileLen(\"\")", "53|", DisplayName = "FileLen")]
    [DataRow("P FileDateTime(\"\")", "53|", DisplayName = "FileDateTime")]
    [DataRow("P GetAttr(\"\")", "53|", DisplayName = "GetAttr")]
    public void AnEmptyPath_IsARunTimeError(string body, string expected) => AssertPrinted(expected, "a.txt", $"Err.Clear ;; {body} ;; P Err.Number");

    // the proof that a disk makes the copy the fake one does.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public void OnARealDisk_TheCopyOfAReadOnlyFile_CanBeWritten()
    {
        var folder = Directory.CreateTempSubdirectory("rdcore-copy-").FullName;
        var source = Path.Combine(folder, "a.txt");
        var copy = Path.Combine(folder, "b.txt");
        try
        {
            File.WriteAllText(source, "a");
            File.SetAttributes(source, FileAttributes.ReadOnly);

            var (_, outcome) = RuntimeSourceHarness.Run(new FileSystem(), [], null, standardLibrary: true, $"FileCopy \"{source}\", \"{copy}\"");

            Assert.AreNotEqual(RDCore.Runtime.Execution.RuntimeExecutionOutcomeKind.Error, outcome.Kind, outcome.ErrorInfo?.Verbose);
            Assert.IsFalse(File.GetAttributes(copy).HasFlag(FileAttributes.ReadOnly));
        }
        finally
        {
            File.SetAttributes(source, FileAttributes.Normal);
            Directory.Delete(folder, recursive: true);
        }
    }
}
