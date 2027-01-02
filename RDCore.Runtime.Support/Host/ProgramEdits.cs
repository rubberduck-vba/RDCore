using System.Collections.Immutable;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.External.Native;
using RDCore.Runtime.Execution.Frames;
using RDCore.Runtime.LanguageCore.Instructions;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.Symbols;

namespace RDCore.Runtime.Support.Host;

/// <summary>
/// Why an edit made while a program waits is not applied to it: not applied to a program that waits yet, or not applicable at all. An edit that is applied
/// (the program reads it afresh where it next uses it) is no <see cref="ProgramEdit"/>.
/// </summary>
internal enum ProgramEditKind
{
    /// <summary>Applying it is correct, but not done to a program that waits yet: the program is not resumed on it.</summary>
    NotYet,

    /// <summary>Applying it can't be made correct: the program is not resumed on it, and picks it up when it is run again.</summary>
    Restart,

    /// <summary>The code no longer compiles: there is no program to resume on.</summary>
    DoesNotCompile,
}

/// <summary>
/// An edit made while a program waits that is not applied to it: what was edited, and why.
/// </summary>
/// <param name="Name">What was edited, as the user names it.</param>
/// <param name="Kind">What it is to the program.</param>
/// <param name="Reason">Why, in the user's words.</param>
/// <param name="Module">The module it is in, as the host addresses it.</param>
/// <param name="Range">Where the edited declaration is now; none for the module as a whole, or a declaration that is gone.</param>
internal sealed record class ProgramEdit(string Name, ProgramEditKind Kind, string Reason, Uri? Module = null, SourceRange? Range = null);

/// <summary>
/// The code and the declarations a program was suspended with, and what was edited since: each procedure's lowered body, each module's declarations as the
/// host defined them, the procedures the program is in.
/// </summary>
internal sealed class ProgramEdits
{
    private readonly ImmutableDictionary<string, string> _bodies;
    private readonly ImmutableDictionary<string, Declaration> _declarations;
    private readonly ImmutableDictionary<string, string> _procedures;
    private readonly ImmutableDictionary<string, ModuleText> _modules;
    private readonly ImmutableHashSet<string> _active;

    // how many variables had had their value reset by a definition when the program was suspended: any reset after is a value the program would go on
    // without.
    private int _reset;

    // a declaration of a module, by what it is and where: its whole text, its signature less its locals, its locals, and whether its module is a class.
    private sealed record class Declaration(string Name, SymbolDescriptorKind Kind, SymbolDescriptor Descriptor, string Whole, string Signature,
        ImmutableArray<LocalDescriptor> Locals, bool InClass, Uri Module, SourceRange Range);

    // what a module says of itself, apart from its members: its options, and what a class implements and raises.
    private sealed record class ModuleText(string Options, string? Interface, int Base);

    private ProgramEdits(ImmutableDictionary<string, string> bodies, ImmutableDictionary<string, Declaration> declarations,
        ImmutableDictionary<string, string> procedures, ImmutableDictionary<string, ModuleText> modules, ImmutableHashSet<string> active)
        => (_bodies, _declarations, _procedures, _modules, _active) = (bodies, declarations, procedures, modules, active);

