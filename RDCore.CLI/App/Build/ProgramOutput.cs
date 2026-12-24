using RDCore.Runtime.Support.Build;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Workspace;
using System.Globalization;
using System.IO.Abstractions;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace RDCore.CLI.App.Build;

// a built program's folder. What it runs on is copied from the runtime folder, and the license terms it carries are those of the platform at platformRoot
// (ProgramNotices), the folder rdc sits in, beside rdcore.json and the platform's notices: the runtime folder itself unless it is named.
internal sealed class ProgramOutput(IFileSystem fileSystem, string runtimeFolder, string? platformRoot = null)
{
    private const string RdcName = "rdc";

    // the folder beside a published rdc that holds what the programs it builds run on, as files: rdc is one file, its own assemblies in it.
    public const string ShippedRuntimeFolder = "runtime";

    public string RuntimeFolder => runtimeFolder;

    // the runtime folder of the rdc in rdcFolder: its own folder when the assembly a built program calls into is a file there, as in its build output and
    // in a test run, and the one it ships beside it otherwise, when it is one file and its assemblies are in it.
    public static string RuntimeFolderOf(IFileSystem fileSystem, string rdcFolder)
        => fileSystem.File.Exists(fileSystem.Path.Combine(rdcFolder, $"{SupportName}.dll"))
            ? rdcFolder
            : fileSystem.Path.Combine(rdcFolder, ShippedRuntimeFolder);

    public bool IsTaken(string program)
        => fileSystem.File.Exists(fileSystem.Path.Combine(runtimeFolder, $"{program}.dll")) || string.Equals(program, RdcName, StringComparison.OrdinalIgnoreCase);

    // why nothing is written under the name of a project, or null: a project's file may give it any name, which is a path as soon as a file is named after
    // it. option names the file, or the program, in its place.
    public static string? RefusalOfName(string project, string option)
        => ProjectFilePaths.NamesAFile(project) ? null : string.Format(CultureInfo.CurrentCulture, Resources.Output_NameIsNoFileName, project, option);

    // why nothing is written to the folder a project's output goes to when none is named, folder in the project's (root), or null. It may have come with the
    // project, and be a link, as may what is in it: a file is written at its root and one folder down, and no deeper but in the extensions' folder, which is
    // made anew. An entry is asked about before the file system is asked what it is.
    public static string? RefusalOfFolder(IFileSystem fileSystem, string root, string folder)
    {
        return Refused(folder, deeper: 2) is { } refused ? string.Format(CultureInfo.CurrentCulture, Resources.Output_LeavesTheMachine, refused, root) : null;

        string? Refused(string path, int deeper)
        {
            if (ProjectFilePaths.LeavesTheMachine(fileSystem, root, path))
            {
                return path;
            }

            var full = fileSystem.Path.Combine(root, path);
            return deeper == 0 || !fileSystem.Directory.Exists(full) ? null
                : fileSystem.Directory.EnumerateFileSystemEntries(full, "*", EveryEntry)
                    .Select(entry => Refused(fileSystem.Path.Combine(path, fileSystem.Path.GetFileName(entry)), deeper - 1))
                    .FirstOrDefault(refused => refused is not null);
        }
    }

    private static readonly EnumerationOptions EveryEntry = new() { AttributesToSkip = 0, IgnoreInaccessible = true };

