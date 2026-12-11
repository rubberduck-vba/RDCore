using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A user-defined type is passed to a native function by the address of a copy of it, as MS-VBA passes it: laid out as it is in memory, its strings in the ANSI
/// code page - a fixed-length <c>String * n</c> as <em>n</em> bytes inline - and taken back into the variable's fields when the function returns. These call the
/// libraries of Windows itself, and are skipped elsewhere.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.2.3.5 External Procedure Declaration")]
[OSCondition(OperatingSystems.Windows)]
public sealed class DeclareRecordTests
{
    private static Task<string[]> Run(string declarations, params string[] lines)
        => RunAsync([], $"Attribute VB_Name = \"Program\"\r\n{declarations}\r\nPublic Sub Main()\r\n{string.Join("\r\n", lines)}\r\nEnd Sub\r\n");

    // the year GetSystemTime filled in, and whether its month is one: the year is the one of the clock before the run, or after it, should the run span a new
    // year.
    private static void AssertTheTime(int yearBefore, string[] printed)
    {
        var yearAfter = DateTime.UtcNow.Year;
        Assert.HasCount(2, printed);
        CollectionAssert.Contains(new[] { yearBefore.ToString(System.Globalization.CultureInfo.InvariantCulture),
            yearAfter.ToString(System.Globalization.CultureInfo.InvariantCulture) }, printed[0].Trim(), "the year");
        Assert.AreEqual("True", printed[1], "the month");
    }

    [TestMethod]
    public async Task ARecordOfNumbers_IsFilledInByTheFunction()
    {
        var yearBefore = DateTime.UtcNow.Year;
        AssertTheTime(yearBefore, await Run(
            string.Join("\r\n",
                "Private Type SYSTEMTIME",
                "    wYear As Integer",
                "    wMonth As Integer",
                "    wDayOfWeek As Integer",
                "    wDay As Integer",
                "    wHour As Integer",
                "    wMinute As Integer",
                "    wSecond As Integer",
                "    wMilliseconds As Integer",
                "End Type",
                "Private Declare PtrSafe Sub GetSystemTime Lib \"kernel32\" (lpSystemTime As SYSTEMTIME)"),
            "Dim clock As SYSTEMTIME",
            "GetSystemTime clock",
            "Debug.Print clock.wYear",
            "Debug.Print clock.wMonth >= 1 And clock.wMonth <= 12"));
    }

    // the type of another module travels to the host with that module's name, and the copy is laid out from the type the variable has, whichever name
    // the declaration used.
    [TestMethod]
    public async Task ARecordOfAnotherModule_IsFilledInByTheFunction()
    {
        var yearBefore = DateTime.UtcNow.Year;
        AssertTheTime(yearBefore, await RunAsync(
            [],
            [("Mod2", StandardModule("Mod2",
                "Public Type SYSTEMTIME",
                "    wYear As Integer",
                "    wMonth As Integer",
                "    wDayOfWeek As Integer",
                "    wDay As Integer",
                "    wHour As Integer",
                "    wMinute As Integer",
                "    wSecond As Integer",
                "    wMilliseconds As Integer",
                "End Type"))],
            string.Join("\r\n",
                "Attribute VB_Name = \"Program\"",
                "Private Declare PtrSafe Sub GetSystemTime Lib \"kernel32\" (lpSystemTime As Mod2.SYSTEMTIME)",
                "Public Sub Main()",
                "Dim clock As SYSTEMTIME",
                "GetSystemTime clock",
                "Debug.Print clock.wYear",
                "Debug.Print clock.wMonth >= 1 And clock.wMonth <= 12",
                "End Sub",
                "")));
    }

    // the classic: a fixed-length String is 128 ANSI bytes in the copy, so the size the function is told is Len of the type, 148 - as the A flavour expects.
    [TestMethod]
    public async Task AFixedLengthStringField_IsItsAnsiBytesInline_AsTheAnsiFlavourOfAFunctionExpects()
        => CollectionAssert.AreEqual(new[] { "148", "True", "2", "True" }, await Run(
            string.Join("\r\n",
                "Private Type OSVERSIONINFO",
                "    dwOSVersionInfoSize As Long",
                "    dwMajorVersion As Long",
                "    dwMinorVersion As Long",
                "    dwBuildNumber As Long",
                "    dwPlatformId As Long",
                "    szCSDVersion As String * 128",
                "End Type",
                "Private Declare PtrSafe Function GetVersionEx Lib \"kernel32\" Alias \"GetVersionExA\" (lpVersionInformation As OSVERSIONINFO) As Long"),
            "Dim info As OSVERSIONINFO",
            "info.dwOSVersionInfoSize = Len(info)",
            "Debug.Print info.dwOSVersionInfoSize",
            "Debug.Print GetVersionEx(info) <> 0",
            "Debug.Print info.dwPlatformId",
            "Debug.Print info.dwMajorVersion >= 6"));