    /// <summary>What the program of <paramref name="session"/> is, as it waits.</summary>
    public static ProgramEdits Of(IRuntimeSession session, ProgramImage image)
    {
        var declarations = ImmutableDictionary.CreateBuilder<string, Declaration>();
        var procedures = ImmutableDictionary.CreateBuilder<string, string>();
        var modules = ImmutableDictionary.CreateBuilder<string, ModuleText>();
        foreach (var module in session.Symbols.Scopes.Global.Declarations.OfType<VBModuleSymbol>().Where(module => module.GetProperty(SymbolProperties.Library) is null))
        {
            var inClass = module is VBClassModuleSymbol;
            modules[module.Uri.AbsoluteUri] = TextOf(module);
            var declared = session.Symbols.DeclaredIn(module.Uri).ToList();
            foreach (var descriptor in SymbolDescriptorProjector.Project(declared, module.Uri))
            {
                // a procedure's signature is what its frame's arguments and result are laid out by: not its locals, nor its own constants, whose values its
                // code reads (Classify).
                var signature = IsProcedure(descriptor.Kind) ? descriptor with { Locals = [], Constants = [] } : descriptor with { Locals = [] };
                declarations[KeyOf(module.Uri, descriptor)] = new Declaration(
                    $"{module.Name}.{descriptor.Name}", descriptor.Kind, descriptor, Text(descriptor), Text(signature), descriptor.Locals,
                    inClass, module.Uri, descriptor.Range);
            }

            // each procedure's body, by the identity its fingerprint is keyed by, to its declaration: a Property Get, Let and Set are one name and three bodies.
            foreach (var procedure in declared.OfType<VBTypeMemberSymbol>())
            {
                if (SymbolDescriptorProjector.Project([procedure], module.Uri).FirstOrDefault() is { } descriptor && IsProcedure(descriptor.Kind))
                {
                    procedures[procedure.SemanticId.ToString()] = KeyOf(module.Uri, descriptor);
                }
            }
        }

        // the procedures with an activation on the stack, by the identity of their bodies: what the program is in the middle of.
        var active = ImmutableHashSet.CreateBuilder<string>();
        foreach (var frame in session.CallStack.Frames.OfType<CallStackFrame>())
        {
            if (frame.Procedure is { } procedure)
            {
                _ = active.Add(procedure.SemanticId.ToString());
            }
        }

        return new ProgramEdits(image.ProcedureFingerprints(), declarations.ToImmutable(), procedures.ToImmutable(), modules.ToImmutable(), active.ToImmutable())
        {
            _reset = session.Symbols.ValuesReset.Count,
        };
    }

