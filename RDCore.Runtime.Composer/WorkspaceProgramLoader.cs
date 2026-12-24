using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RDCore.External;
using RDCore.Parsing;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.Runtime.LanguageCore.Symbols;
using RDCore.Runtime.Support.Host;
using RDCore.Runtime.Support.Host.Handlers;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Runtime.Semantics;
using RDCore.Symbols;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO.Abstractions;
using RDCore.SDK.Runtime;

namespace RDCore.Runtime.Composer;

// a workspace loaded to be run: the session it was loaded in, the modules that loaded, how long each step took, what kept a module from being parsed or
// loaded, the libraries the project references, the documents of the project's own files that parsed, each with its parse, and the branches of those files
// that are dead, as the session evaluated them for each module (MS-VBAL §3.4).
internal sealed record class LoadedProgram(
    EnvironmentSessionProvider Provider, IReadOnlyList<ParsedModule> Loaded, TimeSpan Parse, TimeSpan Symbols, TimeSpan Load, TimeSpan Sweep,
    IReadOnlyList<string> Problems, IReadOnlyList<LibraryDescription> Libraries, IReadOnlyList<RDCoreDocument> Documents,
    ImmutableArray<SourceLocation> DeadBranches);

// a workspace parsed and composed: the modules of the project that parsed, the projects it references with theirs, the libraries it references, the
// composition of its names, the implicit declaration scope of its language, and the handler that chooses the live branches of a #If and defines symbols in
// the session.
// ParseTime is what parsing took, and ComposeTime what binding the names took after it.
internal sealed record class ComposedWorkspace(
    IReadOnlyList<ParsedModule> Own, ReferencedProjectModules[] Projects, ReferencedLibraries Referenced, WorkspaceComposition Composition,
    ImplicitDeclarationScope Scope, DefineSymbolsHandler Define, TimeSpan ParseTime, TimeSpan ComposeTime);

