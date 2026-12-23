using RDCore.External.Native;
using RDCore.Runtime.Compiled;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Server.Configuration;
using RDCore.Tests.Runtime.Libraries;
using System.Globalization;
using static RDCore.Tests.Cli.CompiledDirectCallTests;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A call of a procedure declared with <c>Declare</c> of a library the execution policy trusts, in a compiled procedure: compiled code makes it in the
/// process that runs the program, with each argument as the function takes it, and what the function leaves in a variable passed by reference, in the ANSI
/// copy of a <c>String</c> and in an array it is given an element of is the variable's, as when the interpreter makes the call. Each row runs in both engines,
/// which print the same. A call the session makes in the external host, or that the policy refuses or audits, is the interpreter's. These call the C library
/// and kernel32 of Windows.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.2.3.5 External Procedure Declaration")]
[OSCondition(OperatingSystems.Windows)]
public sealed class CompiledDeclareTests
{
    private const string C = "ucrtbase";

    private static SdkLibraryImportsRuleOptions Trusted() => new() { TrustedLibraries = [C, "kernel32"] };

    private static WorkspaceLibraries Libraries() => new([], new InMemoryLibrarySource(), Outside: MachineExternal.World,
        InProcessLibraries: new NativeCallService(UnsupportedNativePlatform.Instance));

    private static async Task<(string Observed, IReadOnlyDictionary<string, CompilationResult> Compiled)> RunAsync(string program, VBExecutionEngine engine,
        SdkLibraryImportsRuleOptions imports, IReadOnlyList<(string Name, string Source)>? modules = null)
    {
        (string Observed, IReadOnlyDictionary<string, CompilationResult> Compiled) made = default;
        using var running = CompiledExecution.Running(engine);
        await InspectAsync([], program, (provider, run, _) =>
        {
            made = (Observed(run), CompiledExecutionTests.ByName(provider));
            return Task.CompletedTask;
        }, libraries: Libraries(), engine: engine, modules: modules, environment: profile => profile with
        {
            Is64Bit = Environment.Is64BitProcess,
            Policy = new SdkExecutionPolicyOptions { LibraryImports = imports }.ToPolicy(),
        });
        return made;
    }

    // the program run in both engines, which print the same, printing what is expected; procedure compiled, and the calls it made of Declares made by
    // compiled code, as many as calls (none: the interpreter made them all).
    private static async Task<string> AssertBothAsync(string program, string expected, string procedure, long calls,
        SdkLibraryImportsRuleOptions? imports = null, IReadOnlyList<(string Name, string Source)>? modules = null)
    {
        CompiledExecutionTests.RequirePayloads();
        var interpreted = await RunAsync(program, VBExecutionEngine.Interpreter, imports ?? Trusted(), modules);
        var run = await RunAsync(program, VBExecutionEngine.Compiled, imports ?? Trusted(), modules);
        Assert.AreEqual(interpreted.Observed, run.Observed);
        StringAssert.Contains(run.Observed, expected);
        Assert.IsTrue(run.Compiled.TryGetValue(procedure, out var result), $"{procedure} was not called");
        Assert.IsNotNull(result.Body, $"{procedure}: {string.Join("; ", result.Reasons.Select(reason => $"{reason.Kind} {reason.Detail}"))}");

        // under the random walk-back an activation may be handed to the interpreter before any call, which is what that run is for.
        if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.AreEqual(calls, result.Body.NativeCallsMade, $"{procedure}: stepped [{string.Join("; ", result.Stepped.Select(reason => reason.Detail))}], "
                + $"support calls [{string.Join("; ", result.SupportCalls.Select(reason => reason.Detail))}]");
        }

