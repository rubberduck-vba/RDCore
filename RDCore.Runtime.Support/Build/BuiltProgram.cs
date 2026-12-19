using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using RDCore.External.Interaction;
using RDCore.Runtime.Support.Host;
using RDCore.Runtime.Support.Host.Handlers;
using RDCore.Runtime.Compiled;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.External.Application;
using RDCore.Runtime.Semantics;
using RDCore.SDK.Client;
using RDCore.SDK.Extensibility;
using RDCore.SDK.Extensibility.Libraries;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Platform;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;
using System.IO.Abstractions;
using System.Reflection;

namespace RDCore.Runtime.Support.Build;

internal sealed record class BuiltEnvironment(
    bool Is64Bit, int Lcid, int AnsiCodePage, bool SupportsOptionCompareDatabase, OptionCompare DatabaseCompare, VBErlLineNumbering ErlLineNumbering,
    ExecutionPolicy? Policy, bool LegacyRegistrySettings, VBBuildConfiguration Configuration, bool ReleaseDropsDebugStatements,
    VBErlAfterErrClear ErlAfterErrClear, VBOperatingSystem OperatingSystem, string? Language = null, RegionalSettings? Regional = null,
    bool Win64OnlySetOnWindows = false)
{
    // Language: the identifier of the language the program was built in, which decides its libraries where it runs as where it was built. A program built
    // before it was recorded has none, and runs in RD-VBA, as it was built. Regional: the regional settings it was built with, which it writes and reads
    // numbers and dates by wherever it runs; a program that has none recorded uses en-US's, the default. Policy: the execution policy it was built with,
    // with what the switches that refuse library imports or automation said applied.
    public static BuiltEnvironment Of(RuntimeEnvironmentProfile environment) => new(
        environment.Is64Bit, environment.Lcid, environment.AnsiCodePage, environment.SupportsOptionCompareDatabase, environment.DatabaseCompare,
        environment.ErlLineNumbering, environment.ExecutionPolicy, environment.LegacyRegistrySettings, environment.Configuration,
        environment.ReleaseDropsDebugStatements, environment.ErlAfterErrClear, environment.OperatingSystem, environment.Language.Id, environment.Regional,
        environment.Win64OnlySetOnWindows);

    // what a program built before its policy was recorded says of library imports and automation, and nothing of the other categories. A program built
    // since says neither: its policy says it.
    public bool? AllowDllImports { get; init; }

    public bool? AllowAutomation { get; init; }

    // the policy the program was built with.
    [System.Text.Json.Serialization.JsonIgnore]
    public ExecutionPolicy BuildPolicy => (Policy ?? ExecutionPolicy.Default).Allowing(AllowDllImports ?? true, AllowAutomation ?? true);

    // the procedures of a built program run compiled, under the stricter of the policy it was built with and the policy where it runs: neither loosens the
    // other.
    public RuntimeEnvironmentProfile ProfileUnder(ExecutionPolicy deployment) => new(
        Is64Bit, Lcid, AnsiCodePage, SupportsOptionCompareDatabase, DatabaseCompare, ErlLineNumbering, LegacyRegistrySettings: LegacyRegistrySettings,
        ExecutionEngine: VBExecutionEngine.Compiled, Configuration: Configuration, ReleaseDropsDebugStatements: ReleaseDropsDebugStatements,
        ErlAfterErrClear: ErlAfterErrClear, OperatingSystem: OperatingSystem,
        SourceLanguage: SupportedLanguages.TryGet(Language, out var language) ? language : null, RegionalSettings: Regional,
        Win64OnlySetOnWindows: Win64OnlySetOnWindows, Policy: BuildPolicy.Stricter(deployment));
}

// a module of the project as the build read it: its name and its kind, which its source says and which the program cannot read where it runs. A file of
// several modules has one for each, in the order ModuleKinds.ModulesOf gives them: its own, then each block's (IsBlock), which may be a part of a module
// (IsPartial).
internal sealed record class BuiltModule(string RelativeUri, string Name, ModuleType Kind)
{
    public bool IsBlock { get; init; }

    public bool IsPartial { get; init; }

