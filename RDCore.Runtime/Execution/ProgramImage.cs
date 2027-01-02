using System.Collections;
using System.Collections.Immutable;
using System.Text.Json.Serialization.Metadata;
using RDCore.Runtime.LanguageCore.Instructions;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.SDK.Extensibility.Annotations;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Semantics;
using RDCore.SDK.Semantics.Flags;
using RDCore.SDK.Workspace.Forms;

namespace RDCore.Runtime.Execution;

/// <summary>
/// The code of a session: the lowered body of every procedure of every module that has been loaded into it, keyed by the
/// <see cref="Symbol.SemanticId"/> of the procedure it is the body of.
/// </summary>
/// <remarks>
/// What lets a procedure call another whichever module declares it, and an object of a class run the members of its
/// class: the invoker looks a callee's body up here at call time, so a module loaded after the one that calls it is
/// reached all the same. Loading is by module, and replaces: a module that is read again takes the place of what it
/// was, and a procedure it no longer declares is gone with it.
/// <para>
/// Reads see a consistent snapshot and never block; loads are serialized.
/// </para>
/// </remarks>
public sealed class ProgramImage : IReadOnlyDictionary<SemanticId, InstructionList>
{
    private readonly object _loading = new();
    private volatile ImmutableDictionary<SemanticId, InstructionList> _procedures = ImmutableDictionary<SemanticId, InstructionList>.Empty;
    private ImmutableDictionary<string, ImmutableArray<SemanticId>> _modules = ImmutableDictionary<string, ImmutableArray<SemanticId>>.Empty;

    // what the code of a module that a run loaded was loaded from, by the module's address: a hash of the request and the version of the symbols before the load.
    private ImmutableDictionary<string, (string Request, int Version)> _loadedFrom = ImmutableDictionary<string, (string, int)>.Empty;

    private volatile ImmutableDictionary<string, FormDescriptor> _forms = ImmutableDictionary.Create<string, FormDescriptor>(StringComparer.Ordinal);

    // the identities of what each module declared when it was last defined, by the module's.
    private volatile ImmutableDictionary<string, ImmutableHashSet<string>> _declared = ImmutableDictionary<string, ImmutableHashSet<string>>.Empty;

    // the symbols the definitions of each module defined that the session still has, by the module's: what its next definition is told apart from.
    private ImmutableDictionary<string, ImmutableArray<Symbol>> _defined = ImmutableDictionary<string, ImmutableArray<Symbol>>.Empty;

    /// <summary>
    /// What the semantic analysis pass found out about the code of the session: the model of each module, as of the last time it was loaded.
    /// </summary>
    public SemanticModelStore Semantics { get; } = new();

    /// <summary>
    /// What compiles the procedures of the image to IL, when the session runs compiled code.
    /// </summary>
    internal Compiled.ProcedureCompiler Compiler { get; } = new();

    /// <summary>
    /// Raised when a procedure of the image could not be compiled because the compiler failed: the procedure runs in the interpreter, and whoever hosts the
    /// session logs the failure.
    /// </summary>
    public event Action<VBTypeMemberSymbol, Exception>? CompilationRefused
    {
        add => Compiler.Refused += value;
        remove => Compiler.Refused -= value;
    }

    /// <summary>
    /// How long compiling the procedures of the image to IL took, all told: each was compiled at its first call, or after its first calls when it has no loop.
    /// </summary>
    public TimeSpan CompilationTime => Compiler.Elapsed;

    /// <summary>
    /// How the procedures of the image that are compiled made their calls, all told: of compiled procedures through their typed entries (direct), and
    /// through the invoker (indirect).
    /// </summary>
    public (long Direct, long Indirect) CompiledCalls
    {
        get
        {
            var bodies = Compiler.Results.Select(result => result.Result.Body).OfType<Compiled.CompiledBody>().ToList();
            return (bodies.Sum(body => body.DirectCalls), bodies.Sum(body => body.IndirectCalls));
        }
    }

    /// <summary>
    /// What the designers of the session's forms declare, by the address of the form's module (its <see cref="Uri.AbsoluteUri"/>, which holds its name): what
    /// a form is created from - its state, its caption, where it starts up - when the program first uses it. A referenced project's module of a form's name is
    /// another module.
    /// </summary>
    public IReadOnlyDictionary<string, FormDescriptor> Forms => _forms;

    /// <summary>
    /// What gives the pictures that a form of the session names by the path of their files, when the form is made: of its module's address, and of what its
    /// designer declares. <see langword="null"/> in a session that makes no form.
    /// </summary>
    public Func<Uri, FormDescriptor, IReadOnlyList<RDCore.External.Forms.FormPicture>>? FormPictures { get; set; }