    /// <summary>
    /// What was edited since the program was suspended with what <paramref name="suspended"/> says that is not applied to it, and why. The program is resumed
    /// only when there is none.
    /// </summary>
    public static IReadOnlyList<ProgramEdit> Since(ProgramEdits suspended, IRuntimeSession session, ProgramImage image)
    {
        var now = Of(session, image);
        var edits = new List<ProgramEdit>();
        var frames = session.CallStack.Frames.OfType<CallStackFrame>().Where(frame => frame.Procedure is not null).ToList();

        // the declarations of the procedures the program is in.
        var activeDeclarations = suspended._active.Select(id => suspended._procedures.GetValueOrDefault(id)).OfType<string>().ToHashSet();

        // the names the code of each frame reads: a constant folded into it keeps the value it had when the activation began. A name its procedure declares
        // for itself - a parameter, a local - is not the module's.
        var framesRead = frames.Select(frame => ReadBy(frame, suspended)).ToList();

        foreach (var key in suspended._declarations.Keys.Union(now._declarations.Keys))
        {
            var before = suspended._declarations.GetValueOrDefault(key);
            var after = now._declarations.GetValueOrDefault(key);
            if (before?.Whole == after?.Whole)
            {
                continue;
            }

            if (Classify(before, after, activeDeclarations.Contains(key), suspended, activeDeclarations, framesRead) is { } edit)
            {
                edits.Add(edit);
            }
        }

        // a procedure the program is in, whose code was edited or whose lines moved: each of its activations goes on in the edited body from where it is,
        // unless where it is was edited.
        foreach (var (frame, body, alignment, waits) in Rebasings(session, image))
        {
            if (frame.WhyNotRebased(body, alignment, waits) is not { } refusal)
            {
                continue;
            }

            var declared = now._procedures.GetValueOrDefault(frame.Procedure!.SemanticId.ToString()) is { } key ? now._declarations.GetValueOrDefault(key) : null;
            var name = declared?.Name ?? NameOf(frame.Procedure.SemanticId.ToString());
            if (!edits.Any(edit => edit.Name == name))
            {
                var (kind, reason) = refusal switch
                {
                    FrameRebaseRefusal.CallChanged => (ProgramEditKind.Restart, Resources.Host_Edit_CallOfAnActiveProcedure),
                    FrameRebaseRefusal.InTheMiddleOfAHeader => (ProgramEditKind.NotYet, Resources.Host_Edit_HeaderOfAnActiveProcedure),
                    FrameRebaseRefusal.BlockChanged => (ProgramEditKind.Restart, Resources.Host_Edit_BlockOfAnActiveProcedure),
                    FrameRebaseRefusal.FaultChanged => (ProgramEditKind.Restart, Resources.Host_Edit_FaultOfAnActiveProcedure),
                    FrameRebaseRefusal.Uncertain => (ProgramEditKind.NotYet, alignment.IsPartial
                        ? Resources.Host_Edit_TooLargeToPlaceInAnActiveProcedure
                        : Resources.Host_Edit_UncertainInAnActiveProcedure),
                    _ => (ProgramEditKind.Restart, Resources.Host_Edit_HandlerOfAnActiveProcedure),
                };
                edits.Add(new ProgramEdit(name, kind, reason, declared?.Module, declared?.Range));
            }
        }

        // an edited procedure whose code gives an address of the session's own, in a session whose trusted libraries run in the process that runs the program:
        // they could be given it, and could not read it (SessionTrustedLibraries).
        if (SessionTrustedLibraries.RunInProcess(session))
        {
            foreach (var body in image)
            {
                var id = body.Key.ToString();
                if (suspended._bodies.GetValueOrDefault(id) == now._bodies.GetValueOrDefault(id))
                {
                    continue;
                }

                var declared = now._procedures.GetValueOrDefault(id) is { } key ? now._declarations.GetValueOrDefault(key) : null;
                var name = declared?.Name ?? NameOf(id);
                if (!edits.Any(edit => edit.Name == name) && SessionTrustedLibraries.FirstSiteIn(session, [body]) is { } site)
                {
                    var reason = string.Format(Resources.Host_Edit_GivesAnAddress, site);
                    edits.Add(new ProgramEdit(name, ProgramEditKind.Restart, reason, declared?.Module, declared?.Range));
                }
            }

            // a Declare of what the settings do not trust or the policy refuses, which an edit added or made callable (a procedure added to a module that
            // held one no code could call): the handles of its library would cross between the two processes, as at the start of a run
            // (ProgramExecution.StartAsync). The chain was empty when the session was decided, so each declaration added or edited since is listed. The
            // host keeps a declaration taken out of a module until the program is over, so taking it back out does not clear it before the program is run again.
            if (SessionTrustedLibraries.ChainOf(session, image.Keys) is [var untrusted, ..])
            {
                var reason = string.Format(Resources.Host_Edit_DeclaresUntrusted, untrusted);
                foreach (var declared in now._declarations
                    .Where(entry => suspended._declarations.GetValueOrDefault(entry.Key)?.Whole != entry.Value.Whole)
                    .Select(entry => entry.Value)
                    .Where(declared => !edits.Any(edit => edit.Name == declared.Name)))
                {
                    edits.Add(new ProgramEdit(declared.Name, ProgramEditKind.Restart, reason, declared.Module, declared.Range));
                }
            }
        }

        // a module's options are read by its code as it is lowered: afresh at the next call, but not by a procedure the program is in. What a class implements
        // or raises is what its objects are dispatched through.
        foreach (var (module, text) in suspended._modules)
        {
            if (!now._modules.TryGetValue(module, out var current) || current == text)
            {
                continue;
            }

            if (current.Interface != text.Interface)
            {
                edits.Add(new ProgramEdit(NameOf(module), ProgramEditKind.Restart, Resources.Host_Edit_ClassInterface, new Uri(module)));
            }
            else if (activeDeclarations.Any(key => key.StartsWith(module + "|", StringComparison.Ordinal)))
            {
                edits.Add(new ProgramEdit(NameOf(module), ProgramEditKind.NotYet, Resources.Host_Edit_OptionOfAnActiveModule, new Uri(module)));
            }
            else if (current.Base != text.Base && HoldsArraysOfItsBase(suspended, module))
            {
                // an array the module holds that was declared with no lower bound has the one the Option Base it was declared under gave it.
                edits.Add(new ProgramEdit(NameOf(module), ProgramEditKind.Restart, Resources.Host_Edit_OptionBaseOfStoredArrays, new Uri(module)));
            }
        }

        // a body changed under the same declaration is read at its next call. One the program is in that is still loaded is its activations' to go on in,
        // above; one that is gone has no code for them to go on in. A line typed at a shell's prompt is run as a procedure of the program's module that the
        // program's document never had: an edit of the document does not remove it, and it goes on in the code it was run as.
        foreach (var procedure in suspended._bodies.Keys.Where(procedure => suspended._active.Contains(procedure) && !suspended.IsOfNoDocument(procedure)))
        {
            var declared = now._procedures.GetValueOrDefault(procedure) is { } key ? now._declarations.GetValueOrDefault(key) : null;
            var name = declared?.Name ?? NameOf(procedure);
            if (!now._bodies.ContainsKey(procedure) && !edits.Any(edit => edit.Name == name))
            {
                edits.Add(new ProgramEdit(name, ProgramEditKind.Restart, Resources.Host_Edit_ActiveProcedureRemoved, declared?.Module, declared?.Range));
            }
        }

        // a module variable given another type, or a Type given other fields, while the program is in progress is held as it was - the variable with its value,
        // the Type with the fields its values are laid out by - and is declared as edited when the program is over. Its declaration reads as it was, which
        // is why it is said here; the edit taken back drops the hold, and the program goes on. A Static is no symbol of its own that a definition replaces:
        // its storage is kept as it is, and a Static retyped is said by its procedure (Classify).
        foreach (var definition in session.Symbols.HeldDefinitions.Where(held => held is not VBUserDefinedTypeFieldSymbol))
        {
            var name = NameOfHeld(definition);
            if (!edits.Any(edit => edit.Name == name))
            {
                var reason = definition is VBUserDefinedTypeMemberSymbol ? Resources.Host_Edit_TypeHeldUntilRun : Resources.Host_Edit_HeldUntilRun;
                edits.Add(new ProgramEdit(name, ProgramEditKind.Restart, reason, definition.ParentUri, RangeOf(definition)));
            }
        }

        // a variable whose value a definition reset since the program was suspended: the edit that did it may be taken back, and the value is still gone.
        foreach (var reset in session.Symbols.ValuesReset.Skip(suspended._reset))
        {
            var name = $"{NameOf(reset.ParentUri.AbsoluteUri)}.{reset.Name}";
            if (!edits.Any(edit => edit.Name == name))
            {
                edits.Add(new ProgramEdit(name, ProgramEditKind.Restart, Resources.Host_Edit_ValueReset, reset.ParentUri));
            }
        }

        // the code a module was last loaded with did not compile: its old bodies are still loaded, and resuming would run them. One loaded while a variable is
        // held was checked against the variable as it was, not as edited: the hold is what is said of it, above, and it is lowered again when the program
        // is over (HeldDefinitions).
        foreach (var module in now._modules.Keys)
        {
            if (image.IsLoaded(new Uri(module)) && image.Semantics.TryGet(new Uri(module), out var model) && !model.IsValid
                && !HeldDefinitions.LoweredUnderAHold(session, NameOf(module)))
            {
                var first = model.CompileErrors.FirstOrDefault();
                edits.Add(new ProgramEdit(NameOf(module), ProgramEditKind.DoesNotCompile, string.Format(Resources.Host_Edit_DoesNotCompile, first?.Description ?? string.Empty),
                    new Uri(module), first?.Location.Range));
            }
        }

        // a module whose code failed to load since - a syntax error refuses it - was not loaded at all: the code it had is still loaded, or none, if it is new,
        // and resuming would run that, or call what is not there. Nothing of the project runs while it does not load.
        foreach (var (failed, errors) in HeldDefinitions.ModulesThatFailedToLoad(session))
        {
            if (!edits.Any(edit => edit.Kind is ProgramEditKind.DoesNotCompile && string.Equals(edit.Name, failed, StringComparison.OrdinalIgnoreCase)))
            {
                var module = now._modules.Keys.FirstOrDefault(key => string.Equals(NameOf(key), failed, StringComparison.OrdinalIgnoreCase));
                edits.Add(new ProgramEdit(failed, ProgramEditKind.DoesNotCompile, string.Format(Resources.Host_Edit_DoesNotCompile, errors.FirstOrDefault() ?? string.Empty),
                    module is null ? null : new Uri(module)));
            }
        }

        // a module the project gained while the program waits is not of the program: its code is not loaded, and resuming would call what is not there. It is
        // defined once the program is over (HeldDefinitions.Release); taken out again, the program goes on without it, as it ran.
        foreach (var added in HeldDefinitions.AddedWhileTheProgramIsInProgress(session))
        {
            edits.Add(new ProgramEdit(added, ProgramEditKind.Restart, Resources.Host_Edit_ModuleAdded));
        }

        // a module that became a class module, or stopped being one, is in the program as it was, and is what it is now once the program is over.
        foreach (var module in HeldDefinitions.KindsHeld(session))
        {
            edits.Add(new ProgramEdit(module, ProgramEditKind.Restart, Resources.Host_Edit_ModuleKind));
        }

        // in the order they are in the code, whatever order the declarations were found in.
        return [.. edits.OrderBy(edit => edit.Module?.AbsoluteUri, StringComparer.Ordinal).ThenBy(edit => edit.Range?.Start.Line ?? -1)
            .ThenBy(edit => edit.Name, StringComparer.Ordinal)];
    }

