using RDCore.Runtime.Compiled;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.Tests.Runtime.StdLib.Information;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §5.6.2.2</strong> What <c>Len</c> and <c>IIf</c> make of an object, on both engines. Each row is what MS-VBA gave in Excel (oracle
/// default-member-value, 2026-12-11): <c>Len</c> of an <c>Object</c> variable that holds an object whose default member returns an object is error 458;
/// <c>IIf</c> of an object with no default member as its condition is 438, after both of its parts are evaluated, as the arguments of a call are; and the
/// same object as a part is returned, with no error.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.6.2.2 Evaluation to a simple data value")]
public sealed class IIfAndLenOfObjectEngineTests
{
    private static async Task<string> RunAsync(VBExecutionEngine engine, params string[] body)
    {
        CompiledExecutionTests.RequirePayloads();
        var observed = string.Empty;
        using var running = CompiledExecution.Running(engine);
        await InspectAsync(InformationWorkspace.Classes,
            StandardModule("Program", [
                "Dim marks As Long",
                "Private Function Mark(ByVal v As Variant) As Variant",
                "    marks = marks + 1",
                "    Mark = v",
                "End Function",
                "Public Sub Main()",
                "    Dim o As Object, v As Variant",
                "    On Error Resume Next",
                .. body,
                "End Sub"]),
            (_, run, _) =>
            {
                observed = CompiledDirectCallTests.Observed(run);
                return Task.CompletedTask;
            }, engine: engine);
        return observed;
    }

    // oracle default-member-value/DfltChain-Len-Object: Len of an Object variable holding an object whose default returns an object compiles, and raises 458.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task LenOfAnObjectVariable_WhoseObjectsDefaultMemberReturnsAnObject_IsError458(VBExecutionEngine engine)
        => StringAssert.Contains(await RunAsync(engine, "Set o = New DfltChain", "v = Len(o)", "Debug.Print Err.Number"), "| 458 ");

    // oracle default-member-value/IIf-NoDefault-Cond: 438, with both parts evaluated first (the Excel run counted 2 calls).
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task IIfOfAnObjectWithNoDefaultMember_AsItsCondition_IsError438_AfterBothPartsAreEvaluated(VBExecutionEngine engine)
        => StringAssert.Contains(
            await RunAsync(engine, "Set o = New Class1", "v = IIf(o, Mark(\"t\"), Mark(\"f\"))", "Debug.Print Err.Number; marks"), "438  2");

    // oracle default-member-value/IIf-NoDefault-Part: IIf(True, o, "f") and IIf(False, "t", o) return the object; the other parts return "t" and "f".
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task IIfOfAnObjectWithNoDefaultMember_AsAPart_IsReturnedWithNoError(VBExecutionEngine engine)
        => StringAssert.Contains(
            await RunAsync(engine, "Set o = New Class1",
                "Debug.Print TypeName(IIf(True, o, \"f\")); TypeName(IIf(False, \"t\", o)); IIf(False, o, \"f\"); IIf(True, \"t\", o); Err.Number"),
            "Class1Class1ft 0");
}
