using RDCore.CLI.App.Mcp;
using RDCore.LanguageServer.Assistant;
using RDCore.SDK.Assistant;
using RDCore.SDK.Platform;
using RDCore.Tests.Client;
using System.Diagnostics;
using System.Globalization;
using System.IO.Abstractions.TestingHelpers;
using System.Text;
using System.Text.Json.Nodes;

namespace RDCore.Tests.Cli;

/// <summary>
/// <c>rdc mcp --workspace &lt;path&gt;</c> brings the platform up as a client and serves its tools to an assistant's host over standard input and output,
/// where nothing is written but the MCP messages.
/// </summary>
[TestClass]
public sealed class McpCommandTests
{
    // a cap on a hang, not a budget: each wait is on the process itself, which a loaded machine starts and stops as late as it does.
    private static readonly TimeSpan Bound = TimeSpan.FromMinutes(5);

    // the most times a tool is called while it is answered that the workspace is loading; each answer comes once the server's own wait for the load runs out.
    private const int LoadingCalls = 10;

    [TestMethod]
    [DataRow(new[] { "--workspace", "Work" }, "Work")]
    [DataRow(new[] { "--workspace=Work" }, "Work")]
    [DataRow(new[] { "--workspace", "Work", "--language", "vb6" }, "Work", DisplayName = "with a client's option after it")]
    [DataRow(new[] { "--language", "vb6", "--workspace", "Work" }, "Work", DisplayName = "with a client's option before it")]
    [DataRow(new string[0], null)]
    [DataRow(new[] { "--workspace" }, null)]
    [DataRow(new[] { "--workspace=" }, null)]
    [DataRow(new[] { "Work" }, null)]
    [DataRow(new[] { "--workspace", "Work", "--other" }, null, DisplayName = "with an option no client has")]
    public void TheWorkspace_IsTheOneOfAClientsCommandLine(string[] args, string? expected)
        // a relative workspace is read against the current directory, as the shell that started rdc reads it.
        => Assert.AreEqual(expected is null ? null : Path.GetFullPath(expected), McpCommand.WorkspaceOf(args));

    [TestMethod]
    public async Task ACommandLineWithoutAWorkspace_IsRefused_WithTheUsage()
    {
        var error = new StringWriter();

        var exitCode = await new McpCommand(new MockFileSystem(), error).ExecuteAsync([], CancellationToken.None);

        Assert.AreEqual(McpCommand.Refused, exitCode);
        StringAssert.Contains(error.ToString(), "rdc mcp --workspace");
    }

