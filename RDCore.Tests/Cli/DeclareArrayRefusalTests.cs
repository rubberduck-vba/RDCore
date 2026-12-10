using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.CompiledDirectCallTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// An array is passed to no procedure of a native library (<strong>MS-VBAL §5.2.3.5</strong>): RDCore holds no <c>SAFEARRAY</c> to hand over. The call is
/// refused with error 48, "Error in loading DLL", that names the parameter, on both engines, and before any native call is made - not as the type mismatch
/// the coercion of the array to the parameter's type was.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.2.3.5 External Procedure Declaration")]
[OSCondition(OperatingSystems.Windows | OperatingSystems.Linux)]
public sealed class DeclareArrayRefusalTests
{
    private static string Library => CompiledMemberEntryTests.CLibrary;

    private static string ArrPtr => $"Private Declare PtrSafe Function ArrPtr Lib \"{Library}\" Alias \"VarPtr\" (Ptr() As Any) As LongPtr";

    private static string CopyMemory
        => $"Private Declare PtrSafe Sub CopyMemory Lib \"{Library}\" Alias \"memmove\" "
            + "(ByVal Destination As LongPtr, ByVal Source As LongPtr, ByVal Length As LongPtr)";

    private static string CopyLong
        => $"Private Declare PtrSafe Sub CopyLong Lib \"{Library}\" Alias \"memmove\" "
            + "(ByRef Destination As Long, ByRef Source As Long, ByVal Length As LongPtr)";

    private static async Task<string> RunAsync(VBExecutionEngine engine, params string[] lines)
    {
        CompiledExecutionTests.RequirePayloads();
        return (await CompiledDeclareCallTests.RunAsync(Program(lines), engine, null)).Observed;
    }

    // the bench's ArrPtr(a): Excel gives an address, RDCore refuses; the error says which parameter and why, and is the same on either engine.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AnArrayGivenToADeclare_IsError48_NamingTheParameter(VBExecutionEngine engine)
    {
        var observed = await RunAsync(engine,
            ArrPtr,
            "Public Sub Main()",
            "    Dim a() As Long",
            "    On Error Resume Next",
            "    Debug.Print ArrPtr(a) <> 0",
            "    Debug.Print Err.Number",
            "    Debug.Print Err.Description",
            "End Sub");

        StringAssert.StartsWith(observed, "Completed | 48 ; Error in loading DLL |");
        Assert.IsFalse(observed.Contains("Type mismatch", StringComparison.Ordinal), observed);
    }

    // what the run says when the error is not handled: the verbose text says what is refused, which procedure and parameter, and that the library is fine.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task TheRunsErrorVerbose_SaysWhyAnArrayIsRefused(VBExecutionEngine engine)
    {
        CompiledExecutionTests.RequirePayloads();
        ExecuteResult? ran = null;
        await ModuleWorkspace.InspectAsync([], Program(ArrPtr, "Public Sub Main()", "    Dim a() As Long", "    Debug.Print ArrPtr(a) <> 0", "End Sub"),
            (_, result, _) =>
            {
                ran = result;
                return Task.CompletedTask;
            }, engine: engine);

        Assert.AreEqual(48, ran!.ErrorNumber);
        var expected = string.Format(
            System.Globalization.CultureInfo.CurrentCulture, RDCore.Runtime.Exceptions.VBDeclare_ArrayNotPassed_Verbose, "ArrPtr", "Ptr");
        Assert.AreEqual(expected, ran.ErrorVerbose);
        StringAssert.Contains(ran.ErrorVerbose, "'Ptr' of 'ArrPtr'");
    }

    // the shape of the bench's CopyMemory(ByVal ArrPtr(m), ...): the argument that is the call fails first, so nothing is written where it would point.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AnArrayPointerInACopy_IsRefusedBeforeAnyNativeCall(VBExecutionEngine engine)
    {
        var observed = await RunAsync(engine,
            ArrPtr,
            CopyMemory,
            "Public Sub Main()",
            "    Dim m() As Long, source As Long",
            "    On Error Resume Next",
            "    CopyMemory ArrPtr(m), VarPtr(source), 4",
            "    Debug.Print Err.Number",
            "End Sub");

        StringAssert.Contains(observed, "| 48 ");
    }

    // the control: a scalar passed by reference to a Declare is passed, and what the function wrote is the variable's.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AScalarByReference_IsStillPassed(VBExecutionEngine engine)
    {
        var observed = await RunAsync(engine,
            CopyLong,
            "Public Sub Main()",
            "    Dim a As Long, b As Long",
            "    b = 7",
            "    CopyLong a, b, 4",
            "    Debug.Print a",
            "End Sub");

        StringAssert.Contains(observed, "| 7 |");
    }
}