    // a pointer field is as wide as the environment's pointers, and on a boundary as wide: the fields after it are where the function wrote them.
    [TestMethod]
    public async Task APointerField_IsOnTheBoundaryOfItsWidth_AndTheFieldsAfterItAreWhereTheFunctionWroteThem()
        => CollectionAssert.AreEqual(new[] { "4096", Environment.ProcessorCount.ToString(System.Globalization.CultureInfo.InvariantCulture), "65536" }, await Run(
            string.Join("\r\n",
                "Private Type SYSTEM_INFO",
                "    wProcessorArchitecture As Integer",
                "    wReserved As Integer",
                "    dwPageSize As Long",
                "    lpMinimumApplicationAddress As LongPtr",
                "    lpMaximumApplicationAddress As LongPtr",
                "    dwActiveProcessorMask As LongPtr",
                "    dwNumberOfProcessors As Long",
                "    dwProcessorType As Long",
                "    dwAllocationGranularity As Long",
                "    wProcessorLevel As Integer",
                "    wProcessorRevision As Integer",
                "End Type",
                "Private Declare PtrSafe Sub GetSystemInfo Lib \"kernel32\" (lpSystemInfo As SYSTEM_INFO)"),
            "Dim info As SYSTEM_INFO",
            "GetSystemInfo info",
            "Debug.Print info.dwPageSize",
            "Debug.Print info.dwNumberOfProcessors",
            "Debug.Print info.dwAllocationGranularity"));

    // a record copied into another through native memory reads back as it was written: a nested type on its own boundary, a Double on eight, a fixed-size array
    // and a fixed-length String inline - the copy is laid out the same way both ways. Inner is 16 bytes (a Byte, then a Double at 8); Outer puts it at 8, its
    // array at 24, its 4 ANSI characters at 36, and is 40 bytes in all.
    [TestMethod]
    public async Task ANestedRecord_AFixedArrayAndAFixedString_AreLaidOutAsTheyAreInMemory_BothWays()
        => CollectionAssert.AreEqual(new[] { "7", "9", "2.5", "10 20 30", "duck" }, await Run(
            string.Join("\r\n",
                "Private Type Inner",
                "    Tag As Byte",
                "    Weight As Double",
                "End Type",
                "Private Type Outer",
                "    Count As Integer",
                "    Contents As Inner",
                "    Values(1 To 3) As Long",
                "    Name As String * 4",
                "End Type",
                "Private Declare PtrSafe Sub CopyMemory Lib \"kernel32\" Alias \"RtlMoveMemory\" (destination As Any, source As Any, ByVal length As LongPtr)"),
            "Dim source As Outer",
            "Dim copy As Outer",
            "source.Count = 7",
            "source.Contents.Tag = 9",
            "source.Contents.Weight = 2.5",
            "source.Values(1) = 10",
            "source.Values(2) = 20",
            "source.Values(3) = 30",
            "source.Name = \"duck\"",
            "CopyMemory copy, source, 40",
            "Debug.Print copy.Count",
            "Debug.Print copy.Contents.Tag",
            "Debug.Print copy.Contents.Weight",
            "Debug.Print copy.Values(1) & \" \" & copy.Values(2) & \" \" & copy.Values(3)",
            "Debug.Print copy.Name"));

