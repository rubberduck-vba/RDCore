using RDCore.External.Interaction;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Client;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using RDCore.CLI.App.Commands;
using RDCore.CLI.App.Configuration;
using RDCore.CLI.App.Console;
using RDCore.CLI.App.Install;
using RDCore.CLI.App.Mcp;
using RDCore.CLI.App.Repl;
using RDCore.CLI.App.Repl.Commands;
using RDCore.CLI.App.VerboseMessages;
using RDCore.Runtime.Support.Host.Handlers;
using RDCore.Runtime.Support.Host;
using RDCore.CLI.Host;
using RDCore.CLI.Host.Handlers;
using RDCore.CLI.Themes;
using RDCore.External;
using RDCore.External.Client;
using RDCore.External.Forms.RDForms;
using RDCore.Runtime.Semantics;
using RDCore.SDK;
using RDCore.SDK.Client;
using RDCore.SDK.Client.Connection;
using RDCore.CLI.ConsoleIO;
using RDCore.SDK.Formatting;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Platform;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Server;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Server.Services;
using RDCore.SDK.Runtime;
using RDCore.SDK.Server.Services.States;
using RDCore.SDK.Workspace;
using System.Globalization;
using System.IO.Abstractions;
using System.Runtime.CompilerServices;
using RDCore.SDK.Platform.Components;
using RDCore.Symbols;

// expose internals to RDCore.Tests, RDCore.Benchmarks and the LSP handler container's dynamic proxies:
[assembly: InternalsVisibleTo("RDCore.Tests")]
[assembly: InternalsVisibleTo("RDCore.Benchmarks")]
[assembly: InternalsVisibleTo("DynamicProxyGenAssembly2")]

// platform capabilities provided by rdc.exe in environment-host mode:
[assembly: ProvidesCorePlatformClientCapability<DefineSymbols>]
// it composes its session from the project file, and does so again when the project file changes:
[assembly: ProvidesCorePlatformClientCapability<ProjectReload>]
// and it analyzes the other projects of the workspace, each in a session of its own that runs nothing:
[assembly: ProvidesCorePlatformClientCapability<ProjectAnalysis>]
// the environment host owns the runtime session, so it answers for its state:
[assembly: ProvidesCorePlatformClientCapability<SessionStatus>]
[assembly: ProvidesCorePlatformClientCapability<SessionExecute>]
[assembly: ProvidesCorePlatformClientCapability<SessionDiscard>]
// it can run a program so that it waits at a Stop, and it is the one that resumes, steps or ends it:
[assembly: ProvidesCorePlatformClientCapability<ProgramDebugging>]
[assembly: ProvidesCorePlatformClientCapability<SessionMemoryAccess>]
// and it runs the semantic analysis pass over the code it holds, so it answers for what the pass found:
[assembly: ProvidesCorePlatformClientCapability<SemanticAnalysis>]
// native command-mode verbs provided by rdc.exe:
[assembly: ProvidesCorePlatformClientCapability<CliCommand>]

namespace RDCore.CLI;

public class Program
{
    // the process's main thread is served while rdc runs on another: on macOS, the RDForms windows of an external host run their loop on it.
    public static int Main(string[] args) => ProcessMainThread.Serve(() => MainAsync(args));

