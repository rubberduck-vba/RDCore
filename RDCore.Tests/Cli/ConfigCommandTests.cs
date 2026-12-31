using Microsoft.Extensions.Configuration;
using NSubstitute;
using RDCore.CLI;
using RDCore.CLI.App.Commands;
using RDCore.CLI.App.Configuration;
using RDCore.CLI.App.Repl;
using RDCore.CLI.App.Repl.Commands;
using RDCore.CLI.App.VerboseMessages;
using RDCore.CLI.Themes;
using RDCore.Diagnostics;
using RDCore.CLI.ConsoleIO;
using RDCore.CLI.ConsoleIO.Model;
using RDCore.SDK.Extensibility;
using RDCore.SDK.Platform;
using RDCore.SDK.Platform.Commands;
using RDCore.SDK.Server.Configuration;
using System.IO.Abstractions.TestingHelpers;
using System.Text.Json.Nodes;

namespace RDCore.Tests.Cli;

/// <summary>
/// <c>CONFIG</c> shows the settings of the platform - its own, the console's, and its extensions' - and sets them for the user, in their own settings: never a value
/// a setting cannot be, never one only the deployment sets, and a setting that decides what a program may do to the machine with a ⚠️ callout.
/// </summary>
[TestClass]
public sealed class ConfigCommandTests
{
    private static readonly string UserFolder = Path.Combine(Path.GetTempPath(), "rdcore-config-user");
    private static readonly string UserFile = Path.Combine(UserFolder, UserSettingsStore.FileName);

    private readonly MockFileSystem _fileSystem = new();
    private readonly IExtensionsProvider _extensions = Substitute.For<IExtensionsProvider>();
    private readonly PlatformSettings _settings;

    public ConfigCommandTests()
    {
        var environment = Substitute.For<IPlatformEnvironment>();
        environment.UserDataDirectory.Returns(UserFolder);
        _extensions.Discover().Returns([Manifest()]);
        _settings = new PlatformSettings(_fileSystem, environment, _extensions);
    }

    // the manifest of the diagnostics extension, as describe-ext writes it.
    private static ExtensionInfo Manifest()
        => new ExtensionInfo
        {
            Name = "RDCore.Diagnostics.exe",
            Title = "RDCore.Diagnostics",
            Version = new Version(1, 0),
            Publisher = "",
            PublisherWebUrl = "",
            Description = "",
            FileHash = "",
            Capabilities = [],
        }.WithSettingsOf(typeof(DiagnosticsOptions).Assembly);

    private ConfigCommand Sut => new(_settings);

    private static string[] Texts(IEnumerable<ConfigOutput> outputs) => [.. outputs.Select(output => output.Text)];

    private IConfigurationRoot UserSettings() => new ConfigurationBuilder().AddJsonStream(_fileSystem.File.OpenRead(UserFile)).Build();

    [TestMethod]
    public void AValue_IsSetForTheUser_AndListedAsWhatTheySet()
    {
        var set = Sut.Run("server.verbose false").Single();

        Assert.AreEqual(MessageKind.Success, set.Kind);
        Assert.AreEqual(string.Format(Resources.Config_Set, "Server.Verbose", "False"), set.Text);
        Assert.AreEqual("False", UserSettings()["Configuration:Server:Verbose"]);
        CollectionAssert.AreEqual(new[] { "  Server.Verbose = False" }, Texts(Sut.Run("")));
    }

    [TestMethod]
    public void NothingSet_IsSaid()
        => Assert.AreEqual(Resources.Config_NothingSet, Sut.Run(" ").Single().Text);

    [TestMethod]
    public void ASetting_IsShownWithWhatItIs_AndWhatItCanBe()
    {
        var shown = Texts(Sut.Run("Server.TraceLevel"));

        Assert.AreEqual(string.Format(Resources.Config_NotSet, "Server.TraceLevel"), shown[0]);
        Assert.AreEqual(3, shown.Length, "what it is, what it does, what it can be");
        StringAssert.Contains(shown[2], "Warning");

        Sut.Run("Server.TraceLevel error");
        Assert.AreEqual("Server.TraceLevel = Error", Texts(Sut.Run("Server.TraceLevel"))[0]);
    }

