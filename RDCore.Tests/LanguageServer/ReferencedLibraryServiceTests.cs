using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.Tests.Runtime.Libraries;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;
using System.IO.Abstractions;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// <strong>RD-VBAL §2.3.1.2</strong> the libraries the language server binds a workspace's names among are the ones its project lists, and the ones every project of
/// its language references without listing them.
/// </summary>
[TestClass]
[TestCategory("RD-VBAL 2.3.1.2 References")]
public sealed class ReferencedLibraryServiceTests
{
    private static string Symbols
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "RDCore.slnx")))
            {
                directory = directory.Parent;
            }

            Assert.IsNotNull(directory, "the repository root, where RDCore.slnx is");
            return Path.Combine(directory.FullName, "Symbols");
        }
    }

    private static ReferencedLibraryService ServiceFor(SupportedLanguage language)
    {
        var project = Substitute.For<IProjectFileService>();
        project.Project.Returns(new ProjectFile(Path.GetTempPath(), new RDCoreProject { Name = "Project1" }));
        var options = Options.Create(new SdkAppOptions { Workspace = new SdkWorkspaceOptions { Language = language.Id } });

        return new ReferencedLibraryService(project, new DirectoryLibrarySource(new FileSystem(), Symbols), options, NullLogger<ReferencedLibraryService>.Instance);
    }

    [TestMethod]
    public void AVB6Workspace_WhoseProjectListsNoReference_HasTheVisualBasicRuntime()
        => Assert.IsTrue(ServiceFor(SupportedLanguages.VB6).Libraries.Priorities.ContainsKey("VBRUN"));

    [TestMethod]
    public void AVBAWorkspace_WhoseProjectListsNoReference_HasNoLibrary()
        => Assert.IsEmpty(ServiceFor(SupportedLanguages.RDVBA).Libraries.Libraries);

    // the same name, of another type library: the project references another library, and the one it referenced before is not kept.
    [TestMethod]
    public void AReferenceToAnotherTypeLibraryOfTheSameName_IsAnotherLibrary()
    {
        var project = Substitute.For<IProjectFileService>();
        RDCoreReference Dao(string guid, int major, int minor) => new() { Name = "DAO", Guid = new Guid(guid), Major = major, Minor = minor };
        project.Project.Returns(
            new ProjectFile(Path.GetTempPath(), new RDCoreProject { Name = "Project1", References = [Dao("00025E01-0000-0000-C000-000000000046", 5, 0)] }),
            new ProjectFile(Path.GetTempPath(), new RDCoreProject { Name = "Project1", References = [Dao("00025E04-0000-0000-C000-000000000046", 3, 5)] }));
        var options = Options.Create(new SdkAppOptions { Workspace = new SdkWorkspaceOptions { Language = SupportedLanguages.RDVBA.Id } });
        var service = new ReferencedLibraryService(project, new DirectoryLibrarySource(new FileSystem(), Symbols), options, NullLogger<ReferencedLibraryService>.Instance);

        var before = service.Libraries.Libraries.Single().Origin?.Version;
        var after = service.Libraries.Libraries.Single().Origin?.Version;

        Assert.AreEqual("5.0", before);
        Assert.AreEqual("3.5", after);
    }

    // a project that has a script references Windows Script Host's libraries without listing them (RD-VBAL §2.3.1.3): one that gains a script loads them.
    [TestMethod]
    public void AProjectThatGainsAScript_LoadsWindowsScriptHostsLibraries()
    {
        var project = Substitute.For<IProjectFileService>();
        RDCoreProject Of(params string[] modules)
            => new() { Name = "Project1", Modules = [.. modules.Select(path => new RDCoreModule { RelativeUri = path })] };
        project.Project.Returns(
            new ProjectFile(Path.GetTempPath(), Of("Program.bas")), new ProjectFile(Path.GetTempPath(), Of("Program.bas", "Lib.vbs")));
        var options = Options.Create(new SdkAppOptions { Workspace = new SdkWorkspaceOptions { Language = SupportedLanguages.RDVBA.Id } });
        var source = new DirectoryLibrarySource(new FileSystem(), Symbols);
        var service = new ReferencedLibraryService(project, source, options, NullLogger<ReferencedLibraryService>.Instance);

        var before = service.Libraries.Libraries.Select(library => library.Name).ToArray();
        var after = service.Libraries.Libraries.Select(library => library.Name).ToArray();

        Assert.IsEmpty(before);
        CollectionAssert.IsSubsetOf(new[] { "IHost", "IWshRuntimeLibrary" }, after);
    }

    private static readonly string ProjectFolder = Path.Combine(Path.GetTempPath(), "rdcore-references");

    private static ProjectFile ProjectOf(params string[] references)
        => new(ProjectFolder, new RDCoreProject { Name = "Project1", References = [.. references.Select(name => new RDCoreReference { Name = name })] });

    // a service over libraries that are in memory: VBA and Widgets load, any other name is not found.
    private static (ReferencedLibraryService Service, IProjectFileService Project, ILanguageServerFacade Server) Attached(ProjectFile first)
    {
        var project = Substitute.For<IProjectFileService>();
        project.Project.Returns(first);
        var options = Options.Create(new SdkAppOptions { Workspace = new SdkWorkspaceOptions { Language = SupportedLanguages.RDVBA.Id } });
        var service = new ReferencedLibraryService(project, new InMemoryLibrarySource(LibraryFixtures.Named("VBA"), LibraryFixtures.Widgets), options,
            NullLogger<ReferencedLibraryService>.Instance);
        var server = Substitute.For<ILanguageServerFacade>();
        service.Attach(server);
        return (service, project, server);
    }

    private static ShowMessageParams[] Shown(ILanguageServerFacade server)
        => [.. server.Window.ReceivedCalls().SelectMany(call => call.GetArguments()).OfType<ShowMessageParams>()];

    // the user hears of every library that did not load in one message, naming the project, the libraries and their kind, and the file whose "References" to check.
    [TestMethod]
    public void TheLibrariesThatCannotBeLoaded_AreToldToTheUserInOneWarning_NamingTheProjectAndItsFile()
    {
        var (service, _, server) = Attached(ProjectOf("NoSuchLib", "VBA", "AlsoMissing"));

        _ = service.Libraries;

        var shown = Assert.ContainsSingle(Shown(server));
        Assert.AreEqual(MessageType.Warning, shown.Type);
        StringAssert.Contains(shown.Message, "NoSuchLib (NotFound)");
        StringAssert.Contains(shown.Message, "AlsoMissing (NotFound)");
        StringAssert.Contains(shown.Message, "'Project1'");
        StringAssert.Contains(shown.Message, Path.Combine(ProjectFolder, ProjectFile.FileName));
        Assert.DoesNotContain("VBA (", shown.Message, "a library that loaded is not among the ones that did not");
    }

    // the libraries are read on many paths: the user is told when the references changed, not at each read.
    [TestMethod]
    public void TheLibrariesThatCannotBeLoaded_AreToldOnce_WhateverTheNumberOfReads()
    {
        var (service, _, server) = Attached(ProjectOf("NoSuchLib", "VBA"));

        _ = service.Libraries;
        _ = service.Libraries;
        _ = service.SymbolsUnder(new Uri(ProjectFolder + Path.DirectorySeparatorChar));

        Assert.ContainsSingle(Shown(server));
    }

    [TestMethod]
    public void WhenTheReferencesChangeToLibrariesThatLoad_TheUserIsToldNothingMore()
    {
        var (service, project, server) = Attached(ProjectOf("NoSuchLib", "VBA"));
        _ = service.Libraries;
        project.Project.Returns(ProjectOf("VBA", "Widgets"));

        _ = service.Libraries;

        Assert.ContainsSingle(Shown(server), "the one of the references that did not load");
    }

    [TestMethod]
    public void WhenTheReferencesChangeToAnotherLibraryThatCannotBeLoaded_TheUserIsToldOfIt()
    {
        var (service, project, server) = Attached(ProjectOf("NoSuchLib"));
        _ = service.Libraries;
        project.Project.Returns(ProjectOf("OtherMissing"));

        _ = service.Libraries;

        var shown = Shown(server);
        Assert.HasCount(2, shown);
        StringAssert.Contains(shown[1].Message, "OtherMissing (NotFound)");
        Assert.DoesNotContain("NoSuchLib", shown[1].Message);
    }

    [TestMethod]
    public void TheReferencesOfAProjectThatLoad_AreToldToNoOne()
    {
        var (service, _, server) = Attached(ProjectOf("VBA", "Widgets"));

        _ = service.Libraries;

        Assert.IsEmpty(Shown(server));
    }

    [TestMethod]
    public void BeforeTheServerIsAttached_ALibraryThatCannotBeLoaded_IsReadAllTheSame()
    {
        var project = Substitute.For<IProjectFileService>();
        project.Project.Returns(ProjectOf("NoSuchLib"));
        var options = Options.Create(new SdkAppOptions { Workspace = new SdkWorkspaceOptions { Language = SupportedLanguages.RDVBA.Id } });
        var service = new ReferencedLibraryService(project, new InMemoryLibrarySource(), options, NullLogger<ReferencedLibraryService>.Instance);

        var problems = service.Libraries.Problems;

        Assert.AreEqual("NoSuchLib", Assert.ContainsSingle(problems).Name);
    }

    [TestMethod]
    [DataRow("en", "The project 'Project1' references libraries that could not be loaded: NoSuchLib (NotFound). Their types are unknown to its code. Check the \"References\" of ")]
    [DataRow("fr", "Le projet « Project1 » référence des bibliothèques qui n'ont pu être chargées : NoSuchLib (NotFound). Leurs types sont inconnus de son code. Vérifiez les « References » de ")]
    public void TheLibrariesThatCannotBeLoaded_AreToldInTheUsersLanguage(string culture, string said)
    {
        var (service, _, server) = Attached(ProjectOf("NoSuchLib"));
        var before = System.Globalization.CultureInfo.CurrentUICulture;
        System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(culture);
        try
        {
            _ = service.Libraries;
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = before;
        }

        StringAssert.StartsWith(Assert.ContainsSingle(Shown(server)).Message, said);
    }
}
