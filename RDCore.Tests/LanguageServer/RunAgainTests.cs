using System.IO.Abstractions.TestingHelpers;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Runtime;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.Runtime.Compiled;
using RDCore.Runtime.LanguageCore.Instructions;
using RDCore.SDK.Client;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Server.Progress;
using RDCore.SDK.Server.Services;
using RDCore.SDK.Workspace;
using RDCore.Tests.Cli;
using static RDCore.Tests.LanguageServer.InProcessPlatform;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// A module the client supplies, run again and again by the language server beside the modules of a workspace, as a shell's program is: each run defines it
/// again, and a shell's <c>RUN</c> discards it first. What is the same is neither loaded nor compiled again, and what differs is never run as it was.
/// </summary>
[TestClass]
public sealed class RunAgainTests
{
    private const string Project = "Game";

    private const string Shots = "Shots = 5";

    // what the first run of Main prints, and what the second does when nothing was discarded in between. Ended counts the ships that were let go of.
    private const string First = "main 1 1 1 1 3 1 1 5 0";
    private const string Second = "main 2 2 2 2 3 2 2 5 0";
    private const string Cleared = "main 1 1 1 1 3 1 1 5 1";

    private static string Rules(string limit = "3", string field = "A", string shots = Shots)
        => Module("Rules", $"Public Const Limit As Long = {limit} | Public Type Pair | {field}(1 To 2) As Long | End Type | Public Ended As Long | "
            + $"Public Function Shots() As Long | {shots} | End Function");

    private static readonly string Ship = ModuleWorkspace.ClassModule("Ship", "Option Explicit", "Public N As Long",
        "Private Sub Class_Terminate()", "    Ended = Ended + 1", "End Sub");

    // a module variable of each kind, an array sized by a constant of another module, and a Static: what a run leaves behind it shows in the next.
    private static string Program(string ends = "", string text = "main", string header = "Public Sub Main()", string own = "Long", string before = "")
        => Module("Program", $"{before}Private Type Mine | N As {own} | End Type | Private Counter As Long | Private Held As Ship | "
            + "Private Fixed(1 To Limit) As Long | Private Rec As Pair | Private Own As Mine | "
            + $"{header} | Static Times As Long | Counter = Counter + 1 | Times = Times + 1 | If Held Is Nothing Then Set Held = New Ship | "
            + "Held.N = Held.N + 1 | Fixed(1) = Fixed(1) + 1 | Rec.A(2) = Rec.A(2) + 1 | Own.N = Own.N + 1 | "
            + $"Debug.Print \"{text}\"; Counter; Times; Held.N; Fixed(1); UBound(Fixed); Rec.A(2); Own.N; Shots(); Ended | {ends} | End Sub");

    private sealed class Shell(InProcessPlatform platform) : IAsyncDisposable
    {
        private readonly List<string> _compiled = [];

        public InProcessPlatform Platform => platform;

        public IReadOnlyList<string> Compiled => _compiled;

        // the workspace as a language server has it once it is loaded.
        public static async Task<Shell> LoadedAsync(string? rules = null, params (string Name, string Source)[] others)
        {
            var files = new MockFileSystem();
            ReferencedProjectRunTests.WriteWorkspace(files, InProcessPlatform.Workspace, [Project], (Project, Project, [], [("Rules.bas", rules ?? Rules()), ("Ship.cls", Ship), .. others]));
            var shell = new Shell(new InProcessPlatform(files, Project, runsOneProgram: false));
            await shell.Platform.ComposeHostAsync();
            shell.Platform.State.OnInitialize();
            var root = Path.Combine(InProcessPlatform.Workspace, Project);
            await shell.Service<IWorkspaceService>().LoadAsync(root, [root], null, CancellationToken.None, null);
            await shell.DefineWorkspaceAsync();
            return shell;
        }

        public Task DefineWorkspaceAsync()
            => WorkspaceBringUp.LoadAsync(Service<IParsingClientService>(), Service<ISymbolSyncService>(), Service<IWorkspaceProjects>(),
                Substitute.For<IWorkspaceRefresh>(), Substitute.For<IWorkProgressReporter>(), expected: null,
                Substitute.For<RDCore.LanguageServer.Diagnostics.IDocumentDiagnosticsService>(), projectFiles: null, CancellationToken.None);

