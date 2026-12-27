using Microsoft.Extensions.Logging;
using RDCore.Runtime.Composer;
using RDCore.Runtime.Hosting;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Hosting;
using RDCore.Tests.Cli;
using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using static RDCore.Tests.Composer.ComposedProject;

namespace RDCore.Tests.Hosting;

/// <summary>
/// A program loaded from its composition (<see cref="ComposedProgramFile.LoadAsync"/>), as a host with no parser loads what <c>rdc compose</c> wrote: its
/// machines, which run with no source, each in a state of its own, its documents, and a file that is not a composition this platform reads.
/// </summary>
[TestClass]
public sealed class ComposedProgramFileTests
{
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

    // the composition of the project, written to the host's folder: the image it was written from, and the file.
    private async Task<(ProgramCompositionImage Image, string File)> WriteCompositionAsync(string? program = null)
    {
        var composed = await ProgramComposer.ComposeImageAsync(Write(_root, program), options: null, default);
        await composed.Loaded.DisposeAsync();
        var file = Path.Combine(_host, "Composed" + ComposedProgramFile.Extension);
        await File.WriteAllTextAsync(file, composed.Image.ToJson());
        return (composed.Image, file);
    }

    // every machine of a loaded composition is composed from it: the project's files are gone, and each machine runs the program, in a state of its own.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task EveryMachine_RunsTheProgram_WithNoSource_InAStateOfItsOwn()
    {
        var (_, file) = await WriteCompositionAsync();
        foreach (var source in Files)
        {
            File.Delete(Path.Combine(_root, source));
        }

        await using var program = await ComposedProgramFile.LoadAsync(file);
        await using var first = await program.CreateMachineAsync(default);
        await using var second = await program.CreateMachineAsync(default);
        await using var third = await program.CreateMachineAsync(default);

        await AssertEachMachineHasItsOwnStateAsync(first, second, third);
    }

    // the documents are the program's files as they were parsed when it was composed: what a host reads of them, their annotations included, is the same.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task TheDocuments_AreTheOnesTheProgramWasComposedWith()
    {
        var (image, file) = await WriteCompositionAsync();

        await using var program = await ComposedProgramFile.LoadAsync(file);

        Assert.HasCount(Files.Length, image.Documents);
        CollectionAssert.AreEqual(image.Documents.Select(PlatformJson.Serialize).ToArray(), program.Documents.Select(PlatformJson.Serialize).ToArray());
    }

