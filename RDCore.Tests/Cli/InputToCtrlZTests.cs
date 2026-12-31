using RDCore.Runtime.Compiled;
using RDCore.Runtime.Execution.Files;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Runtime.Abstract.Execution;
using System.IO.Abstractions.TestingHelpers;
using System.Text;
using static RDCore.Tests.Cli.CompiledDirectCallTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// A file open <c>For Input</c> ends at its first byte 26, Ctrl+Z (<strong>MS-VBAL §5.4.5.1</strong>). Each program writes its file, in memory, and runs in
/// the interpreter and in compiled code alike.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.4.5.1 Open")]
public sealed class InputToCtrlZTests
{
    // the file AB<26>CD CrLf EF CrLf, and what MS-VBA gave for it (recorded in Excel 16.0, build 20625): each error number, then each length.
    [TestMethod]
    public async Task EveryReaderOfAnInputFileStopsAtTheByte_AndBinaryAndAppendDoNot()
        => await AssertPrintsAsync("LOF 11; AB True; 62 0; 0 2 True; 62 0; 0 2 True; 62 0; 0 5; AB<26>CD<CrLf>EF<CrLf>G",
            "    Dim s As String, r As String",
            "    On Error Resume Next",
            "    Open P For Output As #1: Print #1, \"AB\" & Chr$(26) & \"CD\": Print #1, \"EF\": Close #1",
            "    Open P For Input As #1",
            "    r = \"LOF \" & LOF(1) & \"; \" & Input$(2, #1)",
            "    r = r & \" \" & EOF(1)",
            "    s = \"\": Err.Clear: s = Input$(3, #1): r = r & \"; \" & Err.Number & \" \" & Len(s): Close #1",
            "    Open P For Input As #1",
            "    s = \"\": Err.Clear: Line Input #1, s: r = r & \"; \" & Err.Number & \" \" & Len(s) & \" \" & EOF(1)",
            "    s = \"\": Err.Clear: Line Input #1, s: r = r & \"; \" & Err.Number & \" \" & Len(s): Close #1",
            "    Open P For Input As #1",
            "    s = \"\": Err.Clear: Input #1, s: r = r & \"; \" & Err.Number & \" \" & Len(s) & \" \" & EOF(1)",
            "    s = \"\": Err.Clear: Input #1, s: r = r & \"; \" & Err.Number & \" \" & Len(s): Close #1",
            "    Open P For Binary As #1",
            "    s = \"\": Err.Clear: s = Input$(5, #1): r = r & \"; \" & Err.Number & \" \" & Len(s): Close #1",
            "    Open P For Append As #1: Print #1, \"G\";: Close #1",
            "    Open P For Binary As #1: s = Input$(LOF(1), #1): Close #1",
            "    Debug.Print r & \"; \" & Replace(Replace(s, Chr$(26), \"<26>\"), vbCrLf, \"<CrLf>\")");

    // what Excel was not asked: the byte first in the file, after a lone Cr, twice after a line, inside the quotes of an Input # item, and InputB.
    [TestMethod]
    public async Task TheFileEndsAtTheByteWhereverItIs()
        => await AssertPrintsAsync("True 62; AB True; A True 62; x True; 2 62",
            "    Dim s As String, r As String",
            "    On Error Resume Next",
            "    Open P For Output As #1: Print #1, Chr$(26) & \"AB\": Close #1",
            "    Open P For Input As #1",
            "    r = EOF(1): Err.Clear: Line Input #1, s: r = r & \" \" & Err.Number: Close #1",
            "    Open P For Output As #1: Print #1, \"AB\" & vbCr & Chr$(26);: Close #1",
            "    Open P For Input As #1: Line Input #1, s: r = r & \"; \" & s & \" \" & EOF(1): Close #1",
            "    Open P For Output As #1: Print #1, \"A\": Print #1, Chr$(26) & Chr$(26) & \"B\": Close #1",
            "    Open P For Input As #1: Line Input #1, s: r = r & \"; \" & s & \" \" & EOF(1)",
            "    Err.Clear: Line Input #1, s: r = r & \" \" & Err.Number: Close #1",
            "    Open P For Output As #1: Print #1, Chr$(34) & \"x\" & Chr$(26) & \"y\" & Chr$(34): Close #1",
            "    Open P For Input As #1: s = \"\": Input #1, s: r = r & \"; \" & s & \" \" & EOF(1): Close #1",
            "    Open P For Output As #1: Print #1, \"AB\" & Chr$(26) & \"CD\": Close #1",
            "    Open P For Input As #1: r = r & \"; \" & LenB(InputB(2, #1))",
            "    Err.Clear: s = InputB(1, #1): r = r & \" \" & Err.Number: Close #1",
            "    Debug.Print r");

    // no byte 26: bytes that end inside a character give no character, and are a line all the same.
    [TestMethod]
    public void BytesThatEndInsideACharacterAreAnEmptyLine_NotTheEndOfTheFile()
    {
        const string path = "/ws/data.txt";
        using var files = new SessionFileChannels(new MockFileSystem(new Dictionary<string, MockFileData> { [path] = new(new byte[] { 0xC3 }) }), Encoding.UTF8, () => null);
        Assert.IsNull(files.TryOpen(1, path, VBFileMode.Input, VBFileAccessMode.Read, default, 0));
        Assert.IsTrue(files.TryGet(1, out var channel));

        Assert.AreEqual(string.Empty, channel!.Input.ReadLine());
        Assert.IsNull(channel.Input.ReadLine());
    }

    private static async Task AssertPrintsAsync(string expected, params string[] body)
    {
        var source = Program(["Private Const P As String = \"ctrl-z.dat\"", "Public Sub Main()", .. body, "End Sub"]);
        var interpreted = await RunAsync(source, VBExecutionEngine.Interpreter);
        CompiledExecutionTests.RequirePayloads();
        var compiled = await RunAsync(source, VBExecutionEngine.Compiled);

        var message = $"expected: {expected}; interpreter: {interpreted}; compiled: {compiled}";
        StringAssert.Contains(interpreted, $"Completed | {expected} |", message);
        StringAssert.Contains(compiled, $"Completed | {expected} |", message);
    }

    private static async Task<string> RunAsync(string program, VBExecutionEngine engine)
    {
        var observed = string.Empty;
        using var running = CompiledExecution.Running(engine);
        // the program's file is in memory, in a directory of its own that is the session's current one.
        var disk = new MockFileSystem(new Dictionary<string, MockFileData>(), OperatingSystem.IsWindows() ? @"C:\" : "/");
        await ModuleWorkspace.InspectAsync([], program, (_, run, _) =>
        {
            observed = Observed(run);
            return Task.CompletedTask;
        }, engine: engine, sessionFileSystem: disk);
        return observed;
    }
}