        public T Service<T>() where T : notnull => platform.Services.GetRequiredService<T>();

        public async Task<ExecuteResult> RunAsync(string source, bool discards, bool debug = false, string entryPoint = "Main")
        {
            if (discards)
            {
                await DiscardAsync("Program");
            }

            var capabilities = Substitute.For<IPlatformClientCapabilitiesService>();
            capabilities.Expects(Arg.Any<Func<LanguageServerCapabilities, CorePlatformClientCapability>>()).Returns(true);
            return await ActivatorUtilities.CreateInstance<SessionExecuteHandler>(platform.Services, capabilities).Handle(
                new SessionExecuteRequest { ModuleName = "Program", Source = source, EntryPoint = entryPoint, Debug = debug, SessionModule = true },
                CancellationToken.None);
        }

        // a module's code is kept with what is known of it, once that is.
        public async Task DiscardAsync(string module)
        {
            await platform.Session.Image.Semantics.WhenAllEvaluatedAsync();
            _ = await Service<ISymbolSyncService>().DiscardModuleAsync(module, CancellationToken.None, endProgram: true);
        }

        public async Task<string> PrintedAsync(string source, bool discards) => Printed(await RunAsync(source, discards));

        public void Listen() => platform.Session.Image.Compiler.Compiled += (procedure, _) => _compiled.Add(procedure.Name);

        public IReadOnlyList<InstructionList> Bodies => platform.Session.Image.BodiesOf(SymbolUri.Module(Path.Combine(InProcessPlatform.Workspace, Project), "Program"));

        public async Task EditRulesAsync(string text, int version = 2)
        {
            var documents = Service<IWorkspaceDocumentService>();
            var uri = documents.GetAllDocuments().Select(document => document.Id.Uri.ToUri()).Single(each => each.LocalPath.EndsWith("Rules.bas", StringComparison.Ordinal));
            documents.Open(uri, text, version);
            await Service<IParsingClientService>().ParseDocumentAsync(uri, CancellationToken.None);
            await Service<ISymbolSyncService>().SyncDocumentAsync(uri, CancellationToken.None);
        }

        // what follows an edit that changes what a module declares: the other modules are defined again, and those it can change are loaded again.
        public Task<bool> SyncWorkspaceAsync() => Service<ISymbolSyncService>().SyncWorkspaceAsync(CancellationToken.None, progress: null, replace: true, onlyAffected: true);

        public ValueTask DisposeAsync() => platform.DisposeAsync();
    }

    private static string Printed(ExecuteResult result)
        => result.Output.Count == 0
            ? $"{result.Outcome} {result.ErrorNumber}"
            : string.Join("|", result.Output.Select(line => string.Join(' ', line.Split(' ', StringSplitOptions.RemoveEmptyEntries))));

    [TestMethod]
    [DoNotParallelize]
    [DataRow(VBExecutionEngine.Compiled, true)]
    [DataRow(VBExecutionEngine.Compiled, false)]
    [DataRow(VBExecutionEngine.Interpreter, true)]
    public async Task ARunWithNoEdit_NeitherLoadsNorCompilesAnything(VBExecutionEngine engine, bool discards)
    {
        if (engine is VBExecutionEngine.Compiled)
        {
            CompiledExecutionTests.RequirePayloads();
        }

        using var pinned = CompiledExecution.Running(engine);
        await using var shell = await Shell.LoadedAsync();
        Assert.AreEqual(First, await shell.PrintedAsync(Program(), discards));
        var loaded = shell.Bodies.Single();

        // the first discard lets go of a ship, whose Class_Terminate had not run until then.
        Assert.AreEqual(discards ? Cleared : Second, await shell.PrintedAsync(Program(), discards));
        shell.Listen();
        Assert.AreEqual(discards ? "main 1 1 1 1 3 1 1 5 2" : "main 3 3 3 3 3 3 3 5 0", await shell.PrintedAsync(Program(), discards));

        Assert.AreSame(loaded, shell.Bodies.Single());
        Assert.IsEmpty(shell.Compiled);
    }

