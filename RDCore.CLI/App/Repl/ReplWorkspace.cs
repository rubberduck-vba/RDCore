using RDCore.SDK.Workspace;
using System.IO.Abstractions;

namespace RDCore.CLI.App.Repl;

/// <summary>
/// The scratch workspace the interactive shell runs in when it was not given one.
/// </summary>
/// <remarks>
/// The shell is an ordinary LSP client and the platform is an ordinary platform: both want a
/// workspace root with a <c>.rdproj</c> in it, and the language server and the environment host are
/// separate processes that each read it from disk. So the shell scaffolds a real, private one rather
/// than inventing an in-memory shape only some of the platform could see (<see cref="ScratchWorkspace"/>): the program buffer is an
/// ordinary document of the language server, opened in a real project.
/// <para>
/// It is deleted on the way out. A shell started against a real workspace
/// (<c>rdc.exe --workspace …</c>) has nothing to scaffold and nothing to delete.
/// </para>
/// </remarks>
public sealed class ReplWorkspace : IDisposable
{
    private readonly IFileSystem _fileSystem;
    private readonly ScratchWorkspace _scratch;

    private ReplWorkspace(IFileSystem fileSystem, ScratchWorkspace scratch)
    {
        _fileSystem = fileSystem;
        _scratch = scratch;
    }

    /// <summary>The workspace root directory — what the platform is pointed at.</summary>
    public string Root => _scratch.Root;

    /// <summary>
    /// The absolute path of the document the program is while it is no file's (<see cref="ReplDocument"/>): a <c>.rdc</c> in the workspace root that is never
    /// written, as the language server is sent its text and does not read it.
    /// </summary>
    /// <remarks>
    /// Named as the module the shell runs and has analyzed (<see cref="ReplProgram.ModuleName"/>): the host holds one module by a name, so the buffer is
    /// one module there. A document of another name would be a second module of the same code, whose every <c>Public</c> member the first would hide, and
    /// whose every finding would be said twice.
    /// </remarks>
    public string ListingPath => _fileSystem.Path.Combine(Root, $"{ReplProgram.ModuleName}{BasicProgramText.Extension}");

    /// <summary>
    /// Scaffolds a private workspace: a project that lists no module, since the program is the shell's own (<see cref="ReplDocument"/>).
    /// </summary>
    /// <param name="fileSystem">The file system to scaffold on.</param>
    /// <param name="projectWriter">Writes the <c>.rdproj</c>.</param>
    /// <param name="token">A token that cancels the write.</param>
    public static async Task<ReplWorkspace> CreateAsync(IFileSystem fileSystem, IProjectFileWriter projectWriter, CancellationToken token = default)
    {
        var scratch = ScratchWorkspace.Create(fileSystem);
        try
        {
            // named as MS-VBA names a new project: a project named as its module is one MS-VBA refuses, and one no project-qualified reference names.
            await projectWriter.SaveAsync(new ProjectFile(scratch.Root, new RDCoreProject { Name = RDCoreProject.DefaultName }), token);
        }
        catch
        {
            scratch.Dispose();
            throw;
        }

        return new ReplWorkspace(fileSystem, scratch);
    }

    /// <summary>
    /// Deletes the scratch workspace.
    /// </summary>
    public void Dispose() => _scratch.Dispose();
}
