using RDCore.Runtime.Execution.External.Native;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Server.Configuration;
using static RDCore.Tests.Cli.CompiledDirectCallTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// A <c>Declare</c> of <c>VarPtr</c> with an array parameter, which programs name <c>ArrPtr</c>, gives the address of the dynamic array variable it is given,
/// on both engines and with no library loaded. No test here has the library it names.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.2.3.5 External Procedure Declaration")]
public sealed class ArrPtrTests
{
    private static readonly VBExecutionEngine[] Engines = [VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled];

    private static string Declare(string library = "vbe7", string returns = "LongPtr", string name = "ArrPtr")
        => $"Private Declare PtrSafe Function {name} Lib \"{library}\" Alias \"VarPtr\" (Ptr() As Any) As {returns}";

    // what the program prints, the same on both engines.
    private static async Task AssertPrintsAsync(string expected, params string[] lines)
    {
        CompiledExecutionTests.RequirePayloads();
        foreach (var engine in Engines)
        {
            var observed = (await CompiledDeclareCallTests.RunAsync(Program(lines), engine, null)).Observed;
            StringAssert.StartsWith(observed, $"Completed | {expected} |", $"{engine}");
        }
    }

    // each runtime library, however its file is written. The address is the variable's: an array ReDim'd is still there, another array is not.
    [TestMethod]
    [DataRow("VBE7.DLL")]
    [DataRow("vbe6")]
    [DataRow("msvbvm60.dll")]
    [DataRow("MSVBVM50")]
    public async Task ArrPtr_OfAVisualBasicRuntime_GivesTheArrayVariablesAddress(string library)
        => await AssertPrintsAsync("True ; True ; False",
            Declare(library),
            "Public Sub Main()",
            "    Dim a() As Long, b() As Long, p As LongPtr",
            "    p = ArrPtr(a)",
            "    ReDim a(1 To 9)",
            "    Debug.Print p <> 0",
            "    Debug.Print ArrPtr(a()) = p",
            "    Debug.Print ArrPtr(b) = p",
            "End Sub");

    [TestMethod]
    [DataRow("Long")]
    [DataRow("LongLong")]
    public async Task ArrPtr_DeclaredToReturnAnotherWholeNumber_GivesTheSameAddress(string returns)
        => await AssertPrintsAsync($"{returns} ; True",
            Declare(),
            Declare(returns: returns, name: "Other"),
            "Public Sub Main()",
            "    Dim a() As Long",
            "    Debug.Print TypeName(Other(a))",
            "    Debug.Print Other(a) = ArrPtr(a)",
            "End Sub");

    // MS-VBAL §2.2: the LongPtr it returns is a LongLong where a pointer has 64 bits, and a Long where it has 32.
    [TestMethod]
    [DataRow(true, "LongLong")]
    [DataRow(false, "Long")]
    public async Task ArrPtr_ReturnsALongPtr_OfTheEnvironmentsBitness(bool is64Bit, string type)
    {
        var observed = string.Empty;

        await ModuleWorkspace.InspectAsync([], Program(
            Declare(), "Public Sub Main()", "    Dim a() As Long, p As LongPtr", "    p = ArrPtr(a)", "    ReDim a(1 To 9)",
            "    Debug.Print TypeName(ArrPtr(a))", "    Debug.Print ArrPtr(a) = p", "End Sub"), (_, run, _) =>
        {
            observed = Observed(run);
            return Task.CompletedTask;
        }, environment: profile => profile with { Is64Bit = is64Bit });

        StringAssert.StartsWith(observed, $"Completed | {type} ; True |");
    }

