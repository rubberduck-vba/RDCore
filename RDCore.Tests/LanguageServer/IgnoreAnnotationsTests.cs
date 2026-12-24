using System.Globalization;
using Microsoft.Extensions.Options;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics;
using RDCore.LanguageServer.Diagnostics;
using RDCore.Parsing;
using RDCore.SDK.Extensibility.Annotations;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;
using Range = OmniSharp.Extensions.LanguageServer.Protocol.Models.Range;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// <c>'@Ignore</c> and <c>'@IgnoreModule</c>: the findings the language server drops once every provider has answered, in the module the annotation is
/// written in, and <c>RDC00418</c> for an argument that names nothing they can suppress.
/// </summary>
[TestClass]
public sealed class IgnoreAnnotationsTests
{
    private static readonly Uri File = new("file:///c:/ws/Module1.bas");

    private static readonly HashSet<RDCoreDiagnosticCode> NoneDisabled = [];

    private const string NamesNoDiagnostic = "RDC00418";

    private static ModuleParseResult Parse(params string[] lines) => Parse(fileLevelStatements: false, lines);

    // a .bas declares modules in blocks only in a workspace that allows statements outside procedures (RD-VBAL §5.1).
    private static ModuleParseResult ParseBlocks(params string[] lines) => Parse(fileLevelStatements: true, lines);

