using Microsoft.Extensions.Options;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics.Model;
using RDCore.SDK.Model;
using RDCore.SDK.Extensibility.Diagnostics;

namespace RDCore.Diagnostics.Analyzers;

/// <summary>
/// <c>RDC01002</c>: a name that begins with a prefix that states its type: <c>strName</c>, <c>lngCount</c>.
/// </summary>
/// <remarks>
/// <para>
/// The rule is that of Rubberduck's <em>Hungarian notation</em> inspection: a name begins with one of its lowercase prefixes, and what follows starts a new word, which an
/// uppercase letter or a digit says: <c>sName</c>, <c>str1</c>. <c>stringent</c> is no <c>str</c> followed by a word. A name that breaks it and that is approved is listed in
/// <see cref="DiagnosticsOptions.HungarianNotation"/>: <c>colWidth</c> is a width, and not a collection. The names this applies to are those the module chooses
/// (<see cref="DeclaredNames"/>). A prefix listed in <see cref="HungarianNotationOptions.AllowedPrefixes"/> is not one of the rule's.
/// </para>
/// <para>
/// The names of the controls of a form (<c>txtName</c>, <c>cmdOK</c>) are reported only when <see cref="HungarianNotationOptions.ControlNames"/> says so, where
/// the form's designer declares them (<see cref="FormControlNames"/>), and never at a handler (<c>txtName_Change</c>). A variable named like a control is
/// reported all the same. The implementation of an interface member declared by a project of the workspace is changed by renaming the member, and a control in
/// its form's designer: the finding offers no rename of its own. Every finding offers to allow its name.
/// </para>
/// </remarks>
/// <param name="options">The settings of the extension.</param>
internal sealed class HungarianNotationAnalyzer(IOptions<DiagnosticsOptions> options) : IModuleAnalyzer
{
    public IReadOnlyList<RDCoreDiagnosticCode> Codes => [RDCoreDiagnosticId.HungarianNotation.ToCode()];

    /// <summary>
    /// The lowercase prefixes that state the type of what they begin the name of: those of Rubberduck's inspection, and <c>dic</c>, <c>rng</c>, <c>rs</c>,
    /// <c>wb</c> and <c>ws</c>.
    /// </summary>
    public static IReadOnlyList<string> Prefixes { get; } =
    [
        "a", "arr", "b", "bas", "bln", "btn", "by", "byt", "c", "cbo", "chk", "chr", "cls", "cmd", "col", "cur", "dao", "dat", "dbl", "dic", "dlg", "drv", "dt", "dtm",
        "fld", "fra", "frm", "g", "grd", "i", "idx", "img", "int", "l", "lbl", "lng", "lst", "m", "mnu", "n", "o", "obj", "opt", "pgr", "pic", "rng", "rpt", "rs", "s",
        "shp", "sng", "str", "tbd", "tbl", "tmr", "txt", "udt", "var", "vnt", "wb", "ws",
    ];

    // the names are read when a module is analyzed: they are a live setting, which the client can change while the extension runs.
    public IEnumerable<AnalyzerFinding> Analyze(ModuleAnalysisContext context)
    {
        var settings = options.Value.HungarianNotation;
        var allowed = new HashSet<string>(settings.AllowedNames ?? [], StringComparer.OrdinalIgnoreCase);
        var prefixes = Prefixes.Except(settings.AllowedPrefixes ?? [], StringComparer.Ordinal).ToArray();
        bool IsReported(string name) => !allowed.Contains(name) && IsHungarian(name, prefixes);

        var declared = context.ParseResult.SyntaxTree is { } module
            ? DeclaredNames.In(module, context.Semantics?.Declarations).Where(declared => IsReported(declared.Name))
            : [];
        return Findings(settings.ControlNames is ControlNamesConvention.Reported ? declared.Concat(FormControlNames.In(context, IsReported)) : declared);
    }

    private static IEnumerable<AnalyzerFinding> Findings(IEnumerable<DeclaredName> names)
        => names
            .Select(declared => new AnalyzerFinding(
                RDCoreDiagnosticId.HungarianNotation.ToCode(),
                declared.Range,
                DiagnosticSeverity.Information,
                AnalyzerMessages.Format(RDCoreDiagnosticsResources.HungarianNotation_Message, declared.Name))
            {
                Fixes = new DiagnosticFixes
                {
                    Rename = declared.HasRename
                        ? new RenameFix { Suggestions = WithoutPrefix(declared.Name) is { } suggested ? [suggested] : [] }
                        : null,
                    Setting = AllowedNames.Allowing(nameof(DiagnosticsOptions.HungarianNotation), declared.Name),
                },
            });

    /// <summary>
    /// Whether a name begins with a prefix that states a type, and a new word or a digit follows it.
    /// </summary>
    /// <param name="name">A name.</param>
    public static bool IsHungarian(string name) => IsHungarian(name, Prefixes);

    private static bool IsHungarian(string name, IReadOnlyList<string> prefixes)
        => prefixes.Any(prefix => BeginsWith(name, prefix) && (char.IsUpper(name[prefix.Length]) || char.IsAsciiDigit(name[prefix.Length])));

    /// <summary>
    /// The name without the prefix that states its type, which is the word that follows it: <c>Name</c> for <c>strName</c>; <see langword="null"/> when what
    /// follows is no name code can declare (<c>strNext</c>), or the name has no such prefix.
    /// </summary>
    /// <param name="name">A name.</param>
    public static string? WithoutPrefix(string name)
        => Prefixes
            .Where(prefix => BeginsWith(name, prefix) && char.IsUpper(name[prefix.Length]))
            .Select(prefix => name[prefix.Length..])
            .FirstOrDefault(rest => VBIdentifier.Validate(rest) == VBIdentifierValidity.Valid);

    // whether the name begins with the prefix, and goes on after it.
    private static bool BeginsWith(string name, string prefix) => name.Length > prefix.Length && name.StartsWith(prefix, StringComparison.Ordinal);
}
