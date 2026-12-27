using OmniSharp.Extensions.LanguageServer.Protocol;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using System.Diagnostics.CodeAnalysis;

namespace RDCore.LanguageServer.Debugging;

/// <summary>
/// The programs of a workspace that is loaded, parsed and defined in the environment host: where one starts, and how it is started under a debugger, as F5
/// starts it; and which file is which module, which a debugger client and the platform each speak of.
/// </summary>
internal sealed class WorkspacePrograms(
    IServiceProvider services,
    IPlatformOrchestrationService orchestration,
    IWorkspaceDocumentService documents,
    IParsingClientService parsing,
    ISymbolSyncService symbols,
    IWorkspaceReloadService reload,
    System.IO.Abstractions.IFileSystem fileSystem,
    Microsoft.Extensions.Options.IOptions<RDCore.SDK.Server.Configuration.SdkAppOptions> options,
    IReferencedLibraryService libraries,
    IReferencedProjectService referencedProjects)
{
    // which file is which module, and which module is which file: made anew, and swapped whole, as the program goes on - the requests of a client
    // that read them meanwhile read one or the other, never half of each. A file of blocks is several modules, each addressed in its document
    // (RDCoreDocument).
    private sealed record class Maps(IReadOnlyDictionary<string, RDCoreDocument> ByPath, IReadOnlyDictionary<string, ModuleSource> ByModule);

    // the file a module is written in, and its address; and whether it is a module of the project that runs, and not of one that project references.
    private readonly record struct ModuleSource(string Path, Uri Address, bool IsOfTheProgram);

    private Maps _maps = new(new Dictionary<string, RDCoreDocument>(), new Dictionary<string, ModuleSource>());

    // the paths of the files of a Windows workspace are not case-sensitive, and a client is no more careful than the file system is about which case it uses.
    private static StringComparer PathComparer => WorkspacePaths.Comparer;

    /// <summary>
    /// Maps the files of the workspace to its modules as they are parsed now, and takes what the host has now as what the program has: the workspace as it is
    /// opened, once it is parsed and defined in the host.
    /// </summary>
    public void Map()
    {
        MapDocuments();
        _baseline = BaselineOf(Volatile.Read(ref _maps));
    }

    // a module is named as RD-VBA names it (RDCoreDocument.NameOf), as the symbols of the workspace are defined: by its source's Attribute VB_Name, the
    // name of the file when the source does not say, and a block's by its header. The project that runs is mapped first: a module of a project it references
    // takes no name one of its own has, for the program starts in the module the name is mapped to.
    private void MapDocuments()
    {
        var byPath = new Dictionary<string, RDCoreDocument>(PathComparer);
        var byModule = new Dictionary<string, ModuleSource>(StringComparer.OrdinalIgnoreCase);
        var ofTheProgram = documents.GetProjectDocuments(documents.WorkspaceRoot).Select(document => document.Id.Uri).ToHashSet();
        foreach (var document in documents.GetAllDocuments().OrderByDescending(document => ofTheProgram.Contains(document.Id.Uri)))
        {
            var own = ofTheProgram.Contains(document.Id.Uri);
            var uri = document.Id.Uri.ToUri();
            if (!parsing.TryGetCached(uri, out var parse) || parse.SyntaxTree is null)
            {
                continue;
            }

            var path = Path.GetFullPath(document.Id.Uri.GetFileSystemPath());
            var file = new RDCoreDocument(uri, parse);
            byPath[path] = file;
            var source = new ModuleSource(path, uri, own);
            if (own)
            {
                byModule[file.NameOf(uri)!] = source;
            }
            else
            {
                byModule.TryAdd(file.NameOf(uri)!, source);
            }

            foreach (var block in parse.BlockModules)
            {
                byModule.TryAdd(block.Name, new ModuleSource(path, block.Uri, own));
            }
        }

        if (Volatile.Read(ref _program) is { Lone: true } lone)
        {
            byPath[lone.Path] = lone.File;
            byModule[lone.Modules[0]] = new ModuleSource(lone.Path, lone.File.File, IsOfTheProgram: true);
        }

        _ = Interlocked.Exchange(ref _maps, new Maps(byPath, byModule));
    }

    // the file a launch names as the program (ProgramLaunchRequestArguments.Program): the modules where it starts are its own. A lone file is not a file of the
    // workspace, and its parse is its own: no document holds it.
    private sealed record class ProgramFile(string Path, RDCoreDocument File, string[] Modules, bool Lone);

    private ProgramFile? _program;

    /// <inheritdoc cref="IDebugWorkspace.OpenProgramFileAsync"/>
    public async Task<string?> OpenProgramFileAsync(string path, CancellationToken token)
    {
        var full = Path.GetFullPath(path);
        if (TryGetFile(full, out var listed) && ProgramFiles().Any(file => PathComparer.Equals(FullPath(file), full)))
        {
            Volatile.Write(ref _program, new ProgramFile(full, listed, [.. listed.ModuleUris.Select(module => listed.NameOf(module)!)], Lone: false));
            return null;
        }

        // a workspace of a folder runs its own files: a file outside it is run in a workspace of its own. Only the scratch workspace of an adapter started on
        // no folder takes one, as a module of the session's and the one module of the program: a lone document is a project of its own.
        if (!ScratchWorkspace.Is(fileSystem, documents.WorkspaceRoot))
        {
            return DebuggerMessages.FileNotInWorkspace;
        }

        string source;
        try
        {
            source = ModuleFileText.Decode(await fileSystem.File.ReadAllBytesAsync(full, token), options.Value.Environment.AnsiCodePage).Text;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return exception.Message;
        }

        var uri = DocumentUri.FromFileSystemPath(full).ToUri();
        var parse = await parsing.ParseFragmentAsync(uri, source, token);
        if (parse.SyntaxTree is null)
        {
            return parse.SyntaxErrors.FirstOrDefault()?.Description is { Length: > 0 } why ? why : DebuggerMessages.ModuleNotParsed;
        }

        // a module with a syntax error is defined as well: the host refuses to run it when it loads it, unless the error is in a branch of a #If that is
        // excluded, which only the host knows (RD-VBAL §2.6.1).
        var file = new RDCoreDocument(uri, parse);
        var name = file.NameOf(uri)!;
        if (libraries.Refusal(name) is { } taken)
        {
            return taken;
        }

        _ = await symbols.SyncModuleAsync(name, parse, token, sessionModule: true);
        Volatile.Write(ref _program, new ProgramFile(full, file, [name], Lone: true));
        MapDocuments();
        return null;
    }

    // the parse a module is run on: a lone program file's is its own, and a file of the workspace's is what its document has now.
    private ModuleParseResult? ParseOf(RDCoreDocument entry, Uri module)
        => Volatile.Read(ref _program) is { Lone: true } lone && ReferenceEquals(lone.File, entry) ? entry.ParseOf(module)
            : parsing.TryGetCached(entry.File, out var parse) ? new RDCoreDocument(entry.File, parse).ParseOf(module) : null;

    // what the program had as it was started, or as it last went on. A file listed and missing, or a module that could not be loaded, as the program was
    // started is no edit - the program ran without it - and is not why it can't go on: what is refused is what is so since.
    private sealed record class Baseline(IReadOnlySet<string> Readable, IReadOnlySet<string> Unloaded, IReadOnlyDictionary<string, RDCoreDocument> Names);

    private Baseline _baseline = new(new HashSet<string>(), new HashSet<string>(), new Dictionary<string, RDCoreDocument>());

    // a load that failed or was stopped left the host with what nothing says: it is loaded again before the program goes on.
    private bool _loadFailed;

    // the files of the project the host runs: the modules of another project are no code of the program.
    private WorkspaceDocument[] ProgramFiles() => [.. documents.GetProjectDocuments(documents.WorkspaceRoot).Where(document => document.IsFile)];

    private static string FullPath(WorkspaceDocument file) => Path.GetFullPath(file.Id.Uri.GetFileSystemPath());

    private string? Unreadable(WorkspaceDocument file)
    {
        try
        {
            using var readable = fileSystem.File.OpenRead(file.Id.Uri.GetFileSystemPath());
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return exception.Message;
        }
    }

    // what the host does not have as it is now, and why: a module it could not define or load, and a file with no parse of its text - the parser gave none, or
    // was not asked again after it failed.
    private Dictionary<string, string> Unloaded(IEnumerable<WorkspaceDocument> files)
    {
        var unloaded = new Dictionary<string, string>(symbols.Unsynced, StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            if (!parsing.TryGetCached(file.Id.Uri.ToUri(), file.Version, out var parse) || parse.SyntaxTree is null)
            {
                var why = parse?.SyntaxErrors.FirstOrDefault()?.Description;
                unloaded.TryAdd(Path.GetFileName(file.Id.Uri.GetFileSystemPath()), string.IsNullOrEmpty(why) ? DebuggerMessages.ModuleNotParsed : why);
            }
        }

        return unloaded;
    }

    // why the program can't go on with what is saved in the projects it references, or null when it can: their files are loaded as the program is launched and
    // not again, so a file that is not what was loaded is code the program does not have until it is launched again. One put back as it was is no edit.
    private async Task<string?> ReferencedEditsAsync(CancellationToken token)
    {
        var edited = new List<string>();
        foreach (var project in referencedProjects.ProjectsReferencedAtAnyDepth(documents.WorkspaceRoot))
        {
            foreach (var file in documents.GetProjectDocuments(project.Project.Root))
            {
                if (Unreadable(file) is { } why)
                {
                    // one that could not be read as the program was launched is none of its code.
                    if (file.Text.Length > 0)
                    {
                        return string.Format(DebuggerMessages.ResumeRefusedForUnreadable, file.FileName, why);
                    }
                }
                else if (await IsEditedAsync(file, token))
                {
                    edited.Add(project.Name);
                    break;
                }
            }
        }

        return edited.Count == 0 ? null : string.Format(DebuggerMessages.ResumeRefusedForReferencedProject, string.Join(", ", edited));
    }

    // whether a file on disk, or its companion file, is not what its document was loaded with.
    private async Task<bool> IsEditedAsync(WorkspaceDocument file, CancellationToken token)
    {
        var path = file.Id.Uri.GetFileSystemPath();
        var text = ModuleFileText.Decode(await fileSystem.File.ReadAllBytesAsync(path, token), options.Value.Environment.AnsiCodePage).Text;
        return !string.Equals(text, file.Text, StringComparison.Ordinal)
            || !FormDesigner.ReadCompanion(fileSystem, path, text, out _).Span.SequenceEqual(file.Companion.Span);
    }

    private Baseline BaselineOf(Maps maps, IReadOnlyDictionary<string, RDCoreDocument>? names = null)
    {
        var files = ProgramFiles();
        return new Baseline(
            files.Where(file => Unreadable(file) is null).Select(FullPath).ToHashSet(PathComparer),
            Unloaded(files).Keys.ToHashSet(StringComparer.OrdinalIgnoreCase),
            names ?? maps.ByPath);
    }

    // a client writes a path as its platform does, and the workspace has them as the file system does.
    /// <inheritdoc cref="IDebugWorkspace.TryGetFile"/>
    public bool TryGetFile(string path, [MaybeNullWhen(false)] out RDCoreDocument file)
        => Volatile.Read(ref _maps).ByPath.TryGetValue(Path.GetFullPath(path), out file);

    /// <inheritdoc cref="IDebugWorkspace.TryGetPath"/>
    public bool TryGetPath(string moduleName, out string path)
    {
        var found = Volatile.Read(ref _maps).ByModule.TryGetValue(moduleName, out var module);
        path = module.Path ?? string.Empty;
        return found;
    }

    /// <inheritdoc cref="IDebugWorkspace.EntryPointAsync"/>
    public async Task<HostEntryPointsResult> EntryPointAsync(string? entryPoint, CancellationToken token)
    {
        var maps = Volatile.Read(ref _maps);
        string[] program = Volatile.Read(ref _program) is { } named ? named.Modules
            : [.. ProgramFiles().Select(FullPath).Where(maps.ByPath.ContainsKey).Select(path => maps.ByPath[path])
                .SelectMany(file => file.ModuleUris.Select(module => file.NameOf(module)!))];
        if (program.Length == 0)
        {
            return new HostEntryPointsResult { Refusal = ProgramEntryPointRefusal.NotFound };
        }

        // which header of a declaration written in each branch of a #If block is the live one is the host's to say: it has the project's constants, and its
        // build section.
        var environment = orchestration.RuntimeEnvironment;
        await environment.WaitForReadyAsync(token);
        return await environment.SendRequestAsync<HostEntryPointsParams, HostEntryPointsResult>(
            new HostEntryPointsParams { EntryPoint = entryPoint, Modules = program }, token);
    }

    /// <inheritdoc cref="IDebugWorkspace.StartAsync"/>
    public async Task<ExecuteResult> StartAsync(string moduleName, string entryPoint, CancellationToken token)
    {
        var maps = Volatile.Read(ref _maps);
        if (!maps.ByModule.TryGetValue(moduleName, out var module) || !module.IsOfTheProgram || !maps.ByPath.TryGetValue(module.Path, out var entry)
            || ParseOf(entry, module.Address) is not { } parse)
        {
            return new ExecuteResult
            {
                Outcome = ExecutionOutcome.NotFound,
                ErrorMessage = string.Format(DebuggerMessages.NotAModuleOfTheWorkspace, moduleName),
            };
        }

        var environment = orchestration.RuntimeEnvironment;
        await environment.WaitForReadyAsync(token);

        // a program run again has the modules as they are named now, and what is loaded now.
        Volatile.Write(ref _baseline, BaselineOf(maps));

        // the symbols of the workspace were defined under this address; the same declaration addressed another way is another declaration. A block's module is
        // run on its own part of its file's parse, as it was defined.
        var moduleUri = SymbolUri.Module(documents.WorkspaceRoot, moduleName);
        using var shellRun = ShellRun();
        return await environment.SendRequestAsync<HostExecuteParams, ExecuteResult>(new HostExecuteParams
        {
            Json = PlatformJson.Serialize(new HostExecutePayload(moduleUri, parse)),
            ModuleName = moduleName,
            EntryPoint = entryPoint,
            Debug = true,
            StreamOutput = true,
            Unattended = services.GetService(typeof(RDCore.SDK.Server.Services.IPlatformClientCapabilitiesService))
                is RDCore.SDK.Server.Services.IPlatformClientCapabilitiesService expected && expected.Expects(capabilities => capabilities.Unattended),
        }, token);
    }

    // the debug program is the shell's: it goes to the host at once, and an extension's run waits for it to end.
    private IDisposable? ShellRun() => (services.GetService(typeof(Runtime.HostProgramLane)) as Runtime.HostProgramLane)?.ShellRun();

    // the module a statement of the debug console runs in, and the procedure that is the statement. The module's name is not an identifier, so no module of
    // the project has it, and defining it in the session replaces none: the shell's line, in a workspace, runs in one of its own with such a name (_Immediate).
    private const string ConsoleModule = "_DebugConsole";
    private const string ConsoleProcedure = "DebugConsole_Statement";

    /// <inheritdoc cref="IDebugWorkspace.RunStatementAsync"/>
    public async Task<ExecuteResult> RunStatementAsync(string text, CancellationToken token)
    {
        if (text.Contains('\n') || text.Contains('\r') || string.IsNullOrWhiteSpace(text))
        {
            return new ExecuteResult { Outcome = ExecutionOutcome.SyntaxError, Diagnostics = [DebuggerMessages.StatementIsOneLine] };
        }

        var trimmed = text.Trim();
        var source = trimmed.StartsWith('?') ? $"Debug.Print {trimmed[1..].TrimStart()}" : trimmed;
        var moduleUri = SymbolUri.Module(documents.WorkspaceRoot, ConsoleModule);
        var parse = await parsing.ParseFragmentLiveAsync(moduleUri, $"Public Sub {ConsoleProcedure}()\r\n{source}\r\nEnd Sub\r\n", token);
        if (parse.SyntaxTree is null || !parse.IsSuccess)
        {
            return new ExecuteResult
            {
                Outcome = ExecutionOutcome.SyntaxError,
                Diagnostics = parse.SyntaxErrors.Any() ? [.. parse.SyntaxErrors.Select(error => error.Description)] : [DebuggerMessages.NotAStatement],
            };
        }

        // the host resolves the procedure out of its own symbol table: the module is defined there first, as a module of the session's.
        moduleUri = await symbols.SyncModuleAsync(ConsoleModule, parse, token, sessionModule: true);
        var environment = orchestration.RuntimeEnvironment;
        await environment.WaitForReadyAsync(token);
        using var shellRun = ShellRun();
        return await environment.SendRequestAsync<HostExecuteParams, ExecuteResult>(new HostExecuteParams
        {
            Json = PlatformJson.Serialize(new HostExecutePayload(moduleUri, parse)),
            ModuleName = ConsoleModule,
            EntryPoint = ConsoleProcedure,
            Debug = true,
            StreamOutput = true,
        }, token);
    }

    /// <inheritdoc cref="IDebugWorkspace.ReloadChangedAsync"/>
    public async Task<string?> ReloadChangedAsync(CancellationToken token)
    {
        // asked before anything is loaded: a file the program shares with a project it references stays what the program was launched with.
        if (await ReferencedEditsAsync(token) is { } refused)
        {
            return refused;
        }

        var baseline = Volatile.Read(ref _baseline);
        var files = new List<WorkspaceDocument>();

        // a file that is gone, locked or can't be read is no code to go on with: the program waits on the code it had, which it is told. One that could not be
        // read when the program started is not read now either: the program has none of its code.
        foreach (var file in ProgramFiles())
        {
            if (Unreadable(file) is not { } why)
            {
                files.Add(file);
            }
            else if (baseline.Readable.Contains(FullPath(file)))
            {
                return string.Format(DebuggerMessages.ResumeRefusedForUnreadable, Path.GetFileName(file.Id.Uri.GetFileSystemPath()), why);
            }
        }

        // the files are read and told apart from what was loaded by their text: one that was saved as it was is nothing changed. What another request had
        // loaded, and is loading still, is waited for too. A batch that loaded anything defined the whole workspace again.
        WorkspaceReloadResult? reloaded;
        try
        {
            reloaded = files.Count == 0 ? null : await reload.ReloadFilesAsync([.. files.Select(file => file.Id.Uri.ToUri())], token);
            await reload.WhenIdleAsync(token);
        }
        catch
        {
            _loadFailed = true;
            throw;
        }

        if (reloaded is { IsUnchanged: false })
        {
            _loadFailed = false;
        }

        // the documents as the load left them: a file that was saved changed is another version of its document.
        var read = files.Select(FullPath).ToHashSet(PathComparer);
        files = [.. ProgramFiles().Where(file => read.Contains(FullPath(file)))];

        // what the host could not define or load since, as its text is now, holds the code it had - and so does what a load that failed or was stopped did not
        // reach: it is loaded again, since nothing else would.
        var unloaded = Unloaded(files);
        if ((_loadFailed || unloaded.Keys.Any(name => !baseline.Unloaded.Contains(name))) && reloaded is not { IsUnchanged: false })
        {
            try
            {
                foreach (var file in files.Where(file => !parsing.TryGetCached(file.Id.Uri.ToUri(), file.Version, out var parse) || parse.SyntaxTree is null))
                {
                    _ = await parsing.ParseDocumentAsync(file.Id.Uri.ToUri(), token);
                }

                await symbols.SyncWorkspaceAsync(token, replace: true);
            }
            catch
            {
                _loadFailed = true;
                throw;
            }

            _loadFailed = false;
            unloaded = Unloaded(files);
        }

        MapDocuments();
        if (unloaded.Where(module => !baseline.Unloaded.Contains(module.Key)).ToList() is { Count: > 0 } since)
        {
            return string.Format(DebuggerMessages.ResumeRefusedForUnloaded,
                string.Join("\n", since.Select(module => "  " + string.Format(DebuggerMessages.EditNamed, module.Key, module.Value))));
        }

        // a module named otherwise by its source than it was when the program started is a module the program does not have - its breakpoints, its frames are
        // of the name it had - until it is run again, whatever is saved meanwhile; named back, it is the module the program has. A block's header names its
        // module as an attribute names a file's: a name gone from a file where another has come is a module renamed.
        var maps = Volatile.Read(ref _maps);
        foreach (var (path, was) in baseline.Names)
        {
            if (maps.ByPath.TryGetValue(path, out var now) && Renamed(was, now) is ({ } from, { } to))
            {
                return string.Format(DebuggerMessages.ResumeRefusedForRenamed, from, to);
            }
        }

        // the program goes on with what is loaded now: what is refused next is what changes from it.
        Volatile.Write(ref _baseline, BaselineOf(maps, baseline.Names));
        return null;
    }

    // the name a file's module had and the one it has now: the file's own module named otherwise, or a block's name gone where another has come (a block added
    // or removed alone is a module added or removed, which the load says).
    private static (string? From, string? To) Renamed(RDCoreDocument was, RDCoreDocument now)
    {
        var (from, to) = (was.NameOf(was.File), now.NameOf(now.File));
        if (!string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
        {
            return (from, to);
        }

        var gone = Blocks(was).Except(Blocks(now), StringComparer.OrdinalIgnoreCase).FirstOrDefault();
        var come = Blocks(now).Except(Blocks(was), StringComparer.OrdinalIgnoreCase).FirstOrDefault();
        return gone is not null && come is not null ? (gone, come) : (null, null);

        static IEnumerable<string> Blocks(RDCoreDocument file) => file.Parse.BlockModules.Select(block => block.Name);
    }
}
