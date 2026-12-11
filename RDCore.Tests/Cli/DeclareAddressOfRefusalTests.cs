using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.CompiledDirectCallTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// A procedure's address (<c>AddressOf</c>, <strong>MS-VBAL §5.6.16.8</strong>) is passed to no procedure of a native library
/// (<strong>MS-VBAL §5.2.3.5</strong>): native code would call it, and RDCore runs none of the session's code that way yet. The call is refused with
/// error 48, "Error in loading DLL", that names the parameter, on both engines, and before any native call is made
/// (the SHA256 bench's B6, <c>CallWindowProc</c>).
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.2.3.5 External Procedure Declaration")]
[OSCondition(OperatingSystems.Windows | OperatingSystems.Linux)]
public sealed class DeclareAddressOfRefusalTests
{
    // a library that is nowhere: a call made to it is error 53 ("File not found"), so an error 48 is the refusal, said before the call.
    private const string NoLibrary = "rdc-no-such-library-addressof";

    private static string CallWindowProc(string library)
        => $"Private Declare PtrSafe Function CallWindowProc Lib \"{library}\" Alias \"CallWindowProcA\" "
            + "(ByVal lpPrevWndFunc As LongPtr, ByVal hWnd As LongPtr, ByVal Msg As Long) As LongPtr";

    private static string CopyLong
        => $"Private Declare PtrSafe Sub CopyLong Lib \"{CompiledMemberEntryTests.CLibrary}\" Alias \"memmove\" "
            + "(ByRef Destination As Long, ByRef Source As Long, ByVal Length As LongPtr)";

    private static async Task<string> RunAsync(VBExecutionEngine engine, params string[] lines)
    {
        CompiledExecutionTests.RequirePayloads();
        return (await CompiledDeclareCallTests.RunAsync(Program(lines), engine, null)).Observed;
    }

    // the call of the bench: the address is the first argument of a Declare that would call it.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AnAddressOfGivenToADeclare_IsError48_BeforeAnyNativeCall(VBExecutionEngine engine)
    {
        var observed = await RunAsync(engine,
            CallWindowProc(NoLibrary),
            "Private Sub Compress()",
            "End Sub",
            "Public Sub Main()",
            "    On Error Resume Next",
            "    Debug.Print CallWindowProc(AddressOf Compress, 0, 0)",
            "    Debug.Print Err.Number",
            "End Sub");

        StringAssert.Contains(observed, "| 48 ");
        Assert.IsFalse(observed.Contains("| 53 ", StringComparison.Ordinal), observed);
    }

    // the same, as a statement that gives the address to a later parameter, and by the name it is written with: the parameter named is the one that took it.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, "CallWindowProc 1, AddressOf Compress, 0", "hWnd")]
    [DataRow(VBExecutionEngine.Compiled, "CallWindowProc 1, AddressOf Compress, 0", "hWnd")]
    [DataRow(VBExecutionEngine.Interpreter, "CallWindowProc hWnd:=AddressOf Compress, lpPrevWndFunc:=1, Msg:=0", "hWnd")]
    [DataRow(VBExecutionEngine.Compiled, "CallWindowProc hWnd:=AddressOf Compress, lpPrevWndFunc:=1, Msg:=0", "hWnd")]
    public async Task TheRunsErrorVerbose_NamesTheParameterThatWasGivenTheAddress(VBExecutionEngine engine, string call, string parameter)
    {
        CompiledExecutionTests.RequirePayloads();
        ExecuteResult? ran = null;
        await ModuleWorkspace.InspectAsync([],
            Program(CallWindowProc(NoLibrary), "Private Sub Compress()", "End Sub", "Public Sub Main()", "    " + call, "End Sub"),
            (_, result, _) =>
            {
                ran = result;
                return Task.CompletedTask;
            }, engine: engine);

        Assert.AreEqual(48, ran!.ErrorNumber);
        var expected = string.Format(
            System.Globalization.CultureInfo.CurrentCulture, RDCore.Runtime.Exceptions.VBDeclare_AddressOfNotPassed_Verbose, "CallWindowProc", parameter);
        Assert.AreEqual(expected, ran.ErrorVerbose);
    }

    // the control: the same Declare given plain values goes to the call, which finds no library: error 53, not the refusal.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task APlainLongPtrGivenToTheSameDeclare_ReachesTheCall(VBExecutionEngine engine)
    {
        var observed = await RunAsync(engine,
            CallWindowProc(NoLibrary),
            "Public Sub Main()",
            "    On Error Resume Next",
            "    Debug.Print CallWindowProc(0, 0, 0)",
            "    Debug.Print Err.Number",
            "End Sub");

        StringAssert.Contains(observed, "| 53 ");
    }

    // the control: a call of a Declare that is given no address is made, and what the function wrote is the variable's.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ADeclareGivenNoAddress_IsStillCalled(VBExecutionEngine engine)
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
