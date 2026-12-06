using RDCore.CLI.App.Configuration;
using RDCore.CLI.ConsoleIO;
using RDCore.CLI.ConsoleIO.Model;
using RDCore.SDK.Server.Configuration;
using System.Globalization;
using System.IO.Abstractions;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RDCore.CLI.App.Commands;

/// <summary>
/// <c>rdc config</c>: the shell's <c>CONFIG</c> in command mode (<see cref="ConfigCommand"/>) - what a user who cannot start the shell, or a script, sets and resets
/// the settings with, the platform not started. <c>rdc config --schema vscode [folder]</c> writes what the VS Code extension contributes for the platform's
/// settings (<see cref="VsCodeSettingsContribution"/>), its extensions' among them, so that the extension's manifest is made from a platform, never by hand.
/// </summary>
/// <param name="config">The verb.</param>
/// <param name="settings">The settings of the platform.</param>
/// <param name="fileSystem">The file system a schema is written to.</param>
/// <param name="writer">Where what it says is written.</param>
internal sealed class ConfigCliCommand(ConfigCommand config, IPlatformSettings settings, IFileSystem fileSystem, IConsoleMessageWriter writer) : ICliCommand
{
    /// <summary>
    /// The option that writes a schema of the settings.
    /// </summary>
    public const string SchemaOption = "--schema";

    /// <summary>
    /// The format of the schema VS Code's settings are contributed with.
    /// </summary>
    public const string VsCodeFormat = "vscode";

    /// <summary>
    /// The file the <c>contributes.configuration</c> of the extension's <c>package.json</c> is written to.
    /// </summary>
    public const string ConfigurationFile = "rdcore.configuration.json";

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public string Name => CommandNames.ConfigCommand.Name;

    public IReadOnlyList<string> Aliases => [CommandNames.ConfigCommand.Alias];

    public string Summary => Resources.Config_Summary;

    /// <summary>
    /// The file the texts of a language are written to, which the extension's <c>package.nls</c> file of that language takes them from:
    /// <c>rdcore.nls.json</c> for the first language (<see cref="SettingsSchema.Languages"/>), <c>rdcore.nls.fr.json</c> for French.
    /// </summary>
    /// <param name="language">The language.</param>
    public static string TextsFileOf(string language)
        => language.Equals(SettingsSchema.Languages[0], StringComparison.OrdinalIgnoreCase) ? "rdcore.nls.json" : $"rdcore.nls.{language}.json";

    // a value is the rest of the line, as the shell reads it: `rdc config Platform.Extensions.Allowed A, B`.
    public Task<int> ExecuteAsync(IReadOnlyList<string> args, CancellationToken token)
    {
        if (args.Count > 0 && args[0].Equals(SchemaOption, StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(WriteSchema([.. args.Skip(1)]));
        }

        var failed = false;
        foreach (var output in config.Run(string.Join(' ', args)))
        {
            if (output.Kind is { } kind)
            {
                failed |= kind == MessageKind.Error;
                Write(kind, output.Text, output.Detail);
            }
            else
            {
                writer.WriteLine(output.Text);
            }
        }

        return Task.FromResult(failed ? 1 : 0);
    }

    private int WriteSchema(IReadOnlyList<string> args)
    {
        if (args.Count is 0 or > 2 || !args[0].Equals(VsCodeFormat, StringComparison.OrdinalIgnoreCase))
        {
            Write(MessageKind.Error, Resources.Config_Schema_Usage);
            return 2;
        }

        var folder = fileSystem.Path.GetFullPath(args.Count == 2 ? args[1] : fileSystem.Directory.GetCurrentDirectory());
        var contribution = VsCodeSettingsContribution.Of(settings.SchemaIn);
        fileSystem.Directory.CreateDirectory(folder);
        WriteJson(fileSystem.Path.Combine(folder, ConfigurationFile), contribution.Configuration);
        foreach (var (language, texts) in contribution.Texts)
        {
            WriteJson(fileSystem.Path.Combine(folder, TextsFileOf(language)),
                new JsonObject(texts.Select(text => KeyValuePair.Create(text.Key, (JsonNode?)text.Value))));
        }

        var offered = contribution.Configuration.Sum(category => category!["properties"]!.AsObject().Count);
        Write(MessageKind.Success, string.Format(CultureInfo.CurrentCulture, Resources.Config_Schema_Written, offered, folder));
        return 0;
    }

    private void WriteJson(string path, JsonNode node) => fileSystem.File.WriteAllText(path, node.ToJsonString(Indented) + "\n");

    private void Write(MessageKind kind, string text, string? detail = null)
    {
        var message = new ConsoleMessageBuilder().WithKind(kind).WithTitle(ConfigCommand.Name).WithMessageBody(text);
        writer.WriteMessage(detail is { Length: > 0 } ? message.WithVerbose(detail) : message);
    }
}
