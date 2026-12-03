using System.Globalization;
using System.IO.Abstractions.TestingHelpers;
using System.Text;
using Microsoft.Extensions.Options;
using NSubstitute;
using RDCore.CLI.App.Commands;
using RDCore.CLI.ConsoleIO;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;
using RDCore.Tests.Runtime.Libraries;

namespace RDCore.Tests.Cli;

/// <summary>
/// <c>rdc import</c> makes the <c>.rdproj</c> of a VB6 project in the folder of its <c>.vbp</c>, as <c>rdcore.importProject</c> makes it for a client of the
/// language server.
/// </summary>
[TestClass]
public sealed class ImportProjectCommandTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-cli-import");

    // a .vbp with no byte order mark, whose names hold the byte 0xE9: e acute in the Western code page (1252), a Cyrillic letter in the Cyrillic one (1251).
    private static readonly byte[] Vbp = [.. Encoding.ASCII.GetBytes("Name=\"Caf"), 0xE9, .. Encoding.ASCII.GetBytes("\"\r\nModule=mod"), 0xE9,
        .. Encoding.ASCII.GetBytes("; mod"), 0xE9, .. Encoding.ASCII.GetBytes(".bas\r\n")];

    [TestMethod]
    public async Task AVbpWithoutByteOrderMark_IsDecodedInTheConfiguredCodePage_NotTheMachines()
    {
        var fileSystem = new MockFileSystem();
        fileSystem.AddFile(Path.Combine(Root, "Project.vbp"), new MockFileData(Vbp));
        var configured = CodePagesEncodingProvider.Instance.GetEncoding(1251)!.GetString([0xE9]);
        var sut = new ImportProjectCommand(Substitute.For<IConsoleMessageWriter>(), fileSystem, new ProjectFileWriter(fileSystem),
            TestProjectFileLoader.Of(fileSystem), new InMemoryLibrarySource(),
            Options.Create(new SdkAppOptions { Environment = new SdkEnvironmentOptions { AnsiCodePage = 1251 } }));

        // whatever the machine's own code page is, the culture of the run is one whose ANSI code page is another: Western (1252).
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
        try
        {
            Assert.AreEqual(0, await sut.ExecuteAsync([Path.Combine(Root, "Project.vbp")], CancellationToken.None));
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }

        var project = (await TestProjectFileLoader.Of(fileSystem).LoadAsync(Root)).ProjectInfo;
        Assert.AreEqual($"Caf{configured}", project.Name);
        CollectionAssert.AreEqual(new[] { $"mod{configured}.bas" }, project.Modules.Select(module => module.RelativeUri).ToArray());
    }
}
