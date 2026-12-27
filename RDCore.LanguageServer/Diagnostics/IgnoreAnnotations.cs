using System.Globalization;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.SDK.Extensibility.Annotations;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.Diagnostics;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Server.ProtocolExtensions;
using RDCore.SDK.Workspace;

namespace RDCore.LanguageServer.Diagnostics;

// '@Ignore and '@IgnoreModule: the findings of a document that its annotations suppress, which the language server drops once it has every provider's, and
// RDC00418 for each argument that names nothing they can suppress. An annotation suppresses findings in the module it is written in, which in a file of one
// module is the whole file. In a file that has blocks, '@IgnoreModule suppresses in the module it is in, and '@Ignore only on the comment lines directly
// above a block's header, in that block's module; elsewhere in such a file it suppresses nothing. An annotation with no argument suppresses every code that
// can be disabled; a language error (VBC, VBR, VBA) is never suppressed. The annotations are read as the platform's catalogue declares them
// (AnnotationCatalogue.Bind): a name and a string are one argument, and one that no extension of the platform declares suppresses nothing. Nor does one with
// text left over after it, which has no effect (RDC00425).
internal static class IgnoreAnnotations
{
    // RDC00418, which the language server reports itself: the core extension's registry of RDC codes names it IgnoreNamesNoDiagnostic.
    internal static readonly RDCoreDiagnosticCode NamesNoDiagnostic = new(RDCoreDiagnosticCode.CorePrefix, 418);

    private static readonly DiagnosticFactory Findings = new();

    // what is found of the document, without the findings its annotations suppress; with RDC00418 for each argument that names nothing they can suppress
    // when the phase found is the static phase, which tells it once, and the code is not disabled.
    public static IReadOnlyList<Diagnostic> Apply(Uri file, ModuleParseResult parse, IReadOnlyList<Diagnostic> found, AnalysisPhase phase,
        IReadOnlySet<RDCoreDiagnosticCode> disabled, AnnotationCatalogue catalogue)
    {
        var annotations = parse.Trivia.OfType<AnnotationTriviaNode>()
            .Where(annotation => annotation.IsNamed(Annotations.IgnoreAnnotation) || annotation.IsNamed(Annotations.IgnoreModuleAnnotation)).ToArray();
        if (annotations.Length == 0)
        {
            return found;
        }

        IReadOnlyList<Diagnostic> all = !phase.HasFlag(AnalysisPhase.Static) || disabled.Contains(NamesNoDiagnostic) ? found
            : [.. found, .. InEffect(annotations, catalogue).SelectMany(NamingNothing)];
        var scopes = ScopesOf(file, parse, catalogue);
        return scopes.Count == 0 ? all : [.. all.Where(diagnostic => !scopes.Any(scope => scope.Suppresses(diagnostic)))];
    }

    // the annotations as the catalogue reads them. An argument of the wrong kind names nothing, and the others are read.
    private static IEnumerable<BoundAnnotation> InEffect(IEnumerable<AnnotationTriviaNode> annotations, AnnotationCatalogue catalogue)
        => annotations.Where(annotation => annotation.Leftover is null).Select(catalogue.Bind).OfType<BoundAnnotation>();

    // the module an annotation suppresses findings in (none: the whole file), and the codes it suppresses (none: every code that can be disabled).
    private sealed record Scope(RDCoreDocument? Document, Uri? Module, IReadOnlySet<RDCoreDiagnosticCode>? Codes)
    {
        public bool Suppresses(Diagnostic diagnostic)
            => diagnostic.Code is { IsString: true, String: var text }
                && RDCoreDiagnosticCode.TryParse(text, out var code)
                && code.CanBeDisabled
                && (Codes is null || Codes.Contains(code))
                && (Module is null || Document?.ModuleAt(new SourcePosition(diagnostic.Range.Start.Line, diagnostic.Range.Start.Character)) == Module);
    }

    private static List<Scope> ScopesOf(Uri file, ModuleParseResult parse, AnnotationCatalogue catalogue)
    {
        if (!parse.BlockModules.Any())
        {
            return [.. InEffect(parse.GetSuppressionAnnotations(fileHasBlocks: false), catalogue).Select(bound => new Scope(null, null, CodesOf(bound)))];
        }

        // a block's module has the comment lines directly above its header, whose annotations are its module's (Annotations.GetHeaderAnnotations).
        var document = new RDCoreDocument(file, parse);
        return [.. document.ModuleUris.SelectMany(module => InEffect(document.ParseOf(module)?.GetSuppressionAnnotations(fileHasBlocks: true) ?? [], catalogue)
            .Select(bound => new Scope(document, module, CodesOf(bound))))];
    }

    // every code that can be disabled when the annotation names none; the codes its arguments name otherwise, which are none when no argument names any.
    internal static HashSet<RDCoreDiagnosticCode>? CodesOf(BoundAnnotation annotation)
        => annotation.Arguments.IsEmpty ? null
            : [.. annotation.Arguments.Where(argument => !argument.IsLeftOut).SelectMany(argument => TryResolve(argument, out var codes) ? codes : [])];

    internal static IEnumerable<Diagnostic> NamingNothing(BoundAnnotation annotation)
    {
        // a left-out argument ('@Ignore A, , B) is a hole in the list: it ignores no code, and is no argument that names nothing.
        foreach (var argument in annotation.Arguments.Where(argument => !argument.IsLeftOut))
        {
            var text = argument.MatchesKind ? argument.Text : string.Empty;
            var message = !TryResolve(argument, out var codes) ? SuppressionMessages.NamesNoDiagnostic
                : codes.All(code => !code.CanBeDisabled) ? SuppressionMessages.NamesALanguageError
                : null;
            if (message is not null)
            {
                yield return Findings.FromAnalyzerFinding(new AnalyzerFinding(NamesNoDiagnostic, argument.Range, DiagnosticSeverity.Warning,
                    string.Format(CultureInfo.CurrentCulture, message, annotation.Annotation.Name, text)));
            }
        }
    }

    // an argument as it names a diagnostic: a name (RDC00315, ProcedureNotUsed) or a string that writes one, which the SDK reads as one argument. One that is
    // neither (a number) names none.
    private static bool TryResolve(AnnotationArgument argument, out IReadOnlyList<RDCoreDiagnosticCode> codes)
    {
        if (!argument.MatchesKind)
        {
            codes = [];
            return false;
        }

        return TryResolve(argument.Text, out codes);
    }

    // a diagnostic code of any provider, written as a code, or the name of a legacy Rubberduck inspection that a core code took the place of.
    private static bool TryResolve(string text, out IReadOnlyList<RDCoreDiagnosticCode> codes)
    {
        if (RDCoreDiagnosticCode.TryParse(text, out var code))
        {
            codes = [code];
            return true;
        }

        return LegacyInspectionNames.TryGetCodes(text, out codes);
    }
}
