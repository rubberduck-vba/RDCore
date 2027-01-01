using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RDCore.External;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Build;
using RDCore.Runtime.Support.Host.Handlers;
using RDCore.SDK.Extensibility.Libraries;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Hosting;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;
using System.IO.Abstractions;
using RDCore.SDK.Runtime;

namespace RDCore.Runtime.Support.Host;

// a program as it was composed from its files, which composes each of its machines without a parser, and is written to a file for a host to load: its
// project and the root the identities of its symbols are relative to, the environment its machines run in and what runs their code, the modules each file
// declares (its source is not read again), what was defined in the session it was composed in, in order, and its documents, each file with its parse.
internal sealed record class ProgramCompositionImage(
    RDCoreProject Project, Uri Root, BuiltEnvironment Environment, VBExecutionEngine ExecutionEngine, IReadOnlyList<BuiltModule> Modules,
    IReadOnlyList<DefineSymbolsParams> Definitions, IReadOnlyList<RDCoreDocument> Documents)
{
    // the version of the format this platform writes, and the only one it reads. Version 2 names the extension libraries the project references.
    // Version 3 marks the implicit Me of a class member in the symbols it defines. Version 4 records the text left over after an annotation, without which
    // a host reads the annotation as one that has effect, and the parse of each document is of the file's live lines (MS-VBAL §3.4): what a dead branch
    // writes is only in the parse of the text as written (ModuleParseResult.First).
    public const int CurrentFormatVersion = 4;

    // the extension of a composition file, as rdc compose names it.
    public const string Extension = ".rdcomposition";

    // the libraries the project references that an extension provides: their code is not in the platform, and a host gives it to every machine
    // (ExternalWorld.ExtensionLibraries). Their descriptions are among the libraries written beside the composition.
    public IReadOnlyList<string> ExtensionLibraries { get; init; } = [];

    public int FormatVersion { get; init; } = CurrentFormatVersion;

    // the projects of the workspace the project references, with which each machine's session is composed: each one's code binds against its own
    // references (MS-VBAL §4.1). A composition that does not say has none.
    public IReadOnlyList<ReferencedProject> ReferencedProjects { get; init; } = [];

    // the pictures the program's forms name by the path of their files. A composition that does not say has none.
    public IReadOnlyList<ProgramPicture> Pictures { get; init; } = [];

    // the environment a machine runs in, under the stricter of the policy the program was composed with and its host's (BuiltEnvironment.ProfileUnder).
    public RuntimeEnvironmentProfile ProfileUnder(ExecutionPolicy host) => Environment.ProfileUnder(host) with { ExecutionEngine = ExecutionEngine };

    // the modules of each file, by its path relative to the root, as a session is composed with them (EnvironmentSessionProvider.Compose).
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyDictionary<string, IReadOnlyList<DeclaredModule>> Known => BuiltModule.Known(Modules);

    public string ToJson() => PlatformJson.Serialize(this);

    // a composition of another format is refused: what it holds may mean something else to this platform.
    public static ProgramCompositionImage Of(string json, string source)
    {
        ProgramCompositionImage? image;
        try
        {
            image = PlatformJson.Deserialize<ProgramCompositionImage>(json);
        }
        catch (System.Text.Json.JsonException exception)
        {
            throw new InvalidDataException($"{source} is not a program composition: {exception.Message}", exception);
        }

        if (image is null)
        {
            throw new InvalidDataException($"{source} is not a program composition.");
        }

        return image.FormatVersion == CurrentFormatVersion
            ? image
            : throw new InvalidDataException(
                $"{source} is a program composition of format {image.FormatVersion}; this platform reads format {CurrentFormatVersion}. "
                    + "Compose the program again with this platform's rdc.");
    }
}

// what the machines of a composed program use where they run: the file system their sessions act on, the libraries the project references, what they log
// to, the workspace's settings (the defaults when none are given), and the outside world of the machine they reach (MachineExternal.World when none is).
internal sealed record class ProgramServices(
    IFileSystem FileSystem, ILibrarySource Libraries, ILoggerFactory Loggers, IOptions<SdkAppOptions>? Options = null, ExternalWorld? Outside = null)
{
    // the execution policy of the host the machines run in, which the program's own can only make stricter.
    public ExecutionPolicy Policy { get; init; } = ExecutionPolicy.Default;

    // the outside world of the machines: the external host's of the executable given, or the machine's, with the libraries of extensions a host gives
    // (none: the world as it is, which has none).
    public static ExternalWorld? WorldOf(string? externalHost, IReadOnlyList<LoadedExtensionLibrary>? extensions)
    {
        var world = externalHost is { } executable ? MachineExternal.WorldOf(executable) : null;
        return extensions is { Count: > 0 } ? (world ?? MachineExternal.World) with { ExtensionLibraries = extensions } : world;
    }

    // the libraries the project references that are libraries of the extensions given, by their names, in the order of the references.
    public static IReadOnlyList<string> ExtensionLibrariesOf(IReadOnlyList<LibraryDescription> referenced, IReadOnlyList<LoadedExtensionLibrary>? extensions)
        => extensions is null
            ? []
            : [.. referenced.Select(library => library.Name)
                .Where(name => extensions.Any(extension => string.Equals(extension.Library.Name, name, StringComparison.OrdinalIgnoreCase)))];

    // the extension libraries a composed or built program names that the host does not give: its machines could not call them.
    public static IReadOnlyList<string> NotGiven(IEnumerable<string> named, IReadOnlyList<LoadedExtensionLibrary>? extensions)
        => [.. named.Where(
            name => extensions?.Any(extension => string.Equals(extension.Library.Name, name, StringComparison.OrdinalIgnoreCase)) != true)];
}

