using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A <c>Declare</c>d procedure is a function of a native library, called the way MS-VBA calls it (<strong>MS-VBAL §5.2.3.5</strong>): numbers as the numbers
/// they are, strings as ANSI, by value or by the address of the variable, and <c>Err.LastDllError</c> after each call. These call the libraries of
/// Windows itself, and are skipped elsewhere.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.2.3.5 External Procedure Declaration")]
[OSCondition(OperatingSystems.Windows)]
public sealed class DeclareTests
{
    private static Task<string[]> Run(string declarations, params string[] lines)
        => RunAsync([], $"Attribute VB_Name = \"Program\"\r\n{declarations}\r\nPublic Sub Main()\r\n{string.Join("\r\n", lines)}\r\nEnd Sub\r\n");

    // the function runs in the external host, a process of its own - not the one that owns the session, which a function declared wrongly would take down.
    [TestMethod]
    public async Task AFunctionThatTakesNothing_IsCalled_InAProcessOfItsOwn_AndWhatItReturnsIsALong()
    {
        var output = await Run(
            "Private Declare PtrSafe Function GetCurrentProcessId Lib \"kernel32\" () As Long",
            "Debug.Print GetCurrentProcessId");

        var caller = int.Parse(output.Single(), System.Globalization.CultureInfo.InvariantCulture);
        Assert.AreNotEqual(Environment.ProcessId, caller);
        using var process = System.Diagnostics.Process.GetProcessById(caller);
        Assert.AreEqual("rdc", process.ProcessName);
    }

    // an element of an array is a variable (MS-VBAL §5.6.13.1), and MS-VBA passes its address: the function writes the element (recorded in Excel).
    [TestMethod]
    public async Task AnElementOfAnArray_PassedByRef_IsWrittenByTheFunction()
        => CollectionAssert.AreEqual(new[] { "True" }, await Run(
            "Private Declare PtrSafe Function QueryPerformanceFrequency Lib \"kernel32\" (ByRef lpFrequency As Currency) As Long",
            "Dim f(0) As Currency",
            "QueryPerformanceFrequency f(0)",
            "Debug.Print f(0) > 0"));

    // MS-VBA passes the address of the element where it is in the array's data: the function writes the elements after it too (recorded in Excel).
    private const string CopyMemory =
        "Private Declare PtrSafe Sub CopyMemory Lib \"kernel32\" Alias \"RtlMoveMemory\" (Destination As Any, Source As Any, ByVal Length As LongPtr)";

    [TestMethod]
    public async Task AnElementOfAnArray_PassedAsAny_IsTheStartOfTheArraysData()
        => CollectionAssert.AreEqual(new[] { "1234" }, await Run(CopyMemory,
            "Dim a(3) As Byte, b(3) As Byte, i As Long",
            "For i = 0 To 3: b(i) = i + 1: Next",
            "CopyMemory a(0), b(0), 4",
            "Debug.Print CStr(a(0)) & a(1) & a(2) & a(3)"));

    // a ByRef parameter given an element is the element (MS-VBAL §5.3.1.11): the function is given its place in the array, not the parameter's value alone.
    [TestMethod]
    public async Task AnElementOfAnArray_PassedOnByRef_IsWhereItIsInTheArraysData()
        => CollectionAssert.AreEqual(new[] { "5050 1 2 100" }, await Run(
            string.Join("\r\n",
                CopyMemory,
                "Private Sub Fill(ByRef first As Byte, ByRef source As Byte, ByVal n As Long)",
                "    CopyMemory first, source, n",
                "End Sub"),
            "Dim a(0 To 99) As Byte, b(0 To 99) As Byte, i As Long, sum As Long",
            "For i = 0 To 99: b(i) = i + 1: Next",
            "Fill a(0), b(0), 100",
            "For i = 0 To 99: sum = sum + a(i): Next",
            "Debug.Print sum & \" \" & a(0) & \" \" & a(1) & \" \" & a(99)"));

