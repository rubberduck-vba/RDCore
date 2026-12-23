using RDCore.Runtime.Compiled;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Cli;

/// <summary>
/// An argument of a call is evaluated once (MS-VBAL §5.3.1.11): a function called inside an argument that computes something of what it returns runs as many
/// times as it is written, however the member is called, and whatever type the argument is computed in. Each function counts its calls in <c>Calls</c>.
/// </summary>
[TestClass]
public sealed class ArgumentEvaluatedOnceTests
{
    private static readonly (string Name, string Source) Holder = ("Holder", ModuleWorkspace.ClassModule("Holder",
        "Option Explicit",
        "Private mValue As Double",
        "Public Sub Take(ByVal x As Double)", "End Sub",
        "Public Sub TakeRef(ByRef x As Double)", "End Sub",
        "Public Sub TakeMany(ParamArray a())", "End Sub",
        "Public Sub TakeS(ByVal x As Single)", "End Sub",
        "Public Sub TakeD(ByVal x As Date)", "End Sub",
        "Public Sub TakeC(ByVal x As Currency)", "End Sub",
        "Public Sub TakeL(ByVal x As Long)", "End Sub",
        "Public Sub TakeV(ByVal x As Variant)", "End Sub",
        "Public Sub Inside()", "    Me.Take G() * 1.5", "End Sub",
        "Public Property Get P(ByVal i As Double) As Double", "    P = mValue", "End Property",
        "Public Property Let P(ByVal i As Double, ByVal v As Double)", "    mValue = v", "End Property",
        "Public Property Get Item(ByVal i As Double) As Double", "Attribute Item.VB_UserMemId = 0", "    Item = mValue", "End Property",
        "Public Property Let Item(ByVal i As Double, ByVal v As Double)", "Attribute Item.VB_UserMemId = 0", "    mValue = v", "End Property"));

    private static string ProgramOf(string statement) => string.Join("\r\n",
        "Attribute VB_Name = \"Program\"",
        "Option Explicit",
        "Private Calls As Long",
        "Public Function G() As Double", "    Calls = Calls + 1", "    G = 2", "End Function",
        "Public Function GS() As Single", "    Calls = Calls + 1", "    GS = 2", "End Function",
        "Public Function GD() As Date", "    Calls = Calls + 1", "    GD = 2", "End Function",
        "Public Function GC() As Currency", "    Calls = Calls + 1", "    GC = 2", "End Function",
        "Public Function GL() As Long", "    Calls = Calls + 1", "    GL = 2", "End Function",
        "Public Function GV() As Variant", "    Calls = Calls + 1", "    GV = 2", "End Function",
        "Private Sub Take(ByVal x As Double)", "End Sub",
        "Public Sub Main()",
        "    Dim h As Holder",
        "    Dim o As Object",
        "    Dim x As Double",
        "    Set h = New Holder",
        "    Set o = h",
        "    Calls = 0",
        "    " + statement,
        "    Debug.Print \"<\" & Calls & \">\"",
        "End Sub",
        "");

    // what the program printed, and the error it ended with if it did.
    private static async Task<string> RunAsync(string program, VBExecutionEngine engine)
    {
        var observed = string.Empty;
        using var running = CompiledExecution.Running(engine);
        await ModuleWorkspace.InspectAsync([Holder], program, (_, run, _) =>
        {
            observed = CompiledDirectCallTests.Observed(run);
            return Task.CompletedTask;
        }, engine: engine);
        return observed;
    }

    [TestMethod]
    [TestCategory("MS-VBAL 5.3.1.11 Procedure Invocation Argument Processing")]
    [DataRow("h.Take G() * 1.5", 1, DisplayName = "a product, passed by value")]
    [DataRow("h.Take G() + G()", 2, DisplayName = "a sum of two calls")]
    [DataRow("h.Take x:=G() * 1.5", 1, DisplayName = "a named argument")]
    [DataRow("h.TakeRef G() * 1.5", 1, DisplayName = "a product, given to a ByRef parameter")]
    [DataRow("h.TakeMany G() * 1.5, G() * 2", 2, DisplayName = "two arguments of a ParamArray")]
    [DataRow("h.P(G() * 1.5) = 1", 1, DisplayName = "the index of a Property Let")]
    [DataRow("h.P(1) = G() * 1.5", 1, DisplayName = "the value of a Property Let")]
    [DataRow("CallByName h, \"Take\", VbMethod, G() * 1.5", 1, DisplayName = "an argument of CallByName")]
    [DataRow("Debug.Print G() * 1.5;", 1, DisplayName = "an expression Debug.Print prints")]
    [DataRow("x = h(G() * 1.5)", 1, DisplayName = "the index of a default member that is read")]
    [DataRow("h(1) = G() * 1.5", 1, DisplayName = "the value a default member is assigned")]
    [DataRow("Take G() * 1.5", 1, DisplayName = "a procedure of the module")]
    [DataRow("o.Take G() * 1.5", 1, DisplayName = "a late-bound call")]
    [DataRow("h.Inside", 1, DisplayName = "a call through Me")]
    [DataRow("h.TakeS GS() * 1.5", 1, DisplayName = "a Single")]
    [DataRow("h.TakeD GD() + 1", 1, DisplayName = "a Date")]
    [DataRow("h.TakeC GC() * 1.5", 1, DisplayName = "a Currency")]
    [DataRow("h.TakeL GL() * 2", 1, DisplayName = "a Long")]
    [DataRow("h.TakeV GV() * 1.5", 1, DisplayName = "a Variant")]
    [DataRow("h.Take -G()", 1, DisplayName = "a negated call")]
    [DataRow("h.Take (G() * 1.5)", 1, DisplayName = "a product in parentheses")]
    [DataRow("h.Take CDbl(G() * 1.5)", 1, DisplayName = "a product inside a conversion")]
    public async Task AFunctionCalledInsideAnArgument_RunsOnceForEachTimeItIsWritten(string statement, int calls)
    {
        CompiledExecutionTests.RequirePayloads();
        var program = ProgramOf(statement);
        var interpreted = await RunAsync(program, VBExecutionEngine.Interpreter);
        var compiled = await RunAsync(program, VBExecutionEngine.Compiled);
        var expected = $"<{calls}>";
        Assert.IsTrue(interpreted.Contains(expected) && compiled.Contains(expected),
            $"{statement}: expected '{expected}', interpreter '{interpreted}', compiled '{compiled}'");
    }
}
