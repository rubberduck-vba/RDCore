using RDCore.Runtime.LanguageCore.Refactoring;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Platform;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Semantics.Refactoring;

namespace RDCore.LanguageServer.Services.Refactoring;

/// <summary>
/// How an edit changed what a name of the code refers to.
/// </summary>
internal enum BindingChangeKind
{
    /// <summary>
    /// A name the edit left as it was refers to something else: <see cref="BindingChange.Was"/> before, <see cref="BindingChange.Is"/> after; to
    /// nothing, when it does not resolve after the edit.
    /// </summary>
    Retargeted,

    /// <summary>
    /// A name the edit left as it was is missing from the references found after the edit.
    /// </summary>
    Lost,

    /// <summary>
    /// A name the edit left as it was is a reference to what is only known when the code runs, where what it refers to was known before the edit.
    /// </summary>
    Unknown,

    /// <summary>
    /// A name the edit wrote, or one that was not a reference before: what it refers to is the edit's to say.
    /// </summary>
    Written,
}

/// <summary>
/// What an edit changed of a reference: the name, where it is before and after the edit, and what it referred to before and refers to after.
/// </summary>
/// <param name="Kind">How it changed.</param>
/// <param name="Module">The module the name is written in.</param>
/// <param name="Name">The name, as it is written.</param>
/// <param name="Before">Where the name is before the edit; <see langword="null"/> for a name the edit wrote.</param>
/// <param name="After">Where the name is after the edit; <see langword="null"/> for a name that is gone.</param>
/// <param name="Was">What the name referred to before the edit; <see langword="null"/> when it was no reference.</param>
/// <param name="Is">What the name refers to after the edit; <see langword="null"/> when it is no reference.</param>
/// <param name="Document">The document of the part of the module the name is written in (RD-VBAL §5.1, <see cref="RenameModule.Document"/>).</param>
internal sealed record class BindingChange(
    BindingChangeKind Kind, Uri Module, string Name, SourceRange? Before, SourceRange? After, SemanticId? Was, SemanticId? Is, Uri? Document = null);

/// <summary>
/// What an edit of the code changes of the references of its names, which a refactoring verifies before it is offered: every name of the edited modules,
/// and every reference to one of those names in any module, is bound before the edit and again after it, the way a rename binds it
/// (<see cref="NameOccurrences"/>), and the two are compared.
/// </summary>
/// <remarks>
/// A name the edit left as it was is found where the edits moved it. One that refers to the same thing after the edit is no change; any other is
/// (<see cref="BindingChangeKind"/>). A name inside the text an edit replaced is the edit's own, and is reported as <see cref="BindingChangeKind.Written"/>
/// with what it refers to after the edit, for the refactoring to hold against what it meant to write.
/// </remarks>
internal static class BindingCheck
{
    /// <summary>
    /// The changes an edit makes to the references of the names of the modules it edits.
    /// </summary>
    /// <param name="before">The workspace before the edit.</param>
    /// <param name="after">The workspace after the edit: the same modules, the edited ones parsed from the text the edit leaves.</param>
    /// <param name="edits">The edits of each edited module, by the key of the part it is (<see cref="RenameModule.Key"/>); they do not overlap.</param>
    public static IReadOnlyList<BindingChange> Changes(RenameContext before, RenameContext after, IReadOnlyDictionary<string, IReadOnlyList<RefactorTextEdit>> edits)
        => Changes(before, after, edits, null);

    /// <summary>
    /// The changes an edit of another project makes to the references of names in a project that references it, none of whose modules it edits.
    /// </summary>
    /// <param name="before">The project before the edit.</param>
    /// <param name="after">The project after the edit: the same modules, bound among the edited project's names.</param>
    /// <param name="names">The names the edit writes in the other project (<see cref="NamesOf"/>): those that can refer to something else after it.</param>
    public static IReadOnlyList<BindingChange> Changes(RenameContext before, RenameContext after, IEnumerable<string> names)
        => Changes(before, after, new Dictionary<string, IReadOnlyList<RefactorTextEdit>>(), names);

