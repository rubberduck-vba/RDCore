using System.Collections.Concurrent;
using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using NSubstitute;

namespace RDCore.Tests.Workspace;

/// <summary>
/// A file system in memory with links, that takes note of each call that would leave the machine: with a path that starts with two separators, or that goes
/// through a link to one. Reading a link itself, its attributes and its target, does not follow it, and is no such call.
/// </summary>
/// <param name="links">The target of each link, by its absolute path.</param>
internal sealed class GuardedFileSystem(params (string Path, string Target)[] links) : MockFileSystem
{
    private readonly Dictionary<string, string> _links = links.ToDictionary(link => Resolved(link.Path), link => link.Target, StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<string> _left = new();
    private readonly ConcurrentQueue<string> _asked = new();
    private IFile? _file;
    private IPath? _path;
    private IDirectory? _directory;
    private IFileInfoFactory? _fileInfo;

    /// <summary>
    /// The calls that would have left the machine.
    /// </summary>
    public IReadOnlyCollection<string> Left => _left;

    /// <summary>
    /// The paths whose attributes were asked for.
    /// </summary>
    public IReadOnlyCollection<string> Asked => _asked;

    public override IFile File => _file ??= new GuardedFile(this);

    public override IPath Path => _path ??= new GuardedPath(this);

    public override IDirectory Directory => _directory ??= new GuardedDirectory(this);

    public override IFileInfoFactory FileInfo => _fileInfo ??= new Links(this);

    /// <summary>
    /// Forgets the calls made so far: adding a file under a link resolves its path, which is the test's own call.
    /// </summary>
    public void StartNoting() => _left.Clear();

    public void AssertNothingLeft() => Assert.IsEmpty(_left, string.Join("; ", _left));

    // a path with its separators as one, and its .. resolved, from its text alone.
    private static string Resolved(string path)
    {
        var names = new List<string>();
        foreach (var name in path.Split('/', '\\').Where(name => name is not ("" or ".")))
        {
            if (name == ".." && names.Count > 0)
            {
                names.RemoveAt(names.Count - 1);
            }
            else
            {
                names.Add(name.Split("::")[0]);
            }
        }

        return string.Join('/', names);
    }

    private static bool IsElsewhere(string path) => path.Replace('\\', '/') is var text && (text.StartsWith("//", StringComparison.Ordinal) || text.StartsWith("/??/", StringComparison.Ordinal));

    private void Note(string? path, bool follows, [System.Runtime.CompilerServices.CallerMemberName] string call = "")
    {
        if (path is null)
        {
            return;
        }

        var resolved = Resolved(path);
        if (IsElsewhere(path) || _links.Any(link => IsElsewhere(link.Value)
            && (resolved.StartsWith(link.Key + "/", StringComparison.OrdinalIgnoreCase) || (follows && resolved.Equals(link.Key, StringComparison.OrdinalIgnoreCase)))))
        {
            _left.Enqueue($"{call}({path})");
        }
    }

    private sealed class GuardedFile(GuardedFileSystem files) : MockFile(files)
    {
        public override bool Exists(string? path)
        {
            files.Note(path, follows: true);
            return base.Exists(path);
        }

        public override byte[] ReadAllBytes(string path)
        {
            files.Note(path, follows: true);
            return base.ReadAllBytes(path);
        }

        public override Task<byte[]> ReadAllBytesAsync(string path, CancellationToken cancellationToken = default)
        {
            files.Note(path, follows: true);
            return base.ReadAllBytesAsync(path, cancellationToken);
        }

        public override string ReadAllText(string path)
        {
            files.Note(path, follows: true);
            return base.ReadAllText(path);
        }

        public override FileSystemStream OpenRead(string path)
        {
            files.Note(path, follows: true);
            return base.OpenRead(path);
        }

        public override FileSystemStream Open(string path, FileMode mode)
        {
            files.Note(path, follows: true);
            return base.Open(path, mode);
        }

        public override FileSystemStream Open(string path, FileMode mode, FileAccess access)
        {
            files.Note(path, follows: true);
            return base.Open(path, mode, access);
        }

        public override FileSystemStream Open(string path, FileMode mode, FileAccess access, FileShare share)
        {
            files.Note(path, follows: true);
            return base.Open(path, mode, access, share);
        }

        public override void WriteAllText(string path, string? contents)
        {
            files.Note(path, follows: true);
            base.WriteAllText(path, contents);
        }

        public override void WriteAllBytes(string path, byte[] bytes)
        {
            files.Note(path, follows: true);
            base.WriteAllBytes(path, bytes);
        }

        public override Task WriteAllTextAsync(string path, string? contents, CancellationToken cancellationToken = default)
        {
            files.Note(path, follows: true);
            return base.WriteAllTextAsync(path, contents, cancellationToken);
        }

        public override void Delete(string path)
        {
            files.Note(path, follows: false);
            base.Delete(path);
        }

        public override FileAttributes GetAttributes(string path)
        {
            files.Note(path, follows: false);
            return files._links.ContainsKey(Resolved(path)) ? FileAttributes.ReparsePoint : base.GetAttributes(path);
        }
    }

    private sealed class GuardedDirectory(GuardedFileSystem files) : MockDirectory(files, System.IO.Path.GetTempPath())
    {
        public override bool Exists(string? path)
        {
            files.Note(path, follows: true);
            return base.Exists(path);
        }

        public override IDirectoryInfo CreateDirectory(string path)
        {
            files.Note(path, follows: true);
            return base.CreateDirectory(path);
        }

        public override IEnumerable<string> EnumerateFileSystemEntries(string path, string searchPattern, EnumerationOptions enumerationOptions)
        {
            files.Note(path, follows: true);
            return base.EnumerateFileSystemEntries(path, searchPattern, enumerationOptions);
        }

        public override IEnumerable<string> EnumerateFiles(string path)
        {
            files.Note(path, follows: true);
            return base.EnumerateFiles(path);
        }

        public override IEnumerable<string> EnumerateFiles(string path, string searchPattern)
        {
            files.Note(path, follows: true);
            return base.EnumerateFiles(path, searchPattern);
        }
    }

    // resolving a path looks up each of its names that has a ~, on the machine that has it.
    private sealed class GuardedPath(GuardedFileSystem files) : MockPath(files)
    {
        public override string GetFullPath(string path)
        {
            files.Note(path, follows: false);
            return base.GetFullPath(path);
        }

        public override string GetRelativePath(string relativeTo, string path)
        {
            files.Note(path, follows: false);
            return base.GetRelativePath(relativeTo, path);
        }
    }

    private sealed class Links(GuardedFileSystem files) : IFileInfoFactory
    {
        public IFileSystem FileSystem => files;

        public IFileInfo New(string fileName)
        {
            files.Note(fileName, follows: false);
            files._asked.Enqueue(fileName);
            var target = files._links.GetValueOrDefault(Resolved(fileName));
            var info = Substitute.For<IFileInfo>();
            info.Attributes.Returns(target is null ? FileAttributes.Normal : FileAttributes.Directory | FileAttributes.ReparsePoint);
            info.LinkTarget.Returns(target);
            return info;
        }

        public IFileInfo? Wrap(FileInfo? fileInfo) => throw new NotSupportedException();
    }
}