    private static async Task<int> MainAsync(string[] args)
    {
        RDCore.SDK.Logging.StartupTimeline.Mark("main");
        // in every mode, a form ported to RDForms declares what its .xaml does, as RDForms reads it: the bench and rdc build read its .rdform's form so.
        RDCore.SDK.Workspace.Forms.FormDesigner.Register(RDCore.Forms.Xaml.FormXamlDocumentReader.Instance);
        var mode = Environment.GetEnvironmentVariable(RDCoreServerProcess.ModeEnvironmentVariable);
        // rdc sits at the root of its platform, beside rdcore.json: its root is its own folder, the one --platform-root names, or, as a server of another
        // process, the one that process gives it, and every process it starts is told it. A folder that holds no rdcore.json is not a platform's, and
        // nothing else is tried. Once applied, the argument is removed before the verb is parsed.
        try
        {
            PlatformEnvironment.ApplyOwnFolderAsRoot(args);
            args = SdkCommandLine.WithoutPlatformRoot(args);
        }
        catch (NotAPlatformRootException notARoot)
        {
            await Console.Error.WriteLineAsync(notARoot.Message);
            return -1;
        }

        // in every mode, the version of the platform rdc runs from is held until it exits: a deployment into the shared root does not remove it.
        using var lease = PlatformTree.Hold(PlatformEnvironment.Default.Root);
        try
        {
            // RDCORE_MODE=external (set by the environment host when it launches rdc.exe): run as its external host,
            // the process that makes the calls a program makes to the outside world.
            if (string.Equals(mode, RDCoreServerProcess.ExternalMode, StringComparison.OrdinalIgnoreCase))
            {
                return await new MachineExternalHost("RDCore.ExternalHost.log").RunMainAsync(args);
            }

            // RDCORE_MODE=designer (set by the language server when it launches rdc.exe): run as the process that draws forms for a designer, whose standard
            // output is its answers, and nothing else's.
            if (string.Equals(mode, FormDrawingServer.Mode, StringComparison.OrdinalIgnoreCase))
            {
                if (args is [{ Length: > 0 } culture, ..])
                {
                    CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
                }

                var answers = Console.OpenStandardOutput();
                Console.SetOut(Console.Error);
                FormDrawingServer.Run(Console.OpenStandardInput(), answers);
                return 0;
            }

            // RDCORE_MODE=host (set by the language server when it launches rdc.exe): run as the RD-VBA
            // environment host, an LSP server. Otherwise rdc.exe is an LSP client (a workspace URI is required).
            if (string.Equals(mode, RDCoreServerProcess.HostMode, StringComparison.OrdinalIgnoreCase))
            {
                return await new RDCoreConsoleEnvironmentHost().RunMainAsync(args);
            }

            // a leading non-option token is a command verb (e.g. rdc.exe describe-ext …): command mode,
            // which needs neither a workspace nor an LSP connection.
            if (args is [{ Length: > 0 } verb, ..] && !verb.StartsWith('-'))
            {
                // rdc mcp brings the platform up as a client, and its standard output is the MCP session's from before anything is written.
                if (string.Equals(verb, CommandNames.McpCommand, StringComparison.OrdinalIgnoreCase))
                {
                    McpStandardStreams.Claim();
                }

                using var commandHost = new RDCoreConsoleCommandHost();
                try
                {
                    return await commandHost.RunAsync(args);
                }
                finally
                {
                    // a command that ran a program started the machine's external host when the program first reached the outside world: it stops with the
                    // command, as a built program's does, so that it does not hold the console rdc gave it until its next check finds rdc gone.
                    MachineExternal.Shutdown();
                }
            }

            // rdc.exe with no arguments: the interactive shell. It is an LSP client like any other,
            // so it needs a workspace to attach to - it scaffolds a private, scratch one of its own.
            // So does one given only --unattended: a shell that a CI job pipes a program into.
            ReplWorkspace? scratchWorkspace = null;
            if (args.Length == 0 || args is ["--unattended"])
            {
                Console.WriteLine("Initializing...");
                var fileSystem = new FileSystem();
                scratchWorkspace = await ReplWorkspace.CreateAsync(fileSystem, new ProjectFileWriter(fileSystem));
                args = [.. args, "--workspace", scratchWorkspace.Root];
            }

            using var clientHost = new RDCoreConsoleClientHost(scratchWorkspace);
            return await clientHost.RunAsync(args);
        }
        catch (Exception exception)
        {
            // the environment host and the external host are servers, whose standard output is no one's to read (AppHost.WritesToConsole), and the one that
            // draws forms writes its answers there.
            var server = string.Equals(mode, FormDrawingServer.Mode, StringComparison.OrdinalIgnoreCase)
                || string.Equals(mode, RDCoreServerProcess.ExternalMode, StringComparison.OrdinalIgnoreCase)
                || string.Equals(mode, RDCoreServerProcess.HostMode, StringComparison.OrdinalIgnoreCase);
            await (server ? Console.Error : Console.Out).WriteLineAsync(exception.ToString());
            return -1;
        }
    }
}

/// <summary>
/// <c>rdc.exe</c> in client mode: brings the platform up against a workspace, then drops into the
/// interactive RD-VBA shell (see <see cref="ReplShell"/>).
/// </summary>
/// <param name="scratchWorkspace">
/// The private workspace the shell scaffolded for itself when it was given none, which this host then
/// owns and deletes; <c>null</c> when the shell attached to a real workspace.
/// </param>
internal class RDCoreConsoleClientHost(ReplWorkspace? scratchWorkspace = null) : RDCoreLanguageClientHost<RDCoreConsoleClientApp>()
{
    protected override IEnumerable<(string, string?)> ConfigureOverrides(string[] initialArgs, SdkAppCommandLineArgs baseArgs)
        => [
            ("CLI:UnsafeDevMode", baseArgs.UnsafeDevMode.ToString()),
            // an interactive shell is written in the platform's BASIC, and the language is what decides the rest: a variable that a line
            // assigns is the one the next line reads, the standard library is RDC rather than VBA, and a bare Print is a statement. The
            // servers are told, when they are started and in the initializationOptions of the initialize request.
            ("Configuration:Workspace:Language", SupportedLanguages.BASIC.Id),
            // a shell given --unattended answers no dialog; one that is not keeps what its settings say.
            .. baseArgs.Unattended is true ? [($"{SettingsSchema.Root}:{AppOptions.Section}:{nameof(AppOptions.Unattended)}", (string?)bool.TrueString)]
                : Array.Empty<(string, string?)>(),
        ];

    protected override SettingsSchema Settings => SettingsSchema.Platform.Combine(AppOptions.Schema);

    protected override RDCore.SDK.Runtime.Libraries.ILibrarySource LibrarySource(IServiceProvider provider, RDCore.SDK.Runtime.Libraries.ILibrarySource symbols)
        => PlatformLibraries.With(symbols);