    // the modules of each file, by its path relative to the root, as a session is composed with them (EnvironmentSessionProvider.Compose).
    public static IReadOnlyDictionary<string, IReadOnlyList<DeclaredModule>> Known(IEnumerable<BuiltModule> modules) => modules
        .GroupBy(module => module.RelativeUri, StringComparer.Ordinal).ToDictionary(file => file.Key, IReadOnlyList<DeclaredModule> (file) =>
            [.. file.Select(module => new DeclaredModule(module.Name, module.Kind, module.IsBlock) { IsPartial = module.IsPartial })],
        StringComparer.Ordinal);
}

// the load of the workspace as the build made it (Definitions: in order, every module's types, then declarations, then code), replayed when the program
// runs, so that it runs with no parser and no resolver, and with no source: Modules are what the build read of each. Root is what the identities of its
// symbols are relative to. NativeDialogs: whether the settings asked for the machine's own dialogs when the program was built, which it shows where the
// machine has them (ProgramDialogs); an image that does not say shows RDForms' dialogs, or asks at the console for a console application.
internal sealed record class BuiltProgramImage(
    RDCoreProject Project, Uri Root, BuiltEnvironment Environment, string EntryModule, string EntryPoint, IReadOnlyList<DefineSymbolsParams> Definitions,
    IReadOnlyList<BuiltModule> Modules, bool NativeDialogs = false)
{
    public const string ResourceName = "RDCore.Program.json";

    // the projects of the workspace the project references, with which the session is composed as the build composed it: each one's code binds against its
    // own references (MS-VBAL §4.1). An image that does not say has none.
    public IReadOnlyList<ReferencedProject> ReferencedProjects { get; init; } = [];

    // the extensions whose folders the build copied into the program's Extensions folder, by their titles: the program loads their libraries from there,
    // as the platform loads them (ExtensionLibraries), and allows no other.
    public IReadOnlyList<string> Extensions { get; init; } = [];

    // the libraries the project references that those extensions provide, by their names: a program that finds one of them missing is refused.
    public IReadOnlyList<string> ExtensionLibraries { get; init; } = [];
}

// what Program.Main of a built program's assembly calls, with that assembly. Public: the built assembly can only call public members.
public static class BuiltProgram
{
    // the switch rdc run takes for the same: nobody answers a dialog, and the first one fails the run.
    private const string UnattendedSwitch = "--unattended";

    // the subfolder of the program's folder that holds the descriptions of the libraries its project references, named as the platform's is: the
    // program's session reads them there, and nowhere else.
    internal const string LibrariesFolder = PlatformEnvironment.SymbolsDirectory;

    // the assembly that hosts Visual Basic 6.0 forms in RDForms, and what only it references: the program's folder holds them when its project has such a form.
    // Named, and not read from its type, which would load it.
    internal const string FormsAssembly = "RDCore.External.Forms";

    public static int Run(Assembly program, string[] args)
    {
        ArgumentNullException.ThrowIfNull(program);

        // the process's main thread is served while the program runs on another, as rdc's is: on macOS, the RDForms windows of its external host run their
        // loop on it.
        return ProcessMainThread.Serve(() => EntryAsync(program, args));
    }

    private static async Task<int> EntryAsync(Assembly program, string[] args)
    {
        // a built program's root is its own folder, which holds what it runs with (its libraries' descriptions, its external host): it reads nothing of a
        // platform's, wherever one is installed, and its external host is told the same root.
        PlatformEnvironment.ApplyRoot(AppContext.BaseDirectory);

        // started by the program as its external host: it makes the calls the program makes to the outside world, and runs no program of its own.
        if (MachineExternalHost.IsThisProcess)
        {
            return await MachineExternalHost.RunThisProcessAsync(args);
        }

        if (ExecutableOf(program) is { } executable)
        {
            MachineExternal.Executable = executable;
        }

        try
        {
            return await RunAsync(program, args, global::System.Console.Out, global::System.Console.Error, CancellationToken.None);
        }
        finally
        {
            MachineExternal.Shutdown();
        }
    }