        return run.Observed;
    }

    private static string Declares(params string[] more) => string.Join("\r\n",
    [
        $"Private Declare PtrSafe Function CAbs Lib \"{C}\" Alias \"abs\" (ByVal N As Long) As Long",
        $"Private Declare PtrSafe Function LLAbs Lib \"{C}\" Alias \"llabs\" (ByVal N As LongLong) As LongLong",
        $"Private Declare PtrSafe Function CurAbs Lib \"{C}\" Alias \"llabs\" (ByVal N As Currency) As Currency",
        $"Private Declare PtrSafe Function PtrAbs Lib \"{C}\" Alias \"llabs\" (ByVal N As LongPtr) As LongPtr",
        $"Private Declare PtrSafe Function Root Lib \"{C}\" Alias \"sqrt\" (ByVal X As Double) As Double",
        $"Private Declare PtrSafe Function RootF Lib \"{C}\" Alias \"sqrtf\" (ByVal X As Single) As Single",
        $"Private Declare PtrSafe Function DateAbs Lib \"{C}\" Alias \"fabs\" (ByVal D As Date) As Date",
        $"Private Declare PtrSafe Function Swap Lib \"{C}\" Alias \"_byteswap_ushort\" (ByVal V As Integer) As Integer",
        $"Private Declare PtrSafe Function SwapTruth Lib \"{C}\" Alias \"_byteswap_ushort\" (ByVal V As Boolean) As Integer",
        $"Private Declare PtrSafe Function Upper Lib \"{C}\" Alias \"toupper\" (ByVal C As Byte) As Byte",
        $"Private Declare PtrSafe Function IsNonZero Lib \"{C}\" Alias \"abs\" (ByVal N As Long) As Boolean",
        $"Private Declare PtrSafe Function ProcessId Lib \"{C}\" Alias \"_getpid\" () As Long",
        "Private Declare PtrSafe Sub CopyAny Lib \"kernel32\" Alias \"RtlMoveMemory\" (ByRef D As Any, ByRef S As Any, ByVal N As LongPtr)",
        "Private Declare PtrSafe Sub FillAny Lib \"kernel32\" Alias \"RtlFillMemory\" (ByRef D As Any, ByVal N As LongPtr, ByVal V As Byte)",
        "Private Declare PtrSafe Sub FillCount Lib \"kernel32\" Alias \"RtlFillMemory\" (ByRef D As Any, ByVal N As Any, ByVal V As Byte)",
        .. new[] { "Byte", "Integer", "Long", "LongLong", "Single", "Double", "Currency", "Date", "Boolean" }.Select(type =>
            $"Private Declare PtrSafe Sub Copy{type} Lib \"kernel32\" Alias \"RtlMoveMemory\" (ByRef D As {type}, ByRef S As {type}, ByVal N As LongPtr)"),
        .. more,
    ]);

    // a number by value is passed as the native type it is: each intrinsic type, given a value of another type it is let-coerced to; what the function
    // returns is of its declared type, a Boolean True for anything but 0, and the Integer it returns read with its sign.
    [TestMethod]
    public async Task ANumberByValue_IsPassedAsTheNativeTypeItIs_AndWhatTheFunctionReturns_IsOfItsDeclaredType()
        => await AssertBothAsync(Program(
            Declares(),
            "Public Sub Main()",
            "    Debug.Print ByValue()",
            "End Sub",
            "Private Function ByValue() As String",
            "    Dim L As Long, Q As LongLong, C As Currency, P As LongPtr, D As Double, S As Single, T As Date, I As Integer, J As Integer",
            "    Dim F As Boolean, B As Byte",
            "    L = CAbs(-7.4)",
            "    Q = LLAbs(-9000000000^)",
            "    C = CurAbs(-12.3456@)",
            "    P = PtrAbs(-5)",
            "    D = Root(6.25)",
            "    S = RootF(2.25)",
            "    T = DateAbs(-45000.5)",
            "    I = Swap(&H1280)",
            "    J = SwapTruth(True)",
            "    F = IsNonZero(5)",
            "    B = Upper(97)",
            "    ByValue = L & \" \" & Q & \" \" & C & \" \" & P & \" \" & D & \" \" & S & \" \" & CDbl(T) & \" \" & I & \" \" & J & \" \" & F & \" \" & B",
            "End Function"),
            "| 7 9000000000 12.3456 5 2.5 1.5 45000.5 -32750 -1 True 65 |", "ByValue", calls: 11);

    // a number by reference is passed by the address of a copy of the variable, and the variable is what the function left there: each intrinsic type to a
    // parameter of its type, and to As Any, where the variable's own type is passed (a Boolean the function left 1 in is True); a value, which names no
    // variable, in a copy nothing is given back from. A number by value to As Any is passed as its own type: a LongLong, the 64 bits of a length.
    [TestMethod]
    public async Task ANumberByReference_IsWhatTheFunctionLeftInIt()
        => await AssertBothAsync(Program(
            Declares(),
            "Public Sub Main()",
            "    Debug.Print ByReference()",
            "End Sub",
            "Private Function ByReference() As String",
            "    Dim B1 As Byte, B2 As Byte, I1 As Integer, I2 As Integer, L1 As Long, L2 As Long, Q1 As LongLong, Q2 As LongLong",
            "    Dim S1 As Single, S2 As Single, D1 As Double, D2 As Double, C1 As Currency, C2 As Currency, T1 As Date, T2 As Date",
            "    Dim F1 As Boolean, F2 As Boolean, R As String",
            "    B2 = 200: I2 = -12345: L2 = -1234567: Q2 = 123456789012^: S2 = 1.5: D2 = -2.25: C2 = 3.1416@: T2 = 37623.25: F2 = True",
            "    CopyByte B1, B2, 1",
            "    CopyInteger I1, I2, 2",
            "    CopyLong L1, L2, 4",
            "    CopyLongLong Q1, Q2, 8",
            "    CopySingle S1, S2, 4",
            "    CopyDouble D1, D2, 8",
            "    CopyCurrency C1, C2, 8",
            "    CopyDate T1, T2, 8",
            "    CopyBoolean F1, F2, 2",
            "    R = B1 & \" \" & I1 & \" \" & L1 & \" \" & Q1 & \" \" & S1 & \" \" & D1 & \" \" & C1 & \" \" & CDbl(T1) & \" \" & F1",
            "    CopyAny L1, Q2, 4",
            "    F1 = False",
            "    FillAny F1, 1, 1",
            "    CopyAny D1, (5#), 8",
            "    FillAny (L2), 4, 0",
            "    Q2 = 4",
            "    FillCount Q1, Q2, 1",
            "    ByReference = R & \" | \" & L1 & \" \" & CInt(F1) & \" \" & D1 & \" \" & L2 & \" \" & Q1",
            "End Function"),
            "| 200 -12345 -1234567 123456789012 1.5 -2.25 3.1416 37623.25 True | -1097262572 -1 5 -1234567 120275927297 |", "ByReference", calls: 14);

    // in the process that runs the program too, an element of a String array and a fixed-length String given to a ByVal String are what the function left in
    // its copy, as a plain String variable is, whose procedure compiled code makes the call of itself.
    [TestMethod]
    public async Task AStringElementAndAFixedLengthString_ByValue_AreWhatTheFunctionLeftInThem()
        => await AssertBothAsync(Program(
            Declares("Private Declare PtrSafe Function CopyString Lib \"kernel32\" Alias \"lstrcpynA\" (ByVal D As String, ByVal S As String, ByVal N As Long) As LongPtr"),
            "Public Sub Main()",
            "    Debug.Print Plain() & \" \" & Buffers()",
            "End Sub",
            "Private Function Plain() As String",
            "    Dim S As String, T As String",
            "    S = \"........\": T = \"duck\"",
            "    CopyString S, T, 5",
            "    Plain = Left$(S, 4)",
            "End Function",
            "Private Function Buffers() As String",
            "    Dim T As String, A(0 To 1) As String, F As String * 8",
            "    A(1) = \"........\": F = A(1): T = \"duck\"",
            "    CopyString A(1), T, 5",
            "    CopyString F, T, 5",
            "    Buffers = Left$(A(1), 4) & \" \" & Left$(F, 4) & \" \" & InStr(A(1), vbNullChar) & \" \" & Len(F)",
            "End Function"),
            "| duck duck duck 5 8 |", "Plain", calls: 1);

    // a String variable in parentheses is given back as it is without them (observed in Excel): one appended to before and after the call, which compiled code
    // leaves to the interpreter, an element and a fixed-length String.
    [TestMethod]
    public async Task AStringInParentheses_ByValue_IsWhatTheFunctionLeftInIt()
        => await AssertBothAsync(Program(
            Declares($"Private Declare PtrSafe Function Uppercase Lib \"{C}\" Alias \"_strupr\" (ByVal S As String) As LongPtr"),
            "Public Sub Main()",
            "    Debug.Print Texts() & \" \" & Others()",
            "End Sub",
            "Private Function Texts() As String",
            "    Dim S As String, T As String, I As Long",
            "    For I = 1 To 3",
            "        S = S & \"ab\"",
            "        T = S",
            "        Uppercase (S)",
            "        S = S & \"c\"",
            "    Next",
            "    Uppercase S & \"\"",
            "    Texts = S & \" \" & T",
            "End Function",
            "Private Function Others() As String",
            "    Dim A(0 To 1) As String, F As String * 4",
            "    A(1) = \"duck\": F = \"swan\"",
            "    Uppercase ((A(1)))",
            "    Uppercase (F)",
            "    Others = A(1) & \" \" & F",
            "End Function"),
            "| ABCABCABc ABCABcab DUCK SWAN |", "Texts", calls: 0);

    // a String by value is passed as the address of an ANSI copy of it, and the variable is what the function left there: one appended to before and after
    // the call, vbNullString (a null pointer), and one the code page does not hold whole, which is what of it the code page holds after the call.
    [TestMethod]
    public async Task AStringByValue_IsAnAnsiCopy_AndTheVariableIsWhatTheFunctionLeftInIt()
    {
        var observed = await AssertBothAsync(Program(
            Declares(
                $"Private Declare PtrSafe Function Uppercase Lib \"{C}\" Alias \"_strupr\" (ByVal S As String) As LongPtr",
                "Private Declare PtrSafe Function AnsiLength Lib \"kernel32\" Alias \"lstrlenA\" (ByVal S As String) As Long"),
            "Public Sub Main()",
            "    Debug.Print Texts()",
            "End Sub",
            "Private Function Texts() As String",
            "    Dim S As String, N As String, U As String, I As Long, L As Long, M As Long",
            "    For I = 1 To 3",
            "        S = S & \"ab\"",
            "        Uppercase S",
            "        S = S & \"c\"",
            "    Next",
            "    L = AnsiLength(N)",
            "    U = \"x\" & ChrW(&H101) & \"y\"",
            "    M = AnsiLength(U)",
            "    Texts = S & \" \" & L & \" \" & M & \" \" & Len(N) & \" \" & AscW(Mid$(U, 2, 1))",
            "End Function"),
            "| ABCABCABc 0 3 0 ", "Texts", calls: 5);
        StringAssert.DoesNotMatch(observed, new System.Text.RegularExpressions.Regex(" 257 \\|"), "the copy holds what the code page holds of the character");
    }

    // an argument written ByVal is passed by value, to a ByRef parameter too: a String as the address of an ANSI copy of it, whose characters the function
    // reads, into a variable, an element, a record's field and one in a With block, from a variable and a literal; vbNullString as a null pointer; a String to
    // a ByRef String parameter; a number from a variable and a literal, which the function reads as its value. A value written without ByVal is still passed
    // at the address of a copy of it, and so is the value an omitted Optional argument gives a ByRef parameter. "abcd" is &H64636261; "expa", "2-by" and "te k"
    // are &H61707865, &H79622D32 and &H6B206574 (ChaCha20's constant, RFC 8439 §2.3).
    [TestMethod]
    public async Task AnArgumentWrittenByVal_IsPassedByValue_ToAByRefParameterToo()
        => await AssertBothAsync(Program(
            Declares(
                "Private Declare PtrSafe Function AnyLength Lib \"kernel32\" Alias \"lstrlenA\" (S As Any) As Long",
                "Private Declare PtrSafe Function TextLength Lib \"kernel32\" Alias \"lstrlenA\" (S As String) As Long",
                $"Private Declare PtrSafe Function AnyAbs Lib \"{C}\" Alias \"labs\" (N As Any) As Long",
                "Private Declare PtrSafe Sub CopyNine Lib \"kernel32\" Alias \"RtlMoveMemory\" (D As Any, Optional S As Long = 9, Optional ByVal N As LongPtr = 4)",
                "Private Type Block",
                "    C(0 To 3) As Long",
                "    K As Long",
                "End Type"),
            "Public Sub Main()",
            "    Debug.Print ByValue()",
            "End Sub",
            "Private Function ByValue() As String",
            "    Dim S As String, L As Long, A(0 To 2) As Long, R As Block, Q As Block, L2 As Long, T As String",
            "    S = \"abcd\": L2 = -777",
            "    CopyAny L, ByVal S, 4",
            "    T = Hex$(L)",
            "    CopyAny L, ByVal \"dcba\", 4",
            "    T = T & \" \" & Hex$(L)",
            "    CopyAny A(1), ByVal S, 4",
            "    T = T & \" \" & Hex$(A(0)) & \"/\" & Hex$(A(1)) & \"/\" & Hex$(A(2))",
            "    CopyAny R.C(0), ByVal \"expand 32-byte k\", 16",
            "    T = T & \" \" & Hex$(R.C(0)) & \"/\" & Hex$(R.C(2)) & \"/\" & R.K",
            "    With Q",
            "        CopyAny .C(0), ByVal \"expand 32-byte k\", 16",
            "    End With",
            "    T = T & \" \" & Hex$(Q.C(0)) & \"/\" & Hex$(Q.C(3))",
            "    T = T & \" \" & AnyLength(ByVal S) & \" \" & AnyLength(ByVal vbNullString) & \" \" & TextLength(ByVal S & \"ef\")",
            "    T = T & \" \" & AnyAbs(ByVal L2) & \" \" & AnyAbs(ByVal -5&)",
            "    CopyAny L, 5&, 4",
            "    T = T & \" \" & L",
            "    CopyAny L, (L2 - 1), 4",
            "    T = T & \" \" & L",
            "    CopyNine L",
            "    ByValue = T & \" \" & L",
            "End Function"),
            "| 64636261 61626364 0/64636261/0 61707865/79622D32/0 61707865/6B206574 4 0 6 777 5 5 -778 9 |", "ByValue", calls: 2);

    // Err.LastDllError is the code the function left, after each call; Err.Clear clears it.
    [TestMethod]
    public async Task LastDllError_IsTheCodeTheFunctionLeft()
        => await AssertBothAsync(Program(
            Declares("Private Declare PtrSafe Sub SetLastError Lib \"kernel32\" (ByVal Code As Long)"),
            "Public Sub Main()",
            "    Debug.Print LastErrors()",
            "End Sub",
            "Private Function LastErrors() As String",
            "    Dim R As String",
            "    SetLastError 1234",
            "    R = Err.LastDllError & \" \"",
            "    SetLastError 87",
            "    R = R & Err.LastDllError & \" \"",
            "    Err.Clear",
            "    LastErrors = R & Err.LastDllError",
            "End Function"),
            "| 1234 87 0 |", "LastErrors", calls: 2);

    // an element of an array of numbers by reference is passed where it is in the array: two arrays, two elements of one array (the function moves within
    // it), an element to a parameter of its type, a Boolean the function left 1 in (True), an element of two dimensions, an element of an array field of the
    // module.
    [TestMethod]
    public async Task AnElementByReference_IsWhereItIsInTheArray_AndTheArrayIsWhatTheFunctionLeftInIt()
        => await AssertBothAsync(Program(
            Declares(),
            "Private Buffer(0 To 7) As Byte",
            "Public Sub Main()",
            "    Debug.Print Elements()",
            "End Sub",
            "Private Function Elements() As String",
            "    Dim A() As Byte, B() As Byte, I As Long, L(1 To 3) As Long, V As Long, Flags(0 To 1) As Boolean, M(0 To 1, 0 To 1) As Integer, W As Integer",
            "    Dim R As String",
            "    ReDim A(0 To 7)",
            "    ReDim B(0 To 7)",
            "    For I = 0 To 7",
            "        B(I) = I + 1",
            "    Next",
            "    CopyAny A(0), B(0), 8",
            "    CopyAny A(2), A(0), 4",
            "    For I = 1 To 3",
            "        V = I * 11",
            "        CopyLong L(I), V, 4",
            "    Next",
            "    FillAny Flags(0), 3, 1",
            "    W = 300",
            "    CopyAny M(1, 1), W, 2",
            "    CopyAny Buffer(4), B(0), 4",
            "    For I = 0 To 7",
            "        R = R & A(I) & Buffer(I)",
            "    Next",
            "    Elements = R & \" \" & L(1) & L(2) & L(3) & \" \" & CInt(Flags(0)) & CInt(Flags(1)) & \" \" & M(1, 1) & M(0, 1)",
            "End Function"),
            "| 1020102031427384 112233 -1-1 3000 |", "Elements", calls: 8);

    // a subscript outside its dimension is error 9, raised by the interpreter before anything is called: On Error Resume Next goes past it, and the next
    // call is compiled code's.
    [TestMethod]
    public async Task AnElementOutsideItsDimension_IsError9_AndNothingIsCalled()
        => await AssertBothAsync(Program(
            Declares(),
            "Public Sub Main()",
            "    Debug.Print Outside()",
            "End Sub",
            "Private Function Outside() As String",
            "    Dim A(0 To 3) As Byte, B(0 To 3) As Byte",
            "    On Error Resume Next",
            "    B(0) = 9",
            "    CopyAny A(99), B(0), 1",
            "    Outside = Err.Number & \" \"",
            "    Err.Clear",
            "    CopyAny A(0), B(0), 1",
            "    Outside = Outside & Err.Number & \" \" & A(0)",
            "End Function"),
            "| 9 0 9 |", "Outside", calls: 1);

    // arguments are evaluated right to left, as MS-VBA evaluates those that call nothing: of two that fail, the last one's error is raised, and nothing is
    // called; the variable passed by reference holds what it held.
    [TestMethod]
    public async Task OfTwoArgumentsThatFail_TheLastOnesErrorIsRaised_AndNothingIsCalled()
        => await AssertBothAsync(Program(
            Declares(),
            "Public Sub Main()",
            "    Debug.Print Failing()",
            "End Sub",
            "Private Function Failing() As String",
            "    Dim I1 As Integer, N As Integer, Z As Long",
            "    On Error Resume Next",
            "    N = 1",
            "    I1 = 5",
            "    CopyInteger I1, (N + 32767), 1 / Z",
            "    Failing = Err.Number & \" \" & I1 & \" \"",
            "    Err.Clear",
            "    CopyInteger I1, (N + 6), 2",
            "    Failing = Failing & Err.Number & \" \" & I1",
            "End Function"),
            "| 11 5 0 7 |", "Failing", calls: 1);

    // a library that is not there is error 53, and a function the library does not export is error 453, both trusted: the interpreter makes the call and
    // raises them, and the variable passed by reference holds what it held.
    [TestMethod]
    public async Task ATrustedLibraryOrFunctionThatIsNotThere_IsTheInterpretersError()
        => await AssertBothAsync(Program(
            Declares(
                "Private Declare PtrSafe Sub Missing Lib \"no-such-library-quack\" (ByRef N As Long)",
                $"Private Declare PtrSafe Sub NoEntry Lib \"{C}\" Alias \"no_such_function_quack\" (ByRef N As Long)"),
            "Public Sub Main()",
            "    Debug.Print GoneOn()",
            "End Sub",
            "Private Function GoneOn() As String",
            "    Dim B As Long",
            "    On Error Resume Next",
            "    B = 4",
            "    Missing B",
            "    GoneOn = Err.Number & \":\" & B & \" \"",
            "    Err.Clear",
            "    NoEntry B",
            "    GoneOn = GoneOn & Err.Number & \":\" & B",
            "End Function"),
            "| 53:4 453:4 |", "GoneOn", calls: 0,
            new() { TrustedLibraries = [C, "kernel32", "no-such-library-quack"] });

    private static string ProcessIds() => Program(
        Declares(),
        "Public Sub Main()",
        "    Debug.Print Ids()",
        "End Sub",
        "Private Function Ids() As String",
        "    Dim P As Long",
        "    On Error Resume Next",
        "    P = ProcessId()",
        "    Ids = Err.Number & \" \" & P",
        "End Function");

    private static int ProcessIdIn(string observed)
        => int.Parse(observed.Split('|')[1].Trim().Split(' ')[1], CultureInfo.InvariantCulture);

    // the call is made in the process that runs the program: compiled code's, for a library the policy trusts.
    [TestMethod]
    public async Task ACallOfATrustedLibrary_IsMadeInTheProcessThatRunsTheProgram()
        => Assert.AreEqual(Environment.ProcessId, ProcessIdIn(await AssertBothAsync(ProcessIds(), "| 0 ", "Ids", calls: 1)));

    // a library the policy does not trust is called in the external host, by the interpreter.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ACallOfALibraryThePolicyDoesNotTrust_IsTheInterpretersInTheExternalHost()
        => Assert.AreNotEqual(Environment.ProcessId, ProcessIdIn(await AssertBothAsync(ProcessIds(), "| 0 ", "Ids", calls: 0, new())));

    // a library declared in another module that the policy does not trust keeps every trusted library in the external host, said once: the interpreter
    // makes the call there.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ACallOfATrustedLibrary_WhereTheSessionDeclaresOneThePolicyDoesNotTrust_IsTheInterpretersInTheExternalHost()
    {
        var observed = await AssertBothAsync(ProcessIds(), "msvcrt", "Ids", calls: 0,
            modules: [("Other", "Attribute VB_Name = \"Other\"\r\nPublic Declare PtrSafe Function Untrusted Lib \"msvcrt\" Alias \"abs\" (ByVal N As Long) As Long\r\n")]);
        Assert.AreNotEqual(Environment.ProcessId, int.Parse(observed.Split('|')[1].Trim().Split(' ')[^1], CultureInfo.InvariantCulture));
    }

    // a function the policy blocks is error 70 where the call is, raised by the interpreter, on every host.
    [TestMethod]
    public async Task ACallThePolicyBlocks_IsError70()
    {
        var imports = Trusted();
        imports.Rules[$"{C}!_getpid"] = new() { Mode = ExecutionPolicyMode.Block };
        await AssertBothAsync(ProcessIds(), "| 70 0 |", "Ids", calls: 0, imports);
    }

    // a call the policy audits is the pipeline's, which the interpreter's call passes through; it is made in the process that runs the program all the same.
    [TestMethod]
    public async Task ACallThePolicyAudits_IsTheInterpretersInTheProcessThatRunsTheProgram()
    {
        var imports = Trusted();
        imports.Rules[$"{C}!_getpid"] = new() { Audit = ExecutionAuditLevel.All };
        Assert.AreEqual(Environment.ProcessId, ProcessIdIn(await AssertBothAsync(ProcessIds(), "| 0 ", "Ids", calls: 0, imports)));
    }
}