    protected override void ConfigureAdditionalExternalServices(IServiceCollection services, IConfiguration configuration)
    {
        services
            .AddConsoleCommon(configuration)
            // the details of a run-time error, as the console words them.
            .Configure<VerboseMessageOptions>(configuration.GetSection($"{SettingsSchema.Root}:{AppOptions.Section}:{nameof(AppOptions.VerboseMessages)}"))
            .AddSingleton<VerboseMessageFormatter>()
            .AddSingleton<ReplSplash>()
            // the interactive shell and everything it acts on:
            // the program's statements are stored indented by the settings as they are, and indented again when they change. A shell that was given a workspace
            // (no scratch one of its own) runs its lines in that workspace's project, and has no numbered program.
            .AddSingleton(provider => ReplIndentation.Program(
                provider.GetRequiredService<IOptions<SdkAppOptions>>(), provider.GetService<ILiveSettings>(), provider.GetService<ILogger<ReplProgram>>(),
                attachedToWorkspace: scratchWorkspace is null))
            .AddSingleton<ReplDocument>()
            .AddSingleton<IReplConsole, ReplConsole>()
            // the dialogs a program opens are asked at the shell's console.
            .AddSingleton<IConsoleKeys, SystemConsoleKeys>()
            .AddSingleton(provider => ConsoleUserInteraction.OfTheConsole(
                provider.GetRequiredService<IConsoleKeys>(),
                ansi: provider.GetRequiredService<Spectre.Console.IAnsiConsole>().Profile.Capabilities.Ansi))
            // and the questions the language server asks, when the console is the shell's to ask them at: the shell's messages wait while one is asked.
            .AddSingleton(provider => new ReplServerQuestions(provider.GetRequiredService<IConsoleKeys>(), provider.GetService<PromptAwareMessageWriter>()))
            .AddSingleton<IReplPlatformClient>(provider => new ReplPlatformClient(provider.GetRequiredService<RDCoreConsoleClientApp>()))
            .AddSingleton<IReplCommand, HelpReplCommand>()
            .AddSingleton<IReplCommand, ShowSplashReplCommand>()
            .AddSingleton<IReplCommand, ListReplCommand>()
            .AddSingleton<IReplCommand, FoldReplCommand>()
            .AddSingleton<IReplCommand, InlaysReplCommand>()
            .AddSingleton<IReplCommand, BreakReplCommand>()
            .AddSingleton<IReplCommand, ContReplCommand>()
            .AddSingleton<IReplCommand, StepReplCommand>()
            .AddSingleton<IReplCommand, EditsReplCommand>()
            .AddSingleton<IReplCommand, StackReplCommand>()
            .AddSingleton<IReplCommand, VarsReplCommand>()
            .AddSingleton<IReplCommand, FrameReplCommand>()
            .AddSingleton<IReplCommand, RunReplCommand>()
            .AddSingleton<IReplCommand, AnalyzeReplCommand>()
            .AddSingleton<IReplCommand, DuckyReplCommand>()
            .AddSingleton<IReplCommand, PeekReplCommand>()
            .AddSingleton<IReplCommand, PokeReplCommand>()
            .AddSingleton<IReplCommand, NewReplCommand>()
            .AddSingleton<IReplCommand, LoadReplCommand>()
            .AddSingleton<IReplCommand, SaveReplCommand>()
            .AddSingleton<IReplCommand, ExitReplCommand>()
            .AddSingleton<IReplCommand, ShowMemoryReplCommand>()
            .AddSingleton<IReplCommand, ThemeReplCommand>()
            .AddSingleton<IReplCommand, ClearReplCommand>()
            // the shell is the client of a running platform: a live setting takes effect as it is set.
            .AddSingleton(provider => new ConfigCommand(provider.GetRequiredService<IPlatformSettings>(), appliesLive: true, provider.GetRequiredService<RubberduckIndenterSettingsReader>()))
            .AddSingleton<IReplCommand, ConfigReplCommand>()
            .AddSingleton<IReplCommandDispatcher, ReplCommandDispatcher>()
            // a handler of an event that stops while no program runs breaks at the shell's prompt.
            .AddSingleton<ReplSessionStops>()
            .AddSingleton<ReplShell>()
            // the shell owns the break keys - Ctrl+C is BREAK, not quit - so the default console
            // lifetime must not be listening for them too. EXIT is how a session ends.
            .AddSingleton<IHostLifetime, ReplHostLifetime>();

        if (scratchWorkspace is not null)
        {
            // where the program is a document while it is no file's.
            services.AddSingleton(scratchWorkspace);
        }

        // the prompt is a line editor, with completion lists that drop down under it, where it is typed at a console that can draw them; a script piped to the
        // shell, or a console that cannot, reads its lines as they come.
        if (!System.Console.IsInputRedirected && !System.Console.IsOutputRedirected && Spectre.Console.AnsiConsole.Console.Profile.Capabilities.Ansi)
        {
            services
                .AddSingleton<ReplCompletion>()
                .AddSingleton(provider => new ReplBlocks(provider.GetRequiredService<ReplProgram>()))
                .AddSingleton(provider =>
                {
                    var blocks = provider.GetRequiredService<ReplBlocks>();
                    var ghostText = new ReplGhostText(provider.GetRequiredService<ReplProgram>());
                    var questions = provider.GetRequiredService<ReplServerQuestions>();
                    var editor = new ConsolePromptEditor(
                        provider.GetRequiredService<IConsoleKeys>(),
                        System.Console.Out,
                        () => System.Console.WindowWidth,
                        provider.GetRequiredService<ReplCompletion>().CompleteAsync,
                        ConsoleBorder.For(System.Console.Out) == ConsoleBorder.Ascii ? ConsoleBorder.Ascii : ConsoleBorder.Single)
                    {
                        // a numbered line typed at the prompt is offered the line of the program it numbers, in ghost text; a new one in a block that has a
                        // body, the block's closer, which Tab takes and enters.
                        Ghost = typed => ghostText.For(typed) ?? blocks.GhostFor(typed),
                        EntersWithGhost = blocks.Closes,
                        // the closers the open blocks need, numbered on from the line, under it.
                        GhostRows = blocks.RowsFor,
                        // what the call being typed takes is shown under the line, as it is typed.
                        Signature = provider.GetRequiredService<ReplCompletion>().SignatureHelpAsync,
                        // the options of a command's argument are listed as the space after the command is typed, before the first letter of one is.
                        ListAfterSpace = provider.GetRequiredService<ReplCompletion>().ListsAfterSpace,
                        // a question the language server asks is asked at once while nothing is typed, and waits for the line to be entered otherwise.
                        InterjectionWaiting = () => questions.Waiting,
                        AskInterjections = questions.AskWaiting,
                    };

                    // from now on, the shell's messages are written above the line being edited, not over it.
                    provider.GetRequiredService<PromptAwareMessageWriter>().Editor = editor;
                    return editor;
                })
                // the progress of the work the language server reports, drawn under the prompt's line, or where a command's output is about to be written.
                .AddSingleton(provider => new ReplProgressDisplay(
                    provider.GetRequiredService<RDCoreConsoleClientApp>().WorkProgress,
                    System.Console.Out,
                    () => System.Console.WindowWidth,
                    provider.GetRequiredService<ConsolePromptEditor>(),
                    unicode: ConsoleBorder.For(System.Console.Out) != ConsoleBorder.Ascii,
                    messages: provider.GetRequiredService<PromptAwareMessageWriter>()))
                // the shell's messages, its log's included, through a writer the editor attaches itself to as it is made.
                .AddSingleton<SpectreConsoleMessageWriter>()
                .AddSingleton(provider => new PromptAwareMessageWriter(provider.GetRequiredService<SpectreConsoleMessageWriter>()))
                .AddSingleton<IConsoleMessageWriter>(provider => provider.GetRequiredService<PromptAwareMessageWriter>());
        }
    }

