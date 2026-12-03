using Microsoft.Extensions.Logging;
using RDCore.SDK.Workspace;
using System.Text.Json;

namespace RDCore.LanguageServer.Workspace.Services;

internal interface IProjectFileService
{
    ProjectFile Project { get; }

    Task SaveAsync();
    Task LoadAsync(string Uri);

    /// <summary>
    /// Makes <paramref name="project"/> the project, as a change to it: what <see cref="SaveAsync"/> writes next.
    /// </summary>
    void Update(ProjectFile project);

    /// <summary>
    /// Lets go of the project: there is none until one is loaded again, as after a load that failed, and nothing changes it or writes it.
    /// </summary>
    void Unload();
}

internal class ProjectFileService(ILogger<ProjectFileService> logger,
    System.IO.Abstractions.IPath ioPath,
    System.IO.Abstractions.IFile ioFile,
    IProjectFileLoader projectFileLoader,
    Func<SupportedLanguage> language) : IProjectFileService
{
    private static readonly JsonSerializerOptions SerializerOptions = new() { WriteIndented = true };

    private ProjectFile _projectFile = default!;
    public ProjectFile Project => _projectFile;

    public async Task LoadAsync(string Uri)
    {
        if (logger.IsEnabled(LogLevel.Trace))
        {
            logger.LogTrace("Loading project file under: {uri}", Uri);
        }

        // the SDK loader is the single deserialization path, shared with the environment host; a folder with no project file is the project it holds, which
        // is written when it is first changed, and not before.
        _projectFile = await projectFileLoader.LoadOrSynthesizeAsync(Uri, language());
        if (_projectFile.IsSynthesized)
        {
            logger.LogInformation("✅ LoadAsync completed. There is no project file: the project is the folder's {modules} source file(s).", _projectFile.ProjectInfo.Modules.Length);
            return;
        }

        logger.LogInformation("✅ LoadAsync completed. Project file was loaded successfully.");
    }

    public void Update(ProjectFile project)
    {
        ArgumentNullException.ThrowIfNull(project);
        _projectFile = project with { IsDirty = true };
    }

    public void Unload() => _projectFile = default!;

    public async Task SaveAsync()
    {
        var path = ioPath.Combine(Project.Uri, ProjectFile.FileName);
        if (logger.IsEnabled(LogLevel.Trace))
        {
            logger.LogTrace("Saving project file: {path}", path);
        }

        if (_projectFile.IsDirty || !ioFile.Exists(path))
        {
            // a project file is stamped with the version of the format it is written in.
            var written = Project.WithSchemaVersion();
            await using (var stream = ioFile.Open(path, FileMode.Create))
            {
                await JsonSerializer.SerializeAsync(stream, written, SerializerOptions);
            }

            // what is on disk now is the project: a synthesized one is a project file like any other.
            _projectFile = written with { IsDirty = false, IsSynthesized = false };
            logger.LogInformation("✅ SaveAsync completed. Project file was saved successfully.");
        }
        else
        {
            logger.LogTrace("There are no unsaved changes; nothing was done.");
        }
    }
}
