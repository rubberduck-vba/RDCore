using System.Globalization;
using System.IO.Abstractions.TestingHelpers;
using RDCore.Runtime.Composer;
using RDCore.SDK.Workspace;
using ComposerResources = RDCore.Runtime.Composer.Resources;

namespace RDCore.Tests.Composer;

/// <summary>
/// What reading a program's workspace refuses is told in the reader's language: the messages are the composer's resources, in English and in French, read
/// in the current UI culture.
/// </summary>
[TestClass]
public sealed class ProgramWorkspaceMessagesTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-composer-messages");

    private static readonly CultureInfo[] Languages = [CultureInfo.InvariantCulture, CultureInfo.GetCultureInfo("fr")];

    // the wording of a resource in one language only, not its parent's: a resource that is not translated reads as null.
    private static string Wording(string name, CultureInfo culture)
    {
        var strings = ComposerResources.ResourceManager.GetResourceSet(culture, createIfNotExists: true, tryParents: false);
        Assert.IsNotNull(strings, culture.Name);
        var wording = strings.GetString(name);
        Assert.IsFalse(string.IsNullOrWhiteSpace(wording), $"{name} ({culture.Name}) is not in the composer's resources");
        return wording;
    }

    // the exception that reading the path throws, read in the culture.
    private static async Task<Exception> RefusalAsync(MockFileSystem fileSystem, string path, CultureInfo culture)
    {
        var shown = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = culture;
        try
        {
            await ProgramWorkspace.LoadAsync(fileSystem, TestProjectFileLoader.Of(fileSystem), path);
        }
        catch (Exception exception)
        {
            return exception;
        }
        finally
        {
            CultureInfo.CurrentUICulture = shown;
        }

        Assert.Fail($"'{path}' was read ({culture.Name})");
        return null!;
    }

    [TestMethod]
    public void EachMessage_IsTranslated()
    {
        foreach (var name in new[] { "ProgramWorkspace_NeitherModuleNorFolder", "ProgramWorkspace_NoProjectToRun" })
        {
            Assert.AreNotEqual(Wording(name, CultureInfo.InvariantCulture), Wording(name, CultureInfo.GetCultureInfo("fr")), name);
        }
    }

    [TestMethod]
    public async Task APathThatIsNoModuleFileNorFolder_IsRefused_InTheReadersLanguage()
    {
        var path = Path.Combine(Root, "NotThere");
        foreach (var culture in Languages)
        {
            var refusal = await RefusalAsync(new MockFileSystem(), path, culture);

            Assert.IsInstanceOfType<FileNotFoundException>(refusal, culture.Name);
            Assert.AreEqual(string.Format(culture, Wording("ProgramWorkspace_NeitherModuleNorFolder", culture), path), refusal.Message, culture.Name);
        }
    }

    [TestMethod]
    public async Task AWorkspaceThatLoadsNoFolder_IsRefused_InTheReadersLanguage()
    {
        var fileSystem = new MockFileSystem();
        fileSystem.Directory.CreateDirectory(Root);
        fileSystem.File.WriteAllText(Path.Combine(Root, WorkspaceFile.FileName), """{ "Folders": [ "NotThere" ] }""");
        foreach (var culture in Languages)
        {
            var refusal = await RefusalAsync(fileSystem, Root, culture);

            Assert.IsInstanceOfType<InvalidOperationException>(refusal, culture.Name);
            var first = refusal.Message.Split(Environment.NewLine)[0];
            Assert.AreEqual(string.Format(culture, Wording("ProgramWorkspace_NoProjectToRun", culture), Root, WorkspaceFile.FileName), first, culture.Name);
        }
    }
}
