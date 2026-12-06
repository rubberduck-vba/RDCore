using RDCore.CLI.ConsoleIO.Model;
using RDCore.SDK.Client;
using System.IO.Abstractions;

namespace RDCore.CLI.App.Repl.Commands;

/// <summary>
/// <c>SAVE</c>: writes the program to a <c>.rdc</c> file, and tells the language server around the write the way an editor does: about to save
/// (<c>willSave</c>, <c>willSaveWaitUntil</c>), then saved (<c>didSave</c>).
/// </summary>
/// <remarks>
/// With no file name, the program is saved to the file it was loaded from or last saved to. Saving to another file is saving a document as another: the
/// language server is told the first is closed and the second is open.
/// </remarks>
internal sealed class SaveReplCommand(IFileSystem fileSystem) : IReplCommand
{
    public string Name => ReplCommandNames.Save;
    public bool WorksOnTheProgram => true;
    public string Summary => Resources.Repl_Save_Summary;

    public async Task<ReplCommandResult> ExecuteAsync(ReplCommandContext context, string arguments, CancellationToken token)
    {
        var path = arguments.Length == 0 && context.Document is { IsScratch: false, Uri: { IsFile: true } open }
            ? open.LocalPath
            : ReplFilePathService.Resolve(fileSystem, arguments);
        if (path is null)
        {
            context.Console.WriteMessage(MessageKind.Error, Resources.Repl_BadFileName);
            return ReplCommandResult.Continue;
        }

        if (context.Document.Uri?.LocalPath != path)
        {
            // the program is the module of the file it is saved as from now on. The module it was run as is no longer its own, and the host holds one module
            // by a name: left there, it would be a second copy of the code, hiding the new module's members. A program that waits in it is not ended.
            var before = context.Program.Module;
            await context.Document.OpenAsync(path, token);
            if (!string.Equals(before, context.Program.Module, StringComparison.OrdinalIgnoreCase) && context.Platform.Provides<SessionDiscard>())
            {
                await context.Platform.DiscardAsync(before, token);
            }
        }

        var text = await context.Document.WillSaveAsync(token);
        await fileSystem.File.WriteAllTextAsync(path, text, token);
        await context.Document.SavedAsync(text, token);
        return ReplCommandResult.Continue;
    }
}