    [TestMethod]
    public async Task AnElementOfAnArray_PassedAsAny_IsWhereItIsInTheArraysData()
        => CollectionAssert.AreEqual(new[] { "0120" }, await Run(CopyMemory,
            "Dim a(3) As Byte, b(3) As Byte, i As Long",
            "For i = 0 To 3: b(i) = i + 1: Next",
            "CopyMemory a(1), b(0), 2",
            "Debug.Print CStr(a(0)) & a(1) & a(2) & a(3)"));

    [TestMethod]
    public async Task AnElementOfAnArrayOfLongs_PassedAsALong_IsTheStartOfTheArraysData()
        => CollectionAssert.AreEqual(new[] { "789" }, await Run(
            "Private Declare PtrSafe Sub CopyLong Lib \"kernel32\" Alias \"RtlMoveMemory\" (Destination As Long, Source As Long, ByVal Length As LongPtr)",
            "Dim l(2) As Long, m(2) As Long",
            "m(0) = 7: m(1) = 8: m(2) = 9",
            "CopyLong l(0), m(0), 12",
            "Debug.Print CStr(l(0)) & l(1) & l(2)"));

    // 4 KB holding every value a byte has: each byte the function wrote comes back, and the array it copied from comes back as it was. (i * 7) Mod 256 is
    // 255 at 73, and 249 at 4095.
    [TestMethod]
    public async Task FourKilobytesOfAnArray_PassedAsAny_ComeBackAsTheFunctionLeftThem()
        => CollectionAssert.AreEqual(new[] { "0 0 255 0 249" }, await Run(CopyMemory,
            "Dim a(4095) As Byte, b(4095) As Byte, i As Long, wrong As Long, changed As Long",
            "For i = 0 To 4095: b(i) = (i * 7) Mod 256: Next",
            "CopyMemory a(0), b(0), 4096",
            "For i = 0 To 4095",
            "    If a(i) <> (i * 7) Mod 256 Then wrong = wrong + 1",
            "    If b(i) <> (i * 7) Mod 256 Then changed = changed + 1",
            "Next",
            "Debug.Print CStr(wrong) & \" \" & changed & \" \" & a(73) & \" \" & a(0) & \" \" & a(4095)"));

    // an array of each type held as bytes is its data, both ways: copied into another array through native memory, each element is the value it was, at the
    // edges of its type.
    [TestMethod]
    [DataRow("Integer", "-32768", "32767", 4, "")]
    [DataRow("Boolean", "True", "False", 4, "")]
    [DataRow("Long", "-2147483647 - 1", "2147483647", 8, "")]
    [DataRow("Side", "Low", "High", 8, "Private Enum Side\r\n    Low = -2147483647 - 1\r\n    High = 2147483647\r\nEnd Enum")]
    [DataRow("LongLong", "-9223372036854775807^ - 1", "9223372036854775807^", 16, "")]
    [DataRow("Currency", "-922337203685477.5807@ - 0.0001@", "922337203685477.5807@", 16, "")]
    [DataRow("Single", "CSng(1.1)", "-CSng(3.4E+38)", 8, "")]
    [DataRow("Double", "0.1 + 0.2", "-1E+300", 16, "")]
    [DataRow("Date", "#12/10/2026 1:45:30 PM#", "#1/1/100#", 16, "")]
    public async Task AnArrayOfEachTypeHeldAsBytes_CopiedThroughNativeMemory_HoldsTheValuesCopied(string type, string first, string second, int bytes,
        string declaration)
        => CollectionAssert.AreEqual(new[] { "True True" }, await Run(CopyMemory + "\r\n" + declaration,
            $"Dim a(1) As {type}, b(1) As {type}",
            $"b(0) = {first}: b(1) = {second}",
            $"CopyMemory a(0), b(0), {bytes}",
            "Debug.Print (a(0) = b(0)) & \" \" & (a(1) = b(1))"));

