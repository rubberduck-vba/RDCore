using Microsoft.Extensions.Options;
using NSubstitute;
using RDCore.CLI;
using RDCore.CLI.Themes;
using RDCore.CLI.ConsoleIO;
using RDCore.CLI.ConsoleIO.Model;
using RDCore.SDK.Platform;
using Spectre.Console;
using System.IO.Abstractions.TestingHelpers;
using System.Text.Json;

namespace RDCore.Tests.Cli;

[TestClass]
public sealed class AppThemeTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-themes-root");

    private readonly MockFileSystem _fileSystem = new();
    private readonly IPlatformEnvironment _platform = Substitute.For<IPlatformEnvironment>();

    private static AppTheme BuiltInDefault()
        => new(new AppThemeLoaderService(new MockFileSystem()).LoadBuiltIn().Single(theme => theme.Name == "dark"));

    // the names of the themes rdc is built with, as their own files name them.
    private static string[] BuiltInNames()
        => [.. typeof(AppTheme).Assembly.GetManifestResourceNames()
            .Where(name => name.EndsWith(".theme", StringComparison.OrdinalIgnoreCase))
            .Select(name =>
            {
                using var stream = typeof(AppTheme).Assembly.GetManifestResourceStream(name)!;
                return JsonSerializer.Deserialize<ThemeDocument>(stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!.Name;
            })];

    private async Task<AppThemeService> InitializedAsync(AppOptions options)
    {
        var service = new AppThemeService(Options.Create(options), new AppThemeLoaderService(_fileSystem), Substitute.For<IConsoleShellFrame>(), _platform);
        await service.InitializeAsync(CancellationToken.None);
        return service;
    }

    private void AddTheme(string folder, string name)
        => _fileSystem.AddFile(Path.Combine(folder, $"{name}.theme"), new MockFileData($$"""{ "name": "{{name}}" }"""));

    [TestMethod]
    public void BuiltInDefault_ResolvesEveryStyleToAParseableToken()
    {
        var theme = BuiltInDefault();

        foreach (var kind in Enum.GetValues<MessageKind>())
        {
            foreach (var part in new[] { MessagePart.Title, MessagePart.Body, MessagePart.Verbose, MessagePart.Timestamp, MessagePart.Metric, MessagePart.StackTrace })
            {
                var token = theme.GetStyle(kind, part);
                _ = Style.Parse(token); // throws if the resolver produced garbage
            }
        }

        // palette reference (#e95653) — not the literal "error" string.
        StringAssert.StartsWith(theme.GetStyle(MessageKind.Error, MessagePart.Body), "#");
    }

    [TestMethod]
    public void UnknownValue_FallsBackToDefaultToken()
    {
        var theme = new AppTheme(new ThemeDocument
        {
            Messages = new() { ["error"] = new() { Body = "not-a-real-colour-name" } },
        });

        Assert.AreEqual(AppTheme.FallbackToken, theme.GetStyle(MessageKind.Error, MessagePart.Body));
    }

    [TestMethod]
    public async Task Service_SetTheme_RejectsUnknownName()
    {
        var service = await InitializedAsync(new AppOptions());

        Assert.IsTrue(service.SetTheme("dark"));
        Assert.IsFalse(service.SetTheme("does-not-exist"));
        Assert.AreEqual("dark", service.Theme.Name);
    }

    // an installed rdc is started from any folder, and none has a Themes folder of its own.
    [TestMethod]
    public async Task Service_OffersEveryBuiltInTheme_WithNoThemesFolder()
    {
        _platform.Resolve(Arg.Any<string>()).Returns(call => Path.Combine(Root, call.Arg<string>()));

        var service = await InitializedAsync(new AppOptions());

        CollectionAssert.AreEquivalent(BuiltInNames(), service.ThemeNames.ToArray());
        Assert.IsTrue(service.SetTheme("light"));
        Assert.AreEqual("light", service.Theme.Name);
    }

    [TestMethod]
    public async Task Service_FindsAUsersThemes_InARelativeFolder_UnderThePlatformRoot()
    {
        var options = new AppOptions();
        _platform.Resolve(options.ThemesDiscoveryPath).Returns(Path.Combine(Root, "Themes"));
        AddTheme(Path.Combine(Root, "Themes"), "mine");

        var service = await InitializedAsync(options);

        Assert.IsTrue(service.SetTheme("mine"));
    }

    [TestMethod]
    public async Task Service_FindsAUsersThemes_InAnAbsoluteFolder_AsGiven()
    {
        var folder = Path.Combine(Root, "Mine");
        AddTheme(folder, "mine");

        var service = await InitializedAsync(new AppOptions { ThemesDiscoveryPath = folder });

        Assert.IsTrue(service.SetTheme("mine"));
        _platform.DidNotReceive().Resolve(Arg.Any<string>());
    }
}