    // the edited program runs as edited, and the one before it as it was once the edit is taken back.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task AnEditOfTheProgram_IsRun_AndSoIsItsTakingBack(bool discards)
    {
        await using var shell = await Shell.LoadedAsync();
        Assert.AreEqual(First, await shell.PrintedAsync(Program(), discards));

        Assert.AreEqual((discards ? Cleared : Second).Replace("main", "edited"), await shell.PrintedAsync(Program(text: "edited"), discards));
        Assert.AreEqual(discards ? "main 1 1 1 1 3 1 1 5 2" : "main 3 3 3 3 3 3 3 5 0", await shell.PrintedAsync(Program(), discards));
    }

    [TestMethod]
    [DataRow("3", "A", "Shots = 9", "main 1 1 1 1 3 1 1 9 1", DisplayName = "a procedure's body")]
    [DataRow("4", "A", Shots, "main 1 1 1 1 4 1 1 5 1", DisplayName = "a constant the program's array is sized by")]
    [DataRow("3", "B", Shots, "SyntaxError 0", DisplayName = "a field the program names")]
    public async Task AnEditOfAnotherModule_IsWhatRuns(string limit, string field, string shots, string printed)
    {
        await using var shell = await Shell.LoadedAsync();
        Assert.AreEqual(First, await shell.PrintedAsync(Program(), discards: true));

        await shell.EditRulesAsync(Rules(limit, field, shots));
        Assert.AreEqual(printed, await shell.PrintedAsync(Program(), discards: true));

        await shell.EditRulesAsync(Rules(), 3);
        StringAssert.StartsWith(await shell.PrintedAsync(Program(), discards: true), "main 1 1 1 1 3 1 1 5 ");
    }

    // between the discard and the definition, as an edit that is still on its way.
    [TestMethod]
    public async Task AnEditOfAnotherModule_BetweenTheDiscardAndTheRun_IsWhatRuns()
    {
        await using var shell = await Shell.LoadedAsync();
        Assert.AreEqual(First, await shell.PrintedAsync(Program(), discards: true));

        await shell.DiscardAsync("Program");
        await shell.EditRulesAsync(Rules(limit: "4", shots: "Shots = 9"));

        Assert.AreEqual("main 1 1 1 1 4 1 1 9 1", await shell.PrintedAsync(Program(), discards: false));
    }

    // whatever changed a symbol, and not only what came as a definition: the module that declares Pair goes without one.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ASymbolThatWentOtherwise_IsNotThereForTheNextRun(bool discards)
    {
        await using var shell = await Shell.LoadedAsync();
        var program = Module("Program", "Private Rec As Pair | Public Sub Main() | Debug.Print UBound(Rec.A) | End Sub");
        Assert.AreEqual("2", await shell.PrintedAsync(program, discards: true));
        var session = shell.Platform.Session;
        if (discards)
        {
            await shell.DiscardAsync("Program");
        }

        _ = new RDCore.Runtime.Execution.ModuleUnloader(session.Session, session.Image)
            .Unload(SymbolUri.Module(Path.Combine(InProcessPlatform.Workspace, Project), "Rules"));

        Assert.AreEqual("SyntaxError 0", await shell.PrintedAsync(program, discards: false));
    }

    // the symbols of a module that was put back are defined in any order, an array before the constant it is sized by; an edit of the constant another module
    // has sizes the array again, in a program that was discarded and put back as in any other.
    [TestMethod]
    public async Task AnArraySizedByAConstant_HasItsBoundsEachTime()
    {
        await using var shell = await Shell.LoadedAsync();
        var program = Module("Program", "Private Const Size As Long = Limit | Private Fixed(1 To Size) As Long | Private Const More As Long = Size + 1 | "
            + "Private Longer(1 To More) As Long | Public Widest(1 To More, 1 To Size) As Long | "
            + "Public Sub Main() | Fixed(1) = Fixed(1) + 1 | Debug.Print UBound(Fixed); UBound(Longer); UBound(Widest, 2); Fixed(1) | End Sub");
        foreach (var _ in Enumerable.Range(0, 4))
        {
            Assert.AreEqual("3 4 3 1", await shell.PrintedAsync(program, discards: true));
        }

        Assert.AreEqual("3 4 3 2", await shell.PrintedAsync(program, discards: false));

        await shell.EditRulesAsync(Rules(limit: "4"));

        Assert.AreEqual("4 5 4 1", await shell.PrintedAsync(program, discards: false));
    }

