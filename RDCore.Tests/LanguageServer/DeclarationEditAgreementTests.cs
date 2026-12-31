using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.CLI.Host.Handlers;
using RDCore.LanguageServer;
using RDCore.LanguageServer.Diagnostics;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.LanguageServer.Workspace.States;
using RDCore.Parsing;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Host;
using RDCore.Runtime.Support.Host.Handlers;
using RDCore.SDK.Client;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Symbols;
using RDCore.Tests.Cli;
using RDCore.Tests.Platform;
using RDCore.Tests.Runtime.Libraries;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.IO.Abstractions.TestingHelpers;
using System.Text.Json;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// An edit of a declaration leaves the environment host with the model, the errors and the program that a new session given the same workspace has, for every
/// module and not only for the one that was edited: what the language server does not send again is what the edit cannot change.
/// </summary>
/// <remarks>
/// The edits go through the document lifecycle and the symbol sync of the language server into the host's own handler, in memory. What was not loaded again is
/// told by loading every module again, in the same host: nothing it says is to change. A new session is asked too, and it also tells what the host itself keeps
/// of an edit.
/// </remarks>
[TestClass]
public sealed class DeclarationEditAgreementTests
{
    // each edit is made when it is drawn, and taken back when it is drawn again; each is of its own words, so that any set of them can be made at once.
    // the rows that compare with a new session draw from the first ones only (ComparedWithANewSession), so that an edit added here changes none of them.
    private static readonly (string Module, string Old, string New)[] Edits =
    [
        ("Kinds", "Base As Long = 4", "Base As Long = 5"),
        ("Kinds", "Green", "Lime"),
        ("Kinds", "Factor2 As Long = 3", "Factor2 As Double = 3.5"),
        ("Kinds", "' a function here", "Public Function Left(ByVal Text As String, ByVal Count As Long) As String\r\nLeft = \"!\"\r\nEnd Function"),
        ("Kinds", "' a variable here", "Public Extra As Long"),
        ("Kinds", "' an unused name here", "Private Function Fo() As Long\r\nEnd Function"),
        ("Kinds", "' half a line here", "Private half As"),
        ("Kinds", "Twice = Base * 2", "Twice = Red * 2"),
        ("Kinds", "Public Const Factor2", "Private Const Factor2"),
        ("Records", "' a constant here", "Public Const Base As Long = 9"),
        ("Records", "Shade As Color", "Shade As Long"),
        ("Records", "X As Long", "X As Integer"),
        ("Records", "+ 1", "+ 2"),
        ("IShape", "Factor As Long", "Factor As Double"),
        ("IShape", "' a member here", "Public Sub Extra()\r\nEnd Sub"),
        ("Disc", "Resized(ByVal Size As Long)", "Resized(ByVal Size As String)"),
        ("Disc", "Public Property Get Radius", "Private Property Get Radius"),
        ("Disc", "' an attribute here", "Attribute Radius.VB_UserMemId = 0"),
        ("Disc", "Implements IShape", "' Implements IShape"),
        ("Watcher", "Last As Long", "Last As Integer"),
        ("Settings", "Offset As Long", "Offset As String"),
        ("Settings", "VB_PredeclaredId = True", "VB_PredeclaredId = False"),
        ("Native", "#Const Fast = 1", "#Const Fast = 0"),
        ("Native", "Long = Twice)", "Long = Base)"),
        ("Native", "() As Long", "() As LongPtr"),
        ("Program", "' a constant here", "Private Const Base As Long = 100"),
        ("Disc", "Private mRadius As Long", "Private mFirst As Date\r\nPublic Sub First()\r\nEnd Sub\r\nPrivate mRadius As Long"),
        ("Watcher", "Private WithEvents mDisc As Disc", "Private mBefore As String\r\nPrivate WithEvents mDisc As Disc"),
        ("Native", "ByVal Shade As Color", "ByRef Shade As Color"),
        ("Native", "Optional ByVal Count As Long", "Optional ByVal Unit As Long, Optional ByVal Count As Long"),
        ("Records", "Option Explicit", "Option Explicit\r\nOption Base 1"),
        ("Records", "Public Grid(1 To Twice)", "Public Tag As String * Base\r\nPublic Grid(1 To Twice)"),
        ("Kinds", "Option Explicit", "Option Explicit\r\nDefInt A-C"),
        ("Kinds", "Public Enum Color", "Public Enum [Color]"),
        ("Disc", "Public Property Let Radius", "Friend Property Let Radius"),
    ];