    // client mode renders its logs through the same Spectre-backed writer; framework lifetime
    // chatter is quieted, but RDCore platform bring-up stays visible at the configured trace level.
    protected override void ConfigureExternalLogging(IServiceCollection services, ILoggingBuilder builder, IConfiguration configuration)
    {
        builder.AddConsoleLogging(services);
        // the CLI host's own bootstrap narration ("application resolved", "host started") is noise
        // for an interactive shell.
        builder.AddFilter("RDCore.CLI", LogLevel.Warning);
        // so is the connection state machine narrating its own bring-up: an interactive shell shows a
        // banner when the platform is up, not a running commentary on how it got there. A warning or
        // an error still surfaces, and the language server keeps the full trace in its own log file.
        builder.AddFilter("RDCore.SDK.Client", LogLevel.Warning);
        base.ConfigureExternalLogging(services, builder, configuration);
    }

    protected override async Task BeforeAppStartAsync(IServiceProvider provider)
    {
        // the C64-style deep-blue shell frame, in the theme's own 24-bit colours. Restored on the way
        // out — including on Ctrl+C, which never reaches the host's own teardown.
        var frame = provider.GetRequiredService<IConsoleShellFrame>();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => frame.Restore();

        var themes = provider.GetRequiredService<IAppThemeService>();
        await themes.InitializeAsync(CancellationToken.None);
        frame.Apply(themes.Theme.ShellBackground, themes.Theme.ShellForeground);
    }

    // the shell's own splash, with its title art and in the theme's colours, in place of the platform's plain one: the one splash the shell starts with.
    protected override void ShowSplash(IServiceProvider provider, IReadOnlyList<string> args)
        => provider.GetRequiredService<ReplSplash>().Write(provider.GetRequiredService<IReplConsole>());