    /// <summary>
    /// Keeps what a form module's designer declares, replacing what was kept for it before; a module that is no form is forgotten as one.
    /// </summary>
    /// <param name="module">The <see cref="Symbol.Uri"/> of the module.</param>
    /// <param name="designer">What its designer declares; <see langword="null"/> for a module that is no form.</param>
    public void DefineForm(Uri module, FormDescriptor? designer)
    {
        ArgumentNullException.ThrowIfNull(module);
        lock (_loading)
        {
            _forms = designer is null ? _forms.Remove(module.AbsoluteUri) : _forms.SetItem(module.AbsoluteUri, designer);
        }
    }

    /// <summary>
    /// Loads the procedures of a module, replacing every one that was loaded for it before.
    /// </summary>
    /// <param name="moduleUri">The <see cref="Symbol.Uri"/> of the module symbol the procedures are declared by.</param>
    /// <param name="procedures">Each procedure's body, keyed by the procedure's symbol.</param>
    public void Load(Uri moduleUri, IEnumerable<KeyValuePair<SemanticId, InstructionList>> procedures) => Load(moduleUri, procedures, from: null);

    // from is what the procedures were made from, when the next run may ask for the same again (ModuleLoader.LoadUnlessLoaded).
    internal void Load(Uri moduleUri, IEnumerable<KeyValuePair<SemanticId, InstructionList>> procedures, (string Request, int Version)? from)
    {
        var loaded = procedures.ToList();
        lock (_loading)
        {
            var image = _procedures;
            if (_modules.TryGetValue(moduleUri.AbsoluteUri, out var previous))
            {
                image = image.RemoveRange(previous);
            }

            _procedures = image.SetItems(loaded);
            _modules = _modules.SetItem(moduleUri.AbsoluteUri, [.. loaded.Select(procedure => procedure.Key)]);
            _loadedFrom = from is { } source ? _loadedFrom.SetItem(moduleUri.AbsoluteUri, source) : _loadedFrom.Remove(moduleUri.AbsoluteUri);
        }
    }

    internal bool IsLoadedFrom(Uri moduleUri, (string Request, int Version) source)
    {
        lock (_loading)
        {
            return _loadedFrom.TryGetValue(moduleUri.AbsoluteUri, out var loaded) && loaded == source;
        }
    }

    // a load starts: one that fails keeps the code the module had, but not the rest of what was made with it (its form, its model).
    internal void ForgetLoadedFrom(Uri moduleUri)
    {
        lock (_loading)
        {
            _loadedFrom = _loadedFrom.Remove(moduleUri.AbsoluteUri);
        }
    }

    /// <summary>
    /// Removes every procedure that was loaded for a module.
    /// </summary>
    /// <returns><see langword="false"/> if nothing was loaded for it.</returns>
    public bool Unload(Uri moduleUri)
    {
        lock (_loading)
        {
            _declared = _declared.Remove(moduleUri.AbsoluteUri);
            _defined = _defined.Remove(moduleUri.AbsoluteUri);
            _loadedFrom = _loadedFrom.Remove(moduleUri.AbsoluteUri);
            if (!_modules.TryGetValue(moduleUri.AbsoluteUri, out var previous))
            {
                return false;
            }

            _procedures = _procedures.RemoveRange(previous);
            _modules = _modules.Remove(moduleUri.AbsoluteUri);
            return true;
        }
    }

    // what the image has of a module: what its definitions declared and defined, and its procedures with the request they were loaded from, when a run loaded
    // them against the symbols of this version: null otherwise.
    internal sealed record class ModuleCode(
        ImmutableHashSet<string>? Declared, ImmutableArray<Symbol> Defined, string? Request, ImmutableArray<KeyValuePair<SemanticId, InstructionList>> Procedures);

    internal ModuleCode CodeOf(Uri moduleUri, int version)
    {
        lock (_loading)
        {
            var key = moduleUri.AbsoluteUri;
            var request = _loadedFrom.TryGetValue(key, out var from) && from.Version == version ? from.Request : null;
            return new ModuleCode(_declared.GetValueOrDefault(key), DefinedIn(moduleUri), request,
                request is null ? [] : [.. _modules[key].Select(procedure => KeyValuePair.Create(procedure, _procedures[procedure]))]);
        }
    }