    [TestMethod]
    public void ASection_IsShownAsItsSettings()
    {
        Sut.Run("Diagnostics.MeaningfulNames.AllowedNames i, j, k");

        CollectionAssert.AreEqual(
            new[]
            {
                "  Diagnostics.MeaningfulNames.AllowedNames = i, j, k", "  Diagnostics.HungarianNotation.AllowedPrefixes",
                "  Diagnostics.HungarianNotation.ControlNames", "  Diagnostics.HungarianNotation.AllowedNames", "  Diagnostics.ForStep", "  Diagnostics.ByRefModifier",
            },
            Texts(Sut.Run("diagnostics")));
    }

    [TestMethod]
    public void AValueThatCannotBeSet_IsAnError_AndNothingIsWritten()
    {
        var refused = new[]
        {
            (Sut.Run("Server.Loudness true").Single(), string.Format(Resources.Config_Unknown, "Server.Loudness")),
            (Sut.Run("Platform.Transport.Type NamedPipe").Single(), string.Format(Resources.Config_Deployment, "Platform.Transport.Type")),
            (Sut.Run("Server.ConnectTimeoutSeconds soon").Single(), string.Format(Resources.Config_Invalid, "soon", "Server.ConnectTimeoutSeconds")),
        };

        foreach (var (output, expected) in refused)
        {
            Assert.AreEqual(MessageKind.Error, output.Kind);
            Assert.AreEqual(expected, output.Text);
        }

        Assert.IsFalse(_fileSystem.File.Exists(UserFile));
    }

    [TestMethod]
    [DataRow("-1", DisplayName = "fewer than none")]
    [DataRow("101", DisplayName = "more than the greatest")]
    public void TheLinesABreakLists_AreRefusedOutsideTheirRange_AndNothingIsWritten(string value)
    {
        var refused = Sut.Run($"CLI.BreakListingLines {value}").Single();

        Assert.AreEqual(MessageKind.Error, refused.Kind);
        Assert.AreEqual(string.Format(Resources.Config_Invalid, value, "CLI.BreakListingLines"), refused.Text);
        Assert.AreEqual(string.Format(Resources.Config_Values_Integer, 0, AppOptions.MaximumBreakListingLines), refused.Detail);
        Assert.IsFalse(_fileSystem.File.Exists(UserFile));
    }

    [TestMethod]
    public void TheLinesABreakLists_AreSetForTheUser_NoneIncluded()
    {
        Assert.AreEqual(MessageKind.Success, Sut.Run("CLI.BreakListingLines 0").Single().Kind);

        Assert.AreEqual("0", UserSettings()["Configuration:CLI:BreakListingLines"]);
    }

    [TestMethod]
    public void HowTheDetailsOfAnErrorAreWorded_IsTheConsolesToSet_AndIsReadFromWhereItIsSet()
    {
        Assert.AreEqual(MessageKind.Success, Sut.Run("CLI.VerboseMessages.ShowValues True").Single().Kind);
        Assert.AreEqual(MessageKind.Success, Sut.Run("CLI.VerboseMessages.StackFrameMarker #").Single().Kind);

        var read = UserSettings().GetSection($"{SettingsSchema.Root}:{AppOptions.Section}").Get<AppOptions>()!.VerboseMessages;
        Assert.AreEqual(new VerboseMessageOptions(ShowValues: true, StackFrameMarker: "#"), read);
    }

    [TestMethod]
    public void AnInvalidValue_SaysWhatTheSettingCanBe()
        => Assert.AreEqual(string.Format(Resources.Config_Values_Integer, 0, int.MaxValue), Sut.Run("Server.ConnectTimeoutSeconds soon").Single().Detail);