    // the length of a String is a constant's of another module, by its name and in an expression: an edit of it gives the strings of every module that length,
    // the program's and those of a module that was not edited.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task AStringSizedByAnotherModulesConstant_HasTheLengthAnEditGivesIt(bool discards)
    {
        await using var shell = await Shell.LoadedAsync(rules: null, ("Uses.bas", Module("Uses", "Private Const Size = Rules.Limit + 1 | Private Text As String * Size | "
            + "Public Function Length() As Long | Dim Near As String * Size | Length = Len(Text) * 10 + Len(Near) | End Function")));
        var program = Module("Program", "Private Const Size = Rules.Limit + 1 | Private Text As String * Size | Public Sub Main() | Debug.Print Len(Text); Length() | End Sub");
        Assert.AreEqual("4 44", await shell.PrintedAsync(program, discards));

        await shell.EditRulesAsync(Rules(limit: "5"));
        Assert.IsTrue(await shell.SyncWorkspaceAsync());

        Assert.AreEqual("6 66", await shell.PrintedAsync(program, discards));
    }

    // what a program declares, named as what another module has public: its variables are laid out by its own, at each run, and no run but the first compiles.
    [TestMethod]
    [DoNotParallelize]
    [DataRow(VBExecutionEngine.Compiled, "Private Type Pair | A(1 To 9) As Long | End Type | Private Rec As Pair", "UBound(Rec.A)", "9", DisplayName = "a record, Compiled")]
    [DataRow(VBExecutionEngine.Interpreter, "Private Type Pair | A(1 To 9) As Long | End Type | Private Rec As Pair", "UBound(Rec.A)", "9", DisplayName = "a record, Interpreter")]
    [DataRow(VBExecutionEngine.Compiled, "Private Const Limit As Long = 9 | Private Type Pair | A(1 To Limit) As Long | End Type | Private Rec As Pair", "UBound(Rec.A)", "9", DisplayName = "a record sized by a constant, Compiled")]
    [DataRow(VBExecutionEngine.Interpreter, "Private Const Limit As Long = 9 | Private Type Pair | A(1 To Limit) As Long | End Type | Private Rec As Pair", "UBound(Rec.A)", "9", DisplayName = "a record sized by a constant, Interpreter")]
    [DataRow(VBExecutionEngine.Compiled, "Private Enum Sizes | Most = 9 | End Enum | Private Const Limit As Long = Most | Private Type Inner | A(1 To Limit) As Long | S As String * Limit | End Type | Private Type Pair | I As Inner | End Type | Private Recs(1 To Limit) As Pair", "UBound(Recs); UBound(Recs(9).I.A); Len(Recs(9).I.S)", "9 9 9", DisplayName = "records in records, by a constant that is an enum's, Compiled")]
    [DataRow(VBExecutionEngine.Interpreter, "Private Enum Sizes | Most = 9 | End Enum | Private Const Limit As Long = Most | Private Type Inner | A(1 To Limit) As Long | S As String * Limit | End Type | Private Type Pair | I As Inner | End Type | Private Recs(1 To Limit) As Pair", "UBound(Recs); UBound(Recs(9).I.A); Len(Recs(9).I.S)", "9 9 9", DisplayName = "records in records, by a constant that is an enum's, Interpreter")]
    [DataRow(VBExecutionEngine.Compiled, "Private Const Limit As Long = 9 | Private Enum Sizes | Most = Limit | End Enum | Private Const More As Long = Most + 1 | Private Few(1 To Most) As Long | Private Many(1 To More) As String | Private Text As String * Most", "UBound(Few); UBound(Many); Len(Text)", "9 10 9", DisplayName = "arrays and a String, by an enum that is a constant's, Compiled")]
    [DataRow(VBExecutionEngine.Interpreter, "Private Const Limit As Long = 9 | Private Enum Sizes | Most = Limit | End Enum | Private Const More As Long = Most + 1 | Private Few(1 To Most) As Long | Private Many(1 To More) As String | Private Text As String * Most", "UBound(Few); UBound(Many); Len(Text)", "9 10 9", DisplayName = "arrays and a String, by an enum that is a constant's, Interpreter")]
    public async Task AVariableOfAProgramPutBack_IsLaidOutByTheProgramsOwnDeclarations(VBExecutionEngine engine, string declarations, string prints, string printed)
    {
        if (engine is VBExecutionEngine.Compiled)
        {
            CompiledExecutionTests.RequirePayloads();
        }

        using var pinned = CompiledExecution.Running(engine);
        await using var shell = await Shell.LoadedAsync(Module("Rules", "Public Ended As Long | Public Const Limit As Long = 3 | Public Const More As Long = 4 | "
            + "Public Enum Sizes | Most = 2 | End Enum | Public Type Inner | N As Integer | End Type | Public Type Pair | A(1 To 2) As Long | End Type"));
        var program = Module("Program", $"{declarations} | Public Sub Main() | Debug.Print {prints} | End Sub");
        var runs = new List<string> { await shell.PrintedAsync(program, discards: true) };
        shell.Listen();
        foreach (var _ in Enumerable.Range(0, 3))
        {
            runs.Add(await shell.PrintedAsync(program, discards: true));
        }

        Assert.AreEqual(string.Join(" / ", Enumerable.Repeat(printed, 4)), string.Join(" / ", runs));
        Assert.IsEmpty(shell.Compiled);
    }