    // gives a module back what the image had of it (CodeOf), now that the symbols are those of this version.
    internal void Restore(Uri moduleUri, ModuleCode code, int version)
    {
        lock (_loading)
        {
            if (code.Declared is { } declared)
            {
                _declared = _declared.SetItem(moduleUri.AbsoluteUri, declared);
            }

            Define(moduleUri, code.Defined);
            if (code.Request is { } request)
            {
                Load(moduleUri, code.Procedures, (request, version));
            }
        }
    }

    /// <summary>
    /// Records what a module declares as its code now reads: the declarations its definition defined.
    /// </summary>
    /// <remarks>
    /// The session may have more: a name an earlier definition declared stays defined in the module of a shell's program, and in any module until the program in
    /// progress is over (<see cref="ModuleUnloader"/>). What the code of the module declares is this.
    /// </remarks>
    /// <param name="moduleUri">The <see cref="Symbol.Uri"/> of the module symbol.</param>
    /// <param name="declarations">The <see cref="Symbol.Uri"/> of each declaration the definition defined.</param>
    public void Declare(Uri moduleUri, IEnumerable<string> declarations)
    {
        lock (_loading)
        {
            _declared = _declared.SetItem(moduleUri.AbsoluteUri, [.. declarations]);
        }
    }

    // the symbols the definitions of a module defined that the session still has; none for a module that was not defined.
    internal ImmutableArray<Symbol> DefinedIn(Uri moduleUri)
    {
        lock (_loading)
        {
            return _defined.TryGetValue(moduleUri.AbsoluteUri, out var defined) ? defined : [];
        }
    }

    internal void Define(Uri moduleUri, ImmutableArray<Symbol> defined)
    {
        lock (_loading)
        {
            _defined = _defined.SetItem(moduleUri.AbsoluteUri, defined);
        }
    }

    /// <summary>
    /// The members of a module that its code declares: of the session's members of the module, those its last definition declared (<see cref="Declare"/>).
    /// </summary>
    /// <param name="session">The session the module is defined in.</param>
    /// <param name="moduleUri">The <see cref="Symbol.Uri"/> of the module symbol.</param>
    /// <returns>The members; every member the session has of the module when no definition of it was recorded.</returns>
    public IReadOnlyList<VBTypeMemberSymbol> MembersOf(IRuntimeSession session, Uri moduleUri) => MembersOf(session, moduleUri, _declared);

    private static IReadOnlyList<VBTypeMemberSymbol> MembersOf(
        IRuntimeSession session, Uri moduleUri, ImmutableDictionary<string, ImmutableHashSet<string>> declarations)
    {
        var members = session.Symbols.MembersOf(moduleUri);
        return declarations.TryGetValue(moduleUri.AbsoluteUri, out var declared)
            ? [.. members.Where(member => declared.Contains(member.Uri.ToString()))]
            : members;
    }

    // whether the code of a member's module, as it was last defined, declares the member: one that only an earlier definition declared stays defined in the
    // session (Declare).
    internal bool Declares(Symbol member)
        => !_declared.TryGetValue(member.ParentUri.AbsoluteUri, out var declared) || declared.Contains(member.Uri.ToString());

    /// <summary>
    /// A module's model with each <c>Declare</c> of it whose library the session's execution policy trusts, and whose calls a program run in its own process
    /// would make in the external host all the same, with the reason (<see cref="RDCore.SDK.Semantics.ModuleSemanticModel.TrustedDeclaresKeptExternal"/>).
    /// </summary>
    /// <param name="session">The session the module is defined in.</param>
    /// <param name="model">The model of a module of this image.</param>
    /// <returns>The model, unchanged where the module declares no trusted library, or where the program would call its trusted libraries in process.</returns>
    public RDCore.SDK.Semantics.ModuleSemanticModel WithTrustedDeclaresKeptExternal(IRuntimeSession session, RDCore.SDK.Semantics.ModuleSemanticModel model)
        => External.Native.SessionTrustedLibraries.WithTrustedDeclaresKeptExternal(session, this, MembersOf(session, model.Module), model);

