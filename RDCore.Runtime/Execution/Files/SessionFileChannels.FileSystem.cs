using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Runtime.Abstract.StdLib;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Runtime.Execution.Files;

// what the FileSystem module does to the machine (MS-VBAL 6.1.2.5): the channels are the ones that know which files are open, which most of it has to ask,
// and the one seam file I/O goes through. What the specification leaves to the implementation, and the errors it does not name, are MS-VBA's (observed in
// Excel).
internal sealed partial class SessionFileChannels
{
    // the attributes a file can be given and read back as: what SetAttr refuses any other of (G02).
    private const VBFileAttribute SettableAttributes = VBFileAttribute.VBReadOnly | VBFileAttribute.VBHidden | VBFileAttribute.VBSystem | VBFileAttribute.VBArchive;

    // the search Dir goes on with, of the last pattern it was given: null when there is none.
    private DirSearch? _search;

    // a search that has given its first name. The names to come are null until the next one is asked for, when the directory is read again.
    private sealed record class DirSearch(string Directory, Func<string, bool> Matches, VBFileAttribute Attributes, string First)
    {
        public Queue<string>? Rest { get; set; }
    }

    /// <inheritdoc/>
    public RDCoreDiagnosticCode? TryGetCurrentDirectory(string? drive, out string path)
    {
        path = string.Empty;
        var current = CurrentDirectory();
        if (string.IsNullOrEmpty(drive))
        {
            path = current ?? string.Empty;
            return current is null ? VBRuntimeErrorId.PathNotFound.ToCode() : null;
        }

        if (DriveOf(drive) is not { } root)
        {
            return char.IsAsciiLetter(drive[0]) ? VBRuntimeErrorId.DeviceUnavailable.ToCode() : VBRuntimeErrorId.InvalidProcedureCallOrArgument.ToCode();
        }

        // the drive's own current directory, which the file system keeps for each drive it has (C: is where C's is).
        path = current is not null && IsOnDrive(current, root) ? current : fileSystem.Path.GetFullPath(root[..2]);
        return null;
    }

    /// <inheritdoc/>
    public RDCoreDiagnosticCode? TryChangeDirectory(string path)
    {
        if (Resolve(ref path) is { } unavailable)
        {
            return unavailable;
        }

        if (string.IsNullOrEmpty(path) || !fileSystem.Directory.Exists(path))
        {
            return VBRuntimeErrorId.PathNotFound.ToCode();
        }

        // the session's alone: the process, and every other session of it, stay where they are. CurDir gives it with no separator at its end, except a root's.
        _current = Path.TrimEndingDirectorySeparator(AsTheSystemKeepsIt(fileSystem.Path.GetFullPath(path)));
        return null;
    }

    // a current directory as the system keeps a process's: Windows keeps the path it is given, and elsewhere it is the real path, each link on the way where
    // it leads (macOS's /var is a link to /private/var). A link that cannot be read leaves the path as it is.
    private static string AsTheSystemKeepsIt(string full)
    {
        if (OperatingSystem.IsWindows())
        {
            return full;
        }

        try
        {
            return SDK.Platform.PlatformRootConfinement.RealPath(full);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return full;
        }
    }

    /// <inheritdoc/>
    public RDCoreDiagnosticCode? TryChangeDrive(string drive)
    {
        if (string.IsNullOrEmpty(drive))
        {
            return null;
        }

        if (DriveOf(drive) is not { } root)
        {
            return char.IsAsciiLetter(drive[0]) ? VBRuntimeErrorId.DeviceUnavailable.ToCode() : VBRuntimeErrorId.InvalidProcedureCallOrArgument.ToCode();
        }

        if (CurrentDirectory() is not { } current || !IsOnDrive(current, root))
        {
            _current = fileSystem.Path.GetFullPath(root[..2]);
        }

        return null;
    }

    // the root of the drive a drive specification's first letter names, if the file system has one.
    private string? DriveOf(string drive)
    {
        if (!char.IsAsciiLetter(drive[0]))
        {
            return null;
        }

        var letter = char.ToUpperInvariant(drive[0]);
        return fileSystem.DriveInfo.GetDrives().Select(found => found.Name).FirstOrDefault(name => name.Length >= 2 && name[1] == ':' && char.ToUpperInvariant(name[0]) == letter);
    }