    [TestMethod]
    public void ASettingThatDecidesWhatAProgramMayDo_IsSet_WithACautionCallout()
    {
        var outputs = Sut.Run("Environment.AllowDllImports False");

        Assert.AreEqual(MessageKind.Success, outputs[0].Kind);
        Assert.AreEqual(MessageKind.Warning, outputs[1].Kind, "the console draws a warning with its ⚠️ glyph");
        Assert.AreEqual(string.Format(Resources.Config_TrustSensitive, "Environment.AllowDllImports"), outputs[1].Text);
        Assert.IsNotNull(outputs[1].Detail, "what the setting does");
    }

    [TestMethod]
    public void Resetting_PutsASettingASectionOrEverythingBack()
    {
        Sut.Run("Server.Verbose false");
        Sut.Run("Server.TraceLevel Error");
        Sut.Run("CLI.Theme light");

        Assert.AreEqual(string.Format(Resources.Config_Reset, 2), Sut.Run("reset server").Single().Text);
        Assert.AreEqual(Resources.Config_NothingToReset, Sut.Run("RESET Server").Single().Text);
        Assert.AreEqual(string.Format(Resources.Config_Reset, 1), Sut.Run("RESET").Single().Text);
        Assert.IsFalse(_fileSystem.File.Exists(UserFile));
    }

    [TestMethod]
    public void AFileThatCannotBeRead_IsSaid_AndResetDeletesIt()
    {
        _fileSystem.AddFile(UserFile, new MockFileData("{ not json"));

        Assert.AreEqual(string.Format(Resources.Config_Unreadable, UserFile), Sut.Run("Server.Verbose false").Single().Text);
        Assert.AreEqual(Resources.Config_NothingToReset, Sut.Run("RESET").Single().Text);
        Assert.IsFalse(_fileSystem.File.Exists(UserFile));
    }

    [TestMethod]
    public void TheVerb_DescribesTheSettingsAUserCanSet_TheConsolesThemesAmongTheirValues()
    {
        var forms = Sut.Forms(["light", "dark"]);
        var settings = forms[1][0].Settings;

        Assert.AreEqual(VerbArgumentKind.Setting, forms[1][0].Kind);
        Assert.AreEqual(VerbArgumentKind.SettingValue, forms[1][1].Kind);
        Assert.IsTrue(settings.All(setting => setting.IsSettable), "no deployment setting");
        Assert.IsTrue(settings.Any(setting => setting.Key == "Diagnostics.HungarianNotation.AllowedNames"), "an extension's");
        CollectionAssert.AreEqual(new[] { "dark", "light" }, settings.Single(setting => setting.Key == "CLI.Theme").Choices.ToArray());
    }

    [TestMethod]
    public void AnExtensionsSettingThatThePlatformHasAlready_IsThePlatforms()
    {
        var copy = Manifest() with { Settings = [new SettingDescriptor { Key = "Server.Verbose", Kind = SettingValueKind.Text }] };
        _extensions.Discover().Returns([copy]);

        Assert.IsTrue(_settings.Schema.TryFind("Server.Verbose", out var verbose));
        Assert.AreEqual(SettingValueKind.Boolean, verbose.Kind);
    }

    [TestMethod]
    public async Task TheShellsVerb_WritesWhatItSays_AndTellsThePlatformALiveSettingTakesEffectNow()
    {
        var console = Substitute.For<IReplConsole>();
        var platform = Substitute.For<IReplPlatformClient>();
        var live = Substitute.For<ILiveSettings>();
        var command = new ConfigReplCommand(new ConfigCommand(_settings, appliesLive: true), Substitute.For<IAppThemeService>(), live);
        var context = new ReplCommandContext(new ReplProgram(), console, platform, null!, []);

        Assert.AreEqual(ReplCommandResult.Continue, await command.ExecuteAsync(context, "Server.Verbose false", CancellationToken.None));
        console.Received(1).WriteMessage(MessageKind.Success, string.Format(Resources.Config_SetLive, "Server.Verbose", "False"), null);
        live.Received(1).Refresh();
        await platform.Received(1).NotifyLiveSettingsChangedAsync(Arg.Any<CancellationToken>());
        CollectionAssert.AreEqual(new[] { "CONFIGURE" }, command.Aliases.ToArray());
    }