// loads a workspace in process, the way the environment host loads it: the session composed from the project, each module's symbols and code defined in it.
// rdc bench, run, build and compilation load a workspace with it, and so does a composer. libraries: where the descriptions of the libraries a project
// references are found. options: the workspace's settings, which say the files that may have statements outside their procedures; the defaults when none are
// given.
internal sealed class WorkspaceProgramLoader(
    IFileSystem fileSystem, IErrorDetailsRecorder errorDetails, ILoggerFactory loggers, ILibrarySource libraries, IOptions<SdkAppOptions>? options = null)
{
    private readonly IOptions<SdkWorkspaceOptions> _workspace
        = Microsoft.Extensions.Options.Options.Create(options?.Value.Workspace ?? new SdkWorkspaceOptions());

    // the language is the one the project file says, as the language server takes it, over the setting's: a project imported from a .vbp is Visual Basic 6.0
    // (SupportedLanguages.OfProject). No client names one here.
    public static RuntimeEnvironmentProfile InTheLanguageOf(ProgramWorkspace workspace, RuntimeEnvironmentProfile profile)
        => SupportedLanguages.OfProject(workspace.Project) is { } language && language != profile.Language
            ? profile with { SourceLanguage = language }
            : profile;

    // the workspace parsed, its symbols defined, its code loaded and swept, in a session composed for profile and reaching the outside world it is given
    // (outside), or the machine's when outside is null; what was defined in it, in order, kept in definitions when it is given. The caller disposes the
    // provider: the session's current directory is the workspace, which the caller may delete.
    public async Task<LoadedProgram> LoadAsync(ProgramWorkspace workspace, RuntimeEnvironmentProfile profile, ExternalWorld? outside, CancellationToken token,
        List<DefineSymbolsParams>? definitions = null)
    {
        var provider = NewSession(workspace, profile, outside);
        try
        {
            ComposeSession(provider, workspace);
            return await LoadAsync(provider, workspace, workspace.RootUri, token, definitions);
        }
        catch
        {
            await provider.DisposeAsync(errorDetails);
            throw;
        }
    }

    // what the names of the workspace are bound to, with nothing defined in a session, loaded or run: the session it is composed in, which chooses the live
    // lines of a block a #If splits, reaches nothing outside and is let go of.
    public ComposedWorkspace Compose(ProgramWorkspace workspace, RuntimeEnvironmentProfile profile, List<string> problems)
    {
        using var provider = NewSession(workspace, profile, ExternalWorld.None);
        ComposeSession(provider, workspace);
        return ComposeWorkspace(provider, workspace, workspace.RootUri, problems, documents: null);
    }

    // MS-VBAL §3.4: the documents of a program that loaded, as its host is given them: a file that has a dead branch is read again from its live lines, so
    // that an annotation or a declaration of a dead branch is not part of its document, and any other is the parse of its text as written. Live lines that
    // have a syntax error are a problem, named as the module's: the text as written may have none, and its parse is not one of the live lines.
    public IReadOnlyList<RDCoreDocument> DocumentsOfLiveLines(ProgramWorkspace workspace, LoadedProgram loaded, List<string> problems)
    {
        var modules = workspace.Modules.ToDictionary(workspace.DocumentOf);
        var documents = new List<RDCoreDocument>();
        foreach (var document in loaded.Documents)
        {
            var module = modules[document.File];
            ModuleParseResult? live = null;
            var parse = LiveParse.OfLiveLines(document.Parse.First ?? document.Parse, module.Source, loaded.DeadBranches,
                text => live = new ModuleParser(workspaceOptions: _workspace).Parse(document.File, text));
            if (live is { IsSuccess: false })
            {
                problems.Add($"{module.Name}: {string.Join("; ", live.SyntaxErrors.Select(error => error.Description))}");
            }

            documents.Add(document with { Parse = parse });
        }

        return documents;
    }

    private EnvironmentSessionProvider NewSession(ProgramWorkspace workspace, RuntimeEnvironmentProfile profile, ExternalWorld? outside)
        => new(InTheLanguageOf(workspace, profile), fileSystem, loggers.CreateLogger<EnvironmentSessionProvider>(), libraries, outside, options: options);

    private static void ComposeSession(EnvironmentSessionProvider provider, ProgramWorkspace workspace)
        => provider.Compose(workspace.Project, workspace.RootUri,
            [.. workspace.ReferencedAtAnyDepth.Select(each => new ReferencedProject(each.Name, each.Workspace.Project))]);

    private async Task<LoadedProgram> LoadAsync(EnvironmentSessionProvider provider, ProgramWorkspace workspace, Uri root, CancellationToken token,
        List<DefineSymbolsParams>? definitions)
    {
        var problems = new List<string>();
        var documents = new List<RDCoreDocument>();
        var (own, projects, referenced, composition, scope, define, parseTime, composeTime) = ComposeWorkspace(provider, workspace, root, problems, documents);

        // what the composing takes is part of the symbols' time.
        var stopwatch = Stopwatch.StartNew();
        var symbolsTime = TimeSpan.Zero;
        var loaded = new List<ParsedModule>();
        var dead = ImmutableArray.CreateBuilder<SourceLocation>();
        foreach (var definition in SessionDefinitions.Of(root, own, composition.Resolver, scope, replace: true, projects))
        {
            if (definition.ToRequest() is not { } request)
            {
                continue;
            }

            if (definition.Phase is SessionDefinitionPhase.Code && symbolsTime == TimeSpan.Zero)
            {
                symbolsTime = composeTime + stopwatch.Elapsed;
                stopwatch.Restart();
            }

            definitions?.Add(request);
            var defined = await define.Handle(request, token);

            // evaluated for each module, as its code is: the #Const of one module of a file is not another's. A referenced project's files are not documents.
            if (definition is { Phase: SessionDefinitionPhase.Declare, Referenced: null })
            {
                dead.AddRange(defined.DeadBranches);
            }

            if (definition.Phase is not SessionDefinitionPhase.Code)
            {
                continue;
            }

            // what keeps a module of a referenced project from loading is named as of its project: it refuses the run as one of the project's own does.
            var name = definition.Referenced is { } project ? $"{project.Name}.{definition.Module.Name}" : definition.Module.Name;
            if (defined.CodeErrors.Count > 0)
            {
                problems.Add($"{name}: {string.Join("; ", defined.CodeErrors)}");
            }
            else if (definition.Referenced is null)
            {
                loaded.Add(definition.Module);
            }
        }

        var loadTime = stopwatch.Elapsed;

        // the sweep of each module started when it was loaded, and runs in the background: it is over before anything is timed that it could slow down.
        await provider.Image.Semantics.WhenAllEvaluatedAsync(token);
        var sweepTime = stopwatch.Elapsed;

        // the libraries are the session's: a referenced project's own references are among them, and a built program composes its session with them too.
        return new LoadedProgram(
            provider, loaded, parseTime, symbolsTime, loadTime, sweepTime, problems, provider.Composed?.Libraries ?? referenced.Libraries, documents,
            dead.ToImmutable());
    }

    // the workspace parsed and composed, in the environment of the composed session: each module of the project and of the projects it references parsed, then
    // every name bound among them and the libraries the project references, as the language server does it. What keeps a module from being parsed is a
    // problem, and each file of the project's own that parses is a document, when documents is given. Nothing is defined in the session.
    internal ComposedWorkspace ComposeWorkspace(
        EnvironmentSessionProvider provider, ProgramWorkspace workspace, Uri root, List<string> problems, List<RDCoreDocument>? documents)
    {
        var stopwatch = Stopwatch.StartNew();
        // the composed session is what a module's directives are evaluated in, which says which branches are dead before any module is derived from its parse.
        var composed = provider.Session.Environment;
        var define = new DefineSymbolsHandler(
            provider, new ProjectAnalysisSessions(composed, fileSystem, loggers.CreateLogger<ProjectAnalysisSessions>(), libraries, options),
            errorDetails,
            loggers.CreateLogger<DefineSymbolsHandler>());
        var own = Parsed(workspace, root, problems, string.Empty, documents, define);
        var parseTime = stopwatch.Elapsed;

        // they are bound in the environment the session was composed for: the profile's language and pointer width, which need not be the runner's.
        stopwatch.Restart();
        var referenced = LibrarySymbolProvider.Load(libraries, workspace.Project, composed.Language);
        var scope = composed.Language.ImplicitDeclarationScope;

        // each project the project references is bound as its own analysis binds it: its modules, the libraries it references, the names of the projects it
        // references in turn (at the precedence of its references), and its own name. It gives the project its names at the precedence of the reference,
        // after the libraries'. The projects a referenced project references are the session's too, at any depth and each once: its code runs, and binds
        // against them (MS-VBAL §4.1).
        var composing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var defined = new List<ReferencedProjectModules>();
        var parsedOnce = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // the walk of a project's references, the project's own and each one's in turn: each is composed, and each the session defines is collected, once,
        // at the precedence of the first reference that names it, or of the session's own project's when that names it too (direct).
        IReadOnlyList<ComposedReference> Walk(
            string name, IReadOnlyList<ReferencedProgramWorkspace> references, IReadOnlyDictionary<string, int> priorities, bool direct)
            => ReferencedProjectSymbols.ReferencesOf(name, references.Select(next => next.Name), priorities, composing, reference =>
            {
                var project = references.First(next => string.Equals(next.Name, reference, StringComparison.OrdinalIgnoreCase));
                var (each, symbols) = Referenced(project, priorities);
                var at = defined.FindIndex(known => string.Equals(known.Name, each.Name, StringComparison.OrdinalIgnoreCase));
                if (at < 0)
                {
                    defined.Add(each);
                }
                else if (direct)
                {
                    defined[at] = defined[at] with { Priority = each.Priority };
                }

                return symbols;
            });

        (ReferencedProjectModules Project, IReadOnlyList<Symbol> Symbols) Referenced(
            ReferencedProgramWorkspace each, IReadOnlyDictionary<string, int> priorities)
        {
            var projectRoot = each.Workspace.RootUri;

            // what keeps a module from parsing is a problem of the run, said once however many projects reference the project.
            var modules = Parsed(each.Workspace, projectRoot, parsedOnce.Add(each.Name) ? problems : [], $"{each.Name}.", documents: null, define);
            var ownLibraries = LibrarySymbolProvider.Load(libraries, each.Workspace.Project, composed.Language);
            var thoseOf = Walk(each.Name, each.Workspace.ReferencedProjects, ownLibraries.Priorities, direct: false);
            var composition = WorkspaceSymbolResolver.ComposeWithScopes(
                projectRoot, modules.Select(module => (module.Uri, module.Kind, module.Parse)), new IntrinsicSymbolResolver(composed.Is64Bit),
                composed.Is64Bit, each.Name, scope,
                [
                    .. new LibrarySymbolProvider(projectRoot, ownLibraries, composed.Is64Bit).ProvideSymbols(),
                    .. thoseOf.SelectMany(next => ReferencedProjectSymbols.Of(projectRoot, next.Name, next.Symbols, next.Priority)),
                ],
                HostsOf(each.Workspace), ParsedModule.DirectivesOf(modules));
            return (new ReferencedProjectModules(each.Name, priorities.GetValueOrDefault(each.Name), projectRoot, modules, composition.Resolver),
                composition.Symbols ?? []);
        }

        var names = Walk(workspace.Project.Name, workspace.ReferencedProjects, referenced.Priorities, direct: true);
        var projects = defined.ToArray();

        IReadOnlyList<Symbol> librarySymbols =
        [
            .. new LibrarySymbolProvider(root, referenced, composed.Is64Bit).ProvideSymbols(),
            .. names.SelectMany(project => ReferencedProjectSymbols.Of(root, project.Name, project.Symbols, project.Priority)),
        ];

        var composition = WorkspaceSymbolResolver.ComposeWithScopes(
            root, own.Select(module => (module.Uri, module.Kind, module.Parse)), new IntrinsicSymbolResolver(composed.Is64Bit),
            composed.Is64Bit, workspace.Project.Name, scope, librarySymbols, HostsOf(workspace), ParsedModule.DirectivesOf(own));
        return new ComposedWorkspace(own, projects, referenced, composition, scope, define, parseTime, stopwatch.Elapsed);
    }

    // the modules of a workspace that parse, addressed under root; what keeps one from parsing is a problem, named with the prefix (its project's, for a
    // referenced one). A module with a syntax error is defined and loaded as the language server does it: its load refuses it, unless the error is in a
    // branch of a #If that is excluded, which only the host knows. The parser reads text alone: a form's designer is set on its parse from its text and its
    // companion file, as the language server sets it. A file of several modules is parsed once, and each of its modules is a part with its own part of the
    // parse (RDCoreDocument.ParseOf): the file's own module first, then each block's, named as its header writes it. The parts of one name are one module
    // (ModuleAssembly); a module its parts make invalid is a problem, and none of its parts is defined. Each file that parses is a document, in documents
    // when it is given.
    private IReadOnlyList<ParsedModule> Parsed(
        ProgramWorkspace workspace, Uri root, List<string> problems, string prefix, List<RDCoreDocument>? documents, DefineSymbolsHandler define)
    {
        var parts = new List<ModulePart>();
        foreach (var module in workspace.Modules)
        {
            var file = workspace.DocumentOf(module);
            var parse = new ModuleParser(workspaceOptions: _workspace).Parse(file, module.Source) with
            {
                Designer = FormDesigner.Read(module.RelativePath, module.Source, module.Companion, out var designerProblem),
            };

            // MS-VBAL §3.4: a module whose blocks a #If branch splits is read from its live lines, as the host evaluates the directives with the
            // project's constants.
            // a referenced project's module is loaded in the run session, with its constants, as the loader evaluates it: so is its choice.
            parse = define.Chosen(parse, module.Source, text => new ModuleParser(workspaceOptions: _workspace).Parse(file, text));

            if ((module.CompanionProblem ?? designerProblem) is { } problem)
            {
                loggers.CreateLogger<WorkspaceProgramLoader>().LogWarning(problem, "⚠️ The designer of {module} cannot be read.", module.RelativePath);
            }

            if (parse.SyntaxTree is null)
            {
                problems.Add($"{prefix}{module.Name}: {string.Join("; ", parse.SyntaxErrors.Select(error => error.Description))}");
                continue;
            }

            documents?.Add(new RDCoreDocument(file, parse));
            parts.AddRange(ModulePart.PartsOf(file, module.Name, module.Type, parse));
        }

        var (modules, refused) = ParsedModule.Assemble(root, parts);
        foreach (var invalid in refused)
        {
            problems.Add($"{prefix}{invalid.Name}: {string.Join("; ", invalid.Errors.Select(error => error.Description))}");
        }

        return modules;
    }

    // what host document each document module is the code of, as the language server has it: its code names the members of its host's class, and they are
    // not taken for variables it declares by naming them.
    private static Dictionary<string, DocClassType> HostsOf(ProgramWorkspace workspace)
    {
        var hosts = new Dictionary<string, DocClassType>(StringComparer.OrdinalIgnoreCase);
        foreach (var module in workspace.Modules)
        {
            var listed = workspace.Project.Modules
                .FirstOrDefault(entry => string.Equals(entry.RelativeUri, module.RelativePath, StringComparison.OrdinalIgnoreCase));
            if (listed?.Super is { } super)
            {
                hosts.TryAdd(module.Name, super);
            }
        }

        return hosts;
    }
}