    private static bool IsOnDrive(string path, string root) => path.Length >= 2 && char.ToUpperInvariant(path[0]) == char.ToUpperInvariant(root[0]) && path[1] == ':';

    /// <inheritdoc/>
    public RDCoreDiagnosticCode? TryFindFirst(string pattern, VBFileAttribute attributes, out string name)
    {
        name = string.Empty;
        var written = pattern;
        if (Resolve(ref pattern) is { } unavailable)
        {
            _search = null;
            return unavailable;
        }

        _search = null;

        // a volume label is asked for alone: with any other attribute, vbVolume is ignored.
        if (attributes == VBFileAttribute.VBVolume)
        {
            name = VolumeLabelOf(pattern);
            return null;
        }

        if (!TrySplit(pattern, out var directory, out var mask) || !fileSystem.Directory.Exists(directory))
        {
            return null;
        }

        // the mask is the one written, whatever resolving the path made of it. Three dots or more are a name no file has (recorded in MS-VBA).
        var last = FileMask.LastPart(fileSystem.Path, written);
        var matches = FileMask.Of(last.Length > 2 && !last.AsSpan().ContainsAnyExcept('.') ? last : FileMask.Read(fileSystem, directory, written, mask));
        var found = Entries(directory, matches, attributes).ToList();
        if (found.Count == 0)
        {
            return null;
        }

        name = found[0];

        // MS-VBA reads the directory as it goes: what the program renames or adds once it has the first name can still be found (recorded in Excel). Under a
        // mask that matches . it has read the directory whole by then.
        _search = new DirSearch(directory, matches, attributes, name)
        {
            Rest = name is "." or ".." || matches(".") ? new Queue<string>(found.Skip(1)) : null,
        };
        return null;
    }

    /// <inheritdoc/>
    public RDCoreDiagnosticCode? TryFindNext(out string name)
    {
        name = string.Empty;
        if (_search is null)
        {
            return VBRuntimeErrorId.InvalidProcedureCallOrArgument.ToCode();
        }

        // the last match given, what follows is a zero-length String, and then there is no pattern to go on with (D01).
        _search.Rest ??= new Queue<string>(NamesAfterTheFirst(_search));
        if (!_search.Rest.TryDequeue(out var next))
        {
            _search = null;
            return null;
        }

        name = next;
        return null;
    }

    // a session that is wiped has no search to go on with. Close and Reset do not forget it: a program may close its files in a Dir loop.
    internal void ForgetSearch() => _search = null;

    // what a directory holds now that comes after the first name a search gave, in Dir's order: nothing once the directory is gone.
    private IEnumerable<string> NamesAfterTheFirst(DirSearch search)
        => fileSystem.Directory.Exists(search.Directory)
            ? Entries(search.Directory, search.Matches, search.Attributes).Where(name => InDirOrder(name, search.First) > 0)
            : [];

    // by upper-case spelling, and two that differ by capitals alone, as a file system that keeps them apart holds, by their ordinal.
    private static int InDirOrder(string left, string right)
        => StringComparer.OrdinalIgnoreCase.Compare(left, right) is var byLetters and not 0 ? byLetters : string.CompareOrdinal(left, right);

    // what is in a directory that a mask matches, in the order Dir gives them: . and .. first, then by their upper-case spelling (D03, D11). A directory only
    // with vbDirectory, a hidden or a system file only with vbHidden or vbSystem.
    private IEnumerable<string> Entries(string directory, Func<string, bool> matches, VBFileAttribute attributes)
    {
        var withDirectories = attributes.HasFlag(VBFileAttribute.VBDirectory);
        var found = new List<string>();
        if (withDirectories)
        {
            found.AddRange(new[] { ".", ".." }.Where(matches));
        }

        var entries = fileSystem.DirectoryInfo.New(directory).EnumerateFileSystemInfos()
            .Where(entry => matches(entry.Name))
            .Where(entry => withDirectories || !entry.Attributes.HasFlag(FileAttributes.Directory))
            .Where(entry => attributes.HasFlag(VBFileAttribute.VBHidden) || !entry.Attributes.HasFlag(FileAttributes.Hidden))
            .Where(entry => attributes.HasFlag(VBFileAttribute.VBSystem) || !entry.Attributes.HasFlag(FileAttributes.System))
            .Select(entry => entry.Name)
            .Order(Comparer<string>.Create(InDirOrder));
        found.AddRange(entries);
        return found;
    }

