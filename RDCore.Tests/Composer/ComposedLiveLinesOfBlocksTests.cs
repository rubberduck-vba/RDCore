using RDCore.Runtime.Composer;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Extensibility.Annotations;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Workspace;
using RDCore.Tests.Cli;
using System.IO.Abstractions.TestingHelpers;

namespace RDCore.Tests.Composer;

/// <summary>
/// <strong>MS-VBAL §3.4</strong>, <strong>RD-VBAL §5.1</strong>: a file's document holds the live lines of the modules its blocks declare too, whose directives
/// are evaluated as each block's module's.
/// </summary>
[TestClass]
public sealed class ComposedLiveLinesOfBlocksTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-live-lines-blocks");
    private static readonly AnnotationCatalogue Undeclared = new([]);

    private static async Task<IReadOnlyList<RDCoreDocument>> ComposeAsync(string constant, params (string Name, string Source)[] files)
    {
        var modules = string.Join(", ", files.Select(file => $"{{ \"RelativeUri\": \"{file.Name}\" }}"));
        var fileSystem = new MockFileSystem(files.ToDictionary(file => Path.Combine(Root, file.Name), file => new MockFileData(file.Source)));
        fileSystem.AddFile(Path.Combine(Root, ProjectFile.FileName), new MockFileData(
            $"{{ \"Version\": \"0.1.0\", \"ProjectInfo\": {{ \"Name\": \"Composed\", \"Modules\": [ {modules} ], "
            + $"\"PrecompilerConstants\": {{ \"DEBUGMODE\": \"{constant}\" }} }} }}"));

        var composed = await ProgramComposer.ComposeImageAsync(
            Root, new ProgramCompositionOptions { Workspace = FileLevelStatementsOn.Options() }, default, fileSystem);
        await composed.Loaded.DisposeAsync();
        return ProgramCompositionImage.Of(composed.Image.ToJson(), "the composition").Documents;
    }

    // what the module of the one block of a document is annotated with.
    private static string AnnotationsOfTheBlock(RDCoreDocument document)
        => string.Join(",", document.ParseOf(Assert.ContainsSingle(document.Parse.BlockModules).Uri)!
            .GetModuleAnnotations(Undeclared).Select(annotation => annotation.Name));

    [TestMethod]
    [DataRow("0", "", DisplayName = "dead")]
    [DataRow("1", "AllowAnonymous", DisplayName = "live")]
    public async Task ADeadBranchInAClassBlock_AnnotatesNothing(string constant, string expected)
    {
        var documents = await ComposeAsync(constant, ("Program.bas", ModuleWorkspace.StandardModule("Program", "Public Sub Main()", "End Sub",
            "Class Orders", "#If DEBUGMODE Then", "'@AllowAnonymous", "#End If", "Public Function Count() As Long", "End Function", "End Class")));

        Assert.AreEqual(expected, AnnotationsOfTheBlock(Assert.ContainsSingle(documents)));
    }

    // the class is written in two files: the dead branch is in the part of the second.
    [TestMethod]
    [DataRow("0", "", DisplayName = "dead")]
    [DataRow("1", "AllowAnonymous", DisplayName = "live")]
    public async Task ADeadBranchInAPartOfAClass_AnnotatesNothing(string constant, string expected)
    {
        var documents = await ComposeAsync(constant,
            ("Orders.cls", ModuleWorkspace.ClassModule("Orders", "Public Function Count() As Long", "End Function")),
            ("More.bas", ModuleWorkspace.StandardModule("More", "Public Sub Main()", "End Sub",
                "Partial Class Orders", "#If DEBUGMODE Then", "'@AllowAnonymous", "#End If", "Public Function Total() As Long", "End Function", "End Class")));

        Assert.AreEqual(expected, AnnotationsOfTheBlock(
            documents.Single(document => document.File.AbsolutePath.EndsWith("/More.bas", StringComparison.Ordinal))));
    }

    [TestMethod]
    [DataRow("0", 0, DisplayName = "dead")]
    [DataRow("1", 1, DisplayName = "live")]
    public async Task AClassBlockWrittenInADeadBranch_IsNoModuleOfTheDocument(string constant, int blocks)
    {
        var document = Assert.ContainsSingle(await ComposeAsync(constant, ("Program.bas", ModuleWorkspace.StandardModule("Program",
            "Public Sub Main()", "End Sub", "#If DEBUGMODE Then", "'@AllowAnonymous", "Class Orders", "Public Function Count() As Long", "End Function", "End Class",
            "#End If"))));

        Assert.HasCount(blocks, document.Parse.BlockModules);
        Assert.HasCount(blocks, document.Parse.Trivia.OfType<AnnotationTriviaNode>());
    }
}