    /// <summary>
    /// Moves each activation of a procedure whose body was edited, or loaded again, into its body as it now is: what resuming the program, stepping it or
    /// moving its point of execution does first, once nothing edited is refused (<see cref="Since"/>).
    /// </summary>
    public static void Rebase(IRuntimeSession session, ProgramImage image)
    {
        foreach (var (frame, body, alignment, waits) in Rebasings(session, image).ToList())
        {
            // a local the edit added to the procedure is the activation's from now on, at its default; one it removed is held until the activation returns,
            // with nothing naming it.
            if (frame.TryRebase(body, alignment, waits) && CurrentProcedureOf(session, frame) is { } procedure)
            {
                _ = RuntimeProcedureInvoker.DeclareAddedLocals(session, frame, procedure, goesOn: true);
            }
        }

        // an object the program holds has the fields its class was given.
        _ = session.Symbols.ExtendLiveInstances();
    }

    // how many requests defined symbols or loaded code in a session, and how many had when its activations were last given what the code declares.
    private sealed class Edits
    {
        public int Made;
        public int PreparedAt;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IRuntimeSession, Edits> EditsBySession = new();

    /// <summary>
    /// A request defined symbols or loaded code in <paramref name="session"/>: what its procedures declare may have changed.
    /// </summary>
    public static void Edited(IRuntimeSession session) => _ = Interlocked.Increment(ref EditsBySession.GetOrCreateValue(session).Made);

