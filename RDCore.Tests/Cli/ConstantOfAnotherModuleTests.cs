using System.IO.Abstractions.TestingHelpers;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §5.2.3.2</strong>: a name in a constant's value means what it means where the constant is declared, whichever module reads the constant,
/// whichever reads it first and whichever engine runs the reader (Excel: <c>Other.P = K * 2</c> is 14 from a module whose own <c>K</c> is 5).
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.2.3 Module Declarations")]
public sealed class ConstantOfAnotherModuleTests
{
    private static readonly (string Name, string Source)[] Others =
    [
        ("Other", ModuleWorkspace.StandardModule("Other", "Option Explicit",
            "Private Const K = 7", "Private Const T = \"ab\"",
            "Public Const P = K * 2", "Public Const Same = K", "Public Const Negative = -K", "Public Const Text = T & \"!\"",
            "Public Const Through = Far + K",
            "Public Enum Sizing", "    Twice = K * 2", "End Enum",
            "Public Const FromEnum = Twice + 1",
            "Public Function OwnRead() As Long", "    OwnRead = P", "End Function")),
        ("Third", ModuleWorkspace.StandardModule("Third", "Option Explicit", "Private Const K = 100", "Public Const Far = K + 1")),
    ];

    private static readonly (string Name, string Source)[] Classes =
    [
        ("Holder", ModuleWorkspace.ClassModule("Holder", "Option Explicit",
            "Private Const K = 3", "Private Const Q = K * 2", "Public Function Read() As Long", "    Read = Q", "End Function")),
    ];

    private static string Program(string first) => ModuleWorkspace.StandardModule("Program", "Option Explicit",
        "Private Const K = 5", "Private Const T = \"zz\"", "Private Items(1 To Same) As Long",
        "Public Sub Main()",
        "    Dim h As New Holder",
        first,
        "    Debug.Print Numbers()",
        "    Debug.Print Words()",
        "    Debug.Print Local9()",
        "    Debug.Print Defaulted()",
        "    Debug.Print Chosen()",
        "    Debug.Print h.Read() & \" \" & Len(vbCrLf) & \" \" & UBound(Items)",
        "End Sub",
        "Private Function Numbers() As String",
        // each constant is read into a Long: compiled code leaves the text of a constant declared with no type to the interpreter.
        "    Dim a As Long, b As Long, c As Long, d As Long, e As Long, f As Long, g As Long",
        "    a = P: b = Same: c = Negative: d = Through: e = Twice: f = FromEnum: g = K",
        "    Numbers = a & \" \" & b & \" \" & c & \" \" & d & \" \" & e & \" \" & f & \" \" & g",
        "End Function",
        "Private Function Words() As String",
        "    Dim a As String, b As String",
        "    a = Text",
        "    b = T",
        "    Words = a & \" \" & b",
        "End Function",
        "Private Function Local9() As String",
        "    Const K = 9",
        "    Const L = K * 10",
        "    Dim a As Long, b As Long, c As Long",
        "    a = P: b = L: c = K",
        "    Local9 = a & \" \" & b & \" \" & c",
        "End Function",
        "Private Function Defaulted(Optional ByVal V = P) As Long",
        "    Defaulted = V",
        "End Function",
        "Private Function Chosen() As String",
        "    Select Case 14",
        "        Case P: Chosen = \"P\"",
        "        Case Else: Chosen = \"else\"",
        "    End Select",
        "End Function");

    // who reads P first: a procedure of Program, the constant's own module, or an Optional parameter's default, which the interpreter folds in a compiled run too.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, false, "")]
    [DataRow(VBExecutionEngine.Interpreter, true, "")]
    [DataRow(VBExecutionEngine.Interpreter, false, "    OwnRead")]
    [DataRow(VBExecutionEngine.Interpreter, true, "    OwnRead")]
    [DataRow(VBExecutionEngine.Interpreter, false, "    Defaulted")]
    [DataRow(VBExecutionEngine.Interpreter, true, "    Defaulted")]
    [DataRow(VBExecutionEngine.Compiled, false, "")]
    [DataRow(VBExecutionEngine.Compiled, true, "")]
    [DataRow(VBExecutionEngine.Compiled, false, "    OwnRead")]
    [DataRow(VBExecutionEngine.Compiled, true, "    OwnRead")]
    [DataRow(VBExecutionEngine.Compiled, false, "    Defaulted")]
    [DataRow(VBExecutionEngine.Compiled, true, "    Defaulted")]
    public async Task AConstantOfAnotherModule_IsWorkedOutWithThatModulesNames(VBExecutionEngine engine, bool programFirst, string first)
    {
        if (engine is VBExecutionEngine.Compiled)
        {
            CompiledExecutionTests.RequirePayloads();
        }

        var output = programFirst
            ? await ModuleWorkspace.RunProgramFirstAsync(Classes, Others, Program(first), engine)
            : await ModuleWorkspace.RunAsync(Classes, Others, Program(first), engine);

        CollectionAssert.AreEqual(new[] { "14 7 -7 108 14 15 5", "ab! zz", "14 90 9", "14", "P", "6 2 7" }, output, string.Join("|", output));
    }