    // and its data is the memory MS-VBA holds it in: little-endian, True as the Integer -1, a Currency as its ten-thousandths, a Single and a Double as
    // IEEE 754, a Date as the Double of its day number.
    [TestMethod]
    [DataRow("Integer", "-2", "254 255")]
    [DataRow("Boolean", "True", "255 255")]
    [DataRow("Long", "258", "2 1 0 0")]
    [DataRow("LongLong", "258^", "2 1 0 0 0 0 0 0")]
    [DataRow("Currency", "1@", "16 39 0 0 0 0 0 0")]
    [DataRow("Single", "1", "0 0 128 63")]
    [DataRow("Double", "1", "0 0 0 0 0 0 240 63")]
    [DataRow("Date", "#1/1/1900#", "0 0 0 0 0 0 0 64")]
    public async Task AnArrayOfEachTypeHeldAsBytes_CopiedToBytes_IsTheMemoryMSVBAHoldsItIn(string type, string value, string memory)
        => CollectionAssert.AreEqual(new[] { memory }, await Run(CopyMemory,
            $"Dim b(1) As {type}, c(7) As Byte, i As Long, s As String",
            $"b(0) = {value}",
            $"CopyMemory c(0), b(0), {memory.Split(' ').Length}",
            $"For i = 0 To {memory.Split(' ').Length - 1}: s = s & \" \" & c(i): Next",
            "Debug.Print Mid$(s, 2)"));

    // the element given is where it is in the array's data whatever the width of an element: the function writes it and the elements after it, no other.
    [TestMethod]
    [DataRow("Integer", 4)]
    [DataRow("Long", 8)]
    [DataRow("Double", 16)]
    public async Task AnElementInsideAnArray_PassedAsAny_IsWhereItIsInTheArraysData_WhateverTheWidthOfAnElement(string type, int bytes)
        => CollectionAssert.AreEqual(new[] { "0 0 7 8" }, await Run(CopyMemory,
            $"Dim a(3) As {type}, b(1) As {type}",
            "b(0) = 7: b(1) = 8",
            $"CopyMemory a(2), b(0), {bytes}",
            "Debug.Print a(0) & \" \" & a(1) & \" \" & a(2) & \" \" & a(3)"));

    // two elements of one array given to one call are two places in the same data: RtlMoveMemory copies between them as memmove does, the places
    // overlapping, and the array holds the copy, shifted by one element either way.
    [TestMethod]
    [DataRow("Byte", "a(1), a(0)", 4, "1 1 2 3 4 6")]
    [DataRow("Byte", "a(0), a(1)", 4, "2 3 4 5 5 6")]
    [DataRow("Long", "a(1), a(0)", 16, "1 1 2 3 4 6")]
    [DataRow("Long", "a(0), a(1)", 16, "2 3 4 5 5 6")]
    public async Task TwoElementsOfOneArray_PassedAsAny_AreTwoPlacesInTheSameData(string type, string arguments, int bytes, string shifted)
        => CollectionAssert.AreEqual(new[] { shifted }, await Run(CopyMemory,
            $"Dim a(5) As {type}, i As Long, s As String",
            "For i = 0 To 5: a(i) = i + 1: Next",
            $"CopyMemory {arguments}, {bytes}",
            "For i = 0 To 5: s = s & \" \" & a(i): Next",
            "Debug.Print Mid$(s, 2)"));

    [TestMethod]
    public async Task ASub_IsCalledWithANumberByValue()
        => CollectionAssert.AreEqual(new[] { "slept" }, await Run(
            "Private Declare PtrSafe Sub Sleep Lib \"kernel32\" (ByVal dwMilliseconds As Long)",
            "Sleep 1",
            "Debug.Print \"slept\""));

