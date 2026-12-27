using RDCore.Parsing;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using System.Collections.Immutable;

namespace RDCore.Tests.Semantics;

/// <summary>
/// RD-VBAL §5.1: the module of a file and of each of its blocks, and its directives (<see cref="ModuleAssembly"/>). Each is read from its file as the parser
/// reads it (<see cref="ModulePart.PartsOf"/>).
/// </summary>
[TestClass]
public sealed class ModuleAssemblyTests
{
    private static readonly Uri First = new("file:///c:/ws/First.bas");
    private static readonly Uri Second = new("file:///c:/ws/Second.bas");

    // the source of a file: its lines, which a DataRow writes with | between them.
    private static string Source(string lines) => string.Join("\r\n", lines.Split('|')) + "\r\n";

    // the files are module files, in a workspace that allows their blocks.
    private static IEnumerable<ModulePart> PartsOf(Uri file, string name, ModuleType kind, string lines)
        => ModulePart.PartsOf(file, name, kind, FileLevelStatementsOn.Parser().Parse(file, Source(lines)));

    private static string TextAt(string lines, SourceRange range)
        => lines.Split('|')[range.Start.Line][range.Start.Character..range.End.Character];

    private static AssembledModule Single(ImmutableArray<AssembledModule> modules, string name)
        => modules.Single(module => string.Equals(module.Name, name, StringComparison.OrdinalIgnoreCase));

    // Creatable says what other projects may do with a class, so it is redundant on a class that no other project sees, and on no other.
    [TestMethod]
    [DataRow("Creatable Class Account|End Class", true, DisplayName = "no visibility")]
    [DataRow("Private Creatable Class Account|End Class", true, DisplayName = "Private")]
    [DataRow("Public Creatable Class Account|End Class", false, DisplayName = "Public")]
    public void Creatable_IsRedundant_OnAClassNoOtherProjectSees(string lines, bool isRedundant)
    {
        var account = Single(ModuleAssembly.Of(PartsOf(First, "First", ModuleType.StdModule, lines)).Modules, "Account");

        Assert.IsTrue(account.Directives.Creatable);
        Assert.AreEqual(isRedundant ? ("Creatable", RedundantStatementKind.CreatableNotExposed) : default,
            account.Redundant.Select(entry => (TextAt(lines, entry.Location.Range), entry.Kind)).SingleOrDefault());
    }

    // the header of a Class block alone says whether other projects see the class: an '@Exposed in the block is read by nothing, whatever the header says,
    // and is redundant there.
    [TestMethod]
    [DataRow("Public Class Account|'@Exposed|End Class", true, RedundantStatementKind.ExposedAnnotation, DisplayName = "Public")]
    [DataRow("Private Class Account|'@Exposed|End Class", false, RedundantStatementKind.ExposedAnnotation, DisplayName = "Private")]
    [DataRow("Class Account|'@Exposed|End Class", false, RedundantStatementKind.ExposedAnnotationWithoutVisibility,
        DisplayName = "no visibility")]
    public void AnExposedAnnotation_InAClassBlock_IsRedundant_AndTheHeaderSaysWhetherTheClassIsExposed(
        string lines, bool isExposed, RedundantStatementKind expectedKind)
    {
        var account = Single(ModuleAssembly.Of(PartsOf(First, "First", ModuleType.StdModule, lines)).Modules, "Account");

        Assert.AreEqual(isExposed, account.Directives.Exposed);
        var redundant = account.Redundant.Single();
        Assert.AreEqual(expectedKind, redundant.Kind);
        Assert.AreEqual((First, "@Exposed"), (redundant.Location.Uri, TextAt(lines, redundant.Location.Range)));
    }

    // MS-VBAL §4.2: an attribute is true for True and for a whole number other than 0, as MS-VBA reads it (observed in Excel for VB_PredeclaredId).
    [TestMethod]
    [DataRow("-1", true, DisplayName = "-1")]
    [DataRow("True", true, DisplayName = "True")]
    [DataRow("0", false, DisplayName = "0")]
    public void APredeclaredIdAttribute_IsTrue_ForANumberOtherThanZero(string value, bool isPredeclared)
    {
        var module = Single(ModuleAssembly.Of(PartsOf(First, "Account", ModuleType.ClassModule,
            "VERSION 1.0 CLASS|BEGIN|  MultiUse = -1  'True|END|Attribute VB_Name = \"Account\"|Attribute VB_PredeclaredId = " + value)).Modules, "Account");

        Assert.AreEqual(isPredeclared, module.Directives.PredeclaredId);
    }