    // everything else a native procedure with an array parameter is given stays refused: one condition of what ArrPtr is does not hold in each.
    [TestMethod]
    [DataRow("Function Other Lib \"vbe7\" Alias \"VarPtr\" (Ptr() As Any) As LongPtr", "a(1 To 3) As Long", "p = Other(a)", DisplayName = "a fixed-size array")]
    [DataRow("Function Other Lib \"vbe7\" Alias \"VarPtr\" (Ptr() As Any) As LongPtr", "v As Variant", "v = Array(1): p = Other(v)", DisplayName = "a Variant's array")]
    [DataRow("Function Other Lib \"vbe8\" Alias \"VarPtr\" (Ptr() As Any) As LongPtr", "a() As Long", "p = Other(a)", DisplayName = "another library")]
    [DataRow("Function Other Lib \"vbe7\" Alias \"varptr\" (Ptr() As Any) As LongPtr", "a() As Long", "p = Other(a)", DisplayName = "another entry point")]
    [DataRow("Function Other Lib \"vbe7\" Alias \"VarPtr\" (Ptr() As Any) As Double", "a() As Long", "p = Other(a)", DisplayName = "another return type")]
    [DataRow("Sub Other Lib \"vbe7\" Alias \"VarPtr\" (Ptr() As Any)", "a() As Long", "Other a", DisplayName = "a Sub")]
    [DataRow("Function Other Lib \"vbe7\" Alias \"VarPtr\" (Ptr() As Any, ByVal N As Long) As LongPtr", "a() As Long", "p = Other(a, 1)",
        DisplayName = "two parameters")]
    public async Task AnyOtherArrayArgument_IsStillError48(string declared, string array, string call)
        => await AssertPrintsAsync("48",
            $"Private Declare PtrSafe {declared}",
            "Public Sub Main()",
            $"    Dim {array}, p As LongPtr",
            "    On Error Resume Next",
            $"    {call}",
            "    Debug.Print Err.Number",
            "End Sub");

    // no library is called, so a rule that halts every program that calls this one halts nothing.
    [TestMethod]
    public async Task ArrPtr_IsNoCallOfItsLibrary_ForTheExecutionPolicy()
    {
        var imports = new SdkLibraryImportsRuleOptions();
        imports.Rules["vbe7"] = new() { Mode = ExecutionPolicyMode.Halt };
        var observed = string.Empty;

        await ModuleWorkspace.InspectAsync([], Program(
            Declare(), "Public Sub Main()", "    Dim a() As Long", "    Debug.Print ArrPtr(a) <> 0", "End Sub"), (_, run, _) =>
        {
            observed = Observed(run);
            return Task.CompletedTask;
        }, environment: profile => profile with { Policy = new SdkExecutionPolicyOptions { LibraryImports = imports }.ToPolicy() });

        StringAssert.StartsWith(observed, "Completed | True |");
    }

    // the external host is started early for a program that declares a function called there: ArrPtr is not one, any other function of the library is.
    [TestMethod]
    [DataRow("ArrPtr", "VarPtr", false)]
    [DataRow("Other", "rtcOther", true)]
    public async Task ADeclareOfArrPtr_NeedsNoExternalHost(string name, string entryPoint, bool needed)
        => await ModuleWorkspace.InspectAsync([], Program(
            $"Private Declare PtrSafe Function {name} Lib \"vbe7\" Alias \"{entryPoint}\" (Ptr() As Any) As LongPtr",
            "Public Sub Main()", "    Dim a() As Long, p As LongPtr", "    On Error Resume Next", $"    p = {name}(a)", "End Sub"), (provider, _, _) =>
        {
            Assert.AreEqual(needed,
                SessionTrustedLibraries.Of(provider.Session).DeclaresForTheExternalHost(provider.Session, provider.Image, librariesInProcess: false));
            return Task.CompletedTask;
        });

    // a call is a place that gives an address, named as the program declares it, and one address mode images when the array's elements are; so is the call
    // as an expression of its own, which a watch or a breakpoint's condition is.
    [TestMethod]
    [DataRow("Long", "ArrPtr(a)", null)]
    [DataRow("String", "ArrPtr(Ptr:=a())", null)]
    [DataRow("Variant", "Program.ArrPtr(a())", "ArrPtr")]
    public async Task ACallOfArrPtr_IsAPlaceThatGivesAnAddress(string itemType, string call, string? unimaged)
        => await ModuleWorkspace.InspectAsync([], AddressModeCompiledTests.Program([
            Declare(), "Public Function Probe() As LongPtr", $"    Dim a() As {itemType}", $"    Probe = {call}", "End Function"]), (provider, _, _) =>
        {
            Assert.AreEqual("ArrPtr", SessionTrustedLibraries.FirstSiteIn(provider.Session, provider.Image));
            Assert.AreEqual(unimaged, SessionTrustedLibraries.FirstUnimagedSiteIn(provider.Session, provider.Image));

            var (procedure, assignment) = provider.Image
                .SelectMany(body => body.Value.Items, (body, instruction) => (body.Key.Uri, instruction.Node as AssignmentStatementNode))
                .Single(found => found.Item2 is not null);
            Assert.AreEqual("ArrPtr", SessionTrustedLibraries.FirstSiteIn(provider.Session, assignment!.Value, procedure), "as an expression");
            return Task.CompletedTask;
        });

