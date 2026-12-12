using Microsoft.Extensions.Logging.Abstractions;
using RDCore.CLI.Host.Handlers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Workspace;
using RDCore.Tests.Platform;
using System.IO.Abstractions.TestingHelpers;

namespace RDCore.Tests.Cli;

/// <summary>
/// The session of the shell, which keeps what a program holds from one run to the next, ends when the project is reloaded
/// (<see cref="HostProjectReloadHandler"/>), wiped with no <c>Class_Terminate</c>, and when the provider is disposed at the host's shutdown, where the
/// objects its module variables hold run their <c>Class_Terminate</c>.
/// </summary>
[TestClass]
public sealed class ShellSessionReleaseTests
{
    private static readonly (string Name, string Source)[] Classes =
    [
        ("Marker", ModuleWorkspace.ClassModule("Marker",
            "Public Path As String",
            "Private Sub Class_Terminate()",
            "Dim F As Long",
            "F = FreeFile",
            "Open Path For Append As #F",
            "Print #F, \"terminated\"",
            "Close #F",
            "End Sub")),
    ];

    private static string Program(string path) => ModuleWorkspace.StandardModule("Program",
        "Private Kept As Marker",
        "Public Sub Main()",
        "If Kept Is Nothing Then",
        "Set Kept = New Marker",
        $"Kept.Path = \"{path.Replace("\\", "\\\\", StringComparison.Ordinal)}\"",
        "End If",
        "End Sub");

    private static string NewMarks() => Path.Combine(Path.GetTempPath(), $"rdcore-shell-{Guid.NewGuid():N}.txt");

    private static string[] Marks(string path) => File.Exists(path) ? [.. File.ReadAllLines(path).Select(line => line.Trim())] : [];

    private static Task InspectAsync(VBExecutionEngine engine, string marks, Func<EnvironmentSessionProvider, Task> act)
        => ModuleWorkspace.InspectAsync(Classes, Program(marks), async (provider, first, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.Completed, first.Outcome, first.ErrorMessage);
            CollectionAssert.AreEqual(Array.Empty<string>(), Marks(marks), "the object is alive after the run");
            await act(provider);
        }, engine: engine);

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task TheShellsSession_RunsNoTerminate_WhenTheProjectIsReloaded(VBExecutionEngine engine)
    {
        var marks = NewMarks();
        try
        {
            await InspectAsync(engine, marks, async provider =>
            {
                var files = new MockFileSystem();
                var project = new RDCoreProject { Name = "Project1", Modules = [new RDCoreModule { RelativeUri = "Program.bas" }] };
                files.AddFile(Path.Combine(ModuleWorkspace.Root, ProjectFile.FileName),
                    new(System.Text.Json.JsonSerializer.Serialize(new ProjectFile(ModuleWorkspace.Root, project))));
                var options = Microsoft.Extensions.Options.Options.Create(new RDCore.SDK.Server.Configuration.SdkAppOptions());
                var reload = new HostProjectReloadHandler(provider, TestProjectFileLoader.Of(files), options, NullLogger<HostProjectReloadHandler>.Instance);

                var reloaded = await reload.Handle(new HostProjectReloadParams { WorkspaceRoot = Wire.FileUri(ModuleWorkspace.Root) }, CancellationToken.None);

                Assert.IsTrue(reloaded.Composed);
                CollectionAssert.AreEqual(Array.Empty<string>(), Marks(marks), "the session is wiped as End wipes it: no Terminate runs");
            });
        }
        finally
        {
            File.Delete(marks);
        }
    }

    // the SDK's AppHost ends its generic host with IHost.Dispose (AppHost.cs, Dispose(bool)), which disposes the container, and the container awaits the
    // DisposeAsync of the singletons it made.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task TheShellsSession_RunsTheTerminateOfWhatTheProgramHolds_WhenTheHostIsDisposed(VBExecutionEngine engine)
    {
        var marks = NewMarks();
        try
        {
            await InspectAsync(engine, marks, provider =>
            {
                var builder = Host.CreateApplicationBuilder();
                _ = builder.Services.AddSingleton<IEnvironmentSessionProvider>(_ => provider);
                var host = builder.Build();
                _ = host.Services.GetRequiredService<IEnvironmentSessionProvider>();

                host.Dispose();

                CollectionAssert.AreEqual(new[] { "terminated" }, Marks(marks));
                return Task.CompletedTask;
            });
        }
        finally
        {
            File.Delete(marks);
        }
    }

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task TheShellsSession_RunsTheTerminateOfWhatTheProgramHolds_WhenTheProviderIsDisposedAsynchronously(VBExecutionEngine engine)
    {
        var marks = NewMarks();
        try
        {
            await InspectAsync(engine, marks, async provider =>
            {
                await provider.DisposeAsync();

                CollectionAssert.AreEqual(new[] { "terminated" }, Marks(marks));
            });
        }
        finally
        {
            File.Delete(marks);
        }
    }
}