    [TestMethod]
    public async Task AStringByValue_IsPassedAsANSI_UnderItsAlias()
        => CollectionAssert.AreEqual(new[] { "5" }, await Run(
            "Private Declare PtrSafe Function StringLength Lib \"kernel32\" Alias \"lstrlenA\" (ByVal text As String) As Long",
            "Debug.Print StringLength(\"hello\")"));

    // ByVal before the argument of an As Any parameter passes the address of an ANSI copy of the String, which the function copies the characters from:
    // "expa" and "te k" (RFC 8439 §2.3), into a record's field.
    [TestMethod]
    public async Task AStringWrittenByVal_ToAnAsAnyParameter_IsTheAddressOfItsCharacters()
        => CollectionAssert.AreEqual(new[] { "61707865 6B206574" }, await Run(
            CopyMemory + "\r\nPrivate Type Block\r\n    C(0 To 3) As Long\r\nEnd Type",
            "Dim R As Block, S As String",
            "S = \"expand 32-byte k\"",
            "CopyMemory R.C(0), ByVal S, Len(S)",
            "Debug.Print Hex$(R.C(0)) & \" \" & Hex$(R.C(3))"));

    [TestMethod]
    public async Task AStringBufferPassedByValue_TakesWhatTheFunctionWroteIntoIt()
        // every process of Windows has OS=Windows_NT: the function writes it and its terminator over the first eleven of the buffer's twelve characters, and
        // the buffer keeps its length.
        => CollectionAssert.AreEqual(new[] { "10", "12", "Windows_NT\0" }, await Run(
            "Private Declare PtrSafe Function GetEnvironmentVariable Lib \"kernel32\" Alias \"GetEnvironmentVariableA\" (ByVal lpName As String, ByVal lpBuffer As String, ByVal nSize As Long) As Long",
            "Dim buffer As String",
            "buffer = \"            \"",
            "Dim length As Long",
            "length = GetEnvironmentVariable(\"OS\", buffer, 12)",
            "Debug.Print length",
            "Debug.Print Len(buffer)",
            "Debug.Print buffer"));

    private const string CopyString =
        "Private Declare PtrSafe Function CopyString Lib \"kernel32\" Alias \"lstrcpynA\" (ByVal d As String, ByVal s As String, ByVal n As Long) As LongPtr";

    // lstrcpynA writes "duck" and its terminator into the buffer. MS-VBA gives it back to each of these (recorded in Excel): an element of an array, a field of
    // a record and of an element, and a fixed-length String variable, element and field, which keep their length. The resizable array is free to be
    // resized once the calls are over.
    [TestMethod]
    public async Task AStringBufferPassedByValue_ThatIsAnElementAFieldOrAFixedLengthString_TakesWhatTheFunctionWroteIntoIt()
        => CollectionAssert.AreEqual(new[] { "duck 5 8", "duck 5 8", "duck 5 8", "duck 5 8", "duck 5 8", "duck 5 8", "0" }, await Run(
            string.Join("\r\n",
                CopyString,
                "Private Type R",
                "    S As String",
                "    F As String * 8",
                "End Type",
                "Private Sub Show(ByVal s As String)",
                "    Debug.Print Left$(s, 4) & \" \" & InStr(s, vbNullChar) & \" \" & Len(s)",
                "End Sub"),
            "Dim b() As String, x As R, y(0 To 1) As R, f As String * 8, g(0 To 1) As String * 8",
            "ReDim b(0 To 1)",
            "b(1) = \"........\": x.S = b(1): y(1).S = b(1): f = b(1): g(1) = b(1): x.F = b(1)",
            "CopyString b(1), \"duck\", 5: Show b(1)",
            "CopyString x.S, \"duck\", 5: Show x.S",
            "CopyString y(1).S, \"duck\", 5: Show y(1).S",
            "CopyString f, \"duck\", 5: Show f",
            "CopyString g(1), \"duck\", 5: Show g(1)",
            "CopyString x.F, \"duck\", 5: Show x.F",
            "ReDim b(0 To 0)",
            "Debug.Print UBound(b)"));