    private const int ComparedWithANewSession = 26;

    private static readonly (string Name, string Text)[] Modules =
    [
        ("IShape", ModuleWorkspace.ClassModule("IShape",
            "Option Explicit",
            "Public Property Get Area() As Double",
            "End Property",
            "Public Sub Resize(ByVal Factor As Long)",
            "End Sub",
            "' a member here")),
        ("Disc", ModuleWorkspace.ClassModule("Disc",
            "Option Explicit",
            "Implements IShape",
            "Public Event Resized(ByVal Size As Long)",
            "Private mRadius As Long",
            "Public Property Get Radius() As Long",
            "' an attribute here",
            "Radius = mRadius",
            "End Property",
            "Public Property Let Radius(ByVal Value As Long)",
            "mRadius = Value",
            "RaiseEvent Resized(Value)",
            "End Property",
            "Private Property Get IShape_Area() As Double",
            "IShape_Area = mRadius * Factor2",
            "End Property",
            "Private Sub IShape_Resize(ByVal Factor As Long)",
            "Radius = mRadius * Factor",
            "End Sub")),
        ("Watcher", ModuleWorkspace.ClassModule("Watcher",
            "Option Explicit",
            "Private WithEvents mDisc As Disc",
            "Public Last As Long",
            "Public Sub Watch(ByVal Item As Disc)",
            "Set mDisc = Item",
            "End Sub",
            "Private Sub mDisc_Resized(ByVal Size As Long)",
            "Last = Size + Settings.Offset",
            "End Sub")),
        ("Settings", ModuleWorkspace.ClassModule("Settings",
            "Attribute VB_PredeclaredId = True",
            "Option Explicit",
            "Public Offset As Long")),
        ("Kinds", ModuleWorkspace.StandardModule("Kinds",
            "Option Explicit",
            "Public Const Base As Long = 4",
            "Public Const Twice = Base * 2",
            "Public Const Factor2 As Long = 3",
            "' a variable here",
            "' half a line here",
            "Public Enum Color",
            "Red = 1",
            "Green",
            "Blue = Base + 2",
            "End Enum",
            "' an unused name here",
            "' a function here")),
        ("Records", ModuleWorkspace.StandardModule("Records",
            "Option Explicit",
            "' a constant here",
            "Public Type Point",
            "X As Long",
            "Shade As Color",
            "End Type",
            "Public Type Segment",
            "First As Point",
            "Last As Point",
            "End Type",
            "Public Grid(1 To Twice) As Point",
            "Public Function Length(ByRef Value As Segment) As Long",
            "Length = Value.Last.X - Value.First.X + 1",
            "End Function")),
        ("Native", ModuleWorkspace.StandardModule("Native",
            "Option Explicit",
            "#Const Fast = 1",
            "Public Declare PtrSafe Function Ticks Lib \"kernel32\" Alias \"GetTickCount\" () As Long",
            "#If Fast Then",
            "Public Const Speed As Long = 2",
            "#Else",
            "Public Const Speed As String = \"slow\"",
            "#End If",
            "Public Function Describe(ByVal Shade As Color, Optional ByVal Count As Long = Twice) As String",
            "Describe = Shade & \"x\" & Count",
            "End Function")),
        ("Caller", ModuleWorkspace.StandardModule("Caller",
            "Public Function Invoke(ByVal Target As Object) As Variant",
            "Invoke = CallByName(Target, \"Rad\" & \"ius\", VbGet)",
            "End Function",
            "Public Function Loose() As String",
            "Extra = Extra + 1",
            "Loose = Extra & Left(\"abc\", 1) & Speed",
            "End Function",
            "Public Function Quick() As Boolean",
            "Quick = Ticks() = 0",
            "End Function")),
        ("Program", ModuleWorkspace.StandardModule("Program",
            "Option Explicit",
            "' a constant here",
            "Public Sub Main()",
            "Dim Item As New Disc, Eye As New Watcher, Shape As IShape, Line As Segment",
            "Eye.Watch Item",
            "Item.Radius = Base",
            "Set Shape = Item",
            "Shape.Resize 2",
            "Line.Last.X = Item.Radius: Line.Last.Shade = Green",
            "Debug.Print Shape.Area; Eye.Last; Length(Line); Describe(Line.Last.Shade); UBound(Grid); Twice; Blue",
            "Debug.Print Loose(); Invoke(Item)",
            "End Sub",
            "Public Sub Defaults(ByVal Item As Disc)",
            "Dim Sum As Long",
            "Sum = Item + 1",
            "End Sub")),
    ];

