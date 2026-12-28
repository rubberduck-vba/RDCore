using System.IO.Abstractions;
using System.IO.Enumeration;

namespace RDCore.Runtime.Execution.Files;

// a path's last part as the file functions read it: its * and ?, matched as MS-VBA was recorded to match them, and a dot or a space at its end, which
// Windows' path functions rewrite, so that it is read from the text. There are no 8.3 short names to match as well.
internal static class FileMask
{
    private static readonly char[] Separators = ['\\', '/'];

    // translated as Windows translates a mask (a ? before a dot may stand for nothing), once for all the names asked, whatever their case.
    public static Func<string, bool> Of(string mask)
    {
        // .NET makes *.? into *">, where all of it may stand for nothing and * takes every name; Windows stops that * at the last dot: <">.
        var expression = FileSystemName.TranslateWin32Expression(mask).Replace("*\">", "<\">", StringComparison.Ordinal);
        return name => FileSystemName.MatchesWin32Expression(expression, name, ignoreCase: true);
    }

    // the mask of a path's last part, given the name a path function made of it. One that ends in a dot is taken from the text. With no wildcard it is the
    // entry of exactly that name (Linux and macOS keep one). Else the dots at its end are dropped, but that a * left there stops at the last dot, unless the
    // mask is *.*: *. and a*. are the names with no extension. As Windows answers for itself.
    public static string Read(IFileSystem files, string? directory, string path, string name)
    {
        var written = LastPart(files.Path, path);
        if (!written.EndsWith('.') || NamesNothing(files.Path, path))
        {
            return name;
        }

        var trimmed = written.TrimEnd('.');
        if (written.AsSpan().IndexOfAny('*', '?') < 0)
        {
            return Exists(files, directory, written) ? written : trimmed;
        }

        return trimmed.EndsWith('*') && trimmed != "*.*" ? trimmed + "." : trimmed;
    }

    // a name without the dots at its end, as Windows' path functions leave it; dots alone are kept, being no mask otherwise.
    public static string WithoutDotAtEnd(string name) => name.AsSpan().ContainsAnyExcept('.') ? name.TrimEnd('.') : name;

    // whether a directory has an entry of exactly this name, whatever its case.
    public static bool Exists(IFileSystem files, string? directory, string name)
        => directory is not null && files.Directory.Exists(directory)
            && files.Directory.EnumerateFileSystemEntries(directory)
                .Any(entry => string.Equals(files.Path.GetFileName(entry), name, StringComparison.OrdinalIgnoreCase));

    // what follows the last separator, or a drive's colon where paths have drives: elsewhere a colon is part of a name.
    public static string LastPart(IPath paths, string path)
        => path[Math.Max(path is [_, ':', ..] && paths.VolumeSeparatorChar == ':' ? 2 : 0, path.LastIndexOfAny(Separators) + 1)..];

    // whether a path's last part is empty, or of dots and spaces alone: it names no file to delete (recorded in Excel). Asked of the text as written, for
    // Windows' path functions take such a part away, leaving the folder before it.
    public static bool NamesNothing(IPath paths, string path) => !LastPart(paths, path).AsSpan().ContainsAnyExcept('.', ' ');
}