    // in address mode, native code follows the address to the descriptor and to the elements, and writes the slot: two arrays exchange what they hold.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows | OperatingSystems.Linux)]
    public async Task InAddressMode_NativeCodeReadsAndWritesTheArrayThroughArrPtr()
        => await AddressModeCompiledTests.CheckAsync(AddressModeCompiledTests.Program([
            Declare(),
            Declare(returns: "Long", name: "Narrow"),
            "Private Type TTwo", "    A() As Long", "    B() As Long", "End Type",
            "Private m() As Long",
            "Private Function DataOf(ByVal slot As LongPtr) As LongPtr",
            "    Dim d As LongPtr, q As LongPtr", "    Peek d, slot, 8", "    If d <> 0 Then Peek q, d + 16, 8", "    DataOf = q",
            "End Function",
            "Private Function SlotOf(x() As Long) As LongPtr",
            "    SlotOf = ArrPtr(x)",
            "End Function",
            "Public Function Follows() As String",
            "    Dim a() As Long, p As LongPtr, never As LongPtr",
            "    p = ArrPtr(a)", "    never = DataOf(p)", "    ReDim a(2 To 5)",
            "    Follows = CStr(never = 0) & \"|\" & CStr(DataOf(p) = VarPtr(a(2)))",
            "End Function",
            "Public Function Exchanges() As String",
            "    Dim a() As Long, b() As Long, p As LongPtr, q As LongPtr, x As LongPtr, y As LongPtr",
            "    ReDim a(0 To 1)", "    ReDim b(0 To 2)", "    a(0) = 10", "    b(0) = 20",
            "    p = ArrPtr(a)", "    q = ArrPtr(b)",
            "    Peek x, p, 8", "    Peek y, q, 8", "    Poke p, y, 8", "    Poke q, x, 8",
            "    Exchanges = CStr(UBound(a)) & \"|\" & CStr(a(0)) & \"|\" & CStr(UBound(b)) & \"|\" & CStr(b(0))",
            "End Function",
            "Public Function Places() As String",
            "    Dim a() As Long, r As TTwo",
            "    ReDim m(1 To 3)",
            "    Places = CStr(SlotOf(a) = ArrPtr(a)) & \"|\" & CStr(ArrPtr(r.B) - VarPtr(r)) & \"|\" & CStr(DataOf(ArrPtr(m)) = VarPtr(m(1)))",
            "    Places = Places & \"|\" & CStr(Program.ArrPtr(m) = ArrPtr(m)) & \"|\" & CStr(ArrPtr(Ptr:=m) = ArrPtr(m))",
            "End Function",
            // error 6 when the address is more than a Long holds, which is where the process's memory is; the address otherwise.
            "Public Function TooNarrow() As String",
            "    Dim a() As Long, n As Long, raised As Long",
            "    On Error Resume Next",
            "    n = Narrow(a)",
            "    raised = Err.Number",
            "    On Error GoTo 0",
            "    If ArrPtr(a) > 2147483647 Then TooNarrow = CStr(raised = 6 And n = 0) Else TooNarrow = CStr(raised = 0 And n = ArrPtr(a))",
            "End Function"]),
            [("Follows", "True|True"), ("Exchanges", "2|20|1|10"), ("Places", "True|8|True|True|True"), ("TooNarrow", "True")], ["Follows", "Exchanges"]);
}