    // the program's executable beside its assembly, which is its external host too; none when the program was built without one (and is run with dotnet).
    private static string? ExecutableOf(Assembly program)
    {
        var executable = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? $"{program.GetName().Name}.exe" : program.GetName().Name!);
        return File.Exists(executable) ? executable : null;
    }

    // the name every instance of an executable opens, which exists while one of them runs: of its full path, without regard to case where the file system
    // has none. A mutex's name holds no separator after its namespace, so the path is hashed.
    internal static string InstanceName(string executable)
    {
        var path = OperatingSystem.IsWindows() ? Path.GetFullPath(executable).ToUpperInvariant() : Path.GetFullPath(executable);
        return $@"Local\RDCore.App.{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(path)))}";
    }

    // keys: the console's, unless a test types them; the dialogs are then drawn on output. libraries, extensions and settings (the path of the platform
    // settings file): the program's own folder's, unless a test runs the program from a folder that is not the process's.
    internal static async Task<int> RunAsync(Assembly program, string[] args, TextWriter output, TextWriter error, CancellationToken token, IConsoleKeys? keys = null,
        ILibrarySource? libraries = null, IReadOnlyList<LoadedExtensionLibrary>? extensions = null, string? settings = null)
    {
        try
        {
            return await RunImageAsync(program, args, output, error, token, keys, libraries, extensions, settings ?? PlatformEnvironment.Default.SettingsPath);
        }
        catch (InvalidDataException exception)
        {
            await error.WriteLineAsync(exception.Message);
            return ProgramRunner.Refused;
        }
    }

    // the image replayed, the assembly bound, and the entry point run on the runner rdc run runs a workspace with.
    private static async Task<int> RunImageAsync(Assembly program, string[] args, TextWriter output, TextWriter error, CancellationToken token, IConsoleKeys? keys,
        ILibrarySource? libraries, IReadOnlyList<LoadedExtensionLibrary>? extensions, string settings)
    {
        var image = ImageOf(program);
        // what is wrong with a rule of the folder's settings is written once, on error, since nothing logs it here; each issue says what the policy does
        // with it.
        var deployment = DeploymentPolicyIn(settings, out var issues);
        foreach (var issue in issues)
        {
            await error.WriteLineAsync(issue.ToString());
        }

        var profile = image.Environment.ProfileUnder(deployment);
        var errorDetails = new ErrorDetailsRecorder();

        var fileSystem = new FileSystem();
        return await WithExtensionLibrariesAsync(extensions, () => ExtensionLibrariesOf(image, fileSystem), async loaded =>
        {
            if (ProgramServices.NotGiven(image.ExtensionLibraries, loaded) is [var missing, ..])
            {
                throw new InvalidDataException($"{program.GetName().Name} calls the library '{missing}' of an extension, which its folder does not hold.");
            }

            // the program calls the libraries its policy trusts in its own process, which runs it alone. What it is told of them goes to its error stream,
            // apart from what it prints, which a script may read.
            var world = MachineExternal.InProcess(
                ProgramDialogs.DialogsOf(image.Project.Build, image.NativeDialogs, () => ConsoleDialogsOf(keys, output)) is { } dialogs
                    ? MachineExternal.World with { Interaction = dialogs }
                    : MachineExternal.World) with { Notices = error };
            using var provider = new EnvironmentSessionProvider(profile, fileSystem, NullLogger<EnvironmentSessionProvider>.Instance,
                libraries ?? new DirectoryLibrarySource(fileSystem, Path.Combine(AppContext.BaseDirectory, LibrariesFolder)),
                loaded.Count > 0 ? world with { ExtensionLibraries = loaded } : world);
            provider.Compose(image.Project, image.Root, BuiltModule.Known(image.Modules), image.ReferencedProjects);
            // App is the program's executable, or its assembly when it runs with dotnet; it is another instance when one of the same executable holds its
            // name.
            var executable = ExecutableOf(program) ?? Path.Combine(AppContext.BaseDirectory, program.GetName().Name!);
            using var instance = new Mutex(initiallyOwned: false, InstanceName(executable), out var first);
            SessionApplication.Of(provider.Session).Built(image.Project.Name, executable, prevInstance: !first);
            await DefineSymbolsHandler.DefineAgainAsync(provider, profile, fileSystem, image.Definitions, errorDetails,
                NullLogger<DefineSymbolsHandler>.Instance, replay: null, token);

            _ = ProgramAssembly.Bind(provider.Image, program);
            var build = new ProjectBuild { EntryPoint = $"{image.EntryModule}.{image.EntryPoint}" };
            if (ProgramRunner.EntryPointOf(provider.Session, [image.EntryModule], build, out var refusal) is not { } entryPoint)
            {
                throw new InvalidDataException(refusal);
            }

            // --unattended among the arguments says nobody answers the program's dialogs: the runtime honors it, and it stays the program's, in Command$ and
            // Main's arguments, as every other one does.
            var unattended = args.Contains(UnattendedSwitch, StringComparer.Ordinal);
            return await ProgramRunner.RunAsync(provider, entryPoint.Procedure, args, errorDetails, output, error, unattended, token);
        });
    }

    // the program runs with the libraries of the extensions in its folder, made for the run and disposed of once it is over, the session let go of first:
    // a factory may hold what outlives a call (a pool of connections). Libraries the caller gives are the caller's, and are not made.
    internal static async Task<int> WithExtensionLibrariesAsync(IReadOnlyList<LoadedExtensionLibrary>? given, Func<ExtensionLibraries?> make,
        Func<IReadOnlyList<LoadedExtensionLibrary>, Task<int>> run)
    {
        if (given is not null)
        {
            return await run(given);
        }

        await using var made = make();
        return await run(made?.Factories ?? []);
    }

    // the dialogs of the program asked at the console, as rdc run and the shell ask them. A terminal that is not redirected, and whose TERM names a terminal
    // other than "dumb", understands ANSI escape sequences.
    private static ConsoleUserInteraction ConsoleDialogsOf(IConsoleKeys? keys, TextWriter output)
        => keys is not null ? new ConsoleUserInteraction(keys, output)
            : ConsoleUserInteraction.OfTheConsole(new SystemConsoleKeys(),
                ansi: !global::System.Console.IsOutputRedirected && Environment.GetEnvironmentVariable("TERM") is { Length: > 0 } and not "dumb");

    // the libraries of the extensions the build copied into the program's folder, which is its platform root: discovered, checked and loaded as the
    // platform does its own (ExtensionsClient, ExtensionLibraries), with only the extensions the image names allowed.
    private static ExtensionLibraries? ExtensionLibrariesOf(BuiltProgramImage image, IFileSystem fileSystem)
    {
        if (image.Extensions.Count == 0)
        {
            return null;
        }

        var settings = new SdkAppOptions();
        settings.Platform.Extensions.Allowed = [.. image.Extensions];
        var options = Microsoft.Extensions.Options.Options.Create(settings);
        var environment = PlatformEnvironment.Default;
        var discovery = new ExtensionsClient(
            options, new ExtensionManifestValidationService(options, fileSystem, environment), fileSystem, environment, NullLogger<ExtensionsClient>.Instance);
        return new ExtensionLibraries(discovery, options, environment, fileSystem, NullLogger<ExtensionLibraries>.Instance);
    }

    // the execution policy where the program runs: the platform settings file of its folder, which is its platform root, read as the platform reads its own
    // (only that file sets the policy); a pass-through policy where the folder has none. issues: what is wrong with its rules.
    private static ExecutionPolicy DeploymentPolicyIn(string settings, out IReadOnlyList<ExecutionPolicyIssue> issues)
    {
        var bound = new SdkAppOptions();
        new ConfigurationBuilder().AddPlatformSettings(settings, SettingsSchema.Platform).Build()
            .GetSection(SettingsSchema.Root).Bind(bound);
        return bound.Environment.ExecutionPolicy.ToPolicy(out issues);
    }

    internal static BuiltProgramImage ImageOf(Assembly program)
    {
        using var stream = program.GetManifestResourceStream(BuiltProgramImage.ResourceName)
            ?? throw new InvalidDataException($"{program.GetName().Name} is no program rdc built: it has no {BuiltProgramImage.ResourceName}");
        using var reader = new StreamReader(stream);
        return PlatformJson.Deserialize<BuiltProgramImage>(reader.ReadToEnd());
    }
}
