using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics;
using RDCore.Diagnostics.Analyzers;
using RDCore.Diagnostics.Model;
using RDCore.Parsing;
using RDCore.SDK.Extensibility;
using RDCore.SDK.Extensibility.Annotations;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Server.ProtocolExtensions;
using RDCore.Tests.Cli;

namespace RDCore.Tests.Diagnostics;

/// <summary>
/// <c>RDC00419</c>: an annotation no installed extension declares; <c>RDC00404</c>, <c>RDC00420</c> to <c>RDC00423</c>: a core annotation written where its
/// declaration does not allow it, twice, in a kind of module it does not apply to, or with too few or too many arguments; <c>RDC00424</c>: an argument of the
/// wrong kind; <c>RDC00425</c>: text left over after an annotation, which has no effect. Each program's lines are separated by <c>|</c>.
/// </summary>
[TestClass]
public sealed class AnnotationDeclarationsAnalyzerTests
{
    private static readonly Uri Document = new(Path.Combine(ModuleWorkspace.Root, "Program.bas"));

    // an annotation no core annotation is called, which only the fixture extension declares.
    private const string ExtensionAnnotation = "FixtureRoute";

    private static readonly AnnotationDeclaration Declared = new()
    {
        Name = ExtensionAnnotation,
        Targets = AnnotationTargets.Member,
        Parameters = [new AnnotationParameter { Name = "Path", Takes = AnnotationArgumentKind.Literal }],
    };

