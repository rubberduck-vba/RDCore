using RDCore.Runtime.Composer;
using RDCore.Runtime.Hosting;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Platform;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Hosting;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Workspace;
using RDCore.Tests.Cli;
using System.Text.Json.Nodes;
using static RDCore.Tests.Composer.ComposedProject;

namespace RDCore.Tests.Hosting;

/// <summary>
/// A host's program that references a library of an extension (<see cref="ProbeLibrary"/>): composed from its files or loaded from its composition, its
/// machines call the library's provider, which the host gives (<see cref="ComposedProgramOptions.ExtensionLibraries"/>); a call of the invocation names
/// the library's standard module as <c>Library.Module</c>; and a composition whose host does not give the library is refused.
/// </summary>
[TestClass]
public sealed class ExtensionLibraryHostTests
{
    // a cap on a hang, not a budget: each wait is on the invocation itself.
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(2);

    private string _root = string.Empty;
    private string _host = string.Empty;

    [TestInitialize]
    public void CreateFolders() => (_root, _host) = (NewFolder(), NewFolder());

    [TestCleanup]
    public void DeleteFolders()
    {
        Directory.Delete(_root, recursive: true);
        Directory.Delete(_host, recursive: true);
    }

    // the program compares text without case (MS-VBAL §5.6.9.5) through the library, which compares as the code that calls it does. Hooks says what
    // the program's class is of the library's interfaces (MS-VBAL §5.6.7), and what its implementation answers through a variable of the interface.
    private static readonly string Program = ModuleWorkspace.StandardModule("Program",
        "Option Compare Text",
        "Public Function Same(ByVal Left As String, ByVal Right As String) As Boolean",
        "Same = Probe.SameText(Left, Right)",
        "End Function",
        "Public Function Hooks() As String",
        "Dim c As New Controller",
        "Dim h As Probe.IHook",
        "Set h = c",
        "Hooks = (TypeOf c Is Probe.IHook) & \":\" & (TypeOf c Is Probe.IMarker) & \":\" & (h.Check(\"go\") Is Nothing) & \":\" _",
        "    & (h.Check(\"stop\") Is Nothing)",
        "End Function",
        "Public Function MadePoint(ByVal Label As String) As Object",
        "Set MadePoint = Probe.MakePoint(Label)",
        "End Function");

    // MS-VBAL §5.2.4.2: a class of the program that implements the library's interfaces, the one with a member and the one with none. Its hook answers
    // for Hello when it is asked to stop.
    private static readonly string Controller = ModuleWorkspace.ClassModule("Controller",
        "Implements Probe.IHook",
        "Implements Probe.IMarker",
        "Private Function IHook_Check(ByVal Name As String) As Object",
        "If Name = \"stop\" Then Set IHook_Check = New Answer Else Set IHook_Check = Nothing",
        "End Function",
        "Public Function Hello() As String",
        "Hello = \"hello\"",
        "End Function");

    private static readonly string Answer = ModuleWorkspace.ClassModule("Answer",
        "Public Property Get Text() As String",
        "Text = \"answered\"",
        "End Property");

    // the project, which references the library, and the description of the library in a folder of its own: the project's folder.
    private string WriteProject()
    {
        File.WriteAllText(Path.Combine(_root, "Program.bas"), Program);
        File.WriteAllText(Path.Combine(_root, "Controller.cls"), Controller);
        File.WriteAllText(Path.Combine(_root, "Answer.cls"), Answer);
        File.WriteAllText(Path.Combine(_root, ProjectFile.FileName), $$"""
            { "Version": "1.3", "ProjectInfo": { "Name": "App", "Modules": [ { "RelativeUri": "Program.bas" }, { "RelativeUri": "Controller.cls" },
              { "RelativeUri": "Answer.cls" } ], "References": [ { "Name": "{{ProbeLibrary.Name}}" } ] } }
            """);
        var symbols = Directory.CreateDirectory(Path.Combine(_root, "symbols")).FullName;
        File.WriteAllText(Path.Combine(symbols, ProbeLibrary.Name + ".json"), LibraryJson.Write(ProbeLibrary.Description));
        return _root;
    }

    private string Symbols => Path.Combine(_root, "symbols");

    private static ProgramInvocation Same(string left, string right)
        => new("Program", "Same", new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
        {
            ["Left"] = JsonValue.Create(left),
            ["Right"] = JsonValue.Create(right),
        });