    /// <summary>
    /// The model of every module whose code has been analyzed, with the references to a declaration that only the modules of the session's project can refer
    /// to counted over all of them (<see cref="SemanticModelStore.AcrossProject"/>).
    /// </summary>
    /// <param name="session">The session the modules are defined in.</param>
    /// <param name="annotations">The annotations the platform's extensions declare; none when omitted.</param>
    /// <param name="modules">
    /// The modules whose models are asked for, by their <see cref="Symbol.Uri"/>; every module's when omitted. One that has no model is left out. The references are
    /// counted over all of the project's modules either way.
    /// </param>
    /// <remarks>
    /// The project is counted once, and again when a symbol of the session, what a module declares or which models are stored changes, or a call gives another
    /// session or other annotations. Symbols that don't say when they change are counted at each call. The facts that come of evaluating the code are those the
    /// models have at the call.
    /// </remarks>
    public IReadOnlyCollection<ModuleSemanticModel> ModelsAcrossProject(
        IRuntimeSession session, AnnotationCatalogue? annotations = null, IReadOnlyCollection<Uri>? modules = null)
    {
        ArgumentNullException.ThrowIfNull(session);

        SemanticModelStore.State state;
        ProjectCount count;
        // requests that arrive together wait for one count. Nothing here takes another lock of the image or of its models, nor waits for an evaluation.
        lock (_counting)
        {
            // each is read once, before anything is counted: where one changes while the project is counted, the next call finds another, and counts again.
            state = Semantics.Current;
            var declared = _declared;
            var version = (session.Symbols as SessionSymbols)?.Version;
            if (_projectCount is { } kept && version == kept.Version && state.Stores == kept.Stores
                && ReferenceEquals(session, kept.Session) && ReferenceEquals(declared, kept.Declared) && ReferenceEquals(annotations, kept.Annotations))
            {
                count = kept;
            }
            else
            {
                count = new ProjectCount(session, version ?? 0, state.Stores, declared, annotations, CountsOf(state, session, declared, annotations));
                // symbols that don't say when they change are counted at each call.
                _projectCount = version is null ? null : count;
            }
        }

        return [.. (modules is null ? state.Models.Keys : modules.Select(module => module.AbsoluteUri).Where(state.Models.ContainsKey))
            .Select(module => state.Models[module].Model with
            {
                Declarations = count.Modules[module].Declarations,
                Class = count.Modules[module].Class,
            })];
    }

    // what counting over the project changes of each model, by the address of its module.
    private static Dictionary<string, (ImmutableArray<DeclarationFact> Declarations, ClassModuleSemanticFlags? Class)> CountsOf(
        SemanticModelStore.State state, IRuntimeSession session, ImmutableDictionary<string, ImmutableHashSet<string>> declared,
        AnnotationCatalogue? annotations)
    {
        List<VBModuleSymbol> project = [.. session.Symbols.ScopeOf(StaticSymbol.GlobalUri)?.Declarations.OfType<VBModuleSymbol>()
            .Where(module => module.GetProperty(SymbolProperties.Library) is null) ?? []];
        // a program's Public members are counted, and a library's count as used by the projects that reference it. A member an extension calls by an
        // annotation it declares as an entry point is said to be one.
        return SemanticModelStore.AcrossProject(
                state, project, MemberRoles.EntryPointOf(session, project), session.Build?.IsLibrary == true,
                module => MembersOf(session, module.Uri, declared), annotations)
            .ToDictionary(model => model.Module.AbsoluteUri, model => (DeclarationUsage.WithDeclaredClasses(
                    model.Declarations, DeclarationUsage.DeclaredBy(MembersOf(session, model.Module, declared)),
                    type => session.Symbols.TryGetModule(type.Symbol.Uri, out var found) ? found as VBClassModuleSymbol : null), model.Class),
                StringComparer.Ordinal);
    }

    // the counts of a project, and what they were made from: the session, whose build does not change, and the version of its symbols; the models, by how many
    // were stored or removed; what the modules declare; and the annotations. They stand while each is the one a call finds.
    private sealed record class ProjectCount(
        IRuntimeSession Session, int Version, int Stores, ImmutableDictionary<string, ImmutableHashSet<string>> Declared, AnnotationCatalogue? Annotations,
        Dictionary<string, (ImmutableArray<DeclarationFact> Declarations, ClassModuleSemanticFlags? Class)> Modules);

    private readonly Lock _counting = new();
    private ProjectCount? _projectCount;

    /// <summary>
    /// Whether anything has been loaded for a module.
    /// </summary>
    public bool IsLoaded(Uri moduleUri) => _modules.ContainsKey(moduleUri.AbsoluteUri);

    /// <summary>
    /// The bodies of the procedures that were loaded for a module.
    /// </summary>
    /// <param name="moduleUri">The <see cref="Symbol.Uri"/> of the module symbol.</param>
    /// <returns>None when nothing has been loaded for it.</returns>
    public IReadOnlyList<InstructionList> BodiesOf(Uri moduleUri)
    {
        ImmutableDictionary<SemanticId, InstructionList> procedures;
        ImmutableDictionary<string, ImmutableArray<SemanticId>> modules;
        lock (_loading)
        {
            (procedures, modules) = (_procedures, _modules);
        }

        return modules.TryGetValue(moduleUri.AbsoluteUri, out var keys) ? [.. keys.Select(key => procedures[key])] : [];
    }

