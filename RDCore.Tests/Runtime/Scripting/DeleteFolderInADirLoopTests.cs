using System.IO.Abstractions.TestingHelpers;
using RDCore.External.Automation;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.Tests.Cli;
using RDCore.Tests.Runtime.Libraries;

namespace RDCore.Tests.Runtime.Scripting;

/// <summary>
/// A program that deletes every folder <c>Dir</c> names in a folder, <c>.</c> and <c>..</c> among them, deletes the folders in it, and neither the folder
/// itself nor the one it is in.
/// </summary>
/// <remarks>
/// The program's files are in memory.
/// </remarks>
[TestClass]
public sealed class DeleteFolderInADirLoopTests
{
    private static readonly string Root = OperatingSystem.IsWindows() ? @"C:\data" : "/data";
    private static readonly string Beside = Path.Combine(Root, "mid", "beside.txt");
    private static readonly string Kept = Path.Combine(Root, "mid", "in", "kept.txt");
    private static readonly string InOne = Path.Combine(Root, "mid", "in", "one", "x.txt");
    private static readonly string InTwo = Path.Combine(Root, "mid", "in", "two", "y.txt");

    // the names . and .. are error 76 to DeleteFolder (recorded in Excel, KD6), and the loop goes on.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task DeleteFolder_OfEveryFolderDirNames_LeavesTheFolderAndItsParent(VBExecutionEngine engine)
    {
        if (engine is VBExecutionEngine.Compiled)
        {
            CompiledExecutionTests.RequirePayloads();
        }

        var disk = new MockFileSystem(
            new Dictionary<string, MockFileData> { [Beside] = new("b"), [Kept] = new("k"), [InOne] = new("x"), [InTwo] = new("y") }, Root);
        var printed = string.Empty;
        await ModuleWorkspace.InspectAsync([], string.Join("\r\n",
        [
            "Attribute VB_Name = \"Program\"",
            "Option Explicit",
            "Public Sub Main()",
            "    Dim fso As Object, p As String, n As String",
            $"    p = \"{Path.GetDirectoryName(Kept)}\"",
            "    Set fso = CreateObject(\"Scripting.FileSystemObject\")",
            "    On Error Resume Next",
            "    n = Dir$(p & \"\\*\", vbDirectory)",
            "    Do While Len(n) > 0",
            "        If (GetAttr(p & \"\\\" & n) And vbDirectory) = vbDirectory Then",
            "            Err.Clear",
            "            fso.DeleteFolder p & \"\\\" & n",
            "            Debug.Print n & \"=\" & Err.Number",
            "        End If",
            "        n = Dir$()",
            "    Loop",
            "End Sub",
            "",
        ]), (_, run, _) =>
        {
            printed = string.Join(" ", run.Output.Select(line => line.Trim()));
            Assert.AreEqual(ExecutionOutcome.Completed, run.Outcome, run.ErrorMessage);
            return Task.CompletedTask;
        }, libraries: new ModuleWorkspace.WorkspaceLibraries([], new InMemoryLibrarySource(), UnavailableAutomationServer.Instance),
            engine: engine, sessionFileSystem: disk);

        Assert.AreEqual(".=76 ..=76 one=0 two=0", printed);
        CollectionAssert.AreEquivalent(new[] { Beside, Kept }, disk.Directory.GetFiles(Root, "*", SearchOption.AllDirectories));
    }
}