    // parentheses around the variable change nothing, however many: MS-VBA gives it back what the function wrote (recorded in Excel). MS-VBAL §5.6.6 has a
    // value there. The variable another was assigned to before the call keeps what it held.
    [TestMethod]
    public async Task AStringBufferPassedByValue_InParentheses_TakesWhatTheFunctionWroteIntoIt()
        => CollectionAssert.AreEqual(new[] { "duck 5 8", "duck 5 8", "duck 5 8", "duck 5 8", "duck 5 8", "duck 5 8", "........" }, await Run(
            string.Join("\r\n",
                CopyString,
                "Private Type R",
                "    S As String",
                "End Type",
                "Private Sub Show(ByVal s As String)",
                "    Debug.Print Left$(s, 4) & \" \" & InStr(s, vbNullChar) & \" \" & Len(s)",
                "End Sub"),
            "Dim s As String, u As String, w As String, t As String, b(0 To 1) As String, x As R, f As String * 8",
            "s = \"........\": u = s: w = s: t = s: b(1) = s: x.S = s: f = s",
            "CopyString (s), \"duck\", 5: Show s",
            "CopyString ((u)), \"duck\", 5: Show u",
            "Call CopyString((w), \"duck\", 5): Show w",
            "CopyString (b(1)), \"duck\", 5: Show b(1)",
            "CopyString (x.S), \"duck\", 5: Show x.S",
            "CopyString (f), \"duck\", 5: Show f",
            "Debug.Print t"));

    // what encloses no String variable is a value, which nothing gives back, and so is every other argument in parentheses: a String joined to nothing, a
    // Variant and its element, a Long given to a ByRef and to an As Any parameter (recorded in Excel), and a String given to a procedure of the project.
    [TestMethod]
    public async Task AnyOtherArgumentInParentheses_KeepsWhatItHeld()
        => CollectionAssert.AreEqual(new[] { "........", "........", "........", "1", "1", "........" }, await Run(
            string.Join("\r\n",
                CopyString,
                CopyMemory,
                "Private Declare PtrSafe Sub CopyLong Lib \"kernel32\" Alias \"RtlMoveMemory\" (ByRef d As Long, ByRef s As Long, ByVal n As LongPtr)",
                "Private Sub Change(ByRef s As String)",
                "    s = \"changed\"",
                "End Sub"),
            "Dim s As String, w As Variant, v(0 To 1) As Variant, n As Long, m As Long",
            "s = \"........\": w = s: v(0) = s: n = 1: m = 2",
            "CopyString (s & \"\"), \"duck\", 5: Debug.Print s",
            "CopyString (w), \"duck\", 5: Debug.Print w",
            "CopyString (v(0)), \"duck\", 5: Debug.Print v(0)",
            "CopyLong (n), m, 4: Debug.Print n",
            "CopyMemory (n), m, 4: Debug.Print n",
            "Change (s): Debug.Print s"));

    // a Variant holding a String and an element of a Variant array are not given back (recorded in Excel). An element of a String array a Variant holds is not
    // either: that is RD-VBA's, which no Excel row measured.
    [TestMethod]
    public async Task AStringBufferPassedByValue_ThatIsAVariantOrItsElement_KeepsWhatItHeld()
        => CollectionAssert.AreEqual(new[] { "........", "........", "........" }, await Run(CopyString,
            "Dim w As Variant, v(0 To 1) As Variant, s(0 To 1) As String, a As Variant",
            "w = \"........\": v(0) = w: s(0) = w: a = s",
            "CopyString w, \"duck\", 5: Debug.Print w",
            "CopyString v(0), \"duck\", 5: Debug.Print v(0)",
            "CopyString a(0), \"duck\", 5: Debug.Print a(0)"));