    private static readonly EditedSample Sample = new(Modules, Edits, ComparedWithANewSession);

    // what the other tests compare is the errors and the program of a workspace that has none of the first, and prints.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task TheUneditedWorkspace_HasNoError_AndItsProgramPrints()
    {
        using var workspace = await EditedWorkspace.OpenAsync(Modules);
        var answers = await workspace.AnswersAsync();

        Assert.AreEqual(string.Empty, string.Join("\r\n", Modules.Select(module => answers[$"the errors of {module.Name}"]).Where(errors => errors.Length > 0)));

        StringAssert.Contains(answers["the program"], " 24  8  9 2x8 8  8  6 ");
        StringAssert.Contains(answers["the program"], "1a2 8 ");
    }

    // Caller counts in the variable the edit declares, which outlives a run: what is compared before and after a load is not to count the runs.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AskedTwice_WithNothingSentBetween_TheAnswersAreTheSame()
    {
        using var workspace = await EditedWorkspace.OpenAsync(Modules);
        var edit = Array.FindIndex(Edits, each => each.Old == "' a variable here");
        await workspace.EditAsync("Kinds", Sample.TextOf("Kinds", [edit]));

        Assert.IsNull(EditedSample.Difference(await workspace.AnswersAsync(), await workspace.AnswersAsync()));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    [DataRow(5)]
    public Task AfterEachEdit_EveryModuleIsAsANewSessionHasIt(int seed) => Sample.AgreeAsync(seed, edits: 3, withNew: true);

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    [DataRow(5)]
    public Task AfterRandomEdits_LoadingEveryModuleAgain_ChangesNothing(int seed) => Sample.AgreeAsync(seed, edits: 4, withNew: false);

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AfterThousandsOfRandomEdits_LoadingEveryModuleAgain_ChangesNothing()
    {
        for (var seed = 100; seed < 500; seed++)
        {
            await Sample.AgreeAsync(seed, edits: 1 + seed % 12, withNew: false);
        }
    }

    // each edit, made and taken back, alone: a failure names the one that is not followed.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task EachEditMadeAndTakenBack_LoadingEveryModuleAgain_ChangesNothing()
    {
        var failures = new List<string>();
        for (var edit = 0; edit < Edits.Length; edit++)
        {
            foreach (var made in new[] { true, false })
            {
                using var workspace = await EditedWorkspace.OpenAsync(Modules);
                await workspace.EditAsync(Edits[edit].Module, Sample.TextOf(Edits[edit].Module, [edit]));
                if (!made)
                {
                    await workspace.EditAsync(Edits[edit].Module, Sample.TextOf(Edits[edit].Module, []));
                }

                if (await EditedSample.DifferenceOnceLoadedAgainAsync(workspace) is { } difference)
                {
                    failures.Add($"{Edits[edit]} {(made ? "made" : "taken back")}: {difference}");
                }
            }
        }

        Assert.IsEmpty(failures, string.Join("\r\n", failures));
    }

    // the modules whose code is loaded again when an edit is made, and when it is taken back: the module that is edited, those that write a name that changed or
    // the name of a declaration made of one, those that implement a changed interface, and Caller, which calls a member by a name it makes when it runs.
    [TestMethod]
    [DataRow("+ 1", "Records", DisplayName = "a statement, which declares nothing")]
    public Task OnlyTheModulesAnEditCanReach_AreLoadedAgain(string old, string loaded) => OnlyTheseAreLoadedAgainAsync(old, loaded);

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("' an unused name here", "Caller Kinds", DisplayName = "a new name nobody writes")]
    [DataRow("' a variable here", "Caller Kinds", DisplayName = "a new name a module writes without declaring it")]
    [DataRow("Factor2 As Long = 3", "Caller Disc Kinds", DisplayName = "a constant's type and value")]
    [DataRow("Base As Long = 4", "Caller Kinds Native Program Records Watcher", DisplayName = "a constant that constants, an enumeration, records and an array are made of")]
    [DataRow("X As Long", "Caller Native Program Records Watcher", DisplayName = "a field of a record that is in another record")]
    [DataRow("Resized(ByVal Size As Long)", "Caller Disc Watcher", DisplayName = "an event, which its handler names after an underscore")]
    [DataRow("Factor As Long", "Caller Disc IShape Program", DisplayName = "a member of an interface")]
    [DataRow("' a member here", "Caller Disc IShape", DisplayName = "a new member of an interface, which the class that lacks it does not write")]
    [DataRow("' an attribute here", "Caller Disc IShape Kinds Native Program Records Settings Watcher", DisplayName = "a default member, which code reaches without its name")]
    [DataRow("Implements IShape", "Caller Disc IShape Kinds Native Program Records Settings Watcher", DisplayName = "what a class implements")]
    [DataRow("VB_PredeclaredId = True", "Caller Disc IShape Kinds Native Program Records Settings Watcher", DisplayName = "an attribute of a module")]
    [DataRow("#Const Fast = 1", "Caller Disc IShape Kinds Native Program Records Settings Watcher", DisplayName = "a directive")]
    public Task OnlyTheModulesEachKindOfEditCanReach_AreLoadedAgain(string old, string loaded) => OnlyTheseAreLoadedAgainAsync(old, loaded);