    // the composition rdc compose writes of the project, with the library's description beside it, as rdc compose writes it.
    private async Task<(ProgramCompositionImage Image, string File)> WriteCompositionAsync()
    {
        var options = new ProgramCompositionOptions { LibrariesFolder = Symbols, ExtensionLibraries = new ProbeLibrary().Loaded };
        var composed = await ProgramComposer.ComposeImageAsync(WriteProject(), options, default);
        await composed.Loaded.DisposeAsync();
        var file = Path.Combine(_host, "App" + ComposedProgramFile.Extension);
        await File.WriteAllTextAsync(file, composed.Image.ToJson());
        var symbols = Directory.CreateDirectory(Path.Combine(_host, PlatformEnvironment.SymbolsDirectory)).FullName;
        foreach (var library in composed.Libraries)
        {
            File.WriteAllText(Path.Combine(symbols, library.Name + ".json"), LibraryJson.Write(library));
        }

        return (composed.Image, file);
    }

    [TestMethod]
    public async Task AProgramComposedFromItsFiles_CallsTheLibraryOfAnExtension()
    {
        var options = new ProgramCompositionOptions { LibrariesFolder = Symbols, ExtensionLibraries = new ProbeLibrary().Loaded };
        await using var program = await ProgramComposer.ComposeAsync(WriteProject(), options);
        await using var machine = await program.CreateMachineAsync(default);

        var result = await machine.InvokeAsync(Same("duck", "DUCK"), default).WaitAsync(Patience);

        Assert.AreEqual(ExecutionOutcome.Completed, result.Outcome, result.ErrorMessage);
        Assert.AreEqual("true", result.Value?.ToJsonString());
    }

    // the composition names the library, which is not in the platform: the host that loads it gives the library's code, and its machines call it.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ALoadedComposition_NamesTheLibraryOfAnExtension_AndCallsTheOneItsHostGives()
    {
        var (image, file) = await WriteCompositionAsync();

        await using var program = await ComposedProgramFile.LoadAsync(file, new ComposedProgramOptions { ExtensionLibraries = new ProbeLibrary().Loaded });
        await using var machine = await program.CreateMachineAsync(default);
        var result = await machine.InvokeAsync(Same("duck", "DUCK"), default).WaitAsync(Patience);

        CollectionAssert.AreEqual(new[] { ProbeLibrary.Name }, image.ExtensionLibraries.ToArray());
        Assert.AreEqual(ExecutionOutcome.Completed, result.Outcome, result.ErrorMessage);
        Assert.AreEqual("true", result.Value?.ToJsonString());
    }

    // its machines could not make the library's calls: the composition is refused when it is loaded, before any of them runs, naming the library.
    [TestMethod]
    public async Task ALoadedComposition_WhoseHostDoesNotGiveTheLibraryOfAnExtension_IsRefused_NamingIt()
    {
        var (_, file) = await WriteCompositionAsync();

        var refused = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => ComposedProgramFile.LoadAsync(file));