    /// <summary>
    /// Gives the activations of the program that waits the locals an edit added to their procedures, and the objects it holds the fields their classes were
    /// given, before a statement typed at the stop runs: what the statement names, the code as edited declares. A local the activation holds already is kept
    /// as it is - one the edit removed or gave another type too - so that an edit taken back before the program goes on loses nothing; what the program goes
    /// on with is laid out when it goes on (<see cref="Rebase"/>). Done once for the edits made since it was last done.
    /// </summary>
    public static void Prepare(IRuntimeSession session)
    {
        var edits = EditsBySession.GetOrCreateValue(session);
        var made = Volatile.Read(ref edits.Made);
        if (made != edits.PreparedAt)
        {
            edits.PreparedAt = made;
            foreach (var frame in session.CallStack.Frames.OfType<CallStackFrame>())
            {
                if (frame.Procedure is not null && CurrentProcedureOf(session, frame) is { } procedure)
                {
                    _ = RuntimeProcedureInvoker.DeclareAddedLocals(session, frame, procedure, goesOn: false);
                }
            }
        }

        _ = session.Symbols.ExtendLiveInstances();
    }

    // whether a procedure was run from no document: it is written at the address of its module, and not in a file (WorkspaceSymbol.DocumentUri).
    private bool IsOfNoDocument(string procedure)
        => _procedures.GetValueOrDefault(procedure) is { } key && _declarations.GetValueOrDefault(key) is { } declared
            && declared.Descriptor.DocumentUri?.AbsoluteUri == declared.Module.AbsoluteUri;

    // the procedure an activation is of, as the session defines it now.
    internal static VBTypeMemberSymbol? CurrentProcedureOf(IRuntimeSession session, CallStackFrame frame)
        => session.Symbols.MembersOf(frame.Procedure!.ParentUri).FirstOrDefault(member => member.SemanticId == frame.Procedure.SemanticId);

    // the activations whose procedure's body is not the one they run - edited, or its module loaded again - each with that body, how the two align, and
    // whether it is the activation the program waits in.
    private static IEnumerable<(CallStackFrame Frame, InstructionList Body, InstructionAlignment Alignment, bool Waits)> Rebasings(IRuntimeSession session, ProgramImage image)
    {
        var current = session.CallStack.Current;
        foreach (var frame in session.CallStack.Frames.OfType<CallStackFrame>())
        {
            if (frame is { Procedure: { } procedure, Body: { } body } && image.TryGetValue(procedure.SemanticId, out var now) && !ReferenceEquals(now, body))
            {
                yield return (frame, now, AlignmentOf(body, now), ReferenceEquals(frame, current));
            }
        }
    }

