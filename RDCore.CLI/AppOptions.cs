using System.ComponentModel.DataAnnotations;
using RDCore.SDK.Server.Configuration;

namespace RDCore.CLI;

/// <summary>
/// CLI-specific settings, bound from the <c>Configuration:CLI</c> section of <c>appsettings.json</c>.
/// </summary>
/// <remarks>
/// The console reads them when it starts: a setting a user changes is the next console's (<see cref="SettingReach.NextStart"/>).
/// </remarks>
public class AppOptions
{
    /// <summary>The key of the section the settings are bound from, under <see cref="SettingsSchema.Root"/>.</summary>
    public const string Section = "CLI";

    /// <summary>The settings of the console, described in the language of the user interface.</summary>
    public static SettingsSchema Schema => SchemaIn(System.Globalization.CultureInfo.CurrentUICulture);

    /// <summary>
    /// The settings of the console, described in the given language.
    /// </summary>
    /// <param name="culture">The language the settings are described in.</param>
    public static SettingsSchema SchemaIn(System.Globalization.CultureInfo culture)
        => SettingsSchema.For(typeof(AppOptions), Section, Resources.ResourceManager, culture);

    /// <summary>Whether the console renderer applies a theme (vs. the neutral built-in style set).</summary>
    [Setting(SettingReach.NextStart)]
    public bool ThemesEnabled { get; init; } = true;

    /// <summary>
    /// Directory scanned for a user's <c>*.theme</c> files, in addition to the built-in themes: relative to the platform root, or absolute. A user's theme of a
    /// built-in theme's name replaces it. A workspace does not set it: its file would have the console read a folder of another machine.
    /// </summary>
    [Setting(SettingReach.NextStart), TrustSensitiveSetting]
    public string ThemesDiscoveryPath { get; init; } = "./Themes";

    /// <summary>The name of the theme to select once themes are loaded.</summary>
    [Setting(SettingReach.NextStart)]
    public string Theme { get; init; } = "dark";

    /// <summary>
    /// Whether the console runs programs unattended (<c>--unattended</c>): it tells the language server that nobody is there to answer a program's dialogs
    /// (<see cref="SDK.Client.Unattended"/>), and a program that opens one fails.
    /// </summary>
    [Setting(SettingReach.NextStart)]
    public bool Unattended { get; init; }

    /// <summary>
    /// Whether a program run by <c>rdc run</c> or built by <c>rdc build</c> shows <c>MsgBox</c> and <c>InputBox</c> as Windows dialog boxes, rather than as
    /// RDForms dialogs (an RDForms application) or at the console (a console application). Off by default, on every operating system. Only Windows has
    /// such dialog boxes: on any other operating system this changes nothing.
    /// </summary>
    [Setting(SettingReach.NextStart)]
    public bool NativeDialogs { get; init; }

    /// <summary>
    /// Where <c>rdc login</c> signs in to the extension marketplace. Only the platform's settings file sets it (<see cref="SettingReach.Platform"/>).
    /// </summary>
    [Setting(SettingReach.Platform)]
    public App.Marketplace.MarketplaceOptions Marketplace { get; init; } = new();

    /// <summary>
    /// The number of lines a break lists by default (<see cref="BreakListingLines"/>).
    /// </summary>
    public const int DefaultBreakListingLines = 2;

    /// <summary>
    /// The greatest number of lines a break lists on either side of the line it stopped at (<see cref="BreakListingLines"/>).
    /// </summary>
    public const int MaximumBreakListingLines = 100;

    /// <summary>
    /// How many lines of the program the shell lists above, and as many below, the line a program stopped at, after it says <c>BREAK IN</c>: <c>0</c> lists
    /// none.
    /// </summary>
    [Setting(SettingReach.NextStart)]
    [Range(0, MaximumBreakListingLines)]
    public int BreakListingLines { get; init; } = DefaultBreakListingLines;

    /// <summary>
    /// How the console words the details of a run-time error (<see cref="SDK.Model.Errors.VBErrorDetails"/>): the runtime records them as data, and each client
    /// words them its own way.
    /// </summary>
    [Setting(SettingReach.NextStart)]
    public App.VerboseMessages.VerboseMessageOptions VerboseMessages { get; init; } = new();
}
