using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Cli;

/// <summary>
/// The other ways a property's own name is written inside its <c>Property Let</c> or <c>Property Set</c> (<see cref="PropertyOwnNameTests"/>): a Let of an
/// object, a Set of a property with parameters, through <c>Me</c>, a Set inside the Let, and what the value parameter refuses.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.4.3.8 Let Statement")]
[TestCategory("MS-VBAL 5.4.3.9 Set Statement")]
public sealed class PropertyOwnNameFormTests
{
    private static readonly (string, string) Accessors = ("C1", ModuleWorkspace.ClassModule("C1",
        "Public Trail As String",
        "Public Property Let P(ByVal v As Object)",
        "If v Is Nothing Then P = Me Else Trail = Trail & \"P \" & TypeName(v) & \"; \"",
        "End Property",
        "Public Property Set Q(ByVal i As Long, ByVal v As Object)",
        "If v Is Nothing Then Set Q(i + 1) = Me Else Trail = Trail & \"Q \" & i & \" \" & TypeName(v) & \"; \"",
        "End Property",
        "Public Property Set R(ByVal v As Object)",
        "If v Is Nothing Then Set Me.R = Me Else Trail = Trail & \"R \" & TypeName(v) & \"; \"",
        "End Property",
        "Public Property Let W(ByVal v As Long)",
        "If v < 0 Then Set W = Me Else Trail = Trail & \"W \" & v & \"; \"",
        "End Property",
        "Public Property Set W(ByVal v As Object)",
        "Trail = Trail & \"Set W \" & TypeName(v) & \"; \"",
        "End Property"));

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, "c.P = Nothing", "P C1;")]
    [DataRow(VBExecutionEngine.Compiled, "c.P = Nothing", "P C1;")]
    [DataRow(VBExecutionEngine.Interpreter, "Set c.Q(1) = Nothing", "Q 2 C1;")]
    [DataRow(VBExecutionEngine.Compiled, "Set c.Q(1) = Nothing", "Q 2 C1;")]
    [DataRow(VBExecutionEngine.Interpreter, "Set c.R = Nothing", "R C1;")]
    [DataRow(VBExecutionEngine.Compiled, "Set c.R = Nothing", "R C1;")]
    [DataRow(VBExecutionEngine.Interpreter, "c.W = -1", "Set W C1;")]
    [DataRow(VBExecutionEngine.Compiled, "c.W = -1", "Set W C1;")]
    public async Task APropertysOwnName_InsideItsLetOrSet_CallsTheAccessorTheStatementAsksFor(VBExecutionEngine engine, string statement, string expected)
    {
        var program = ModuleWorkspace.StandardModule("Program", "Public Sub Main()", "Dim c As New C1", statement, "Debug.Print c.Trail", "End Sub");

        var printed = string.Join(" | ", await ModuleWorkspace.RunAsync([Accessors], program, engine));

        Assert.AreEqual(expected, printed, $"printed: {printed}");
    }

    // MS-VBAL §5.4.3.8: the Let coercion to the value parameter of the Property Let is invalid.
    [TestMethod]
    [DataRow("X = Nothing", "Invalid use of object")]
    [DataRow("X = 5^", "Type mismatch")]
    public async Task APropertysOwnName_GivenWhatItsValueParameterCannotTake_IsRefused(string statement, string message)
    {
        var errors = await ModuleWorkspace.LoadErrorsAsync(
            [("C1", ModuleWorkspace.ClassModule("C1", "Public Property Let X(ByVal v As Long)", statement, "End Property"))],
            ModuleWorkspace.StandardModule("Program", "Public Sub Main()", "End Sub"));

        StringAssert.StartsWith(Assert.ContainsSingle(errors), message);
    }
}