    // a body and its edited body are aligned once, however often what was edited is asked: by each edit status, and again by the resume.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<InstructionList, Aligned> Alignments = new();

    private sealed record class Aligned(InstructionList Edited, InstructionAlignment Alignment);

    private static InstructionAlignment AlignmentOf(InstructionList body, InstructionList edited)
    {
        if (Alignments.TryGetValue(body, out var aligned) && ReferenceEquals(aligned.Edited, edited))
        {
            return aligned.Alignment;
        }

        var alignment = InstructionAlignment.Of(body, edited);
        Alignments.AddOrUpdate(body, new Aligned(edited, alignment));
        return alignment;
    }

    // whether the module holds a fixed-size array a dimension of which was declared with no lower bound: a module variable, or a Static of its procedures.
    // A field of a Type is not one: Option Base does not apply to it.
    private static bool HoldsArraysOfItsBase(ProgramEdits suspended, string module)
    {
        static bool Unbased(ArrayDescriptor? array) => array is { IsFixedSize: true } && array.Bounds.Any(bound => bound.Lower is null);

        return suspended._declarations.Values.Where(declaration => declaration.Module.AbsoluteUri == module).Any(declaration
            => (declaration.Kind == SymbolDescriptorKind.ModuleField && Unbased(declaration.Descriptor.Array))
            || declaration.Locals.Any(local => local.IsStatic && Unbased(local.Array)));
    }

    private static IReadOnlySet<string> ReadBy(CallStackFrame frame, ProgramEdits suspended)
    {
        var read = new HashSet<string>(frame.Body is { } body ? body.Items.Select(item => item.Node).OfType<SyntaxNode>().SelectMany(NamesIn) : [], StringComparer.OrdinalIgnoreCase);
        if (suspended._procedures.GetValueOrDefault(frame.Procedure!.SemanticId.ToString()) is { } key && suspended._declarations.GetValueOrDefault(key) is { } declared)
        {
            read.ExceptWith(declared.Descriptor.Parameters.Select(parameter => parameter.Name));
            read.ExceptWith(declared.Locals.Select(local => local.Name));
        }

        return read;
    }

    // why an edited declaration is not applied to the program; none when it is.
    private static ProgramEdit? Classify(Declaration? before, Declaration? after, bool active, ProgramEdits suspended,
        IReadOnlySet<string> activeDeclarations, IReadOnlyList<IReadOnlySet<string>> framesRead)
    {
        var name = (after ?? before)!.Name;
        var kind = (after ?? before)!.Kind;
        ProgramEdit Edit(ProgramEditKind editKind, string reason) => new(name, editKind, reason, (after ?? before)!.Module, after?.Range);

        // added: nothing running holds it. A field of a class is given to the objects the program holds, at its default, when it goes on (Rebase).
        if (before is null)
        {
            return null;
        }

        // removed: its storage goes, and code that still names it does not compile. A procedure the program is in can't go, nor a field of a class whose objects
        // the program may hold. The host keeps a declaration that is removed until the program is over, so a removal is seen here only where the snapshot
        // reads it as gone: a field of a class removed that way stays a field of the class, and code that names it runs.
        if (after is null)
        {
            return active ? Edit(ProgramEditKind.Restart, Resources.Host_Edit_ActiveProcedureRemoved)
                : kind == SymbolDescriptorKind.ModuleField && before.InClass ? Edit(ProgramEditKind.Restart, Resources.Host_Edit_StoredValue)
                : null;
        }

        if (IsProcedure(kind))
        {
            // what the frame's arguments and result are laid out by.
            if (active && before.Signature != after.Signature)
            {
                return Edit(ProgramEditKind.Restart, Resources.Host_Edit_SignatureOfAnActiveProcedure);
            }

            // a Static keeps its storage, of the type it had; a local of the frame keeps its value, of the type it had.
            foreach (var local in before.Locals)
            {
                var edited = after.Locals.FirstOrDefault(other => string.Equals(other.Name, local.Name, StringComparison.OrdinalIgnoreCase));
                var same = edited is not null && Text(edited) == Text(local);
                if (local.IsStatic && !same)
                {
                    return Edit(ProgramEditKind.Restart, Resources.Host_Edit_StoredValue);
                }

                if (active && edited is not null && !same)
                {
                    return Edit(ProgramEditKind.Restart, Resources.Host_Edit_LocalOfAnActiveProcedure);
                }
            }

            // a constant of the procedure, revalued: its frame's code was lowered with the value folded in.
            if (active && !before.Descriptor.Constants.Select(Text).SequenceEqual(after.Descriptor.Constants.Select(Text)))
            {
                return Edit(ProgramEditKind.NotYet, Resources.Host_Edit_ValueAnActiveProcedureRead);
            }

            // a local added is declared on each frame of the procedure at its default when the program goes on, and one removed is held until the frame
            // returns (Rebase). Its code is the bodies' to say, and its signature is as it was.
            return null;
        }

        switch (kind)
        {
            // a variable holds a value, of the type it was declared with.
            case SymbolDescriptorKind.ModuleField:
                return Edit(ProgramEditKind.Restart, Resources.Host_Edit_StoredValue);

            // the values of a Type the program holds have the fields they were made with: a Type edited while the program is in progress is held as it was,
            // and said as held (above). One that reads as edited all the same was replaced under the program.
            case SymbolDescriptorKind.UserDefinedType:
                return Edit(ProgramEditKind.Restart, Resources.Host_Edit_StoredValue);

            case SymbolDescriptorKind.Event:
                return Edit(ProgramEditKind.Restart, Resources.Host_Edit_ClassInterface);

            // a value revalued is read afresh where it is next used - except where it sizes what the program holds, and where a frame already read it.
            case SymbolDescriptorKind.ModuleConstant or SymbolDescriptorKind.Enum:
                return Revalued(before, after, Edit, suspended, activeDeclarations, framesRead);

            default:
                return null;
        }
    }