    private static async Task OnlyTheseAreLoadedAgainAsync(string old, string loaded)
    {
        var edit = Array.FindIndex(Edits, each => each.Old == old);
        using var workspace = await EditedWorkspace.OpenAsync(Modules);

        await workspace.EditAsync(Edits[edit].Module, Sample.TextOf(Edits[edit].Module, [edit]));
        Assert.AreEqual(loaded, string.Join(' ', workspace.Loaded.Distinct().Order(StringComparer.Ordinal)), "made");

        await workspace.EditAsync(Edits[edit].Module, Sample.TextOf(Edits[edit].Module, []));
        Assert.AreEqual(loaded, string.Join(' ', workspace.Loaded.Distinct().Order(StringComparer.Ordinal)), "taken back");
    }

    // what the host allocates for one new name in a workspace of forty small modules, against the load of every module: the count of bytes is written out, and
    // the modules asked for are what is asserted, since other tests allocate in the same process.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ANewNameInAWorkspaceOfFortyModules_LoadsOneModule()
    {
        var modules = Enumerable.Range(1, 40).Select(number => ("Part" + number, ModuleWorkspace.StandardModule("Part" + number,
            [
                "Option Explicit",
                $"Public Total{number} As Long",
                "' a name here",
                .. Enumerable.Range(1, 20).SelectMany(each => new[]
                {
                    $"Public Function Sum{number}x{each}(ByVal Count As Long) As Long",
                    "Dim Index As Long",
                    "For Index = 1 To Count",
                    $"Total{number} = Total{number} + Index * {each}",
                    "Next",
                    $"Sum{number}x{each} = Total{number}",
                    "End Function",
                }),
            ]))).Append(("Program", ModuleWorkspace.StandardModule("Program", "Public Sub Main()", "Debug.Print Sum1x1(3)", "End Sub"))).ToArray();
        using var workspace = await EditedWorkspace.OpenAsync(modules);

        // the first edit opens the document too: read the ones after it.
        foreach (var name in new[] { "Fresh", "Fresher", "Freshest" })
        {
            var before = GC.GetTotalAllocatedBytes(precise: true);
            await workspace.EditAsync("Part7", modules[6].Item2.Replace("' a name here", $"Public {name} As Long", StringComparison.Ordinal));
            TestContext.WriteLine($"{name}: {GC.GetTotalAllocatedBytes(precise: true) - before:N0} bytes in all, {workspace.CodeBytes:N0} for the code of {workspace.Loaded.Count} modules");
            CollectionAssert.AreEqual(new[] { "Part7" }, workspace.Loaded.Distinct().ToArray());
        }
    }

    public TestContext TestContext { get; set; } = null!;

    // an edit taken back while the others are being loaded against it: some have been, and some have not.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AnEditTakenBackAtAnyMomentOfItsSync_LoadingEveryModuleAgain_ChangesNothing()
    {
        foreach (var old in new[] { "Factor2 As Long = 3", "X As Long", "Resized(ByVal Size As Long)", "' a variable here" })
        {
            var edit = Array.FindIndex(Edits, each => each.Old == old);
            for (var after = 1; after <= 3 * Modules.Length + 2; after++)
            {
                using var workspace = await EditedWorkspace.OpenAsync(Modules);
                await workspace.EditAsync(Edits[edit].Module, Sample.TextOf(Edits[edit].Module, [edit]), Sample.TextOf(Edits[edit].Module, []), after);
                Assert.IsNull(await EditedSample.DifferenceOnceLoadedAgainAsync(workspace), $"{old}, taken back after {after} requests");
            }
        }
    }

}

