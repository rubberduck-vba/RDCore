using MediatR;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OmniSharp.Extensions.DebugAdapter.Client;
using OmniSharp.Extensions.DebugAdapter.Protocol.Events;
using OmniSharp.Extensions.DebugAdapter.Protocol.Models;
using OmniSharp.Extensions.DebugAdapter.Protocol.Requests;
using OmniSharp.Extensions.DebugAdapter.Server;
using OmniSharp.Extensions.JsonRpc.Server;
using RDCore.LanguageServer.Debugging;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json.Nodes;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Workspace;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// A debugger client speaks <strong>DAP</strong> to the adapter, over the same server the language server's executable runs in <c>--dap</c> mode, and the adapter has the
/// platform do what the client asks: a file is a module, a line is one less, and where the program waits is an event.
/// </summary>
[TestClass]
public sealed class ProgramDebugAdapterTests
{
    // a cap on a hang, not a budget: each wait is on the event itself, which a loaded machine brings as late as it does.
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(5);
    private static readonly string Path = System.IO.Path.GetFullPath(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dap-ws", "Prog.bas"));
    private static readonly Uri FileUri = new(Path);

    private sealed class Session : IAsyncDisposable
    {
        private readonly Lock _eventsLock = new();
        private readonly List<object> _events = [];
        private readonly SemaphoreSlim _arrived = new(0);
        private readonly TaskCompletionSource<string> _lost = new();
        private readonly WireTap _wire = new();

        public IDebugWorkspace Workspace { get; } = Substitute.For<IDebugWorkspace>();
        public IProgramDebugService Debugging { get; } = Substitute.For<IProgramDebugService>();
        // on a clock that never moves: the lines a result says were streamed are waited for until they come, and never given up on.
        public HostOutputRelay Relay { get; } = new(new ManualClock());

        // where the language server takes the stops of the handlers of events that run while no program runs.
        public SessionStopRelay Stops { get; } = new();

        // what the program that waits does not have of the edits, as the host says it: nothing, unless a test says otherwise.
        public EditStatusMonitor EditStatus { get; }
        public ProgramDebugAdapter Adapter { get; }
        public DebugAdapterServer Server { get; private set; } = default!;
        public DebugAdapterClient Client { get; private set; } = default!;

        public Session()
        {
            Workspace.OpenAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
            Workspace.Lost.Returns(_lost.Task);
            Workspace.TryGetPath("Prog", out Arg.Any<string>()).Returns(call =>
            {
                call[1] = Path;
                return true;
            });
            Workspace.TryGetPath(Arg.Is<string>(name => name != "Prog"), out Arg.Any<string>()).Returns(false);
            // Prog.bas, a file of one module named by the file.
            Workspace.TryGetFile(Path, out Arg.Any<RDCoreDocument?>()).Returns(call =>
            {
                call[1] = new RDCoreDocument(FileUri, new ModuleParseResult());
                return true;
            });
            Workspace.TryGetFile(Arg.Is<string>(path => path != Path), out Arg.Any<RDCoreDocument?>()).Returns(false);
            Debugging.SetBreakpointsAsync(Arg.Any<string>(), Arg.Any<Uri?>(), Arg.Any<IReadOnlyList<SessionBreakpointLine>>(), Arg.Any<CancellationToken>())
                .Returns(call => Task.FromResult(new DebugBreakpointsResult
                {
                    Breakpoints = [.. call.Arg<IReadOnlyList<SessionBreakpointLine>>().Select(breakpoint => new DebugBreakpoint(breakpoint.Line, true))],
                }));
            Debugging.EditStatusAsync(Arg.Any<CancellationToken>()).Returns(new DebugEditStatusResult());
            Workspace.ReloadChangedAsync(Arg.Any<CancellationToken>()).Returns((string?)null);
            EditStatus = new EditStatusMonitor(Debugging, Substitute.For<IWorkspaceRefresh>(), NullLogger<EditStatusMonitor>.Instance);
            Adapter = new ProgramDebugAdapter(Workspace, Debugging, Relay, EditStatus, Stops, NullLogger<ProgramDebugAdapter>.Instance);
        }

        // OmniSharp 0.19.9's client does not send supportsInvalidatedEvent, whatever its options say: a client that takes the event is one that initializes
        // the adapter saying so, as the adapter's host does with what a client sends.
        public async Task StartAsync(bool linesStartAt1 = true, bool supportsInvalidated = true)
        {
            var toServer = new Pipe();
            var toClient = new Pipe();

            // the server is started when the client has initialized it.
            var starting = DebugAdapterApp.StartServerAsync(new DebugAdapterTransport(toServer.Reader.AsStream(), new WireTap.Stream(toClient.Writer.AsStream(), _wire)), Adapter);
            Client = await DebugAdapterClient.From(options =>
            {
                options.WithInput(toClient.Reader.AsStream()).WithOutput(new RDCore.SDK.Server.ConnectionOutput(System.IO.Pipelines.PipeWriter.Create(toServer.Writer.AsStream())));
                options.LinesStartAt1 = linesStartAt1;
                options.ColumnsStartAt1 = linesStartAt1;
                options.OnInvalidated(Arrived);
                options.OnStopped(Arrived);
                options.OnOutput(Arrived);
                options.OnExited(Arrived);
                options.OnTerminated(Arrived);
            });
            Server = await starting.WaitAsync(Patience);
            Adapter.Initialize(new InitializeRequestArguments
            {
                AdapterId = "rdcore", LinesStartAt1 = linesStartAt1, ColumnsStartAt1 = linesStartAt1, SupportsInvalidatedEvent = supportsInvalidated,
            });
        }

        public Task<TResponse> SendAsync<TResponse>(IRequest<TResponse> request)
            => Client.SendRequest(request, CancellationToken.None).WaitAsync(Patience);

        public Task LaunchAsync(string module = "Prog", string entryPoint = "Main")
            => SendAsync(new ProgramLaunchRequestArguments { Module = module, EntryPoint = entryPoint });

        public void Lose(string component) => _lost.TrySetResult(component);

        // each event the client is told of is kept, and whoever waits for one looks again.
        private void Arrived(object @event)
        {
            lock (_eventsLock)
            {
                _events.Add(@event);
            }

            _arrived.Release();
        }

        /// <summary>The next event of the type that satisfies <paramref name="where"/>, whenever it comes.</summary>
        public async Task<TEvent> NextAsync<TEvent>(Func<TEvent, bool>? where = null)
        {
            using var hangGuard = new CancellationTokenSource(Patience);
            while (true)
            {
                // the event is taken out where it is, under the lock an event that arrives is added under: what was not asked for stays for who does, in the
                // order it came.
                lock (_eventsLock)
                {
                    var at = _events.FindIndex(next => next is TEvent typed && (where?.Invoke(typed) ?? true));
                    if (at >= 0)
                    {
                        var found = (TEvent)_events[at];
                        _events.RemoveAt(at);
                        return found;
                    }
                }

                // an event that came since the queue was looked at has released the semaphore already: it is not missed.
                try
                {
                    await _arrived.WaitAsync(hangGuard.Token);
                }
                catch (OperationCanceledException)
                {
                    Assert.Fail($"no {typeof(TEvent).Name} came");
                }
            }
        }

        /// <summary>Everything that was said and not asked for yet, of one kind.</summary>
        public IReadOnlyList<TEvent> Pending<TEvent>()
        {
            lock (_eventsLock)
            {
                return [.. _events.OfType<TEvent>()];
            }
        }

        /// <summary>
        /// How many events of a kind the adapter wrote since the session started, read off the wire as they were written, whether the client was told of them
        /// yet or not: what the adapter wrote before the answer to a request the client has is counted.
        /// </summary>
        public int Said(string @event, Func<JsonNode?, bool>? where = null) => _wire.Events(@event, where);

        public async ValueTask DisposeAsync()
        {
            Client?.Dispose();
            Server?.Dispose();
            await Task.CompletedTask;
        }
    }

    // what the adapter writes, message by message, in the order it writes them: each message is read off as it is written, before it is passed on to the client,
    // so it is here before the client can read it.
    private sealed class WireTap
    {
        private static readonly byte[] EndOfHeader = "\r\n\r\n"u8.ToArray();
        private readonly List<byte> _pending = [];
        private readonly List<JsonNode> _messages = [];

        public int Events(string @event, Func<JsonNode?, bool>? where)
        {
            lock (_messages)
            {
                return _messages.Count(message => (string?)message["type"] == "event" && (string?)message["event"] == @event && (where?.Invoke(message["body"]) ?? true));
            }
        }

        private void Wrote(ReadOnlySpan<byte> bytes)
        {
            lock (_messages)
            {
                _pending.AddRange(bytes);
                while (true)
                {
                    var buffered = _pending.ToArray();
                    var end = buffered.AsSpan().IndexOf(EndOfHeader);
                    if (end < 0)
                    {
                        return;
                    }

                    var header = Encoding.ASCII.GetString(buffered, 0, end);
                    var length = int.Parse(header.Split("\r\n").Single(line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))["Content-Length:".Length..].Trim());
                    var start = end + EndOfHeader.Length;
                    if (buffered.Length < start + length)
                    {
                        return;
                    }

                    _messages.Add(JsonNode.Parse(buffered.AsSpan(start, length))!);
                    _pending.RemoveRange(0, start + length);
                }
            }
        }

        public sealed class Stream(System.IO.Stream inner, WireTap tap) : System.IO.Stream
        {
            public override bool CanRead => false;

            public override bool CanSeek => false;

            public override bool CanWrite => true;

            public override long Length => throw new NotSupportedException();

            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

            public override void Flush() => inner.Flush();

            public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

            public override void Write(ReadOnlySpan<byte> buffer)
            {
                tap.Wrote(buffer);
                inner.Write(buffer);
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
                => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                tap.Wrote(buffer.Span);
                return inner.WriteAsync(buffer, cancellationToken);
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    inner.Dispose();
                }

                base.Dispose(disposing);
            }
        }
    }

    private static ExecuteResult Suspended(params string[] output) => new() { Outcome = ExecutionOutcome.Suspended, Output = output };

    private static DebugStackResult StackAt(int line, string module = "Prog", string procedure = "Main")
        => new() { Frames = [new DebugStackFrame(0, procedure, module, line, 4)] };

    // ---- initialize ----

    [TestMethod]
    public async Task TheAdapter_SaysWhatItCanDo()
    {
        await using var session = new Session();
        await session.StartAsync();

        var capabilities = session.Client.ServerSettings;

        Assert.IsTrue(capabilities.SupportsConfigurationDoneRequest);
        Assert.IsTrue(capabilities.SupportsGotoTargetsRequest);
        Assert.IsTrue(capabilities.SupportsTerminateRequest);
        Assert.IsTrue(capabilities.SupportsEvaluateForHovers);
    }

    // ---- launch ----

    [TestMethod]
    public async Task ALaunch_BringsTheWorkspaceUp()
    {
        await using var session = new Session();
        await session.StartAsync();

        await session.LaunchAsync();

        await session.Workspace.Received(1).OpenAsync(Arg.Any<CancellationToken>());
    }

    // what a client that prepared the launch (RDCoreDebugAdapterLaunch) says beyond what every launch says, as a client that knows nothing of this adapter's
    // arguments sends it: the module and the entry point it names are what is run.
    [TestMethod]
    public async Task TheLaunchArguments_APreparedLaunchSays_AreWhatIsRun()
    {
        await using var session = new Session();
        var started = new TaskCompletionSource();
        session.Workspace.StartAsync("Prog", "Start", Arg.Any<CancellationToken>()).Returns(_ =>
        {
            started.TrySetResult();
            return new ExecuteResult { Outcome = ExecutionOutcome.Completed };
        });
        await session.StartAsync();
        var prepared = new Dictionary<string, object>
        {
            [RDCore.SDK.Client.RDCoreDebugAdapterLaunch.ModuleArgument] = "Prog",
            [RDCore.SDK.Client.RDCoreDebugAdapterLaunch.EntryPointArgument] = "Start",
        };

        _ = await session.SendAsync(new LaunchRequestArguments { ExtensionData = prepared });
        _ = await session.SendAsync(new ConfigurationDoneArguments());

        await started.Task.WaitAsync(Patience);
    }

    // a project has no startup object: a launch that names no module runs the program from where a run of it starts, which the workspace says (rdc run's
    // rule: the build section's entry point, a script's code, or a Sub Main), at the procedure it says.
    [TestMethod]
    [DataRow(null, ProgramEntryPoint.ScriptName, DisplayName = "no entry point named: a script's code")]
    [DataRow(null, "Main", DisplayName = "no entry point named: Sub Main")]
    [DataRow("Start", "Start", DisplayName = "an entry point named")]
    public async Task ALaunch_ThatNamesNoModule_RunsTheProgramFromWhereTheWorkspaceSaysItStarts(string? named, string entryPoint)
    {
        await using var session = new Session();
        var started = new TaskCompletionSource();
        session.Workspace.EntryPointAsync(named, Arg.Any<CancellationToken>())
            .Returns(new HostEntryPointsResult { Module = "Prog", EntryPoint = entryPoint });
        session.Workspace.StartAsync("Prog", entryPoint, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            started.TrySetResult();
            return new ExecuteResult { Outcome = ExecutionOutcome.Completed };
        });
        await session.StartAsync();

        _ = await session.SendAsync(new ProgramLaunchRequestArguments { EntryPoint = named });
        _ = await session.SendAsync(new ConfigurationDoneArguments());

        await started.Task.WaitAsync(Patience);
    }

    [TestMethod]
    [DataRow(ProgramEntryPointRefusal.NotFound, DisplayName = "no entry point")]
    [DataRow(ProgramEntryPointRefusal.Library, DisplayName = "a library")]
    public async Task ALaunch_ThatNamesNoModule_WhenTheProgramHasNoEntryPoint_IsRefused_AndSaysToNameTheModule(ProgramEntryPointRefusal why)
    {
        await using var session = new Session();
        session.Workspace.EntryPointAsync(null, Arg.Any<CancellationToken>()).Returns(new HostEntryPointsResult { Refusal = why });
        await session.StartAsync();

        var refusal = await Assert.ThrowsAsync<JsonRpcException>(() => session.SendAsync(new ProgramLaunchRequestArguments()));

        StringAssert.Contains(refusal.Message, "\"module\"");
        _ = await Assert.ThrowsAsync<JsonRpcException>(() => session.SendAsync(new ConfigurationDoneArguments()));
    }

    [TestMethod]
    public async Task ALaunch_ThatNamesNoModule_WhenTheProgramCouldStartInMoreThanOne_IsRefused_AndNamesThem()
    {
        await using var session = new Session();
        session.Workspace.EntryPointAsync(null, Arg.Any<CancellationToken>())
            .Returns(new HostEntryPointsResult { Refusal = ProgramEntryPointRefusal.Ambiguous, Candidates = ["Données", "Prog"] });
        await session.StartAsync();

        var refusal = await Assert.ThrowsAsync<JsonRpcException>(() => session.SendAsync(new ProgramLaunchRequestArguments()));

        StringAssert.Contains(refusal.Message, "Données, Prog");
        await session.Workspace.DidNotReceive().StartAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    // a launch that names a file (as F5 on a file with no folder open does) starts the program in its modules: the workspace takes the file once it is open,
    // and is asked where the program starts after.
    [TestMethod]
    public async Task ALaunch_ThatNamesAFile_HasTheWorkspaceTakeIt_BeforeItIsAskedWhereTheProgramStarts()
    {
        await using var session = new Session();
        var file = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "Lone.bas");
        session.Workspace.OpenProgramFileAsync(file, Arg.Any<CancellationToken>()).Returns((string?)null);
        session.Workspace.EntryPointAsync(null, Arg.Any<CancellationToken>()).Returns(new HostEntryPointsResult { Module = "Prog", EntryPoint = "Main" });
        await session.StartAsync();

        var prepared = new Dictionary<string, object> { [RDCore.SDK.Client.RDCoreDebugAdapterLaunch.ProgramArgument] = file };

        _ = await session.SendAsync(new LaunchRequestArguments { ExtensionData = prepared });

        Received.InOrder(() =>
        {
            _ = session.Workspace.OpenAsync(Arg.Any<CancellationToken>());
            _ = session.Workspace.OpenProgramFileAsync(file, Arg.Any<CancellationToken>());
            _ = session.Workspace.EntryPointAsync(null, Arg.Any<CancellationToken>());
        });
    }

    [TestMethod]
    public async Task ALaunch_OfAFileTheWorkspaceDoesNotTake_IsRefused_WithWhy()
    {
        await using var session = new Session();
        session.Workspace.OpenProgramFileAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns("not a file of this folder");
        await session.StartAsync();

        var refusal = await Assert.ThrowsAsync<JsonRpcException>(() => session.SendAsync(new ProgramLaunchRequestArguments { Program = "Elsewhere.bas" }));

        StringAssert.Contains(refusal.Message, "not a file of this folder");
        _ = session.Workspace.DidNotReceive().EntryPointAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [TestMethod]
    public async Task ALaunch_ThatNamesAModule_DoesNotLookForTheEntryPoint()
    {
        await using var session = new Session();
        await session.StartAsync();

        await session.LaunchAsync();

        _ = session.Workspace.DidNotReceive().EntryPointAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [TestMethod]
    public async Task ALaunch_OfAModuleThatTheWorkspaceDoesNotHave_IsRefused()
    {
        await using var session = new Session();
        await session.StartAsync();

        var refusal = await Assert.ThrowsAsync<JsonRpcException>(() => session.LaunchAsync("Nothing"));

        StringAssert.Contains(refusal.Message, "Nothing");
    }

    [TestMethod]
    public async Task ALaunch_OfAWorkspaceThatCannotBeOpened_SaysWhy()
    {
        await using var session = new Session();
        session.Workspace.OpenAsync(Arg.Any<CancellationToken>()).Returns(Task.FromException(new InvalidOperationException("no project")));
        await session.StartAsync();

        var refusal = await Assert.ThrowsAsync<JsonRpcException>(() => session.LaunchAsync());

        StringAssert.Contains(refusal.Message, "no project");
    }

    // a platform with no manifest fails as its components are brought up, with an error that is not the workspace's: the launch is refused with what was
    // missing and where, and the requests a client sends beside it, which wait for the launch, are answered.
    [TestMethod]
    public async Task ALaunch_OfAPlatformThatCannotBeBroughtUp_IsRefusedInOneLine_AndTheRequestsBesideItAreAnswered()
    {
        const string missing = "Could not find file 'C:\\Platform\\rdcore.json'.";
        await using var session = new Session();
        var opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Workspace.OpenAsync(Arg.Any<CancellationToken>()).Returns(opening.Task);
        await session.StartAsync();

        var launch = session.LaunchAsync();
        var breakpoints = session.SendAsync(new SetBreakpointsArguments
        {
            Source = new Source { Path = Path },
            Breakpoints = new Container<SourceBreakpoint>(new SourceBreakpoint { Line = 12 }),
        });
        var configured = session.SendAsync(new ConfigurationDoneArguments());
        opening.SetException(new FileNotFoundException(missing));

        var refusal = await Assert.ThrowsAsync<JsonRpcException>(() => launch);
        Assert.AreEqual(missing, refusal.Message, "the refusal is the one line that says what is missing, with no stack trace");
        _ = await Assert.ThrowsAsync<JsonRpcException>(() => breakpoints);
        _ = await Assert.ThrowsAsync<JsonRpcException>(() => configured);
        await session.Workspace.DidNotReceive().StartAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    // an attach brings the workspace's session up as a launch does: a platform that cannot be brought up refuses it with what was missing, and the requests a
    // client sends beside it are answered.
    [TestMethod]
    public async Task AnAttach_ToAPlatformThatCannotBeBroughtUp_IsRefusedInOneLine_AndTheRequestsBesideItAreAnswered()
    {
        const string missing = "Could not find file 'C:\\Platform\\rdcore.json'.";
        await using var session = new Session();
        var opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Workspace.OpenAsync(Arg.Any<CancellationToken>()).Returns(opening.Task);
        await session.StartAsync();

        var attach = session.SendAsync(new AttachRequestArguments());
        var breakpoints = session.SendAsync(new SetBreakpointsArguments
        {
            Source = new Source { Path = Path },
            Breakpoints = new Container<SourceBreakpoint>(new SourceBreakpoint { Line = 12 }),
        });
        var configured = session.SendAsync(new ConfigurationDoneArguments());
        opening.SetException(new FileNotFoundException(missing));

        var refusal = await Assert.ThrowsAsync<JsonRpcException>(() => attach);
        Assert.AreEqual(missing, refusal.Message, "the refusal is the one line that says what is missing, with no stack trace");
        _ = await Assert.ThrowsAsync<JsonRpcException>(() => breakpoints);
        _ = await Assert.ThrowsAsync<JsonRpcException>(() => configured);
    }

    // ---- breakpoints ----

    [TestMethod]
    public async Task ABreakpoint_IsSetInTheModuleOfTheFile_OnTheLineBeforeItsNumber()
    {
        await using var session = new Session();
        await session.StartAsync();
        await session.LaunchAsync();

        var response = await session.SendAsync(new SetBreakpointsArguments
        {
            Source = new Source { Path = Path },
            Breakpoints = new Container<SourceBreakpoint>(new SourceBreakpoint { Line = 12 }, new SourceBreakpoint { Line = 20 }),
        });

        await session.Debugging.Received(1).SetBreakpointsAsync("Prog", FileUri,
            Arg.Is<IReadOnlyList<SessionBreakpointLine>>(bp => bp.SequenceEqual(
                new[] { new SessionBreakpointLine { Line = 11 }, new SessionBreakpointLine { Line = 19 } })),
            Arg.Any<CancellationToken>());
        CollectionAssert.AreEqual(new[] { 12, 20 }, response.Breakpoints.Select(breakpoint => breakpoint.Line!.Value).ToArray());
        Assert.IsTrue(response.Breakpoints.All(breakpoint => breakpoint.Verified));
    }

    // a file of blocks is several modules: each breakpoint is set in the module whose lines hold it, and a module of the file given none has its breakpoints
    // cleared. The response answers for each breakpoint in the order the client asked.
    [TestMethod]
    public async Task ABreakpoint_InAFileOfBlocks_IsSetInTheModuleWhoseLinesHoldIt()
    {
        await using var session = new Session();
        session.Workspace.TryGetFile(Path, out Arg.Any<RDCoreDocument?>()).Returns(call =>
        {
            call[1] = new RDCoreDocument(FileUri, new ModuleParseResult { BlockModules = [Block("Helpers", 10, 20), Block("Account", 30, 40)] });
            return true;
        });
        await session.StartAsync();
        await session.LaunchAsync();

        var response = await session.SendAsync(new SetBreakpointsArguments
        {
            Source = new Source { Path = Path },
            Breakpoints = new Container<SourceBreakpoint>(
                new SourceBreakpoint { Line = 16 }, new SourceBreakpoint { Line = 3 }, new SourceBreakpoint { Line = 18 }),
        });

        await session.Debugging.Received(1).SetBreakpointsAsync("Helpers", FileUri,
            Arg.Is<IReadOnlyList<SessionBreakpointLine>>(bp => bp.Select(each => each.Line).SequenceEqual(new[] { 15, 17 })), Arg.Any<CancellationToken>());
        await session.Debugging.Received(1).SetBreakpointsAsync("Prog", FileUri,
            Arg.Is<IReadOnlyList<SessionBreakpointLine>>(bp => bp.Select(each => each.Line).SequenceEqual(new[] { 2 })), Arg.Any<CancellationToken>());
        await session.Debugging.Received(1).SetBreakpointsAsync("Account", FileUri,
            Arg.Is<IReadOnlyList<SessionBreakpointLine>>(bp => bp.Count == 0), Arg.Any<CancellationToken>());
        CollectionAssert.AreEqual(new[] { 16, 3, 18 }, response.Breakpoints.Select(breakpoint => breakpoint.Line!.Value).ToArray());
    }

    // a block of Prog.bas, from its header line to its end line (zero-based).
    private static BlockModule Block(string name, int header, int end)
    {
        var uri = RDCoreDocument.BlockUri(FileUri, name);
        var range = new SourceRange(header, 0, end, 10);
        var tree = new ModuleNode(new SyntaxNodeId(uri.AbsolutePath, [0]), new SourceLocation(FileUri, range), []);
        return new BlockModule(name, ModuleType.StdModule, uri, range, tree);
    }

    [TestMethod]
    public async Task ABreakpoint_IsOnTheLineWithTheNumberItHas_WhenTheClientCountsFromZero()
    {
        await using var session = new Session();
        await session.StartAsync(linesStartAt1: false);
        await session.LaunchAsync();

        var response = await session.SendAsync(new SetBreakpointsArguments
        {
            Source = new Source { Path = Path },
            Breakpoints = new Container<SourceBreakpoint>(new SourceBreakpoint { Line = 11 }),
        });

        await session.Debugging.Received(1).SetBreakpointsAsync("Prog", FileUri,
            Arg.Is<IReadOnlyList<SessionBreakpointLine>>(bp => bp.SequenceEqual(new[] { new SessionBreakpointLine { Line = 11 } })),
            Arg.Any<CancellationToken>());
        Assert.AreEqual(11, response.Breakpoints.Single().Line);
    }

    [TestMethod]
    public async Task ABreakpoint_CarriesItsCondition_ToTheModule()
    {
        await using var session = new Session();
        await session.StartAsync();
        await session.LaunchAsync();

        _ = await session.SendAsync(new SetBreakpointsArguments
        {
            Source = new Source { Path = Path },
            Breakpoints = new Container<SourceBreakpoint>(new SourceBreakpoint { Line = 12, Condition = "i > 5" }),
        });

        await session.Debugging.Received(1).SetBreakpointsAsync("Prog", FileUri,
            Arg.Is<IReadOnlyList<SessionBreakpointLine>>(bp => bp.SequenceEqual(new[] { new SessionBreakpointLine { Line = 11, Condition = "i > 5" } })),
            Arg.Any<CancellationToken>());
    }

    [TestMethod]
    public async Task ABreakpoint_WhoseConditionIsRefused_IsNotVerified_AndSaysWhy()
    {
        await using var session = new Session();
        session.Debugging.SetBreakpointsAsync("Prog", FileUri, Arg.Any<IReadOnlyList<SessionBreakpointLine>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new DebugBreakpointsResult { Breakpoints = [new DebugBreakpoint(11, true, "expected an expression")], Judged = true }));
        await session.StartAsync();
        await session.LaunchAsync();

        var response = await session.SendAsync(new SetBreakpointsArguments
        {
            Source = new Source { Path = Path },
            Breakpoints = new Container<SourceBreakpoint>(new SourceBreakpoint { Line = 12, Condition = "i >" }),
        });

        Assert.IsFalse(response.Breakpoints.Single().Verified, "it is never waited at");
        Assert.AreEqual("expected an expression", response.Breakpoints.Single().Message);
    }

    [TestMethod]
    public async Task ABreakpoint_OnALineThatNoStatementBeginsOn_IsNotVerified()
    {
        await using var session = new Session();
        session.Debugging.SetBreakpointsAsync("Prog", FileUri, Arg.Any<IReadOnlyList<SessionBreakpointLine>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new DebugBreakpointsResult { Breakpoints = [new DebugBreakpoint(3, false)] }));
        await session.StartAsync();
        await session.LaunchAsync();

        var response = await session.SendAsync(new SetBreakpointsArguments
        {
            Source = new Source { Path = Path },
            Breakpoints = new Container<SourceBreakpoint>(new SourceBreakpoint { Line = 4 }),
        });

        Assert.IsFalse(response.Breakpoints.Single().Verified);
        Assert.AreEqual(4, response.Breakpoints.Single().Line);
    }

    [TestMethod]
    public async Task ABreakpoint_TheHostRefusesWithAMessage_IsNotVerified_AndSaysTheHostsMessage()
    {
        await using var session = new Session();
        session.Debugging.SetBreakpointsAsync("Prog", FileUri, Arg.Any<IReadOnlyList<SessionBreakpointLine>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new DebugBreakpointsResult
            {
                Breakpoints = [new DebugBreakpoint(3, false, Message: "the host says why")],
                Judged = true,
            }));
        await session.StartAsync();
        await session.LaunchAsync();

        var response = await session.SendAsync(new SetBreakpointsArguments
        {
            Source = new Source { Path = Path },
            Breakpoints = new Container<SourceBreakpoint>(new SourceBreakpoint { Line = 4 }),
        });

        Assert.IsFalse(response.Breakpoints.Single().Verified);
        Assert.AreEqual("the host says why", response.Breakpoints.Single().Message, "the DAP breakpoint's message is the host's");
    }

    [TestMethod]
    public async Task ABreakpoint_InAFileThatIsNotInTheWorkspace_IsNotVerified_AndNothingIsAsked()
    {
        await using var session = new Session();
        await session.StartAsync();
        await session.LaunchAsync();

        var response = await session.SendAsync(new SetBreakpointsArguments
        {
            Source = new Source { Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "elsewhere.bas") },
            Breakpoints = new Container<SourceBreakpoint>(new SourceBreakpoint { Line = 1 }),
        });

        Assert.IsFalse(response.Breakpoints.Single().Verified);
        await session.Debugging.DidNotReceiveWithAnyArgs().SetBreakpointsAsync(default!, default, default!, default);
    }

    [TestMethod]
    public async Task Breakpoints_SetBeforeTheWorkspaceIsUp_WaitForIt()
    {
        await using var session = new Session();
        var opening = new TaskCompletionSource();
        var opened = new TaskCompletionSource();
        session.Workspace.OpenAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            opened.TrySetResult();
            return opening.Task;
        });
        await session.StartAsync();

        var launching = session.LaunchAsync();
        var setting = session.SendAsync(new SetBreakpointsArguments
        {
            Source = new Source { Path = Path },
            Breakpoints = new Container<SourceBreakpoint>(new SourceBreakpoint { Line = 2 }),
        });
        await opened.Task.WaitAsync(Patience);
        Assert.IsFalse(setting.IsCompleted, "the workspace is being opened, and there is none to set a breakpoint in yet");

        opening.SetResult();
        await launching;
        var response = await setting;

        Assert.IsTrue(response.Breakpoints.Single().Verified);
    }

    // ---- running ----

    [TestMethod]
    public async Task TheProgram_IsStartedWhenTheClientIsDoneConfiguring_AndTheClientIsAnsweredAtOnce()
    {
        await using var session = new Session();
        var running = new TaskCompletionSource<ExecuteResult>();
        var started = new TaskCompletionSource();
        session.Workspace.StartAsync("Prog", "Main", Arg.Any<CancellationToken>()).Returns(_ =>
        {
            started.TrySetResult();
            return running.Task;
        });
        await session.StartAsync();
        await session.LaunchAsync();

        _ = await session.SendAsync(new ConfigurationDoneArguments());

        await started.Task.WaitAsync(Patience);
        running.SetResult(new ExecuteResult { Outcome = ExecutionOutcome.Completed });
        _ = await session.NextAsync<TerminatedEvent>();
    }

    // a client sets a breakpoint while the program runs, and is answered then: the breakpoint is the module's from then on, and not from the program's next stop.
    [TestMethod]
    public async Task ABreakpoint_SetWhileTheProgramRuns_IsAnsweredAtOnce_AndIsTheModulesFromThen()
    {
        await using var session = new Session();
        var running = new TaskCompletionSource<ExecuteResult>();
        var started = new TaskCompletionSource();
        session.Workspace.StartAsync("Prog", "Main", Arg.Any<CancellationToken>()).Returns(_ =>
        {
            started.TrySetResult();
            return running.Task;
        });
        await session.StartAsync();
        await session.LaunchAsync();
        _ = await session.SendAsync(new ConfigurationDoneArguments());
        await started.Task.WaitAsync(Patience);

        var response = await session.SendAsync(new SetBreakpointsArguments
        {
            Source = new Source { Path = Path },
            Breakpoints = new Container<SourceBreakpoint>(new SourceBreakpoint { Line = 3 }),
        });

        Assert.IsFalse(running.Task.IsCompleted, "the program still runs");
        Assert.IsTrue(response.Breakpoints.Single().Verified);
        _ = await session.Debugging.Received(1).SetBreakpointsAsync("Prog", FileUri,
            Arg.Is<IReadOnlyList<SessionBreakpointLine>>(lines => lines.Single().Line == 2), Arg.Any<CancellationToken>());

        running.SetResult(new ExecuteResult { Outcome = ExecutionOutcome.Completed });
        _ = await session.NextAsync<TerminatedEvent>();
    }

    [TestMethod]
    public async Task TheProgram_IsNotStartedBeforeALaunch()
    {
        await using var session = new Session();
        await session.StartAsync();

        _ = await Assert.ThrowsAsync<JsonRpcException>(() => session.SendAsync(new ConfigurationDoneArguments()));
    }

    [TestMethod]
    public async Task AProgramThatWaitsAtABreakpoint_IsSaidToHaveStoppedThere()
    {
        await using var session = new Session();
        session.Workspace.StartAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(Suspended("start")));
        session.Debugging.StackAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(StackAt(line: 11)));
        await session.StartAsync();
        await session.LaunchAsync();
        _ = await session.SendAsync(new SetBreakpointsArguments { Source = new Source { Path = Path }, Breakpoints = new Container<SourceBreakpoint>(new SourceBreakpoint { Line = 12 }) });

        _ = await session.SendAsync(new ConfigurationDoneArguments());

        var output = await session.NextAsync<OutputEvent>();
        var stopped = await session.NextAsync<StoppedEvent>();
        Assert.AreEqual("start\n", output.Output);
        Assert.AreEqual(OutputEventCategory.StandardOutput, output.Category);
        Assert.AreEqual(StoppedEventReason.Breakpoint, stopped.Reason);
        Assert.AreEqual(1, stopped.ThreadId);
        Assert.IsTrue(stopped.AllThreadsStopped);
    }

    [TestMethod]
    public async Task AProgramThatWaitsAtABreakpointWhoseConditionFailed_IsSaidToHaveStoppedThere_AndWhy()
    {
        await using var session = new Session();
        session.Workspace.StartAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(Suspended() with { ConditionError = "Division by zero" }));
        await session.StartAsync();
        await session.LaunchAsync();

        _ = await session.SendAsync(new ConfigurationDoneArguments());

        var stopped = await session.NextAsync<StoppedEvent>();
        Assert.AreEqual(StoppedEventReason.Breakpoint, stopped.Reason, "it is a breakpoint, and not an error of the program's");
        Assert.AreEqual(string.Format(DebuggerMessages.StopAtBreakpointConditionFailed, "Division by zero"), stopped.Text);
    }

    [TestMethod]
    public async Task AProgramThatWaitsAtAStatementNoBreakpointIsOn_IsSaidToHaveStoppedAtAStopStatement()
    {
        await using var session = new Session();
        session.Workspace.StartAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(Suspended()));
        session.Debugging.StackAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(StackAt(line: 12)));
        await session.StartAsync();
        await session.LaunchAsync();

        _ = await session.SendAsync(new ConfigurationDoneArguments());

        var stopped = await session.NextAsync<StoppedEvent>();
        StringAssert.Contains(stopped.Description, "Stop");
    }

    [TestMethod]
    public async Task WhatTheProgramPrints_IsSaidAsItPrints_AndBeforeTheProgramIsSaidToHaveStopped()
    {
        await using var session = new Session();
        session.Workspace.StartAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(
            new ExecuteResult { Outcome = ExecutionOutcome.Suspended, StreamedLines = 2 }));
        session.Debugging.StackAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(StackAt(line: 12)));
        await session.StartAsync();
        await session.LaunchAsync();

        _ = await session.SendAsync(new ConfigurationDoneArguments());
        session.Relay.Publish(new HostOutputNotification { Lines = ["first"], Total = 1 });

        var first = await session.NextAsync<OutputEvent>();
        Assert.AreEqual("first\n", first.Output);
        Assert.AreEqual(0, session.Pending<StoppedEvent>().Count, "the second line the program printed is not here yet, and it printed it before it stopped");

        session.Relay.Publish(new HostOutputNotification { Lines = ["second"], Total = 2 });

        Assert.AreEqual("second\n", (await session.NextAsync<OutputEvent>()).Output);
        _ = await session.NextAsync<StoppedEvent>();
    }

    [TestMethod]
    [DataRow(StepKind.Over, "next")]
    [DataRow(StepKind.Into, "stepIn")]
    [DataRow(StepKind.Out, "stepOut")]
    public async Task AStep_ResumesTheProgramByThatMuch_AndTheProgramWaitsAgainWithAReasonOfStep(StepKind step, string request)
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);
        session.Debugging.ResumeAsync(step, Arg.Any<CancellationToken>()).Returns(Task.FromResult(Suspended()));

        _ = request switch
        {
            "next" => await session.SendAsync(new NextArguments { ThreadId = 1 }),
            "stepIn" => (object)await session.SendAsync(new StepInArguments { ThreadId = 1 }),
            _ => await session.SendAsync(new StepOutArguments { ThreadId = 1 }),
        };

        var stopped = await session.NextAsync<StoppedEvent>();
        Assert.AreEqual(StoppedEventReason.Step, stopped.Reason);
        await session.Debugging.Received(1).ResumeAsync(step, Arg.Any<CancellationToken>());
    }

    [TestMethod]
    public async Task AContinue_ResumesTheProgramToWhereverItGoes()
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);
        session.Debugging.ResumeAsync(null, Arg.Any<CancellationToken>()).Returns(Task.FromResult(new ExecuteResult { Outcome = ExecutionOutcome.Completed, Output = ["done"] }));

        var response = await session.SendAsync(new ContinueArguments { ThreadId = 1 });

        Assert.IsTrue(response.AllThreadsContinued);
        Assert.AreEqual("done\n", (await session.NextAsync<OutputEvent>()).Output);
        Assert.AreEqual(0, (await session.NextAsync<ExitedEvent>()).ExitCode);
        _ = await session.NextAsync<TerminatedEvent>();
    }

    [TestMethod]
    public async Task TheAdapter_OffersToWaitAtUnhandledErrors_OrAtAllOfThem()
    {
        await using var session = new Session();
        await session.StartAsync();

        var filters = session.Client.ServerSettings.ExceptionBreakpointFilters!.ToArray();

        CollectionAssert.AreEquivalent(new[] { "unhandled", "all" }, filters.Select(filter => filter.Filter).ToArray());
        Assert.IsTrue(filters.Single(filter => filter.Filter == "unhandled").Default);
        Assert.IsTrue(session.Client.ServerSettings.SupportsExceptionInfoRequest);
    }

    [TestMethod]
    [DataRow("all", ErrorBreakMode.All)]
    [DataRow("unhandled", ErrorBreakMode.Unhandled)]
    public async Task TheErrorsTheClientAsksToWaitAt_AreTheErrorsTheProgramWaitsAt(string filter, ErrorBreakMode mode)
    {
        await using var session = new Session();
        await session.StartAsync();
        await session.LaunchAsync();

        _ = await session.SendAsync(new SetExceptionBreakpointsArguments { Filters = new Container<string>(filter) });

        await session.Debugging.Received(1).SetErrorBreakAsync(mode, Arg.Any<CancellationToken>());
    }

    [TestMethod]
    public async Task NoFilter_IsNoErrorsToWaitAt()
    {
        await using var session = new Session();
        await session.StartAsync();
        await session.LaunchAsync();

        _ = await session.SendAsync(new SetExceptionBreakpointsArguments { Filters = new Container<string>() });

        await session.Debugging.Received(1).SetErrorBreakAsync(ErrorBreakMode.None, Arg.Any<CancellationToken>());
    }

    [TestMethod]
    public async Task AProgramThatWaitsAtAnError_IsSaidToHaveStoppedOnAnException_AndTheClientCanAskWhich()
    {
        await using var session = new Session();
        session.Workspace.StartAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(new ExecuteResult
        {
            Outcome = ExecutionOutcome.Suspended,
            ErrorNumber = 11,
            ErrorMessage = "Division by zero",
            ErrorCode = "VBR00011",
            ErrorTitle = "Run-time error",
        }));
        await session.StartAsync();
        await session.LaunchAsync();
        _ = await session.SendAsync(new SetExceptionBreakpointsArguments { Filters = new Container<string>("all") });

        _ = await session.SendAsync(new ConfigurationDoneArguments());

        var stopped = await session.NextAsync<StoppedEvent>();
        Assert.AreEqual(StoppedEventReason.Exception, stopped.Reason);
        StringAssert.Contains(stopped.Description, "Division by zero");
        var info = await session.SendAsync(new ExceptionInfoArguments { ThreadId = 1 });
        Assert.AreEqual("VBR00011", info.ExceptionId);
        Assert.AreEqual("Division by zero", info.Description);
        Assert.AreEqual(ExceptionBreakMode.Always, info.BreakMode);
    }

    // the details of the error the program waits at say what it says beyond its description, which stays the description.
    [TestMethod]
    public async Task TheErrorAProgramWaitsAt_ThatSaysMore_IsDetailedWithIt_AndItsDescriptionIsAsItWas()
    {
        await using var session = new Session();
        session.Workspace.StartAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(new ExecuteResult
        {
            Outcome = ExecutionOutcome.Suspended,
            ErrorNumber = 92,
            ErrorMessage = "For loop not initialized",
            ErrorVerbose = "the array has no dimensions",
            ErrorCode = "VBR00092",
            ErrorTitle = "Run-time error",
        }));
        await session.StartAsync();
        await session.LaunchAsync();
        _ = await session.SendAsync(new SetExceptionBreakpointsArguments { Filters = new Container<string>("all") });

        _ = await session.SendAsync(new ConfigurationDoneArguments());

        _ = await session.NextAsync<StoppedEvent>();
        var info = await session.SendAsync(new ExceptionInfoArguments { ThreadId = 1 });
        Assert.AreEqual("For loop not initialized", info.Description);
        StringAssert.Contains(info.Details!.Message, "the array has no dimensions");
    }

    [TestMethod]
    public async Task ThereIsNoExceptionToAskAbout_WhenTheProgramDoesNotWaitAtAnError()
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);

        var refusal = await Assert.ThrowsAsync<JsonRpcException>(() => session.SendAsync(new ExceptionInfoArguments { ThreadId = 1 }));

        StringAssert.Contains(refusal.Message, "error");
    }

    [TestMethod]
    public async Task APause_AsksTheProgramToStop_AndTheProgramWaitsWithAReasonOfPause()
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);
        var running = new TaskCompletionSource<ExecuteResult>();
        session.Debugging.ResumeAsync(null, Arg.Any<CancellationToken>()).Returns(running.Task);
        session.Debugging.PauseAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(new DebugAck { Acted = true }));
        _ = await session.SendAsync(new ContinueArguments { ThreadId = 1 });

        _ = await session.SendAsync(new PauseArguments { ThreadId = 1 });
        running.SetResult(Suspended());

        var stopped = await session.NextAsync<StoppedEvent>(e => e.Reason == StoppedEventReason.Pause);
        Assert.AreEqual(StoppedEventReason.Pause, stopped.Reason);
        await session.Debugging.Received(1).PauseAsync(Arg.Any<CancellationToken>());
    }

    // a session whose program was started and waits at a Stop; the first stop is consumed.
    private static async Task StartedAndWaitingAsync(Session session)
    {
        session.Workspace.StartAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(Suspended()));
        session.Debugging.StackAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(StackAt(line: 12)));
        await session.StartAsync();
        await session.LaunchAsync();
        _ = await session.SendAsync(new ConfigurationDoneArguments());
        _ = await session.NextAsync<StoppedEvent>();
    }

    // ---- the end of the program ----

    // a module with a syntax error is not run: what the host refused it with is the program's error output, and the program is over with exit code 1.
    [TestMethod]
    public async Task AProgramRefusedForASyntaxError_IsSaidToHaveEnded_WithTheErrors()
    {
        await using var session = new Session();
        session.Workspace.StartAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(new ExecuteResult
        {
            Outcome = ExecutionOutcome.SyntaxError,
            Diagnostics = ["Syntax error: Expected: expression", "Output items not separated"],
        }));
        await session.StartAsync();
        await session.LaunchAsync();
        _ = await session.SendAsync(new SetBreakpointsArguments { Source = new Source { Path = Path }, Breakpoints = new Container<SourceBreakpoint>() });

        _ = await session.SendAsync(new ConfigurationDoneArguments());

        var output = await session.NextAsync<OutputEvent>();
        Assert.AreEqual("Syntax error: Expected: expression\nOutput items not separated\n", output.Output);
        Assert.AreEqual(OutputEventCategory.StandardError, output.Category);
        Assert.AreEqual(1, (await session.NextAsync<ExitedEvent>()).ExitCode);
        _ = await session.NextAsync<TerminatedEvent>();
    }

    // the title and the description are the environment host's, in its language; the form they are said in is the debug adapter's.
    [TestMethod]
    [DataRow("en-US", "Run-time error", "Division by zero", "Run-time error '11': Division by zero", DisplayName = "en-US")]
    [DataRow("fr-CA", "Erreur d'exécution", "Division par zéro", "Erreur d'exécution '11' : Division par zéro", DisplayName = "fr-CA")]
    public async Task AProgramThatRaisesAnError_IsSaidToHaveEnded_WithTheErrorWhereItWas(string culture, string title, string description, string said)
    {
        var before = System.Globalization.CultureInfo.CurrentUICulture;
        System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo(culture);
        try
        {
            await AProgramThatRaisesAnError_IsSaid(title, description, said);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = before;
        }
    }

    private async Task AProgramThatRaisesAnError_IsSaid(string title, string description, string said)
    {
        await using var session = new Session();
        session.Workspace.StartAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(new ExecuteResult
        {
            Outcome = ExecutionOutcome.RuntimeError,
            ErrorNumber = 11,
            ErrorMessage = description,
            ErrorTitle = title,
            ErrorLine = 4,
        }));
        await session.StartAsync();
        await session.LaunchAsync();
        _ = await session.SendAsync(new SetBreakpointsArguments { Source = new Source { Path = Path }, Breakpoints = new Container<SourceBreakpoint>() });

        _ = await session.SendAsync(new ConfigurationDoneArguments());

        var output = await session.NextAsync<OutputEvent>();
        StringAssert.Contains(output.Output, said);
        Assert.AreEqual(OutputEventCategory.StandardError, output.Category);
        Assert.AreEqual(5, output.Line, "the line of the error, as the client numbers them");
        Assert.AreEqual(Path, output.Source!.Path);
        Assert.AreEqual(1, (await session.NextAsync<ExitedEvent>()).ExitCode);
        _ = await session.NextAsync<TerminatedEvent>();
    }

    // what the error says beyond its description is said on the line under it.
    [TestMethod]
    public async Task AProgramThatRaisesAnErrorThatSaysMore_IsSaidToHaveEnded_WithItUnderTheDescription()
    {
        await using var session = new Session();
        session.Workspace.StartAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(new ExecuteResult
        {
            Outcome = ExecutionOutcome.RuntimeError,
            ErrorNumber = 50001,
            ErrorMessage = "Nobody can answer",
            ErrorVerbose = "Form2 is still loaded",
            ErrorTitle = "Run-time error",
            ErrorLine = 4,
        }));
        await session.StartAsync();
        await session.LaunchAsync();
        _ = await session.SendAsync(new SetBreakpointsArguments { Source = new Source { Path = Path }, Breakpoints = new Container<SourceBreakpoint>() });

        _ = await session.SendAsync(new ConfigurationDoneArguments());

        var lines = (await session.NextAsync<OutputEvent>()).Output.Split('\n');
        var description = Array.FindIndex(lines, line => line.Contains("Nobody can answer", StringComparison.Ordinal));
        Assert.IsGreaterThanOrEqualTo(0, description, string.Join("|", lines));
        Assert.AreEqual("Form2 is still loaded", lines[description + 1], string.Join("|", lines));
        Assert.AreEqual(1, (await session.NextAsync<ExitedEvent>()).ExitCode);
        _ = await session.NextAsync<TerminatedEvent>();
    }

    [TestMethod]
    public async Task AProgramThatIsOver_IsSaidToBeOverOnce()
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);
        session.Debugging.ResumeAsync(null, Arg.Any<CancellationToken>()).Returns(Task.FromResult(new ExecuteResult { Outcome = ExecutionOutcome.Completed }));
        session.Debugging.TerminateAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(new DebugAck()));

        _ = await session.SendAsync(new ContinueArguments { ThreadId = 1 });
        _ = await session.NextAsync<TerminatedEvent>();
        _ = await session.SendAsync(new TerminateArguments());

        await FlushedAsync(session);
        Assert.AreEqual(1, session.Said("terminated"), "said once");
        Assert.AreEqual(1, session.Said("exited"));
    }

    [TestMethod]
    public async Task ARequestTheProgramCannotBeAskedNow_DoesNotEndIt()
    {
        await using var session = new Session();
        var asked = EditStatusAsked(session, 3);
        await StartedAndWaitingAsync(session);
        session.Debugging.ResumeAsync(null, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new ExecuteResult { Outcome = ExecutionOutcome.Refused, ErrorMessage = "the program is running" }));

        _ = await session.SendAsync(new ContinueArguments { ThreadId = 1 });

        var output = await session.NextAsync<OutputEvent>();
        StringAssert.Contains(output.Output, "the program is running");

        // the edits are asked of after the stop the session started at, before the program is asked to go on, and last when what it answered is reported:
        // all that report says is written before the flush's answer.
        await asked[2].Task.WaitAsync(Patience);
        await FlushedAsync(session);
        Assert.AreEqual(0, session.Said("terminated"));
    }

    // a run the host refuses (a platform settings file it refuses) leaves no program that waits: the client is told why, once, and the session is over.
    [TestMethod]
    [DataRow(false, DisplayName = "launch")]
    [DataRow(true, DisplayName = "launch without debugging")]
    public async Task ALaunch_TheHostRefusesToRun_SaysWhyOnce_AndEndsTheSession(bool noDebug)
    {
        await using var session = new Session();
        var asked = EditStatusAsked(session, 1);
        session.Workspace.StartAsync(default!, default!, default)
            .ReturnsForAnyArgs(Task.FromResult(new ExecuteResult { Outcome = ExecutionOutcome.Refused, ErrorMessage = "the settings are refused" }));
        await session.StartAsync();
        _ = await session.SendAsync(new ProgramLaunchRequestArguments { Module = "Prog", EntryPoint = "Main", NoDebug = noDebug });

        _ = await session.SendAsync(new ConfigurationDoneArguments());

        // the edits are asked of last, when what the start answered is reported: all that report says is written before the flush's answer.
        await asked[0].Task.WaitAsync(Patience);
        await FlushedAsync(session);
        Assert.AreEqual(1, session.Said("terminated"));
        Assert.AreEqual(1, session.Said("exited"));
        Assert.AreEqual(1, session.Said("output", body => ((string?)body?["output"])?.Contains("the settings are refused", StringComparison.Ordinal) == true), "said once");
        var output = await session.NextAsync<OutputEvent>();
        Assert.AreEqual("the settings are refused\n", output.Output);
        Assert.AreEqual(OutputEventCategory.StandardError, output.Category);
        Assert.AreEqual(1, (await session.NextAsync<ExitedEvent>()).ExitCode);
    }

    [TestMethod]
    [DataRow("repl")]
    [DataRow("watch")]
    public async Task ARefusedStatementOrExpression_AtAStop_DoesNotEndTheSession(string context)
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);
        session.Debugging.ExecuteAsync(0, "k = 1", Arg.Any<CancellationToken>()).Returns(Task.FromResult(new DebugEvaluateResult { Error = "refused" }));
        session.Debugging.EvaluateAsync(0, "k = 1", Arg.Any<CancellationToken>()).Returns(Task.FromResult(new DebugEvaluateResult { Error = "refused" }));
        var asked = context == "repl" ? EvaluateArgumentsContext.Repl : EvaluateArgumentsContext.Watch;

        _ = await Assert.ThrowsAsync<JsonRpcException>(() => session.SendAsync(new EvaluateArguments { Expression = "k = 1", FrameId = 0, Context = asked }));

        await FlushedAsync(session);
        Assert.AreEqual(0, session.Said("terminated"));
    }

    // each time the adapter asks which edits the program does not have, in the order it asks.
    private static TaskCompletionSource[] EditStatusAsked(Session session, int count)
    {
        var asked = Enumerable.Range(0, count).Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var calls = -1;
        session.Debugging.When(debugging => debugging.EditStatusAsync(Arg.Any<CancellationToken>())).Do(_ =>
        {
            var call = Interlocked.Increment(ref calls);
            if (call < count)
            {
                asked[call].TrySetResult();
            }
        });

        return asked;
    }

    [TestMethod]
    public async Task AStatementTypedInTheDebugConsole_IsRunInTheFrame_AndIsNotEvaluated()
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);
        session.Debugging.ExecuteAsync(1, "k = 5", Arg.Any<CancellationToken>()).Returns(Task.FromResult(new DebugEvaluateResult { Success = true }));

        var response = await session.SendAsync(new EvaluateArguments { Expression = "k = 5", FrameId = 1, Context = EvaluateArgumentsContext.Repl });

        Assert.AreEqual(string.Empty, response.Result);
        await session.Debugging.DidNotReceiveWithAnyArgs().EvaluateAsync(default, default!, default);
    }

    [TestMethod]
    public async Task AStatementThatFails_IsRefused_WithTheReason()
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);
        session.Debugging.ExecuteAsync(0, "k = 1 \\ 0", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new DebugEvaluateResult { Error = "Division by zero" }));

        var refusal = await Assert.ThrowsAsync<JsonRpcException>(() => session.SendAsync(new EvaluateArguments { Expression = "k = 1 \\ 0", FrameId = 0, Context = EvaluateArgumentsContext.Repl }));

        StringAssert.Contains(refusal.Message, "Division by zero");
    }

    [TestMethod]
    public async Task WhatTheDebugConsoleShows_IsWhatTheStatementPrinted_AndNothingElse()
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);
        session.Debugging.ExecuteAsync(0, "?k + 1", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new DebugEvaluateResult { Success = true, Output = [" 8 "] }));

        var response = await session.SendAsync(new EvaluateArguments { Expression = "?k + 1", FrameId = 0, Context = EvaluateArgumentsContext.Repl });

        var output = await session.NextAsync<OutputEvent>();
        Assert.AreEqual(" 8 \n", output.Output);
        Assert.AreEqual(OutputEventCategory.Console, output.Category);
        Assert.AreEqual(string.Empty, response.Result, "a value is shown by printing it");
    }

    [TestMethod]
    [DataRow("watch")]
    [DataRow("hover")]
    public async Task AWatchOrAHover_IsOnlyEverEvaluated_NeverRunAsAStatement(string kind)
    {
        var context = kind == "watch" ? EvaluateArgumentsContext.Watch : EvaluateArgumentsContext.Hover;
        await using var session = new Session();
        await StartedAndWaitingAsync(session);
        session.Debugging.EvaluateAsync(0, "k = 5", Arg.Any<CancellationToken>()).Returns(Task.FromResult(new DebugEvaluateResult { Success = true, Value = "False", Type = "Boolean" }));

        var response = await session.SendAsync(new EvaluateArguments { Expression = "k = 5", FrameId = 0, Context = context });

        Assert.AreEqual("False", response.Result);
        await session.Debugging.DidNotReceiveWithAnyArgs().ExecuteAsync(default, default!, default);
    }

    [TestMethod]
    public async Task ATerminate_EndsTheProgram_AndSaysSo()
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);
        session.Debugging.TerminateAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(new DebugAck { Acted = true }));

        _ = await session.SendAsync(new TerminateArguments());

        await session.Debugging.Received(1).TerminateAsync(true, Arg.Any<CancellationToken>());
        _ = await session.NextAsync<ExitedEvent>();
        _ = await session.NextAsync<TerminatedEvent>();
    }

    // a program in a call outside it ends when the call returns: the client is told it is still stopping, and the end is told when the run that was going on
    // is over.
    [TestMethod]
    public async Task ATerminate_OfAProgramStillStopping_SaysSo_AndTheEndIsToldWhenTheRunIsOver()
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);
        var running = new TaskCompletionSource<ExecuteResult>();
        session.Debugging.ResumeAsync(null, Arg.Any<CancellationToken>()).Returns(running.Task);
        session.Debugging.TerminateAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(new DebugAck { Acted = true, Stopping = true }));
        _ = await session.SendAsync(new ContinueArguments { ThreadId = 1 });
        session.Debugging.ClearReceivedCalls();

        _ = await session.SendAsync(new TerminateArguments());

        Assert.AreEqual(DebuggerMessages.StillStopping + "\n", (await session.NextAsync<OutputEvent>()).Output);
        await FlushedAsync(session);
        Assert.AreEqual(0, session.Said("terminated"));
        await session.Debugging.DidNotReceiveWithAnyArgs().EditStatusAsync(default);

        running.SetResult(new ExecuteResult { Outcome = ExecutionOutcome.Completed });
        _ = await session.NextAsync<TerminatedEvent>();
    }

    // a program that waited is run by no request, which would answer as it ends: the adapter asks for its end until it comes.
    [TestMethod]
    public async Task ATerminate_OfAProgramThatWaits_AndIsStillStopping_TellsTheEndOnceItComes()
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);
        var over = new TaskCompletionSource<DebugAck>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Debugging.TerminateAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(
            Task.FromResult(new DebugAck { Acted = true, Stopping = true }), over.Task);

        _ = await session.SendAsync(new TerminateArguments());

        Assert.AreEqual(DebuggerMessages.StillStopping + "\n", (await session.NextAsync<OutputEvent>()).Output);
        await FlushedAsync(session);
        Assert.AreEqual(0, session.Said("terminated"));

        over.SetResult(new DebugAck { Acted = true });
        _ = await session.NextAsync<TerminatedEvent>();
    }

    [TestMethod]
    public async Task ADisconnect_EndsTheProgramTheClientStarted_AndTheAdapterIsDone()
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);
        session.Debugging.TerminateAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(new DebugAck { Acted = true }));

        _ = await session.SendAsync(new DisconnectArguments { TerminateDebuggee = true });

        await session.Debugging.Received(1).TerminateAsync(true, Arg.Any<CancellationToken>());
        await session.Adapter.Closed.WaitAsync(Patience);
    }

    [TestMethod]
    public async Task AComponentTheDebuggingCannotGoOnWithout_WhenLost_EndsTheProgram()
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);

        await session.Adapter.LostAsync("environment host");

        var output = await session.NextAsync<OutputEvent>();
        StringAssert.Contains(output.Output, "environment host");
        Assert.AreEqual(1, (await session.NextAsync<ExitedEvent>()).ExitCode);
        _ = await session.NextAsync<TerminatedEvent>();
    }

    // what the debugging says is a line of the client's output each time: a component lost while the program runs, and the run that fails with it, are two
    // lines, not one.
    [TestMethod]
    public async Task AComponentLost_IsSaidOnALineOfItsOwn()
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);

        await session.Adapter.LostAsync("environment host");

        StringAssert.EndsWith((await session.NextAsync<OutputEvent>()).Output, "\n");
    }

    [TestMethod]
    public async Task ARunThatFails_IsSaidOnALineOfItsOwn()
    {
        const string Gone = "The environment host is gone.";
        await using var session = new Session();
        session.Workspace.StartAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromException<ExecuteResult>(new InvalidOperationException(Gone)));
        await session.StartAsync();
        await session.LaunchAsync();
        _ = await session.SendAsync(new ConfigurationDoneArguments());

        var output = await session.NextAsync<OutputEvent>();
        StringAssert.StartsWith(output.Output, Gone);
        StringAssert.EndsWith(output.Output, "\n");
    }

    // ---- where the program is ----

    [TestMethod]
    public async Task TheProgram_HasOneThread()
    {
        await using var session = new Session();
        await session.StartAsync();

        var threads = await session.SendAsync(new ThreadsArguments());

        Assert.IsNotNull(threads.Threads);
        Assert.AreEqual(1, threads.Threads.Single().Id);
    }

    [TestMethod]
    public async Task TheStack_IsTheActivationsWithTheirFilesAndTheirPlacesCountedFromOne()
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);
        session.Debugging.StackAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(new DebugStackResult
        {
            Frames =
            [
                new DebugStackFrame(0, "Helper", "Prog", 11, 4, Handler: "ErrHandler"),
                new DebugStackFrame(1, "Main", "Prog", 6, 4),
            ],
        }));

        var stack = await session.SendAsync(new StackTraceArguments { ThreadId = 1 });

        Assert.AreEqual(2, stack.TotalFrames);
        var innermost = stack.StackFrames!.First();
        Assert.AreEqual("Helper (in ErrHandler)", innermost.Name);
        Assert.AreEqual(12, innermost.Line);
        Assert.AreEqual(5, innermost.Column);
        Assert.AreEqual(Path, innermost.Source!.Path);
        Assert.AreEqual("Prog.bas", innermost.Source.Name);
        Assert.AreEqual("Main", stack.StackFrames!.Last().Name);
    }

    [TestMethod]
    public async Task AGoSubThatWasNotReturnedFrom_IsAFrameOfItsOwn_WithTheVariablesOfTheActivation()
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);
        session.Debugging.StackAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(new DebugStackResult
        {
            Frames =
            [
                new DebugStackFrame(0, "Helper", "Prog", 20, 4, ReturnLines: [14, 6]),
                new DebugStackFrame(1, "Main", "Prog", 3, 4),
            ],
        }));
        session.Debugging.VariablesAsync(0, DebugVariableScope.Locals, 0, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new DebugVariablesResult { Variables = [new DebugVariable("k", "7", "Long")] }));
        session.Debugging.EvaluateAsync(0, "k", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new DebugEvaluateResult { Success = true, Value = "7", Type = "Long" }));

        var stack = await session.SendAsync(new StackTraceArguments { ThreadId = 1 });

        var frames = stack.StackFrames!.ToArray();
        CollectionAssert.AreEqual(new[] { "Helper", "Helper (GoSub)", "Helper (GoSub)", "Main" }, frames.Select(frame => frame.Name).ToArray());
        CollectionAssert.AreEqual(new[] { 21, 15, 7, 4 }, frames.Select(frame => frame.Line).ToArray(), "the line the GoSub is on, innermost first");
        Assert.AreEqual(4, stack.TotalFrames);
        Assert.AreEqual(4, frames.Select(frame => frame.Id).Distinct().Count());

        var scopes = await session.SendAsync(new ScopesArguments { FrameId = frames[2].Id });
        var locals = await session.SendAsync(new VariablesArguments { VariablesReference = scopes.Scopes.First().VariablesReference });
        var evaluated = await session.SendAsync(new EvaluateArguments { Expression = "k", FrameId = frames[1].Id });

        Assert.IsNotNull(locals.Variables);
        Assert.AreEqual("7", locals.Variables.Single().Value);
        Assert.AreEqual("7", evaluated.Result);
    }

    [TestMethod]
    public async Task TheHandlerOfAnEvent_IsCalledFromAPlaceThatIsNotCode_ThatHasNoVariables_AndNothingIsEvaluatedIn()
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);
        session.Debugging.StackAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(new DebugStackResult
        {
            Frames =
            [
                new DebugStackFrame(0, "Go_Click", "Board", 12, 4) { BeginsAnEvent = true },
                new DebugStackFrame(1, "Main", "Prog", 3, 4),
            ],
        }));

        var stack = await session.SendAsync(new StackTraceArguments { ThreadId = 1 });

        var frames = stack.StackFrames!.ToArray();
        CollectionAssert.AreEqual(new[] { "Go_Click", "<Non-Basic Code>", "Main" }, frames.Select(frame => frame.Name).ToArray());
        Assert.AreEqual(StackFramePresentationHint.Label, frames[1].PresentationHint);
        Assert.IsNull(frames[1].Source, "no file is the place's");
        Assert.AreEqual(3, frames.Select(frame => frame.Id).Distinct().Count());

        var scopes = await session.SendAsync(new ScopesArguments { FrameId = frames[1].Id });
        Assert.IsEmpty(scopes.Scopes);

        _ = await Assert.ThrowsAsync<JsonRpcException>(() => session.SendAsync(new EvaluateArguments { Expression = "k", FrameId = frames[1].Id }));
        _ = await Assert.ThrowsAsync<JsonRpcException>(() => session.SendAsync(new EvaluateArguments { Expression = "k = 1", FrameId = frames[1].Id, Context = EvaluateArgumentsContext.Repl }));
        await session.Debugging.DidNotReceiveWithAnyArgs().EvaluateAsync(default, default!, default);
        await session.Debugging.DidNotReceiveWithAnyArgs().ExecuteAsync(default, default!, default);
    }

    [TestMethod]
    public async Task TheStack_CanBeAskedForAPartOfIt()
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);
        session.Debugging.StackAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(new DebugStackResult
        {
            Frames = [new DebugStackFrame(0, "C", "Prog", 1, 0), new DebugStackFrame(1, "B", "Prog", 1, 0), new DebugStackFrame(2, "A", "Prog", 1, 0)],
        }));

        var stack = await session.SendAsync(new StackTraceArguments { ThreadId = 1, StartFrame = 1, Levels = 1 });

        Assert.AreEqual("B", stack.StackFrames!.Single().Name);
        Assert.AreEqual(3, stack.TotalFrames);
    }

    [TestMethod]
    public async Task AFrame_HasLocalsAndModuleVariables_InOrder()
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);
        session.Debugging.VariablesAsync(1, DebugVariableScope.Locals, 0, Arg.Any<CancellationToken>()).Returns(Task.FromResult(new DebugVariablesResult
        {
            Variables = [new DebugVariable("k", "7", "Long"), new DebugVariable("arr", "", "Long(1 To 2)", Reference: 5)],
        }));

        var scopes = await session.SendAsync(new ScopesArguments { FrameId = 1 });
        var locals = await session.SendAsync(new VariablesArguments { VariablesReference = scopes.Scopes.First().VariablesReference });

        CollectionAssert.AreEqual(new[] { "Locals", "Module" }, scopes.Scopes.Select(scope => scope.Name).ToArray());
        Assert.IsNotNull(locals.Variables);
        CollectionAssert.AreEqual(new[] { "k", "arr" }, locals.Variables.Select(variable => variable.Name).ToArray());
        Assert.AreEqual("7", locals.Variables.First().Value);
        Assert.AreEqual(0, locals.Variables.First().VariablesReference);
        Assert.AreNotEqual(0, locals.Variables.Last().VariablesReference, "an array has parts to ask for");
    }

    [TestMethod]
    public async Task ThePartsOfAnArray_AreAskedForThroughTheReferenceItWasGiven()
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);
        session.Debugging.VariablesAsync(0, DebugVariableScope.Locals, 0, Arg.Any<CancellationToken>()).Returns(Task.FromResult(new DebugVariablesResult
        {
            Variables = [new DebugVariable("arr", "", "Long(1 To 2)", Reference: 5)],
        }));
        session.Debugging.VariablesAsync(0, DebugVariableScope.Locals, 5, Arg.Any<CancellationToken>()).Returns(Task.FromResult(new DebugVariablesResult
        {
            Variables = [new DebugVariable("(1)", "9", "Long"), new DebugVariable("(2)", "8", "Long")],
        }));
        var scopes = await session.SendAsync(new ScopesArguments { FrameId = 0 });
        var locals = await session.SendAsync(new VariablesArguments { VariablesReference = scopes.Scopes.First().VariablesReference });
        Assert.IsNotNull(locals.Variables);

        var parts = await session.SendAsync(new VariablesArguments { VariablesReference = locals.Variables.Single().VariablesReference });

        Assert.IsNotNull(parts.Variables);
        CollectionAssert.AreEqual(new[] { "9", "8" }, parts.Variables.Select(part => part.Value).ToArray());
    }

    [TestMethod]
    public async Task AReference_IsNothingOnceTheProgramWentOn()
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);
        session.Debugging.ResumeAsync(Arg.Any<StepKind?>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(Suspended()));
        var scopes = await session.SendAsync(new ScopesArguments { FrameId = 0 });
        var before = scopes.Scopes.First().VariablesReference;

        _ = await session.SendAsync(new NextArguments { ThreadId = 1 });
        _ = await session.NextAsync<StoppedEvent>();
        var after = await session.SendAsync(new VariablesArguments { VariablesReference = before });

        Assert.IsNotNull(after.Variables);
        Assert.AreEqual(0, after.Variables.Count());
        await session.Debugging.DidNotReceiveWithAnyArgs().VariablesAsync(default, default, default, default);
    }

    // ---- evaluate ----

    [TestMethod]
    public async Task AnExpression_IsEvaluatedInTheFrameTheClientSays()
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);
        session.Debugging.EvaluateAsync(1, "k + 1", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new DebugEvaluateResult { Success = true, Value = "8", Type = "Long" }));

        var response = await session.SendAsync(new EvaluateArguments { Expression = "k + 1", FrameId = 1, Context = EvaluateArgumentsContext.Watch });

        Assert.AreEqual("8", response.Result);
        Assert.AreEqual("Long", response.Type);
        Assert.AreEqual(0, response.VariablesReference);
    }

    [TestMethod]
    public async Task AnExpression_WithNoFrame_IsEvaluatedInTheInnermost()
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);
        session.Debugging.EvaluateAsync(0, "1", Arg.Any<CancellationToken>()).Returns(Task.FromResult(new DebugEvaluateResult { Success = true, Value = "1", Type = "Integer" }));

        _ = await session.SendAsync(new EvaluateArguments { Expression = "1", Context = EvaluateArgumentsContext.Watch });

        await session.Debugging.Received(1).EvaluateAsync(0, "1", Arg.Any<CancellationToken>());
    }

    [TestMethod]
    public async Task AnExpression_ThatHasNoValue_IsRefused_WithTheReason()
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);
        session.Debugging.EvaluateAsync(0, "Nope", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new DebugEvaluateResult { Error = "'Nope' is not defined" }));

        var refusal = await Assert.ThrowsAsync<JsonRpcException>(() => session.SendAsync(new EvaluateArguments { Expression = "Nope", FrameId = 0 }));

        StringAssert.Contains(refusal.Message, "'Nope' is not defined");
    }

    [TestMethod]
    public async Task AnExpression_ThatPrints_HasItsOutputInTheDebugConsole()
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);
        session.Debugging.EvaluateAsync(0, "Noisy()", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new DebugEvaluateResult { Success = true, Value = "1", Type = "Long", Output = ["from the call"] }));

        _ = await session.SendAsync(new EvaluateArguments { Expression = "Noisy()", FrameId = 0, Context = EvaluateArgumentsContext.Watch });

        var output = await session.NextAsync<OutputEvent>();
        Assert.AreEqual("from the call\n", output.Output);
        Assert.AreEqual(OutputEventCategory.Console, output.Category);
    }

    [TestMethod]
    public async Task AnExpressionThatIsAnArray_HasPartsToAskFor()
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);
        session.Debugging.EvaluateAsync(0, "arr", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new DebugEvaluateResult { Success = true, Type = "Long(1 To 2)", Reference = 4 }));
        session.Debugging.VariablesAsync(0, Arg.Any<DebugVariableScope>(), 4, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new DebugVariablesResult { Variables = [new DebugVariable("(1)", "5", "Long")] }));

        var response = await session.SendAsync(new EvaluateArguments { Expression = "arr", FrameId = 0 });
        var parts = await session.SendAsync(new VariablesArguments { VariablesReference = response.VariablesReference });

        Assert.AreNotEqual(0, response.VariablesReference);
        Assert.IsNotNull(parts.Variables);
        Assert.AreEqual("5", parts.Variables.Single().Value);
    }

    // ---- the point the program goes on from ----

    // what the host says a goto to a line would do, without moving anything.
    private static void Peeks(Session session, int line, DebugGotoResult result)
        => session.Debugging.GotoAsync("Prog", line, true, Arg.Any<CancellationToken>()).Returns(Task.FromResult(result));

    private static async Task<GotoTarget> TargetAsync(Session session, int line)
        => (await session.SendAsync(new GotoTargetsArguments { Source = new Source { Path = Path }, Line = line })).Targets.Single();

    [TestMethod]
    public async Task ALineIsATarget_ToGoOnFrom()
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);
        Peeks(session, 13, new DebugGotoResult { Moved = true, Line = 13 });

        var target = await TargetAsync(session, 14);

        Assert.AreEqual(14, target.Line);
    }

    // a line no statement begins on goes to the next one: that is the target, and not the line asked for.
    [TestMethod]
    public async Task ALineWithNoStatement_IsTheTargetOfTheLineTheProgramWouldGoOnFrom()
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);
        Peeks(session, 13, new DebugGotoResult { Moved = true, Line = 15, Character = 4 });

        var target = await TargetAsync(session, 14);

        Assert.AreEqual(16, target.Line);
        Assert.AreEqual(5, target.Column);
    }

    [TestMethod]
    public async Task ALineTheProgramCannotGoOnFrom_IsNoTarget()
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);
        Peeks(session, 2, new DebugGotoResult { Moved = false, Reason = "the line is not in Prog.Callee, the procedure the program waits in" });

        var targets = await session.SendAsync(new GotoTargetsArguments { Source = new Source { Path = Path }, Line = 3 });

        Assert.IsEmpty(targets.Targets);
    }

    [TestMethod]
    public async Task ALineOfASourceNotInTheWorkspace_IsNoTarget()
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);

        var targets = await session.SendAsync(new GotoTargetsArguments { Source = new Source { Path = Path + ".other" }, Line = 3 });

        Assert.IsEmpty(targets.Targets);
        await session.Debugging.DidNotReceiveWithAnyArgs().GotoAsync(default!, default, default, default);
    }

    [TestMethod]
    public async Task AGoto_MovesThePoint_AndTheProgramStillWaits()
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);
        Peeks(session, 13, new DebugGotoResult { Moved = true, Line = 15 });
        session.Debugging.GotoAsync("Prog", 15, false, Arg.Any<CancellationToken>()).Returns(Task.FromResult(new DebugGotoResult { Moved = true, Line = 15 }));
        var target = await TargetAsync(session, 14);

        _ = await session.SendAsync(new GotoArguments { ThreadId = 1, TargetId = target.Id });

        var stopped = await session.NextAsync<StoppedEvent>();
        Assert.AreEqual(StoppedEventReason.Goto, stopped.Reason);
        await session.Debugging.DidNotReceiveWithAnyArgs().ResumeAsync(default, default);
    }

    [TestMethod]
    public async Task AGoto_ThatCannotBeDone_IsRefused_WithTheReason()
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);
        Peeks(session, 2, new DebugGotoResult { Moved = true, Line = 2 });
        session.Debugging.GotoAsync("Prog", 2, false, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new DebugGotoResult { Moved = false, Reason = "that line is in another procedure" }));
        var target = await TargetAsync(session, 3);

        var refusal = await Assert.ThrowsAsync<JsonRpcException>(() => session.SendAsync(new GotoArguments { ThreadId = 1, TargetId = target.Id }));

        StringAssert.Contains(refusal.Message, "another procedure");
    }

    // a target is a line as the program waited at it: the program has gone on since, and may wait in other code.
    [TestMethod]
    public async Task AGoto_ToATargetGivenBeforeTheProgramWentOn_IsRefused()
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);
        Peeks(session, 13, new DebugGotoResult { Moved = true, Line = 13 });
        session.Debugging.GotoAsync("Prog", 13, false, Arg.Any<CancellationToken>()).Returns(Task.FromResult(new DebugGotoResult { Moved = true, Line = 13 }));
        session.Debugging.ResumeAsync(null, Arg.Any<CancellationToken>()).Returns(Task.FromResult(Suspended()));
        var target = await TargetAsync(session, 14);
        _ = await session.SendAsync(new ContinueArguments { ThreadId = 1 });
        _ = await session.NextAsync<StoppedEvent>();

        _ = await Assert.ThrowsAsync<JsonRpcException>(() => session.SendAsync(new GotoArguments { ThreadId = 1, TargetId = target.Id }));

        await session.Debugging.DidNotReceive().GotoAsync("Prog", 13, false, Arg.Any<CancellationToken>());
    }

    [TestMethod]
    public async Task AGoto_ToATargetTheClientWasNotGiven_IsRefused()
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);

        _ = await Assert.ThrowsAsync<JsonRpcException>(() => session.SendAsync(new GotoArguments { ThreadId = 1, TargetId = 3 }));

        await session.Debugging.DidNotReceiveWithAnyArgs().GotoAsync(default!, default, default, default);
        await session.Debugging.DidNotReceiveWithAnyArgs().GotoAsync(default, default, default);
    }

    // ---- edit and continue ----


    private static readonly DebugEdit CalleeLocalRemoved = new()
    {
        Name = "Prog.Callee",
        Kind = DebugEditKind.Restart,
        Reason = "a local was removed",
        ModuleUri = new Uri("file:///c:/dap-ws#Prog"),
        Range = new RDCore.SDK.Model.Source.SourceRange(new(3, 0), new(5, 7)),
    };

    private static void Listing(Session session, params DebugEdit[] edits)
        => session.Debugging.EditStatusAsync(Arg.Any<CancellationToken>()).Returns(new DebugEditStatusResult { Suspended = true, Edits = [.. edits] });

    // what the adapter wrote before it answered a request it answers at once is on the wire, and counted (Session.Said), once the client has the answer.
    private static async Task FlushedAsync(Session session) => _ = await session.SendAsync(new ThreadsArguments());

    // the edit is said as soon as it is loaded, which is the closest to the edit the client can be told: once, and not again while it is still listed.
    [TestMethod]
    public async Task AnEditTheProgramThatWaitsDoesNotHave_IsSaidOnce_AsSoonAsItIsLoaded()
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);
        Listing(session, CalleeLocalRemoved);

        await session.EditStatus.CheckAsync(CancellationToken.None, afterLoad: true);
        var said = await session.NextAsync<OutputEvent>(output => output.Output.Contains("Prog.Callee", StringComparison.Ordinal));
        await session.EditStatus.CheckAsync(CancellationToken.None, afterLoad: true);
        await FlushedAsync(session);

        Assert.AreEqual(OutputEventCategory.Console, said.Category);
        StringAssert.Contains(said.Output, "a local was removed");
        Assert.AreEqual(1, session.Said("output", body => ((string?)body?["output"])?.Contains("Prog.Callee", StringComparison.Ordinal) == true), "said once");
    }

    // a program that waits with an edit it does not have is not asked to go on: the client is refused, with the edit, and told it too.
    [TestMethod]
    [DataRow("continue")]
    [DataRow("next")]
    [DataRow("stepIn")]
    [DataRow("stepOut")]
    public async Task GoingOnWithAnEditTheProgramDoesNotHave_IsRefused_WithTheEdit(string request)
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);
        Listing(session, CalleeLocalRemoved);

        var refusal = await Assert.ThrowsAsync<JsonRpcException>(() => request switch
        {
            "continue" => session.SendAsync(new ContinueArguments { ThreadId = 1 }),
            "next" => session.SendAsync(new NextArguments { ThreadId = 1 }),
            "stepIn" => session.SendAsync(new StepInArguments { ThreadId = 1 }),
            _ => session.SendAsync(new StepOutArguments { ThreadId = 1 }),
        });

        StringAssert.Contains(refusal.Message, "Prog.Callee: a local was removed");
        var said = await session.NextAsync<OutputEvent>(output => output.Category == OutputEventCategory.StandardError);
        StringAssert.Contains(said.Output, "Prog.Callee");
        await session.Debugging.DidNotReceiveWithAnyArgs().ResumeAsync(default, default);
    }

    private static readonly DebugEdit CallerDoesNotCompile = new()
    {
        Name = "Prog.Caller",
        Kind = DebugEditKind.DoesNotCompile,
        Reason = "Variable not defined",
        ModuleUri = new Uri("file:///c:/dap-ws#Prog"),
        Range = new RDCore.SDK.Model.Source.SourceRange(new(7, 4), new(7, 14)),
    };

    // what the user is told to do depends on the edits: code that does not compile is corrected to go on; any other edit needs the program run again. The
    // console line and the refusal say the same.
    [TestMethod]
    [DataRow(true, false, nameof(DebuggerMessages.EditsAdviceCorrect), DisplayName = "compile errors only")]
    [DataRow(false, true, nameof(DebuggerMessages.EditsAdviceRunAgain), DisplayName = "restarts only")]
    [DataRow(true, true, nameof(DebuggerMessages.EditsAdviceCorrectOrRunAgain), DisplayName = "both")]
    public async Task TheEditsTheProgramDoesNotHave_AreSaidWithWhatToDoAboutThem(bool uncompiled, bool restart, string adviceKey)
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);
        var edits = new[] { (uncompiled, CallerDoesNotCompile), (restart, CalleeLocalRemoved) }.Where(edit => edit.Item1).Select(edit => edit.Item2).ToArray();
        Listing(session, edits);
        var advice = DebuggerMessages.ResourceManager.GetString(adviceKey)!;
        var others = new[] { DebuggerMessages.EditsAdviceCorrect, DebuggerMessages.EditsAdviceRunAgain, DebuggerMessages.EditsAdviceCorrectOrRunAgain }.Where(text => text != advice);

        await session.EditStatus.CheckAsync(CancellationToken.None, afterLoad: true);
        var said = await session.NextAsync<OutputEvent>(output => output.Category == OutputEventCategory.Console);
        var refusal = await Assert.ThrowsAsync<JsonRpcException>(() => session.SendAsync(new ContinueArguments { ThreadId = 1 }));

        foreach (var text in new[] { said.Output, refusal.Message })
        {
            StringAssert.Contains(text, advice);
            Assert.IsFalse(others.Any(other => text.Contains(other, StringComparison.Ordinal)), $"one advice only: {text}");
            foreach (var edit in edits)
            {
                StringAssert.Contains(text, $"{edit.Name}: {edit.Reason}");
            }
        }
    }

    // the program goes on with the edits loaded while it waited: where it was, and what it held, may not be what the client shows.
    [TestMethod]
    public async Task GoingOnAfterAnEditWasLoaded_SaysTheFramesAndTheVariablesAreNotWhatTheyWere()
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);
        Listing(session);
        session.Debugging.ResumeAsync(null, Arg.Any<CancellationToken>()).Returns(Task.FromResult(Suspended()));

        await session.EditStatus.CheckAsync(CancellationToken.None, afterLoad: true);
        _ = await session.SendAsync(new ContinueArguments { ThreadId = 1 });

        var invalidated = await session.NextAsync<InvalidatedEvent>();
        CollectionAssert.AreEquivalent(new[] { InvalidatedAreas.Stacks, InvalidatedAreas.Variables }, invalidated.Areas!.ToArray());
    }

    [TestMethod]
    [DataRow(false, true, DisplayName = "no edit was loaded")]
    [DataRow(true, false, DisplayName = "a client that does not say it takes it")]
    public async Task GoingOn_IsNotSaidToInvalidateAnything_WhenNothingIs_OrTheClientDoesNotTakeIt(bool loaded, bool supportsInvalidated)
    {
        await using var session = new Session();
        session.Workspace.StartAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(Suspended()));
        session.Debugging.StackAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(StackAt(line: 12)));
        await session.StartAsync(supportsInvalidated: supportsInvalidated);
        await session.LaunchAsync();
        _ = await session.SendAsync(new ConfigurationDoneArguments());
        _ = await session.NextAsync<StoppedEvent>();
        Listing(session);
        session.Debugging.ResumeAsync(null, Arg.Any<CancellationToken>()).Returns(Task.FromResult(Suspended()));
        if (loaded)
        {
            await session.EditStatus.CheckAsync(CancellationToken.None, afterLoad: true);
        }

        _ = await session.SendAsync(new ContinueArguments { ThreadId = 1 });
        _ = await session.NextAsync<StoppedEvent>();
        await FlushedAsync(session);

        Assert.AreEqual(0, session.Said("invalidated"));
    }

    // the program is over: it has no edits it does not have, and what was said of them is not so any more.
    [TestMethod]
    public async Task AProgramThatIsEnded_HasNoEditItDoesNotHave()
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);
        Listing(session, CalleeLocalRemoved);
        await session.EditStatus.CheckAsync(CancellationToken.None, afterLoad: true);
        Assert.HasCount(1, session.EditStatus.Current.Edits);
        session.Debugging.TerminateAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(new DebugAck()));
        session.Debugging.EditStatusAsync(Arg.Any<CancellationToken>()).Returns(new DebugEditStatusResult());

        _ = await session.SendAsync(new TerminateArguments());

        Assert.IsEmpty(session.EditStatus.Current.Edits);
    }

    // no editor tells the adapter of an edit: what is saved is loaded when the program is asked to go on, and checked, before the program is asked.
    [TestMethod]
    public async Task GoingOn_LoadsWhatIsSavedFirst_ThenChecksTheEdits_ThenRelays()
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);
        var order = new List<string>();
        session.Workspace.When(workspace => workspace.ReloadChangedAsync(Arg.Any<CancellationToken>())).Do(_ => order.Add("reload"));
        session.Debugging.When(debugging => debugging.EditStatusAsync(Arg.Any<CancellationToken>())).Do(_ => order.Add("check"));
        session.Debugging.When(debugging => debugging.ResumeAsync(null, Arg.Any<CancellationToken>())).Do(_ => order.Add("resume"));
        session.Debugging.ResumeAsync(null, Arg.Any<CancellationToken>()).Returns(Task.FromResult(Suspended()));

        _ = await session.SendAsync(new ContinueArguments { ThreadId = 1 });
        _ = await session.NextAsync<StoppedEvent>();

        // the check after the first stop may come in before them: what matters is what comes right before the program is asked.
        var resumed = order.IndexOf("resume");
        Assert.IsGreaterThanOrEqualTo(2, resumed, string.Join(", ", order));
        CollectionAssert.AreEqual(new[] { "reload", "check" }, order.GetRange(resumed - 2, 2).ToArray(), string.Join(", ", order));
    }

    // an edit saved while the program waits that it can't take, loaded as the program is asked to go on: refused, with the edit, and said.
    [TestMethod]
    public async Task GoingOn_WithASavedEditTheProgramCannotTake_IsRefused_WithTheEdit()
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);
        session.Workspace.ReloadChangedAsync(Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            // as the reload does once the host has the saved file: the program that waits is checked against it.
            Listing(session, CalleeLocalRemoved);
            await session.EditStatus.CheckAsync(CancellationToken.None, afterLoad: true);
            return (string?)null;
        });

        var refusal = await Assert.ThrowsAsync<JsonRpcException>(() => session.SendAsync(new ContinueArguments { ThreadId = 1 }));

        StringAssert.Contains(refusal.Message, "Prog.Callee: a local was removed");
        _ = await session.NextAsync<OutputEvent>(output => output.Category == OutputEventCategory.Console && output.Output.Contains("Prog.Callee", StringComparison.Ordinal));
        await session.Debugging.DidNotReceiveWithAnyArgs().ResumeAsync(default, default);
    }

    [TestMethod]
    public async Task AGoto_LoadsWhatIsSavedFirst()
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);
        var order = new List<string>();
        session.Workspace.When(workspace => workspace.ReloadChangedAsync(Arg.Any<CancellationToken>())).Do(_ => order.Add("reload"));
        session.Debugging.When(debugging => debugging.GotoAsync("Prog", Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()))
            .Do(call => order.Add(call.ArgAt<bool>(2) ? "peek" : "goto"));
        session.Debugging.GotoAsync("Prog", Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(new DebugGotoResult { Moved = true, Line = 2 }));

        var target = await TargetAsync(session, 3);
        _ = await session.SendAsync(new GotoArguments { ThreadId = 1, TargetId = target.Id });

        CollectionAssert.AreEqual(new[] { "reload", "peek", "reload", "goto" }, order.ToArray());
    }

    // what is saved can't be gone on with - a file that can't be read, a module the host could not load, one renamed - or could not be loaded at all: the client
    // is refused, with why, and told it, and the program waits on the code it had.
    [TestMethod]
    [DataRow(false, DisplayName = "what the reload says")]
    [DataRow(true, DisplayName = "a reload that fails")]
    public async Task GoingOn_WithSavedCodeThatCannotBeLoaded_IsRefused_WithWhy(bool throws)
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);
        if (throws)
        {
            session.Workspace.ReloadChangedAsync(Arg.Any<CancellationToken>()).Returns<Task<string?>>(_ => throw new IOException("the disk is gone"));
        }
        else
        {
            session.Workspace.ReloadChangedAsync(Arg.Any<CancellationToken>()).Returns("Prog.bas can't be read");
        }

        var refusal = await Assert.ThrowsAsync<JsonRpcException>(() => session.SendAsync(new ContinueArguments { ThreadId = 1 }));

        var why = throws ? "the disk is gone" : "Prog.bas can't be read";
        StringAssert.Contains(refusal.Message, why);
        StringAssert.Contains((await session.NextAsync<OutputEvent>(output => output.Category == OutputEventCategory.StandardError)).Output, why);
        await session.Debugging.DidNotReceiveWithAnyArgs().ResumeAsync(default, default);
    }

    // two requests to go on, the second while the first is loading what is saved: the second loads, checks and goes on once the first has started the program.
    // The handlers are asked directly, so that the second is in the adapter before the first is let go: what a request does before it waits is done by the time
    // its handler returns the task.
    [TestMethod]
    public async Task TwoRequestsToGoOn_LoadCheckAndGoOn_OneAfterTheOther()
    {
        await using var session = new Session();
        await StartedAndWaitingAsync(session);
        var order = new List<string>();
        var release = new TaskCompletionSource();
        session.Workspace.ReloadChangedAsync(Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            bool first;
            lock (order)
            {
                order.Add("reload");
                first = order.Count == 1;
            }

            if (first)
            {
                await release.Task;
            }

            return (string?)null;
        });
        session.Debugging.ResumeAsync(Arg.Any<StepKind?>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(Suspended()));

        var first = session.Adapter.Handle(new ContinueArguments { ThreadId = 1 }, CancellationToken.None);
        var second = session.Adapter.Handle(new NextArguments { ThreadId = 1 }, CancellationToken.None);
        string[] whileHeld;
        lock (order)
        {
            whileHeld = [.. order];
        }

        var secondWaited = !second.IsCompleted;
        release.SetResult();
        await Task.WhenAll(first, second).WaitAsync(Patience);

        CollectionAssert.AreEqual(new[] { "reload" }, whileHeld, "the second does not load while the first is loading");
        Assert.IsTrue(secondWaited, "the second waits for the first");
        lock (order)
        {
            Assert.HasCount(2, order, "the second loads once the first is done with its own");
        }
    }

    // ---- a session attached to ----

    private static HostDebugStoppedParams HandlerStopped(int line) => new() { Stop = new ExecuteResult { Outcome = ExecutionOutcome.Suspended, ErrorLine = line, ErrorModule = "Prog" } };

    private static async Task AttachedAsync(Session session)
    {
        await session.StartAsync();
        _ = await session.SendAsync(new AttachRequestArguments());
        _ = await session.SendAsync(new ConfigurationDoneArguments());
    }

    [TestMethod]
    public async Task AnAttach_RunsNoProgram()
    {
        await using var session = new Session();

        await AttachedAsync(session);

        await session.Workspace.Received(1).OpenAsync(Arg.Any<CancellationToken>());
        await session.Workspace.DidNotReceiveWithAnyArgs().StartAsync(default!, default!, default);
    }

    [TestMethod]
    public async Task AHandlerThatStops_InASessionAttachedTo_IsTaken_AndIsAStoppedEvent()
    {
        await using var session = new Session();
        session.Debugging.StackAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(StackAt(line: 3, procedure: "Clicked")));
        await AttachedAsync(session);

        var answer = await session.Stops.StoppedAsync(HandlerStopped(line: 3), CancellationToken.None);

        Assert.IsTrue(answer.Taken);
        var stopped = await session.NextAsync<StoppedEvent>();
        Assert.AreEqual(StoppedEventReason.Breakpoint, stopped.Reason);
        Assert.AreEqual(1, stopped.ThreadId);
    }

    [TestMethod]
    public async Task AHandlerThatIsOver_InASessionAttachedTo_LeavesTheSession_ToTakeTheNextStop()
    {
        await using var session = new Session();
        session.Debugging.StackAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(StackAt(line: 3, procedure: "Clicked")));
        session.Debugging.ResumeAsync(null, Arg.Any<CancellationToken>()).Returns(Task.FromResult(new ExecuteResult { Outcome = ExecutionOutcome.Completed, Output = ["clicked"] }));
        await AttachedAsync(session);
        _ = await session.Stops.StoppedAsync(HandlerStopped(line: 3), CancellationToken.None);
        _ = await session.NextAsync<StoppedEvent>();

        _ = await session.SendAsync(new ContinueArguments { ThreadId = 1 });
        Assert.AreEqual("clicked\n", (await session.NextAsync<OutputEvent>()).Output);

        // the session goes on: the next click that stops is a stop of its own.
        Assert.IsTrue((await session.Stops.StoppedAsync(HandlerStopped(line: 3), CancellationToken.None)).Taken);
        _ = await session.NextAsync<StoppedEvent>();
    }

    [TestMethod]
    public async Task AHandlerThatStops_InALaunchedSession_IsNotTaken()
    {
        await using var session = new Session();
        session.Workspace.StartAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(new ExecuteResult { Outcome = ExecutionOutcome.Completed }));
        await session.StartAsync();
        await session.LaunchAsync();

        Assert.IsFalse((await session.Stops.StoppedAsync(HandlerStopped(line: 3), CancellationToken.None)).Taken);
    }

    [TestMethod]
    public async Task AHandlerThatStops_BeforeTheClientAttached_IsNotTaken()
    {
        await using var session = new Session();
        await session.StartAsync();

        Assert.IsFalse((await session.Stops.StoppedAsync(HandlerStopped(line: 3), CancellationToken.None)).Taken);
    }

    [TestMethod]
    public async Task AStatementOfTheDebugConsole_InASessionAttachedTo_RunsAsAtAPrompt()
    {
        await using var session = new Session();
        session.Workspace.RunStatementAsync("Form1.Show", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new ExecuteResult { Outcome = ExecutionOutcome.Completed, Output = ["shown"] }));
        await AttachedAsync(session);

        var response = await session.SendAsync(new EvaluateArguments { Expression = "Form1.Show", Context = EvaluateArgumentsContext.Repl });

        Assert.AreEqual(string.Empty, response.Result);
        Assert.AreEqual("shown\n", (await session.NextAsync<OutputEvent>()).Output);
        await session.Debugging.DidNotReceiveWithAnyArgs().ExecuteAsync(default, default!, default);
    }

    [TestMethod]
    public async Task AStatementOfTheDebugConsole_ThatFails_IsRefusedWithItsError()
    {
        await using var session = new Session();
        session.Workspace.RunStatementAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new ExecuteResult { Outcome = ExecutionOutcome.RuntimeError, ErrorNumber = 424, ErrorMessage = "Object required", ErrorTitle = "Run-time error" }));
        await AttachedAsync(session);

        var refusal = await Assert.ThrowsAsync<JsonRpcException>(() => session.SendAsync(new EvaluateArguments { Expression = "Nothing.Show", Context = EvaluateArgumentsContext.Repl }));

        StringAssert.Contains(refusal.Message, "Object required");
    }

    [TestMethod]
    public async Task ALaunch_AfterAnAttach_IsRefused()
    {
        await using var session = new Session();
        await AttachedAsync(session);

        _ = await Assert.ThrowsAsync<JsonRpcException>(() => session.LaunchAsync());
    }
}
