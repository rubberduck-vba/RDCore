using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OmniSharp.Extensions.JsonRpc;
using RDCore.Runtime.Support.Host;
using RDCore.Runtime.Support.Host.Symbols;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Semantics.Precompiler;
using RDCore.Runtime.LanguageCore.Symbols;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Workspace;
using System.Collections.Immutable;
using System.IO.Abstractions;
using RDCore.SDK.Platform.Components;

namespace RDCore.Runtime.Support.Host.Handlers;

/// <summary>
/// Handles <c>rdcore/host/symbols/define</c>: reconstructs the runtime member symbols one module
/// declares from the language server's descriptors and defines them in the runtime session. Declared
/// type names are resolved against the intrinsic types and the standard library's own declared types; a
/// name that does not resolve stays <c>VBUnknownType</c> and is reported back.
/// </summary>
/// <remarks>
/// A module of a project the host does not run is defined in that project's analysis session (<see cref="IProjectAnalysisSessions"/>), which the request's
/// <see cref="DefineSymbolsParams.WorkspaceRoot"/> names; every other module is defined in the runtime session.
/// </remarks>
internal sealed class DefineSymbolsHandler(
    IEnvironmentSessionProvider sessionProvider,
    IProjectAnalysisSessions analyses,
    IErrorDetailsRecorder errorDetails,
    ILogger<DefineSymbolsHandler> logger,
    // the run sessions of the host, which are given what the runtime session is; none for a host that opens none.
    RunSessions? runs = null) : RDCoreRequestHandler<DefineSymbolsParams, DefineSymbolsResult>
{
    // what the machines of a composed program have in common, when the definitions are a composed program's: none otherwise.
    internal CompositionReplay? Replay { get; init; }

    // the definitions a built or composed program recorded, defined again in a session composed as the first was, in the order they were defined in it. They
    // loaded once: one that does not load again is a defect of the image. The program's own project is the one the session runs, and no
    // other is analyzed.
    internal static async Task DefineAgainAsync(IEnvironmentSessionProvider provider, RuntimeEnvironmentProfile profile, IFileSystem fileSystem,
        IEnumerable<DefineSymbolsParams> definitions, IErrorDetailsRecorder errorDetails, ILogger<DefineSymbolsHandler> logger, CompositionReplay? replay,
        CancellationToken token)
    {
        var define = new DefineSymbolsHandler(
            provider, new ProjectAnalysisSessions(profile, fileSystem, NullLogger<ProjectAnalysisSessions>.Instance), errorDetails, logger) { Replay = replay };
        foreach (var definition in definitions)
        {
            var defined = await define.Handle(definition, token);
            if (defined.CodeErrors.Count > 0)
            {
                throw new InvalidDataException($"{definition.ModuleName}: {string.Join("; ", defined.CodeErrors)}");
            }
        }
    }

    protected override Task<DefineSymbolsResult> HandleAsync(DefineSymbolsParams request, CancellationToken token)
    {
        // a project that is analyzed and not run: no program runs in its session, and what is defined in it is defined at once.
        if (request.WorkspaceRoot is { } root && analyses.TryGet(root, out var analysis))
        {
            return Task.FromResult(Define(new Target(analysis.Session, analysis.Image) { IsAnalyzed = true }, request));
        }

        if (!sessionProvider.IsComposed)
        {
            logger.LogWarning(
                "rdcore/host/symbols/define received before the runtime session was composed; '{module}' was ignored.",
                request.ModuleName);
            return Task.FromResult(new DefineSymbolsResult());
        }

        // made against declarations a program in progress holds as they were: made again once the program is over, against them as they are declared - in
        // the order the requests came in, the latest of each module and phase.
        // only a request that carries the module's parse loads its code, and says what is wrong with it: one of symbols alone leaves a failure as it is.
        var session = sessionProvider.Session;
        var target = new Target(session, sessionProvider.Image);
        var loadsCode = !request.DeclareTypesOnly && request.ParseResultJson.Length > 0;
        // a referenced project's module of a name is another module than the session's own of that name, and none the project gains.
        // what is wrong with its code refuses a run as a module of the project does, named after its project.
        var key = $"{request.Library}|{request.ModuleName}|{request.DeclareTypesOnly}|{request.CodeOnly}";
        var result = HeldDefinitions.Define(session, key, request.Library is null ? request.ModuleName : string.Empty,
            loadsCode ? defined => [.. defined.CodeErrors] : null, () => Define(target, request), () => [.. Define(target, request).CodeErrors],
            loadedAs: request.Library is { } library ? $"{library}.{request.ModuleName}" : null);
        runs?.Defined(session, key, request);

        // told once it is made: a statement typed at a stop from now on is given what the code as edited declares.
        ProgramEdits.Edited(session);
        return Task.FromResult(result);
    }

    // MS-VBAL §3.4: the parse a module is read from, in the session the define would use: the parse as written, or the parse of the lines that are live
    // (LiveParse) when the host's evaluation of the directives says a block is split. Where the host has no session to evaluate in, the parse stands.
    // project is the referenced project the module is of, whose constants its directives read; null for a module of the project the host runs.
    internal ModuleParseResult Chosen(ModuleParseResult parse, string source, Func<string, ModuleParseResult> reparse, string? project = null)
    {
        if (parse.PrecompilerTrivia.Length == 0)
        {
            return parse;
        }

        // the module is not defined yet: its Option directives are the ones its text writes.
        var answer = DeadBranchesOf(new DeadBranchesParams { PrecompilerTriviaJson = DefineSymbolsParams.PrecompilerTriviaJsonOf(parse) }, project,
            parse.SyntaxTree?.GetModuleDirectives());
        return answer.Composed ? RDCore.Symbols.LiveParse.Of(parse, source, [.. answer.DeadBranches], reparse) : parse;
    }

    // MS-VBAL §3.4: the dead branches of a module's directives, asked before the module is read from its live lines (DeadBranchesParams). Evaluated in the
    // session the define would use, with the one evaluation the define shares: the run session for a module of the project the host runs, the analysis session
    // of the project the request names for another; a host that has not composed that session has no constants to evaluate with, and says so.
    internal DeadBranchesResult DeadBranchesOf(DeadBranchesParams request, string? project = null, ModuleDirectives? directives = null)
    {
        Target target;
        if (request.WorkspaceRoot is { } root && analyses.TryGet(root, out var analysis))
        {
            target = new Target(analysis.Session, analysis.Image);
        }
        else if (request.WorkspaceRoot is null && sessionProvider.IsComposed)
        {
            target = new Target(sessionProvider.Session, sessionProvider.Image);
        }
        else
        {
            return new DeadBranchesResult();
        }

        return new DeadBranchesResult
        {
            Composed = true,
            DeadBranches =
            [
                .. DeadBranchesOf(target, request.PrecompilerTriviaJson.Length == 0
                    ? []
                    : PlatformJson.Deserialize<ImmutableArray<RDCore.SDK.Model.AST.Abstract.SyntaxNode>>(request.PrecompilerTriviaJson), project: project, directives: directives),
            ],
        };
    }

    // the session a module is defined in, and its code.
    private sealed record class Target(IRuntimeSession Session, ProgramImage Image)
    {
        // whether the session is a project's that is analyzed and not run.
        public bool IsAnalyzed { get; init; }
    }

    private DefineSymbolsResult Define(Target target, DefineSymbolsParams request)
    {
        var declared = new Dictionary<SymbolTable.SymbolIdentity, Symbol>();
        try
        {
            return request.Library is null ? DefineModule(target, request, declared) : DefineLibraryModule(target, request, declared);
        }
        catch when (ModuleUriOf(target, request) is { } module)
        {
            // what a request defined before it failed is the module's too: the next definition takes out what it does not declare.
            _ = new ModuleUnloader(target.Session, target.Image).UndefineGone(module, declared, typesOnly: false, undefines: false);
            throw;
        }
    }

    private static Uri? ModuleUriOf(Target target, DefineSymbolsParams request)
        => request.Library is not null ? SymbolDescriptorReader.LibraryModuleOf(request)?.Uri
            : request.ModuleUri ?? (target.Session.Symbols.TryGetModule(request.ModuleName, out var named) ? named.Uri : null);

    // declared is given what the request declares, as it is defined.
    private DefineSymbolsResult DefineModule(Target target, DefineSymbolsParams request, Dictionary<SymbolTable.SymbolIdentity, Symbol> declared)
    {
        var session = target.Session;
        if (!TakeModule(target, request))
        {
            return new DefineSymbolsResult { DeadBranches = DeadBranchesOf(target, request) };
        }

        ApplyDirectives(session, request);

        var unresolvedTypeNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var (defined, replaced, merged, skipped) = (0, 0, 0, new List<string>());
        var deadBranches = DeadBranchesOf(target, request);
        if (!request.CodeOnly)
        {
            var isDead = DeadTestOf(deadBranches);
            // the three phases (DefineSymbolsParams.DeclareTypesOnly): the module's types are declared - its user-defined types and enumerations - so that
            // every declaration that names one is bound to a type that exists. Everything a request carries is read before anything of it is defined, which
            // is why the types are a request of their own: a request that binds declares its own types first, which the declare phase already did for a
            // workspace (first definition wins, and they are skipped), and which a module defined on its own needs.
            var types = request with { Symbols = [.. request.Symbols.Where(IsTypeDeclaration)] };
            var module = ModuleUriOf(target, request);
            var declaredTypes = DefineSymbols(session, types, [], replace: request.Replace, isDead, declared);

            // a type the module no longer declares is gone before a declaration that names it is bound.
            UndefineGone(target, request, module, declared, typesOnly: true);

            // a shell's program is sent with no types phase: the types its request defines are declared by it.
            if (request.DeclareTypesOnly || declaredTypes.Defined > 0)
            {
                TypeBinding.TypesDeclared(session);
            }

            if (request.DeclareTypesOnly)
            {
                (defined, replaced, merged, skipped) = declaredTypes;
            }
            else
            {
                // then they are bound: a field of a type of another module, or of a type its own module declares after it, names a type that exists now.
                var boundTypes = DefineSymbols(session, types, unresolvedTypeNames, replace: true, isDead, declared);

                // and so are the types of every other module, those listed after this one among them, before a variable or a procedure is given one of them.
                BindTypes(session);
                var rest = request with { Symbols = [.. request.Symbols.Where(descriptor => !IsTypeDeclaration(descriptor))] };
                var bound = DefineSymbols(session, rest, unresolvedTypeNames, replace: request.Replace, isDead, declared);
                // a type the declare phase defined is the one this request binds, not one it skipped.
                (defined, replaced, merged, skipped) = (declaredTypes.Defined + bound.Defined, boundTypes.Replaced + bound.Replaced,
                    declaredTypes.Merged + bound.Merged, bound.Skipped);

                // what the module declares as its code reads; what it no longer does is gone before its class is composed of its members.
                if (module is not null)
                {
                    target.Image.Declare(module, declared.Values.Select(symbol => symbol.Uri.ToString()));
                }

                UndefineGone(target, request, module, declared, typesOnly: false);

                // a class module's symbol is composed from a project without being read; what makes it the class its members declare, and the one that
                // implements the interfaces its directives name, is this, once its members are bound. A module that is not a class has nothing to compose.
                if (request.ModuleUri is { } moduleUri)
                {
                    _ = session.Symbols.TryComposeClassModule(moduleUri, request.ImplementedInterfaceNames, request.ImplementedInterfaceLocations);
                }

                // MS-VBAL §5.2.4.1.2: a class module with VB_PredeclaredId = True has a default instance variable named after it, which the code of every
                // module names - so it is there before any code is loaded, which is after every module's symbols are.
                DefineDefaultInstance(session, request);
            }
        }

        // the module's procedures get their code now that everything they are keyed by is defined.
        var loadErrors = LoadCode(target, request);

        if (logger.IsEnabled(LogLevel.Debug))
        {
            logger.LogDebug(
                "📥 {module}: defined {defined} symbol(s), replaced {replaced}, merged {merged}, skipped {skipped}, {unresolved} unresolved type name(s).",
                request.ModuleName, defined, replaced, merged, skipped.Count, unresolvedTypeNames.Count);
        }

        return new DefineSymbolsResult
        {
            Defined = defined,
            Replaced = replaced,
            Skipped = skipped,
            UnresolvedTypeNames = [.. unresolvedTypeNames],
            CodeErrors = loadErrors,
            MergedDefinitions = merged,
            DeadBranches = deadBranches,
        };
    }

    // a module defined again declares what the request says and nothing else: what an earlier definition declared, and this one does not, goes out of the
    // session. Two requests leave it: one that does not replace the module, and one of the client's own module in the session that runs, whose variables
    // outlive a line typed at a shell's prompt until the shell discards the module. While a program is in progress it stays until the program is over
    // (HeldDefinitions.NamesHeld).
    private static void UndefineGone(
        Target target, DefineSymbolsParams request, Uri? module, Dictionary<SymbolTable.SymbolIdentity, Symbol> declared, bool typesOnly)
    {
        if (module is null)
        {
            return;
        }

        var replaces = request.Replace && (target.IsAnalyzed || !request.SessionModule);
        var inProgress = target.Session.Symbols.HoldsStoredValues;
        var remains = new ModuleUnloader(target.Session, target.Image).UndefineGone(module, declared, typesOnly, undefines: replaces && !inProgress);
        if (inProgress && !typesOnly)
        {
            HeldDefinitions.NamesHeld(target.Session, module, replaces && remains);
        }
    }

    // the fields of every module's types, each name resolved as seen from the module that declares the type. A name that does not resolve is reported by the
    // request of its own module.
    private static void BindTypes(IRuntimeSession session)
        => TypeBinding.Bind(session, module => TypeResolver(session, module, []));

    // what declares a type: a user-defined type, with its fields, and an enumeration, with its members (DefineSymbolsParams.DeclareTypesOnly).
    private static bool IsTypeDeclaration(SymbolDescriptor descriptor)
        => descriptor.Kind is SymbolDescriptorKind.UserDefinedType or SymbolDescriptorKind.Enum;

    // MS-VBAL §3.4: the branches the module's directives make dead, evaluated with the session's constants and the module's own - the request's directives,
    // when it sends them; none when it does not, and every declaration is defined as the first branch writes it.
    private ImmutableArray<SourceLocation> DeadBranchesOf(Target target, DefineSymbolsParams request)
    {
        var session = target.Session;
        if (request.PrecompilerTriviaJson.Length == 0)
        {
            return [];
        }

        if (Replay is { } replay)
        {
            return replay.DeadBranchesOf(request, trivia => DeadBranchesOf(target, trivia, directives: request.Directives));
        }

        // a module is defined in phases, each request carrying the same directives: they are read and evaluated once per session and module, for as long as
        // the project's constants are what they were evaluated with.
        var evaluated = DeadRangesBySession.GetOrCreateValue(session);
        // Option Compare can change and leave the directives' trivia as it was.
        var key = $"{request.ModuleUri?.ToString() ?? request.ModuleName}|{request.Directives.Compare}";
        var constants = string.Join(";", (session.Symbols.ScopeOf(StaticSymbol.GlobalUri)?.Declarations ?? []).OfType<PrecompilerConstantSymbol>()
            .Select(constant => $"{constant.Name}={constant.Value.Handle.Value.BoxedValue}").Order(StringComparer.OrdinalIgnoreCase));
        if (!evaluated.TryGetValue(key, out var cached) || !string.Equals(cached.Json, request.PrecompilerTriviaJson, StringComparison.Ordinal)
            || !string.Equals(cached.Constants, constants, StringComparison.Ordinal))
        {
            var trivia = PlatformJson.Deserialize<ImmutableArray<RDCore.SDK.Model.AST.Abstract.SyntaxNode>>(request.PrecompilerTriviaJson);
            cached = (request.PrecompilerTriviaJson, constants, DeadBranchesOf(target, trivia, directives: request.Directives));
            evaluated[key] = cached;
        }

        return cached.Dead;
    }

    // MS-VBAL §3.4.1: evaluated in the scope of the module that is read, whose project's constants it reads (ProjectConditionalConstants); the global scope is
    // the session's own project's. A module of a referenced project that is not defined yet has no scope, and names its project.
    private ImmutableArray<SourceLocation> DeadBranchesOf(
        Target target, ImmutableArray<RDCore.SDK.Model.AST.Abstract.SyntaxNode> trivia, Uri? module = null, string? project = null,
        ModuleDirectives? directives = null)
    {
        if (trivia.IsDefaultOrEmpty)
        {
            return [];
        }

        var expressions = RuntimeExecutionPipeline.CreateForLoad(target.Session, target.Image, errorDetails).Expressions;
        var context = new RDCore.Runtime.Semantics.RuntimeEvaluationContext(module ?? StaticSymbol.GlobalUri);
        return (project is null
            ? PrecompilerLiveBranchEvaluator.Evaluate(target.Session, expressions, context, trivia, directives)
            : PrecompilerLiveBranchEvaluator.Evaluate(target.Session, expressions, context, trivia, project, directives)).DeadBranches;
    }

    // whether a declaration is in a dead branch; null when no branch is dead. A dead branch is of the file it is written in.
    private static Func<SourceLocation, bool>? DeadTestOf(ImmutableArray<SourceLocation> dead)
        => dead.IsEmpty ? null : location => dead.Any(branch => branch.Uri == location.Uri
            && location.Range.Start.CompareTo(branch.Range.Start) >= 0 && location.Range.Start.CompareTo(branch.Range.End) <= 0);

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IRuntimeSession,
        System.Collections.Concurrent.ConcurrentDictionary<string, (string Json, string Constants, ImmutableArray<SourceLocation> Dead)>>
        DeadRangesBySession = new();

    // Reads the module's symbols and defines them, the newest winning when asked to. The language server fuses a declaration written once per #If branch
    // into one symbol, each other branch's arriving beside it with the same identity (uri): of those the one of the live branch is defined, and a declaration
    // written in dead branches only is not, as MS-VBA compiles a module. Without the directives, the first that carries every site is, as it always was.
    // Property Get/Let/Set, and an Enum, a Type or an Event beside a namesake of the module, have identities of their own (Symbol.UriSuffix), so they stay
    // distinct.
    private static (int Defined, int Replaced, int Merged, List<string> Skipped) DefineSymbols(
        IRuntimeSession session, DefineSymbolsParams request, HashSet<string> unresolvedTypeNames, bool replace, Func<SourceLocation, bool>? isDead,
        Dictionary<SymbolTable.SymbolIdentity, Symbol> declarations)
    {
        var (defined, replaced, merged, skipped) = (0, 0, 0, new List<string>());

        // sites of different kinds are not fused - a variable and a procedure of one name are a name declared twice, which is reported - but a Sub and a
        // Function are of one kind: the headers of one procedure written once per branch may be either.
        var notDefined = new HashSet<string>(StringComparer.Ordinal);
        var definedHere = new HashSet<string>(StringComparer.Ordinal);
        var resolveType = TypeResolver(session, request.ModuleUri, unresolvedTypeNames);
        foreach (var group in SymbolDescriptorReader.Read(request, resolveType).GroupBy(symbol => $"{symbol.Uri}|{KindOf(symbol)}"))
        {
            var sites = group.ToList();
            var uri = sites[0].Uri.ToString();

            // what a declaration that is not defined declares - the locals of a procedure whose every header is dead - is not defined either.
            if (notDefined.Contains(sites[0].ParentUri.ToString()))
            {
                notDefined.Add(uri);
                continue;
            }

            merged += sites.Count - 1;
            var symbol = sites.Find(candidate => candidate is WorkspaceSymbol { Definitions.IsDefaultOrEmpty: false }) ?? sites[0];
            if (isDead is not null && symbol is WorkspaceSymbol declared)
            {
                if (LiveDeclarationOf(declared, sites, isDead) is not { } live)
                {
                    notDefined.Add(uri);
                    continue;
                }

                symbol = live;
            }
            else if (symbol is VBUserDefinedTypeMemberSymbol type)
            {
                // a field written in each branch is the first branch's.
                symbol = type with { Members = [.. type.Members.GroupBy(field => field.Uri.ToString()).Select(fields => fields.First())] };
            }

            symbol = WithLiveLocals(symbol, isDead);

            // a live declaration of a name this request has defined already, of another kind, is that name declared twice: the first stands.
            if (!definedHere.Add(uri))
            {
                skipped.Add(symbol.Name);
                continue;
            }

            declarations[SymbolTable.SymbolIdentity.Of(symbol)] = symbol;

            if (session.Symbols.TryDefine(symbol, symbol.ScopeKind))
            {
                defined++;
            }
            else if (replace && session.Symbols.TryRedefine(symbol, symbol.ScopeKind))
            {
                // the caller says this module has been re-read, so the newest definition wins: the
                // previous one may have had different locals, a different declared type, or a body
                // this one no longer has. A variable declared as it was keeps what it holds - a shell
                // re-reads the whole module for every line, and a value that did not survive that would
                // not survive to the next line.
                replaced++;
            }
            else
            {
                skipped.Add(symbol.Name);
            }
        }

        return (defined, replaced, merged, skipped);
    }

    private static Func<string, VBType?> TypeResolver(IRuntimeSession session, Uri? moduleUri, HashSet<string> unresolvedTypeNames) => typeName =>
    {
        if (IntrinsicVBTypes.TryResolve(typeName, session.Environment.Is64Bit, out var type))
        {
            return type;
        }

        // the standard library's own declared types are in this session too — the host injects them
        // into every project whether or not a .rdproj mentions the library (RD-VBAL §6.1) — so
        // `As VbDayOfWeek` and `As ErrObject` bind here instead of being reported unresolved. A
        // workspace type may still not be defined yet, since this defines one module at a time, and
        // stays unresolved until the module is read again, or the types are bound (TypeBinding).
        // resolved as seen from the module being defined, not from the global scope: a standard
        // module's members reach the project scope, and the project scope is only an ancestor of a
        // module's own. A request that names no module has no such vantage point, and resolves
        // intrinsics only.
        // the session's own symbols resolve a type name against the symbols it can name alone, whose tree the definitions of variables and procedures leave as
        // it is: every phase of a module would otherwise build the session's whole tree again, to read the types its declarations name.
        if (moduleUri is not null)
        {
            var (names, project) = session.Symbols is SessionSymbols symbols
                ? symbols.TypeNamesSeenFrom(moduleUri)
                : (session.Symbols.Resolver, ProjectVisibility.ProjectOf(session.Symbols, moduleUri));
            if (DeclaredTypes.Resolve(names, typeName, moduleUri, session.Environment.Is64Bit, ProjectVisibility.Instance, project) is { } declared)
            {
                return declared;
            }
        }

        unresolvedTypeNames.Add(typeName);
        return null;
    };

    // a class defined again keeps what it was composed with until it is composed again: its members are bound after the types of every module are declared,
    // and a type of the class is read from the class as the session has it (VBClassType).
    private static Symbol AsComposed(IRuntimeSession session, Symbol name)
        => name is VBClassModuleSymbol next && session.Symbols.TryGetModule(next.Uri, out var existing) && existing is VBClassModuleSymbol composed
            ? next with
            {
                Members = composed.Members,
                DefaultInterfaceMembers = composed.DefaultInterfaceMembers,
                ImplementedInterfaces = composed.ImplementedInterfaces,
                ImplementedInterfaceNames = composed.ImplementedInterfaceNames,
                ImplementedInterfaceLocations = composed.ImplementedInterfaceLocations,
            }
            : name;

    // a module of a project the session's project references (DefineSymbolsParams.Library): every name it declares, under that project's root, beside the
    // session's own modules; a module of the session's own project with the same name keeps the name. Nothing is done by the module's name. Its types are
    // declared, then bound, as a module of the session's own project's are, and its code is loaded once every module is defined: the program calls into it.
    // Of a name declared in several #If branches, the one the module's own project makes live is defined, as its constants say (ProjectConditionalConstants).
    private DefineSymbolsResult DefineLibraryModule(Target target, DefineSymbolsParams request, Dictionary<SymbolTable.SymbolIdentity, Symbol> declarations)
    {
        var session = target.Session;
        if (request.WorkspaceRoot is not { } workspaceRoot || SymbolDescriptorReader.LibraryModuleOf(request) is not { } module)
        {
            return new DefineSymbolsResult();
        }

        // a referenced project's module is of the kind it is sent as too: the one of the other kind goes, and what follows defines this one.
        if (session.Symbols.TryGetModule(module.Uri, out var existing)
            && !TakeKind(target, existing, module, $"{request.Library}.{request.ModuleName}", request.CodeOnly))
        {
            return new DefineSymbolsResult();
        }

        if (request.CodeOnly)
        {
            return new DefineSymbolsResult { CodeErrors = LoadLibraryCode(target, request, module.Uri) };
        }

        var unresolvedTypeNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var resolveType = TypeResolver(session, module.Uri, unresolvedTypeNames);
        var types = request with { Symbols = [.. request.Symbols.Where(IsTypeDeclaration)] };
        var rest = request with { Symbols = [.. request.Symbols.Where(descriptor => !IsTypeDeclaration(descriptor))] };
        var (defined, replaced, merged, skipped) = (0, 0, 0, new List<string>());
        DefineSymbolsParams[] phases = request.DeclareTypesOnly ? [types] : [types, rest];

        // MS-VBAL §3.4.1: of a name declared in several #If branches, the one the module's own project makes live is defined.
        // The module's project is found from the module's symbol (ProjectConditionalConstants), so the module is in the session before its directives
        // are read; what that defines is not defined again by the first phase. Told by identity, as two Uris that
        // differ in their fragment only are equal: a type of the module would be taken for the module, and left out.
        var definedEarly = new HashSet<SemanticId>();
        foreach (var name in ReferencedProjectSymbols.Defined(workspaceRoot, request.Library!, [module], request.LibraryPriority))
        {
            if (session.Symbols.TryDefine(name, name.ScopeKind))
            {
                defined++;
                definedEarly.Add(name.SemanticId);
            }
        }

        ImmutableArray<SourceLocation> deadBranches = request.PrecompilerTriviaJson.Length == 0
            ? []
            : DeadBranchesOf(
                target, PlatformJson.Deserialize<ImmutableArray<RDCore.SDK.Model.AST.Abstract.SyntaxNode>>(request.PrecompilerTriviaJson), module.Uri,
                directives: request.Directives);
        var isDead = DeadTestOf(deadBranches);
        if (request.DeclareTypesOnly)
        {
            TypeBinding.TypesDeclared(session);
        }

        foreach (var phase in phases)
        {
            if (ReferenceEquals(phase, rest))
            {
                BindTypes(session);
            }

            var sites = SymbolDescriptorReader.Read(phase, resolveType).GroupBy(symbol => $"{symbol.Uri}|{KindOf(symbol)}").ToList();
            merged += sites.Sum(group => group.Count() - 1);
            var members = sites
                .Select(group => (Sites: group.ToList(),
                    Primary: group.FirstOrDefault(site => site is WorkspaceSymbol { Definitions.IsDefaultOrEmpty: false }) ?? group.First()))
                .Select(each => isDead is not null && each.Primary is WorkspaceSymbol declared
                    ? LiveDeclarationOf(declared, each.Sites, isDead)
                    : each.Primary)
                .OfType<Symbol>()
                .ToList();

            // the project's symbol is defined with its first module, and stays; the module is defined again with its directives as they are sent. A
            // type is bound once every module's types are declared, which is why the request that binds defines it again. A class's default instance is
            // defined once and stays, as the session's own are (DefineDefaultInstance): it keeps the object it holds.
            var bindsTypes = !request.DeclareTypesOnly && ReferenceEquals(phase, types);
            foreach (var name in ReferencedProjectSymbols.Defined(workspaceRoot, request.Library!, [module, .. members], request.LibraryPriority))
            {
                if (name is not (VBProjectSymbol or VBModuleSymbol or VBPredeclaredInstanceSymbol))
                {
                    declarations[SymbolTable.SymbolIdentity.Of(name)] = name;
                }

                if (ReferenceEquals(phase, phases[0]) && definedEarly.Contains(name.SemanticId))
                {
                    continue;
                }

                if (session.Symbols.TryDefine(name, name.ScopeKind))
                {
                    defined++;
                }
                else if (name is VBProjectSymbol or VBPredeclaredInstanceSymbol)
                {
                    continue;
                }
                else if ((request.Replace || bindsTypes || name is VBModuleSymbol) && session.Symbols.TryRedefine(AsComposed(session, name), name.ScopeKind))
                {
                    replaced++;
                }
                else
                {
                    skipped.Add(name.Name);
                }
            }

            UndefineGone(target, request, module.Uri, declarations, typesOnly: ReferenceEquals(phase, types));
        }

        // what the module declares as its code reads, recorded as a module of the session's own project is (Define).
        if (!request.DeclareTypesOnly)
        {
            target.Image.Declare(module.Uri, declarations.Values.Select(symbol => symbol.Uri.ToString()));
        }

        // MS-VBAL §5.2.4.2: a class is composed from what is defined under it once its members are bound, as one of the session's own project is, so that
        // the members of an object of it, and of its default instance, are bound from the session's code.
        if (!request.DeclareTypesOnly && module is VBClassModuleSymbol)
        {
            _ = session.Symbols.TryComposeClassModule(module.Uri, request.ImplementedInterfaceNames, request.ImplementedInterfaceLocations);
        }

        // a class that is no longer predeclared has no default instance in the session.
        if (module is VBClassModuleSymbol classModule && !classModule.GetProperty(SymbolProperties.PredeclaredId))
        {
            var instance = ReferencedProjectSymbols.DefaultInstanceOf((VBClassModuleSymbol)classModule.With(SymbolProperties.Library, request.Library!));
            _ = session.Symbols.TryUndefine(instance, instance.ScopeKind);
        }

        return new DefineSymbolsResult
        {
            Defined = defined,
            Replaced = replaced,
            Skipped = skipped,
            UnresolvedTypeNames = [.. unresolvedTypeNames],
            MergedDefinitions = merged,
            DeadBranches = deadBranches,
        };
    }

    // what fuses with what: a procedure's headers whatever their kind, and otherwise a symbol of the same type.
    private static string KindOf(Symbol symbol) => symbol is VBProcedureMemberSymbol or VBFunctionMemberSymbol ? "procedure" : symbol.GetType().Name;

    // MS-VBAL §3.4, §5.6.10: the locals of a procedure that the live code declares. A Dim, a Static or a Const of a dead branch is not compiled, and declares
    // nothing; what a name declares that the module or the procedure declares only in #If branches is declared where each of those is dead, and not
    // otherwise (SymbolProperties.UnlessLive). Without the directives, every branch is read as live.
    private static Symbol WithLiveLocals(Symbol symbol, Func<SourceLocation, bool>? isDead)
    {
        static bool IsConditional(BoundTypedSymbol local) => !local.GetProperty(SymbolProperties.UnlessLive).IsDefaultOrEmpty;
        static bool IsDeclaredByAStatement(BoundTypedSymbol local) => local is VBLocalVariableSymbol { DeclaredBy: LocalDeclarationKind.Dim } or VBLocalConstantSymbol;
        bool IsDeclared(BoundTypedSymbol local) => IsConditional(local)
            ? isDead is not null && local.GetProperty(SymbolProperties.UnlessLive).All(isDead)
            : isDead is null || !IsDeclaredByAStatement(local) || local.Location is not { } written || !isDead(written);

        // what is declared is then declared whatever the branches are: the scope of the procedure has it. A name declared in more than one branch arrives
        // once for each, and is declared once: by the first of them that is declared.
        ImmutableArray<BoundTypedSymbol> Live(ImmutableArray<BoundTypedSymbol> locals)
            => [.. locals.Where(IsDeclared).DistinctBy(local => local.Name, StringComparer.OrdinalIgnoreCase)
                .Select(local => IsConditional(local) ? (BoundTypedSymbol)local.With(SymbolProperties.UnlessLive, []) : local)];

        bool IsAsDeclared(ImmutableArray<BoundTypedSymbol> locals)
            => locals.All(local => !IsConditional(local) && IsDeclared(local)) && locals.DistinctBy(local => local.Name, StringComparer.OrdinalIgnoreCase).Count() == locals.Length;

        return symbol switch
        {
            VBProcedureMemberSymbol procedure when !IsAsDeclared(procedure.Locals) => procedure with { Locals = Live(procedure.Locals) },
            VBReturningMemberSymbol returning when !IsAsDeclared(returning.Locals) => returning with { Locals = Live(returning.Locals) },
            _ => symbol,
        };
    }

    // the declaration of the live branch among the sites of one identity (WorkspaceSymbol.LiveDeclaration) - and of a Type, the fields of the live branches, of an
    // Enum, the members of the live branches.
    private static Symbol? LiveDeclarationOf(WorkspaceSymbol primary, List<Symbol> sites, Func<SourceLocation, bool> isDead)
    {
        var live = (primary with { Alternatives = [.. sites.Where(site => !ReferenceEquals(site, primary)).OfType<WorkspaceSymbol>()] }).LiveDeclaration(isDead);
        // a member is written in the document of what it is a member of.
        ImmutableArray<VBTypeMemberSymbol> Live(ImmutableArray<VBTypeMemberSymbol> members)
            => live?.DocumentUri is not { } document ? members
                : [.. members.GroupBy(member => member.Uri.ToString())
                    .Select(sites => sites.FirstOrDefault(member => !isDead(new SourceLocation(document, member.Range)))).OfType<VBTypeMemberSymbol>()];

        return live switch
        {
            VBUserDefinedTypeMemberSymbol type => type with { Members = Live(type.Members) },
            VBEnumMemberSymbol { ResolvedType: VBEnumType enumeration } declared
                => declared with { ResolvedType = (VBEnumType)enumeration.WithMembers(Live(enumeration.Members)) },
            _ => live,
        };
    }

    private ImmutableArray<string> LoadCode(Target target, DefineSymbolsParams request)
    {
        var session = target.Session;
        if (request.ParseResultJson.Length == 0 || ParseOf(request) is not { } parseResult)
        {
            return [];
        }

        if (!session.Symbols.TryGetModule(request.ModuleName, out var module))
        {
            // nothing is loaded by the phase that declares types alone (DefineSymbolsParams.DeclareTypesOnly); any other request that carries a parse
            // and finds no module leaves its code unanalyzed and not run, and is said once, as a module that fails to load is.
            if (!request.DeclareTypesOnly)
            {
                Report(session, request.ModuleName, ["the session has no module of that name, so its code is not analyzed or run"]);
            }

            return [];
        }

        // a UserControl's, a PropertyPage's or a UserDocument's code names the members of the class its designer block names (VBClassModuleSymbol.BaseClass):
        // the project's symbol of the module is made without its source being read, and is given its base class before the code is bound.
        if (module is VBClassModuleSymbol classModule && !Equals(parseResult.Designer?.BaseClass, classModule.BaseClass)
            && session.Symbols.TryRedefine(classModule with { BaseClass = parseResult.Designer?.BaseClass }, classModule.ScopeKind)
            && session.Symbols.TryGetModule(request.ModuleName, out var based))
        {
            module = based;
        }

        return Load(target, request.ModuleName, module, parseResult);
    }

    // a referenced project's module is found by its address: the session's own module of its name is another module.
    private ImmutableArray<string> LoadLibraryCode(Target target, DefineSymbolsParams request, Uri moduleUri)
    {
        if (request.ParseResultJson.Length == 0
            || ParseOf(request) is not { } parseResult
            || !target.Session.Symbols.TryGetModule(moduleUri, out var module))
        {
            return [];
        }

        return Load(target, $"{request.Library}.{request.ModuleName}", module, parseResult);
    }

    // a composed program's machines share the parse: syntax, which nothing changes.
    private ModuleParseResult? ParseOf(DefineSymbolsParams request)
        => Replay is { } replay ? replay.ParseOf(request) : PlatformJson.Deserialize<ModuleParseResult>(request.ParseResultJson);

    private ImmutableArray<string> Load(Target target, string name, VBModuleSymbol module, ModuleParseResult parseResult)
    {
        var errors = new ModuleLoader(target.Session, target.Image, errorDetails) { Checks = Replay is not { IsChecked: true } }.Load(module, parseResult);
        Report(target.Session, name, errors);
        return errors;
    }

    // a module is loaded again at every edit of it: what a load failed with is said once, as long as the next fails with the same, and so is that
    // it loads again.
    private void Report(IRuntimeSession session, string name, IReadOnlyList<string> errors)
    {
        switch (LoadFailuresBySession.GetOrCreateValue(session).Record(name, errors))
        {
            case ModuleLoadChange.Failed:
                foreach (var error in errors)
                {
                    logger.LogWarning("{module} was not loaded: {error}", name, error);
                }
                break;

            case ModuleLoadChange.Recovered:
                logger.LogInformation("{module} loads again.", name);
                break;
        }
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IRuntimeSession, ModuleLoadFailures> LoadFailuresBySession = new();

    // the client's own module, which the project does not list, is a module of the session, of the kind the language server binds it as: a shell's
    // program, in a workspace of its own or in one whose project file could not be read, is a standard module of the runtime session
    // (SymbolSyncService.SyncModuleAsync), whose members are then a module's, and which runs; a document of no project is each of its modules in the session
    // of its implicit project, which lists none (SymbolSyncService.SyncLoneDocumentAsync), and whose code is then loaded and evaluated as a project's is.
    // The project is not changed, and a module of any other name the session does not have is still not found. Nor is one named after the project or a library
    // it references, which the language server refuses to run: the project, the projects it references and its procedural modules are matched in one tier
    // (MS-VBAL §5.6.10), so the name would match twice, and every name qualified by it would be invalid.
    private static bool IsTheClients(IRuntimeSession session, DefineSymbolsParams request)
        => request.SessionModule
            && !string.Equals(request.ModuleName, session.Errors.ProjectName, StringComparison.OrdinalIgnoreCase)
            && !session.References.Any(reference => string.Equals(reference.Name, request.ModuleName, StringComparison.OrdinalIgnoreCase));

    // the module of the session's own project a request is about, of the kind its text makes it now (ModuleKinds.Of), which an edit may have changed since the
    // session was composed; false when the request waits for the program to end (TakeKind).
    private static bool TakeModule(Target target, DefineSymbolsParams request)
    {
        if (request.WorkspaceRoot is not { } workspaceRoot || request.ModuleName.Length == 0)
        {
            return true;
        }

        // the session's own module is found by its address: a referenced project's module of the same name is another module, which the project's own shadows.
        var symbols = target.Session.Symbols;
        var module = ProjectSymbolProvider.ModuleOf(workspaceRoot, request.ModuleName, request.ModuleType);
        if (symbols.TryGetModule(module.Uri, out var existing))
        {
            // the project alone says what a document module is, and the session is composed again when it does.
            var isTheProjects = existing is VBClassModuleSymbol { IsDocument: true }
                || request.ModuleType is RDCore.SDK.Model.AST.Declarations.ModuleType.DocumentModule;
            if (!TakeKind(target, existing, isTheProjects ? existing : module, request.ModuleName, request.CodeOnly))
            {
                return false;
            }
        }
        else if (!IsTheClients(target.Session, request))
        {
            return true;
        }

        if (!request.CodeOnly && !symbols.TryGetModule(module.Uri, out _))
        {
            _ = symbols.TryDefine(module, module.ScopeKind);
        }

        return true;
    }

    // whether a request for a module goes on: the module as the session has it (existing) is of the kind it is sent as (module), or is taken out for the
    // caller to define again as that kind. While a program is in progress the session keeps the module it has, and the request is made again once the program
    // is over (HeldDefinitions.KindHeld). A request for code alone changes no kind: the definition that comes before it does.
    private static bool TakeKind(Target target, VBModuleSymbol existing, VBModuleSymbol module, string name, bool codeOnly)
    {
        var changes = (existing is VBClassModuleSymbol) != (module is VBClassModuleSymbol);
        var waits = changes && target.Session.Symbols.HoldsStoredValues;
        HeldDefinitions.KindHeld(target.Session, name, waits);
        if (changes && !waits && !codeOnly)
        {
            TakeOut(target, existing);
        }

        return !waits;
    }

    // a module that is of another kind now goes with all it declares: a class's members are its objects', and a standard module's are its own.
    private static void TakeOut(Target target, VBModuleSymbol module)
    {
        var session = target.Session;
        if (module is VBClassModuleSymbol classModule)
        {
            // objects of the class may be alive, and no Terminate runs on code that is going: the project is reset, as for a Type given other fields
            // (HeldDefinitions.Release).
            SessionWipe.End(session);

            // the default instance of a class of the session's own project is a global variable, which is not under the module; a referenced project's is.
            if (classModule.GetProperty(SymbolProperties.Library) is null)
            {
                var instance = new VBPredeclaredInstanceSymbol(classModule);
                _ = session.Symbols.TryUndefine(instance, instance.ScopeKind);
            }
        }
        else
        {
            // the activations a stopped program left are of code that is going; what the other modules hold stays.
            SessionWipe.Abandon(session);
        }

        _ = new ModuleUnloader(session, target.Image).Unload(module.Uri);
        _ = session.Symbols.TryUndefine(module, module.ScopeKind);
    }

    // MS-VBAL 5.2.1: the module symbol is composed from the .rdproj without parsing anything, so its
    // Option directives are not known until the language server sends them here. They are what an
    // activation of one of the module's procedures runs under - Option Compare decides how its
    // relational operators compare Strings, Option Base what `Dim a(10)` means - and both were read off
    // a frame that was never given any, so both silently took their default. A class module's are applied
    // as a standard module's are; otherwise its code is checked and runs as if it stated none of them,
    // Option Explicit included.
    private static void ApplyDirectives(IRuntimeSession session, DefineSymbolsParams request)
    {
        if (!session.Symbols.TryGetModule(request.ModuleName, out var module)
            || module.Directives == request.Directives && !(module is VBClassModuleSymbol && AttributesDiffer(module, request.Directives)))
        {
            return;
        }

        // the same undefine/define the Replace path uses: a module symbol allocates no storage of its
        // own, and its members are keyed by their own Uris rather than held by it.
        // A class module's attributes are its properties as well, as the language server's module symbols have them (WorkspaceSymbolResolver.Compose).
        Symbol updated = module with { Directives = request.Directives };
        if (updated is VBClassModuleSymbol)
        {
            updated = updated
                .With(SymbolProperties.PredeclaredId, request.Directives.PredeclaredId)
                .With(SymbolProperties.Creatable, request.Directives.Creatable)
                .With(SymbolProperties.Extensible, request.Directives.Extensible);
        }

        if (session.Symbols.TryUndefine(module, module.ScopeKind))
        {
            session.Symbols.TryDefine(updated, updated.ScopeKind);
        }
    }

    // a class module composed from a project has none of its attributes as properties until it is first defined: VB_Creatable's default is True.
    private static bool AttributesDiffer(Symbol module, ModuleDirectives directives)
        => module.GetProperty(SymbolProperties.PredeclaredId) != directives.PredeclaredId
            || module.GetProperty(SymbolProperties.Creatable) != directives.Creatable
            || module.GetProperty(SymbolProperties.Extensible) != directives.Extensible;

    // the default instance of a predeclared class, defined once: a module defined again - a shell reads its module again for every line - keeps the object
    // its default instance holds, which auto-instantiation makes of the class as it is when it is referred to. A class that is no longer predeclared has none.
    private static void DefineDefaultInstance(IRuntimeSession session, DefineSymbolsParams request)
    {
        if (!session.Symbols.TryGetModule(request.ModuleName, out var module) || module is not VBClassModuleSymbol classModule)
        {
            return;
        }

        var instance = new VBPredeclaredInstanceSymbol(classModule);
        if (request.Directives.PredeclaredId)
        {
            _ = session.Symbols.TryDefine(instance, instance.ScopeKind);
        }
        else
        {
            _ = session.Symbols.TryUndefine(instance, instance.ScopeKind);
        }
    }
}
