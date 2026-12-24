using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §3.4</strong>: a local declared in a branch of a <c>#If</c> that is not live is not declared. The code of that branch is not compiled, so a
/// name the live code uses that only the branch declares is a name nothing declares: a compile error under <c>Option Explicit</c>, and otherwise a variable
/// the use declares (<strong>MS-VBAL §5.6.10</strong>).
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 3.4 Conditional Compilation")]
public sealed class LocalDeclaredInADeadBranchTests
{
    [TestMethod]
    public async Task ALocalOfTheLiveBranch_IsDeclared()
    {
        var printed = await ModuleWorkspace.RunAsync([], ModuleWorkspace.StandardModule("Program",
            "Option Explicit",
            "#Const DEV = 1",
            "Public Sub Main()",
            "#If DEV Then",
            "    Dim n As Long",
            "#Else",
            "    Dim n As String",
            "#End If",
            "    n = 5",
            "    Debug.Print TypeName(n); n",
            "End Sub"));

        CollectionAssert.AreEqual(new[] { "Long 5" }, printed, string.Join(" | ", printed));
    }

    [TestMethod]
    public async Task ALocalOnlyABranchThatIsNotLiveDeclares_IsNotDefined_UnderOptionExplicit()
    {
        var errors = await ModuleWorkspace.LoadErrorsAsync([], ModuleWorkspace.StandardModule("Program",
            "Option Explicit",
            "#Const DEV = 0",
            "Public Sub Main()",
            "#If DEV Then",
            "    Dim n As Long",
            "#End If",
            "    n = 5",
            "End Sub"));

        Assert.IsTrue(errors.Any(error => error.Contains("Variable not defined", StringComparison.OrdinalIgnoreCase)), string.Join(" | ", errors));
    }

    [TestMethod]
    public async Task ALocalOnlyABranchThatIsNotLiveDeclares_IsDeclaredByItsUse_WithoutOptionExplicit()
    {
        var printed = await ModuleWorkspace.RunAsync([], ModuleWorkspace.StandardModule("Program",
            "#Const DEV = 0",
            "Public Sub Main()",
            "#If DEV Then",
            "    Dim n As String",
            "#End If",
            "    n = 5",
            "    Debug.Print TypeName(n); n",
            "End Sub"));

        CollectionAssert.AreEqual(new[] { "Integer 5" }, printed, string.Join(" | ", printed));
    }

    [TestMethod]
    [DataRow("", "False", "    Dim Total As Long", "    Total = 1", "1", DisplayName = "the dead branch leaves the module's variable")]
    [DataRow("Option Explicit", "False", "    Dim Total As Long", "    Total = 1", "1", DisplayName = "the same under Option Explicit")]
    [DataRow("", "True", "    Dim Total As Long", "    Total = 1", "0", DisplayName = "a live local hides it")]
    [DataRow("", "False", "    Dim Other As Long|#Else|    Dim Total As Long", "    Total = 1", "0", DisplayName = "a local of the live #Else hides it")]
    [DataRow("", "False", "    Dim Total As Long|    Total = 1", "", "0", DisplayName = "a use only the dead branch has")]
    public async Task ADeadLocal_DoesNotHideTheModulesVariable(string option, string condition, string branch, string use, string expected)
        => await AssertBothEnginesAsync([expected], ModuleWorkspace.StandardModule("Program",
            [option, "Private Total As Long", "Private Sub Work()", $"#If {condition} Then", .. branch.Split('|'), "#End If", use, "End Sub",
                "Public Sub Main()", "    Work", "    Debug.Print Total", "End Sub"]));

    [TestMethod]
    public async Task ADeadLocal_DoesNotHideTheModulesConstant()
        => await AssertBothEnginesAsync(["7"], ModuleWorkspace.StandardModule("Program",
            "Private Const Total As Long = 7",
            "Public Sub Main()",
            "#If False Then",
            "    Dim Total As Long",
            "#End If",
            "    Debug.Print Total",
            "End Sub"));

    [TestMethod]
    public async Task ADeadLocal_DoesNotHideAParameter()
        => await AssertBothEnginesAsync(["1"], ModuleWorkspace.StandardModule("Program",
            "Private Sub Work(ByRef Total As Long)",
            "#If False Then",
            "    Dim Total As Long",
            "#End If",
            "    Total = 1",
            "End Sub",
            "Public Sub Main()",
            "    Dim n As Long",
            "    Work n",
            "    Debug.Print n",
            "End Sub"));

    [TestMethod]
    [DataRow("")]
    [DataRow("Option Explicit")]
    public async Task AReDimBesideADeadLocal_ReDimensionsTheModulesArray(string option)
        => await AssertBothEnginesAsync(["1"], ModuleWorkspace.StandardModule("Program",
            option,
            "Private Total() As Long",
            "Private Sub Work()",
            "#If False Then",
            "    Dim Total() As Long",
            "#End If",
            "    ReDim Total(1)",
            "End Sub",
            "Public Sub Main()",
            "    Work",
            "    Debug.Print UBound(Total)",
            "End Sub"));