    private static ModuleParseResult Parse(bool fileLevelStatements, params string[] lines)
    {
        var parser = new ModuleParser(workspaceOptions: Options.Create(new SdkWorkspaceOptions { FileLevelStatements = fileLevelStatements }));
        var parse = parser.Parse(File, string.Join("\r\n", lines) + "\r\n");
        Assert.IsEmpty(parse.SyntaxErrors, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));
        return parse;
    }

    // a finding of a code on a line, as a provider reports it.
    private static Diagnostic Finding(string code, int line) => new()
    {
        Code = new DiagnosticCode(code),
        Source = "RDCore",
        Message = code,
        Severity = DiagnosticSeverity.Information,
        Range = new Range(new Position(line, 0), new Position(line, 4)),
    };

    private static string[] Published(ModuleParseResult parse, AnalysisPhase phase = AnalysisPhase.All, IReadOnlySet<RDCoreDiagnosticCode>? disabled = null,
        AnnotationCatalogue? catalogue = null, params Diagnostic[] found)
        => [.. IgnoreAnnotations.Apply(File, parse, found, phase, disabled ?? NoneDisabled, catalogue ?? CoreAnnotations.Catalogue)
            .Select(diagnostic => $"{diagnostic.Code!.Value.String}@{diagnostic.Range.Start.Line}")];

    private static Diagnostic[] Told(ModuleParseResult parse)
        => [.. IgnoreAnnotations.Apply(File, parse, [], AnalysisPhase.All, NoneDisabled, CoreAnnotations.Catalogue).Where(diagnostic => diagnostic.Code?.String == NamesNoDiagnostic)];

    // in a file of one module, either annotation suppresses the codes it names in the whole file, wherever it is written; other codes are published.
    [TestMethod]
    [DataRow("'@Ignore RDC01001", DisplayName = "'@Ignore, in the declarations section")]
    [DataRow("'@IgnoreModule RDC01001", DisplayName = "'@IgnoreModule, in the declarations section")]
    [DataRow("'@IgnoreModule(RDC01001)", DisplayName = "'@IgnoreModule, its argument in parentheses")]
    [DataRow("'@Ignore RDC01001 : a false positive", DisplayName = "'@Ignore, a comment after its argument")]
    public void InAFileOfOneModule_TheCodeNamed_IsSuppressedInTheWholeFile(string annotation)
    {
        var parse = Parse(annotation, "Option Explicit", "Public Sub A()", "End Sub", "Public Sub B()", "End Sub");

        CollectionAssert.AreEqual(new[] { "RDC01002@2" }, Published(parse, found: [Finding("RDC01001", 2), Finding("RDC01002", 2), Finding("RDC01001", 4)]));
    }

    // text left over after the annotation leaves it without effect (RDC00425): it suppresses nothing, not even with no argument, and no argument is told.
    [TestMethod]
    [DataRow("'@Ignore RDC01001 a false positive", DisplayName = "words after the argument")]
    [DataRow("'@Ignore RDC01001 ' a false positive", DisplayName = "an apostrophe after the argument")]
    [DataRow("'@IgnoreModule = for now", DisplayName = "no argument, and text")]
    [DataRow("'@Ignore Nonsense a false positive", DisplayName = "an argument that names nothing, and words")]
    public void AnAnnotationWithTextAfterIt_SuppressesNothing_AndTellsNothing(string annotation)
    {
        var parse = Parse(annotation, "Option Explicit");

        CollectionAssert.AreEqual(new[] { "RDC01001@1" }, Published(parse, found: [Finding("RDC01001", 1)]));
    }

    [TestMethod]
    public void InAFileOfBlocks_AnAnnotationWithTextAfterIt_SuppressesNothing()
        => CollectionAssert.AreEqual(new[] { "RDC01001@2" },
            Published(ParseBlocks("Class Account", "    '@IgnoreModule RDC01001 for now", "    Public Balance As Currency", "End Class"),
                found: [Finding("RDC01001", 2)]));

    // in a procedure's body, the annotation names its codes as anywhere else: it is no '@Ignore of every code.
    [TestMethod]
    public void AnAnnotationInAProcedureBody_SuppressesOnlyTheCodeItNames()
    {
        var parse = Parse("Option Explicit", "Public Sub A()", "    '@Ignore RDC01001", "    Debug.Print 1", "End Sub");

        CollectionAssert.AreEqual(new[] { "RDC01002@3" }, Published(parse, found: [Finding("RDC01001", 3), Finding("RDC01002", 3)]));
    }

    [TestMethod]
    public void AnAnnotationBelowAProcedure_StillSuppressesInTheWholeFile()
    {
        var parse = Parse("Option Explicit", "Public Sub A()", "End Sub", "'@Ignore RDC01001", "Public Sub B()", "End Sub");

        CollectionAssert.AreEqual(Array.Empty<string>(), Published(parse, found: [Finding("RDC01001", 1), Finding("RDC01001", 4)]));
    }

    [TestMethod]
    public void SeveralCodes_AreEachSuppressed()
        => CollectionAssert.AreEqual(new[] { "RDC01003@1" },
            Published(Parse("'@Ignore RDC01001, RDC01002", "Option Explicit"),
                found: [Finding("RDC01001", 1), Finding("RDC01002", 1), Finding("RDC01003", 1)]));

    // what a module written for legacy Rubberduck suppresses: the inspection's name stands for the codes that took its place, one or several.
    [TestMethod]
    public void ALegacyInspectionName_SuppressesTheCodesThatTookItsPlace()
    {
        Assert.IsTrue(LegacyInspectionNames.TryGetCodes("IsMissingOnInappropriateArgument", out var codes), "the alias the test is about");
        CollectionAssert.AreEquivalent(new[] { "RDC00207", "RDC00218" }, codes.Select(code => code.ToString()).ToArray());

        CollectionAssert.AreEqual(new[] { "RDC00101@1" }, Published(Parse("'@Ignore IsMissingOnInappropriateArgument", "Option Explicit"),
            found: [Finding("RDC00207", 1), Finding("RDC00218", 1), Finding("RDC00101", 1)]));
    }

    // an extension's code is written as a code: one the platform does not know is still a code, and suppresses that extension's findings.
    [TestMethod]
    public void AnExtensionsCode_IsSuppressed_AndIsNoArgumentThatNamesNothing()
    {
        var parse = Parse("'@IgnoreModule XYZ00042", "Option Explicit");

        CollectionAssert.AreEqual(Array.Empty<string>(), Published(parse, found: [Finding("XYZ00042", 1)]));
        Assert.IsEmpty(Told(parse));
    }

    // no argument: every code that can be disabled. A language error is published whatever the annotation says.
    [TestMethod]
    public void NoArgument_SuppressesEveryCodeThatCanBeDisabled_AndNoLanguageError()
        => CollectionAssert.AreEquivalent(new[] { "VBC01027@1", "VBR00011@1", "VBA00001@1" }, Published(Parse("'@IgnoreModule", "Option Explicit"),
            found: [Finding("RDC01001", 1), Finding("XYZ00042", 1), Finding("VBC01027", 1), Finding("VBR00011", 1), Finding("VBA00001", 1)]));

    [TestMethod]
    public void ALanguageErrorNamed_IsPublished_AndItsArgumentIsTold()
    {
        var parse = Parse("'@Ignore VBC01027", "Option Explicit");

        CollectionAssert.AreEqual(new[] { "VBC01027@1" }, Published(parse, AnalysisPhase.Runtime, found: [Finding("VBC01027", 1)]));
        var told = Assert.ContainsSingle(Told(parse));
        Assert.AreEqual(string.Format(CultureInfo.CurrentCulture, SuppressionMessagesOf("NamesALanguageError"), "Ignore", "VBC01027"), told.Message);
    }

    // RDC00418: a Warning at the argument, naming it; the annotation suppresses nothing for it, and what its other arguments name is suppressed.
    [TestMethod]
    public void AnArgumentThatNamesNothing_IsTold_AtTheArgument_AndSuppressesNothing()
    {
        var parse = Parse("'@Ignore Nonsense, RDC01001", "Option Explicit");

        var told = Assert.ContainsSingle(Told(parse));
        Assert.AreEqual(DiagnosticSeverity.Warning, told.Severity);
        Assert.AreEqual(new Range(new Position(0, "'@Ignore ".Length), new Position(0, "'@Ignore Nonsense".Length)), told.Range);
        Assert.AreEqual(string.Format(CultureInfo.CurrentCulture, SuppressionMessagesOf("NamesNoDiagnostic"), "Ignore", "Nonsense"), told.Message);
        CollectionAssert.AreEqual(new[] { "RDC01002@1", $"{NamesNoDiagnostic}@0" },
            Published(parse, found: [Finding("RDC01001", 1), Finding("RDC01002", 1)]));
    }

    // the static phase tells it, once: a client pushed to publishes the static phase before the runtime phase adds to it. Disabled, it is not told.
    [TestMethod]
    [DataRow(AnalysisPhase.Static, true)]
    [DataRow(AnalysisPhase.Runtime, false)]
    [DataRow(AnalysisPhase.All, true)]
    public void AnArgumentThatNamesNothing_IsToldByTheStaticPhase(AnalysisPhase phase, bool told)
    {
        var parse = Parse("'@Ignore Nonsense", "Option Explicit");

        Assert.AreEqual(told, Published(parse, phase).Contains($"{NamesNoDiagnostic}@0"));
        Assert.IsEmpty(Published(parse, phase, new HashSet<RDCoreDiagnosticCode> { IgnoreAnnotations.NamesNoDiagnostic }));
    }

    // a name and a string are one argument (the SDK's binding), for the code and for the legacy inspection's name alike: nothing is told, and it is suppressed.
    [TestMethod]
    [DataRow("'@Ignore RDC01001", DisplayName = "a name")]
    [DataRow("'@Ignore \"RDC01001\"", DisplayName = "a string")]
    [DataRow("'@IgnoreModule(\"RDC01001\")", DisplayName = "a string in parentheses")]
    [DataRow("'@Ignore \"Nonsense\", RDC01001", DisplayName = "a string that names nothing, then a name")]
    public void ANameAndAString_AreTheSameArgument(string annotation)
    {
        var parse = Parse(annotation, "Option Explicit");

        CollectionAssert.AreEqual(new[] { "RDC01002@1" }, Published(parse, AnalysisPhase.Runtime, found: [Finding("RDC01001", 1), Finding("RDC01002", 1)]));
        var told = Told(parse);
        Assert.AreEqual(annotation.Contains("Nonsense", StringComparison.Ordinal) ? 1 : 0, told.Length);
        Assert.IsTrue(told.All(diagnostic => diagnostic.Message.Contains("Nonsense", StringComparison.Ordinal)), "only the argument that names nothing");
    }

    // an argument that is neither a name nor a string names nothing: it is told at the argument, and what the others name is suppressed.
    [TestMethod]
    public void AnArgumentThatIsNeitherANameNorAString_NamesNothing_AndIsToldAtTheArgument()
    {
        var parse = Parse("'@Ignore 5, RDC01001", "Option Explicit");

        var told = Assert.ContainsSingle(Told(parse));
        Assert.AreEqual(new Range(new Position(0, "'@Ignore ".Length), new Position(0, "'@Ignore 5".Length)), told.Range);
        CollectionAssert.AreEqual(new[] { "RDC01002@1", $"{NamesNoDiagnostic}@0" }, Published(parse, found: [Finding("RDC01001", 1), Finding("RDC01002", 1)]));
    }

    // an argument left out of the list ('@Ignore A, , B) is a hole: it ignores no code and is told as none, and the ones written around it are read. The
    // parser's grammar has no such argument yet (card annotation-left-out-argument-parse), so the annotation is made as the SDK's binding reads one.
    [TestMethod]
    public void AnArgumentLeftOut_IgnoresNothing_AndTheOnesAroundItAreRead()
    {
        SyntaxNodeId Id() => new(File.ToString(), [++_nodes]);
        SourceLocation At(int column) => new() { Uri = File, Range = new SourceRange(0, column, 0, column + 8) };
        var annotation = new AnnotationTriviaNode(Id(), At(0), "Ignore",
            [new SimpleNameExpressionNode(Id(), At(10), "RDC01001"), new MissingArgumentNode(Id(), At(20)), new SimpleNameExpressionNode(Id(), At(30), "RDC01002")]);

        var bound = CoreAnnotations.Catalogue.Bind(annotation)!;

        Assert.IsTrue(bound.Arguments[1].IsLeftOut, "premise: the hole is kept in the list");
        CollectionAssert.AreEquivalent(new[] { "RDC01001", "RDC01002" }, IgnoreAnnotations.CodesOf(bound)!.Select(code => code.ToString()).ToArray());
        Assert.IsEmpty(IgnoreAnnotations.NamingNothing(bound));
    }

    private int _nodes;

    // a platform no extension of declares the annotation: it is no annotation the platform knows (RDC00419), which suppresses nothing and tells nothing.
    [TestMethod]
    public void WhereNoExtensionDeclaresTheAnnotation_ItSuppressesNothing_AndTellsNothing()
    {
        var parse = Parse("'@Ignore RDC01001, Nonsense", "Option Explicit");
        var undeclared = new AnnotationCatalogue([]);

        CollectionAssert.AreEqual(new[] { "RDC01001@1" }, Published(parse, catalogue: undeclared, found: [Finding("RDC01001", 1)]));
        Assert.IsEmpty(IgnoreAnnotations.Apply(File, parse, [], AnalysisPhase.All, NoneDisabled, undeclared));
    }

    [TestMethod]
    public void ADocumentWithNoSuppression_IsPublishedAsFound()
    {
        Diagnostic[] found = [Finding("RDC01001", 1)];
        Assert.AreSame(found, IgnoreAnnotations.Apply(File, Parse("'@Folder(\"Parent\")", "Option Explicit"), found, AnalysisPhase.All, NoneDisabled, CoreAnnotations.Catalogue));
    }

    // a file of blocks: '@IgnoreModule suppresses in the module it is in, a block's or the file's own; '@Ignore inside a block suppresses nothing, as its
    // form is the line above a block's header.
    [TestMethod]
    public void InAFileOfBlocks_IgnoreModule_SuppressesInItsOwnModule_AndIgnoreInNone()
    {
        var parse = ParseBlocks(
            "Public Sub Own()",     // 0
            "End Sub",
            "Class Account",        // 2
            "    '@IgnoreModule RDC01001",
            "    Public Sub Deposit()",
            "    End Sub",
            "End Class",
            "Module Logger",        // 7
            "    '@Ignore RDC01001",
            "    Public Sub Log()",
            "    End Sub",
            "End Module");
        Assert.HasCount(2, parse.BlockModules, "the premise: a file of two blocks");

        CollectionAssert.AreEqual(new[] { "RDC01001@0", "RDC01001@9" },
            Published(parse, found: [Finding("RDC01001", 0), Finding("RDC01001", 4), Finding("RDC01001", 9)]));
    }

    // the comment lines directly above a block's header are its module's (the SDK's binding): '@Ignore there suppresses in that block alone.
    [TestMethod]
    public void InAFileOfBlocks_IgnoreAboveABlocksHeader_SuppressesInThatBlock()
    {
        var parse = ParseBlocks(
            "Public Sub Own()",     // 0
            "End Sub",
            "'@Ignore RDC01001",    // 2
            "Class Account",
            "    Public Sub Deposit()",
            "    End Sub",
            "End Class",
            "Module Logger",        // 7
            "    Public Sub Log()",
            "    End Sub",
            "End Module");
        var account = new RDCoreDocument(File, parse).ParseOf(parse.BlockModules[0].Uri);
        Assert.HasCount(1, account!.GetHeaderAnnotations(), "the premise: the annotation is a header annotation of Account's module");

        CollectionAssert.AreEqual(new[] { "RDC01001@0", "RDC01001@8", "RDC01002@4" }, Published(parse,
            found: [Finding("RDC01001", 0), Finding("RDC01001", 4), Finding("RDC01001", 8), Finding("RDC01002", 4)]));
    }

    // the same, on the file's first line: no code of the file's own module is above it.
    [TestMethod]
    [DataRow("Ignore", DisplayName = "'@Ignore")]
    [DataRow("IgnoreModule", DisplayName = "'@IgnoreModule")]
    public void InAFileOfBlocks_AnAnnotationOnTheFirstLine_AboveABlocksHeader_SuppressesInThatBlock(string name)
    {
        var parse = ParseBlocks(
            $"'@{name} RDC01001",   // 0
            "Class Account",
            "    Public Sub Deposit()",
            "    End Sub",
            "End Class",
            "Module Logger",        // 5
            "    Public Sub Log()",
            "    End Sub",
            "End Module");
        var account = new RDCoreDocument(File, parse).ParseOf(parse.BlockModules[0].Uri);
        Assert.HasCount(1, account!.GetHeaderAnnotations(), "the premise: the annotation is a header annotation of Account's module");

        CollectionAssert.AreEqual(new[] { "RDC01001@6", "RDC01002@2" }, Published(parse,
            found: [Finding("RDC01001", 2), Finding("RDC01001", 6), Finding("RDC01002", 2)]));
    }

    [TestMethod]
    public void InAFileOfBlocks_IgnoreModuleAboveABlocksHeader_SuppressesInThatBlock()
    {
        var parse = ParseBlocks(
            "Public Sub Own()",         // 0
            "End Sub",
            "'@IgnoreModule RDC01001",  // 2
            "Class Account",
            "    Public Sub Deposit()",
            "    End Sub",
            "End Class",
            "Module Logger",            // 7
            "    Public Sub Log()",
            "    End Sub",
            "End Module");
        var account = new RDCoreDocument(File, parse).ParseOf(parse.BlockModules[0].Uri);
        Assert.HasCount(1, account!.GetHeaderAnnotations(), "the premise: the annotation is on the lines Account's module is given");

        CollectionAssert.AreEqual(new[] { "RDC01001@0", "RDC01001@8", "RDC01002@4" }, Published(parse,
            found: [Finding("RDC01001", 0), Finding("RDC01001", 4), Finding("RDC01001", 8), Finding("RDC01002", 4)]));
    }

    [TestMethod]
    public void InAFileOfBlocks_IgnoreModuleOutsideEveryBlock_SuppressesInTheFilesOwnModule()
        => CollectionAssert.AreEqual(new[] { "RDC01001@4" }, Published(
            ParseBlocks("'@IgnoreModule RDC01001", "Public Sub Own()", "End Sub", "Class Account", "    Public Sub Deposit()", "    End Sub", "End Class"),
            found: [Finding("RDC01001", 1), Finding("RDC01001", 4)]));

    private static string SuppressionMessagesOf(string key)
        => new System.Resources.ResourceManager("RDCore.LanguageServer.Diagnostics.SuppressionMessages", typeof(IgnoreAnnotations).Assembly)
            .GetString(key, CultureInfo.CurrentUICulture)!;
}
