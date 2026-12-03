using Microsoft.Extensions.Options;
using NSubstitute;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Services.Workspace;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;
using RDCore.Symbols;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// The registry of a workspace of one project, for a service that asks the workspace's projects what it composes: the primary project, which the service has from the
/// document service, and no other.
/// </summary>
internal static class OneProject
{
    public static IWorkspaceProjects Registry()
    {
        var projects = Substitute.For<IWorkspaceProjects>();
        projects.Projects.Returns([]);
        projects.Folders.Returns(new WorkspaceFolders([]));
        return projects;
    }

    // how each project of the workspace is composed, among what it references: of the documents and parses the services have, a workspace of one project
    // unless the projects say otherwise.
    public static ReferencedProjectService Composer(IWorkspaceDocumentService documents, IParsingClientService parsing, IReferencedLibraryService libraries,
        IOptions<SdkAppOptions> options, IWorkspaceProjects? projects = null)
        => new(libraries, projects ?? Registry(), documents, parsing, new IntrinsicSymbolResolver(), options);
}
