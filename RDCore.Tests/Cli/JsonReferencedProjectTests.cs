using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using RDCore.CLI;
using RDCore.CLI.App.Bench;
using RDCore.CLI.App.Commands;
using RDCore.Runtime.Compiled;
using RDCore.Runtime.Semantics;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Workspace;
using RDCore.Tests.Cli.Repl;
using RDCore.Tests.Runtime.Libraries;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §4.1</strong>: a class of a project the project references is a class of the workspace to <c>RDJson</c>, whichever of the two projects'
/// code converts an object of it.
/// </summary>
[TestClass]
[TestCategory("RD-VBAL §2.2.3.2 RDCoreReference")]
public sealed class JsonReferencedProjectTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-jsonref-ws");

    private static readonly string Box = ModuleWorkspace.ClassModule("Box",
        "Attribute VB_Creatable = True", "Attribute VB_Exposed = True", "Option Explicit", "Public Value As Date");

    // a class with a member declared as the referenced project's class, in whichever project's code runs.
    private static readonly string Holder = ModuleWorkspace.ClassModule("Holder", "Option Explicit", "Public Inner As Box");

    private static readonly Dictionary<string, string[]> Conversions = new()
    {
        ["into"] =
        [
            "Dim b As Box",
            "Set b = JsonValue.Deserialize(\"{\"\"Value\"\":\"\"2026-01-31T08:05:09\"\"}\", New Box)",
            "Debug.Print Day(b.Value) & \" \" & Hour(b.Value) & \" \" & Second(b.Value)",
        ],
        ["serialize"] =
        [
            "Dim b As Box", "Set b = New Box", "b.Value = DateSerial(2026, 1, 31)",
            "Debug.Print JsonValue.Serialize(b)",
        ],
        ["member"] =
        [
            "Dim h As Holder",
            "Set h = JsonValue.Deserialize(\"{\"\"Inner\"\":{\"\"Value\"\":\"\"2026-01-31T08:05:09\"\"}}\", New Holder)",
            "Debug.Print Day(h.Inner.Value) & \" \" & Hour(h.Inner.Value) & \" \" & Second(h.Inner.Value)",
        ],
    };

    // App references Lib, whose class Box is; the statements are App's own, or a procedure of Lib that App calls. The project whose code they are references
    // RDJson.
    private static MockFileSystem Workspace(string[] statements, bool fromTheReferencedProject)
    {
        var reader = ModuleWorkspace.StandardModule("Reader", ["Option Explicit", "Public Sub Convert()", .. statements, "End Sub"]);
        var program = ModuleWorkspace.StandardModule("Program",
            ["Option Explicit", "Public Sub Main()", .. fromTheReferencedProject ? ["Convert"] : statements, "End Sub"]);
        (string File, string Text)[] app = [("Program.bas", program), .. Own(!fromTheReferencedProject)];
        (string File, string Text)[] lib = [("Box.cls", Box), .. Own(fromTheReferencedProject)];
        var fileSystem = new MockFileSystem();
        ReferencedProjectRunTests.WriteWorkspace(fileSystem, Root, ["App", "Lib"], ("App", "App", ["Lib"], app), ("Lib", "Lib", [], lib));
        if (fromTheReferencedProject)
        {
            ReferenceRDJson("Lib", lib, "");
        }
        else
        {
            ReferenceRDJson("App", app, """, { "Name": "Lib", "IsProject": true }""");
        }

        return fileSystem;

        (string File, string Text)[] Own(bool converts)
            => !converts ? [] : fromTheReferencedProject ? [("Holder.cls", Holder), ("Reader.bas", reader)] : [("Holder.cls", Holder)];

        void ReferenceRDJson(string name, (string File, string Text)[] modules, string others)
        {
            var listed = string.Join(", ", modules.Select(module => $$"""{ "RelativeUri": "{{module.File}}" }"""));
            fileSystem.File.WriteAllText(Path.Combine(Root, name, ProjectFile.FileName), $$"""
                { "Version": "1.3", "ProjectInfo": { "Name": "{{name}}", "Modules": [ {{listed}} ], "References": [ { "Name": "RDJson" }{{others}} ] } }
                """);
        }
    }

    [TestMethod]
    [DataRow("into", false, "31 8 9", DisplayName = "Deserialize into, from the referencing project")]
    [DataRow("into", true, "31 8 9", DisplayName = "Deserialize into, from the class's project")]
    [DataRow("serialize", false, """{"Value":"2026-01-31T00:00:00"}""", DisplayName = "Serialize, from the referencing project")]
    [DataRow("serialize", true, """{"Value":"2026-01-31T00:00:00"}""", DisplayName = "Serialize, from the class's project")]
    [DataRow("member", false, "31 8 9", DisplayName = "a member declared as the class, from the referencing project")]
    [DataRow("member", true, "31 8 9", DisplayName = "a member declared as the class, from the class's project")]
    public async Task AnObjectOfAClassOfAReferencedProject_IsConverted_AsOneOfTheProjectsOwnIs(
        string conversion, bool fromTheReferencedProject, string printed)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            using var pinned = CompiledExecution.Running(engine);
            var fileSystem = Workspace(Conversions[conversion], fromTheReferencedProject);
            var output = new StringWriter();
            var error = new StringWriter();
            var runner = new BenchRunner(RuntimeEnvironmentProfile.Default with { ExecutionEngine = engine }, fileSystem,
                Substitute.For<IErrorDetailsRecorder>(), NullLoggerFactory.Instance,
                new DirectoryLibrarySource(new FileSystem(), ShippedLibrariesTests.Symbols));
            var command = new RunCommand(fileSystem, TestProjectFileLoader.Of(fileSystem), runner, Substitute.For<IErrorDetailsRecorder>(), output, error,
                new ScriptedKeys(interactive: false), Options.Create(new AppOptions()));

            var exit = await command.ExecuteAsync([Path.Combine(Root, "App")], CancellationToken.None);

            Assert.AreEqual(0, exit, $"{engine}: {error}");
            Assert.AreEqual(printed, output.ToString().Trim(), $"{engine}: {error}");
        }
    }
}