    private static IReadOnlyList<BindingChange> Changes(
        RenameContext before, RenameContext after, IReadOnlyDictionary<string, IReadOnlyList<RefactorTextEdit>> edits, IEnumerable<string>? names)
    {
        // the static pass recurses once per expression level: one large-stack thread for the whole check.
        if (!LargeStackThread.IsCurrent)
        {
            return LargeStackThread.Run(() => Changes(before, after, edits, names));
        }

        var changes = new List<BindingChange>();
        foreach (var name in (names ?? NamesOf(before, edits).Concat(NamesOf(after, edits))).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var was = NameOccurrences.Find(before, name, before.Modules);
            var now = NameOccurrences.Find(after, name, after.Modules);
            var known = now.Occurrences.GroupBy(Key).ToDictionary(group => group.Key, group => group.First());
            var unknown = now.Unknown.Select(Key).ToHashSet();
            var kept = new HashSet<(string, SourcePosition)>();

            foreach (var occurrence in was.Occurrences)
            {
                // a name inside the text an edit replaced is not kept: what is written in its place is the edit's.
                if (Moved(edits, occurrence.Key, occurrence.Range) is not { } moved)
                {
                    continue;
                }

                var key = (occurrence.Key, moved.Start);
                if (known.TryGetValue(key, out var found))
                {
                    kept.Add(key);
                    if (found.Binding != occurrence.Binding)
                    {
                        changes.Add(new(
                            BindingChangeKind.Retargeted, occurrence.Module, name, occurrence.Range, moved, occurrence.Binding, found.Binding,
                            occurrence.Document));
                    }
                }
                else
                {
                    var kind = unknown.Contains(key) ? BindingChangeKind.Unknown : BindingChangeKind.Lost;
                    changes.Add(new(
                        kind, occurrence.Module, name, occurrence.Range, kind is BindingChangeKind.Unknown ? moved : null, occurrence.Binding, null,
                        occurrence.Document));
                }
            }

            foreach (var occurrence in now.Occurrences.Where(occurrence => !kept.Contains(Key(occurrence))))
            {
                changes.Add(new(BindingChangeKind.Written, occurrence.Module, name, null, occurrence.Range, null, occurrence.Binding, occurrence.Document));
            }
        }

        return changes;
    }

    private static (string, SourcePosition) Key(NameOccurrence occurrence) => (occurrence.Key, occurrence.Range.Start);

    /// <summary>
    /// Every name the edited modules write: their references, and their declarations, which a module that is not edited may refer to.
    /// </summary>
    /// <param name="context">The workspace, before or after the edit.</param>
    /// <param name="edits">The edits of each edited module, by the key of the part it is (<see cref="RenameModule.Key"/>).</param>
    public static IEnumerable<string> NamesOf(RenameContext context, IReadOnlyDictionary<string, IReadOnlyList<RefactorTextEdit>> edits)
    {
        foreach (var module in context.Modules.Where(module => edits.ContainsKey(module.Key)))
        {
            var whole = new SourceRange(SourcePosition.Zero, new SourcePosition(int.MaxValue, int.MaxValue));
            foreach (var name in NameOccurrences.NamesIn(module, whole))
            {
                yield return name;
            }

            foreach (var declared in NameOccurrences.DeclarationsIn(module, whole))
            {
                if (NameOccurrences.NameAt(module, declared) is { } name)
                {
                    yield return name;
                }
            }
        }
    }

    // where a range of a part of a module is after the edits; null when an edit replaced any of it. A part that is not edited is as it was.
    private static SourceRange? Moved(IReadOnlyDictionary<string, IReadOnlyList<RefactorTextEdit>> edits, string part, SourceRange range)
        => edits.TryGetValue(part, out var moduleEdits) ? DeclarationEdits.RangeAfter(range, moduleEdits) : range;
}