/// <summary>
/// A workspace, and the edits that are made in it: each is made when it is drawn, and taken back when it is drawn again.
/// </summary>
/// <param name="Modules">The modules, by name; a form's document is one named as its file is (<c>Board.xaml</c>).</param>
/// <param name="Edits">The edits.</param>
/// <param name="ComparedWithANewSession">How many of the edits, the first ones, the rows that compare with a new session draw from.</param>
/// <param name="Library">The library the project references, when it references one.</param>
internal sealed record class EditedSample(
    (string Name, string Text)[] Modules, (string Module, string Old, string New)[] Edits, int ComparedWithANewSession, LibraryDescription? Library = null)
{
    public Task<EditedWorkspace> OpenAsync() => EditedWorkspace.OpenAsync(Modules, Library);

    public async Task AgreeAsync(int seed, int edits, bool withNew)
    {
        var random = new Random(seed);
        var drawn = withNew ? ComparedWithANewSession : Edits.Length;
        using var workspace = await OpenAsync();
        var made = new SortedSet<int>();
        var said = new List<string>();
        for (var step = 0; step < edits; step++)
        {
            var edit = random.Next(drawn);
            var module = Edits[edit].Module;
            Toggle(edit);
            var text = TextOf(module, made);

            // one edit in three is followed by another of the same module while the others are being defined and loaded against it, which stops that.
            var same = Enumerable.Range(0, drawn).Where(other => Edits[other].Module == module).ToArray();
            string? next = null;
            var after = 0;
            if (random.Next(3) == 0)
            {
                after = random.Next(1, 3 * Modules.Length);
                Toggle(same[random.Next(same.Length)]);
                next = TextOf(module, made);
                said[^1] += $" (stops the one before after {after} requests)";
            }

            await workspace.EditAsync(module, text, next, after);
            if ((withNew ? await DifferenceFromANewSessionAsync(workspace) : null) is { } difference)
            {
                Assert.Fail($"seed {seed}: {string.Join(", then ", said)}: {difference}");
            }
        }

        // once, at the end: loading every module leaves nothing of what the edits before did not load.
        if (!withNew && await DifferenceOnceLoadedAgainAsync(workspace) is { } stale)
        {
            Assert.Fail($"seed {seed}: {string.Join(", then ", said)}: {stale}");
        }

        void Toggle(int edit)
        {
            var taken = made.Remove(edit);
            if (!taken)
            {
                made.Add(edit);
            }

            said.Add($"{(taken ? "take back" : "make")} {Edits[edit]}");
        }
    }

    public string TextOf(string module, IEnumerable<int> made)
        => made.Where(edit => Edits[edit].Module == module)
            .Aggregate(Modules.Single(each => each.Name == module).Text, (text, edit) => text.Replace(Edits[edit].Old, Edits[edit].New, StringComparison.Ordinal));

    // what the edited workspace has otherwise than a new session given the same text; null when nothing is.
    public async Task<string?> DifferenceFromANewSessionAsync(EditedWorkspace edited)
    {
        using var fresh = await EditedWorkspace.OpenAsync(edited.Texts, Library);
        return Difference(await edited.AnswersAsync(), await fresh.AnswersAsync());
    }

    public static async Task<string?> DifferenceOnceLoadedAgainAsync(EditedWorkspace edited)
    {
        var actual = await edited.AnswersAsync();
        await edited.LoadEveryModuleAsync();
        return Difference(actual, await edited.AnswersAsync());
    }

    public static string? Difference(Dictionary<string, string> actual, Dictionary<string, string> expected)
    {
        foreach (var (what, answer) in expected)
        {
            var found = actual.GetValueOrDefault(what, "nothing");
            if (found != answer)
            {
                var at = found.Zip(answer).TakeWhile(pair => pair.First == pair.Second).Count();
                string Around(string text) => text[Math.Max(0, at - 250)..Math.Min(text.Length, at + 150)];
                return $"{what}\r\n  has      {Around(found)}\r\n  expected {Around(answer)}";
            }
        }

        return null;
    }
}

