using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics.Model;
using RDCore.SDK.Extensibility;
using RDCore.SDK.Extensibility.Annotations;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols.Completion;
using RDCore.SDK.Workspace;

namespace RDCore.Diagnostics.Analyzers;

/// <summary>
/// The annotations of a module that no installed extension declares (<c>RDC00419</c>), the ones that have no effect because of the text left over after them
/// (<c>RDC00425</c>, which its fix makes a comment), the arguments of the wrong kind (<c>RDC00424</c>), and the core annotations that their declarations do
/// not allow where
/// they are written: <c>RDC00404</c> at a place they do not annotate, <c>RDC00420</c> written twice for one target, <c>RDC00421</c> in a kind of module
/// they do not apply to, <c>RDC00422</c> and <c>RDC00423</c> with too few or too many arguments.
/// </summary>
/// <remarks>
/// An annotation binds to the module when it is in its declarations section or above a block's header, to a procedure or a variable when it is on the lines
/// right above it (<see cref="Annotations"/>), and to only one of them, as its declaration's targets say. An extension's annotation is the extension's
/// to check: only whether one is declared at all, whether text is left over after it, and the kinds of its arguments are this analyzer's, against the
/// annotations of the extensions the platform loads (<paramref name="installed"/>). Nothing else is reported of an annotation that has no effect.
/// The kind of a module that is not a block's is the one the language server sends (<see cref="ModuleAnalysisContext.ModuleKind"/>).
/// </remarks>
/// <param name="installed">The annotations of the core and of every extension the platform loads.</param>
internal sealed class AnnotationDeclarationsAnalyzer(AnnotationCatalogue installed) : IModuleAnalyzer
{
    public IReadOnlyList<RDCoreDiagnosticCode> Codes =>
    [
        RDCoreDiagnosticId.UnrecognizedAnnotation.ToCode(),
        RDCoreDiagnosticId.InvalidAnnotation.ToCode(),
        RDCoreDiagnosticId.DuplicatedAnnotation.ToCode(),
        RDCoreDiagnosticId.AnnotationInIncompatibleComponentType.ToCode(),
        RDCoreDiagnosticId.MissingAnnotationArgument.ToCode(),
        RDCoreDiagnosticId.SuperfluousAnnotationArgument.ToCode(),
        RDCoreDiagnosticId.AnnotationArgumentOfTheWrongKind.ToCode(),
        RDCoreDiagnosticId.TextAfterAnnotation.ToCode(),
    ];

    public IEnumerable<AnalyzerFinding> Analyze(ModuleAnalysisContext context)
    {
        // the file's module, and each of its blocks' with the kind its header says
        var document = new RDCoreDocument(context.Document, context.ParseResult);
        return document.ModuleUris.SelectMany(uri => document.ParseOf(uri) is { } module
            ? Analyze(module, context.ParseResult.BlockModules.FirstOrDefault(block => block.Uri == uri) is { } block
                ? AnnotationCompletion.KindOf(block.Kind, hasDesigner: false)
                : AnnotationCompletion.KindOf(context.ModuleKind, context.ParseResult.Designer is not null), context.ParseResult.BlockModules.Any())
            : []);
    }

    // where an annotation suppresses (Annotations.GetSuppressionAnnotations), it is not misplaced, whatever it is bound to; where '@Ignore suppresses
    // nothing, it is.
    private static bool? Suppresses(AnnotationTriviaNode annotation, ModuleParseResult parse, bool hasBlocks)
        => annotation.IsNamed(Annotations.IgnoreModuleAnnotation) || annotation.IsNamed(Annotations.IgnoreAnnotation)
            ? parse.GetSuppressionAnnotations(hasBlocks).Contains(annotation)
            : null;