    // a constant, or the members of an Enum, given other values.
    private static ProgramEdit? Revalued(Declaration before, Declaration after, Func<ProgramEditKind, string, ProgramEdit> edit, ProgramEdits suspended,
        IReadOnlySet<string> activeDeclarations, IReadOnlyList<IReadOnlySet<string>> framesRead)
    {
        // the names whose value changed: the constant's, or the members of the Enum from the first one edited on - one given no value of its own is one more
        // than the member before it - and every constant written in terms of one of them, which changed with it.
        var (old, edited) = (before.Descriptor.Members, after.Descriptor.Members);
        var first = Enumerable.Range(0, Math.Max(old.Length, edited.Length))
            .FirstOrDefault(index => index >= old.Length || index >= edited.Length || Text(old[index]) != Text(edited[index]), -1);
        var names = ValuedWith(before.Kind == SymbolDescriptorKind.Enum
            ? first < 0 ? [] : old.Skip(first).Concat(edited.Skip(first)).Select(member => member.Name)
            : [before.Descriptor.Name], suspended);

        // what sizes stored data: the bounds of a module variable's array, or of a Static's, or a field of a Type; a fixed-length String of them; and the
        // locals of a procedure the program is in.
        foreach (var declaration in suspended._declarations.Values)
        {
            var sizing = declaration.Kind is SymbolDescriptorKind.ModuleField or SymbolDescriptorKind.UserDefinedType
                ? SizedWith(declaration.Descriptor)
                : declaration.Locals.Where(local => local.IsStatic || activeDeclarations.Contains(KeyOfDeclaration(declaration))).SelectMany(local => SizedWith(local.Array, local.FixedLengthName));
            if (sizing.Any(names.Contains))
            {
                return edit(ProgramEditKind.Restart, Resources.Host_Edit_ValueThatSizesStoredData);
            }
        }

        // a frame's code was lowered with the value folded in: it goes on with the value it read.
        return framesRead.Any(read => read.Overlaps(names))
            ? edit(ProgramEditKind.NotYet, Resources.Host_Edit_ValueAnActiveProcedureRead)
            : null;
    }

