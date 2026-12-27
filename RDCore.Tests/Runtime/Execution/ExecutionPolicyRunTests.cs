using System.IO.Abstractions;
using RDCore.Runtime.Compiled;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.Tests.Cli;

namespace RDCore.Tests.Runtime.Execution;

/// <summary>
/// A program under the execution policy: a call, or an <c>Open</c> or <c>Name</c> statement, of a category the policy refuses raises error 70, "Permission
/// denied", which a handler can trap (RD-VBAL §2.6.3); the same call where the policy refuses another category is made. What reaches nothing outside the
/// session is never refused.
/// </summary>
/// <remarks>
/// Each program runs in a folder of its own, deleted after it: <c>r</c> is the folder, <c>a</c> a file in it that holds a line, <c>b</c> a file and
/// <c>d</c> a folder that do not exist. Paths are built on this side, in the separator of the platform the tests run on.
/// </remarks>
[TestClass]
public sealed class ExecutionPolicyRunTests
{
    private static ModuleWorkspace.WorkspaceLibraries Referenced => new(
        ["Scripting"], new DirectoryLibrarySource(new FileSystem(), RDCore.Tests.Runtime.Libraries.ShippedLibrariesTests.Symbols),
        RDCore.External.Automation.UnavailableAutomationServer.Instance);

    private const string MadeLate = "Set fso = CreateObject(\"Scripting.FileSystemObject\")";
    private const string MadeEarly = "Set x = New Scripting.FileSystemObject";

    private static ExecutionPolicy Refusing(ExecutionCategory category) => category switch
    {
        ExecutionCategory.ProcessLaunch => ExecutionPolicy.Default with { ProcessLaunch = new(ExecutionPolicyMode.Block) },
        ExecutionCategory.Keystrokes => ExecutionPolicy.Default with { Keystrokes = new(ExecutionPolicyMode.Block) },
        ExecutionCategory.FileSystemWrite => ExecutionPolicy.Default with { FileSystemWrite = new(ExecutionPolicyMode.Block) },
        ExecutionCategory.FileSystemRead => ExecutionPolicy.Default with { FileSystemRead = new(ExecutionPolicyMode.Block) },
        ExecutionCategory.Environment => ExecutionPolicy.Default with { Environment = new(ExecutionPolicyMode.Block) },
        _ => throw new ArgumentOutOfRangeException(nameof(category)),
    };

    // a category other than this one, which a call of this one is made under.
    private static ExecutionCategory Another(ExecutionCategory category)
        => category is ExecutionCategory.Environment ? ExecutionCategory.FileSystemWrite : ExecutionCategory.Environment;

    // every category refused.
    private static readonly ExecutionPolicy RefusingAll = ExecutionPolicy.Default with
    {
        LibraryImports = new(ExecutionPolicyMode.Block), Automation = new(ExecutionPolicyMode.Block), ProcessLaunch = new(ExecutionPolicyMode.Block),
        Keystrokes = new(ExecutionPolicyMode.Block), FileSystemWrite = new(ExecutionPolicyMode.Block), FileSystemRead = new(ExecutionPolicyMode.Block),
        Registry = new(ExecutionPolicyMode.Block), Environment = new(ExecutionPolicyMode.Block),
    };

    // what the program printed, run under policy by engine (the suite's when none), with errors resumed.
    private static async Task<string[]> PrintedAsync(ExecutionPolicy policy, VBExecutionEngine? engine, params string[] lines)
        => [.. (await RanAsync(policy, engine, lines)).Output.Select(line => line.Trim())];

