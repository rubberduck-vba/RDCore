using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RDCore.External.Automation;
using RDCore.External.Client;
using RDCore.External.Hosting;
using RDCore.SDK.Platform.Channels;
using System.Globalization;

namespace RDCore.Tests.External;

/// <summary>
/// The rows of a DataGrid as <c>rdc run</c> sends them: the texts, assigned to <c>ItemsSource</c> in the external host, cross the wire as the array of two
/// dimensions they are.
/// </summary>
[TestClass]
[TestCategory("External host")]
public sealed class RDFormsGridWireTests
{
    // an external host in the test's own process: the external host's service, on a pipe of its own, over the server the test gives it.
    private sealed class InProcessExternalHost(IAutomationServer platform) : IExternalHostProcess
    {
        private CallChannel? _served;

        public int ProcessId => Environment.ProcessId;

        public CallChannel Start(Action onExited)
        {
            var name = $"RDCore.Tests.{Guid.NewGuid():N}";
            // the listening end's pipes are there once it is asked to listen, so the calling end connects before the listening end takes the connection.
            var accepting = CallChannel.ListenAsync(name);
            var calling = CallChannel.Connect(name, TimeSpan.FromSeconds(30));
            // the listening end completes on a thread of its own once both pipes are connected, and never needs this one.
#pragma warning disable VSTHRD002
            _served = accepting.GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
            new ExternalAutomationService(platform).ServeOn(_served);
            _served.Start();
            return calling;
        }

        public void Stop(TimeSpan timeout) => _served?.Dispose();

        public void Dispose() => _served?.Dispose();
    }

    // what the host's server is given when the environment host's client assigns `rows` to an object's ItemsSource.
    private static object? GivenToTheHost(object? rows)
    {
        var platform = Substitute.For<IAutomationServer>();
        platform.CreateObject("RDForms.DataGrid").Returns(new object());
        using var host = new ExternalHost(() => new InProcessExternalHost(platform), NullLogger<ExternalHost>.Instance);
        var servers = new RemoteAutomationServer(host);
        var grid = servers.CreateObject("RDForms.DataGrid");

        _ = servers.Invoke(grid, "ItemsSource", AutomationInvocation.Let, [rows], [false], CultureInfo.InvariantCulture);

        var invoked = platform.ReceivedCalls().Single(call => call.GetMethodInfo().Name == nameof(IAutomationServer.Invoke));
        return ((object?[])invoked.GetArguments()[3]!).Single();
    }

    [TestMethod]
    public void TheTexts_ReachTheHostsServer_AsAnArrayOfTwoDimensions_WithItsBounds()
    {
        var rows = (string[,])Array.CreateInstance(typeof(string), [2, 3], [1, 0]);
        string[] texts = ["Oak", "", "12.5", "Érable à sucre", "松", "7"];
        for (var index = 0; index < texts.Length; index++)
        {
            rows[1 + (index / 3), index % 3] = texts[index];
        }

        var given = Assert.IsInstanceOfType<string[,]>(GivenToTheHost(rows));

        CollectionAssert.AreEqual(new[] { 1, 0 }, new[] { given.GetLowerBound(0), given.GetLowerBound(1) });
        CollectionAssert.AreEqual(new[] { 2, 3 }, new[] { given.GetLength(0), given.GetLength(1) });
        CollectionAssert.AreEqual(texts, given.Cast<string>().ToArray());
    }

    [TestMethod]
    public void Nothing_ReachesTheHostsServer_AsNull()
        => Assert.IsNull(GivenToTheHost(null));
}