    // a composition of a format other than this platform's is refused, and so is a file that is not a composition.
    [TestMethod]
    public async Task ACompositionOfAnotherFormat_OrNoComposition_IsRefused()
    {
        var (image, file) = await WriteCompositionAsync();
        await File.WriteAllTextAsync(file, (image with { FormatVersion = ProgramCompositionImage.CurrentFormatVersion + 1 }).ToJson());
        var other = Path.Combine(_host, "Other" + ComposedProgramFile.Extension);
        await File.WriteAllTextAsync(other, "Attribute VB_Name = \"Program\"");

        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => ComposedProgramFile.LoadAsync(file));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => ComposedProgramFile.LoadAsync(other));
    }

    // an earlier composition would load with another meaning: version 2 holds no mark on the implicit Me of its class members, and version 3 no text left over
    // after an annotation, which a host would read as one that has effect. It is refused, and the message says what to do.
    [TestMethod]
    [DataRow(2)]
    [DataRow(3)]
    public async Task AnEarlierComposition_IsRefused_AndIsToBeComposedAgain(int version)
    {
        var (image, file) = await WriteCompositionAsync();
        await File.WriteAllTextAsync(file, (image with { FormatVersion = version }).ToJson());

        var error = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => ComposedProgramFile.LoadAsync(file));
        StringAssert.Contains(error.Message, $"format {version}; this platform reads format 4. Compose the program again");
    }

    // a composition from before says of each module a member that is read past, and may list one module twice.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow(false, DisplayName = "IsPartial on each module")]
    [DataRow(true, DisplayName = "a module listed twice")]
    public async Task ACompositionThatSaysIsPartial_LoadsAndRuns(bool listedTwice)
    {
        var (_, file) = await WriteCompositionAsync();
        var image = JsonNode.Parse(await File.ReadAllTextAsync(file))!.AsObject();
        var modules = image["Modules"]!.AsArray();
        foreach (var module in modules)
        {
            module!["IsPartial"] = false;
        }

        if (listedTwice)
        {
            var again = modules.Single(module => (string?)module!["Name"] == "Program")!.DeepClone();
            again["IsPartial"] = true;
            modules.Add(again);
        }

        await File.WriteAllTextAsync(file, image.ToJsonString());

        await using var program = await ComposedProgramFile.LoadAsync(file);
        await using var machine = await program.CreateMachineAsync(default);

        AssertReturned("5", await Invoke(machine, "Total", """{ "A": 2, "B": 3 }"""));
    }

    // what a host decides by: a line whose text is left over is not a clean one once it has been written to a composition and read back.
    [TestMethod]
    public async Task TheTextLeftOverAfterAnAnnotation_IsInTheComposition()
    {
        var (image, _) = await WriteCompositionAsync(ModuleWorkspace.StandardModule("Program", "'@A(\"x\") see @B", "Public Sub Main()", "End Sub"));

        var read = ProgramCompositionImage.Of(image.ToJson(), "Composed");

        var annotation = read.Documents.SelectMany(document => document.Parse.Trivia).OfType<AnnotationTriviaNode>().Single(node => node.Name == "A");
        Assert.IsTrue(annotation.HasParentheses);
        CollectionAssert.AreEqual(new[] { "B" }, annotation.Leftover?.Names.ToArray());
    }

    // the machines run under the host's policy as well as the program's: a library import the host blocks is refused (70), though the composition allowed it.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ALibraryImportTheHostsPolicyBlocks_IsRefused_ThoughTheCompositionAllowedIt()
    {
        var (_, file) = await WriteCompositionAsync(ModuleWorkspace.StandardModule("Program",
            "Private Declare PtrSafe Function GetTickCount Lib \"kernel32\" () As Long",
            "Public Function Called() As String",
            "On Error Resume Next",
            "Dim ticks As Long",
            "ticks = GetTickCount()",
            "Called = CStr(Err.Number)",
            "End Function"));
        await using var program = await ComposedProgramFile.LoadAsync(
            file, new ComposedProgramOptions { Policy = ExecutionPolicy.Default with { LibraryImports = new(ExecutionPolicyMode.Block) } });
        await using var machine = await program.CreateMachineAsync(default);

        AssertReturned("\"70\"", await Invoke(machine, "Called"));
    }

    // the JSON schemas describe the procedures a machine invokes, named in any case, as the program's symbols bind their parameters and their types.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task TheJsonSchemas_AreThoseOfTheProceduresAMachineInvokes_AsTheyAreBound()
    {
        var (_, file) = await WriteCompositionAsync(ModuleWorkspace.StandardModule("Program",
            "Public Count As Long",
            "Public Sub Bump()",
            "Count = Count + 1",
            "End Sub",
            "Public Function Total(ByVal A As Long, Optional ByVal B As Long) As Long",
            "Total = A + B",
            "End Function",
            "Public Function Same(ByVal Tally As Counter) As Counter",
            "Set Same = Tally",
            "End Function"));
        await using var program = await ComposedProgramFile.LoadAsync(file);

        var schemas = (await program.JsonSchemasAsync("#/$defs/", default))!;
        var reference = new JsonSchemaSet(_ => null);

        var total = schemas.SignatureOf("program", "TOTAL")!;
        CollectionAssert.AreEqual(new[] { ("A", false), ("B", true) }, total.Parameters.Select(p => (p.Name, p.IsOptional)).ToArray());
        Assert.IsTrue(total.Parameters.All(p => JsonNode.DeepEquals(reference.SchemaOf(VBLongType.TypeInfo), p.Schema)));
        Assert.IsTrue(JsonNode.DeepEquals(reference.SchemaOf(VBLongType.TypeInfo), total.Value));

        var same = schemas.SignatureOf("Program", "Same")!;
        var counter = JsonNode.Parse("""{"anyOf":[{"$ref":"#/$defs/Counter"},{"type":"null"}]}""");
        Assert.IsTrue(JsonNode.DeepEquals(counter, same.Parameters.Single().Schema), same.Parameters.Single().Schema?.ToJsonString());
        Assert.IsTrue(JsonNode.DeepEquals(counter, same.Value));
        Assert.AreEqual("Counter", schemas.Definitions.Keys.Single());

        Assert.IsNull(schemas.SignatureOf("Program", "Bump")!.Value);
        Assert.IsNull(schemas.SignatureOf("Program", "Count"));
        Assert.IsNull(schemas.SignatureOf("Missing", "Total"));
    }

    // a host makes a machine where the project's folder is not: at the default level it says one line for it, and no path of where it was composed.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AMachineOfAProgramWhoseFolderIsGone_LogsOneLine_WithNoPathOfTheProject()
    {
        var (_, file) = await WriteCompositionAsync();
        var gone = _root;
        Directory.Delete(gone, recursive: true);
        // the cleanup deletes a folder of its own.
        _root = NewFolder();
        var loggers = new RecordingLoggers();
        await using var program = await ComposedProgramFile.LoadAsync(file, new ComposedProgramOptions { Loggers = loggers });

        await using var machine = await program.CreateMachineAsync(default);

        var folder = Path.GetFileName(gone);
        var said = loggers.Entries.Where(entry => entry.Level >= LogLevel.Information).ToList();
        var listed = string.Join(Environment.NewLine, said);
        Assert.HasCount(1, said, listed);
        Assert.AreEqual(LogLevel.Information, said[0].Level, listed);
        Assert.IsFalse(said[0].Message.Contains(folder), listed);

        var detail = loggers.Entries.Where(entry => entry.Level == LogLevel.Debug).Select(entry => entry.Message).ToList();
        Assert.IsTrue(detail.Any(message => message.Contains("Program: defined ")), string.Join(Environment.NewLine, detail));
        Assert.IsTrue(detail.Any(message => message.Contains("VBR00076") && message.Contains(folder)), string.Join(Environment.NewLine, detail));
    }

    [TestMethod]
    public async Task TheJsonSchemasOfADisposedProgram_AreRefused()
    {
        var (_, file) = await WriteCompositionAsync();
        var program = await ComposedProgramFile.LoadAsync(file);
        await program.JsonSchemasAsync("#/$defs/", default);
        await program.DisposeAsync();

        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(async () => await program.JsonSchemasAsync("#/$defs/", default));
    }

    // every line any category logs, at every level.
    private sealed class RecordingLoggers : ILoggerFactory
    {
        public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Recorder(Entries);

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        private sealed class Recorder(ConcurrentQueue<(LogLevel Level, string Message)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => entries.Enqueue((logLevel, formatter(state, exception)));
        }
    }
}