        StringAssert.Contains(refused.Message, $"'{ProbeLibrary.Name}'");
    }

    // a result call of the invocation names the library's standard module as Library.Module, and its provider answers it: the run's value is its value.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ACallOfTheInvocation_OfAStandardModuleOfTheLibraryOfAnExtension_IsAnsweredByItsProvider()
    {
        var (_, file) = await WriteCompositionAsync();
        await using var program = await ComposedProgramFile.LoadAsync(file, new ComposedProgramOptions { ExtensionLibraries = new ProbeLibrary().Loaded });
        await using var machine = await program.CreateMachineAsync(default);

        var invocation = Same("duck", "goose") with
        {
            ResultCalls =
            [
                new ProgramCall("same", $"{ProbeLibrary.Name}.Probe", "SameText",
                    [new ProgramValueArgument("Left", JsonValue.Create("duck")), new ProgramValueArgument("Right", JsonValue.Create("duck"))]),
            ],
        };
        var result = await machine.InvokeAsync(invocation, default).WaitAsync(Patience);

        Assert.AreEqual(ExecutionOutcome.Completed, result.Outcome, result.ErrorMessage);
        Assert.AreEqual("true", result.Value?.ToJsonString());
    }

    // MS-VBAL §5.2.4.2, §5.6.7: the class implements both of the library's interfaces, TypeOf says so, and a call through a variable of the interface
    // runs the class's implementation, which the library's provider is not asked for.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AClassOfTheProgram_ImplementsTheInterfacesOfTheLibraryOfAnExtension()
    {
        var (_, file) = await WriteCompositionAsync();
        await using var program = await ComposedProgramFile.LoadAsync(file, new ComposedProgramOptions { ExtensionLibraries = new ProbeLibrary().Loaded });
        await using var machine = await program.CreateMachineAsync(default);

        var result = await machine.InvokeAsync(
            new ProgramInvocation("Program", "Hooks", new Dictionary<string, JsonNode?>(StringComparer.Ordinal)), default).WaitAsync(Patience);

        Assert.AreEqual(ExecutionOutcome.Completed, result.Outcome, result.ErrorMessage);
        Assert.AreEqual("\"True:True:True:False\"", result.Value?.ToJsonString());
    }

    // a machine made after the first loads the program's code without checking it again: its code binds the library's names and implements its interfaces
    // as the first machine's does.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AMachineAfterTheFirst_CallsTheLibraryOfAnExtension_AndImplementsItsInterfaces_AsTheFirstDoes()
    {
        var (_, file) = await WriteCompositionAsync();
        await using var program = await ComposedProgramFile.LoadAsync(file, new ComposedProgramOptions { ExtensionLibraries = new ProbeLibrary().Loaded });
        var hooks = new ProgramInvocation("Program", "Hooks", new Dictionary<string, JsonNode?>(StringComparer.Ordinal));

        var answers = new List<string?>();
        for (var made = 0; made < 2; made++)
        {
            await using var machine = await program.CreateMachineAsync(default);
            foreach (var invocation in new[] { Same("duck", "DUCK"), hooks })
            {
                var result = await machine.InvokeAsync(invocation, default).WaitAsync(Patience);
                Assert.AreEqual(ExecutionOutcome.Completed, result.Outcome, result.ErrorMessage);
                answers.Add(result.Value?.ToJsonString());
            }
        }

        CollectionAssert.AreEqual(new[] { "true", "\"True:True:True:False\"", "true", "\"True:True:True:False\"" }, answers);
    }

    // an object the library made is the JSON object of the Property Gets its library describes, each answered by the library's provider, an object among
    // them converted as its own is, and Nothing as null; its method is not called.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AnObjectOfTheLibraryOfAnExtension_IsTheJsonObjectOfItsPropertyGets()
    {
        var (_, file) = await WriteCompositionAsync();
        await using var program = await ComposedProgramFile.LoadAsync(file, new ComposedProgramOptions { ExtensionLibraries = new ProbeLibrary().Loaded });
        await using var machine = await program.CreateMachineAsync(default);

        var result = await machine.InvokeAsync(new ProgramInvocation("Program", "MadePoint", new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
        {
            ["Label"] = JsonValue.Create("duck"),
        }), default).WaitAsync(Patience);

        Assert.AreEqual(ExecutionOutcome.Completed, result.Outcome, result.ErrorMessage);
        Assert.AreEqual("""{"Label":"duck","Size":4,"Next":{"Label":"next","Size":4,"Next":null}}""", result.Value?.ToJsonString());
    }

    // a hook of the invocation names the library's interface: the class's implementation runs before its procedure, and an object it returns answers for
    // the procedure, as the run's value; Nothing lets the procedure run.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("go", "\"hello\"", DisplayName = "Nothing: the procedure runs")]
    [DataRow("stop", "{\"Text\":\"answered\"}", DisplayName = "an object: it answers for the procedure")]
    public async Task AHookOfTheInvocation_OnAnInterfaceOfTheLibraryOfAnExtension_RunsTheClasssImplementation(string name, string expected)
    {
        var (_, file) = await WriteCompositionAsync();
        await using var program = await ComposedProgramFile.LoadAsync(file, new ComposedProgramOptions { ExtensionLibraries = new ProbeLibrary().Loaded });
        await using var machine = await program.CreateMachineAsync(default);

        var invocation = new ProgramInvocation("Controller", "Hello", new Dictionary<string, JsonNode?>(StringComparer.Ordinal))
        {
            BeforeProcedure = new ProgramHookCall($"{ProbeLibrary.Name}.IHook", "Check", [new ProgramValueArgument("Name", JsonValue.Create(name))]),
        };
        var result = await machine.InvokeAsync(invocation, default).WaitAsync(Patience);

        Assert.AreEqual(ExecutionOutcome.Completed, result.Outcome, result.ErrorMessage);
        Assert.AreEqual(expected, result.Value?.ToJsonString());
    }
}
