using Microsoft.Extensions.DependencyModel;
using RDCore.SDK.Platform;
using RDCore.SDK.Server.Configuration;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RDCore.Tests.Client;

/// <summary>
/// A platform root as a deployment has it, for the tests that start the language server as an IDE does
/// (<see cref="RDCore.SDK.Client.RDCoreLanguageServerLaunch"/>) and those that start <c>rdc</c>: the components this test run built, at the root, and a
/// manifest that names them relative to it; the core extension in its folder of the root's extensions, described and allowed as a deployment has it.
/// <c>rdc</c> is beside the manifest, as it is in a deployment, so its root is its own folder. A launch runs only the executables under its root, so the
/// test run's own folder is copied in, once for the run; nothing the platform runs writes to its root, and every test that starts it shares this one.
/// </summary>
[TestClass]
public static class TestPlatformRoot
{
    // what a root's folder is named, under the folder the roots are made in.
    private const string Prefix = "platform-";

    // a root left by a run that was stopped before its cleanup (a killed test host) is taken away by a later run, once it is this old: a run that is still
    // going is never as old as that.
    internal static readonly TimeSpan Abandoned = TimeSpan.FromDays(1);

    // the extension the platform bundles, whose analysis is the platform's diagnostics.
    private const string CoreExtension = "RDCore.Diagnostics";

    private static readonly Lock Gate = new();
    private static string? _directory;

    /// <summary>The root, made the first time a test asks for it. A copy that failed is not kept: the next test to ask makes the root again.</summary>
    public static string Directory
    {
        get
        {
            lock (Gate)
            {
                return _directory ??= Create(Path.Combine(Path.GetTempPath(), "RDCore"), new DirectoryInfo(AppContext.BaseDirectory), DateTime.UtcNow,
                    new DirectoryInfo(RDCore.Tests.Runtime.Libraries.ShippedLibrariesTests.Symbols), CoreExtension);
            }
        }
    }

    /// <summary>
    /// The root's <c>rdc</c>, beside its manifest: started with no root named, its root is its own folder.
    /// </summary>
    public static string Rdc => Path.Combine(Directory, AppHost("rdc"));

    private static string AppHost(string name) => OperatingSystem.IsWindows() ? $"{name}.exe" : name;

    /// <summary>
    /// Makes a root in <paramref name="folder"/>, with a copy of <paramref name="components"/>, after taking away the roots there that were abandoned at
    /// <paramref name="now"/>. A copy that fails takes away the root it was making.
    /// </summary>
    /// <param name="folder">The folder the root is made in.</param>
    /// <param name="components">The build output the root's components are copied from.</param>
    /// <param name="now">When the root is made, which the roots there are swept at.</param>
    /// <param name="symbols">
    /// The descriptions of the libraries a project can reference, copied to the root's <see cref="PlatformEnvironment.SymbolsDirectory"/> folder as a
    /// deployment has them (the RDForms package's <c>VB</c> depends on <c>DAO</c>); none when <see langword="null"/>.
    /// </param>
    /// <param name="extension">
    /// The extension copied from <paramref name="components"/> to its folder of the root's extensions, with the files its own dependency file names, the
    /// manifest <c>rdc describe-ext</c> writes there, and the platform's settings that allow it; none when <see langword="null"/>.
    /// </param>
    internal static string Create(string folder, DirectoryInfo components, DateTime now, DirectoryInfo? symbols = null, string? extension = null)
    {
        Sweep(folder, now);

        var root = Path.Combine(folder, $"{Prefix}{Environment.ProcessId}-{Guid.NewGuid():N}");
        try
        {
            Copy(components, System.IO.Directory.CreateDirectory(root));
            if (symbols is not null)
            {
                var deployed = System.IO.Directory.CreateDirectory(Path.Combine(root, PlatformEnvironment.SymbolsDirectory));
                foreach (var description in symbols.EnumerateFiles("*" + RDCore.SDK.Runtime.Libraries.DirectoryLibrarySource.Extension))
                {
                    description.CopyTo(Path.Combine(deployed.FullName, description.Name));
                }
            }
            File.WriteAllText(Path.Combine(root, PlatformManifest.FileName), JsonSerializer.Serialize(new PlatformManifest
            {
                PlatformVersion = "0.1",
                GeneratedUtc = DateTime.UtcNow,
                ExtensionsDirectory = "Extensions",
                LangService = AppHost("RDCore.LanguageServer"),
                ParseServer = AppHost("RDCore.ParseServer"),
                HostService = AppHost("rdc"),
            }));
            if (extension is not null)
            {
                AddExtension(root, components, extension);
            }

            return root;
        }
        catch
        {
            Delete(root);
            throw;
        }
    }