    // what came of a run of the lines under the policy, whatever it was.
    private static async Task<ExecuteResult> RanAsync(ExecutionPolicy policy, VBExecutionEngine? engine, params string[] lines)
    {
        if (engine is VBExecutionEngine.Compiled)
        {
            CompiledExecutionTests.RequirePayloads();
        }

        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"rdcore-policy-{Guid.NewGuid():N}")).FullName;
        File.WriteAllText(Path.Combine(folder, "a.txt"), "one");
        try
        {
            ExecuteResult? ran = null;
            using var running = engine is { } chosen ? CompiledExecution.Running(chosen) : null;
            await ModuleWorkspace.InspectAsync([], Source(folder, lines), (_, run, _) =>
            {
                ran = run;
                return Task.CompletedTask;
            }, libraries: Referenced, engine: engine, environment: profile => profile with { Policy = policy });
            return ran!;
        }
        finally
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(folder, recursive: true);
        }
    }

    private static string Source(string folder, string[] lines) => string.Join("\r\n",
    [
        "Attribute VB_Name = \"Program\"",
        "Option Explicit",
        "Public Sub Main()",
        "    Dim fso As Object, x As Scripting.FileSystemObject, f As Object, t As Object, v As Variant, m As Long",
        "    Dim r As String, a As String, b As String, d As String",
        "    On Error Resume Next",
        $"    r = \"{folder}\"",
        $"    a = \"{Path.Combine(folder, "a.txt")}\"",
        $"    b = \"{Path.Combine(folder, "b.txt")}\"",
        $"    d = \"{Path.Combine(folder, "d")}\"",
        .. lines.Select(line => "    " + line),
        "    If Not t Is Nothing Then t.Close",
        "    Close",
        "End Sub",
        // the number of the error a For Each over a folder's files raised, as a handler catches it, negated; how many it enumerated when it raised none.
        "Private Function Enumerated(ByVal Folder As Object) As Long",
        "    Dim Item As Variant",
        "    On Error GoTo Failed",
        "    For Each Item In Folder.Files",
        "        Enumerated = Enumerated + 1",
        "    Next",
        "    Exit Function",
        "Failed:",
        "    Enumerated = -Err.Number",
        "End Function",
        "",
    ]);

    // each statement, and the number of the error it raised.
    private static string[] Raised(params string[] statements)
        => [.. statements.SelectMany(statement => new[] { statement, "Debug.Print Err.Number", "Err.Clear" })];

    // what the statements raised under a policy that refuses category, and under one that refuses another.
    private static async Task<(string Refused, string Made)> RaisedAsync(ExecutionCategory category, params string[] statements)
        => (string.Join(" ", await PrintedAsync(Refusing(category), null, Raised(statements))),
            string.Join(" ", await PrintedAsync(Refusing(Another(category)), null, Raised(statements))));

    [TestMethod]
    [DataRow(ExecutionCategory.Environment, "v = Environ(\"PATH\")")]
    [DataRow(ExecutionCategory.Environment, "v = Environ$(\"PATH\")")]
    [DataRow(ExecutionCategory.FileSystemRead, "v = Dir(a)")]
    [DataRow(ExecutionCategory.FileSystemRead, "v = FileLen(a)")]
    [DataRow(ExecutionCategory.FileSystemRead, "v = FileDateTime(a)")]
    [DataRow(ExecutionCategory.FileSystemRead, "v = GetAttr(a)")]
    [DataRow(ExecutionCategory.FileSystemWrite, "MkDir d")]
    [DataRow(ExecutionCategory.FileSystemWrite, "RmDir d")]
    [DataRow(ExecutionCategory.FileSystemWrite, "Kill b")]
    [DataRow(ExecutionCategory.FileSystemWrite, "FileCopy a, b")]
    [DataRow(ExecutionCategory.FileSystemWrite, "SetAttr a, vbNormal")]
    [DataRow(ExecutionCategory.Keystrokes, "AppActivate \"no window has this title\"")]
    [DataRow(ExecutionCategory.ProcessLaunch, "v = Shell(b)")]
    public async Task ALibraryCall_IsRefusedWhereItsCategoryIs_AndMadeWhereAnotherIs(ExecutionCategory category, string statement)
    {
        var (refused, made) = await RaisedAsync(category, statement);

        Assert.AreEqual("70", refused);
        Assert.AreNotEqual("70", made);
    }

    [TestMethod]
    [DataRow(ExecutionCategory.FileSystemRead, MadeLate, "v = fso.FileExists(a)")]
    [DataRow(ExecutionCategory.FileSystemRead, MadeLate, "Set f = fso.GetFolder(r)")]
    [DataRow(ExecutionCategory.FileSystemRead, MadeEarly, "v = x.FileExists(a)")]
    [DataRow(ExecutionCategory.FileSystemRead, MadeLate, "Set t = fso.OpenTextFile(a)")]
    [DataRow(ExecutionCategory.FileSystemRead, MadeLate, "m = 1: Set t = fso.OpenTextFile(a, m)")]
    [DataRow(ExecutionCategory.FileSystemWrite, MadeLate, "fso.CreateFolder d")]
    [DataRow(ExecutionCategory.FileSystemWrite, MadeLate, "fso.DeleteFile a")]
    [DataRow(ExecutionCategory.FileSystemWrite, MadeEarly, "x.CreateFolder d")]
    [DataRow(ExecutionCategory.FileSystemWrite, MadeLate, "Set f = fso.GetFile(a): f.Attributes = 0")]
    [DataRow(ExecutionCategory.FileSystemWrite, MadeLate, "Set t = fso.OpenTextFile(a, 8)")]
    [DataRow(ExecutionCategory.FileSystemWrite, MadeLate, "Set t = fso.OpenTextFile(b, 1, True)")]
    [DataRow(ExecutionCategory.FileSystemWrite, MadeLate, "m = 2: Set t = fso.OpenTextFile(b, m, True)")]
    [DataRow(ExecutionCategory.FileSystemWrite, MadeLate, "Set t = fso.GetFile(a).OpenAsTextStream(2)")]
    public async Task AFileSystemObjectsCall_IsRefusedWhereItsCategoryIs_AndMadeWhereAnotherIs(ExecutionCategory category, string made, string statement)
    {
        var (refused, allowed) = await RaisedAsync(category, made, statement);

        Assert.AreEqual("0 70", refused);
        Assert.AreEqual("0 0", allowed);
    }

    // what the file system object works out from a path's text, and what only names a file, reach no file.
    [TestMethod]
    public async Task AFileSystemObjectsPathFunctions_AreMade_WhereNoFileMayBeReadOrWritten()
        => CollectionAssert.AreEqual(new[] { "0", "0", "0" }, await PrintedAsync(RefusingAll, null, Raised(
            "Set fso = CreateObject(\"Scripting.FileSystemObject\")", "v = fso.BuildPath(r, \"x\") & fso.GetFileName(a) & fso.GetParentFolderName(a)",
            "v = fso.GetBaseName(a) & fso.GetExtensionName(a)")));

    // a For Each over a folder's files reads the folder when it asks for its enumerator, through the pipeline in either engine: the folder's Files is no
    // read until then.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AForEachOverAFoldersFiles_IsRefusedWhereNoFileMayBeRead(VBExecutionEngine engine)
    {
        string[] program = ["Set fso = CreateObject(\"Scripting.FileSystemObject\")", "Set f = fso.CreateFolder(d)", "Set v = f.Files",
            "Debug.Print Err.Number", "Debug.Print Enumerated(f)"];

        CollectionAssert.AreEqual(new[] { "0", "-70" }, await PrintedAsync(Refusing(ExecutionCategory.FileSystemRead), engine, program));
        CollectionAssert.AreEqual(new[] { "0", "0" }, await PrintedAsync(Refusing(ExecutionCategory.Environment), engine, program));
    }

    // Open for Input reads, Open in any other mode and Name write: the statements are not calls, and are decided where they run, in either engine.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AnOpenOrANameStatement_IsRefusedWhereWhatItDoesIs(VBExecutionEngine engine)
    {
        string[] program = Raised("Open a For Input As #1", "Close #1", "Open b For Output As #2", "Close #2", "Open a For Append As #3", "Close #3",
            "Name b As d");

        var reading = await PrintedAsync(Refusing(ExecutionCategory.FileSystemRead), engine, program);
        var writing = await PrintedAsync(Refusing(ExecutionCategory.FileSystemWrite), engine, program);

        CollectionAssert.AreEqual(new[] { "70", "0", "0", "0", "0", "0", "0" }, reading);
        CollectionAssert.AreEqual(new[] { "0", "0", "70", "0", "70", "0", "70" }, writing);
    }

    // Open for Binary or Random with Access Read reads a file that is there. Without the clause, with Write or Read Write, or of a file that is not there,
    // which it creates, it writes.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AnOpenForBinaryOrRandom_Reads_WithAccessRead_AFileThatIsThere(VBExecutionEngine engine)
    {
        string[] program = Raised("Open a For Binary Access Read As #1", "Close #1", "Open a For Random Access Read As #2", "Close #2",
            "Open b For Binary Access Read As #3", "Close #3", "Open a For Binary As #4", "Close #4", "Open a For Binary Access Write As #5", "Close #5",
            "Open a For Random Access Read Write As #6", "Close #6");

        var reading = await PrintedAsync(Refusing(ExecutionCategory.FileSystemRead), engine, program);
        var writing = await PrintedAsync(Refusing(ExecutionCategory.FileSystemWrite), engine, program);

        string[] readRefused = ["70", "0", "70", "0", "0", "0", "0", "0", "0", "0", "0", "0"];
        string[] writeRefused = ["0", "0", "0", "0", "70", "0", "70", "0", "70", "0", "70", "0"];
        CollectionAssert.AreEqual(readRefused, reading);
        CollectionAssert.AreEqual(writeRefused, writing);
    }

    // a late-bound member the policy halts, which only the run decides, stops the program where it is, whatever handler it has: On Error Resume Next runs
    // nothing after it, and the run ends with error 50003. Blocked, the same program resumes after error 70 and goes on.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, "Set fso = CreateObject(\"Scripting.FileSystemObject\"): fso.DeleteFile a")]
    [DataRow(VBExecutionEngine.Compiled, "Set fso = CreateObject(\"Scripting.FileSystemObject\"): fso.DeleteFile a")]
    public async Task WhatThePolicyHalts_StopsTheProgram_WhateverHandlerItHas(VBExecutionEngine engine, string statement)
    {
        string[] program = ["Debug.Print \"before\"", statement, "Debug.Print \"after\" & Err.Number"];

        var halted = await RanAsync(ExecutionPolicy.Default with { FileSystemWrite = new(ExecutionPolicyMode.Halt) }, engine, program);
        var blocked = await PrintedAsync(ExecutionPolicy.Default with { FileSystemWrite = new(ExecutionPolicyMode.Block) }, engine, program);

        CollectionAssert.AreEqual(new[] { "before" }, halted.Output.Select(line => line.Trim()).ToArray());
        Assert.AreEqual((ExecutionOutcome.RuntimeError, (int?)50003), (halted.Outcome, halted.ErrorNumber), halted.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "before", "after70" }, blocked);
    }

    // a policy whose rule for each of the categories has the mode, every other category allowed.
    private static ExecutionPolicy Moded(ExecutionPolicyMode mode, params ExecutionCategory[] categories)
        => categories.Aggregate(ExecutionPolicy.Default, (policy, category) => category switch
        {
            ExecutionCategory.LibraryImports => policy with { LibraryImports = new(mode) },
            ExecutionCategory.ProcessLaunch => policy with { ProcessLaunch = new(mode) },
            ExecutionCategory.FileSystemWrite => policy with { FileSystemWrite = new(mode) },
            ExecutionCategory.FileSystemRead => policy with { FileSystemRead = new(mode) },
            ExecutionCategory.Environment => policy with { Environment = new(mode) },
            ExecutionCategory.Registry => policy with { Registry = new(mode) },
            _ => throw new ArgumentOutOfRangeException(nameof(categories)),
        });

    // the errors that stopped the program's module from loading under the policy: none where it loads.
    private static Task<string[]> LoadErrorsAsync(ExecutionPolicy policy, params string[] lines)
        => LoadErrorsOfAsync(policy, Source(Path.GetTempPath(), lines));

    private static Task<string[]> LoadErrorsOfAsync(ExecutionPolicy policy, string program)
        => ModuleWorkspace.LoadErrorsAsync(program, Referenced, profile => profile with { Policy = policy });

    private static readonly string Halted = VBCompileErrorInfo.GetErrorString(VBCompileErrorId.BlockedByExecutionPolicy);

    // a call or a statement whose category the bound code states, a halted category: a compile error at it, so the module does not load and the program does
    // not start, even where it would never run. Blocked, the same module loads, and the call raises error 70 when it runs.
    [TestMethod]
    [DataRow(ExecutionCategory.FileSystemWrite, "Kill a")]
    [DataRow(ExecutionCategory.ProcessLaunch, "v = Shell(b)")]
    [DataRow(ExecutionCategory.ProcessLaunch, "Select Case m\r\nCase Shell(b)\r\nEnd Select")]
    [DataRow(ExecutionCategory.Environment, "v = Environ(\"PATH\")")]
    [DataRow(ExecutionCategory.FileSystemRead, "Open a For Input As #1")]
    [DataRow(ExecutionCategory.FileSystemWrite, "Open b For Append As #1")]
    [DataRow(ExecutionCategory.FileSystemWrite, "Open b For Binary As #1")]
    [DataRow(ExecutionCategory.FileSystemWrite, "Name b As d")]
    [DataRow(ExecutionCategory.FileSystemWrite, "If m > 1 Then Kill a")]
    public async Task WhatThePolicyHalts_KnownFromTheBoundCode_KeepsTheModuleFromLoading(ExecutionCategory category, string statement)
    {
        var halted = await LoadErrorsAsync(Moded(ExecutionPolicyMode.Halt, category), statement);
        var blocked = await LoadErrorsAsync(Moded(ExecutionPolicyMode.Block, category), statement);

        Assert.HasCount(1, halted, string.Join("\n", halted));
        Assert.Contains(Halted, halted[0]);
        Assert.Contains(category.ToString(), halted[0]);
        Assert.IsEmpty(blocked, string.Join("\n", blocked));
    }

    // a Declare'd procedure is a library import where it is called, and not where it is only declared, as VBA compiles a Declare nobody calls.
    [TestMethod]
    public async Task ACallOfADeclaredProcedure_KeepsTheModuleFromLoading_WhereLibraryImportsAreHalted()
    {
        string Program(string body) => string.Join("\r\n", "Attribute VB_Name = \"Program\"", "Option Explicit",
            "Private Declare PtrSafe Function GetTickCount Lib \"kernel32\" () As Long", "Public Sub Main()", body, "End Sub", "");
        var halting = Moded(ExecutionPolicyMode.Halt, ExecutionCategory.LibraryImports);

        var called = await LoadErrorsOfAsync(halting, Program("    Debug.Print GetTickCount"));
        var declared = await LoadErrorsOfAsync(halting, Program("    Debug.Print 1"));

        Assert.HasCount(1, called, string.Join("\n", called));
        Assert.Contains("LibraryImports", called[0]);
        Assert.IsEmpty(declared, string.Join("\n", declared));
    }

    // what only the run decides is left to the run (error 50003 there): a late-bound member; an Open with Access Read where one only of what it reads and
    // what it writes is halted, since whether the file is there decides which it does. A settings member where the environment keeps its settings in its own
    // file is in no category: the module loads, and the run does not refuse it.
    [TestMethod]
    [DataRow("Set fso = CreateObject(\"Scripting.FileSystemObject\"): fso.DeleteFile a", ExecutionCategory.FileSystemWrite)]
    [DataRow("Open a For Binary Access Read As #1", ExecutionCategory.FileSystemRead)]
    [DataRow("Open a For Random Access Read As #1", ExecutionCategory.FileSystemWrite)]
    [DataRow("SaveSetting \"a\", \"b\", \"c\", \"d\"", ExecutionCategory.Registry)]
    public async Task WhatOnlyTheRunDecides_LetsTheModuleLoad(string statement, ExecutionCategory category)
    {
        var errors = await LoadErrorsAsync(Moded(ExecutionPolicyMode.Halt, category), statement);

        Assert.IsEmpty(errors, string.Join("\n", errors));
    }

    // an Open with Access Read reads the file or writes it, as the run finds it: halting both, it is halted whichever it does, and known before the run.
    [TestMethod]
    public async Task AnOpenWithAccessRead_KeepsTheModuleFromLoading_WhereWhatItReadsAndWhatItWritesAreHalted()
    {
        var errors = await LoadErrorsAsync(Moded(ExecutionPolicyMode.Halt, ExecutionCategory.FileSystemRead, ExecutionCategory.FileSystemWrite),
            "Open a For Binary Access Read As #1");

        Assert.HasCount(1, errors, string.Join("\n", errors));
        Assert.Contains("FileSystemRead, FileSystemWrite", errors[0]);
    }

    // a call in a branch the conditional compilation leaves out is not code of the module: the load reports it only where its branch is the live one.
    [TestMethod]
    [DataRow(false, DisplayName = "in a dead branch: the module loads")]
    [DataRow(true, DisplayName = "in the live branch: reported")]
    public async Task ACallInAConditionalBranch_IsReportedOnlyWhereTheBranchIsLive(bool live)
    {
        var errors = await LoadErrorsOfAsync(Moded(ExecutionPolicyMode.Halt, ExecutionCategory.FileSystemWrite), string.Join("\r\n",
        [
            "Attribute VB_Name = \"Program\"",
            "Option Explicit",
            "Public Sub Main()",
            $"#If {(live ? "True" : "False")} Then",
            "    Kill \"a.txt\"",
            "#End If",
            "End Sub",
            "",
        ]));

        Assert.HasCount(live ? 1 : 0, errors, string.Join("\n", errors));
        if (live)
        {
            Assert.Contains(Halted, errors[0]);
        }
    }

    // the typed forms compiled code calls with no request, Err's number, description and source, and the standard library's members that reach nothing
    // outside the session: a policy that refuses everything changes nothing they print.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task WhatReachesNothingOutsideTheSession_RunsAlike_WhateverThePolicyRefuses(VBExecutionEngine engine)
    {
        string[] program =
        [
            "Debug.Print (Len(r) > 0) & \"|\" & UCase$(\"ab\") & \"|\" & Mid$(\"abc\", 2) & \"|\" & Abs(-2) & \"|\" & Round(2.5) & \"|\" & Year(#1/2/2003#)",
            "Debug.Print InStr(\"abc\", \"c\") & \"|\" & Format$(3, \"00\")",
            "Err.Raise 5, \"Here\", \"Said\"",
            "Debug.Print Err.Number & \"|\" & Err.Source & \"|\" & Err.Description",
            "Err.Clear",
            "v = CurDir$: Debug.Print Err.Number",
        ];

        var allowed = await PrintedAsync(ExecutionPolicy.Default, engine, program);
        var refused = await PrintedAsync(RefusingAll, engine, program);

        CollectionAssert.AreEqual(allowed, refused);
        CollectionAssert.AreEqual(new[] { "True|AB|bc|2|2|2003", "3|03", "5|Here|Said", "0" }, allowed);
    }
}