    // fixed-size arrays are the record's data where they are: after the fields before them, on their elements' boundary, and each whole when two arrays of
    // bytes follow each other. Framed puts its Integer at 0, its Longs at 4, its two pairs of bytes at 20 and 22, and is 24 bytes in all: read from bytes
    // 0 to 23, the Integer is 256 (bytes 0 and 1), the first Long 117835012 (bytes 4 to 7) and the last 319951120 (bytes 16 to 19).
    [TestMethod]
    public async Task FixedArrayFields_AreTheRecordsDataWhereTheyAre_WhenReadFromBytes()
        => CollectionAssert.AreEqual(new[] { "256 117835012 319951120 20 21 22 23" }, await Run(
            string.Join("\r\n",
                "Private Type Framed",
                "    Head As Integer",
                "    Data(0 To 3) As Long",
                "    Flags(0 To 1) As Byte",
                "    Tail(0 To 1) As Byte",
                "End Type",
                "Private Declare PtrSafe Sub CopyMemory Lib \"kernel32\" Alias \"RtlMoveMemory\" (destination As Any, source As Any, ByVal length As LongPtr)"),
            "Dim r As Framed, b(23) As Byte, i As Long",
            "For i = 0 To 23: b(i) = i: Next",
            "CopyMemory r, b(0), 24",
            "Debug.Print r.Head & \" \" & r.Data(0) & \" \" & r.Data(3) & \" \" & r.Flags(0) & \" \" & r.Flags(1) & \" \" & r.Tail(0) & \" \" & r.Tail(1)"));

    // two places in one record given to one call are in the same memory, whichever names them: two fields, the record and a field of it, a field of a record
    // inside it and a field of its own. RtlMoveMemory copies between them as memmove does, the places overlapping, and the record holds the copy, moved one
    // Long up or down.
    [TestMethod]
    [DataRow("r.P, r.A", "1 1 2 3")]
    [DataRow("r.A, r.P", "2 3 4 4")]
    [DataRow("r.P, r", "1 1 2 3")]
    [DataRow("r, r.P", "2 3 4 4")]
    [DataRow("r.P.X, r.A", "1 1 2 3")]
    [DataRow("r.A, r.P.X", "2 3 4 4")]
    public async Task TwoPlacesInOneRecord_PassedAsAny_AreInTheSameMemory(string arguments, string moved)
        => CollectionAssert.AreEqual(new[] { moved }, await Run(
            string.Join("\r\n",
                "Private Type Pair",
                "    X As Long",
                "    Y As Long",
                "End Type",
                "Private Type Quad",
                "    A As Long",
                "    P As Pair",
                "    D As Long",
                "End Type",
                "Private Declare PtrSafe Sub CopyMemory Lib \"kernel32\" Alias \"RtlMoveMemory\" (destination As Any, source As Any, ByVal length As LongPtr)"),
            "Dim r As Quad",
            "r.A = 1: r.P.X = 2: r.P.Y = 3: r.D = 4",
            $"CopyMemory {arguments}, 12",
            "Debug.Print r.A & \" \" & r.P.X & \" \" & r.P.Y & \" \" & r.D"));

    // a field of an element of an array of records is in the array's data, as the element is: RtlMoveMemory copies between it and another element as memmove
    // does, and the array holds the copy.
    [TestMethod]
    [DataRow("a(1), a(0)", "1 2 1 2 5 6")]
    [DataRow("a(1).X, a(0)", "1 2 1 2 5 6")]
    [DataRow("a(0), a(1).X", "3 4 3 4 5 6")]
    public async Task AFieldOfAnElementOfAnArrayOfRecords_PassedAsAny_IsInTheArraysData(string arguments, string moved)
        => CollectionAssert.AreEqual(new[] { moved }, await Run(
            string.Join("\r\n",
                "Private Type Pair",
                "    X As Long",
                "    Y As Long",
                "End Type",
                "Private Declare PtrSafe Sub CopyMemory Lib \"kernel32\" Alias \"RtlMoveMemory\" (destination As Any, source As Any, ByVal length As LongPtr)"),
            "Dim a(2) As Pair, i As Long, s As String",
            "For i = 0 To 2: a(i).X = 2 * i + 1: a(i).Y = 2 * i + 2: Next",
            $"CopyMemory {arguments}, 8",
            "For i = 0 To 2: s = s & \" \" & a(i).X & \" \" & a(i).Y: Next",
            "Debug.Print Mid$(s, 2)"));