    // RtlMoveMemory gives the String of a ByRef parameter a new String of four characters, which a fixed-length String variable is let to: padded to its length.
    // RD-VBA's: no Excel row measured it.
    [TestMethod]
    public async Task AFixedLengthString_GivenToAByRefString_IsWhatTheFunctionLeft_PaddedToItsLength()
        => CollectionAssert.AreEqual(new[] { "[duck    ]" }, await Run(
            "Private Declare PtrSafe Function NewText Lib \"oleaut32\" Alias \"SysAllocStringByteLen\" (ByVal s As String, ByVal n As Long) As LongPtr\r\n"
                + "Private Declare PtrSafe Sub PutText Lib \"kernel32\" Alias \"RtlMoveMemory\" (ByRef d As String, ByRef s As LongPtr, ByVal n As LongPtr)",
            "Dim f As String * 8, p As LongPtr",
            "f = \"........\": p = NewText(\"duck\", 4)",
            "PutText f, p, 8",
            "Debug.Print \"[\" & f & \"]\""));

    [TestMethod]
    public async Task ANumberByReference_IsTheVariableTheFunctionWritesTo()
        => CollectionAssert.AreEqual(new[] { "True", "True" }, await Run(
            "Private Declare PtrSafe Function QueryPerformanceFrequency Lib \"kernel32\" (ByRef frequency As LongLong) As Long",
            "Dim frequency As LongLong",
            "Debug.Print QueryPerformanceFrequency(frequency) <> 0",
            "Debug.Print frequency > 0"));

    [TestMethod]
    public async Task AVariableOfAnEnum_ByReferenceToALong_IsTheVariableTheFunctionWritesTo()
        // an Enum is the declared type Long (MS-VBAL §5.2.3.4), so the variable is passed by its address and not copied. The interval between the clock's
        // adjustments is a number of 100-nanosecond units, never 0.
        => CollectionAssert.AreEqual(new[] { "True" }, await Run(
            "Private Declare PtrSafe Function GetSystemTimeAdjustment Lib \"kernel32\" (ByRef adjustment As Long, ByRef increment As Long, ByRef disabled As Long) As Long",
            "Dim adjustment As Long",
            "Dim increment As VbDayOfWeek",
            "Dim disabled As Long",
            "GetSystemTimeAdjustment adjustment, increment, disabled",
            "Debug.Print increment > 0"));

    [TestMethod]
    public async Task ACurrencyByReference_IsItsScaled64Bits_AsTheIdiomHasIt()
        => CollectionAssert.AreEqual(new[] { "True" }, await Run(
            "Private Declare PtrSafe Function QueryPerformanceCounter Lib \"kernel32\" (ByRef counter As Currency) As Long",
            "Dim counter As Currency",
            "QueryPerformanceCounter counter",
            "Debug.Print counter > 0"));

    [TestMethod]
    public async Task AnArgumentAsAny_IsPassedAsWhatItIs()
        => CollectionAssert.AreEqual(new[] { "5" }, await Run(
            "Private Declare PtrSafe Function StringLength Lib \"kernel32\" Alias \"lstrlenA\" (ByVal text As Any) As Long",
            "Debug.Print StringLength(\"quack\")"));

    [TestMethod]
    public async Task AfterACall_LastDllErrorIsTheCodeTheFunctionLeft()
        => CollectionAssert.AreEqual(new[] { "0", "6" }, await Run(
            "Private Declare PtrSafe Function CloseHandle Lib \"kernel32\" (ByVal handle As LongPtr) As Long",
            "Debug.Print CloseHandle(12345)",
            "Debug.Print Err.LastDllError"));

    [TestMethod]
    public async Task VbNullString_IsANullPointer_AndAZeroLengthStringIsNot()
        => CollectionAssert.AreEqual(new[] { "0", "0" }, await Run(
            // lstrlenA counts the characters before the terminator, and answers 0 for a null pointer rather than reading through it.
            "Private Declare PtrSafe Function StringLength Lib \"kernel32\" Alias \"lstrlenA\" (ByVal text As String) As Long",
            "Debug.Print StringLength(vbNullString)",
            "Debug.Print StringLength(\"\")"));