    [TestMethod]
    public async Task ADeadLocal_DoesNotHideTheFunctionsResult()
        => await AssertBothEnginesAsync(["1", "2"], ModuleWorkspace.StandardModule("Program",
            "Private Function Number() As Long",
            "#If False Then",
            "    Dim Number As Long",
            "#End If",
            "    Number = 1",
            "End Function",
            "Private Function Items() As Long()",
            "#If False Then",
            "    Dim Items() As Long",
            "#End If",
            "    ReDim Items(2)",
            "End Function",
            "Public Sub Main()",
            "    Debug.Print Number",
            "    Debug.Print UBound(Items)",
            "End Sub"));

    // under Option Explicit, where only the ReDim can declare the name: without it, the use after the ReDim would declare a variable that the ReDim fills.
    [TestMethod]
    public async Task AReDimBesideADeadLocalConstant_DeclaresItsArray()
        => await AssertBothEnginesAsync(["2"], ModuleWorkspace.StandardModule("Program",
            "Option Explicit",
            "Public Sub Main()",
            "#If False Then",
            "    Const Items As Long = 1",
            "#End If",
            "    ReDim Items(2)",
            "    Debug.Print UBound(Items)",
            "End Sub"));

    [TestMethod]
    [DataRow("True", "True", new[] { "Long 1", "0" }, DisplayName = "both live")]
    [DataRow("True", "False", new[] { "Long 1", "1" }, DisplayName = "the module's live, the local dead")]
    [DataRow("False", "True", new[] { "Long 1" }, DisplayName = "the module's dead, the local live")]
    [DataRow("False", "False", new[] { "Integer 1" }, DisplayName = "both dead")]
    public async Task AModuleVariableOfABranch_AndALocalOfOne_AreEachDeclaredWhereLive(string module, string local, string[] expected)
        => await AssertBothEnginesAsync(expected, ModuleWorkspace.StandardModule("Program",
            $"#Const AT_MODULE = {module}",
            $"#Const IN_WORK = {local}",
            "#If AT_MODULE Then",
            "Private Total As Long",
            "#End If",
            "Private Sub Work()",
            "#If IN_WORK Then",
            "    Dim Total As Long",
            "#End If",
            "    Total = 1",
            "    Debug.Print TypeName(Total); Total",
            "End Sub",
            "Public Sub Main()",
            "    Work",
            "#If AT_MODULE Then",
            "    Debug.Print Total",
            "#End If",
            "End Sub"));

    [TestMethod]
    public async Task ADeadLocal_DoesNotHideAnotherModulesVariable()
        => await AssertBothEnginesAsync(["1"], ModuleWorkspace.StandardModule("Program",
                "Public Sub Main()",
                "#If False Then",
                "    Dim Total As Long",
                "#End If",
                "    Total = 1",
                "    Debug.Print Other.Total",
                "End Sub"),
            ("Other", ModuleWorkspace.StandardModule("Other", "Public Total As Long")));

    [TestMethod]
    [DataRow("False", new[] { "1" }, DisplayName = "a procedure of a dead branch: a variable")]
    [DataRow("True", new[] { "5" }, DisplayName = "a procedure of a live branch: the procedure")]
    public async Task ADeadLocalBesideAProcedureOfABranch_LeavesTheNameToTheProcedureWhereLive(string condition, string[] expected)
        => await AssertBothEnginesAsync(expected, ModuleWorkspace.StandardModule("Program",
            $"#If {condition} Then",
            "Private Function Total() As Long",
            "    Total = 5",
            "End Function",
            "#End If",
            "Public Sub Main()",
            "#If False Then",
            "    Dim Total As Long",
            "#End If",
            $"#If Not {condition} Then",
            "    Total = 1",
            "#End If",
            "    Debug.Print Total",
            "End Sub"));

    [TestMethod]
    [Ignore("with no dead local beside it, the use of a dead procedure's name declares nothing")]
    public async Task AProcedureOfADeadBranch_LeavesItsNameToAVariable()
        => await AssertBothEnginesAsync(["1"], ModuleWorkspace.StandardModule("Program",
            "#If False Then",
            "Private Sub Total()",
            "End Sub",
            "#End If",
            "Public Sub Main()",
            "    Total = 1",
            "    Debug.Print Total",
            "End Sub"));

    private static async Task AssertBothEnginesAsync(string[] expected, string program, params (string Name, string Source)[] modules)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var printed = await ModuleWorkspace.RunAsync([], modules, program, engine);

            CollectionAssert.AreEqual(expected, printed, $"{engine}: {string.Join(" | ", printed)}");
        }
    }
}