/// <summary>
/// A workspace the language server's lifecycle and symbol sync bring to a host's own handler, in memory: what is edited in one is what an editor edits.
/// </summary>
internal sealed class EditedWorkspace : IDisposable
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-edited-ws");
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(5);

    private readonly (string Name, string Text)[] _modules;
    private readonly EnvironmentSessionProvider _provider;
    private readonly WorkspaceDocumentService _documents;
    private readonly DocumentLifecycleService _lifecycle;
    private readonly SymbolSyncService _symbols;
    private readonly OpenFormDocuments _openForms = new(NullLogger<OpenFormDocuments>.Instance);
    private readonly ConcurrentDictionary<Uri, (int Version, ReadOnlyMemory<byte> Companion, ModuleParseResult Parse)> _parses = new();
    private readonly ConcurrentDictionary<string, IReadOnlyList<string>> _codeErrors = new();
    private readonly HashSet<string> _opened = [];
    private int _version = 1;
    private int _requests;
    private Func<int, Task>? _onRequest;

    /// <summary>
    /// The modules whose code the host was asked to load, in order, since the last edit began.
    /// </summary>
    public ConcurrentQueue<string> Loaded { get; } = new();

    /// <summary>
    /// What the process allocated while the host loaded that code.
    /// </summary>
    public long CodeBytes { get; private set; }

    public IReadOnlyList<(string Name, string Text)> Texts => _modules;

    private EditedWorkspace(IReadOnlyList<(string Name, string Text)> modules, LibraryDescription? library)
    {
        _modules = [.. modules];
        var source = library is null ? null : new InMemoryLibrarySource(library);
        var files = new MockFileSystem();
        files.AddDirectory(Root);
        var project = new ProjectFile(Root, new RDCoreProject
        {
            Name = "Project1",
            Modules = [.. modules.Where(module => !IsForms(module.Name)).Select(module => new RDCoreModule { RelativeUri = FileOf(module) })],
            References = library is null ? [] : [new RDCoreReference { Name = library.Name }],
        });
        files.AddFile(Path.Combine(Root, ProjectFile.FileName), new MockFileData(JsonSerializer.Serialize(project)));
        foreach (var module in modules)
        {
            files.AddFile(Path.Combine(Root, FileOf(module)), new MockFileData(module.Text));
        }

        _provider = new EnvironmentSessionProvider(
            new RuntimeEnvironmentProfile(Is64Bit: true, 0, 1252, false, ExecutionEngine: SdkEnvironmentOptions.DefaultExecutionEngine),
            files, NullLogger<EnvironmentSessionProvider>.Instance, source, null, sessionFileSystem: files);
        _provider.Compose(project.ProjectInfo, SymbolUri.Root(Root));

        _documents = new WorkspaceDocumentService(
            new DocumentStateProvider(NullLogger<DocumentStateProvider>.Instance), NullLogger<WorkspaceDocumentService>.Instance, files.Path, files.File,
            openForms: _openForms);
        _documents.Initialize(Root);

        var parsing = Substitute.For<IParsingClientService>();
        parsing.ParseDocumentAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>()).Returns(call => Task.FromResult(Parse(call.Arg<Uri>())));
        parsing.TryGetCached(Arg.Any<Uri>(), out Arg.Any<ModuleParseResult>()).Returns(call =>
        {
            var found = _parses.TryGetValue((Uri)call[0], out var parsed);
            call[1] = parsed.Parse;
            return found;
        });
        parsing.TryGetCached(Arg.Any<Uri>(), Arg.Any<int>(), out Arg.Any<ModuleParseResult>()).Returns(call =>
        {
            var found = _parses.TryGetValue((Uri)call[0], out var parsed) && parsed.Version == (int)call[1];
            call[2] = parsed.Parse;
            return found;
        });
        parsing.When(service => service.Invalidate(Arg.Any<Uri>())).Do(call => _parses.TryRemove(call.Arg<Uri>(), out _));

        var host = Substitute.For<IRDCoreClientApp>();
        host.WaitForReadyAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var provided = new PlatformInitializeResult { Provided = [nameof(DefineSymbols)] };
        host.PlatformInfo.Returns(provided);
        host.SendRequestAsync<DefineSymbolsParams, DefineSymbolsResult>(Arg.Any<DefineSymbolsParams>(), Arg.Any<CancellationToken>())
            .Returns(call => DefineAsync(call.Arg<DefineSymbolsParams>()));
        var orchestration = Substitute.For<IPlatformOrchestrationService>();
        orchestration.RuntimeEnvironment.Returns(host);

        var options = Options.Create(new SdkAppOptions());
        var projects = OneProject.Registry();
        IReferencedLibraryService libraries = new SymbolSyncServiceTests.NoLibraries();
        if (source is not null)
        {
            var file = Substitute.For<IProjectFileService>();
            file.Project.Returns(project);
            libraries = new ReferencedLibraryService(file, source, options, NullLogger<ReferencedLibraryService>.Instance);
        }

        _symbols = new SymbolSyncService(orchestration, parsing, _documents, new IntrinsicSymbolResolver(), options, NullLogger<SymbolSyncService>.Instance,
            projects, OneProject.Composer(_documents, parsing, libraries, options, projects));
        _lifecycle = new DocumentLifecycleService(_documents, parsing, _symbols, Substitute.For<IDocumentDiagnosticsService>(),
            Substitute.For<IDiagnosticsPublisher>(), Substitute.For<IWorkspaceRefresh>(), NullLogger<DocumentLifecycleService>.Instance, TimeSpan.Zero);
    }

    public static async Task<EditedWorkspace> OpenAsync(IReadOnlyList<(string Name, string Text)> modules, LibraryDescription? library = null)
    {
        var workspace = new EditedWorkspace(modules, library);
        foreach (var module in modules.Where(module => !IsForms(module.Name)))
        {
            workspace._documents.Open(workspace.UriOf(module), module.Text, 1);
            workspace.Parse(workspace.UriOf(module));
        }

        Assert.IsTrue(await workspace._symbols.SyncWorkspaceAsync(CancellationToken.None));
        return workspace;
    }

    /// <summary>
    /// Gives a module another text, and waits until the host has what follows from it.
    /// </summary>
    /// <param name="name">The module.</param>
    /// <param name="text">Its text.</param>
    /// <param name="next">The text it is given while the first is still being brought to the host, once that many requests were sent.</param>
    /// <param name="after">How many requests are sent before <paramref name="next"/>; it is given once the first text is brought when fewer are.</param>
    public async Task EditAsync(string name, string text, string? next = null, int after = 0)
    {
        var index = Array.FindIndex(_modules, module => module.Name == name);
        var uri = UriOf(_modules[index]);
        var refreshed = IsForms(name) ? UriOf(_modules.Single(module => module.Name + FormDesigner.RDFormsDocumentExtension == name)) : uri;
        if (_opened.Add(name))
        {
            if (IsForms(name))
            {
                _openForms.Opened(DocumentUri.From(uri), _modules[index].Text, _version);
                _lifecycle.FormDocumentChanged(uri);
            }
            else
            {
                _lifecycle.Opened(uri, _modules[index].Text, _version);
            }

            await RefreshedAsync(refreshed);
        }

        Loaded.Clear();
        CodeBytes = 0;
        _requests = 0;
        var given = next is null;
        void Give(string edited)
        {
            _modules[index].Text = edited;
            if (IsForms(name))
            {
                _openForms.Changed(DocumentUri.From(uri), ++_version, [new TextDocumentContentChangeEvent { Text = edited }]);
                _lifecycle.FormDocumentChanged(uri, isEdit: true);
                return;
            }

            Assert.AreEqual(DocumentChangeOutcome.Applied, _lifecycle.Changed(uri, ++_version, [new TextDocumentContentChangeEvent { Text = edited }]));
        }

        _onRequest = sent =>
        {
            if (!given && sent == after)
            {
                given = true;
                Give(next!);
            }

            return Task.CompletedTask;
        };
        Give(text);
        await RefreshedAsync(refreshed);
        if (!given)
        {
            given = true;
            Give(next!);
            await RefreshedAsync(refreshed);
        }

        _onRequest = null;
    }

    /// <summary>
    /// Has every module defined and loaded again, as a workspace that is loaded again is.
    /// </summary>
    public async Task LoadEveryModuleAsync()
    {
        Loaded.Clear();
        Assert.IsTrue(await _symbols.SyncWorkspaceAsync(CancellationToken.None, replace: true));
        Assert.AreEqual(_modules.Count(module => !IsForms(module.Name)), Loaded.Distinct().Count());
    }

    // the refresh of the text the module has now: one that ends superseded leaves the wait to the one that superseded it.
    private async Task RefreshedAsync(Uri uri)
    {
        Task refreshed;
        do
        {
            refreshed = _lifecycle.WhenRefreshedAsync(uri);
            await refreshed.WaitAsync(Patience);
        }
        while (refreshed != _lifecycle.WhenRefreshedAsync(uri));
    }

    /// <summary>
    /// What the host says of the workspace: each module's model, what each module's code failed to load with, and what the program prints.
    /// </summary>
    public async Task<Dictionary<string, string>> AnswersAsync()
    {
        // a form that was only drawn otherwise is sent before something runs.
        await _symbols.SyncDeferredAsync(CancellationToken.None);

        var answers = new Dictionary<string, string>();
        foreach (var module in _modules)
        {
            answers[$"the errors of {module.Name}"] = string.Join("; ", _codeErrors.GetValueOrDefault(module.Name, []));
        }

        foreach (var module in (await ModuleWorkspace.SemanticsAsync(_provider)).Modules)
        {
            answers[$"the model of {SymbolUri.ModuleNameOf(module.Module)}"] = PlatformJson.Serialize(module with
            {
                // in the order of their names: the session has them in the order they were defined in, and one that was added comes last.
                Declarations = [.. module.Declarations.OrderBy(declaration => $"{declaration.Symbol} {declaration.Kind}", StringComparer.Ordinal)
                    .Select(declaration => declaration.DeclaredClasses is not { IsDefaultOrEmpty: false } classes ? declaration : declaration with
                    {
                        DeclaredClasses = classes.Select(each => each with { Members = [.. each.Members.OrderBy(member => member.Name, StringComparer.Ordinal)] })
                            .ToImmutableArray(),
                    })],
            });
        }

        if (_codeErrors.Values.All(errors => errors.Count == 0))
        {
            var program = UriOf(_modules.Single(module => module.Name == "Program"));
            var result = await new HostExecuteHandler(_provider, Substitute.For<IErrorDetailsRecorder>(), NullLogger<HostExecuteHandler>.Instance)
                .Handle(new HostExecuteParams
                {
                    Json = PlatformJson.Serialize(new HostExecutePayload(SymbolUri.Module(SymbolUri.Root(Root), "Program"), _parses[program].Parse)),
                    ModuleName = "Program",
                    EntryPoint = "Main",
                }, CancellationToken.None);
            answers["the program"] = $"{result.Outcome} {result.ErrorMessage} {string.Join("|", result.Output)}";

            // after the run and not before it: this one is given the storage as the edits left it, and the next one nothing of this one.
            SessionWipe.End(_provider.Session);
        }

        return answers;
    }

    private async Task<DefineSymbolsResult> DefineAsync(DefineSymbolsParams request)
    {
        if (request.CodeOnly)
        {
            Loaded.Enqueue(request.ModuleName);
        }

        var before = GC.GetTotalAllocatedBytes();
        var result = await Handler().Handle(Wire.RoundTrip(request), CancellationToken.None);
        if (request.CodeOnly)
        {
            CodeBytes += GC.GetTotalAllocatedBytes() - before;
            _codeErrors[request.ModuleName] = result.CodeErrors;
        }

        if (_onRequest is { } onRequest)
        {
            await onRequest(++_requests);
        }

        return result;
    }

    private DefineSymbolsHandler Handler()
        => new(_provider, Substitute.For<IProjectAnalysisSessions>(), Substitute.For<IErrorDetailsRecorder>(), NullLogger<DefineSymbolsHandler>.Instance);

    // as the language server does (MS-VBAL §3.4): a module whose blocks a #If branch splits is read from its live lines.
    private ModuleParseResult Parse(Uri uri)
    {
        Assert.IsTrue(_documents.TryGetDocument(uri, out var document));
        if (_parses.TryGetValue(uri, out var cached) && cached.Version == document.Version && cached.Companion.Equals(document.Companion))
        {
            return cached.Parse;
        }

        var parse = Handler().Chosen(new ModuleParser().Parse(uri, document.Text), document.Text, text => new ModuleParser().Parse(uri, text));
        if (FormDesigner.Read(document.RelativePath, document.Text, document.Companion, out _) is { } designer)
        {
            parse = parse with { Designer = designer };
        }

        _parses[uri] = (document.Version, document.Companion, parse);
        return parse;
    }

    // a form's document is named as its file is, and is not a module.
    private static bool IsForms(string name) => name.EndsWith(FormDesigner.RDFormsDocumentExtension, StringComparison.Ordinal);

    private string FileOf((string Name, string Text) module)
        => IsForms(module.Name) ? module.Name
            : module.Name + (_modules.Any(each => each.Name == module.Name + FormDesigner.RDFormsDocumentExtension) ? ".rdform"
                : module.Text.StartsWith("VERSION", StringComparison.Ordinal) ? ".cls" : ".bas");

    // spelled as the workspace spells it, since a location says its document as it was spelled.
    private Uri UriOf((string Name, string Text) module) => new(new Uri(Path.Combine(Root, FileOf(module))).AbsoluteUri);

    public void Dispose() => _provider.Dispose();
}