    [TestMethod]
    public async Task TheReadersOfAConstant_AreCompiled()
    {
        CompiledExecutionTests.RequirePayloads();
        IReadOnlyDictionary<string, RDCore.Runtime.Compiled.CompilationResult> compiled = null!;
        using var running = RDCore.Runtime.Compiled.CompiledExecution.Running(VBExecutionEngine.Compiled);
        await ModuleWorkspace.InspectAsync(Classes, Program(string.Empty), (provider, _, _) =>
        {
            compiled = CompiledExecutionTests.ByName(provider);
            return Task.CompletedTask;
        }, modules: Others, engine: VBExecutionEngine.Compiled);

        var left = new[] { "Numbers", "Words", "Local9", "Chosen" }.Where(name => compiled[name].Body is null)
            .Select(name => $"{name}: {string.Join("; ", compiled[name].Reasons.Select(reason => $"{reason.Kind} {reason.Detail}"))}");
        Assert.AreEqual(string.Empty, string.Join(" | ", left));
    }

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AReader_WithNoConstantOfTheName_ReadsTheSameValue(VBExecutionEngine engine)
    {
        var program = ModuleWorkspace.StandardModule("Program", "Option Explicit", "Public Sub Main()", "    Debug.Print P & \" \" & Through", "End Sub");

        CollectionAssert.AreEqual(new[] { "14 108" }, await ModuleWorkspace.RunAsync([], Others, program, engine));
    }

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AConstantOfAReferencedProject_IsWorkedOutWithItsModulesNames(VBExecutionEngine engine)
    {
        var fileSystem = new MockFileSystem();
        var root = Path.Combine(Path.GetTempPath(), "rdcore-constref-ws");
        ReferencedProjectRunTests.WriteWorkspace(fileSystem, root, ["Console", "Lib"],
            ("Console", "Console", ["Lib"], [("Program.bas", ModuleWorkspace.StandardModule("Program", "Option Explicit",
                "Private Const K = 5", "Public Sub Main()", "    Debug.Print P & \" \" & K", "End Sub"))]),
            ("Lib", "Lib", [], [("Sizes.bas", ModuleWorkspace.StandardModule("Sizes", "Option Explicit", "Private Const K = 7", "Public Const P = K * 2"))]));

        var (exit, output, error) = await ReferencedProjectRunTests.RunAsync(fileSystem, Path.Combine(root, "Console"), engine);

        Assert.AreEqual(0, exit, error);
        CollectionAssert.AreEqual(new[] { "14 5" }, output, string.Join("|", output));
    }

    // what a constant's value raises, and a circle of constants, stay errors of the module that declares them.
    [TestMethod]
    [DataRow("Public Const X = Third.Y", "Public Const Y = Other.X", "names X itself", DisplayName = "a circle through two modules")]
    [DataRow("Public Const X = Third.Y * 2", "Public Const Y As Integer = 30000", "Overflow", DisplayName = "an overflow")]
    public async Task AConstantThatHasNoValue_IsACompileError(string other, string third, string said)
    {
        var errors = await ModuleWorkspace.LoadErrorsAsync([],
            [("Other", ModuleWorkspace.StandardModule("Other", other)), ("Third", ModuleWorkspace.StandardModule("Third", third))],
            ModuleWorkspace.StandardModule("Program", "Public Sub Main()", "    Debug.Print X", "End Sub"));

        StringAssert.Contains(string.Join("; ", errors), said);
    }

    // the value a hint reads for a name (RD-VBAL 5.0.3): the constant's, as its own module says it.
    [TestMethod]
    [DataRow("Public Const P = K", DisplayName = "a Const that names a Const")]
    [DataRow("Public Enum E\r\n    P = K\r\nEnd Enum", DisplayName = "an Enum member that names a Const")]
    public async Task TheStatedValueOfAConstant_IsWorkedOutWithItsModulesNames(string declaration)
    {
        var payload = await ModuleWorkspace.SemanticsAsync([],
            ModuleWorkspace.StandardModule("Program", "Option Explicit", "Private Const K = 5", "Private Items(1 To P) As Long"),
            modules: [("Other", ModuleWorkspace.StandardModule("Other", "Option Explicit", "Private Const K = 7", declaration))]);
        var program = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == "Program");

        var stated = program.Expressions!.Value.Where(fact => fact.Binding?.Fragment.EndsWith(".P", StringComparison.Ordinal) == true)
            .Select(fact => fact.ConstantValue).OfType<VBNumericTypedValue>().Select(value => value.AsDouble).Distinct().ToArray();

        CollectionAssert.AreEqual(new[] { 7d }, stated, string.Join(" ", stated));
    }
}
