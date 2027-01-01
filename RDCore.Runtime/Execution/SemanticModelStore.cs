using System.Collections.Immutable;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.Runtime.Semantics.Precompiler;
using RDCore.SDK.Extensibility.Annotations;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Platform;
using RDCore.SDK.Semantics;
using RDCore.SDK.Semantics.Facts;

namespace RDCore.Runtime.Execution;

/// <summary>
/// What the semantic analysis pass found out about the modules of a session: the model of each module as of the last time its code was loaded.
/// </summary>
/// <remarks>
/// <para>
/// The model of a module is kept whether or not its code could be loaded: what is wrong with it is what a diagnostics extension is asking after. A
/// module that is loaded again takes the place of its model. Reads see a consistent snapshot and never block.
/// </para>
/// <para>
/// A model is stored as soon as the static pass has made it, and the facts that come of evaluating the code (<see cref="ProcedureSemanticModel.Runtime"/>) are
/// added to it when they are ready: they take longer, and what is ready is not made to wait for what is not. The store owns that evaluation. A module that is
/// loaded again, or removed, stops the one that was running for it, and an evaluation that finishes after its model was replaced is dropped: its facts are of
/// code that is no longer there.
/// </para>
/// </remarks>
public sealed class SemanticModelStore
{
    private readonly object _storing = new();
    private volatile State _state = new(ImmutableDictionary<string, Stored>.Empty, 0);
    private readonly Dictionary<string, Evaluation> _evaluations = [];

    // a module's model, the facts of the expressions of its declarations that the model was made with, the names its excluded #If branches write, the
    // platforms each of its positions is compiled on, the names its code accesses late, the names its procedures not fully analyzed write, what its calls
    // do with the arguments they take by reference, and its members with the declarations their annotations are written above: they are read together,
    // from one snapshot.
    internal sealed record Stored(
        ModuleSemanticModel Model, ModuleDeclarationFacts? Declarations, IReadOnlySet<string>? ExcludedBranchNames, ModulePlatforms? Platforms,
        LateBoundNames? LateBound, IReadOnlySet<string>? UnanalyzedNames, ByRefArguments? ByRefArguments,
        AnnotatedMembers? Annotated, IReadOnlySet<string>? ImplementedInExcludedBranches);

    // the models as they are at one moment, by the address of their module, and how many times one was stored or removed until then. The facts that come of
    // evaluating a module's code are added to its model without a count: AcrossProject reads none of them.
    internal sealed record State(ImmutableDictionary<string, Stored> Models, int Stores);

    /// <summary>
    /// The models as they are now, for a caller that reads them more than once.
    /// </summary>
    internal State Current => _state;

    private sealed record Evaluation(CancellationTokenSource Cancellation, Task Completion);

    private readonly Func<Action, CancellationToken, Task> _start;

    /// <summary>
    /// A store whose evaluations run on <see cref="LargeStackThread"/>.
    /// </summary>
    public SemanticModelStore()
        : this(LargeStackThread.Start)
    {
    }

    // what starts an evaluation: LargeStackThread, or the same on threads a test counts itself.
    internal SemanticModelStore(Func<Action, CancellationToken, Task> start) => _start = start;

    /// <summary>
    /// Keeps a module's model, replacing the one it had.
    /// </summary>
    /// <param name="model">The model of a module.</param>
    public void Store(ModuleSemanticModel model) => Store(model, evaluate: null);

