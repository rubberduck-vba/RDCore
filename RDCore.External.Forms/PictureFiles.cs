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
/// opened. What was read of a file is kept for the next form read, and is read again once the file changes, which <see cref="HasChanged"/> tells.
/// </remarks>
/// <param name="fileSystem">The file system the project is on.</param>
/// <param name="folder">The absolute path of the project's folder.</param>
public sealed class PictureFiles(IFileSystem fileSystem, string folder)
{
    private sealed record class Kept(DateTime Written, long Length, byte[] Content);

    // what a path of a form was found to name: a file, or why there is none. Nothing is kept of a file that is no picture, or could not be read.
    private sealed record class Named(string? File, ProjectFilePathProblem? Refused, Kept? Kept);

    // one reading of a form: what it gave, what was read of each file, and what each path it asked for names.
    private sealed class Reading
    {
        public FormXamlRead? Given { get; set; }

        public Dictionary<string, Kept> Files { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, Named> Paths { get; } = new(StringComparer.Ordinal);
    }

    // the reading of the form that is shown: the next one is given the same bytes, which are not decoded again.
    private Reading _last = new();

    /// <summary>
    /// Reads a form, whose pictures are opened by what <paramref name="read"/> is given. A picture that the form does not name is no longer kept.
    /// </summary>
    /// <param name="read">Reads the form. One that gives what it gave the last time did not read it again, and what was read of its files stays.</param>
    public FormXamlRead Read(Func<FormPictureOpener, FormXamlRead> read)
    {
        var (before, now) = (_last, new Reading());
        var given = now.Given = read(Open);
        if (!ReferenceEquals(given, before.Given))
        {
            _last = now;
        }

        return given;

        byte[]? Open(string path, out string? problem)
        {
            if (ProjectFilePaths.FileOf(fileSystem, folder, path, out var refused) is not { } file)
            {
                now.Paths[path] = new Named(null, refused, null);
                problem = refused is { } why ? ProjectFilePaths.MessageOf(why, folder, path) : null;
                return null;
            }

            byte[]? content;
            try
            {
                content = now.Files.TryGetValue(file, out var kept) ? kept.Content
                    : HasContent(file) ? ContentOf(file, before.Files.GetValueOrDefault(file), now.Files) : null;
            }
            catch (Exception)
            {
                // whatever the reason, the form is made without the picture, and the problem is told.
                content = null;
            }

            now.Paths[path] = new Named(file, null, now.Files.GetValueOrDefault(file));
            problem = content is null ? string.Format(CultureInfo.CurrentUICulture, ExternalMessages.PictureUnreadable, path) : null;
            return content;
        }
    }

    /// <summary>
    /// Whether a file that the last form read names as a picture changed since: it was written to, it is gone, or it is there and was not. No file is opened.
    /// </summary>
    /// <remarks>
    /// A file is the same while its time and its length are. A link, and a file that could not be read, always count as changed.
    /// </remarks>
    public bool HasChanged() => _last.Paths.Any(each => HasChanged(each.Key, each.Value));

    private bool HasChanged(string path, Named named)
    {
        // which file the path names is asked again before anything is asked of that file, as it is before one is opened.
        var file = ProjectFilePaths.FileOf(fileSystem, folder, path, out var refused);
        if (file != named.File || refused != named.Refused)
        {
            return true;
        }

        if (file is null)
        {
            return false;
        }

        try
        {
            if (named.Kept is not { } kept)
            {
                return HasContent(file);
            }

            var info = fileSystem.FileInfo.New(file);
            return info.Attributes.HasFlag(FileAttributes.ReparsePoint) || (info.LastWriteTimeUtc, info.Length) != (kept.Written, kept.Length);
        }
        catch (Exception)
        {
            // the next reading tells what is wrong with the file.
            return true;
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
        var read = Read(open => FormXaml.Read(document, (string path, out string? problem) =>
        {
            var content = open(path, out problem);
            if (content is not null)
            {
                found.Add(new FormPicture(path, content));
            }

            return content;
        }));
        problems = [.. read.Diagnostics.Where(each => each.Kind == FormXamlDiagnosticKind.PictureNotRead).Select(each => each.Message)];
        return found;
    }

    // whether the file, or the one a link leads to, says that it has a length: one that does not is not a picture, and is not opened.
    private bool HasContent(string file)
    {
        var info = fileSystem.FileInfo.New(file);
        return (info.LinkTarget is not null && info.ResolveLinkTarget(returnFinalTarget: true) is { } target ? fileSystem.FileInfo.New(target.FullName) : info).Length > 0;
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
}
