using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RDCore.SDK.Client;
using RDCore.SDK.Platform;

namespace RDCore.Tests.Platform;

/// <summary>
/// A server of the platform writes nothing to its console. Its client is on a pipe, its log is in its file, and the process that starts it may redirect its
/// standard output and never read it: a console logger then filled that pipe, and every thread that logged blocked.
/// </summary>
[TestCategory(TestCategories.Wide)]
[TestClass]
[TestCategory(TestCategories.Slow)]
[TestCategory("Platform")]
public sealed class ServerConsoleTests
{
    // a cap on a hang, not a budget: each wait is on the process itself, which a loaded machine starts and stops as late as it does.
    private static readonly TimeSpan Bound = TimeSpan.FromMinutes(5);

    // what is tested is the invariant: not one byte on the standard output, through the server's start, its work and its end, and its log in its file
    // instead. The hang itself needed the language server's flood, with its children and the published platform, which a test run does not have: it was
    // reproduced and checked end to end with the published platform. Every read from the server is bounded, so that a server that stops
    // answering fails the test rather than hang it.
    [TestMethod]
    public async Task AServer_WhoseStandardOutputNobodyReads_WritesNothingToIt_AndLogsToItsFile()
    {
        var root = Path.Combine(Path.GetTempPath(), "RDCore", "server-console", Guid.NewGuid().ToString("N"));
        var workspace = Path.Combine(root, "Workspace");
        Directory.CreateDirectory(workspace);
        var pipe = PlatformPipeName.New(CoreServerComponent.ParsingServer);
        var server = Path.Combine(AppContext.BaseDirectory, "RDCore.ParseServer.dll");

        // started as a client starts it: its standard output redirected, and never read.
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            ArgumentList = { server, "--pipe-name", pipe, "--workspace", new Uri(workspace).AbsoluteUri, "--client-process-id", Environment.ProcessId.ToString() },
            WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            Environment = { ["RDCORE_PLATFORM_ROOT"] = root, [PlatformEnvironment.LogsEnvironmentVariable] = Path.Combine(root, "Logs") },
        };

        using var process = Process.Start(start)!;
        try
        {
            using var connection = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
            await connection.ConnectAsync((int)Bound.TotalMilliseconds);
            var rpc = new JsonRpc(connection);

            _ = await rpc.RequestAsync("initialize", new JsonObject { ["processId"] = Environment.ProcessId, ["rootUri"] = new Uri(workspace).AbsoluteUri, ["capabilities"] = new JsonObject() });
            await rpc.NotifyAsync("initialized", new JsonObject());

            // some work, which the server logs (its handlers to its file only, through OmniSharp's own container; its host's narration to every provider it has).
            var module = new Uri(Path.Combine(workspace, "Module1.bas")).AbsoluteUri;
            for (var i = 0; i < 3; i++)
            {
                var answer = await rpc.RequestAsync("rdcore/parser/document", new JsonObject
                {
                    ["documentUri"] = module,
                    ["fragment"] = $"Option Explicit\r\nPublic Sub Main()\r\n    Debug.Print {i}\r\nEnd Sub\r\n",
                });
                Assert.IsNull(answer["error"], $"parse {i}: {answer["error"]}");
            }

            _ = await rpc.RequestAsync("shutdown", new JsonObject());
            await rpc.NotifyAsync("exit", new JsonObject());
            await process.WaitForExitAsync().WaitAsync(Bound);

            // nothing reached the console: not the host's narration as it started, not its footer as it ended (on main, 2,041 bytes of them). Its log is in
            // its file, which every server role has by default.
            Assert.AreEqual(string.Empty, await process.StandardOutput.ReadToEndAsync());
            Assert.IsNotEmpty(Directory.EnumerateFiles(root, "RDCore.ParseServer*.log", SearchOption.AllDirectories), "the server's file log");
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // the server's log may still be held as it goes: the folder is a temporary one.
            }
        }
    }

    // JSON-RPC 2.0 over the pipe, as LSP frames it: what the test needs of a client, and no more.
    private sealed class JsonRpc(Stream stream)
    {
        private int _id;

        public Task NotifyAsync(string method, JsonObject parameters) => WriteAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = parameters });

        public async Task<JsonObject> RequestAsync(string method, JsonObject parameters)
        {
            var id = ++_id;
            await WriteAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters });
            while (true)
            {
                // a request the server stops answering is the hang: the read is bounded, and fails the test rather than wait for ever.
                var message = await ReadAsync().WaitAsync(Bound);
                if (message["id"] is { } answered && message["method"] is null && answered.GetValue<int>() == id)
                {
                    return message;
                }

                // a request from the server is answered with nothing.
                if (message["id"] is { } asked && message["method"] is not null)
                {
                    await WriteAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = asked.DeepClone(), ["result"] = null });
                }
            }
        }

        private async Task WriteAsync(JsonObject message)
        {
            var body = Encoding.UTF8.GetBytes(message.ToJsonString());
            var header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
            await stream.WriteAsync(header);
            await stream.WriteAsync(body);
            await stream.FlushAsync();
        }

        private async Task<JsonObject> ReadAsync()
        {
            var header = new StringBuilder();
            var one = new byte[1];
            while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                if (await stream.ReadAsync(one) == 0)
                {
                    throw new EndOfStreamException("the server closed the pipe");
                }

                header.Append((char)one[0]);
            }

            var length = int.Parse(header.ToString().Split("Content-Length:")[1].Split("\r\n")[0].Trim());
            var body = new byte[length];
            await stream.ReadExactlyAsync(body);
            return JsonNode.Parse(body)!.AsObject();
        }
    }
}