    /// <summary>
    /// Keeps a module's model, replacing the one it had, and has the facts of its code evaluated in the background.
    /// </summary>
    /// <param name="model">The model of a module, as the static pass made it.</param>
    /// <param name="evaluate">
    /// Finds the facts of the procedures of the module, by their <see cref="Symbol.SemanticId"/>; <see langword="null"/> when there is nothing to
    /// evaluate. It runs on another thread, at most once (an evaluation still waiting for a thread when the module is stored again or removed never runs),
    /// and is given the token that stops it: it reads nothing that the thread that stored the model goes on changing.
    /// </param>
    /// <param name="declarations">
    /// The facts of the expressions in the module's declarations (the value of a constant, the bounds of an array) that the model was made with;
    /// <see langword="null"/> when the module has none to give. <see cref="AcrossProject"/> counts the references they make.
    /// </param>
    /// <param name="excludedBranchNames">
    /// The names that the module's excluded <c>#If</c> branches write (<see cref="ExcludedBranchNames"/>); <see langword="null"/> when it has none.
    /// <see cref="AcrossProject"/> states no count for a declaration of one of these names.
    /// </param>
    /// <param name="platforms">
    /// The platforms each position of the module is compiled on, which the calls it makes of a <c>Declare</c>'d procedure are stated with
    /// (<see cref="WithNativeCalls"/>); <see langword="null"/> when they are not known, and its calls are not stated.
    /// </param>
    /// <param name="lateBound">
    /// The names of the members that the module's code accesses late, and whether it calls <c>CallByName</c> (<see cref="LateBoundNames"/>);
    /// <see langword="null"/> when they are not known. <see cref="AcrossProject"/> counts no member of a class of a program that code may reach this way.
    /// </param>
    /// <param name="unanalyzedNames">
    /// The names that the module's procedures that were not fully analyzed write (<see cref="DeclarationUsage.NamesIn"/>), empty when every one was;
    /// <see langword="null"/> when they are not known. <see cref="AcrossProject"/> states no count for a declaration of one of these names, and none at all
    /// while a module that has such a procedure has no names stated.
    /// </param>
    /// <param name="byRefArguments">
    /// What the calls of the module's code do with the arguments they take by reference (<see cref="DeclarationUsage.ArgumentsOf"/>);
    /// <see langword="null"/> when that is not known. <see cref="AcrossProject"/> follows them from module to module into the procedures of the project's
    /// standard modules as well (<see cref="ByRefArguments.Flow"/>).
    /// </param>
    /// <param name="annotated">
    /// The members of the module, each with the declaration its annotations are written above; <see langword="null"/> when that is not known.
    /// <see cref="AcrossProject"/> says which members an extension calls from outside the project by them.
    /// </param>
    /// <param name="implementedInExcludedBranches">
    /// The classes, by their address, that the module's <c>Implements</c> directives of excluded <c>#If</c> branches name; <see langword="null"/> when there
    /// is none.
    /// </param>
    public void Store(
        ModuleSemanticModel model, Func<CancellationToken, ImmutableDictionary<SemanticId, RuntimeFacts>>? evaluate, ModuleDeclarationFacts? declarations = null,
        IReadOnlySet<string>? excludedBranchNames = null, ModulePlatforms? platforms = null, LateBoundNames? lateBound = null,
        IReadOnlySet<string>? unanalyzedNames = null, ByRefArguments? byRefArguments = null,
        AnnotatedMembers? annotated = null, IReadOnlySet<string>? implementedInExcludedBranches = null)
    {
        lock (_storing)
        {
            var key = model.Module.AbsoluteUri;
            var stored = new Stored(model, declarations, excludedBranchNames, platforms, lateBound, unanalyzedNames, byRefArguments, annotated,
                implementedInExcludedBranches);
            _state = new State(_state.Models.SetItem(key, stored), _state.Stores + 1);
            Stop(key);

            if (evaluate is not null)
            {
                var cancellation = new CancellationTokenSource();
                // the code is evaluated as a program runs it, on a thread whose stack has room for its deepest expression. An evaluation stopped before one is
                // free never runs; either way what is waited for is that it is over, and not how.
                var evaluation = _start(() => Complete(key, model, evaluate, cancellation.Token), cancellation.Token);
                _evaluations[key] = new Evaluation(cancellation,
                    evaluation.ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default));
            }
        }
    }

    // the facts are added to the model they were evaluated for, and to no other: a model that has been replaced is of code that is not there any more.
    private void Complete(string key, ModuleSemanticModel model, Func<CancellationToken, ImmutableDictionary<SemanticId, RuntimeFacts>> evaluate, CancellationToken token)
    {
        ImmutableDictionary<SemanticId, RuntimeFacts> facts;
        try
        {
            facts = evaluate(token);
        }
        catch (Exception)
        {
            // stopped, or a defect of the evaluation: either way there are no facts to add, and the model says what it always said, that the code has not been
            // evaluated (ProcedureSemanticModel.Runtime is null). Nothing is made up for it.
            return;
        }

        lock (_storing)
        {
            var state = _state;
            if (!state.Models.TryGetValue(key, out var current) || !ReferenceEquals(current.Model, model) || token.IsCancellationRequested)
            {
                return;
            }

            // the first of the declarations that repeat one another is the one whose code the session has.
            var attached = new HashSet<SemanticId>();
            _state = state with
            {
                Models = state.Models.SetItem(key, current with
                {
                    Model = model with
                    {
                        Procedures = [.. model.Procedures.Select(procedure =>
                            facts.TryGetValue(procedure.Procedure, out var found) && attached.Add(procedure.Procedure) ? procedure with { Runtime = found } : procedure)],
                    },
                }),
            };
            _evaluations.Remove(key);
        }
    }

    // called with the lock held.
    private void Stop(string key)
    {
        if (_evaluations.Remove(key, out var running))
        {
            running.Cancellation.Cancel();
        }
    }

    /// <summary>
    /// Stops the evaluation of every module's code: what the session they were evaluated for asks of them is over. The models stay as they are, and a model
    /// whose evaluation is stopped says that its code was not evaluated.
    /// </summary>
    public void StopEvaluations()
    {
        lock (_storing)
        {
            foreach (var key in _evaluations.Keys.ToList())
            {
                Stop(key);
            }
        }
    }

    /// <summary>
    /// Forgets a module's model, and stops the evaluation of its code.
    /// </summary>
    /// <param name="module">The <see cref="RDCore.SDK.Model.Symbols.Abstract.Symbol.Uri"/> of the module.</param>
    /// <returns><see langword="false"/> if the module had none.</returns>
    public bool Remove(Uri module)
    {
        lock (_storing)
        {
            Stop(module.AbsoluteUri);
            var found = _state.Models.ContainsKey(module.AbsoluteUri);
            _state = new State(_state.Models.Remove(module.AbsoluteUri), _state.Stores + 1);
            return found;
        }
    }

    // what is stored of a module, once its code is evaluated; null before that, or when nothing is stored.
    internal Stored? EvaluatedOf(Uri module)
    {
        lock (_storing)
        {
            return _evaluations.ContainsKey(module.AbsoluteUri) ? null : _state.Models.GetValueOrDefault(module.AbsoluteUri);
        }
    }

    // stores again what was stored of a module that was removed since.
    internal void Restore(Stored stored)
    {
        lock (_storing)
        {
            _state = new State(_state.Models.SetItem(stored.Model.Module.AbsoluteUri, stored), _state.Stores + 1);
        }
    }

    /// <summary>
    /// A module's model with the platforms of each call it makes of a procedure a <c>Declare</c> statement declares (<see cref="ExpressionFact.NativeCall"/>):
    /// where the call is compiled, and where the procedure is declared, as the model of the module that declares it says now.
    /// </summary>
    /// <param name="model">The model of a module of this store.</param>
    /// <returns>
    /// The model, its calls stated where the platforms of both the call and the procedure are known: those of the module the call is in were stored with it,
    /// and the procedure's <see cref="DeclarationFact.CompiledOn"/> is stated.
    /// </returns>
    /// <remarks>
    /// Joined when it is read, not when the module is loaded: the module that declares the procedure can be loaded again on its own, and its calls are then
    /// of the procedure as it is declared now.
    /// </remarks>
    public ModuleSemanticModel WithNativeCalls(ModuleSemanticModel model)
    {
        var state = _state;
        if (!state.Models.TryGetValue(model.Module.AbsoluteUri, out var stored) || stored.Platforms is not { } platforms)
        {
            return model;
        }

        var declared = NativeDeclarationsOf(state);
        if (declared.Count == 0)
        {
            return model;
        }

        return model with
        {
            Procedures = [.. model.Procedures.Select(procedure =>
            {
                var calls = procedure.Expressions
                    .Where(entry => entry.Value.Binding is { } binding && declared.ContainsKey(binding))
                    .Select(entry => (entry.Key, Fact: entry.Value, Call: platforms.At(entry.Value.Location)))
                    .Where(call => call.Call is not null)
                    .Select(call => (call.Key, call.Fact, call.Call, Declared: declared[call.Fact.Binding!.Value]))
                    .Select(call => KeyValuePair.Create(call.Key,
                        call.Fact with { NativeCall = new NativeCallPlatforms(call.Call!.Value, call.Declared.All, call.Declared.ByStatement) }))
                    .ToList();
                return calls.Count == 0 ? procedure : procedure with { Expressions = procedure.Expressions.SetItems(calls) };
            })],
        };
    }

    // the procedures the Declare statements of the models declare, each with the platforms it is compiled on, and how many models had been stored or removed when
    // they were listed: they stand until another is.
    private sealed record class NativeDeclarations(
        int Stores, Dictionary<SemanticId, (CompiledPlatforms All, ImmutableArray<CompiledPlatforms> ByStatement)> Declared);

    private volatile NativeDeclarations? _native;

    private Dictionary<SemanticId, (CompiledPlatforms All, ImmutableArray<CompiledPlatforms> ByStatement)> NativeDeclarationsOf(State state)
    {
        if (_native is { } kept && kept.Stores == state.Stores)
        {
            return kept.Declared;
        }

        var declared = new Dictionary<SemanticId, (CompiledPlatforms All, ImmutableArray<CompiledPlatforms> ByStatement)>();
        foreach (var fact in state.Models.Values.SelectMany(module => module.Model.Declarations))
        {
            if (fact.CompiledOn is { } compiledOn)
            {
                declared.TryAdd(fact.Symbol, (compiledOn, fact.StatementsCompiledOn));
            }
        }

        _native = new NativeDeclarations(state.Stores, declared);
        return declared;
    }

    /// <summary>
    /// The model of a module, if its code has been analyzed.
    /// </summary>
    /// <param name="module">The <see cref="RDCore.SDK.Model.Symbols.Abstract.Symbol.Uri"/> of the module.</param>
    /// <param name="model">The model.</param>
    public bool TryGet(Uri module, out ModuleSemanticModel model)
    {
        var found = _state.Models.TryGetValue(module.AbsoluteUri, out var stored);
        model = stored?.Model!;
        return found;
    }

    /// <summary>
    /// The model of every module whose code has been analyzed.
    /// </summary>
    public IReadOnlyCollection<ModuleSemanticModel> All => _state.Models.Values.Select(stored => stored.Model).ToList();

    /// <summary>
    /// The model of every module whose code has been analyzed, with the references to a declaration that only the modules of a project can refer to
    /// counted over all of them.
    /// </summary>
    /// <param name="state">The models, as they were at one moment (<see cref="Current"/>).</param>
    /// <param name="project">The modules of the project.</param>
    /// <param name="entryPoint">The procedure a run of the project starts with, whose declaration is said to be its entry point; none when omitted.</param>
    /// <param name="isLibrary">
    /// Whether the project is a library, whose members that a referencing project can use count as used by one; <see langword="false"/> when omitted.
    /// </param>
    /// <param name="membersOf">The members of a module, as the session's symbols have them; the module symbol's own when omitted.</param>
    /// <param name="annotations">
    /// The annotations the platform's extensions declare: a member that an annotation declared as an entry point annotates is called from outside the
    /// project (<see cref="AnnotatedMembers.EntryPoints"/>). None is when omitted.
    /// </param>
    /// <remarks>
    /// The models and the facts of the expressions in their declarations are read from one snapshot. See <see cref="DeclarationUsage.AcrossProject"/>.
    /// </remarks>
    internal static IReadOnlyCollection<ModuleSemanticModel> AcrossProject(
        State state, IEnumerable<VBModuleSymbol> project, SemanticId? entryPoint = null, bool isLibrary = false,
        Func<VBModuleSymbol, IEnumerable<VBTypeMemberSymbol>>? membersOf = null, AnnotationCatalogue? annotations = null)
    {
        var snapshot = state.Models.Values.ToList();
        var called = annotations is null
            ? null
            : snapshot.Where(stored => stored.Annotated is not null).SelectMany(stored => stored.Annotated!.EntryPoints(annotations)).ToHashSet();
        var declarations = snapshot.Where(stored => stored.Declarations is not null)
            .ToImmutableDictionary(stored => stored.Model.Module.AbsoluteUri, stored => stored.Declarations!, StringComparer.Ordinal);
        var excluded = snapshot.Where(stored => stored.ExcludedBranchNames is { Count: > 0 })
            .ToImmutableDictionary(stored => stored.Model.Module.AbsoluteUri, stored => stored.ExcludedBranchNames!, StringComparer.Ordinal);
        var lateBound = snapshot.Where(stored => stored.LateBound is not null)
            .ToImmutableDictionary(stored => stored.Model.Module.AbsoluteUri, stored => stored.LateBound!, StringComparer.Ordinal);
        var unanalyzed = snapshot.Where(stored => stored.UnanalyzedNames is not null)
            .ToImmutableDictionary(stored => stored.Model.Module.AbsoluteUri, stored => stored.UnanalyzedNames!, StringComparer.Ordinal);
        var byRefArguments = snapshot.Where(stored => stored.ByRefArguments is not null)
            .ToImmutableDictionary(stored => stored.Model.Module.AbsoluteUri, stored => stored.ByRefArguments!, StringComparer.Ordinal);
        return DeclarationUsage.AcrossProject(
            [.. snapshot.Select(stored => stored.Model)], declarations, project, excluded, entryPoint, isLibrary, lateBound, membersOf, unanalyzed,
            byRefArguments, called,
            snapshot.SelectMany(stored => stored.ImplementedInExcludedBranches ?? (IEnumerable<string>)[]).ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>
    /// Waits until the facts of the code of a module have been evaluated, or there is nothing left to wait for.
    /// </summary>
    /// <param name="module">The <see cref="RDCore.SDK.Model.Symbols.Abstract.Symbol.Uri"/> of the module.</param>
    /// <param name="token">Stops the wait, and not the evaluation.</param>
    /// <remarks>
    /// A module that is loaded again while this waits is waited for again: what the caller asked after is the module as it is when the wait is over. It is
    /// over as well when the evaluation was stopped or failed, and then the model has no facts of the code (<see cref="ProcedureSemanticModel.Runtime"/>).
    /// </remarks>
    public async Task WhenEvaluatedAsync(Uri module, CancellationToken token = default)
    {
        var key = module.AbsoluteUri;
        while (PendingEvaluationAsync(key) is { } pending)
        {
            await pending.WaitAsync(token).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Waits until the facts of the code of every module have been evaluated.
    /// </summary>
    /// <param name="token">Stops the wait, and not the evaluations.</param>
    public async Task WhenAllEvaluatedAsync(CancellationToken token = default)
    {
        while (true)
        {
            Task[] pending;
            lock (_storing)
            {
                pending = [.. _evaluations.Values.Where(evaluation => !evaluation.Completion.IsCompleted).Select(evaluation => evaluation.Completion)];
            }

            if (pending.Length == 0)
            {
                return;
            }

            await Task.WhenAll(pending).WaitAsync(token).ConfigureAwait(false);
        }
    }

    // the evaluation of a module that is still running; one that has finished has taken itself out.
    private Task? PendingEvaluationAsync(string key)
    {
        lock (_storing)
        {
            return _evaluations.TryGetValue(key, out var evaluation) && !evaluation.Completion.IsCompleted ? evaluation.Completion : null;
        }
    }
}