    // blocks exist only in a file that may have statements outside its procedures; a file's own module is of the kind the language server sends, which
    // is a standard module unless the test says otherwise. the installed annotations are the core's, unless the test installs extensions.
    private static AnalyzerFinding[] Findings(
        string program, bool fileLevelStatements = false, AnnotationCatalogue? installed = null, ModuleType kind = ModuleType.StdModule)
    {
        var parser = new ModuleParser(workspaceOptions: Options.Create(new SdkWorkspaceOptions { FileLevelStatements = fileLevelStatements }));
        var parse = parser.Parse(Document, program.Replace("|", "\r\n") + "\r\n");
        Assert.IsEmpty(parse.SyntaxErrors, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));
        var analyzer = new AnnotationDeclarationsAnalyzer(installed ?? CoreAnnotations.Catalogue);
        return [.. analyzer.Analyze(new ModuleAnalysisContext(Document, parse, null) { ModuleKind = kind })];
    }

    private static AnnotationCatalogue Installed(params ExtensionInfo[] extensions)
    {
        var provider = Substitute.For<IExtensionsProvider>();
        provider.Discover().Returns(extensions);
        return AnnotationCatalogue.From(provider, NullLogger.Instance);
    }

    private static ExtensionInfo Extension(string title, params AnnotationDeclaration[] annotations) => new()
    {
        Name = $"{title}.exe",
        Title = title,
        Version = new Version(1, 0),
        Publisher = "Fixture",
        PublisherWebUrl = "https://example.com",
        Description = "A fixture extension.",
        FileHash = string.Empty,
        Capabilities = [],
        SdkVersion = ExtensionManifestValidationService.SdkVersion,
        Annotations = annotations,
    };

    [TestMethod]
    [DataRow("'@Folder \"Parent.Child\"|Option Explicit|Sub Probe()|End Sub", DisplayName = "a module annotation at the top")]
    [DataRow("Option Explicit|'@Description \"Does it.\"|Sub Probe()|End Sub", DisplayName = "a member annotation above the first procedure")]
    [DataRow("Sub First()|End Sub|'@Obsolete|Sub Probe()|End Sub", DisplayName = "a member annotation above another procedure")]
    [DataRow("Sub First()|End Sub|'@Obsolete|Function Probe() As Long|End Function", DisplayName = "a member annotation above a Function")]
    [DataRow("Sub First()|End Sub|'@Obsolete|Property Get Probe() As Long|End Property", DisplayName = "a member annotation above a Property Get")]
    [DataRow("'@VariableDescription \"The count.\"|Private count As Long", DisplayName = "a variable annotation above a variable")]
    [DataRow("'@Ignore RDC00101, RDC00102|'@Ignore RDC00103|Option Explicit", DisplayName = "an annotation that repeats, written twice")]
    public void AnAnnotationItsDeclarationAllows_IsNotReported(string program)
        => Assert.IsEmpty(Findings(program));

    [TestMethod]
    public void AnAnnotationAnInstalledExtensionDeclares_IsNotReported()
    {
        var program = $"'@{ExtensionAnnotation} \"/orders\"|Sub Probe()|End Sub";
        Assert.AreEqual(
            RDCoreDiagnosticId.UnrecognizedAnnotation, Assert.ContainsSingle(Findings(program)).Id, "premise: the core alone does not declare the annotation");

        Assert.IsEmpty(Findings(program, installed: Installed(Extension("Fixture.Web", Declared))));
    }

    [TestMethod]
    public void AnAnnotationNoInstalledExtensionDeclares_IsUnrecognized_AndNamedInTheMessage()
    {
        var installed = Installed(Extension("Fixture.Other"));

        var finding = Assert.ContainsSingle(Findings($"Sub First()|End Sub|'@{ExtensionAnnotation} \"/orders\"|Sub Probe()|End Sub", installed: installed));

        Assert.AreEqual(RDCoreDiagnosticId.UnrecognizedAnnotation, finding.Id);
        Assert.AreEqual(DiagnosticSeverity.Warning, finding.Severity);
        Assert.AreEqual(2, finding.Range.Start.Line);
        StringAssert.Contains(finding.Message, ExtensionAnnotation);
    }

    // the one rule the suppression follows (IgnoreAnnotations): '@IgnoreModule suppresses in its module wherever it is written, and '@Ignore in a file
    // without blocks wherever it is written, and in a file with blocks only above a block's header. An annotation that suppresses is never misplaced.
    [TestMethod]
    [DataRow("Option Explicit|Sub First()|End Sub|'@Ignore RDC00101|Sub Probe()|End Sub", false,
        DisplayName = "'@Ignore above a procedure, in a file without blocks")]
    [DataRow("Option Explicit|Sub First()|End Sub|'@IgnoreModule RDC00101|Sub Probe()|End Sub", false,
        DisplayName = "'@IgnoreModule above a procedure, no blocks")]
    [DataRow("Class Helpers|Sub First()|End Sub|'@IgnoreModule RDC00101|Sub Probe()|End Sub|End Class", true,
        DisplayName = "'@IgnoreModule above a procedure, in a block")]
    [DataRow("'@Ignore RDC00101|Class Helpers|Sub Probe()|End Sub|End Class", true, DisplayName = "'@Ignore above a block's header")]
    public void AnAnnotationThatSuppressesWhereItIsWritten_IsNotAnInvalidAnnotation(string program, bool fileLevelStatements)
        => Assert.IsEmpty(Findings(program, fileLevelStatements));

    [TestMethod]
    [DataRow("Class Helpers|Sub First()|End Sub|'@Ignore RDC00101|Sub Probe()|End Sub|End Class", 3, DisplayName = "'@Ignore above a procedure of a block")]
    [DataRow("Class Helpers|'@Ignore RDC00101|Option Explicit|Sub Probe()|End Sub|End Class", 1, DisplayName = "'@Ignore in a block's declarations")]
    public void AnIgnoreAnnotationThatSuppressesNothingInAFileWithBlocks_IsAnInvalidAnnotation(string program, int line)
    {
        var finding = Assert.ContainsSingle(Findings(program, fileLevelStatements: true));

        Assert.AreEqual(RDCoreDiagnosticId.InvalidAnnotation, finding.Id);
        Assert.AreEqual(line, finding.Range.Start.Line);
    }

    [TestMethod]
    [DataRow("Sub First()|End Sub|'@Folder \"Parent\"|Sub Probe()|End Sub", 2, DisplayName = "a module annotation above a procedure")]
    [DataRow("'@Obsolete|Option Explicit|Sub Probe()|End Sub", 0, DisplayName = "a member annotation that annotates the module")]
    [DataRow("Sub Probe()|    '@Description \"In the body.\"|End Sub", 1, DisplayName = "an annotation in a procedure's body")]
    public void AnAnnotationWrittenWhereItAnnotatesNothingItsDeclarationAllows_IsAnInvalidAnnotation(string program, int line)
    {
        var finding = Assert.ContainsSingle(Findings(program));

        Assert.AreEqual(RDCoreDiagnosticId.InvalidAnnotation, finding.Id);
        Assert.AreEqual(DiagnosticSeverity.Warning, finding.Severity);
        Assert.AreEqual(line, finding.Range.Start.Line);
    }

    [TestMethod]
    public void AnAnnotationThatDoesNotRepeat_WrittenAgainForItsTarget_IsDuplicated()
    {
        var finding = Assert.ContainsSingle(Findings("'@Folder \"A\"|'@Folder \"B\"|Option Explicit"));

        Assert.AreEqual(RDCoreDiagnosticId.DuplicatedAnnotation, finding.Id);
        Assert.AreEqual(1, finding.Range.Start.Line);
    }

    [TestMethod]
    public void TheSameAnnotation_AboveTwoProcedures_IsNoDuplicate()
        => Assert.IsEmpty(Findings("Sub First()|End Sub|'@Description \"One.\"|Sub Second()|End Sub|'@Description \"Two.\"|Sub Third()|End Sub"));

    [TestMethod]
    [DataRow("'@Interface|Module Helpers|Sub Probe()|End Sub|End Module", DisplayName = "a class's annotation above a standard block")]
    [DataRow("Class Helpers|'@ExcelHotkey \"A\"|Sub Probe()|End Sub|End Class", DisplayName = "a standard module's annotation in a class block")]
    public void AnAnnotationInAKindOfModuleItsDeclarationExcludes_IsReported(string program)
        => Assert.AreEqual(RDCoreDiagnosticId.AnnotationInIncompatibleComponentType, Assert.ContainsSingle(Findings(program, fileLevelStatements: true)).Id);

    [TestMethod]
    public void AnAnnotationAboveABlockOfAKindItAppliesTo_IsNotReported()
        => Assert.IsEmpty(Findings("'@Interface|Class Helpers|Sub Probe()|End Sub|End Class", fileLevelStatements: true));

    [TestMethod]
    [DataRow("'@Ignore", DisplayName = "'@Ignore: every code that can be disabled")]
    [DataRow("'@IgnoreModule", DisplayName = "'@IgnoreModule: every code that can be disabled")]
    public void AnIgnoreAnnotationWithNoArgument_IsNotMissingOne(string annotation)
        => Assert.IsEmpty(Findings(annotation + "|Option Explicit"));

    [TestMethod]
    public void AFileModule_IsOfTheKindTheContextSays_WithNoSemantics()
    {
        const string program = "'@Interface|Option Explicit";

        Assert.AreEqual(RDCoreDiagnosticId.AnnotationInIncompatibleComponentType, Assert.ContainsSingle(Findings(program)).Id, "a standard module");
        Assert.IsEmpty(Findings(program, kind: ModuleType.ClassModule), "a class module");
    }

    [TestMethod]
    public void AStandardModulesAnnotation_AboveAProcedureOfAClassModule_IsReported()
    {
        const string program = "Option Explicit|'@ExcelHotkey \"A\"|Sub Probe()|End Sub";

        Assert.IsEmpty(Findings(program), "premise: a standard module takes it");
        Assert.AreEqual(RDCoreDiagnosticId.AnnotationInIncompatibleComponentType,
            Assert.ContainsSingle(Findings(program, kind: ModuleType.ClassModule)).Id);
    }

    [TestMethod]
    [DataRow("'@Folder", "Path", DisplayName = "no argument for a required one")]
    [DataRow("'@ModuleDescription", "Text", DisplayName = "no argument for a required text")]
    public void AnAnnotationWithTooFewArguments_IsMissingOne(string annotation, string parameter)
    {
        var finding = Assert.ContainsSingle(Findings(annotation + "|Option Explicit"));

        Assert.AreEqual(RDCoreDiagnosticId.MissingAnnotationArgument, finding.Id);
        StringAssert.Contains(finding.Message, parameter);
    }

    [TestMethod]
    [DataRow("'@Folder \"A\", \"B\"", "\"B\"", DisplayName = "an argument after the last parameter")]
    [DataRow("'@NoIndent(\"A\")", "\"A\"", DisplayName = "an argument of an annotation with no parameter")]
    public void AnAnnotationWithTooManyArguments_IsReportedAtTheOnesItDoesNotTake(string annotation, string superfluous)
    {
        var finding = Assert.ContainsSingle(Findings(annotation + "|Option Explicit"));

        Assert.AreEqual(RDCoreDiagnosticId.SuperfluousAnnotationArgument, finding.Id);
        Assert.AreEqual(superfluous, annotation[finding.Range.Start.Character..finding.Range.End.Character]);
    }

    // text after an annotation is one finding for the line, a Warning at the text that names each annotation it leaves without effect.
    [TestMethod]
    [DataRow("'@Ignore RDC01001 legacy code", "legacy code", "'@Ignore'", DisplayName = "after an argument")]
    [DataRow("'@Folder \"A\" ' a note", "' a note", "'@Folder'", DisplayName = "an apostrophe, which starts no comment")]
    [DataRow("'@NoIndent yet", "yet", "'@NoIndent'", DisplayName = "the argument of an annotation that takes none")]
    [DataRow("'@NoIndent some words", "some words", "'@NoIndent'", DisplayName = "the argument of an annotation that takes none, and the words after it")]
    [DataRow("'@NoIndent some words : and a comment", "some words ", "'@NoIndent'", DisplayName = "up to the colon")]
    public void TextAfterAnAnnotation_IsReported_AtTheText(string annotation, string text, string named)
    {
        var finding = Assert.ContainsSingle(Findings(annotation + "|Option Explicit"));

        Assert.AreEqual(RDCoreDiagnosticId.TextAfterAnnotation, finding.Id);
        Assert.AreEqual(DiagnosticSeverity.Warning, finding.Severity);
        Assert.AreEqual(text, annotation[finding.Range.Start.Character..finding.Range.End.Character]);
        Assert.AreEqual(AnalyzerMessages.Format(RDCoreDiagnosticsResources.TextAfterAnnotation_Message, named), finding.Message);
    }

    [TestMethod]
    public void TextAfterSeveralAnnotations_IsOneFinding_ThatNamesEachOfThem()
    {
        const string annotations = "'@Folder \"A\" @NoIndent some words";

        var finding = Assert.ContainsSingle(Findings(annotations + "|Option Explicit"));

        Assert.AreEqual("some words", annotations[finding.Range.Start.Character..finding.Range.End.Character]);
        Assert.AreEqual(AnalyzerMessages.Format(RDCoreDiagnosticsResources.TextAfterAnnotation_SeveralMessage, "'@Folder', '@NoIndent'"), finding.Message);
    }

    // an extension's annotation has no effect either; one nothing declares is only unrecognized.
    [TestMethod]
    public void TextAfterAnExtensionsAnnotation_IsReported_AndAfterAnUnrecognizedOneIsNot()
    {
        const string program = $"'@{ExtensionAnnotation} \"/orders\" for the shop|Sub Probe()|End Sub";

        Assert.AreEqual(RDCoreDiagnosticId.TextAfterAnnotation, Assert.ContainsSingle(Findings(program, installed: Installed(Extension("Fixture.Web", Declared)))).Id);
        Assert.AreEqual(RDCoreDiagnosticId.UnrecognizedAnnotation, Assert.ContainsSingle(Findings(program)).Id);
    }

    // nothing else is said of an annotation that has no effect, nor of the one it would repeat.
    [TestMethod]
    [DataRow("Sub First()|End Sub|'@Folder \"A\" a note|Sub Probe()|End Sub", DisplayName = "written where it annotates nothing")]
    [DataRow("'@Interface a note|Option Explicit", DisplayName = "in a kind of module it does not apply to")]
    [DataRow("'@Folder = \"A\"|Option Explicit", DisplayName = "with no argument for a required one")]
    [DataRow("'@Folder \"A\", \"B\" a note|Option Explicit", DisplayName = "with an argument it does not take")]
    [DataRow("'@Folder \"A\"|'@Folder \"B\" a note|Option Explicit", DisplayName = "written a second time")]
    [DataRow("'@Folder \"A\" a note|'@Folder \"B\"|Option Explicit", DisplayName = "written again after it")]
    public void AnAnnotationWithTextAfterIt_IsNoOtherFinding(string program)
        => Assert.AreEqual(RDCoreDiagnosticId.TextAfterAnnotation, Assert.ContainsSingle(Findings(program)).Id);

    [TestMethod]
    [DataRow("'@Folder \"A\" : a note", DisplayName = "after an argument")]
    [DataRow("'@NoIndent: a note", DisplayName = "right after the name")]
    public void ACommentThatStartsWithAColon_IsNotReported(string annotation) => Assert.IsEmpty(Findings(annotation + "|Option Explicit"));

    // the fix makes the text a comment, and nothing is left to report.
    [TestMethod]
    [DataRow("'@Ignore RDC01001 legacy code", "'@Ignore RDC01001 : legacy code", DisplayName = "words")]
    [DataRow("'@Folder \"A\" ' a note", "'@Folder \"A\" : a note", DisplayName = "an apostrophe, which the colon replaces")]
    [DataRow("'@Folder(\"A\")'a note", "'@Folder(\"A\"):a note", DisplayName = "an apostrophe right after the parentheses")]
    [DataRow("'@Folder \"A\" _|' a note", "'@Folder \"A\" _|: a note", DisplayName = "on the continued line")]
    [DataRow("'@NoIndent some words", "'@NoIndent : some words", DisplayName = "after an annotation that takes no argument")]
    [DataRow("'@NoIndent some ' words", "'@NoIndent : some ' words", DisplayName = "an apostrophe later in the text")]
    [DataRow("'@Folder \"A\" @NoIndent some words", "'@Folder \"A\" @NoIndent : some words", DisplayName = "after two annotations")]
    [DataRow("' a note|    '@Ignore RDC01001 legacy code", "' a note|    '@Ignore RDC01001 : legacy code", DisplayName = "on the second line, indented")]
    public void TheFix_StartsTheCommentWithAColon(string annotation, string expected)
    {
        var fix = Assert.ContainsSingle(Findings(annotation + "|Option Explicit")).Fixes?.Edits.SingleOrDefault();

        Assert.IsNotNull(fix);
        Assert.AreEqual(RDCoreDiagnosticsResources.TextAfterAnnotation_Fix, fix.Title);
        Assert.AreEqual(expected, fix.Edits.ApplyTo(annotation.Replace("|", "\r\n")).Replace("\r\n", "|"));
        Assert.IsEmpty(Findings(expected + "|Option Explicit"));
    }

    // a colon would not make the line right, or would hide an annotation.
    [TestMethod]
    [DataRow("'@Folder 5 a note", DisplayName = "an argument of the wrong kind")]
    [DataRow("'@Folder = \"A\"", DisplayName = "a missing argument")]
    [DataRow("'@Folder \"A\" see @NoIndent", DisplayName = "an annotation named in the text")]
    [DataRow("'@NoIndent note @Folder \"A\"", DisplayName = "an annotation after the text")]
    public void TextAfterAnAnnotation_HasNoFix_WhereAColonWouldNotDo(string annotation)
    {
        var finding = Assert.ContainsSingle(Findings(annotation + "|Option Explicit"));

        Assert.AreEqual(RDCoreDiagnosticId.TextAfterAnnotation, finding.Id);
        Assert.IsNull(finding.Fixes);
    }

    // a name and a string are one argument (the SDK's binding), so a name is no argument missing and the one after it is superfluous all the same.
    [TestMethod]
    [DataRow("'@Folder Parent", DisplayName = "a name for a required text")]
    [DataRow("'@Folder(Parent)", DisplayName = "a name in parentheses")]
    public void ANameForATextParameter_IsTheArgument_AndIsNotMissing(string annotation)
        => Assert.IsEmpty(Findings(annotation + "|Option Explicit"));

    [TestMethod]
    [DataRow("'@Folder A, B", "B", DisplayName = "a name after the last parameter")]
    [DataRow("'@Folder \"A\", B, \"C\"", "B, \"C\"", DisplayName = "several after the last parameter, of both kinds")]
    public void AnExtraArgument_IsReportedOnce_AtTheOnesItDoesNotTake_AndIsNothingElse(string annotation, string superfluous)
    {
        var finding = Assert.ContainsSingle(Findings(annotation + "|Option Explicit"));

        Assert.AreEqual(RDCoreDiagnosticId.SuperfluousAnnotationArgument, finding.Id);
        Assert.AreEqual(annotation.IndexOf(superfluous, StringComparison.Ordinal), finding.Range.Start.Character);
        Assert.AreEqual(annotation.Length, finding.Range.End.Character);
    }

    // an argument of the wrong kind is one finding, at the argument, that says what its parameter takes: it is neither missing nor superfluous.
    [TestMethod]
    [DataRow("'@Folder 5", "5", "Path", "a string or a name", DisplayName = "a number for a text")]
    [DataRow("'@Folder Parent.Child", "Parent.Child", "Path", "a string or a name", DisplayName = "a member access for a text")]
    [DataRow("'@Folder Tools - legacy", "Tools - legacy", "Path", "a string or a name", DisplayName = "a subtraction for a text")]
    [DataRow("'@ModuleAttribute 5, 1", "5", "Attribute", "a name", DisplayName = "a number for a name")]
    [DataRow("'@ModuleAttribute VB_Name, 1, a.b", "a.b", "Values", "a literal value", DisplayName = "a member access in a list of literals")]
    public void AnArgumentOfTheWrongKind_IsReported_AtTheArgument(string annotation, string argument, string parameter, string takes)
    {
        var finding = Assert.ContainsSingle(InEnglish(() => Findings(annotation + "|Option Explicit")));

        Assert.AreEqual(RDCoreDiagnosticId.AnnotationArgumentOfTheWrongKind, finding.Id);
        Assert.AreEqual(DiagnosticSeverity.Warning, finding.Severity);
        Assert.AreEqual(argument, annotation[finding.Range.Start.Character..finding.Range.End.Character]);
        Assert.AreEqual($"{annotation[..annotation.IndexOf(' ')]}' takes {takes} for its parameter {parameter}.", finding.Message);
    }

    // an extension's annotation is written with the same syntax, so its arguments are read here too.
    [TestMethod]
    [DataRow(AnnotationArgumentKind.Literal, "a.b", "a literal value")]
    [DataRow(AnnotationArgumentKind.Number, "\"x\"", "a number")]
    [DataRow(AnnotationArgumentKind.ErrorNumber, "\"13\"", "the code or the number of a run-time error")]
    [DataRow(AnnotationArgumentKind.Expression, "f(1)", "a constant expression")]
    public void AnArgumentOfTheWrongKind_OfAnExtensionsAnnotation_IsReported(AnnotationArgumentKind takes, string argument, string expected)
    {
        var installed = Installed(Extension("Fixture.Web", Declared with { Parameters = [new AnnotationParameter { Name = "Path", Takes = takes }] }));

        var finding = Assert.ContainsSingle(InEnglish(() => Findings($"'@{ExtensionAnnotation} {argument}|Sub Probe()|End Sub", installed: installed)));

        Assert.AreEqual(RDCoreDiagnosticId.AnnotationArgumentOfTheWrongKind, finding.Id);
        Assert.AreEqual($"'@{ExtensionAnnotation}' takes {expected} for its parameter Path.", finding.Message);
    }

    // RDC00418 tells it, of the codes an '@Ignore lists.
    [TestMethod]
    public void AnArgumentThatIsNoCode_IsNotReportedOfAnIgnoreAnnotation() => Assert.IsEmpty(Findings("'@Ignore 5|Option Explicit"));

    private static AnalyzerFinding[] InEnglish(Func<AnalyzerFinding[]> findings)
    {
        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");
        try
        {
            return findings();
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }
}