    // a place in a record that is inside a variable, given alone, is where it is in the variable: what RtlMoveMemory writes or reads past it is what comes
    // after it there. A field of a record inside a record, of a record inside an element of an array, of an element; an element of a fixed-size array field
    // of a record, and of one inside an element; a field of an element of a record's own array of records; named in full, or from a With block of the
    // record that holds it, nested in a With block of the record outside it or not, one whose variable is let another record inside the block too: the
    // block keeps the place where it is. Each row prints r, a, b, c, h and s.
    [TestMethod]
    [DataRow("", "r.P.Y, s(0)", "1 2 70 80 | 1 2 3 4 5 6 7 8 | 1 2 3 4 | 1 2 3 4 5 6 7 8 | 1 2 3 4 5 6 | 70 80")]
    [DataRow("", "s(0), r.P.Y", "1 2 3 4 | 1 2 3 4 5 6 7 8 | 1 2 3 4 | 1 2 3 4 5 6 7 8 | 1 2 3 4 5 6 | 3 4")]
    [DataRow("", "a(0).P.Y, s(0)", "1 2 3 4 | 1 2 70 80 5 6 7 8 | 1 2 3 4 | 1 2 3 4 5 6 7 8 | 1 2 3 4 5 6 | 70 80")]
    [DataRow("", "a(0).D, s(0)", "1 2 3 4 | 1 2 3 70 80 6 7 8 | 1 2 3 4 | 1 2 3 4 5 6 7 8 | 1 2 3 4 5 6 | 70 80")]
    [DataRow("", "b.Data(1), s(0)", "1 2 3 4 | 1 2 3 4 5 6 7 8 | 1 2 70 80 | 1 2 3 4 5 6 7 8 | 1 2 3 4 5 6 | 70 80")]
    [DataRow("", "s(0), b.Data(1)", "1 2 3 4 | 1 2 3 4 5 6 7 8 | 1 2 3 4 | 1 2 3 4 5 6 7 8 | 1 2 3 4 5 6 | 3 4")]
    [DataRow("", "c(0).Data(1), s(0)", "1 2 3 4 | 1 2 3 4 5 6 7 8 | 1 2 3 4 | 1 2 70 80 5 6 7 8 | 1 2 3 4 5 6 | 70 80")]
    [DataRow("", "h.Items(1).Y, s(0)", "1 2 3 4 | 1 2 3 4 5 6 7 8 | 1 2 3 4 | 1 2 3 4 5 6 7 8 | 1 2 3 4 70 80 | 70 80")]
    [DataRow("r.P", ".Y, s(0)", "1 2 70 80 | 1 2 3 4 5 6 7 8 | 1 2 3 4 | 1 2 3 4 5 6 7 8 | 1 2 3 4 5 6 | 70 80")]
    [DataRow("a(0).P", ".Y, s(0)", "1 2 3 4 | 1 2 70 80 5 6 7 8 | 1 2 3 4 | 1 2 3 4 5 6 7 8 | 1 2 3 4 5 6 | 70 80")]
    [DataRow("b", ".Data(1), s(0)", "1 2 3 4 | 1 2 3 4 5 6 7 8 | 1 2 70 80 | 1 2 3 4 5 6 7 8 | 1 2 3 4 5 6 | 70 80")]
    [DataRow("c(0)", ".Data(1), s(0)", "1 2 3 4 | 1 2 3 4 5 6 7 8 | 1 2 3 4 | 1 2 70 80 5 6 7 8 | 1 2 3 4 5 6 | 70 80")]
    [DataRow("h.Items(1)", ".Y, s(0)", "1 2 3 4 | 1 2 3 4 5 6 7 8 | 1 2 3 4 | 1 2 3 4 5 6 7 8 | 1 2 3 4 70 80 | 70 80")]
    [DataRow("r.P: r = a(1)", ".Y, s(0)", "5 6 70 80 | 1 2 3 4 5 6 7 8 | 1 2 3 4 | 1 2 3 4 5 6 7 8 | 1 2 3 4 5 6 | 70 80")]
    [DataRow("a(0).P: a(0) = a(1)", ".Y, s(0)", "1 2 3 4 | 5 6 70 80 5 6 7 8 | 1 2 3 4 | 1 2 3 4 5 6 7 8 | 1 2 3 4 5 6 | 70 80")]
    [DataRow("c(0): c(0) = c(1)", ".Data(1), s(0)", "1 2 3 4 | 1 2 3 4 5 6 7 8 | 1 2 3 4 | 5 6 70 80 5 6 7 8 | 1 2 3 4 5 6 | 70 80")]
    [DataRow("h.Items(1): h.Items(1) = h.Items(0)", ".Y, s(0)", "1 2 3 4 | 1 2 3 4 5 6 7 8 | 1 2 3 4 | 1 2 3 4 5 6 7 8 | 1 2 3 2 70 80 | 70 80")]
    [DataRow("r > .P", ".Y, s(0)", "1 2 70 80 | 1 2 3 4 5 6 7 8 | 1 2 3 4 | 1 2 3 4 5 6 7 8 | 1 2 3 4 5 6 | 70 80")]
    [DataRow("a(0) > .P", ".Y, s(0)", "1 2 3 4 | 1 2 70 80 5 6 7 8 | 1 2 3 4 | 1 2 3 4 5 6 7 8 | 1 2 3 4 5 6 | 70 80")]
    [DataRow("h > .Items(1)", ".Y, s(0)", "1 2 3 4 | 1 2 3 4 5 6 7 8 | 1 2 3 4 | 1 2 3 4 5 6 7 8 | 1 2 3 4 70 80 | 70 80")]
    public async Task APlaceInARecordInsideAVariable_PassedAsAnyAlone_IsWhereItIsInTheVariable(string blocks, string arguments, string after)
        => CollectionAssert.AreEqual(new[] { after }, await Run(
            string.Join("\r\n",
                "Private Type Pair",
                "    X As Long",
                "    Y As Long",
                "End Type",
                "Private Type Quad",
                "    A As Long",
                "    P As Pair",
                "    D As Long",
                "End Type",
                "Private Type Buf",
                "    N As Long",
                "    Data(1) As Long",
                "    Tail As Long",
                "End Type",
                "Private Type Hold",
                "    N As Long",
                "    Items(1) As Pair",
                "    Tail As Long",
                "End Type",
                "Private Declare PtrSafe Sub CopyMemory Lib \"kernel32\" Alias \"RtlMoveMemory\" (destination As Any, source As Any, ByVal length As LongPtr)"),
            [
                "Dim r As Quad, a(1) As Quad, b As Buf, c(1) As Buf, h As Hold, s(1) As Long, i As Long, t As String",
                "r.A = 1: r.P.X = 2: r.P.Y = 3: r.D = 4",
                "For i = 0 To 1: a(i).A = 4 * i + 1: a(i).P.X = 4 * i + 2: a(i).P.Y = 4 * i + 3: a(i).D = 4 * i + 4: Next",
                "b.N = 1: b.Data(0) = 2: b.Data(1) = 3: b.Tail = 4",
                "For i = 0 To 1: c(i).N = 4 * i + 1: c(i).Data(0) = 4 * i + 2: c(i).Data(1) = 4 * i + 3: c(i).Tail = 4 * i + 4: Next",
                "h.N = 1: h.Items(0).X = 2: h.Items(0).Y = 3: h.Items(1).X = 4: h.Items(1).Y = 5: h.Tail = 6",
                "s(0) = 70: s(1) = 80",
                .. InBlocks(blocks, $"CopyMemory {arguments}, 8"),
                "t = r.A & \" \" & r.P.X & \" \" & r.P.Y & \" \" & r.D & \" |\"",
                "For i = 0 To 1: t = t & \" \" & a(i).A & \" \" & a(i).P.X & \" \" & a(i).P.Y & \" \" & a(i).D: Next",
                "t = t & \" | \" & b.N & \" \" & b.Data(0) & \" \" & b.Data(1) & \" \" & b.Tail & \" |\"",
                "For i = 0 To 1: t = t & \" \" & c(i).N & \" \" & c(i).Data(0) & \" \" & c(i).Data(1) & \" \" & c(i).Tail: Next",
                "t = t & \" | \" & h.N & \" \" & h.Items(0).X & \" \" & h.Items(0).Y & \" \" & h.Items(1).X & \" \" & h.Items(1).Y & \" \" & h.Tail",
                "Debug.Print t & \" | \" & s(0) & \" \" & s(1)",
            ]));

