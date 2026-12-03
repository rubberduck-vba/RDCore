using Microsoft.Extensions.Options;
using RDCore.CLI.ConsoleIO;
using RDCore.SDK.Platform;
using System.IO.Abstractions;
using System.Reflection;
using System.Text.Json;

namespace RDCore.CLI.Themes;

/// <summary>
/// Loads <see cref="ThemeDocument"/>s: the built-in ones plus any on disk.
/// </summary>
public interface IAppThemeLoaderService
{
    /// <summary>
    /// The themes compiled into the assembly (<c>rdc-dark</c>, the default, and the others). Always available, wherever rdc is started from.
    /// </summary>
    IReadOnlyList<ThemeDocument> LoadBuiltIn();

    /// <summary>Every <c>*.theme</c> under <paramref name="directory"/> that parses; empty if the folder is absent.</summary>
    Task<IReadOnlyList<ThemeDocument>> DiscoverAsync(string directory, CancellationToken token);
}

/// <inheritdoc/>
public sealed class AppThemeLoaderService(IFileSystem fileSystem) : IAppThemeLoaderService
{
    private static readonly JsonSerializerOptions _json = new() { PropertyNameCaseInsensitive = true };

    /// <inheritdoc/>
    public IReadOnlyList<ThemeDocument> LoadBuiltIn()
    {
        var assembly = Assembly.GetExecutingAssembly();
        return [.. assembly.GetManifestResourceNames()
            .Where(name => name.EndsWith(".theme", StringComparison.OrdinalIgnoreCase))
            .Select(name =>
            {
                using var stream = assembly.GetManifestResourceStream(name)!;
                return JsonSerializer.Deserialize<ThemeDocument>(stream, _json);
            })
            .OfType<ThemeDocument>()];
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<ThemeDocument>> DiscoverAsync(string directory, CancellationToken token)
    {
        if (!fileSystem.Directory.Exists(directory))
        {
            return [];
        }

        var documents = new List<ThemeDocument>();
        foreach (var file in fileSystem.Directory.EnumerateFiles(directory, "*.theme"))
        {
            try
            {
                var content = await fileSystem.File.ReadAllTextAsync(file, token);
                if (JsonSerializer.Deserialize<ThemeDocument>(content, _json) is ThemeDocument document)
                {
                    documents.Add(document);
                }
            }
            catch (Exception)
            {
                // a malformed theme file is skipped, not fatal.
            }
        }
        return documents;
    }
}

/// <summary>Holds the loaded themes and the current selection.</summary>
public interface IAppThemeService
{
    /// <summary>The active theme (the neutral built-in when theming is disabled or nothing loaded).</summary>
    AppTheme Theme { get; }

    /// <summary>The names of every loaded theme.</summary>
    IReadOnlyCollection<string> ThemeNames { get; }

    /// <summary>Selects a loaded theme by name. Returns <c>false</c> (and keeps the current theme) if the name is unknown.</summary>
    bool SetTheme(string name);

    /// <summary>
    /// Loads the built-in themes and any themes under the configured discovery path.
    /// </summary>
    Task InitializeAsync(CancellationToken token);
}

/// <inheritdoc/>
public sealed class AppThemeService(IOptions<AppOptions> options, IAppThemeLoaderService loader, IConsoleShellFrame frame, IPlatformEnvironment platform)
    : IAppThemeService
{
    private readonly Dictionary<string, AppTheme> _themes = new(StringComparer.OrdinalIgnoreCase);
    private string _selection = "dark";

    /// <inheritdoc/>
    public IReadOnlyCollection<string> ThemeNames => _themes.Keys;

    /// <inheritdoc/>
    public AppTheme Theme
        => options.Value.ThemesEnabled && _themes.TryGetValue(_selection, out var theme) ? theme : AppTheme.Neutral;

    /// <inheritdoc/>
    public bool SetTheme(string name)
    {
        if (!_themes.ContainsKey(name))
        {
            return false;
        }
        _selection = name;
        frame.Apply(Theme.ShellBackground, Theme.ShellForeground);
        return true;
    }

    /// <inheritdoc/>
    public async Task InitializeAsync(CancellationToken token)
    {
        if (!options.Value.ThemesEnabled)
        {
            return;
        }

        foreach (var document in loader.LoadBuiltIn())
        {
            Add(document);
        }

        // a user's theme of a built-in's name replaces it.
        if (UserThemesFolder() is { } folder)
        {
            foreach (var document in await loader.DiscoverAsync(folder, token))
            {
                Add(document);
            }
        }
        _selection = _themes.ContainsKey(options.Value.Theme) ? options.Value.Theme : "dark";
    }

    // a relative folder is under the platform root, never the working directory: an installed rdc is started from anywhere. None is named by an empty path.
    private string? UserThemesFolder()
    {
        var path = options.Value.ThemesDiscoveryPath;
        return string.IsNullOrWhiteSpace(path) ? null : Path.IsPathRooted(path) ? path : platform.Resolve(path);
    }

    private void Add(ThemeDocument document) => _themes[document.Name] = new AppTheme(document);
}
