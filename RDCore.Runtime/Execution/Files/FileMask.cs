namespace RDCore.Runtime.Execution.Files;

// what a path's last part names, read from the text as it is written: Windows' path functions rewrite a dot or a space at its end.
internal static class FileMask
{
    private static readonly char[] Separators = ['\\', '/'];

    // what follows the last separator, or a drive's colon.
    public static string LastPart(string path) => path[Math.Max(path is [_, ':', ..] ? 2 : 0, path.LastIndexOfAny(Separators) + 1)..];

    // whether a path's last part is empty, or of dots and spaces alone: it names no file to delete (recorded in Excel). Asked of the text as written, for
    // Windows' path functions take such a part away, leaving the folder before it.
    public static bool NamesNothing(string path) => !LastPart(path).AsSpan().ContainsAnyExcept('.', ' ');
}