    [TestMethod]
    public async Task ASettingThatIsNotLive_TakesEffectNextTime_AndWhatIsRefusedTellsNoOne()
    {
        var console = Substitute.For<IReplConsole>();
        var platform = Substitute.For<IReplPlatformClient>();
        var command = new ConfigReplCommand(new ConfigCommand(_settings, appliesLive: true), Substitute.For<IAppThemeService>(), Substitute.For<ILiveSettings>());
        var context = new ReplCommandContext(new ReplProgram(), console, platform, null!, []);

        await command.ExecuteAsync(context, "Server.ConnectTimeoutSeconds 10", CancellationToken.None);
        console.Received(1).WriteMessage(MessageKind.Success, string.Format(Resources.Config_Set, "Server.ConnectTimeoutSeconds", "10"), null);

        platform.ClearReceivedCalls();
        await command.ExecuteAsync(context, "Server.Verbose maybe", CancellationToken.None);
        await platform.DidNotReceive().NotifyLiveSettingsChangedAsync(Arg.Any<CancellationToken>());
    }

    [TestMethod]
    public async Task TheCommandModeVerb_FailsWhereTheShellsSaysSo()
    {
        var command = CliCommand();

        Assert.AreEqual(0, await command.ExecuteAsync(["Server.Verbose", "false"], CancellationToken.None));
        Assert.AreEqual(1, await command.ExecuteAsync(["Server.Verbose", "maybe"], CancellationToken.None));
        Assert.AreEqual(0, await command.ExecuteAsync(["Platform.Extensions.Allowed", "A,", "B"], CancellationToken.None), "a value is the rest of the line");
        Assert.AreEqual("B", UserSettings()["Configuration:Platform:Extensions:Allowed:1"]);
    }

    private ConfigCliCommand CliCommand() => new(Sut, _settings, _fileSystem, Substitute.For<IConsoleMessageWriter>());

    private JsonNode WrittenIn(string folder, string file) => JsonNode.Parse(_fileSystem.File.ReadAllText(Path.Combine(folder, file)))!;

    // the VS Code extension's settings are made from a platform: its extensions' settings are offered with the platform's, each described in each language.
    [TestMethod]
    public async Task TheSchemaForVSCode_OffersTheExtensionsSettings_DescribedInEachLanguage()
    {
        var folder = Path.Combine(UserFolder, "vscode");

        Assert.AreEqual(0, await CliCommand().ExecuteAsync([ConfigCliCommand.SchemaOption, ConfigCliCommand.VsCodeFormat, folder], CancellationToken.None));

        var offered = WrittenIn(folder, ConfigCliCommand.ConfigurationFile).AsArray()
            .SelectMany(category => category!["properties"]!.AsObject().Select(property => property.Key))
            .ToArray();
        CollectionAssert.Contains(offered, "rdcore.diagnostics.forStep");
        var descriptions = SettingsSchema.Languages
            .Select(language => (string?)WrittenIn(folder, ConfigCliCommand.TextsFileOf(language))["rdcore.diagnostics.forStep.description"])
            .ToArray();
        CollectionAssert.AllItemsAreNotNull(descriptions);
        CollectionAssert.AllItemsAreUnique(descriptions, "each language has the description in its own words");
    }

    [TestMethod]
    public async Task ASchemaOfAnotherFormat_IsRefused_AndNothingWritten()
    {
        Assert.AreEqual(2, await CliCommand().ExecuteAsync([ConfigCliCommand.SchemaOption, "intellij", UserFolder], CancellationToken.None));

        Assert.IsFalse(_fileSystem.File.Exists(Path.Combine(UserFolder, ConfigCliCommand.ConfigurationFile)));
    }
}