    // a program defined over another has the other's names until it is discarded, and not after.
    [TestMethod]
    public async Task ANameOfAProgramThatWasDefinedOver_GoesWithTheDiscard()
    {
        await using var shell = await Shell.LoadedAsync();
        Assert.AreEqual(First, await shell.PrintedAsync(Program(), discards: true));
        var names = Module("Program", "Public Sub Main() | Debug.Print Counter | End Sub");
        _ = await shell.RunAsync(names, discards: false);

        Assert.AreEqual("SyntaxError 0", await shell.PrintedAsync(names, discards: true));
        Assert.IsFalse(shell.Platform.Session.Session.Symbols.MembersOf(SymbolUri.Module(Path.Combine(InProcessPlatform.Workspace, Project), "Program"))
            .Any(member => member.Name == "Counter"));
    }

    // a module that is added hides nothing here but makes Shots ambiguous, and the program means the one that is left once it is gone.
    [TestMethod]
    public async Task AModuleAdded_AndTakenOut_ChangesWhatANameMeans()
    {
        await using var shell = await Shell.LoadedAsync();
        Assert.AreEqual(First, await shell.PrintedAsync(Program(), discards: true));
        var added = new RDCore.Parsing.ModuleParser().Parse(new Uri("untitled:Added"), Module("Added", "Public Function Shots() As Long | Shots = 9 | End Function"));
        _ = await shell.Service<ISymbolSyncService>().SyncModuleAsync("Added", added, CancellationToken.None, sessionModule: true);
        await shell.Service<ISymbolSyncService>().LoadModuleCodeAsync("Added", added, CancellationToken.None);

        Assert.AreEqual("SyntaxError 0", await shell.PrintedAsync(Program(), discards: true));

        await shell.DiscardAsync("Added");
        StringAssert.StartsWith(await shell.PrintedAsync(Program(), discards: true), "main 1 1 1 1 3 1 1 5 ");
    }

