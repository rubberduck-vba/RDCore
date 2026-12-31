using Microsoft.Extensions.Options;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics.Model;
using System.Globalization;
using System.Text;
using RDCore.SDK.Extensibility.Diagnostics;

namespace RDCore.Diagnostics.Analyzers;

/// <summary>
/// <c>RDC01001</c>: a name that does not say what it is: shorter than 3 characters, ending with a digit, without a vowel, or without a consonant.
/// </summary>
/// <remarks>
/// The rules are those of Rubberduck's <em>meaningful names</em> inspection. A name that breaks one and that is approved is listed in
/// <see cref="DiagnosticsOptions.MeaningfulNames"/>: the counter of a loop is <c>i</c>, and not worth a diagnostic everywhere it is written. The names this applies to are
/// those the module chooses (<see cref="DeclaredNames"/>), and those of the controls of a form, where its designer declares them
/// (<see cref="FormControlNames"/>). The implementation of a member of an interface of the workspace is among them, at the implementation, and is changed by
/// renaming the interface member; a control is renamed in its form's designer: the finding offers no rename of its own. Every finding offers to allow its
/// name. The first rule a name breaks is the one reported.
/// </remarks>
/// <param name="options">The settings of the extension.</param>
internal sealed class UseMeaningfulIdentifierNamesAnalyzer(IOptions<DiagnosticsOptions> options) : IModuleAnalyzer
{
    public IReadOnlyList<RDCoreDiagnosticCode> Codes => [RDCoreDiagnosticId.UseMeaningfulIdentifierNames.ToCode()];

    /// <summary>
    /// The least number of characters a name has.
    /// </summary>
    public const int MinimumLength = 3;

    // the names are read when a module is analyzed: they are a live setting, which the client can change while the extension runs.
    public IEnumerable<AnalyzerFinding> Analyze(ModuleAnalysisContext context)
    {
        var allowed = new HashSet<string>(options.Value.MeaningfulNames.AllowedNames ?? [], StringComparer.OrdinalIgnoreCase);
        bool IsReported(string name) => !allowed.Contains(name) && MessageFor(name) is not null;

        var declared = context.ParseResult.SyntaxTree is { } module
            ? DeclaredNames.In(module, context.Semantics?.Declarations).Where(declared => IsReported(declared.Name))
            : [];
        return Findings(declared.Concat(FormControlNames.In(context, IsReported)));
    }

    private static IEnumerable<AnalyzerFinding> Findings(IEnumerable<DeclaredName> names)
        => names
            .Select(declared => new AnalyzerFinding(
                RDCoreDiagnosticId.UseMeaningfulIdentifierNames.ToCode(),
                declared.Range,
                DiagnosticSeverity.Information,
                AnalyzerMessages.Format(MessageFor(declared.Name)!, declared.Name))
            {
                // only the user can say what the name means; a module is renamed where the project names it, an implementation with the interface member it is
                // bound to, and a control in its form's designer: none by a rename of its name. Any name can be allowed.
                Fixes = new DiagnosticFixes
                {
                    Rename = declared.HasRename ? new RenameFix() : null,
                    Setting = AllowedNames.Allowing(nameof(DiagnosticsOptions.MeaningfulNames), declared.Name),
                },
            });

    private static string? MessageFor(string name)
    {
        if (name.Length < MinimumLength)
        {
            return RDCoreDiagnosticsResources.UseMeaningfulIdentifierNames_TooShort_Message;
        }

        if (char.IsDigit(name[^1]))
        {
            return RDCoreDiagnosticsResources.UseMeaningfulIdentifierNames_EndsWithDigit_Message;
        }

        if (!name.Any(IsVowel))
        {
            return RDCoreDiagnosticsResources.UseMeaningfulIdentifierNames_NoVowel_Message;
        }

        return name.Any(character => char.IsLetter(character) && !IsVowel(character)) ? null : RDCoreDiagnosticsResources.UseMeaningfulIdentifierNames_NoConsonant_Message;
    }

    // a vowel of either language of the platform: é is an e, whatever the accent.
    private static bool IsVowel(char character)
    {
        var letter = char.ToLowerInvariant(character);
        if ("aeiou".Contains(letter))
        {
            return true;
        }

        var decomposed = letter.ToString().Normalize(NormalizationForm.FormD);
        return decomposed.Length > 1 && CharUnicodeInfo.GetUnicodeCategory(decomposed[1]) is UnicodeCategory.NonSpacingMark && "aeiou".Contains(decomposed[0]);
    }
}
