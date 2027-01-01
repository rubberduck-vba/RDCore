using RDCore.Forms.Model;
using RDCore.Forms.Xaml;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Pictures;
using System.Globalization;
using System.IO.Abstractions;

namespace RDCore.External.Forms.RDForms;

/// <summary>
/// The files of a project that its RDForms forms name as pictures (<c>Icon="assets/app.ico"</c>), opened by their path in the project's folder.
/// </summary>
/// <remarks>
/// A form may come from anyone: <see cref="ProjectFilePaths.FileOf"/> says which file a path names, if any, each time the path is read and before any file is
/// opened. What was read of a file is kept for the next form read, and is read again once the file changes.
/// </remarks>
/// <param name="fileSystem">The file system the project is on.</param>
/// <param name="folder">The absolute path of the project's folder.</param>
public sealed class PictureFiles(IFileSystem fileSystem, string folder)
{
    private sealed record class Kept(DateTime Written, long Length, byte[] Content);

    // what the last form read named, by the path of each file: the next one is given the same bytes, which are not decoded again.
    private Dictionary<string, Kept> _kept = new(StringComparer.Ordinal);

    /// <summary>
    /// What opens the pictures of a form for one reading of it. A picture that reading does not name is dropped from what was kept.
    /// </summary>
    public FormPictureOpener NewReading()
    {
        var before = _kept;
        var now = _kept = new Dictionary<string, Kept>(StringComparer.Ordinal);
        return Open;

        byte[]? Open(string path, out string? problem)
        {
            if (ProjectFilePaths.FileOf(fileSystem, folder, path, out var refused) is not { } file)
            {
                problem = refused is { } why ? ProjectFilePaths.MessageOf(why, folder, path) : null;
                return null;
            }

            byte[]? content;
            try
            {
                content = now.TryGetValue(file, out var read) ? read.Content : HasContent(file) ? ContentOf(file, before.GetValueOrDefault(file), now) : null;
            }
            catch (Exception)
            {
                // whatever the reason, the form is made without the picture, and the problem is told.
                content = null;
            }

            problem = content is null ? string.Format(CultureInfo.CurrentUICulture, ExternalMessages.PictureUnreadable, path) : null;
            return content;
        }
    }

    /// <summary>
    /// The pictures a form's document names, and what it names that is not a picture.
    /// </summary>
    /// <param name="document">The form's document.</param>
    /// <param name="problems">What is wrong with each picture that is not there, or cannot be shown, as the user is told it.</param>
    public IReadOnlyList<FormPicture> PicturesOf(string document, out IReadOnlyList<string> problems)
    {
        var found = new List<FormPicture>();
        var open = NewReading();
        var read = FormXaml.Read(document, (string path, out string? problem) =>
        {
            var content = open(path, out problem);
            if (content is not null)
            {
                found.Add(new FormPicture(path, content));
            }

            return content;
        });
        problems = [.. read.Diagnostics.Where(each => each.Kind == FormXamlDiagnosticKind.PictureNotRead).Select(each => each.Message)];
        return found;
    }

    // whether the file, or the one a link leads to, says that it has a length: one that does not is not a picture, and is not opened.
    private bool HasContent(string file)
    {
        var info = fileSystem.FileInfo.New(file);
        return (info.ResolveLinkTarget(returnFinalTarget: true) is { } target ? fileSystem.FileInfo.New(target.FullName) : info).Length > 0;
    }

    // one byte more than a picture may have is enough for the reader to refuse the file as too large.
    private byte[] ContentOf(string file, Kept? before, Dictionary<string, Kept> now)
    {
        using var stream = fileSystem.File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var (written, length) = (fileSystem.File.GetLastWriteTimeUtc(file), stream.Length);

        // the time of a link is not its target's: what it leads to is read each time.
        var isLink = fileSystem.File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint);
        if (!isLink && before is not null && (before.Written, before.Length) == (written, length))
        {
            now[file] = before;
            return before.Content;
        }

        var content = new byte[Math.Min(length, PictureHeader.MaxBytes + 1)];
        var read = stream.ReadAtLeast(content, content.Length, throwOnEndOfStream: false);
        content = read == content.Length ? content : content[..read];
        now[file] = new Kept(written, length, content);
        return content;
    }

    /// <summary>
    /// The folder of the project a form's document is in: the nearest one above it with a project file, or its own folder when none has one.
    /// </summary>
    /// <param name="fileSystem">The file system the document is on.</param>
    /// <param name="document">The address of the document.</param>
    /// <returns>The absolute path of the folder; <see langword="null"/> for a document that is not a file.</returns>
    public static string? ProjectFolderOf(IFileSystem fileSystem, Uri? document)
    {
        if (document is not { IsAbsoluteUri: true, IsFile: true }
            || fileSystem.Path.GetDirectoryName(SDK.Model.Symbols.SymbolUri.FolderOf(document)) is not { Length: > 0 } own)
        {
            return null;
        }

        for (var folder = own; !string.IsNullOrEmpty(folder); folder = fileSystem.Path.GetDirectoryName(folder))
        {
            if (HasProjectFile(folder))
            {
                return folder;
            }
        }

        return own;

        // the names in the folder are read, and no file is opened or followed.
        bool HasProjectFile(string folder)
        {
            try
            {
                return fileSystem.Directory.EnumerateFiles(folder).Any(file =>
                    string.Equals(fileSystem.Path.GetFileName(file), ProjectFile.FileName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(fileSystem.Path.GetExtension(file), ".vbp", StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }
}