    // a program that declares less, or the same names otherwise, has nothing of the one before it, and the first has nothing of that one.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task AnotherProgram_HasNothingOfTheFirst(bool discards)
    {
        await using var shell = await Shell.LoadedAsync();
        Assert.AreEqual(First, await shell.PrintedAsync(Program(), discards));

        Assert.AreEqual("String", await shell.PrintedAsync(
            Module("Program", "Private Counter As String | Public Sub Main() | Debug.Print TypeName(Counter) | End Sub"), discards));
        if (discards)
        {
            Assert.AreEqual("SyntaxError 0", await shell.PrintedAsync(Module("Program", "Public Sub Main() | Debug.Print Counter | End Sub"), discards));
            Assert.AreEqual(Cleared, await shell.PrintedAsync(Program(), discards));
        }
    }

    [TestMethod]
    public async Task ADeclarationThatChanged_IsTheOneThatRuns()
    {
        await using var shell = await Shell.LoadedAsync();
        Assert.AreEqual(First, await shell.PrintedAsync(Program(), discards: true));
        var bounds = "Private Names(2) As String | Public Sub Main() | Debug.Print LBound(Names); \"a\" = \"A\" | End Sub";

        Assert.AreEqual(Cleared, await shell.PrintedAsync(Program(own: "Integer"), discards: true));
        StringAssert.StartsWith(await shell.PrintedAsync(Program(header: "Public Sub Main(ParamArray Args())", text: "args"), discards: true), "args 1 ");
        Assert.AreEqual("0 False", await shell.PrintedAsync(Module("Program", bounds), discards: true));
        Assert.AreEqual("1 True", await shell.PrintedAsync(Module("Program", $"Option Base 1 | Option Compare Text | {bounds}"), discards: true));
        Assert.AreEqual("0 False", await shell.PrintedAsync(Module("Program", bounds), discards: true));
    }

    [TestMethod]
    public async Task AMainOfAnotherName_IsNotFoundByItsOldOne()
    {
        await using var shell = await Shell.LoadedAsync();
        Assert.AreEqual(First, await shell.PrintedAsync(Program(), discards: true));
        var renamed = Program(header: "Public Sub Start()");

        Assert.AreEqual(ExecutionOutcome.NotFound, (await shell.RunAsync(renamed, discards: true)).Outcome);
        Assert.AreEqual(First, Printed(await shell.RunAsync(renamed, discards: true, entryPoint: "Start")).Replace(" 5 1", " 5 0"));
    }

    // a line typed at the prompt adds a procedure to the module and leaves its variables: what it sees is the program's, and the next RUN starts anew.
    [TestMethod]
    public async Task ALineTypedAtThePrompt_SeesTheProgramsVariables_AndTheNextRunDoesNot()
    {
        await using var shell = await Shell.LoadedAsync();
        Assert.AreEqual(First, await shell.PrintedAsync(Program(), discards: true));
        Assert.AreEqual(Cleared, await shell.PrintedAsync(Program(), discards: true));
        var typed = Program().TrimEnd() + "\r\nPublic Sub Immediate()\r\nCounter = Counter + 10\r\nDebug.Print Counter\r\nEnd Sub\r\n";

        Assert.AreEqual("11", Printed(await shell.RunAsync(typed, discards: false, entryPoint: "Immediate")));
        Assert.AreEqual("21", Printed(await shell.RunAsync(typed, discards: false, entryPoint: "Immediate")));

        Assert.AreEqual("main 1 1 1 1 3 1 1 5 2", await shell.PrintedAsync(Program(), discards: true));
    }

    [TestMethod]
    [DataRow("End", false, true)]
    [DataRow("End", false, false)]
    [DataRow("Err.Raise 5", false, true)]
    [DataRow("Stop", true, true)]
    [DataRow("Stop", true, false)]
    public async Task ARunAfterOneThatDidNotComeToItsEnd_StartsAsAFirstOne(string ends, bool debug, bool discards)
    {
        await using var shell = await Shell.LoadedAsync();
        var first = await shell.RunAsync(Program(ends), discards, debug);
        StringAssert.StartsWith(Printed(first), "main 1 1 1 1 3 1 1 5 ");
        var loaded = shell.Bodies.Single();

        var second = await shell.RunAsync(Program(ends), discards, debug);
        var third = await shell.RunAsync(Program(ends), discards, debug);

        // a program that waits is ended, and its variables stay, when nothing discards the module.
        var starts = ends is "Stop" && !discards ? "main 3 3 3 3 3 3 3 5 " : "main 1 1 1 1 3 1 1 5 ";
        Assert.AreEqual((first.Outcome, first.ErrorNumber, first.ErrorLine), (second.Outcome, second.ErrorNumber, second.ErrorLine));
        StringAssert.StartsWith(Printed(third), starts);
        if (discards)
        {
            Assert.AreSame(loaded, shell.Bodies.Single());
        }

        _ = await shell.Platform.Session.Execution.TerminateAsync(wipe: true);
    }