    /// <summary>
    /// What the code of each module is, as a value that is the same for the same code: two images with the same fingerprint of a module run the same program
    /// for that module, and one that differs does not.
    /// </summary>
    /// <returns>A hash of the lowered procedures of each module that is loaded, by the address of the module.</returns>
    /// <remarks>
    /// A program that waits at a <c>Stop</c> is resumed only on the code it was suspended with. The fingerprint is taken when it stops and again when it is
    /// asked to go on: what the analysis pass loaded meanwhile is of no matter if the code came out the same, and is the next run's if it did not.
    /// <para>
    /// The locations of the code are not part of it: a blank line inserted above a procedure, or a comment edited, leaves the program the same program. What the
    /// program reports from then on is a place in the source as it was when the code was loaded.
    /// </para>
    /// </remarks>
    public ImmutableDictionary<string, string> Fingerprints()
    {
        ImmutableDictionary<SemanticId, InstructionList> procedures;
        ImmutableDictionary<string, ImmutableArray<SemanticId>> modules;
        lock (_loading)
        {
            (procedures, modules) = (_procedures, _modules);
        }

        var fingerprints = ImmutableDictionary.CreateBuilder<string, string>();
        foreach (var (module, keys) in modules)
        {
            using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
            foreach (var key in keys.OrderBy(key => key.ToString(), StringComparer.Ordinal))
            {
                Append(hash, key.ToString());
                Append(hash, FingerprintOf(procedures[key]));
            }

            fingerprints[module] = Convert.ToHexString(hash.GetHashAndReset());
        }

        return fingerprints.ToImmutable();
    }

    /// <summary>
    /// What the code of each procedure is, as <see cref="Fingerprints"/> says it of each module.
    /// </summary>
    /// <returns>A hash of the lowered body of each procedure that is loaded, by the address of the procedure.</returns>
    /// <remarks>
    /// A program that waits is resumed on the procedures it was suspended with: one that was added since is no change to a program that could not have called it
    /// (the immediate statement typed at a break is one, and so is a procedure typed in while it waits), and one that is changed or gone is.
    /// </remarks>
    public ImmutableDictionary<string, string> ProcedureFingerprints()
    {
        ImmutableDictionary<SemanticId, InstructionList> procedures;
        lock (_loading)
        {
            procedures = _procedures;
        }

        return procedures.ToImmutableDictionary(procedure => procedure.Key.ToString(), procedure => FingerprintOf(procedure.Value));
    }

    private static string FingerprintOf(InstructionList body)
    {
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        foreach (var instruction in body.Items)
        {
            Append(hash, $"{instruction.Offset}|{instruction.Kind}|{instruction.Target}|{string.Join(',', instruction.Targets)}|{instruction.Else}|{instruction.End}|{instruction.Matching}|{instruction.EnclosingWith}");
            if (instruction.Node is { } node)
            {
                Append(hash, System.Text.Json.JsonSerializer.Serialize<RDCore.SDK.Model.AST.Abstract.SyntaxNode>(node, RDCore.SDK.Model.AST.Abstract.SyntaxNodeJson.LocationFreeOptions));
            }
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static void Append(System.Security.Cryptography.IncrementalHash hash, string text)
        => hash.AppendData(System.Text.Encoding.UTF8.GetBytes(text + "\n"));

    /// <inheritdoc/>
    public InstructionList this[SemanticId key] => _procedures[key];

    /// <inheritdoc/>
    public IEnumerable<SemanticId> Keys => _procedures.Keys;

    /// <inheritdoc/>
    public IEnumerable<InstructionList> Values => _procedures.Values;

    /// <inheritdoc/>
    public int Count => _procedures.Count;

    /// <inheritdoc/>
    public bool ContainsKey(SemanticId key) => _procedures.ContainsKey(key);

    /// <inheritdoc/>
    public bool TryGetValue(SemanticId key, out InstructionList value) => _procedures.TryGetValue(key, out value!);

    // the procedures as the last load left them: a load replaces the map, so a body found in this one is the body for as long as it is the image's.
    internal ImmutableDictionary<SemanticId, InstructionList> Procedures => _procedures;

    /// <inheritdoc/>
    public IEnumerator<KeyValuePair<SemanticId, InstructionList>> GetEnumerator() => _procedures.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