    // GetModuleHandleA tells a null pointer from a zero-length string, which lstrlenA does not: given a null pointer it answers the module of the process
    // that calls it, and given a zero-length string, none. Its handle is declared As LongLong, a pointer's width in the 64-bit environment these run in.
    [TestMethod]
    public async Task VbNullString_ByValAsString_IsANullPointer_WhereAZeroLengthStringIsNot()
        => CollectionAssert.AreEqual(new[] { "True", "False" }, await Run(
            "Private Declare PtrSafe Function ModuleHandle Lib \"kernel32\" Alias \"GetModuleHandleA\" (ByVal name As String) As LongLong",
            "Debug.Print ModuleHandle(vbNullString) <> 0",
            "Debug.Print ModuleHandle(\"\") <> 0"));

    [TestMethod]
    public async Task VbNullString_AsAny_IsANullPointer_WhereAZeroLengthStringIsNot()
        // an As Any argument is passed as what it is, and vbNullString is a String whose value is zero.
        => CollectionAssert.AreEqual(new[] { "True", "False" }, await Run(
            "Private Declare PtrSafe Function ModuleHandle Lib \"kernel32\" Alias \"GetModuleHandleA\" (ByVal name As Any) As LongLong",
            "Debug.Print ModuleHandle(vbNullString) <> 0",
            "Debug.Print ModuleHandle(\"\") <> 0"));

    [TestMethod]
    public async Task AnOrdinalAlias_NamesTheFunctionByItsNumber()
    {
        // the ordinal of lstrlenA in this machine's kernel32, found the way a program written against it would have found it.
        var ordinal = OrdinalOf("kernel32.dll", "lstrlenA");

        CollectionAssert.AreEqual(new[] { "5" }, await Run(
            $"Private Declare PtrSafe Function StringLength Lib \"kernel32\" Alias \"#{ordinal}\" (ByVal text As String) As Long",
            "Debug.Print StringLength(\"hello\")"));
    }

    // reads the export directory of a loaded module: the ordinal of a named export is its position in the ordinal table plus the base.
    private static int OrdinalOf(string module, string export)
    {
        var handle = System.Runtime.InteropServices.NativeLibrary.Load(module);
        var peHeader = System.Runtime.InteropServices.Marshal.ReadInt32(handle, 0x3C);
        var directory = System.Runtime.InteropServices.Marshal.ReadInt32(handle, peHeader + (IntPtr.Size == 8 ? 0x88 : 0x78));
        var ordinalBase = System.Runtime.InteropServices.Marshal.ReadInt32(handle, directory + 0x10);
        var names = System.Runtime.InteropServices.Marshal.ReadInt32(handle, directory + 0x18);
        var nameTable = System.Runtime.InteropServices.Marshal.ReadInt32(handle, directory + 0x20);
        var ordinalTable = System.Runtime.InteropServices.Marshal.ReadInt32(handle, directory + 0x24);
        for (var index = 0; index < names; index++)
        {
            var name = System.Runtime.InteropServices.Marshal.PtrToStringAnsi(handle + System.Runtime.InteropServices.Marshal.ReadInt32(handle, nameTable + (index * 4)));
            if (name == export)
            {
                return ordinalBase + System.Runtime.InteropServices.Marshal.ReadInt16(handle, ordinalTable + (index * 2));
            }
        }

        throw new InvalidOperationException($"{module} does not export {export}.");
    }

    // a Variant given to As Any is its VARIANT: the type is its first two bytes (3, a Long), which a program reads there.
    [TestMethod]
    public async Task AVariantGivenToAsAny_IsItsVariant_WhichBeginsWithItsType()
        => CollectionAssert.AreEqual(new[] { "3 14 8" }, await Run(CopyMemory,
            "Dim v(0 To 2) As Variant, vt(0 To 2) As Integer, i As Long",
            "v(0) = 70000: v(1) = CDec(1.5): v(2) = \"abc\"",
            "For i = 0 To 2",
            "CopyMemory vt(i), v(i), 2",
            "Next",
            "Debug.Print vt(0) & \" \" & vt(1) & \" \" & vt(2)"));