    // an annotation with text left over after it states nothing: the words are no comment, which a colon starts. An argument in parentheses is ignored.
    [TestMethod]
    [DataRow("'@PredeclaredId", true, DisplayName = "the annotation alone")]
    [DataRow("'@PredeclaredId : for now", true, DisplayName = "a comment after it")]
    [DataRow("'@PredeclaredId(\"x\")", true, DisplayName = "an argument in parentheses")]
    [DataRow("'@PredeclaredId temporary", false, DisplayName = "a word after it")]
    [DataRow("'@PredeclaredId ' for now", false, DisplayName = "an apostrophe after it")]
    public void APredeclaredIdAnnotation_StatesTheDirective_UnlessTextIsLeftOverAfterIt(string annotation, bool isPredeclared)
    {
        var account = Single(ModuleAssembly.Of(PartsOf(First, "First", ModuleType.StdModule, $"Class Account|{annotation}|End Class")).Modules, "Account");

        Assert.AreEqual(isPredeclared, account.Directives.PredeclaredId);
    }

    [TestMethod]
    public void AnExposedAnnotationWithTextAfterIt_IsNoRedundantStatement()
        => Assert.IsEmpty(Single(ModuleAssembly.Of(PartsOf(First, "First", ModuleType.StdModule, "Public Class Account|'@Exposed to all|End Class")).Modules, "Account")
            .Redundant);

    // MS-VBAL §4.2: of two modules of one name neither is the module: each is reported where it says its name.
    [TestMethod]
    public void TwoModulesOfOneName_AreRefused_AtEachName()
    {
        var block = "Module Helpers|End Module";

        var (modules, refused) = ModuleAssembly.Of(
        [
            .. PartsOf(First, "Helpers", ModuleType.StdModule, "Attribute VB_Name = \"Helpers\""),
            .. PartsOf(Second, "Second", ModuleType.StdModule, block),
        ]);

        Assert.IsFalse(modules.Any(module => module.Name == "Helpers"));
        var errors = refused.Single(module => module.Name == "Helpers").Errors;
        Assert.IsTrue(errors.All(error => error.ErrorId == (int)VBCompileErrorId.NameConflictsWithModuleProjectOrLibrary), string.Join("; ", errors));
        CollectionAssert.AreEquivalent(new[] { First, Second }, errors.Select(error => error.Location.Uri).ToArray());
        Assert.AreEqual("Helpers", TextAt(block, errors.Single(error => error.Location.Uri == Second).Location.Range));
    }

    // what a block states is its module's, a header's words and the annotation; what it does not state is what a module that states nothing has, but the
    // class of a block is not creatable unless its header says so.
    [TestMethod]
    public void TheDirectivesOfABlock_AreWhatItStates_AndTheDefaultsOtherwise()
    {
        var (modules, _) = ModuleAssembly.Of(PartsOf(First, "First", ModuleType.StdModule,
            "Public Creatable Class Account|'@PredeclaredId|End Class|Class Ledger|End Class|Private Module Helpers|End Module"));

        var account = Single(modules, "Account").Directives;
        Assert.IsTrue(account.Exposed);
        Assert.IsTrue(account.Creatable);
        Assert.IsTrue(account.PredeclaredId);
        Assert.AreEqual(ModuleDirectives.None.Extensible, account.Extensible);
        Assert.AreEqual(ModuleDirectives.None with { Creatable = false }, Single(modules, "Ledger").Directives, "a header that states nothing");
        Assert.IsTrue(Single(modules, "Helpers").Directives.PrivateModule);
    }

    // the module of a file keeps its parse, and has the directives its tree states.
    [TestMethod]
    [DataRow("Attribute VB_Name = \"Account\"|Option Explicit|Option Private Module|Option Base 1", ModuleType.StdModule, DisplayName = "a standard module")]
    [DataRow("VERSION 1.0 CLASS|BEGIN|  MultiUse = -1  'True|END|Attribute VB_Name = \"Account\"|Attribute VB_Creatable = False"
        + "|Attribute VB_PredeclaredId = True|Attribute VB_Exposed = True|Option Compare Text", ModuleType.ClassModule, DisplayName = "a class module")]
    [DataRow("Attribute VB_Name = \"Account\"|Attribute VB_PredeclaredId = -1", ModuleType.ClassModule, DisplayName = "an attribute written as a number")]
    public void AFilesModule_KeepsItsParse_AndTheDirectivesOfItsTree(string lines, ModuleType kind)
    {
        var part = PartsOf(First, "Account", kind, lines).Single();

        var account = Single(ModuleAssembly.Of([part]).Modules, "Account");

        Assert.AreSame(part.Parse, account.Parse);
        Assert.AreEqual(part.Parse.SyntaxTree.GetModuleDirectives(), account.Directives);
        Assert.AreEqual(lines.Contains("VB_PredeclaredId", StringComparison.Ordinal), account.Directives.PredeclaredId);
        Assert.IsEmpty(account.Redundant);
    }
}