    // the directory a pattern is in, and the mask of the names in it: a pattern ending in a separator is everything in the directory, and no pattern at all
    // is everything in the current one (D04, D07).
    private bool TrySplit(string pattern, out string directory, out string mask)
    {
        directory = string.Empty;
        mask = "*";
        try
        {
            if (pattern.Length == 0)
            {
                directory = CurrentDirectory() ?? string.Empty;
                return directory.Length > 0;
            }

            var full = fileSystem.Path.GetFullPath(pattern);
            if (pattern.EndsWith(fileSystem.Path.DirectorySeparatorChar) || pattern.EndsWith(fileSystem.Path.AltDirectorySeparatorChar))
            {
                directory = full;
                return true;
            }

            directory = fileSystem.Path.GetDirectoryName(full) ?? full;
            mask = fileSystem.Path.GetFileName(full);
            return mask.Length > 0;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or IOException)
        {
            // a pattern no path can be made of matches nothing, as one that names no directory does (D02, D05).
            return false;
        }
    }

    private string VolumeLabelOf(string pattern)
    {
        try
        {
            var root = fileSystem.Path.GetPathRoot(fileSystem.Path.GetFullPath(pattern.Length == 0 ? CurrentDirectory() ?? "." : pattern));
            return root is { Length: > 0 } ? fileSystem.DriveInfo.New(root).VolumeLabel : string.Empty;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    /// <inheritdoc/>
    public RDCoreDiagnosticCode? TryCopy(string source, string destination)
    {
        if ((Resolve(ref source) ?? Resolve(ref destination)) is { } unavailable)
        {
            return unavailable;
        }

        if (HasWildcard(source))
        {
            return VBRuntimeErrorId.BadFileNameOrNumber.ToCode();
        }

        if (fileSystem.Directory.Exists(source))
        {
            return VBRuntimeErrorId.PathOrFileAccessError.ToCode();
        }

        if (!fileSystem.File.Exists(source))
        {
            return NotFound(source);
        }

        // an empty path is no file to copy to: 76, as for a missing folder (not recorded in Excel).
        if (destination.Length == 0)
        {
            return VBRuntimeErrorId.PathNotFound.ToCode();
        }

        // a source open for Input is copied, open in any other mode it is not; the destination open in any mode is not replaced (Y02, Y11, Y12).
        if (_channels.Values.Any(channel => PathsMatch(channel.FullPath, source) && channel.Mode is not VBFileMode.Input)
            || _channels.Values.Any(channel => PathsMatch(channel.FullPath, destination)))
        {
            return VBRuntimeErrorId.FileAlreadyOpen.ToCode();
        }

        if (fileSystem.Directory.Exists(destination))
        {
            return VBRuntimeErrorId.PathOrFileAccessError.ToCode();
        }

        // a file is not copied onto a read-only one, itself included, 75; nor onto itself, 70 (recorded in Excel).
        if (fileSystem.File.Exists(destination) && fileSystem.File.GetAttributes(destination).HasFlag(FileAttributes.ReadOnly))
        {
            return VBRuntimeErrorId.PathOrFileAccessError.ToCode();
        }

        if (PathsMatch(source, destination))
        {
            return VBRuntimeErrorId.PermissionDenied.ToCode();
        }

        if (!ParentExists(destination))
        {
            return VBRuntimeErrorId.PathNotFound.ToCode();
        }

        return Attempt(() =>
        {
            fileSystem.File.Copy(source, destination, overwrite: true);

            // the copy of a read-only file, hidden or not, is neither: its attributes are vbArchive (recorded in Excel).
            const FileAttributes notCopied = FileAttributes.ReadOnly | FileAttributes.Hidden;
            var copied = fileSystem.File.GetAttributes(destination);
            // the copy of a file that is hidden and not read-only stays hidden (not asked of Excel: FX10).
            if (copied.HasFlag(FileAttributes.ReadOnly))
            {
                fileSystem.File.SetAttributes(destination, (copied & ~notCopied) | FileAttributes.Archive);
            }
        });
    }

    /// <inheritdoc/>
    public RDCoreDiagnosticCode? TryDelete(string pattern)
    {
        // a path that names nothing is refused before it is resolved: resolved, it is the folder before it, which to Kill is every file in it.
        if (FileMask.NamesNothing(fileSystem.Path, pattern))
        {
            return VBRuntimeErrorId.FileNotFound.ToCode();
        }

        if (Resolve(ref pattern) is { } unavailable)
        {
            return unavailable;
        }

        // no pattern is no file - not every file of the current directory, which is what it is to Dir.
        if (pattern.Length == 0 || !TrySplit(pattern, out var directory, out var mask) || !fileSystem.Directory.Exists(directory))
        {
            return VBRuntimeErrorId.FileNotFound.ToCode();
        }

        // unlike Dir, Kill drops the dot at the end before matching, on every platform (recorded in MS-VBA): *. is *. A name a file has exactly is that file.
        var exact = mask.EndsWith('.') && !HasWildcard(mask) && FileMask.Exists(fileSystem, directory, mask);
        var matches = FileMask.Of(exact ? mask : FileMask.WithoutDotAtEnd(mask));
        var files = Entries(directory, matches, VBFileAttribute.VBNormal).Select(match => fileSystem.Path.Combine(directory, match)).ToList();
        if (files.Count == 0)
        {
            return VBRuntimeErrorId.FileNotFound.ToCode();
        }

        foreach (var file in files)
        {
            if (_channels.Values.Any(channel => PathsMatch(channel.FullPath, file)))
            {
                return VBRuntimeErrorId.FileAlreadyOpen.ToCode();
            }

            // a read-only file is not deleted (K03).
            if (fileSystem.File.GetAttributes(file).HasFlag(FileAttributes.ReadOnly))
            {
                return VBRuntimeErrorId.PathOrFileAccessError.ToCode();
            }

            if (Attempt(() => fileSystem.File.Delete(file)) is { } failed)
            {
                return failed;
            }
        }

        return null;
    }

    /// <inheritdoc/>
    public RDCoreDiagnosticCode? TryCreateDirectory(string path)
    {
        if (Resolve(ref path) is { } unavailable)
        {
            return unavailable;
        }

        // an empty path is no directory to make: 76, as for a missing parent (not recorded in Excel).
        if (path.Length == 0)
        {
            return VBRuntimeErrorId.PathNotFound.ToCode();
        }

        if (fileSystem.Directory.Exists(path) || fileSystem.File.Exists(path))
        {
            return VBRuntimeErrorId.PathOrFileAccessError.ToCode();
        }

        // the directory it is in is not made for it (M01).
        if (!ParentExists(path))
        {
            return VBRuntimeErrorId.PathNotFound.ToCode();
        }

        return Attempt(() => fileSystem.Directory.CreateDirectory(path));
    }

    /// <inheritdoc/>
    public RDCoreDiagnosticCode? TryRemoveDirectory(string path)
    {
        if (Resolve(ref path) is { } unavailable)
        {
            return unavailable;
        }

        // a file, a pattern, are no directory (M02, M03).
        if (HasWildcard(path) || !fileSystem.Directory.Exists(path))
        {
            return VBRuntimeErrorId.PathNotFound.ToCode();
        }

        // MS-VBA does not remove its current directory (recorded in Excel): nor does a session remove its own, whatever the file system would let it do.
        if (fileSystem.Directory.EnumerateFileSystemEntries(path).Any()
            || CurrentDirectory() is { } current && PathsMatch(current, Path.TrimEndingDirectorySeparator(fileSystem.Path.GetFullPath(path))))
        {
            return VBRuntimeErrorId.PathOrFileAccessError.ToCode();
        }

        return Attempt(() => fileSystem.Directory.Delete(path, recursive: false));
    }

    /// <inheritdoc/>
    public RDCoreDiagnosticCode? TryGetAttributes(string path, out VBFileAttribute attributes)
    {
        attributes = VBFileAttribute.VBNormal;
        if ((Resolve(ref path) ?? TryFind(path)) is { } missing)
        {
            return missing;
        }

        var held = fileSystem.File.GetAttributes(path);
        attributes = (held.HasFlag(FileAttributes.ReadOnly) ? VBFileAttribute.VBReadOnly : 0)
            | (held.HasFlag(FileAttributes.Hidden) ? VBFileAttribute.VBHidden : 0)
            | (held.HasFlag(FileAttributes.System) ? VBFileAttribute.VBSystem : 0)
            | (held.HasFlag(FileAttributes.Directory) ? VBFileAttribute.VBDirectory : 0)
            | (held.HasFlag(FileAttributes.Archive) ? VBFileAttribute.VBArchive : 0);
        return null;
    }

    /// <inheritdoc/>
    public RDCoreDiagnosticCode? TrySetAttributes(string path, VBFileAttribute attributes)
    {
        if ((attributes & ~SettableAttributes) != 0)
        {
            return VBRuntimeErrorId.InvalidProcedureCallOrArgument.ToCode();
        }

        if ((Resolve(ref path) ?? TryFind(path, saysNoFolder: false)) is { } missing)
        {
            return missing;
        }

        // a file open for Input is given them, open in any other mode it is not (G03, G11).
        if (_channels.Values.Any(channel => PathsMatch(channel.FullPath, path) && channel.Mode is not VBFileMode.Input))
        {
            return VBRuntimeErrorId.FileAlreadyOpen.ToCode();
        }

        var directory = fileSystem.File.GetAttributes(path) & FileAttributes.Directory;
        var given = (attributes.HasFlag(VBFileAttribute.VBReadOnly) ? FileAttributes.ReadOnly : 0)
            | (attributes.HasFlag(VBFileAttribute.VBHidden) ? FileAttributes.Hidden : 0)
            | (attributes.HasFlag(VBFileAttribute.VBSystem) ? FileAttributes.System : 0)
            | (attributes.HasFlag(VBFileAttribute.VBArchive) ? FileAttributes.Archive : 0)
            | directory;
        return Attempt(() => fileSystem.File.SetAttributes(path, given == 0 ? FileAttributes.Normal : given));
    }

    /// <inheritdoc/>
    public RDCoreDiagnosticCode? TryGetLength(string path, out long length)
    {
        length = 0;
        if ((Resolve(ref path) ?? TryFind(path, trimsSeparator: false)) is { } missing)
        {
            // FileLen of a path under a file is 5, unlike the others' 76 (recorded in Excel).
            return missing == VBRuntimeErrorId.PathNotFound.ToCode() && IsUnderAFile(path)
                ? VBRuntimeErrorId.InvalidProcedureCallOrArgument.ToCode()
                : missing;
        }

        if (fileSystem.Directory.Exists(path))
        {
            return null;
        }

        // what the file system has of a file a channel has open: not what an Output or an Append channel has written yet - the length it had once it was
        // opened - and what a Binary or a Random one has (L02, L11).
        if (_channels.Values.FirstOrDefault(channel => PathsMatch(channel.FullPath, path)) is { } open && open.Mode is not VBFileMode.Input)
        {
            length = open.Mode is VBFileMode.Output or VBFileMode.Append ? open.Origin : open.Length;
            return null;
        }

        length = fileSystem.FileInfo.New(path).Length;
        return null;
    }

    /// <inheritdoc/>
    public RDCoreDiagnosticCode? TryReadAll(string path, out byte[] bytes)
    {
        bytes = [];
        if (path.Length == 0)
        {
            return VBRuntimeErrorId.FileNotFound.ToCode();
        }

        if (Resolve(ref path) is { } unavailable)
        {
            return unavailable;
        }

        if (HasWildcard(path))
        {
            return VBRuntimeErrorId.BadFileNameOrNumber.ToCode();
        }

        if (fileSystem.Directory.Exists(path))
        {
            return VBRuntimeErrorId.PathOrFileAccessError.ToCode();
        }

        if (!fileSystem.File.Exists(path))
        {
            return ParentExists(path) ? VBRuntimeErrorId.FileNotFound.ToCode() : VBRuntimeErrorId.PathNotFound.ToCode();
        }

        byte[] read = [];
        var error = Attempt(() => read = fileSystem.File.ReadAllBytes(path));
        bytes = read;
        return error;
    }

    /// <inheritdoc/>
    public RDCoreDiagnosticCode? TryWriteAll(string path, byte[] bytes)
    {
        if (path.Length == 0)
        {
            return VBRuntimeErrorId.PathOrFileAccessError.ToCode();
        }

        if (Resolve(ref path) is { } unavailable)
        {
            return unavailable;
        }

        if (HasWildcard(path))
        {
            return VBRuntimeErrorId.BadFileNameOrNumber.ToCode();
        }

        if (fileSystem.Directory.Exists(path))
        {
            return VBRuntimeErrorId.PathOrFileAccessError.ToCode();
        }

        if (!ParentExists(path))
        {
            return VBRuntimeErrorId.PathNotFound.ToCode();
        }

        // shared as a channel opens a file: one the program has open is written too, unless its channel locked it.
        return Attempt(() =>
        {
            using var stream = fileSystem.FileStream.New(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            stream.Write(bytes);
        });
    }

    /// <inheritdoc/>
    public RDCoreDiagnosticCode? TryGetLastWriteTime(string path, out DateTime modified)
    {
        modified = default;
        if ((Resolve(ref path) ?? TryFind(path, trimsSeparator: false)) is { } missing)
        {
            // 53 under a file (not asked of Excel: FX10).
            return missing == VBRuntimeErrorId.PathNotFound.ToCode() && IsUnderAFile(path) ? VBRuntimeErrorId.FileNotFound.ToCode() : missing;
        }

        modified = fileSystem.Directory.Exists(path) ? fileSystem.Directory.GetLastWriteTime(path) : fileSystem.File.GetLastWriteTime(path);
        return null;
    }

    // a path that is no pattern, and names a file or a directory that exists (G02, G03, L01, L03, T01). SetAttr raises 53 where the folder is missing too.
    private RDCoreDiagnosticCode? TryFind(string path, bool saysNoFolder = true, bool trimsSeparator = true)
        => HasWildcard(path) ? VBRuntimeErrorId.BadFileNameOrNumber.ToCode()
            : fileSystem.File.Exists(path) || fileSystem.Directory.Exists(path) ? null
            : saysNoFolder ? NotFound(path, trimsSeparator)
            : VBRuntimeErrorId.FileNotFound.ToCode();

    // what is raised for a file that is not there: 53, or 76 where the folder it would be in is not there either, as on a drive that is not (recorded in
    // Excel). A separator at the end is part of the name of what is looked for to GetAttr, and names the folder it would be in to FileLen and FileDateTime
    // (recorded in Excel). A path that names no folder, and one on a network share that is not there, are 53 (not recorded in Excel).
    private RDCoreDiagnosticCode? NotFound(string path, bool trimsSeparator = true)
    {
        if (path.Length == 0 || path.Contains('\0'))
        {
            return VBRuntimeErrorId.FileNotFound.ToCode();
        }

        var full = fileSystem.Path.GetFullPath(path);
        full = trimsSeparator || IsFileWithSeparator(full) ? Path.TrimEndingDirectorySeparator(full) : full;

        // a root that is not there has no folder it would be in, and is no file either.
        var folder = fileSystem.Path.GetDirectoryName(full);
        return IsOnMissingShare(full) || (folder is not null && fileSystem.Directory.Exists(folder))
            ? VBRuntimeErrorId.FileNotFound.ToCode()
            : VBRuntimeErrorId.PathNotFound.ToCode();
    }

    // whether what a full path names would be in a file, as though it were a folder.
    private bool IsUnderAFile(string path)
    {
        var full = fileSystem.Path.GetFullPath(path);
        return fileSystem.Path.GetFileName(full).Length > 0 && fileSystem.File.Exists(fileSystem.Path.GetDirectoryName(full));
    }

    // what refuses an operation the checks let through: a file that is not there, 53; a folder that is not there, 76; access, 70 unless the statement has
    // its own number for it (MS-VBA's Open raises 75); anything else about the path or the device, 75.
    private static RDCoreDiagnosticCode? Attempt(Action operation, VBRuntimeErrorId denied = VBRuntimeErrorId.PermissionDenied)
    {
        try
        {
            operation();
            return null;
        }
        catch (FileNotFoundException)
        {
            return VBRuntimeErrorId.FileNotFound.ToCode();
        }
        catch (DirectoryNotFoundException)
        {
            return VBRuntimeErrorId.PathNotFound.ToCode();
        }
        catch (UnauthorizedAccessException)
        {
            return denied.ToCode();
        }
        catch (IOException)
        {
            return VBRuntimeErrorId.PathOrFileAccessError.ToCode();
        }
    }
}
