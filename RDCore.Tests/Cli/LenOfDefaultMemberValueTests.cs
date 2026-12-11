using RDCore.Runtime.Compiled;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §5.6.2.2</strong> An object of a declared class where a value is expected stands for its default member's value, taken as a Variant:
/// vb6.exe gives <c>Len(o)</c> = 2 and <c>IIf(o, "t", "f")</c> = "t" for a default <c>Value</c> of 42 (HexIDE's parity-029). So a class variable is no
/// compile error as the argument of <c>Len</c> and <c>LenB</c> (<strong>§6.1.2.11.1.22</strong>), and both engines give the length of the String form of
/// the value: 2 characters for "42", and 4 bytes, which is what <c>LenB</c> of an Object variable holding it gives in Excel too.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 6.1.2.11.1.22 Len / LenB")]
public sealed class LenOfDefaultMemberValueTests
{
    private static readonly IReadOnlyList<(string Name, string Source)> Classes =
    [
        ("Widget", ClassModule("Widget", "Public Property Get Value() As Long", "Attribute Value.VB_UserMemId = 0", "    Value = 42", "End Property")),
    ];

    private static async Task<string> RunAsync(VBExecutionEngine engine)
    {
        CompiledExecutionTests.RequirePayloads();
        var observed = string.Empty;
        using var running = CompiledExecution.Running(engine);
        await InspectAsync(Classes,
            StandardModule("Program",
                "Public Sub Main()",
                "    Dim o As New Widget, n As Long",
                "    Debug.Print Len(o); LenB(o); IIf(o, \"t\", \"f\"); CStr(o); o + 1; Len(n)",
                "End Sub"),
            (_, run, _) =>
            {
                observed = CompiledDirectCallTests.Observed(run);
                return Task.CompletedTask;
            }, engine: engine);
        return observed;
    }

    // Len 2, LenB 4, IIf "t", CStr "42", o + 1 = 43, and the control: Len of a Long variable is its 4 bytes.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AClassVariableAsAValue_IsItsDefaultMemberValue(VBExecutionEngine engine)
        => StringAssert.Contains(await RunAsync(engine), "2  4 t42 43  4");
}