    // an extension as the platform's publish leaves it: its executable and what its dependency file names, where the build put them (an asset of no runtime
    // at the folder's root, one of a runtime under runtimes/, a culture's resources in its folder); its own settings, which the test run's folder holds in the
    // extension's folder; the platform's settings that allow it; and the manifest rdc describe-ext writes, run from the extension's folder with the root
    // named two folders up. A file the dependency file names and the build did not copy fails the root, rather than leaving an extension that cannot start.
    private static void AddExtension(string root, DirectoryInfo components, string extension)
    {
        var folder = System.IO.Directory.CreateDirectory(Path.Combine(root, "Extensions", extension)).FullName;
        DependencyContext dependencies;
        using (var deps = File.OpenRead(Path.Combine(components.FullName, $"{extension}.deps.json")))
        {
            dependencies = new DependencyContextJsonReader().Read(deps);
        }

        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { AppHost(extension), $"{extension}.deps.json", $"{extension}.runtimeconfig.json" };
        foreach (var library in dependencies.RuntimeLibraries)
        {
            foreach (var group in library.RuntimeAssemblyGroups.Concat(library.NativeLibraryGroups))
            {
                files.UnionWith(group.AssetPaths.Select(path => string.IsNullOrEmpty(group.Runtime) ? Path.GetFileName(path) : path));
            }

            files.UnionWith(library.ResourceAssemblies.Select(resource => Path.Combine(resource.Locale, Path.GetFileName(resource.Path))));
        }

        foreach (var file in files)
        {
            var to = Path.Combine(folder, file);
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(Path.Combine(components.FullName, file), to);
        }

        var allowed = new JsonObject { ["Extensions"] = new JsonObject { ["Allowed"] = new JsonArray(extension) } };
        File.WriteAllText(Path.Combine(root, PlatformEnvironment.SettingsFileName),
            new JsonObject { [SettingsSchema.Root] = new JsonObject { ["Platform"] = allowed } }.ToJsonString());

        var describe = new ProcessStartInfo(Path.Combine(root, AppHost("rdc")))
        {
            ArgumentList =
            {
                "describe-ext", AppHost(extension), "--description", "RDCore core inspection extension.", "--overwrite", "--unsafe-dev-mode",
                "--platform-root", Path.Combine("..", ".."),
            },
            WorkingDirectory = folder,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        // the standard error is read as it comes, so that neither stream fills while the other is read to its end.
        var errors = new System.Text.StringBuilder();
        using var describing = Process.Start(describe)!;
        describing.ErrorDataReceived += (_, line) => errors.AppendLine(line.Data);
        describing.BeginErrorReadLine();
        var output = describing.StandardOutput.ReadToEnd();
        describing.WaitForExit();
        if (describing.ExitCode != 0)
        {
            throw new InvalidOperationException($"rdc describe-ext {extension} exited with {describing.ExitCode}: {output}{errors}");
        }
    }

    /// <summary>
    /// Takes away the roots in <paramref name="folder"/> that were last written <see cref="Abandoned"/> or longer before <paramref name="now"/>, of a run whose
    /// process is not running, and no other folder.
    /// </summary>
    /// <remarks>
    /// A root's age is when it was made, not how long its run has to go: a run paused in a debugger, or another's long run on the same machine, is still using
    /// one older than that. Deleting a folder deletes every file no process holds before it fails on one that is held, so a root is taken away only once the
    /// process its name gives (<c>platform-&lt;pid&gt;-&lt;guid&gt;</c>) is not running.
    /// </remarks>
    internal static void Sweep(string folder, DateTime now)
    {
        if (!System.IO.Directory.Exists(folder))
        {
            return;
        }

        foreach (var root in new DirectoryInfo(folder).EnumerateDirectories($"{Prefix}*"))
        {
            if (now - root.LastWriteTimeUtc >= Abandoned && !IsRunning(root.Name))
            {
                Delete(root.FullName);
            }
        }
    }

    // whether the process that made a root is running. A process that has since taken its id keeps the root until it ends, which errs on the side of keeping it.
    private static bool IsRunning(string root)
    {
        var id = root[Prefix.Length..].Split('-')[0];
        if (!int.TryParse(id, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var processId))
        {
            return false;
        }

        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private static void Copy(DirectoryInfo from, DirectoryInfo to)
    {
        foreach (var file in from.EnumerateFiles())
        {
            // the copy keeps the mode of the file it copies, so an app host is still an executable elsewhere than on Windows.
            file.CopyTo(Path.Combine(to.FullName, file.Name));
        }

        foreach (var directory in from.EnumerateDirectories())
        {
            Copy(directory, to.CreateSubdirectory(directory.Name));
        }
    }

    private static void Delete(string root)
    {
        try
        {
            if (System.IO.Directory.Exists(root))
            {
                System.IO.Directory.Delete(root, recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // a process of a test that timed out may still hold a file: the folder is a temporary one, and a later run's sweep takes it away.
        }
    }

    [AssemblyCleanup]
    public static void Cleanup()
    {
        lock (Gate)
        {
            if (_directory is { } root)
            {
                Delete(root);
            }
        }
    }
}
