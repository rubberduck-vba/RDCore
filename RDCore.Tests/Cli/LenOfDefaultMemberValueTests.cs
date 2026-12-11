using RDCore.Runtime.Compiled;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Workspace;
using RDCore.Tests.Runtime.Libraries;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §5.6.2.2</strong> An object of a declared class where a value is expected stands for its default member's value, taken as a Variant:
/// vb6.exe gives <c>Len(o)</c> = 2 and <c>IIf(o, "t", "f")</c> = "t" for a default <c>Value</c> of 42 (HexIDE's parity-029). Where vb6.exe and MS-VBA
/// disagree, a VB6 project follows vb6.exe and any other follows MS-VBA: <c>Len(o)</c> and <c>LenB(o)</c> of that class are no compile error in a VB6
/// project (<strong>§6.1.2.11.1.22</strong>), and give the length of the String form of the value - 2 characters for "42", and 4 bytes, which is what
/// <c>LenB</c> of an Object variable holding it gives in Excel too. <c>IIf</c>, <c>CStr</c> and <c>+</c> read the value in both.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 6.1.2.11.1.22 Len / LenB")]
public sealed class LenOfDefaultMemberValueTests
{
    private static readonly IReadOnlyList<(string Name, string Source)> Classes =
    [
        ("Widget", ClassModule("Widget", "Public Property Get Value() As Long", "Attribute Value.VB_UserMemId = 0", "    Value = 42", "End Property")),
    ];

    private static async Task<string> RunAsync(VBExecutionEngine engine, SupportedLanguage language, string print)
    {
        CompiledExecutionTests.RequirePayloads();
        var observed = string.Empty;
        using var running = CompiledExecution.Running(engine);
        await InspectAsync(Classes,
            StandardModule("Program", "Public Sub Main()", "    Dim o As New Widget, n As Long", $"    Debug.Print {print}", "End Sub"),
            (_, run, _) =>
            {
                observed = CompiledDirectCallTests.Observed(run);
                return Task.CompletedTask;
            }, libraries: new WorkspaceLibraries([], ShippedLibrariesTests.Platform), language: language, engine: engine);
        return observed;
    }

    // Len 2, LenB 4, and the control: Len of a Long variable is its 4 bytes.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task InAVB6Project_LenOfAClassVariable_IsTheLengthOfItsDefaultValuesText(VBExecutionEngine engine)
        => StringAssert.Contains(await RunAsync(engine, SupportedLanguages.VB6, "Len(o); LenB(o); Len(n)"), "2  4  4");

    // IIf "t", CStr "42", o + 1 = 43.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, "vb6")]
    [DataRow(VBExecutionEngine.Compiled, "vb6")]
    [DataRow(VBExecutionEngine.Interpreter, "rdvba")]
    [DataRow(VBExecutionEngine.Compiled, "rdvba")]
    public async Task AClassVariableAsAValue_IsReadByIIfCStrAndPlus_InEveryLanguage(VBExecutionEngine engine, string language)
        => StringAssert.Contains(await RunAsync(engine, language == "vb6" ? SupportedLanguages.VB6 : SupportedLanguages.RDVBA,
            "IIf(o, \"t\", \"f\"); CStr(o); o + 1"), "t42 43");
}