    // the names of the constants given, and of every constant whose value is written in terms of one of them, however indirectly: Const M = N + 1 has another
    // value when N has. A name is a name in any module: a constant of another module that shares it is taken as changed too, which refuses, and never runs
    // a program on a value it did not get.
    private static HashSet<string> ValuedWith(IEnumerable<string> changed, ProgramEdits suspended)
    {
        var names = new HashSet<string>(changed, StringComparer.OrdinalIgnoreCase);
        var constants = suspended._declarations.Values.SelectMany(declaration => declaration.Kind switch
        {
            SymbolDescriptorKind.Enum => declaration.Descriptor.Members.Select(member => (member.Name, Value: member.EnumValue?.BaseValue)),
            _ => declaration.Descriptor.Constants.Select(constant => (constant.Name, constant.Value)),
        }).Where(constant => constant.Value is not null).Select(constant => (constant.Name, Reads: NamesIn(constant.Value!).ToList())).ToList();

        for (var grew = true; grew;)
        {
            grew = false;
            foreach (var (name, reads) in constants)
            {
                if (!names.Contains(name) && reads.Any(names.Contains))
                {
                    grew = names.Add(name);
                }
            }
        }

        return names;
    }

    // the names a declaration and its fields are sized with: those its array bounds are written in terms of, and the constant a fixed-length String of
    // them is the length of.
    private static IEnumerable<string> SizedWith(SymbolDescriptor descriptor)
        => SizedWith(descriptor.Array, descriptor.FixedLengthName).Concat(descriptor.Members.SelectMany(SizedWith));

    private static IEnumerable<string> SizedWith(ArrayDescriptor? array, string? fixedLengthName)
        => (array?.Bounds ?? []).SelectMany(bound => new[] { bound.Lower, bound.Upper }).OfType<ExpressionNode>().SelectMany(NamesIn)
            .Concat(fixedLengthName is { } name ? [name] : []);

    // the names an expression or a statement refers to by name: not a string that spells one, nor the member of an object that has one.
    private static IEnumerable<string> NamesIn(SyntaxNode node)
        => node.Descendants().Prepend(node).OfType<SimpleNameExpressionNode>().Select(name => name.IdentifierName);

    private static string KeyOfDeclaration(Declaration declaration) => $"{declaration.Module.AbsoluteUri}|{declaration.Kind}|{declaration.Descriptor.Name.ToUpperInvariant()}";

    private static bool IsProcedure(SymbolDescriptorKind kind)
        => kind is SymbolDescriptorKind.Procedure or SymbolDescriptorKind.Function or SymbolDescriptorKind.PropertyGet or SymbolDescriptorKind.PropertyLet
            or SymbolDescriptorKind.PropertySet;

    private static string KeyOf(Uri module, SymbolDescriptor descriptor) => $"{module.AbsoluteUri}|{descriptor.Kind}|{descriptor.Name.ToUpperInvariant()}";

    // a held variable as the user names it: Module.Variable.
    private static string NameOfHeld(Symbol held) => $"{NameOf(held.ParentUri.AbsoluteUri)}.{held.Name}";

    // where a symbol is declared, as its definition says.
    private static SourceRange? RangeOf(Symbol symbol) => symbol switch
    {
        BoundTypedSymbol declared => declared.Range,
        _ => null,
    };

    // a symbol as the user names it, from its module down (Module, Module.Procedure); a URI that names none is said as it is.
    private static string NameOf(string symbol) => SymbolUri.QualifiedNameOf(new Uri(symbol)) is { Length: > 0 } name ? name : symbol;

    private static ModuleText TextOf(VBModuleSymbol module)
        => new($"{module.Directives}", module is VBClassModuleSymbol type
            ? $"{string.Join(',', type.ImplementedInterfaceNames)}|{string.Join(',', type.Events.Select(@event => @event.Name))}"
            : null, module.Directives.Base);

    // what a declaration says, wherever it is written: a blank line above it, or a comment, leaves it as it was, and so do where else it is written (its
    // Definitions: a name declared implicitly by each statement that uses it, or once in each branch of a #If block) and the file it is written in, which a
    // shell's program has once the shell opens it as a document, and not as it is run.
    private static string Text(SymbolDescriptor descriptor)
        => System.Text.Json.JsonSerializer.Serialize(Anywhere(descriptor) with { Members = [.. descriptor.Members.Select(Anywhere)] }, SyntaxNodeJson.LocationFreeOptions);

    private static SymbolDescriptor Anywhere(SymbolDescriptor descriptor) => descriptor with { Definitions = [], DocumentUri = null };

    private static string Text(LocalDescriptor local) => System.Text.Json.JsonSerializer.Serialize(local, SyntaxNodeJson.LocationFreeOptions);

    private static string Text(ConstantDescriptor constant) => System.Text.Json.JsonSerializer.Serialize(constant, SyntaxNodeJson.LocationFreeOptions);

}