    [TestMethod]
    public async Task AWorkspaceThatIsNoFolder_IsRefused()
    {
        var error = new StringWriter();
        var fileSystem = new MockFileSystem();
        var missing = Path.GetFullPath("missing");

        var exitCode = await new McpCommand(fileSystem, error).ExecuteAsync(["--workspace", "missing"], CancellationToken.None);

        Assert.AreEqual(McpCommand.Refused, exitCode);
        StringAssert.Contains(error.ToString(), missing);
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [TestCategory("Platform")]
    [Timeout(600_000, CooperativeCancellation = true)]
    [DataRow(new string[0], DisplayName = "the workspace alone")]
    [DataRow(new[] { "--language", "vb6" }, DisplayName = "a client's option after the workspace")]
    public async Task AnMcpSession_IsAnsweredAtOnce_ServesTheTools_AndEndsWithStandardInput(string[] options)
    {
        await using var session = McpSession.Start(options, ("Module1.bas", string.Join("\r\n",
            "Attribute VB_Name = \"Module1\"",
            "Option Explicit",
            "Public Function Twice(ByVal value As Long) As Long",
            "    Twice = value * 2",
            "End Function",
            "")));

        var listed = await session.AskAsync("tools/list", null);
        var names = listed["result"]!["tools"]!.AsArray().Select(tool => (string)tool!["name"]!).ToList();
        CollectionAssert.IsSubsetOf(
            new[] { CoreAssistantTools.GetDiagnostics, CoreAssistantTools.FindSymbol, CoreAssistantTools.References, CoreAssistantTools.Definition }, names);

        // asked right after start, and answered from the workspace once it is loaded.
        var found = await session.CallLoadedAsync(CoreAssistantTools.FindSymbol, new JsonObject { ["query"] = "Twice" });

        Assert.IsFalse((bool)found["result"]!["isError"]!, found.ToJsonString());
        var symbol = found["result"]!["structuredContent"]!["symbols"]!.AsArray().Single()!;
        Assert.AreEqual("Twice", (string?)symbol["name"], found.ToJsonString());
        Assert.AreEqual("Module1.bas", (string?)symbol["location"]!["path"], found.ToJsonString());

        // the host ends the session by closing its end.
        foreach (var line in await session.EndAsync())
        {
            Assert.AreEqual("2.0", (string?)JsonNode.Parse(line)?["jsonrpc"], $"standard output has only MCP messages: {line}");
        }
    }

    // a form's built-in members (Show, Caption) are members of a Visual Basic 6.0 form, and of no RD-VBA one, where VBC09316 says the member is not found.
    // The core extension analyzes the module in each language: RDC01001 is its finding on a name shorter than 3 characters.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [TestCategory("Platform")]
    [Timeout(600_000, CooperativeCancellation = true)]
    [DataRow("Probe.vbp", new string[0], false, DisplayName = "a project imported from a .vbp, no language given: Visual Basic 6.0")]
    [DataRow("Probe.vbp", new[] { "--language", "vb6" }, false, DisplayName = "the same, the language given after the workspace")]
    [DataRow(null, new string[0], true, DisplayName = "a project that was not imported, no language given: RD-VBA")]
    public async Task TheLanguage_IsTheProjectsUnlessOneIsGiven(string? sourceProject, string[] options, bool notFound)
    {
        var imported = sourceProject is null ? string.Empty : $", \"SourceProject\": \"{sourceProject}\"";
        await using var session = McpSession.Start(options,
            (".rdproj", $$"""
                { "Version": "0.1.0", "ProjectInfo": { "Name": "Probe",
                    "Modules": [ { "RelativeUri": "Module1.bas" }, { "RelativeUri": "Form1.frm" } ]{{imported}} } }
                """),
            ("Form1.frm", string.Join("\r\n",
                "VERSION 5.00",
                "Begin VB.Form Form1 ",
                "   Caption         =   \"Form1\"",
                "   ClientHeight    =   3195",
                "End",
                "Attribute VB_Name = \"Form1\"",
                "Attribute VB_GlobalNameSpace = False",
                "Attribute VB_Creatable = False",
                "Attribute VB_PredeclaredId = True",
                "Attribute VB_Exposed = False",
                "Option Explicit",
                "")),
            ("Module1.bas", string.Join("\r\n",
                "Attribute VB_Name = \"Module1\"",
                "Option Explicit",
                "Public Sub Main()",
                "    Dim n As Long",
                "    Form1.Show",
                "    Debug.Print Form1.Caption, n",
                "    Unload Form1",
                "End Sub",
                "")));

        var diagnosed = await session.CallLoadedAsync(CoreAssistantTools.GetDiagnostics, new JsonObject { ["path"] = "Module1.bas" });

        Assert.IsFalse((bool)diagnosed["result"]!["isError"]!, diagnosed.ToJsonString());
        var codes = diagnosed["result"]!["structuredContent"]!["diagnostics"]!.AsArray().Select(diagnostic => (string?)diagnostic!["code"]).ToList();
        CollectionAssert.Contains(codes, "RDC01001", diagnosed.ToJsonString());
        Assert.AreEqual(notFound, codes.Contains("VBC09316"), diagnosed.ToJsonString());
        await session.EndAsync();
    }

    // rdc mcp on a workspace of its own, in a temporary folder that also holds its user data and its logs, initialized as an assistant's host initializes it:
    // the root's rdc, beside its manifest, so that its root is its own folder.
    private sealed class McpSession : IAsyncDisposable
    {
        private readonly string _root;
        private readonly Process _rdc;
        private readonly Task<string> _errors;
        private readonly List<string> _lines = [];
        private int _id;

        private McpSession(string root, Process rdc)
        {
            _root = root;
            _rdc = rdc;
            _errors = rdc.StandardError.ReadToEndAsync();
        }

        public static McpSession Start(string[] options, params (string Name, string Text)[] files)
        {
            var root = Path.Combine(Path.GetTempPath(), "RDCore", "mcp", Guid.NewGuid().ToString("N"));
            var workspace = Directory.CreateDirectory(Path.Combine(root, "Workspace")).FullName;
            foreach (var (name, text) in files)
            {
                File.WriteAllText(Path.Combine(workspace, name), text);
            }

            var start = new ProcessStartInfo(TestPlatformRoot.Rdc)
            {
                ArgumentList = { "mcp", "--workspace", workspace },
                WorkingDirectory = workspace,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = new UTF8Encoding(false),
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var option in options)
            {
                start.ArgumentList.Add(option);
            }

            start.Environment[PlatformEnvironment.UserDataEnvironmentVariable] = Path.Combine(root, "User");
            start.Environment[PlatformEnvironment.LogsEnvironmentVariable] = Path.Combine(root, "Logs");
            return new McpSession(root, Process.Start(start)!);
        }

        // a request, and the line rdc answers it with. The session's first is initialize, answered at once, then the notification that it is initialized.
        public async Task<JsonObject> AskAsync(string method, JsonObject? parameters)
        {
            if (_id == 0)
            {
                var initialized = await SendAsync("initialize", JsonNode.Parse(
                    """{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"test","version":"1"}}""")!.AsObject());
                Assert.AreEqual(McpToolServer.ProtocolVersion, (string)initialized["result"]!["protocolVersion"]!);
                await _rdc.StandardInput.WriteAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""" + "\n");
            }

            return await SendAsync(method, parameters);
        }

        private async Task<JsonObject> SendAsync(string method, JsonObject? parameters)
        {
            var request = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = ++_id, ["method"] = method };
            if (parameters is not null)
            {
                request["params"] = parameters;
            }

            await _rdc.StandardInput.WriteAsync(request.ToJsonString() + "\n");
            await _rdc.StandardInput.FlushAsync();
            var line = await _rdc.StandardOutput.ReadLineAsync().WaitAsync(Bound) ?? throw new AssertFailedException($"rdc ended: {await _errors}");
            _lines.Add(line);
            var answer = JsonNode.Parse(line)!.AsObject();
            Assert.AreEqual(_id, (int)answer["id"]!, line);
            return answer;
        }

        // a tool's answer from the workspace once it is loaded. A tool called before the workspace is defined may be answered that it is still loading, which
        // tells the assistant to call it again: it is called again on that answer, and on no other, up to a number of calls that fails the test.
        public async Task<JsonObject> CallLoadedAsync(string tool, JsonObject arguments)
        {
            string[] loading = [.. new[] { "en", "fr" }.Select(language
                => AssistantToolTexts.ResourceManager.GetString(nameof(AssistantToolTexts.WorkspaceLoading), new CultureInfo(language))!)];
            for (var calls = 1; ; calls++)
            {
                var answer = await AskAsync("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = arguments.DeepClone() });
                if (answer["result"]?["isError"] is not { } refused || !(bool)refused || !loading.Contains((string?)answer["result"]!["content"]![0]!["text"]))
                {
                    return answer;
                }

                Assert.IsTrue(calls < LoadingCalls, $"{tool} was still answered that the workspace is loading after {calls} calls: {answer.ToJsonString()}");
            }
        }

        // the host closes its end, which ends the session: what rdc wrote to its standard output, line by line, once it has exited with 0.
        public async Task<IReadOnlyList<string>> EndAsync()
        {
            _rdc.StandardInput.Close();
            var rest = await _rdc.StandardOutput.ReadToEndAsync().WaitAsync(Bound);
            await _rdc.WaitForExitAsync().WaitAsync(Bound);
            _lines.AddRange(rest.Split('\n', StringSplitOptions.RemoveEmptyEntries));
            Assert.AreEqual(0, _rdc.ExitCode, await _errors.WaitAsync(Bound));
            return _lines;
        }

        public ValueTask DisposeAsync()
        {
            if (!_rdc.HasExited)
            {
                _rdc.Kill(entireProcessTree: true);
            }

            _rdc.Dispose();
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // the folder is a temporary one.
            }

            return ValueTask.CompletedTask;
        }
    }
}