    // the same code on other lines: an error, and what waits at a line, are where the text has them now.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ACommentAbove_MovesTheLineOfAnError(bool discards)
    {
        await using var shell = await Shell.LoadedAsync();
        var line = (await shell.RunAsync(Program("Err.Raise 5"), discards)).ErrorLine;

        Assert.AreEqual(line + 1, (await shell.RunAsync(Program("Err.Raise 5", before: "' a comment | "), discards)).ErrorLine);
        Assert.AreEqual(line, (await shell.RunAsync(Program("Err.Raise 5"), discards)).ErrorLine);
    }

    // what a program that waits holds as it was declared is given the newest declaration once it is over.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task AModuleDefinedWhileTheProgramWaits_IsRunAsItWasLastDefined(bool discards)
    {
        await using var shell = await Shell.LoadedAsync();
        string Of(string type) => Module("Program", $"Private V As {type} | Public Sub Main() | Debug.Print TypeName(V) | Stop | End Sub");
        var parsing = new RDCore.Parsing.ModuleParser();
        Assert.AreEqual("Long", Printed(await shell.RunAsync(Of("Long"), discards, debug: true)));

        _ = await shell.Service<ISymbolSyncService>().SyncModuleAsync(
            "Program", parsing.Parse(new Uri("untitled:Program"), Of("String")), CancellationToken.None, sessionModule: true);

        Assert.AreEqual("Long", Printed(await shell.RunAsync(Of("Long"), discards, debug: true)));
        Assert.AreEqual("String", Printed(await shell.RunAsync(Of("String"), discards, debug: true)));
        Assert.AreEqual("Long", Printed(await shell.RunAsync(Of("Long"), discards, debug: true)));
        _ = await shell.Platform.Session.Execution.TerminateAsync(wipe: true);
    }

    [TestMethod]
    [DataRow("Public Sub Main() | Sub ( | End Sub", DisplayName = "a syntax error")]
    [DataRow("Public Sub Main() | Undeclared = 1 | End Sub", DisplayName = "a compile error")]
    public async Task ARunThatWasRefused_LeavesNothingToTheNext(string refused)
    {
        await using var shell = await Shell.LoadedAsync();
        Assert.AreEqual(First, await shell.PrintedAsync(Program(), discards: true));

        Assert.AreEqual("SyntaxError 0", await shell.PrintedAsync(Module("Program", refused), discards: true));
        Assert.AreEqual("SyntaxError 0", await shell.PrintedAsync(Module("Program", refused), discards: true));

        Assert.AreEqual(Cleared, await shell.PrintedAsync(Program(), discards: true));
    }

    // what the project file says of constants and references is composed into a new session.
    [TestMethod]
    public async Task ASessionComposedAgain_RunsTheBranchOfItsOwnConstants()
    {
        await using var shell = await Shell.LoadedAsync();
        var program = Module("Program", "#If Fast Then | Private Const Speed = \"fast\" | #Else | Private Const Speed = \"slow\" | #End If | "
            + "Public Sub Main() | Debug.Print Speed | End Sub");
        Assert.AreEqual("slow", await shell.PrintedAsync(program, discards: true));
        Assert.AreEqual("slow", await shell.PrintedAsync(program, discards: true));

        var composed = shell.Platform.Session.Composed!;
        shell.Platform.Session.Compose(
            composed.Project with { PrecompilerConstants = new Dictionary<string, string> { ["Fast"] = "1" } }, composed.WorkspaceRoot);
        await shell.DefineWorkspaceAsync();

        Assert.AreEqual("fast", await shell.PrintedAsync(program, discards: true));
    }
}