    // the elements of a record's resizable array field are a block of their own, apart from the record: a field of one, given alone, is where it is among
    // them, and what RtlMoveMemory writes or reads past it is the next element's. Named in full, or from a With block of the record or of the element, nested
    // or not. Each row prints d and s.
    [TestMethod]
    [DataRow("", "d.Items(0).Y, s(0)", "1 2 70 80 5 6 | 70 80")]
    [DataRow("", "s(0), d.Items(0).Y", "1 2 3 4 5 6 | 3 4")]
    [DataRow("d", ".Items(0).Y, s(0)", "1 2 70 80 5 6 | 70 80")]
    [DataRow("d.Items(0)", ".Y, s(0)", "1 2 70 80 5 6 | 70 80")]
    [DataRow("d > .Items(0)", ".Y, s(0)", "1 2 70 80 5 6 | 70 80")]
    [DataRow("d > .Items(0)", "s(0), .Y", "1 2 3 4 5 6 | 3 4")]
    public async Task AFieldOfAnElementOfAResizableArrayField_PassedAsAnyAlone_IsWhereItIsAmongTheElements(string blocks, string arguments, string after)
        => CollectionAssert.AreEqual(new[] { after }, await Run(
            string.Join("\r\n",
                "Private Type Pair",
                "    X As Long",
                "    Y As Long",
                "End Type",
                "Private Type Dyn",
                "    N As Long",
                "    Items() As Pair",
                "    Tail As Long",
                "End Type",
                "Private Declare PtrSafe Sub CopyMemory Lib \"kernel32\" Alias \"RtlMoveMemory\" (destination As Any, source As Any, ByVal length As LongPtr)"),
            [
                "Dim d As Dyn, s(1) As Long, t As String",
                "ReDim d.Items(1)",
                "d.N = 1: d.Items(0).X = 2: d.Items(0).Y = 3: d.Items(1).X = 4: d.Items(1).Y = 5: d.Tail = 6",
                "s(0) = 70: s(1) = 80",
                .. InBlocks(blocks, $"CopyMemory {arguments}, 8"),
                "t = d.N & \" \" & d.Items(0).X & \" \" & d.Items(0).Y & \" \" & d.Items(1).X & \" \" & d.Items(1).Y & \" \" & d.Tail",
                "Debug.Print t & \" | \" & s(0) & \" \" & s(1)",
            ]));