// a program composed once, which makes as many machines as its host runs at once, concurrently. The session it was composed in (loaded), when it is given,
// is the first machine's: nothing ran in it. Every other machine has a session of its own, composed again from the image, with what the machines have in
// common found once (CompositionReplay). Disposing the program disposes that first session if no machine took it, and no machine. The JSON schemas read
// the symbols of a session of their own, composed at the first call and disposed with the program: a machine's session is its machine's, and goes with it.
internal sealed class ComposedProgram(ProgramCompositionImage image, ProgramServices services, EnvironmentSessionProvider? loaded = null) : IComposedProgram
{
    private static readonly IReadOnlyDictionary<string, System.Text.Json.Nodes.JsonNode?> NoArguments
        = new Dictionary<string, System.Text.Json.Nodes.JsonNode?>();

    private readonly SemaphoreSlim _composingSymbols = new(1, 1);
    private readonly CompositionReplay _replay = new();
    private EnvironmentSessionProvider? _loaded = loaded;
    private EnvironmentSessionProvider? _symbols;
    private int _disposed;

    public IReadOnlyList<RDCoreDocument> Documents => image.Documents;

    public async ValueTask<IProgramMachine> CreateMachineAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var errorDetails = new ErrorDetailsRecorder();
        var provider = Interlocked.Exchange(ref _loaded, null) ?? await ComposeAsync(errorDetails, cancellationToken);
        return new ProgramMachine(provider, errorDetails, ownsSession: true);
    }

    public async ValueTask<ProgramJsonSchemas?> JsonSchemasAsync(string referencePrefix, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        IRuntimeSession session;
        await _composingSymbols.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            session = (_symbols ??= await ComposeAsync(new ErrorDetailsRecorder(), cancellationToken)).Session;
        }
        finally
        {
            _composingSymbols.Release();
        }

        return new ProgramJsonSchemas(
            (module, procedure) => ProgramMachine.ProcedureOf(session, new ProgramInvocation(module, procedure, NoArguments), out _, out _),
            type => session.Symbols.TryGetModule(type.Symbol.Uri, out var found) ? found as VBClassModuleSymbol : null,
            referencePrefix);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            if (Interlocked.Exchange(ref _loaded, null) is { } unused)
            {
                await unused.DisposeAsync();
            }

            // a call composing the symbols' session sees the program disposed once it has it, and this waits for it to have it.
            await _composingSymbols.WaitAsync();
            if (Interlocked.Exchange(ref _symbols, null) is { } symbols)
            {
                await symbols.DisposeAsync();
            }

            _composingSymbols.Release();
        }
    }

    // a session composed for the project and each definition defined in it again, in the order it was defined in the first, then its code swept as the
    // first's was. The definitions loaded once: one that does not load again is a defect of the image, not of the program. Once a machine's session has loaded
    // them all with nothing wrong with them, the next loads them to run, and neither checks nor sweeps them again (ModuleLoader.Checks): its code is the same.
    private async Task<EnvironmentSessionProvider> ComposeAsync(IErrorDetailsRecorder errorDetails, CancellationToken token)
    {
        var profile = image.ProfileUnder(services.Policy);
        var provider = new EnvironmentSessionProvider(
            profile, services.FileSystem, services.Loggers.CreateLogger<EnvironmentSessionProvider>(), services.Libraries, services.Outside,
            options: services.Options) { ComposedElsewhere = true, Pictures = image.Pictures };
        try
        {
            provider.Compose(image.Project, image.Root, image.Known, image.ReferencedProjects);
            await DefineSymbolsHandler.DefineAgainAsync(provider, profile, services.FileSystem, image.Definitions, errorDetails,
                services.Loggers.CreateLogger<DefineSymbolsHandler>(), _replay, token);
            await provider.Image.Semantics.WhenAllEvaluatedAsync(token);
            _replay.Checked();
            return provider;
        }
        catch
        {
            await provider.DisposeAsync(errorDetails);
            throw;
        }
    }
}
