using Microsoft.Extensions.Logging;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Runtime;
using RDCore.SDK.Workspace;
using RDCore.Tests.Platform;
using System.IO.Abstractions.TestingHelpers;

namespace RDCore.Tests.Cli;

/// <summary>
/// What a session logs as it is composed from a workspace (<see cref="EnvironmentSessionProvider"/>).
/// </summary>
[TestClass]
public sealed class SessionComposeLogTests
{
    // a workspace that is opened from its files is expected to be there: only a composed program's need not be.
    [TestMethod]
    public void AWorkspaceWhoseFolderIsGone_IsWarnedOf()
    {
        var logger = new RecordingLogger();
        using var provider = new EnvironmentSessionProvider(new RuntimeEnvironmentProfile(Is64Bit: true, 0, 1252, false), new MockFileSystem(), logger);

        provider.Compose(new RDCoreProject { Name = "Project1" }, Wire.FileUri(OperatingSystem.IsWindows() ? @"C:\gone" : "/gone"));

        var said = logger.Entries.Single(entry => entry.Message.Contains("VBR00076"));
        Assert.AreEqual(LogLevel.Warning, said.Level, said.Message);
    }

    private sealed class RecordingLogger : ILogger<EnvironmentSessionProvider>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }
}