    // a With block of a field of an element of a resizable array locks the array: a ReDim Preserve of it raises 10 and leaves it where it was, so what
    // RtlMoveMemory writes from the block afterwards lands in the element, past the field into the next one (MS-VBA, observed in Excel). Prints the error,
    // the upper bound, a and s.
    [TestMethod]
    public async Task AFieldFromAWithBlockOfAnElement_AfterAReDimTheBlockRefused_IsWhereItWasInTheArray()
        => CollectionAssert.AreEqual(new[] { "10 1 | 1 2 70 80 | 5 6 7 8 | 70 80" }, await Run(
            string.Join("\r\n",
                "Private Type Pair",
                "    X As Long",
                "    Y As Long",
                "End Type",
                "Private Type Quad",
                "    A As Long",
                "    P As Pair",
                "    D As Long",
                "End Type",
                "Private Declare PtrSafe Sub CopyMemory Lib \"kernel32\" Alias \"RtlMoveMemory\" (destination As Any, source As Any, ByVal length As LongPtr)"),
            [
                "Dim a() As Quad, s(1) As Long, e As Long, i As Long, t As String",
                "ReDim a(1)",
                "For i = 0 To 1: a(i).A = 4 * i + 1: a(i).P.X = 4 * i + 2: a(i).P.Y = 4 * i + 3: a(i).D = 4 * i + 4: Next",
                "s(0) = 70: s(1) = 80",
                "On Error Resume Next",
                "With a(0).P",
                "ReDim Preserve a(3)",
                "e = Err.Number",
                "CopyMemory .Y, s(0), 8",
                "End With",
                "t = e & \" \" & UBound(a)",
                "For i = 0 To 1: t = t & \" | \" & a(i).A & \" \" & a(i).P.X & \" \" & a(i).P.Y & \" \" & a(i).D: Next",
                "Debug.Print t & \" | \" & s(0) & \" \" & s(1)",
            ]));

    // a statement in a With block of each of the blocks (" > " between them), the first outermost.
    private static string[] InBlocks(string blocks, string statement)
    {
        string[] opened = blocks.Length == 0 ? [] : blocks.Split(" > ");
        return [.. opened.Select(block => $"With {block}"), statement, .. opened.Select(_ => "End With")];
    }
}
