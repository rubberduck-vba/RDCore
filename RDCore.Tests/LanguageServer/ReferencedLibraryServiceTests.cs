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
using System.Diagnostics.CodeAnalysis;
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

    private static Uri RootNamed(string name) => new(Path.Combine(ProjectFolder, name) + Path.DirectorySeparatorChar);

    // a file of no project beside the workspace is a project with a root of its own: the two roots are asked for in turn, and neither is made again.
    [TestMethod]
    public void TwoRootsAskedForInTurn_EachKeepTheirList_WithTheSameNamesUnderTheirOwnRoot()
    {
        var (service, _, _) = Attached(ProjectOf("Widgets"));
        var (first, second) = (RootNamed("first"), RootNamed("second"));

        var ofFirst = service.SymbolsUnder(first);
        var ofSecond = service.SymbolsUnder(second);

        Assert.AreSame(ofFirst, service.SymbolsUnder(first));
        Assert.AreSame(ofSecond, service.SymbolsUnder(second));
        Assert.Contains("Gadget", ofSecond.Select(symbol => symbol.Name));
        CollectionAssert.AreEqual(ofFirst.Select(symbol => symbol.Name).ToArray(), ofSecond.Select(symbol => symbol.Name).ToArray());
        Assert.IsTrue(ofFirst.All(symbol => symbol.WorkspaceRoot == first));
        Assert.IsTrue(ofSecond.All(symbol => symbol.WorkspaceRoot == second));
    }

    // the lists of roots that are not asked for any more leave: those asked for last stay.
    [TestMethod]
    public void OneRootMoreThanIsKept_LetsGoOfTheListAskedForLongestAgo()
    {
        var (service, _, _) = Attached(ProjectOf("Widgets"));
        var made = Enumerable.Range(0, ReferencedLibraryService.ListsKept).Select(index => service.SymbolsUnder(RootNamed($"root{index}"))).ToArray();
        Assert.AreSame(made[0], service.SymbolsUnder(RootNamed("root0")));

        _ = service.SymbolsUnder(RootNamed("another"));

        Assert.AreSame(made[0], service.SymbolsUnder(RootNamed("root0")), "asked for since the others were made");
        Assert.AreNotSame(made[1], service.SymbolsUnder(RootNamed("root1")), "asked for longest ago");
    }

    [TestMethod]
    public void AReferenceAddedOrRemoved_IsSeenAtTheNextRequest()
    {
        var (service, project, _) = Attached(ProjectOf("VBA"));
        var root = RootNamed("first");
        Assert.DoesNotContain("Gadget", service.SymbolsUnder(root).Select(symbol => symbol.Name));

        project.Project.Returns(ProjectOf("VBA", "Widgets"));
        Assert.Contains("Gadget", service.SymbolsUnder(root).Select(symbol => symbol.Name));

        project.Project.Returns(ProjectOf("VBA"));
        Assert.DoesNotContain("Gadget", service.SymbolsUnder(root).Select(symbol => symbol.Name));
    }

    // a description that appears while the platform runs is found when the references are loaded again: the symbols follow what was loaded then.
    [TestMethod]
    public void ALibraryFoundWhenItsReferenceComesBack_HasItsSymbols()
    {
        var project = Substitute.For<IProjectFileService>();
        project.Project.Returns(ProjectOf("Widgets"));
        var options = Options.Create(new SdkAppOptions { Workspace = new SdkWorkspaceOptions { Language = SupportedLanguages.RDVBA.Id } });
        var source = new ReplaceableSource(new InMemoryLibrarySource());
        var service = new ReferencedLibraryService(project, source, options, NullLogger<ReferencedLibraryService>.Instance);
        var root = RootNamed("first");
        Assert.DoesNotContain("Gadget", service.SymbolsUnder(root).Select(symbol => symbol.Name));

        source.Current = new InMemoryLibrarySource(LibraryFixtures.Widgets);
        project.Project.Returns(ProjectOf());
        _ = service.SymbolsUnder(root);
        project.Project.Returns(ProjectOf("Widgets"));

        Assert.Contains("Gadget", service.SymbolsUnder(root).Select(symbol => symbol.Name));
    }

    private sealed class ReplaceableSource(ILibrarySource first) : ILibrarySource
    {
        public ILibrarySource Current { get; set; } = first;

        public bool TryGet(string name, [NotNullWhen(true)] out LibraryDescription? description) => Current.TryGet(name, out description);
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