    private IEnumerable<AnalyzerFinding> Analyze(ModuleParseResult parse, AnnotationModuleKinds kind, bool hasBlocks)
    {
        if (parse.SyntaxTree is not { } module)
        {
            yield break;
        }

        // an annotation annotates one thing (Annotations): the module, or the declaration it is above. One that no declaration of its own allows, where it is
        // written, is bound to nothing.
        var bound = new Dictionary<AnnotationTriviaNode, object>();
        foreach (var annotation in parse.GetModuleAnnotations(CoreAnnotations.Catalogue))
        {
            bound[annotation] = module;
        }

        foreach (var declaration in module.Children)
        {
            foreach (var annotation in parse.GetAnnotations(declaration, CoreAnnotations.Catalogue))
            {
                bound[annotation] = declaration;
            }
        }

        var withoutEffect = new HashSet<AnnotationTriviaNode>();
        foreach (var line in Lines(parse))
        {
            BoundAnnotation[] ineffective = [.. line.Select(annotation => Declared(annotation.Name)?.Bind(annotation)).OfType<BoundAnnotation>()
                .Where(annotation => TextAfter(annotation) is not null)];
            if (ineffective.Length > 0)
            {
                withoutEffect.UnionWith(ineffective.Select(annotation => annotation.Annotation));
                yield return TextAfterAnnotations(line, ineffective);
            }
        }

        foreach (var annotation in parse.Trivia.OfType<AnnotationTriviaNode>().Where(annotation => !withoutEffect.Contains(annotation)))
        {
            if (CoreAnnotations.Catalogue.Find(annotation.Name) is not { } declared)
            {
                if (installed.Bind(annotation) is not { } extensions)
                {
                    yield return Finding(RDCoreDiagnosticId.UnrecognizedAnnotation, annotation.SourceLocation.Range,
                        AnalyzerMessages.Format(RDCoreDiagnosticsResources.UnrecognizedAnnotation_Message, annotation.Name));
                    continue;
                }

                foreach (var finding in OfTheWrongKind(extensions))
                {
                    yield return finding;
                }

                continue;
            }

            if (!(Suppresses(annotation, parse, hasBlocks) ?? bound.ContainsKey(annotation)))
            {
                yield return Finding(RDCoreDiagnosticId.InvalidAnnotation, annotation.SourceLocation.Range,
                    AnalyzerMessages.Format(RDCoreDiagnosticsResources.InvalidAnnotation_Message, annotation.Name, Words(declared.Targets)));
                continue;
            }

            if ((declared.ModuleKinds & kind) == AnnotationModuleKinds.None)
            {
                yield return Finding(RDCoreDiagnosticId.AnnotationInIncompatibleComponentType, annotation.SourceLocation.Range,
                    AnalyzerMessages.Format(RDCoreDiagnosticsResources.AnnotationInIncompatibleComponentType_Message, annotation.Name, Word(kind)));
            }

            foreach (var finding in Arguments(annotation, declared))
            {
                yield return finding;
            }
        }

        var repeatedOnes = bound.Where(item => !withoutEffect.Contains(item.Key) && CoreAnnotations.Catalogue.Find(item.Key.Name) is { Repeats: false })
            .GroupBy(item => (item.Key.Name, item.Value));
        foreach (var repeated in repeatedOnes.Where(group => group.Count() > 1))
        {
            foreach (var (annotation, _) in repeated.OrderBy(item => item.Key.SourceLocation.Range.Start).Skip(1))
            {
                yield return Finding(RDCoreDiagnosticId.DuplicatedAnnotation, annotation.SourceLocation.Range,
                    AnalyzerMessages.Format(RDCoreDiagnosticsResources.DuplicatedAnnotation_Message, annotation.Name));
            }
        }
    }

    private AnnotationDeclaration? Declared(string name) => CoreAnnotations.Catalogue.Find(name) ?? installed.Find(name);

    // the annotations of each comment, which the trivia have right after it.
    private static IEnumerable<IReadOnlyList<AnnotationTriviaNode>> Lines(ModuleParseResult parse)
    {
        var line = new List<AnnotationTriviaNode>();
        foreach (var node in parse.Trivia)
        {
            if (node is AnnotationTriviaNode annotation)
            {
                line.Add(annotation);
            }
            else if (node is CommentTriviaNode && line.Count > 0)
            {
                yield return line;
                line = [];
            }
        }

        if (line.Count > 0)
        {
            yield return line;
        }
    }

    // where the text is that leaves the annotation without effect.
    private static SourceRange? TextAfter(BoundAnnotation annotation)
        => annotation.Errors.FirstOrDefault(error => error.Kind is AnnotationArgumentMismatchKind.LeftoverText)?.Range;

    // one finding for the line, at the text, which starts at the argument of an annotation that takes none: some words of '@Exposed @NoIndent some words.
    private static AnalyzerFinding TextAfterAnnotations(IReadOnlyList<AnnotationTriviaNode> line, BoundAnnotation[] ineffective)
    {
        SourceRange[] texts = [.. ineffective.Select(TextAfter).OfType<SourceRange>()];
        var range = new SourceRange(texts.Min(text => text.Start), line[0].Leftover?.Range.End ?? texts.Max(text => text.End));
        var message = AnalyzerMessages.Format(ineffective.Length == 1
            ? RDCoreDiagnosticsResources.TextAfterAnnotation_Message
            : RDCoreDiagnosticsResources.TextAfterAnnotation_SeveralMessage, string.Join(", ", ineffective.Select(annotation => $"'@{annotation.Annotation.Name}'")));
        return Finding(RDCoreDiagnosticId.TextAfterAnnotation, range, message) with
        {
            Fixes = IsAComment(line, ineffective, range.Start) ? new DiagnosticFixes { Edits = [WithAColon(ineffective[0].Annotation, range.Start)] } : null,
        };
    }

    // whether a colon before the text makes the line right. It doesn't when an annotation has another error; and it would hide an annotation the text names,
    // or one written after the text: an endpoint that '@Authorize was meant for would be open.
    private static bool IsAComment(IReadOnlyList<AnnotationTriviaNode> line, BoundAnnotation[] ineffective, SourcePosition start)
        => ineffective.All(annotation => annotation.Errors.Length == 1 && annotation.Annotation.Leftover is null or { Names.IsEmpty: true })
            && line.All(annotation => annotation.SourceLocation.Range.Start < start);

