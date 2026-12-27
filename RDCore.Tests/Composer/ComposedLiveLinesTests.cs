using RDCore.Runtime.Composer;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Extensibility.Annotations;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Workspace;
using RDCore.Tests.Cli;
using System.IO.Abstractions.TestingHelpers;

namespace RDCore.Tests.Composer;

/// <summary>
/// <strong>MS-VBAL §3.4</strong>: the documents of a composed program hold the live lines of its files alone, as the project's constants and each module's own
/// choose them: what a host reads of them (annotations, procedures, headers, interfaces) is what was compiled. Each is read from the composition as a host
/// loads it, written and read back.
/// </summary>
[TestClass]
public sealed class ComposedLiveLinesTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-live-lines");

    // no extension declares an annotation here: each annotates the declaration it is written directly above, else the module (RD-VBAL §3.0.1.1).
    private static readonly AnnotationCatalogue Undeclared = new([]);

    // the documents of a project of these files, whose constant DEBUGMODE has a value.
    private static async Task<IReadOnlyList<RDCoreDocument>> ComposeAsync(
        string constant, ProgramCompositionOptions? options, params (string Name, string Source)[] files)
    {
        var modules = string.Join(", ", files.Select(file => $"{{ \"RelativeUri\": \"{file.Name}\" }}"));
        var fileSystem = new MockFileSystem(files.ToDictionary(file => Path.Combine(Root, file.Name), file => new MockFileData(file.Source)));
        fileSystem.AddFile(Path.Combine(Root, ProjectFile.FileName), new MockFileData(
            $"{{ \"Version\": \"0.1.0\", \"ProjectInfo\": {{ \"Name\": \"Composed\", \"Modules\": [ {modules} ], "
            + $"\"PrecompilerConstants\": {{ \"DEBUGMODE\": \"{constant}\" }} }} }}"));

        var composed = await ProgramComposer.ComposeImageAsync(Root, options, default, fileSystem);
        await composed.Loaded.DisposeAsync();
        return ProgramCompositionImage.Of(composed.Image.ToJson(), "the composition").Documents;
    }

    // the document of a project of one standard module, whose lines are separated with a |.
    private static async Task<RDCoreDocument> ComposeProgramAsync(string constant, string lines, ProgramCompositionOptions? options = null)
        => Assert.ContainsSingle(await ComposeAsync(constant, options, ("Program.bas", ModuleWorkspace.StandardModule("Program", lines.Split('|')))));

    private static string NamesOf(IEnumerable<SyntaxNode> annotations)
        => string.Join(",", annotations.OfType<AnnotationTriviaNode>().Select(annotation => annotation.Name));

    [TestMethod]
    [DataRow("0", "#If DEBUGMODE Then|'@AllowAnonymous|'@Authorize \"Admins\"|'@Service|#End If", "", DisplayName = "dead")]
    [DataRow("1", "#If DEBUGMODE Then|'@AllowAnonymous|'@Authorize \"Admins\"|'@Service|#End If", "AllowAnonymous,Authorize,Service", DisplayName = "live")]
    [DataRow("0", "#If Not DEBUGMODE Then|'@A|#Else|'@B|#End If", "A", DisplayName = "the #If of an #Else")]
    [DataRow("0", "#If DEBUGMODE Then|'@A|#ElseIf DEBUGMODE = 0 Then|'@B|#Else|'@C|#End If", "B", DisplayName = "an #ElseIf")]
    [DataRow("2", "#If DEBUGMODE = 0 Then|'@A|#ElseIf DEBUGMODE = 1 Then|'@B|#Else|'@C|#End If", "C", DisplayName = "an #Else")]
    [DataRow("0", "#If DEBUGMODE Then|#If DEBUGMODE = 0 Then|'@A|#End If|#End If", "", DisplayName = "a true condition nested in a dead branch")]
    [DataRow("0", "#Const DEBUGMODE = 1|#If DEBUGMODE Then|'@A|#Else|'@B|#End If", "A", DisplayName = "the module's own #Const over the project's")]
    public async Task TheAnnotationsOfAModule_AreThoseOfItsLiveBranches(string constant, string declarations, string expected)
    {
        var document = await ComposeProgramAsync(constant, declarations + "|Public Sub Main()|End Sub");

        Assert.AreEqual(expected, NamesOf(document.Parse.GetModuleAnnotations(Undeclared)));
    }

    // a dead procedure is not in the document, whatever a host would take it for by its name or its annotation, and does not end the declarations section, so
    // what is written after it annotates the module.
    [TestMethod]
    [DataRow("0", "Count", "Authorize", DisplayName = "dead")]
    [DataRow("1", "Run,Count", "", DisplayName = "live")]
    public async Task TheProceduresOfAModule_AreThoseOfItsLiveBranches(string constant, string procedures, string annotations)
    {
        var document = await ComposeProgramAsync(constant, "#If DEBUGMODE Then|'@HttpGet(\"dump\")|Public Sub Run(ByVal App As Object)|End Sub|#End If|"
            + "'@Authorize \"Admins\"||Public Function Count() As Long|End Function");

        Assert.AreEqual(procedures, string.Join(",", document.Parse.SyntaxTree!.Children.OfType<MemberDeclarationNode>().Select(member => member.Name)));
        Assert.AreEqual(annotations, NamesOf(document.Parse.GetModuleAnnotations(Undeclared)));
    }

    [TestMethod]
    [DataRow("#If DEBUGMODE Then|'@Dead|Public Function Count(ByVal A As Long) As Long|End Function|#Else|'@Live|Public Function Count(ByVal B As Long) As Long|"
        + "End Function|#End If", "Live", DisplayName = "a function in each branch")]
    [DataRow("#If DEBUGMODE Then|Public Function Count(ByVal A As Long) As Long|#Else|Public Function Count(ByVal B As Long) As Long|#End If|    Count = 1|"
        + "End Function", "", DisplayName = "a header in each branch, one body")]
    public async Task AProcedureWrittenInEachBranch_IsTheLiveOne_WithItsParametersAndAnnotations(string lines, string annotations)
    {
        var document = await ComposeProgramAsync("0", lines);

        var function = Assert.ContainsSingle(document.Parse.SyntaxTree!.Children.OfType<MemberDeclarationNode>());
        Assert.AreEqual("B", Assert.ContainsSingle(function.Children.OfType<ParameterDeclarationNode>()).Name);
        Assert.IsEmpty(function.HeaderAlternatives);
        Assert.AreEqual(annotations, NamesOf(document.Parse.GetAnnotations(function, Undeclared)));
    }

    [TestMethod]
    public async Task AnImplementsOfADeadBranch_IsNoInterfaceOfTheClass()
    {
        var documents = await ComposeAsync("0", null,
            ("IHook.cls", ModuleWorkspace.ClassModule("IHook", "Public Sub Run()", "End Sub")),
            ("Orders.cls", ModuleWorkspace.ClassModule("Orders", "#If DEBUGMODE Then", "Implements IHook", "#End If", "Private Sub IHook_Run()", "End Sub")));

        var orders = documents.Single(document => document.File.AbsolutePath.EndsWith("/Orders.cls", StringComparison.Ordinal));
        Assert.IsEmpty(orders.Parse.SyntaxTree!.GetImplementedInterfaceNames());
    }

    // MS-VBAL §3.4.1: a #Const is its module's alone, and each block of a file is a module: the project's value is the one the file's own module reads.
    [TestMethod]
    public async Task TheConstantOfOneModuleOfAFile_ChoosesNoBranchOfAnother()
    {
        var document = await ComposeProgramAsync("0", "#If DEBUGMODE Then|'@Flag|#End If|Public Sub Main()|End Sub|"
            + "Module Switches|#Const DEBUGMODE = 1|Public Const Switched As Long = 1|End Module",
            new ProgramCompositionOptions { Workspace = FileLevelStatementsOn.Options() });

        Assert.AreEqual("Switches", Assert.ContainsSingle(document.Parse.BlockModules).Name);
        Assert.AreEqual("", NamesOf(document.ParseOf(document.File)!.GetModuleAnnotations(Undeclared)));
    }

    // the text as written has no error, and its live lines have no End Sub.
    [TestMethod]
    public async Task LiveLinesWithASyntaxError_KeepTheProgramFromBeingComposed_AndTheirModuleIsNamed()
    {
        var refused = await Assert.ThrowsExactlyAsync<ProgramCompositionException>(
            () => ComposeProgramAsync("0", "Public Sub Main()|#If DEBUGMODE Then|End Sub|#End If"));

        Assert.StartsWith("Program: ", Assert.ContainsSingle(refused.Problems));
    }

    // a file whose block a dead branch splits was read from its live lines to be loaded: its First is still the parse of the text as written.
    [TestMethod]
    public async Task ADocumentReadFromItsLiveLines_KeepsTheParseOfTheTextAsWritten()
    {
        var document = await ComposeProgramAsync("0", "#If DEBUGMODE Then|'@Flag|#End If|Public Sub Main()|Dim n As Long|"
            + "#If DEBUGMODE Then|If n = 1 Then|#Else|If n = 2 Then|#End If|n = 3|End If|End Sub");

        Assert.AreEqual("", NamesOf(document.Parse.Trivia));
        Assert.AreEqual("Flag", NamesOf(document.Parse.First!.Trivia));
    }

    [TestMethod]
    [DataRow("Option Explicit", DisplayName = "no directive")]
    [DataRow("#If DEBUGMODE Then|'@Flag|#End If", DisplayName = "no dead branch")]
    public async Task AFileWithNoDeadBranch_IsReadOnce(string declarations)
    {
        var document = await ComposeProgramAsync("1", declarations + "|Public Sub Main()|End Sub");

        Assert.IsNull(document.Parse.First);
    }
}
