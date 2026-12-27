using Microsoft.Extensions.Logging;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Workspace;
using System.Text.Json;

namespace RDCore.LanguageServer.Workspace.Services;

/// <summary>
/// A <c>.rdproj</c> the reader could not read, as the last attempt to load it left it: why, and where the reader stopped.
/// </summary>
/// <param name="Path">The path of the project file.</param>
/// <param name="Reason">The reader's message, which says where it stopped in the line and column an editor shows.</param>
/// <param name="Range">Where the reader stopped, as an empty range; the start of the file when the reader places nothing.</param>
internal sealed record UnreadableProjectFile(string Path, string Reason, SourceRange Range);

internal interface IProjectFileService
{
    ProjectFile Project { get; }

    /// <summary>
    /// The project file as the last load found it when it could not be read; <see langword="null"/> once a load read it, and before any load.
    /// </summary>
    UnreadableProjectFile? Unreadable { get; }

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
    public UnreadableProjectFile? Unreadable { get; private set; }

    // the reader's place in the text, in the line and column an editor shows; the file's start when the reader places nothing or the text cannot be read
    // again.
    private SourceRange StoppedAt(string path, InvalidDataException exception)
    {
        try
        {
            if (exception.InnerException is JsonException json && json.PlaceIn(ioFile.ReadAllText(path)) is var (line, column))
            {
                var at = new SourcePosition((int)Math.Max(line - 1, 0), (int)Math.Max(column - 1, 0));
                return new SourceRange(at, at);
            }
        }
        catch (Exception read) when (read is IOException or UnauthorizedAccessException)
        {
        }

        return SourceRange.Empty;
    }

    public async Task LoadAsync(string Uri)
    {
        if (logger.IsEnabled(LogLevel.Trace))
        {
            logger.LogTrace("Loading project file under: {uri}", Uri);
        }

        // the SDK loader is the single deserialization path, shared with the environment host; a folder with no project file is the project it holds, which
        // is written when it is first changed, and not before.
        try
        {
            _projectFile = await projectFileLoader.LoadOrSynthesizeAsync(Uri, language());
        }
        catch (InvalidDataException exception)
        {
            // the project is what it was; the file is said unreadable, where the reader stopped, until a load reads it.
            var path = ioPath.Combine(Uri, ProjectFile.FileName);
            Unreadable = new UnreadableProjectFile(path, exception.Message, StoppedAt(path, exception));
            logger.LogWarning("⚠️ The project file '{path}' cannot be read: {reason}", path, exception.Message);
            throw;
        }

        Unreadable = null;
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

        ProjectFilePaths.ThrowIfRefused(ioPath.FileSystem, Project.Uri, ProjectFile.FileName);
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