    // the colon takes the place of the apostrophe that starts the text, if one does.
    private static EditFix WithAColon(AnnotationTriviaNode annotation, SourcePosition start)
        => SyntaxEdits.Fix(RDCoreDiagnosticsResources.TextAfterAnnotation_Fix,
            annotation.Leftover is { StartsWithApostrophe: true } leftover && leftover.Range.Start == start
                ? SyntaxEdits.Replace(SyntaxEdits.Following(start, 1), ":")
                : SyntaxEdits.Insert(start, ": "));

    // each argument that is not what its parameter takes. RDC00418 tells it of the codes an '@Ignore lists.
    private static IEnumerable<AnalyzerFinding> OfTheWrongKind(BoundAnnotation bound)
    {
        foreach (var mismatch in bound.Mismatches)
        {
            if (mismatch is { Kind: AnnotationArgumentMismatchKind.WrongKind, Parameter: { Takes: not AnnotationArgumentKind.DiagnosticCode } parameter })
            {
                yield return Finding(RDCoreDiagnosticId.AnnotationArgumentOfTheWrongKind, mismatch.Range, AnalyzerMessages.Format(
                    RDCoreDiagnosticsResources.AnnotationArgumentOfTheWrongKind_Message, bound.Annotation.Name, parameter.Name, Word(parameter.Takes)));
            }
        }
    }

    // the arguments as the declaration reads them (AnnotationDeclaration.Bind): each one of the wrong kind, the first required one that is missing, and the
    // superfluous ones as one range.
    private static IEnumerable<AnalyzerFinding> Arguments(AnnotationTriviaNode annotation, AnnotationDeclaration declared)
    {
        var bound = declared.Bind(annotation);
        foreach (var finding in OfTheWrongKind(bound))
        {
            yield return finding;
        }

        var mismatches = bound.Mismatches;
        if (mismatches.FirstOrDefault(mismatch => mismatch.Kind is AnnotationArgumentMismatchKind.Missing) is { Parameter: { } missing })
        {
            yield return Finding(RDCoreDiagnosticId.MissingAnnotationArgument, annotation.SourceLocation.Range,
                AnalyzerMessages.Format(RDCoreDiagnosticsResources.MissingAnnotationArgument_Message, annotation.Name, missing.Name));
        }

        if (mismatches.Where(mismatch => mismatch.Kind is AnnotationArgumentMismatchKind.Superfluous).ToArray() is [{ } first, .. var rest])
        {
            var range = new SourceRange(first.Range.Start, (rest.Length == 0 ? first : rest[^1]).Range.End);
            yield return Finding(RDCoreDiagnosticId.SuperfluousAnnotationArgument, range, declared.Parameters.Length == 0
                ? AnalyzerMessages.Format(RDCoreDiagnosticsResources.SuperfluousAnnotationArgument_NoParameter, annotation.Name)
                : AnalyzerMessages.Format(RDCoreDiagnosticsResources.SuperfluousAnnotationArgument_Message, annotation.Name, declared.Parameters[^1].Name));
        }
    }

    private static AnalyzerFinding Finding(RDCoreDiagnosticId id, SourceRange range, string message)
        => new(id.ToCode(), range, DiagnosticSeverity.Warning, message);

    private static string Words(AnnotationTargets targets)
        => string.Join(RDCoreDiagnosticsResources.AnnotationTarget_Or, new[]
        {
            (AnnotationTargets.Module, RDCoreDiagnosticsResources.AnnotationTarget_Module),
            (AnnotationTargets.Member, RDCoreDiagnosticsResources.AnnotationTarget_Member),
            (AnnotationTargets.Variable, RDCoreDiagnosticsResources.AnnotationTarget_Variable),
            (AnnotationTargets.Line, RDCoreDiagnosticsResources.AnnotationTarget_Line),
        }.Where(item => targets.HasFlag(item.Item1)).Select(item => item.Item2));

    private static string Word(AnnotationModuleKinds kind) => kind switch
    {
        AnnotationModuleKinds.Class => RDCoreDiagnosticsResources.AnnotationModuleKind_Class,
        AnnotationModuleKinds.Form => RDCoreDiagnosticsResources.AnnotationModuleKind_Form,
        AnnotationModuleKinds.Document => RDCoreDiagnosticsResources.AnnotationModuleKind_Document,
        _ => RDCoreDiagnosticsResources.AnnotationModuleKind_Standard,
    };

    private static string Word(AnnotationArgumentKind kind) => kind switch
    {
        AnnotationArgumentKind.Text => RDCoreDiagnosticsResources.AnnotationArgumentKind_Text,
        AnnotationArgumentKind.Number => RDCoreDiagnosticsResources.AnnotationArgumentKind_Number,
        AnnotationArgumentKind.Identifier => RDCoreDiagnosticsResources.AnnotationArgumentKind_Identifier,
        AnnotationArgumentKind.ErrorNumber => RDCoreDiagnosticsResources.AnnotationArgumentKind_ErrorNumber,
        AnnotationArgumentKind.Expression => RDCoreDiagnosticsResources.AnnotationArgumentKind_Expression,
        _ => RDCoreDiagnosticsResources.AnnotationArgumentKind_Literal,
    };
}
