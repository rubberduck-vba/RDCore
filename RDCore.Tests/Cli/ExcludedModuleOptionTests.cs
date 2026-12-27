using RDCore.Parsing;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Workspace;
using RDCore.Symbols;
using RDCore.Tests.Symbols;
using System.IO.Abstractions.TestingHelpers;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §3.4</strong>: an <c>Option</c>, <c>Def&lt;Type&gt;</c> or <c>Implements</c> line in a branch of an <c>#If</c> block that is not live is not
/// part of its module, and has no effect on the program <c>rdc run</c> loads.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 3.4 Conditional Compilation")]
public sealed class ExcludedModuleOptionTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-excluded-options");

    // a project of one program module, whose lines are separated with a |, and of these classes.
    private static async Task<(int Exit, string[] Output, string Error)> RunAsync(
        VBExecutionEngine engine, string lines, params (string Name, string Lines)[] classes)
    {
        var modules = classes.Select(each => ($"{each.Name}.cls", ModuleWorkspace.ClassModule(each.Name, each.Lines.Split('|'))))
            .Prepend(("Program.bas", ModuleWorkspace.StandardModule("Program", lines.Split('|'))));
        var fileSystem = new MockFileSystem();
        ReferencedProjectRunTests.WriteWorkspace(fileSystem, Root, listed: null, ("App", "App", [], [.. modules]));
        return await ReferencedProjectRunTests.RunAsync(fileSystem, Path.Combine(Root, "App"), engine);
    }

    private static async Task AssertPrintsAsync(string expected, VBExecutionEngine engine, string lines, params (string Name, string Lines)[] classes)
    {
        var (exit, output, error) = await RunAsync(engine, lines, classes);

        Assert.AreEqual(0, exit, error);
        Assert.AreEqual(expected, string.Join("|", output), error);
    }

    private const string Bound = "Public Sub Main()|Dim a(3) As Long|Debug.Print LBound(a)|End Sub";
    private const string Compared = "Public Sub Main()|Debug.Print \"a\" = \"A\"|End Sub";
    private const string Implicit = "Public Sub Main()|Dim x|x = 3.7|Debug.Print TypeName(x)|End Sub";

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, "#If False Then|Option Base 1|#End If", Bound, "0", DisplayName = "Option Base, dead")]
    [DataRow(VBExecutionEngine.Compiled, "#If False Then|Option Base 1|#End If", Bound, "0", DisplayName = "Option Base, dead, compiled")]
    [DataRow(VBExecutionEngine.Interpreter, "#If True Then|Option Base 1|#End If", Bound, "1", DisplayName = "Option Base, live")]
    [DataRow(VBExecutionEngine.Interpreter, "#If False Then|Option Base 0|#Else|Option Base 1|#End If", Bound, "1", DisplayName = "the #Else after a dead one")]
    [DataRow(VBExecutionEngine.Compiled, "#Const NEWBASE = 0|#If NEWBASE Then|Option Base 1|#Else|Option Base 0|#End If", Bound, "0",
        DisplayName = "a #Const chooses the branch")]
    [DataRow(VBExecutionEngine.Interpreter, "#If False Then|Option Compare Text|#End If", Compared, "False", DisplayName = "Option Compare Text, dead")]
    [DataRow(VBExecutionEngine.Compiled, "#If False Then|Option Compare Text|#End If", Compared, "False", DisplayName = "Option Compare Text, dead, compiled")]
    [DataRow(VBExecutionEngine.Interpreter, "#If True Then|Option Compare Text|#End If", Compared, "True", DisplayName = "Option Compare Text, live")]
    [DataRow(VBExecutionEngine.Interpreter, "#If False Then|DefInt A-Z|#End If", Implicit, "Double", DisplayName = "DefInt, dead")]
    [DataRow(VBExecutionEngine.Compiled, "#If False Then|DefInt A-Z|#End If", Implicit, "Double", DisplayName = "DefInt, dead, compiled")]
    [DataRow(VBExecutionEngine.Interpreter, "#If True Then|DefInt A-Z|#End If", Implicit, "Integer", DisplayName = "DefInt, live")]
    [DataRow(VBExecutionEngine.Interpreter, "#If False Then|Option Explicit|#End If", "Public Sub Main()|y = 5|Debug.Print y|End Sub", "5",
        DisplayName = "Option Explicit, dead")]
    public Task AModuleDirective_CountsOnlyInALiveBranch(VBExecutionEngine engine, string directives, string program, string expected)
        => AssertPrintsAsync(expected, engine, directives + "|" + program);

    [TestMethod]
    public async Task OptionExplicit_InALiveBranch_RefusesAnUndeclaredName()
    {
        var (exit, _, error) = await RunAsync(VBExecutionEngine.Interpreter, "#If True Then|Option Explicit|#End If|Public Sub Main()|y = 5|End Sub");

        Assert.AreNotEqual(0, exit);
        StringAssert.Contains(error, RDCore.Runtime.LanguageCore.Exceptions.VBCompileError_VariableNotDefined);
    }

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public Task ADeadOptionBase_OfAClassModule_HasNoEffect(VBExecutionEngine engine)
        => AssertPrintsAsync("0", engine, "Public Sub Main()|Dim c As New Crate|Debug.Print c.Low()|End Sub",
            ("Crate", "#If False Then|Option Base 1|#End If|Public Function Low() As Long|Dim a(3) As Long|Low = LBound(a)|End Function"));

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public Task ADeadImplements_AsksForNoMember_AndMakesNoInterface(VBExecutionEngine engine)
        => AssertPrintsAsync("False", engine, "Public Sub Main()|Dim o As New Orders|Debug.Print TypeOf o Is IHook|End Sub",
            ("IHook", "Public Sub Run()|End Sub"), ("Orders", "#If False Then|Implements IHook|#End If"));

    // RD-VBAL §5.1: the module's directives are what its file or its block states (ModuleAssembly), Option Private Module among them.
    [TestMethod]
    [DataRow("False", false, DisplayName = "dead")]
    [DataRow("True", true, DisplayName = "live")]
    public void OptionPrivateModule_IsStatedOnlyInALiveBranch(string condition, bool isPrivate)
    {
        var uri = new Uri("file:///c:/ws/Helpers.bas");
        var text = ModuleWorkspace.StandardModule("Helpers", $"#If {condition} Then", "Option Private Module", "#End If");
        var parser = new ModuleParser();
        var first = parser.Parse(uri, text);
        var dead = isPrivate ? [] : TestDeadBranches.HoldingLine(first, text, "Option Private Module");
        var chosen = LiveParse.Of(first, text, dead, live => parser.Parse(uri, live));

        var module = ModuleAssembly.Of(ModulePart.PartsOf(uri, "Helpers", ModuleType.StdModule, chosen)).Modules.Single();

        Assert.AreEqual(isPrivate, module.Directives.PrivateModule);
    }
}
