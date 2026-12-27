using RDCore.LanguageServer.Services.Refactoring;
using RDCore.LanguageServer.Symbols;
using RDCore.Parsing;
using RDCore.Runtime.Compiled;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.Runtime.LanguageCore.Refactoring;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Semantics.Refactoring;
using RDCore.Symbols;
using System.IO.Abstractions.TestingHelpers;
using static RDCore.Tests.Cli.CompiledDirectCallTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// <c>Reset</c> is the library's <c>VBA.FileSystem.Reset</c>, which a procedure of the project named <c>Reset</c> hides, as in MS-VBA. Each program opens a
/// file, then prints what ran and the next free file number, in the interpreter and in compiled code alike.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.4.5.2 Close and Reset")]
public sealed class OwnResetTests
{
    private static readonly string[] OwnSub = ["Private Sub Reset()", "    Debug.Print \"own\"", "End Sub"];

    private static string[] Opening(params string[] statements)
        => ["Public Sub Main()", "    Open \"a.txt\" For Output As #1", .. statements, "    Debug.Print FreeFile", "End Sub"];

    // two files are open when the statement runs, in a procedure of its own that compiles: Main does not, for its Open. The next free number is 2 once
    // #1 is open again: it is 3 where #2 was left open, and the Open is an error where #1 was.
    private static string Closing(string statement)
        => Program(["Public Sub Main()", "    Open \"a.txt\" For Output As #1", "    Open \"b.txt\" For Output As #2", "    CloseThem",
            "    Open \"c.txt\" For Output As #1", "    Debug.Print FreeFile", "End Sub", "Private Sub CloseThem()", "    " + statement, "End Sub"]);

    [TestMethod]
    [DataRow("Reset", DisplayName = "bare")]
    [DataRow("If True Then Reset", DisplayName = "after Then")]
    [DataRow("Call Reset", DisplayName = "after Call")]
    public async Task ASubOfTheModule_IsWhatRuns(string statement)
        => await AssertPrintsAsync("own ; 2", Program([.. Opening(statement), .. OwnSub]));

    [TestMethod]
    public async Task ASubOfTheClass_IsWhatRuns()
        => await AssertPrintsAsync("own ; 2", Program([.. Opening("    Dim w As New Worker", "    w.Go")]),
            classes: [("Worker", ModuleWorkspace.ClassModule("Worker", ["Public Sub Go()", "    If True Then Reset", "End Sub", .. OwnSub]))]);

    [TestMethod]
    public async Task APublicSubOfAnotherStandardModule_IsWhatRuns()
        => await AssertPrintsAsync("own ; 2", Program(Opening("    Reset")),
            modules: [("Helpers", ModuleWorkspace.StandardModule("Helpers", "Public Sub Reset()", "    Debug.Print \"own\"", "End Sub"))]);

    [TestMethod]
    public async Task APrivateSubOfAnotherModule_IsNotInScope_TheFilesAreClosed()
        => await AssertPrintsAsync("2", Closing("Reset"),
            modules: [("Helpers", ModuleWorkspace.StandardModule("Helpers", OwnSub))], compiles: "CloseThem");

    [TestMethod]
    public async Task ASubWithAParameter_IsGivenTheArgument()
        => await AssertPrintsAsync("own 5 ; 2",
            Program([.. Opening("    Reset 5"), "Private Sub Reset(ByVal n As Long)", "    Debug.Print \"own \" & n", "End Sub"]));

    [TestMethod]
    [DataRow("Reset", DisplayName = "bare")]
    [DataRow("VBA.Reset", DisplayName = "qualified by the library")]
    [DataRow("Call Reset", DisplayName = "after Call")]
    public async Task WithNoSubOfTheName_EveryFileIsClosed(string statement)
        => await AssertPrintsAsync("2", Closing(statement), compiles: "CloseThem");

    [TestMethod]
    public void TheCallAfterThen_IsRenamedWithItsSub_AndIsAReferenceToIt()
    {
        var root = new Uri("file://rdcore-test");
        var uri = new UriBuilder(root) { Fragment = "Worker" }.Uri;
        var source = ModuleWorkspace.ClassModule("Worker", "Private Sub Reset()", "End Sub", "Public Sub Arm(ByVal x As Boolean)", "    If x Then Reset",
            "End Sub");
        var parse = new ModuleParser().Parse(new Uri("file:///c:/ws/Worker.cls"), source);
        Assert.IsTrue(parse.IsSuccess, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));
        var composition = WorkspaceSymbolResolver.ComposeWithScopes(root, [(uri, ModuleType.ClassModule, parse)], new IntrinsicSymbolResolver(), true);
        var context = new RenameContext(composition.Resolver, composition.ScopeTree, [new RenameModule(uri, parse.SyntaxTree!, source)]);
        var lines = source.Split("\r\n");
        var declaration = Array.FindIndex(lines, line => line.StartsWith("Private Sub Reset", StringComparison.Ordinal));
        var position = new SourcePosition(declaration, "Private Sub ".Length + 1);

        var preparation = SymbolRename.Prepare(context, uri, position);
        Assert.IsNotNull(preparation.Target);
        var plan = SymbolRename.Plan(context, preparation.Target, "Clear");
        Assert.IsTrue(plan.IsValid);
        var expected = new[] { "Private Sub Reset()", "    If x Then Reset" };

        CollectionAssert.AreEquivalent(expected, plan.Edits.Select(edit => lines[edit.Range.Start.Line]).ToArray());
        CollectionAssert.AreEquivalent(expected,
            SymbolNavigation.ReferencesAt(context, uri, position)!.Sites.Select(site => lines[site.Range.Start.Line]).ToArray());
    }

    private static async Task AssertPrintsAsync(string expected, string program, (string Name, string Source)[]? modules = null,
        (string Name, string Source)[]? classes = null, string? compiles = null)
    {
        var interpreted = await RunAsync(program, VBExecutionEngine.Interpreter, modules, classes);
        CompiledExecutionTests.RequirePayloads();
        var compiled = await RunAsync(program, VBExecutionEngine.Compiled, modules, classes, compiles);

        var message = $"interpreter: {interpreted}; compiled: {compiled}";
        StringAssert.Contains(interpreted, $"Completed | {expected} |", message);
        StringAssert.Contains(compiled, $"Completed | {expected} |", message);
    }

    private static async Task<string> RunAsync(string program, VBExecutionEngine engine, (string Name, string Source)[]? modules,
        (string Name, string Source)[]? classes, string? compiles = null)
    {
        var observed = string.Empty;
        using var running = CompiledExecution.Running(engine);
        // the programs' files are in memory, in a directory of its own that is the session's current one.
        var disk = new MockFileSystem(new Dictionary<string, MockFileData>(), OperatingSystem.IsWindows() ? @"C:\" : "/");
        await ModuleWorkspace.InspectAsync(classes ?? [], program, (provider, run, _) =>
        {
            observed = Observed(run);
            if (compiles is not null)
            {
                Assert.IsNotNull(BodyOf(provider, compiles));
            }

            return Task.CompletedTask;
        }, engine: engine, modules: modules, sessionFileSystem: disk);
        return observed;
    }
}