    // the program's executable, or null when no host was given; and the license documents the folder lacks, having none to copy. A program whose project has
    // no Visual Basic 6.0 form (hostsForms) runs on nothing of RDForms: its folder holds none of it, nor what an earlier build of the folder copied of it.
    public (string? Executable, IReadOnlyList<string> Lacking) Write(string folder, string program, byte[] assembly, byte[] pdb, string? host, string runtime,
        IReadOnlyList<LibraryDescription> libraries, bool hostsForms)
    {
        _ = fileSystem.Directory.CreateDirectory(folder);
        var dll = $"{program}.dll";
        fileSystem.File.WriteAllBytes(fileSystem.Path.Combine(folder, dll), assembly);
        fileSystem.File.WriteAllBytes(fileSystem.Path.Combine(folder, $"{program}.pdb"), pdb);
        fileSystem.File.WriteAllText(fileSystem.Path.Combine(folder, $"{program}.runtimeconfig.json"), RuntimeConfiguration());
        string[] roots = [SupportName, .. ReferencesOf(assembly)];
        var closure = RuntimeClosure(roots, hostsForms ? [] : [BuiltProgram.FormsAssembly]);
        var natives = new RuntimeNatives(fileSystem, runtimeFolder).Of(closure, runtime);
        if (!hostsForms)
        {
            var forms = RuntimeClosure(roots).Except(closure, StringComparer.OrdinalIgnoreCase).ToArray();
            RemoveRuntime(folder, forms, [.. new RuntimeNatives(fileSystem, runtimeFolder).Of(forms, runtime)
                .ExceptBy(natives.Select(native => native.Name), native => native.Name, StringComparer.OrdinalIgnoreCase)]);
        }

        CopyRuntime(folder, closure, natives);
        WriteLibraries(fileSystem, fileSystem.Path.Combine(folder, BuiltProgram.LibrariesFolder), libraries);

        string? executable = null;
        if (host is not null)
        {
            executable = fileSystem.Path.Combine(folder, AppHost.ExecutableName(program, runtime));
            var patched = AppHost.Patch(fileSystem.File.ReadAllBytes(host), dll);
            fileSystem.File.WriteAllBytes(executable, MacOSSignature.IsNeeded(runtime) ? MacOSSignature.Sign(patched, fileSystem.Path.GetFileName(executable)) : patched);
            if (!OperatingSystem.IsWindows() && fileSystem is FileSystem)
            {
                File.SetUnixFileMode(executable, File.GetUnixFileMode(executable) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            }
        }

        var lacking = new ProgramNotices(fileSystem, platformRoot ?? runtimeFolder).Write(folder, program, closure, [.. natives.Select(native => native.Name)],
            host,
            executable is null ? null : fileSystem.Path.GetFileName(executable), runtime);
        return (executable, lacking);
    }

    // the libraries the program's project references, and those they depend on, described as the platform describes them, one file each by its name: what the program's session
    // reads in place of the platform's. A library an earlier build of the folder wrote, and that the project no longer references, is not left there. rdc
    // compose writes them beside a composition, which a host reads them from.
    public static void WriteLibraries(IFileSystem fileSystem, string symbols, IReadOnlyList<LibraryDescription> libraries)
    {
        if (fileSystem.Directory.Exists(symbols))
        {
            foreach (var stale in fileSystem.Directory.EnumerateFiles(symbols, "*" + DirectoryLibrarySource.Extension).ToArray())
            {
                fileSystem.File.Delete(stale);
            }
        }

        if (libraries.Count == 0)
        {
            return;
        }

        _ = fileSystem.Directory.CreateDirectory(symbols);
        foreach (var library in libraries)
        {
            fileSystem.File.WriteAllText(fileSystem.Path.Combine(symbols, library.Name + DirectoryLibrarySource.Extension), LibraryJson.Write(library));
        }
    }

    // the folders of the extensions whose libraries the program calls (titles), each copied as it is from the platform's extensions folder (installed) into
    // the program's extensions folder (extensions): its manifest and every file it vouches for, so that the program checks them as the platform does. An
    // extension an earlier build of the folder copied, and that the program no longer calls, is not left there.
    public void WriteExtensions(string extensions, string installed, IReadOnlyList<string> titles)
    {
        if (fileSystem.Directory.Exists(extensions))
        {
            fileSystem.Directory.Delete(extensions, recursive: true);
        }

        foreach (var title in titles)
        {
            var from = fileSystem.Path.Combine(installed, title);
            foreach (var file in fileSystem.Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            {
                var to = fileSystem.Path.Combine(extensions, title, fileSystem.Path.GetRelativePath(from, file));
                _ = fileSystem.Directory.CreateDirectory(fileSystem.Path.GetDirectoryName(to)!);
                fileSystem.File.Copy(file, to, overwrite: true);
            }
        }
    }

    // what .NET runs the program on: what it runs rdc on, as rdc's own runtime configuration says, so the runtime's assemblies find what they were built
    // against; the shared framework of the version rdc runs on when rdc has none.
    private string RuntimeConfiguration()
    {
        var rdc = fileSystem.Path.Combine(runtimeFolder, $"{RdcName}.runtimeconfig.json");
        if (fileSystem.File.Exists(rdc))
        {
            return fileSystem.File.ReadAllText(rdc);
        }

        var version = Environment.Version;
        return $$"""
            {
              "runtimeOptions": {
                "tfm": "net{{version.Major}}.{{version.Minor}}",
                "framework": {
                  "name": "Microsoft.NETCore.App",
                  "version": "{{version.Major}}.{{version.Minor}}.0"
                }
              }
            }
            """;
    }

    // the assembly a built program calls into, and the root of what it runs on.
    public static string SupportName { get; } = typeof(BuiltProgram).Assembly.GetName().Name!;

    // the named assemblies of the runtime folder and every one of it they reference, followed transitively without loading them: what the program loads
    // from beside itself. A reference to the shared framework is not in the folder, and is not followed; rdc itself, its parser and its console are not
    // referenced, and are not copied. An excluded assembly is neither in it nor followed.
    public IReadOnlyList<string> RuntimeClosure(IEnumerable<string> roots, IReadOnlyCollection<string>? excluded = null)
    {
        var found = new List<string>();
        var seen = new HashSet<string>(excluded ?? [], StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<string>(roots);
        while (pending.TryDequeue(out var name))
        {
            var path = fileSystem.Path.Combine(runtimeFolder, $"{name}.dll");
            if (!seen.Add(name) || !fileSystem.File.Exists(path))
            {
                continue;
            }

            found.Add(name);
            foreach (var reference in ReferencesOf(fileSystem.File.ReadAllBytes(path)))
            {
                pending.Enqueue(reference);
            }
        }

        return found;
    }

    public static IReadOnlyList<string> ReferencesOf(byte[] assembly)
    {
        using var image = new PEReader(new MemoryStream(assembly, writable: false));
        var metadata = image.GetMetadataReader();
        return [.. metadata.AssemblyReferences.Select(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name))];
    }

    // the assemblies, their resources in each language that has them, and the native libraries they call, beside them.
    private void CopyRuntime(string folder, IReadOnlyList<string> closure, IReadOnlyList<(string Source, string Name)> natives)
    {
        foreach (var name in closure)
        {
            fileSystem.File.Copy(fileSystem.Path.Combine(runtimeFolder, $"{name}.dll"), fileSystem.Path.Combine(folder, $"{name}.dll"), overwrite: true);
        }

        foreach (var (culture, name) in CultureResources(closure))
        {
            var target = fileSystem.Path.Combine(folder, fileSystem.Path.GetFileName(culture));
            _ = fileSystem.Directory.CreateDirectory(target);
            fileSystem.File.Copy(fileSystem.Path.Combine(culture, $"{name}.resources.dll"), fileSystem.Path.Combine(target, $"{name}.resources.dll"), overwrite: true);
        }

        foreach (var (source, name) in natives.Where(native => fileSystem.File.Exists(native.Source)))
        {
            fileSystem.File.Copy(source, fileSystem.Path.Combine(folder, name), overwrite: true);
        }
    }

    // what an earlier build of the folder copied and this one does not: the assemblies, their resources and the native libraries.
    private void RemoveRuntime(string folder, IReadOnlyList<string> assemblies, IReadOnlyList<(string Source, string Name)> natives)
    {
        var files = assemblies.Select(name => fileSystem.Path.Combine(folder, $"{name}.dll"))
            .Concat(CultureResources(assemblies).Select(resources => fileSystem.Path.Combine(folder, fileSystem.Path.GetFileName(resources.Culture), $"{resources.Name}.resources.dll")))
            .Concat(natives.Select(native => fileSystem.Path.Combine(folder, native.Name)));
        foreach (var file in files.Where(fileSystem.File.Exists))
        {
            fileSystem.File.Delete(file);
        }
    }

    // the culture folders of the runtime folder that hold resources of the assemblies, with the name of each assembly they hold them of.
    private IEnumerable<(string Culture, string Name)> CultureResources(IReadOnlyList<string> assemblies)
        => fileSystem.Directory.GetDirectories(runtimeFolder).SelectMany(culture => assemblies
            .Where(name => fileSystem.File.Exists(fileSystem.Path.Combine(culture, $"{name}.resources.dll")))
            .Select(name => (culture, name)));
}
