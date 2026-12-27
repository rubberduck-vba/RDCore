using RDCore.Runtime.Execution.Frames;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// The strings a constant's value compares are compared under the <c>Option Compare</c> of the module that declares it (<strong>MS-VBAL §5.2.1.1</strong>),
/// whichever module reads it and whatever runs when it is read - as Excel has it, for a <c>Const</c>, an <c>Enum</c> member and the default of an
/// <c>Optional</c> parameter.
/// </summary>
[TestClass]
public sealed class ConstantTextComparisonTests
{
    private const string TextCompare = "Option Compare Text";
    private const string BinaryCompare = "Option Compare Binary";

    private static (string Name, string Source) Module(string name, params string[] body) => (name, StandardModule(name, body));

    private static string Program(params string[] body) => StandardModule("Program", body);

    private static async Task Prints(VBExecutionEngine engine, string[] expected, string program, params (string Name, string Source)[] modules)
        => CollectionAssert.AreEqual(expected, await RunAsync([], modules, program, engine));

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public Task AConstantOfATextModule_ComparesAsAProcedureOfItDoes(VBExecutionEngine engine)
        => Prints(engine, ["True True True True"], Program(
            TextCompare,
            "Const X = (\"a\" = \"A\")",
            "Const Y = (\"B\" > \"a\")",
            "Public Sub Main()",
            "    Dim a As String, b As String",
            "    a = \"a\"",
            "    b = \"B\"",
            "    Debug.Print X & \" \" & Y & \" \" & (a = \"A\") & \" \" & (b > a)",
            "End Sub"));

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public Task AConstant_FollowsTheModuleThatDeclaresIt_NotTheOneThatReadsIt(VBExecutionEngine engine)
        => Prints(engine, ["False True True"], Program(
                TextCompare,
                "Public Const Z = (\"a\" = \"A\")",
                "Public Sub Main()",
                "    Debug.Print Other.X & \" \" & Z & \" \" & Third.W",
                "End Sub"),
            Module("Other", "Public Const X = (\"a\" = \"A\")"),
            Module("Third", TextCompare, "Public Const W = (\"a\" = \"A\")"));

    // the first read is a procedure of a module with the other option, in both directions; the kept value is the declaring module's either way.
    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    [DataRow(VBExecutionEngine.Interpreter, TextCompare, BinaryCompare, "True")]
    [DataRow(VBExecutionEngine.Compiled, TextCompare, BinaryCompare, "True")]
    [DataRow(VBExecutionEngine.Interpreter, BinaryCompare, TextCompare, "False")]
    [DataRow(VBExecutionEngine.Compiled, BinaryCompare, TextCompare, "False")]
    public Task AConstantFirstReadUnderTheOtherOption_KeepsItsOwnModules(VBExecutionEngine engine, string declaring, string reading, string value)
        => Prints(engine, [value, value], Program(
                declaring,
                "Public Const X = (\"a\" = \"A\")",
                "Public Sub Main()",
                "    Reader.Show",
                "    Debug.Print X",
                "End Sub"),
            Module("Reader", reading, "Public Sub Show()", "    Debug.Print Program.X", "End Sub"));

    // a fold inside a fold puts back the outer module's option: what is compared after the name is compared as its own module says.
    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public Task AConstantNamingAnotherModules_StillComparesAsItsOwn(VBExecutionEngine engine)
        => Prints(engine, ["True False"], Program(
                TextCompare,
                "Const Z = (Other.X Or (\"a\" = \"A\"))",
                "Const Z2 = (Other.Y = (\"a\" = \"A\"))",
                "Public Sub Main()",
                "    Debug.Print Z & \" \" & Z2",
                "End Sub"),
            Module("Other", "Public Const X = (\"a\" = \"A\")", "Public Const Y = (\"a\" = \"A\")"));

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public Task AProceduresConstant_AndALikeInOne_CompareAsTheirModule(VBExecutionEngine engine)
        => Prints(engine, ["True True"], Program(
            TextCompare,
            "Const L = (\"ABC\" Like \"a*\")",
            "Public Sub Main()",
            "    Const X = (\"a\" = \"A\")",
            "    Debug.Print X & \" \" & L",
            "End Sub"));

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public Task AComparisonAfterATextConstant_IsTheReadingModulesOwn(VBExecutionEngine engine)
        => Prints(engine, ["True False"], Program(
                "Public Sub Main()",
                "    Dim a As String",
                "    a = \"a\"",
                "    Debug.Print Other.W & \" \" & (a = \"A\")",
                "End Sub"),
            Module("Other", TextCompare, "Public Const W = (\"a\" = \"A\")"));

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    [DataRow(VBExecutionEngine.Interpreter, TextCompare, BinaryCompare, "-1 True")]
    [DataRow(VBExecutionEngine.Compiled, TextCompare, BinaryCompare, "-1 True")]
    [DataRow(VBExecutionEngine.Interpreter, BinaryCompare, TextCompare, "0 False")]
    [DataRow(VBExecutionEngine.Compiled, BinaryCompare, TextCompare, "0 False")]
    public Task AnEnumMember_AndAnOptionalDefault_FollowTheDeclaringModule(VBExecutionEngine engine, string declaring, string reading, string expected)
        => Prints(engine, [expected], Program(
                reading,
                "Public Sub Main()",
                "    Debug.Print E.A & \" \" & F()",
                "End Sub"),
            Module("Declarer", declaring,
                "Public Enum E",
                "    A = (\"a\" = \"A\")",
                "End Enum",
                "Public Function F(Optional ByVal b As Boolean = (\"a\" = \"A\")) As Boolean",
                "    F = b",
                "End Function"));

    // a fold that overflows, or finds a cycle, leaves no scope open.
    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public Task AFoldThatFails_ClosesItsScope()
        => WithHostAsync([], Program(
            TextCompare,
            "Const Big = (\"a\" = \"A\") + 32767 * 2",
            "Const A = B",
            "Const B = A",
            "Public Sub Main()",
            "End Sub"), provider =>
        {
            Assert.AreEqual(0, ((RuntimeCallStack)provider.Session.CallStack).FoldsUnderWay);
            return Task.CompletedTask;
        });
}
