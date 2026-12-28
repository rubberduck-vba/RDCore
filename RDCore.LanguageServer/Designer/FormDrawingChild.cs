using Microsoft.Extensions.Logging;
using RDCore.SDK.Client;
using RDCore.SDK.Platform;
using RDCore.SDK.Platform.Components;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace RDCore.LanguageServer.Designer;

// the process that draws forms, as the language server sees it: a line it is sent, and the line it answers.
internal interface IFormDrawingChild : IDisposable
{
    // the answer, or null when the process ended instead.
    Task<string?> AskAsync(string request);
}

// rdc in its designer mode, over its standard streams. The end of its input ends it, whether this process closes it or dies.
internal sealed class FormDrawingChild : IFormDrawingChild
{
    // FormDrawingServer.Mode, of an assembly the language server does not load.
    private const string Mode = "designer";

    private readonly Process _process;

    private FormDrawingChild(Process process) => _process = process;

    public static FormDrawingChild Start(IPlatformEnvironment platform, IPlatformCompositionService composition, ILogger logger)
        => Start(PlatformRootConfinement.Confined(platform.Root, platform.Resolve(composition.GetManifest().HostService), AppContext.BaseDirectory),
            platform.Root, logger);

    public static FormDrawingChild Start(string executable, string platformRoot, ILogger logger)
    {
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory = Path.GetDirectoryName(executable),
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = utf8,
            StandardOutputEncoding = utf8,
            StandardErrorEncoding = utf8,
        };
        info.Environment[RDCoreServerProcess.ModeEnvironmentVariable] = Mode;
        info.Environment[RDCoreLanguageServerLaunch.PlatformRootEnvironmentVariable] = platformRoot;
        // what is wrong with a document is said in the client's language, which this process has taken.
        info.ArgumentList.Add(CultureInfo.CurrentUICulture.Name);

        var process = Process.Start(info) ?? throw new InvalidOperationException($"'{executable}' was not started.");
        process.ErrorDataReceived += (_, line) =>
        {
            if (line.Data is { } data)
            {
                logger.LogWarning("[form drawing] {line}", data);
            }
        };
        process.BeginErrorReadLine();
        return new FormDrawingChild(process);
    }

    public async Task<string?> AskAsync(string request)
    {
        try
        {
            await _process.StandardInput.WriteLineAsync(request);
            await _process.StandardInput.FlushAsync();
            return await _process.StandardOutput.ReadLineAsync();
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        try
        {
            _process.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // it ended meanwhile.
        }

        _process.Dispose();
    }
}