    // the interactive shell is the session: the base parks until a Ctrl+C, and its log line tells the user to press it, which is what Ctrl+C no longer
    // does here.
    protected override async Task RunSessionAsync(IServiceProvider provider, CancellationToken stopping)
    {
        try
        {
            await provider.GetRequiredService<ReplShell>().RunAsync(stopping);
        }
        finally
        {
            provider.GetRequiredService<IConsoleShellFrame>().Restore();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            scratchWorkspace?.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal class RDCoreConsoleClientApp(
    IOptions<SdkAppOptions> options,
    IChildConnectionFactory connectionFactory,
    ConsoleUserInteraction interaction,
    IReplConsole console,
    RubberduckIndenterSettingsReader rubberduck,
    IPlatformSettings settings,
    ILiveSettings liveSettings,
    IOptions<AppOptions> appOptions,
    ReplServerQuestions questions,
    ReplSessionStops sessionStops,
    ILogger<RDCoreConsoleClientApp> logger)
    : RDCoreClientApp(options, connectionFactory, logger)
{
    // the shell shows the progress of the work the language server does, where its console can draw it.
    protected override bool SupportsWorkDoneProgress => !System.Console.IsOutputRedirected;

    // the shell answers what the language server asks as it starts, at its console, where somebody is there to: not at one whose input is a script, which
    // would answer that nobody does, with an error the language client holds until the server has answered initialize.
    protected override bool AnswersDuringInitialize => !appOptions.Value.Unattended && questions.AreAnswered;

    // what rdc.exe asks the language server to serve beyond LSP. The language server records these
    // and refuses a request family the client never advertised, so the negotiation is real in both
    // directions: PlatformInfo tells us back what it actually provides.
    protected override CorePlatformClientCapabilities GetExpectedCapabilities() => new()
    {
        LanguageServer = new LanguageServerCapabilities
        {
            SessionStatus = new SessionStatus(true),
            SessionExecute = new SessionExecute(true),
            SessionDiscard = new SessionDiscard(true),
            ProgramDebugging = new ProgramDebugging(true),
            SessionAnalyze = new SessionAnalyze(true),
            // the line at the prompt is completed as it is typed.
            SessionCompletion = new SessionCompletion(true),
            // and what the call being typed at it takes is shown under it.
            SessionSignatureHelp = new SessionSignatureHelp(true),
            // the code it lists - the condition of a breakpoint - is highlighted the way the language server tells the tokens of it.
            SessionSemanticTokens = new SessionSemanticTokens(true),
            SessionMemoryAccess = new SessionMemoryAccess(true),
            // the shell answers the dialogs a program opens, at its console - unless it runs unattended (--unattended), and nobody is there to.
            SessionInteraction = new SessionInteraction(!appOptions.Value.Unattended),
            // and breaks where a handler of an event of a form stops while no program runs, as VB6 breaks in it - unless nobody is there to look.
            SessionStops = new SessionStops(!appOptions.Value.Unattended),
            Unattended = new Unattended(appOptions.Value.Unattended),
            // the shell reads the indenter settings its user had in Rubberduck (on Windows), and takes the ones the language server maps as its own.
            RubberduckIndenterSettings = new RubberduckIndenterSettings(true),
            // the shell adds an item to a list of its user's settings, or removes one, when the language server asks: a diagnostic disabled with a code action.
            ListSettingValue = new ListSettingValue(true),
        },
    };

    // the handlers of the dialogs are built by the language client's own container; what they answer with is the shell's, in the outer one.
    protected override void ConfigureServices(IServiceCollection services)
        => services
            .AddSingleton(interaction)
            .AddSingleton(console)
            .AddSingleton(rubberduck)
            .AddSingleton(settings)
            .AddSingleton(liveSettings)
            .AddSingleton(new ReplUnattended(appOptions.Value.Unattended))
            .AddSingleton(questions)
            .AddSingleton(sessionStops)
            .AddSingleton(new LiveSettingsNotifier(NotifyLiveSettingsChangedAsync));

    protected override void ConfigureHandlers(IRDCoreLSPHandlerConfigurationBuilder builder)
        => builder
            .WithHandler<ReplMessageBoxHandler>()
            .WithHandler<ReplShowMessageRequestHandler>()
            .WithHandler<ReplShowMessageHandler>()
            .WithHandler<ReplInputBoxHandler>()
            .WithHandler<ReplSessionStoppedHandler>()
            .WithHandler<RubberduckIndenterSettingsHandler>()
            .WithHandler<RubberduckIndenterSettingsApplyHandler>()
            .WithHandler<ListSettingValueHandler>();

    // initialize is answered: what the language server asks from now on waits until the shell is up, and has said READY, to be asked at its console.
    protected override async Task OnLanguageClientInitializedAsync(ILanguageClient client, InitializeParams request, InitializeResult response, CancellationToken cancellationToken)
    {
        questions.Hold();
        await base.OnLanguageClientInitializedAsync(client, request, response, cancellationToken);
    }
}

/// <summary>
/// <c>rdc.exe &lt;verb&gt; …</c>: command mode. No workspace, no LSP connection — resolves the verb
/// against the native + extension command providers and runs it.
/// </summary>
internal class RDCoreConsoleCommandHost : AppHost<RDCoreConsoleCommandApp>
{
    public override int ExitCode => HostServices?.GetService<RDCoreConsoleCommandApp>()?.ExitCode ?? 0;

    // configuration comes from appsettings.json (added by AppHost.RunAsync); per-command switches
    // such as --unsafe-dev-mode are parsed by the command itself, so there is nothing to bind here.
    protected override void Configure(IConfigurationBuilder configuration, IServiceCollection services, string[] args)
    {
    }

    // `rdc.exe <verb> <the verb's own options>` is not the platform's command line: --description and --overwrite are
    // options of describe-ext, which the platform's parser has never heard of and would reject as mistakes before the
    // verb ran. The verb parses - and answers for - its own.
    public override bool TryAnswerCommandLine(string[] args, out int exitCode)
    {
        exitCode = 0;
        return false;
    }

    protected override async Task BeforeAppStartAsync(IServiceProvider provider)
        => await provider.GetRequiredService<IAppThemeService>().InitializeAsync(CancellationToken.None);

    // rdc splash writes the splash as its output, whether or not that output is a console: the platform's at the start would be the same splash twice.
    protected override void ShowSplash(IServiceProvider provider, IReadOnlyList<string> args)
    {
        if (args is [var verb, ..] && (string.Equals(verb, CommandNames.SplashCommand.Name, StringComparison.OrdinalIgnoreCase)
            || string.Equals(verb, CommandNames.SplashCommand.Alias, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        base.ShowSplash(provider, args);
    }

    protected override SettingsSchema Settings => SettingsSchema.Platform.Combine(AppOptions.Schema);

    protected override RDCore.SDK.Runtime.Libraries.ILibrarySource LibrarySource(IServiceProvider provider, RDCore.SDK.Runtime.Libraries.ILibrarySource symbols)
        => PlatformLibraries.With(symbols);

    protected override void ConfigureAdditionalExternalServices(IServiceCollection services, IConfiguration configuration)
    {
        services
            .AddConsoleCommon(configuration)
            // native verbs first: NativeCliCommandProvider is enumerated before the extension one, so
            // a native verb wins a name collision.
            .AddSingleton<ICliCommand, DescribeExtensionCommand>()
            .AddSingleton<ICliCommand, NewWorkspaceCommand>()
            .AddSingleton<ICliCommand, ImportProjectCommand>()
            .AddSingleton<ICliCommand, PortCommand>()
            .AddSingleton<ICliCommand, ExportLibraryCommand>()
            .AddSingleton<ICliCommand, BenchCommand>()
            .AddSingleton<ICliCommand, BenchMsVbaCommand>()
            .AddSingleton<ICliCommand, CompilationCommand>()
            .AddSingleton<ICliCommand, BuildCommand>()
            .AddSingleton<ICliCommand, ComposeCommand>()
            .AddSingleton<ICliCommand, RunCommand>()
            .AddSingleton<ICliCommand, McpCommand>()
            .AddSingleton<ICliCommand, InstallCommand>()
            .AddSingleton<ICliCommand, UninstallCommand>()
            .AddSingleton<ICliCommand, ExtensionsCommand>()
            .AddSingleton<IExtensionPublisher, DotnetExtensionPublisher>()
            .AddSingleton<ICliCommand, PublishExtensionCommand>()
            .AddSingleton<ICliCommand, LoginCommand>()
            .AddSingleton<ICliCommand, LogoutCommand>()
            .AddSingleton<ICliCommand, SplashCommand>()
            .AddSingleton<ConfigCommand>()
            .AddSingleton<ICliCommand, ConfigCliCommand>()
            // rdc bench runs a workspace in-process, as the environment host runs one: it records the details of its errors as the host does.
            .AddSingleton<IErrorDetailsRecorder, ErrorDetailsRecorder>()
            .AddSingleton<RDCore.CLI.App.Bench.BenchRunner>()
            .AddSingleton<ICliCommandProvider, NativeCliCommandProvider>()
            .AddSingleton<ICliCommandProvider, ExtensionCliCommandProvider>()
            .AddSingleton<CliCommandDispatcher>();
    }

    // route ILogger<T> in command mode through the same Spectre-backed console writer, so CLI code
    // and framework logs share one rendering. Framework categories are held down to warnings.
    protected override void ConfigureExternalLogging(IServiceCollection services, ILoggingBuilder builder, IConfiguration configuration)
    {
        builder.AddConsoleLogging(services);
        // a CLI verb shouldn't narrate hosting/discovery chatter — CLI code writes user-facing output
        // through IConsoleMessageWriter directly; only surface warnings and errors from ILogger.
        builder.AddFilter("RDCore", LogLevel.Warning);
        // extension discovery narrates itself ("no manifest…", "…is valid") — not for a CLI verb.
        builder.AddFilter("RDCore.SDK.Extensibility", LogLevel.Error);
        base.ConfigureExternalLogging(services, builder, configuration);
    }
}

internal sealed class RDCoreConsoleCommandApp(
    CliCommandDispatcher dispatcher,
    ILogger<RDCoreConsoleCommandApp> logger) : IRDCoreApp
{
    public CoreServerComponent PlatformComponent => CoreServerComponent.ClientApp;

    /// <summary>The dispatched command's exit code, surfaced by the host once <see cref="RunAsync"/> returns.</summary>
    public int ExitCode { get; private set; }

    public async Task RunAsync(IServiceProvider provider, string[] args)
    {
        var verb = args[0];
        var verbArgs = args.Skip(1).ToArray();
        ExitCode = await dispatcher.DispatchAsync(verb, verbArgs, CancellationToken.None);
    }

    public void LogIfEnabled(LogLevel logLevel, string message)
    {
        if (logger.IsEnabled(logLevel))
        {
            logger.Log(logLevel, "{message}", message);
        }
    }

    public void Dispose() { }
}

// what the shell's host and command mode's host both are: rdc's settings, its theme, and the console its messages and its logs are written to.
internal static class ConsoleHostServices
{
    public static IServiceCollection AddConsoleCommon(this IServiceCollection services, IConfiguration configuration)
        => services
            .Configure<AppOptions>(configuration.GetSection($"{SettingsSchema.Root}:{AppOptions.Section}"))
            .AddSingleton<IAppThemeService, AppThemeService>()
            .AddSingleton<AppThemeLoaderService>()
            .AddSingleton<IConsoleShellFrame, ConsoleShellFrame>()
            .AddSingleton(Spectre.Console.AnsiConsole.Console)
            .AddSingleton<IConsoleMessageWriter, SpectreConsoleMessageWriter>()
            .AddSingleton<IPlatformSettings, PlatformSettings>()
            .AddSingleton(_ => RubberduckIndenterSettingsReader.ForThisMachine());

    // the logs are written as the messages are, in place of the host builder's own console provider; the framework's, its warnings and errors only.
    public static void AddConsoleLogging(this ILoggingBuilder builder, IServiceCollection services)
    {
        builder.ClearProviders();
        services.AddSingleton<ILoggerProvider, RDCoreConsoleLoggerProvider>();
        builder.AddFilter("Microsoft", LogLevel.Warning);
    }
}

/// <summary>
/// <c>rdc.exe --host</c>: the RD-VBA runtime environment host, an LSP server owned and launched by the language server.
/// </summary>
internal class RDCoreConsoleEnvironmentHost : RDCorePlatformServerHost<RDCoreConsoleEnvironmentHostApp>
{
    protected override RDCore.SDK.Runtime.Libraries.ILibrarySource LibrarySource(IServiceProvider provider, RDCore.SDK.Runtime.Libraries.ILibrarySource symbols)
        => PlatformLibraries.With(symbols);

    protected override void ConfigureAdditionalExternalServices(IServiceCollection services, IConfiguration configuration)
    {
        base.ConfigureAdditionalExternalServices(services, configuration);

        // the runtime session this host owns for the workspace it was launched against; composed on
        // the LSP initialize handshake, then populated as the language server sends symbol descriptors.
        services
            .AddSingleton<IErrorDetailsRecorder, ErrorDetailsRecorder>()
            // the program's calls to the outside world are made by an external host of this one, which is rdc.exe again, in external mode:
            // whatever the outside world does to that process, this one - and the session it owns - is still there.
            .AddSingleton(provider => new ExternalHost(
                () => new ExternalHostProcess(provider.GetRequiredService<IChildConnectionFactory>().Create(), ExternalHost.DefaultExecutable),
                provider.GetRequiredService<ILogger<ExternalHost>>()))
            // the machine's outside world, through it. Whether the client answers the dialogs instead is the session's to say (EnvironmentSessionProvider).
            .AddSingleton(provider => MachineExternal.Through(provider.GetRequiredService<ExternalHost>()) with
            {
                // the libraries the platform's extensions provide run in this process, each extension's in a load context of its own.
                ExtensionLibraries = provider.GetRequiredService<RDCore.SDK.Extensibility.Libraries.ExtensionLibraries>().Factories,
            })
            .AddSingleton<IEnvironmentSessionProvider, EnvironmentSessionProvider>()
            .AddSingleton<IProjectAnalysisSessions, ProjectAnalysisSessions>()
            // the sessions a test runner and the assistant run the project's procedures in, apart from the shell's.
            .AddSingleton<RunSessions>()
            // the annotations the platform's extensions declare, which say the members an extension calls from outside the project.
            .AddSingleton(provider => RDCore.SDK.Extensibility.Annotations.AnnotationCatalogue.From(
                provider.GetRequiredService<RDCore.SDK.Extensibility.IExtensionsProvider>(),
                provider.GetRequiredService<ILoggerFactory>().CreateLogger("RDCore.CLI.Host")));
    }

    protected override string? LogFileName => "RDCore.EnvironmentHost.log";
}

internal class RDCoreConsoleEnvironmentHostApp(
    IOptions<SdkAppOptions> options,
    IServerStateProvider serverStateProvider,
    IHealthCheckService<RDCoreConsoleEnvironmentHostApp> healthCheckService,
    ILanguageServerProtocolTransportLayer transportLayer,
    IProjectFileLoader projectFileLoader,
    IEnvironmentSessionProvider sessionProvider,
    ILogger<RDCoreConsoleEnvironmentHostApp> logger)
    : RDCoreServerApp(options, serverStateProvider, healthCheckService, transportLayer, logger)
{
    public override CoreServerComponent PlatformComponent => CoreServerComponent.EnvironmentHost;

    protected override void ConfigureHandlers(IRDCoreLSPHandlerConfigurationBuilder builder)
        => builder
            .WithHandler<DefineSymbolsHandler>()
            .WithHandler<DeadBranchesHandler>()
            .WithHandler<HostSessionStatusHandler>()
            .WithHandler<HostExecuteHandler>()
            .WithHandler<HostEntryPointsHandler>()
            .WithHandler<HostDiscardHandler>()
            .WithHandler<HostRunSessionOpenHandler>()
            .WithHandler<HostRunSessionExecuteHandler>()
            .WithHandler<HostRunSessionConstantValuesHandler>()
            .WithHandler<HostRunSessionCloseHandler>()
            .WithHandler<HostProjectReloadHandler>()
            .WithHandler<HostProjectAnalyzeHandler>()
            .WithHandler<HostProjectReleaseHandler>()
            .WithHandler<HostDebugResumeHandler>()
            .WithHandler<HostDebugPauseHandler>()
            .WithHandler<HostDebugGotoHandler>()
            .WithHandler<HostDebugEditStatusHandler>()
            .WithHandler<HostDebugBreakpointsHandler>()
            .WithHandler<HostDebugStackHandler>()
            .WithHandler<HostDebugVariablesHandler>()
            .WithHandler<HostDebugEvaluateHandler>()
            .WithHandler<HostDebugExecuteHandler>()
            .WithHandler<HostDebugErrorBreakHandler>()
            .WithHandler<HostDebugTerminateHandler>()
            .WithHandler<HostSemanticsHandler>()
            .WithHandler<HostPeekHandler>()
            .WithHandler<HostPokeHandler>();

    // the handlers are built by the language-server container, which resolves what it does not register from the outer (host) container: the same singletons,
    // which the outer container owns and disposes. These are the instances the app composes on initialize, and the configured options.
    protected override void ConfigureServices(IServiceCollection services)
        => services
            .AddSingleton(sessionProvider)
            .AddSingleton(projectFileLoader)
            .AddSingleton(_ => ExternalServices.GetRequiredService<IOptions<SdkAppOptions>>());

    protected override void RegisterServerCapabilities(ILanguageServer server, ClientCapabilities clientCapabilities) { }

    // what a program run with streamed output prints is told to the language server as it is printed.
    protected override void OnLanguageServerStarted(ILanguageServer server)
    {
        sessionProvider.OutputStreamed = (lines, total) => _ = SendNotificationAsync(new HostOutputNotification { Lines = lines, Total = total }, CancellationToken.None);
        // and the dialogs it opens are asked of the language server, which asks its client if the client shows dialogs.
        sessionProvider.Interaction = new LanguageServerInteractionChannel(this);
        // and a handler of an event that stops while no program runs is told of, and waits if the language server answers that a client takes the stop.
        sessionProvider.SessionStopped = async stop => (await SendRequestAsync<HostDebugStoppedParams, HostDebugStoppedResult>(
            new HostDebugStoppedParams { Stop = stop }, CancellationToken.None)).Taken;
        base.OnLanguageServerStarted(server);
    }

    // composes the runtime session from the workspace the language server initialized against;
    // a load failure is logged, not fatal — the host still completes the handshake.
    protected override async Task OnLanguageServerInitializeAsync(ILanguageServer server, InitializeParams request, CancellationToken cancellationToken)
    {
        // a host started for one program, as the language server starts one for a debug launch, calls the libraries the program's policy trusts in its own
        // process; the language server's own host, whose session takes code from any client, never does.
        if (ClientAllowsInProcessLibraries(request))
        {
            sessionProvider.InProcessLibraries = MachineExternal.NativeLibraries;
        }

        await ComposeSessionAsync(request.RootUri, ExternalServices.GetRequiredService<IOptions<SdkAppOptions>>().Value,
            ExternalServices.GetRequiredService<IFileSystem>(), projectFileLoader, sessionProvider,
            ExternalServices.GetRequiredService<ILogger<RDCoreConsoleEnvironmentHostApp>>());
        await base.OnLanguageServerInitializeAsync(server, request, cancellationToken);
    }

    // internal for tests: what the host does with the root it is given, with no connection.
    internal static async Task ComposeSessionAsync(DocumentUri? rootUri, SdkAppOptions settings, IFileSystem fileSystem, IProjectFileLoader projectFileLoader,
        IEnvironmentSessionProvider sessionProvider, ILogger logger)
    {
        if (rootUri is null)
        {
            logger.LogWarning("No RootUri in the initialize request; the runtime session will not be composed.");
            return;
        }

        try
        {
            // a folder with no project file is the project it holds, as the language server makes it up.
            var workspace = settings.Workspace;
            var language = workspace.SupportedLanguage;
            var root = rootUri.GetFileSystemPath();
            ProjectFile project;
            try
            {
                project = await projectFileLoader.LoadOrSynthesizeAsync(root, language);
            }
            catch (Exception exception) when (exception is InvalidDataException or InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                // a project file that can't be read loads no project, as the language server loads none: what the client runs is still run, in a project
                // with no modules at the workspace root.
                logger.LogWarning(exception, "⚠️ The project file could not be read; the runtime session has no project modules.");
                project = new ProjectFile(root, new RDCoreProject { Name = RDCoreProject.DefaultName });
            }

            // the constants of the command line are the project's, over those of its file. The code of each project it references binds against that
            // project's own references, which the session holds too.
            var referenced = await ProjectReferenceTree.OfHostAsync(fileSystem, projectFileLoader, root, project.ProjectInfo, logger);
            // the environment is the one the host's settings say once initialize settled them - the folder it names, the language it names - and not the
            // one it was started with: the host is started before the language server is initialized.
            sessionProvider.Compose(workspace.WithDefines(project.ProjectInfo), SymbolUri.Root(project.Uri), RuntimeEnvironmentProfile.Of(settings, language),
                [.. referenced.Select(each => new ReferencedProject(each.Name, each.Project))]);
            logger.LogInformation("✅ Runtime session composed from the workspace project");
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "❌ Runtime session could not be composed.");
        }
    }
}