    // one VARIANT copied over another is the value it held, and the variable it was copied from keeps its own.
    [TestMethod]
    [DataRow("70000", "Long 70000", DisplayName = "Long")]
    [DataRow("CDec(1.5)", "Decimal 1.5", DisplayName = "Decimal")]
    [DataRow("\"abc\"", "String abc", DisplayName = "String")]
    public async Task AVariantCopiedOverAnother_IsTheValueItHeld(string value, string expected)
        => CollectionAssert.AreEqual(new[] { $"{expected} {expected}" }, await Run(CopyMemory,
            "Dim v(0 To 1) As Variant",
            $"v(1) = {value}",
            "v(0) = \"before\"",
            "CopyMemory v(0), v(1), 16",
            "Debug.Print TypeName(v(0)) & \" \" & v(0) & \" \" & TypeName(v(1)) & \" \" & v(1)"));

    // a string moved from one Variant to another, as programs do: copied, then the first is cleared.
    [TestMethod]
    public async Task AVariantMovedToAnother_IsReadable_AndTheOneClearedIsEmpty()
        => CollectionAssert.AreEqual(new[] { "abc Empty" }, await Run(CopyMemory,
            "Dim a As Variant, b As Variant, zeros(0 To 23) As Byte",
            "a = \"abc\"",
            "CopyMemory b, a, 16",
            "CopyMemory a, zeros(0), 16",
            "Debug.Print b & \" \" & TypeName(a)"));

    [TestMethod]
    public async Task ALibraryThatIsNotThere_IsFileNotFound_AndAFunctionItDoesNotExport_IsNoEntryPoint()
        => CollectionAssert.AreEqual(new[] { "53", "453" }, await Run(
            "Private Declare PtrSafe Function Nothing1 Lib \"no-such-library-quack\" () As Long\r\nPrivate Declare PtrSafe Function Nothing2 Lib \"kernel32\" Alias \"NoSuchFunctionQuack\" () As Long",
            "On Error Resume Next",
            "Debug.Print Nothing1",
            "Debug.Print Err.Number",
            "Err.Clear",
            "Debug.Print Nothing2",
            "Debug.Print Err.Number"));

    // what MS-VBA would not survive: a function declared wrongly - here, told to copy from an address that is no memory at all - takes down the process that
    // called it. That is the external host, not the one that owns the session: the program is told, as error 49, and goes on, and the next call starts another.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AFunctionThatTakesDownTheProcessThatCalledIt_IsBadDllCallingConvention_AndTheProgramGoesOn()
    {
        using var host = RDCore.Tests.External.ExternalHosts.New();
        var libraries = new WorkspaceLibraries([], new RDCore.Tests.Runtime.Libraries.InMemoryLibrarySource(), Outside: RDCore.Tests.External.ExternalHosts.WorldOf(host));

        var output = await RunAsync([], "Attribute VB_Name = \"Program\"\r\n" + string.Join("\r\n",
            "Private Declare PtrSafe Sub CopyMemory Lib \"kernel32\" Alias \"RtlMoveMemory\" (ByVal destination As LongPtr, ByVal source As LongPtr, ByVal length As LongPtr)",
            "Private Declare PtrSafe Function StringLength Lib \"kernel32\" Alias \"lstrlenA\" (ByVal text As String) As Long",
            "Public Sub Main()",
            "On Error Resume Next",
            "CopyMemory 0, 8, 8",
            "Debug.Print Err.Number",
            "Err.Clear",
            "Debug.Print StringLength(\"quack\")",
            "End Sub") + "\r\n", libraries);

        CollectionAssert.AreEqual(new[] { "49", "5" }, output);
    }
}
