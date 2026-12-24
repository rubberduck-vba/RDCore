using RDCore.Runtime.Execution.External.Native;
using RDCore.Runtime.Semantics;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;

namespace RDCore.Tests.Cli;

/// <summary>
/// In address mode, a program whose native code follows the slot of a dynamic array finds the array's descriptor and its elements, whichever engine runs
/// it, across a <c>ReDim</c>, an <c>Erase</c>, the end of a procedure and an error that leaves one. A program is given such a slot's address as that of a
/// record whose first field is the array.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.2.3.5 External Procedure Declaration")]
public sealed class AddressModeDynamicArrayTests
{
    private static readonly string[] Declarations =
    [
        "Private Type TDyn", "    A() As Long", "End Type",
        "Private Type TNames", "    A() As String", "End Type",
        "Private gp As LongPtr",
    ];

    // DataOf follows a slot as native code does: the descriptor's address, then the address of the elements at 16 in it; 0 for an array of no dimensions.
    // NotNull raises an error rather than let native code be given the address 0, which would end the test host instead of failing the test.
    private static readonly string[] Follow =
    [
        "Private Function DataOf(ByVal slot As LongPtr) As LongPtr",
        "    Dim d As LongPtr, q As LongPtr", "    Peek d, slot, 8", "    If d <> 0 Then Peek q, d + 16, 8", "    DataOf = q",
        "End Function",
        "Private Function NotNull(ByVal address As LongPtr) As LongPtr",
        "    If address = 0 Then Err.Raise 91",
        "    NotNull = address",
        "End Function",
    ];

    // the lines' own declarations come first in them.
    private static string Program(params string[] lines) => AddressModeCompiledTests.Program([.. Declarations, .. lines, .. Follow]);

    [TestMethod]
    public async Task ARecordsArray_IsWhereVarPtrOfItsFirstElementSays_AndIsReadAndWrittenThere()
        => await AddressModeCompiledTests.CheckAsync(Program(
            "Public Function Reads() As String",
            "    Dim r As TDyn, q As LongPtr, y As Long",
            "    ReDim r.A(2 To 5)", "    r.A(5) = 44",
            "    q = DataOf(VarPtr(r))", "    Peek y, NotNull(q) + 12, 4",
            "    Reads = CStr(q = VarPtr(r.A(LBound(r.A)))) & \"|\" & CStr(y)",
            "End Function",
            "Public Function Writes() As String",
            "    Dim r As TDyn, q As LongPtr, y As Long, i As Long, total As Long",
            "    ReDim r.A(2 To 5)",
            "    q = DataOf(VarPtr(r))",
            "    For i = 1 To 3", "        y = i * 10", "        Poke NotNull(q) + 4, y, 4", "        total = total + r.A(3)", "    Next",
            "    Writes = CStr(total)",
            "End Function",
            "Public Function Names() As String",
            "    Dim r As TNames, q As LongPtr, b As LongPtr, c As Integer",
            "    ReDim r.A(0 To 1)", "    r.A(1) = \"bravo\"",
            "    q = DataOf(VarPtr(r))", "    Peek b, NotNull(q) + 8, 8", "    c = 88", "    Poke NotNull(b), c, 2",
            "    Names = CStr(b = StrPtr(r.A(1))) & \"|\" & r.A(1)",
            "End Function"),
            [("Reads", "True|44"), ("Writes", "60"), ("Names", "True|Xravo")], ["DataOf"]);

    [TestMethod]
    public async Task AReDimAndAnErase_AreWhatTheNextCallFinds()
        => await AddressModeCompiledTests.CheckAsync(Program(
            "Public Function Resized() As String",
            "    Dim r As TDyn, p As LongPtr, y As Long, i As Long, total As Long",
            "    p = VarPtr(r)",
            "    For i = 1 To 3", "        ReDim r.A(0 To i)", "        r.A(i) = i * 10",
            "        Peek y, NotNull(DataOf(p)) + 4 * i, 4", "        total = total + y", "    Next",
            "    Resized = CStr(total)",
            "End Function",
            "Public Function Erased() As String",
            "    Dim r As TDyn, p As LongPtr, before As LongPtr",
            "    ReDim r.A(0 To 3)", "    p = VarPtr(r)", "    before = DataOf(p)", "    Erase r.A",
            "    Erased = CStr(before <> 0) & \"|\" & CStr(DataOf(p) = 0)",
            "End Function"),
            [("Resized", "60"), ("Erased", "True|True")], ["DataOf"]);

    // what a procedure's record held is no longer written once the procedure is left, by its end or by an error: the next calls find the caller's, and no
    // block has an image once the program is over.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ALeftProceduresArray_HasNoImage(VBExecutionEngine engine)
        => await AddressModeCompiledTests.RunAsync(Program(
            "Private Sub Leaves(ByVal fails As Boolean)",
            "    Dim r As TDyn", "    ReDim r.A(0 To 3)", "    gp = DataOf(VarPtr(r))", "    If fails Then Err.Raise 5",
            "End Sub",
            "Private Function Caught() As Long",
            "    On Error GoTo Failed", "    Leaves True", "    Exit Function",
            "Failed:", "    Caught = Err.Number",
            "End Function",
            "Public Function Run() As String",
            "    Dim r As TDyn, y As Long, i As Long, total As Long, caughtErrors As Long",
            "    ReDim r.A(0 To 3)",
            "    For i = 1 To 3",
            "        r.A(2) = i", "        Leaves False", "        caughtErrors = caughtErrors + Caught()",
            "        Peek y, NotNull(DataOf(VarPtr(r))) + 8, 4", "        total = total * 10 + y",
            "    Next",
            "    Run = CStr(total) & \"|\" & CStr(caughtErrors)",
            "End Function"), engine, ran =>
        {
            ran.EnterAddressMode();

            Assert.AreEqual("123|15", ran.Call("Run"));
            Assert.AreEqual(0, ran.Storage.ImagedBlocks);
        });

    // the slot of an array variable, which compiled code holds the array of: what the program ReDims and assigns is what native code finds, and what native
    // code writes is what the program reads. The test is the native code, since VarPtr refuses an array.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AModulesArrayVariable_IsTheOneNativeCodeReadsAndWrites(VBExecutionEngine engine)
        => await AddressModeCompiledTests.RunAsync(Program(
            "Private m() As Long",
            "Public Function Fill() As String", "    ReDim m(1 To 4)", "    m(3) = 33", "    Fill = CStr(UBound(m))", "End Function",
            "Public Function Third() As String", "    Third = CStr(m(3))", "End Function",
            "Public Function Drop() As String", "    Erase m", "    Drop = \"dropped\"", "End Function"), engine, ran =>
        {
            ran.EnterAddressMode();
            Assert.IsTrue(ran.Storage.TryGetProcessAddress(ran.AddressOf("m"), out var slot));
            ran.Storage.SyncBeforeNative();
            var never = Read(slot);
            ran.Storage.SyncAfterNative();

            for (var pass = 0; pass < 2; pass++)
            {
                Assert.AreEqual("4", ran.Call("Fill"));
                ran.Storage.SyncBeforeNative();
                var data = Read(Read(slot) + 16);
                var third = Read(data + 8) & 0xFFFFFFFF;
                Assert.IsTrue(ProcessAddressSpace.Instance.TryWriteRange(new MemoryAddress(data + 8), BitConverter.GetBytes(77 + pass)));
                ran.Storage.SyncAfterNative();

                Assert.AreEqual(33L, third);
                Assert.AreEqual($"{77 + pass}", ran.Call("Third"));
            }

            Assert.AreEqual("dropped", ran.Call("Drop"));
            ran.Storage.SyncBeforeNative();

            Assert.AreEqual((0L, 0L), (never, Read(slot)));
            if (engine is VBExecutionEngine.Compiled)
            {
                Assert.IsNotNull(ran.Compiled("Third")?.Body, "Third is compiled");
            }
        });

    // a count native code writes in the descriptor is the array's for all the program does with it, and so is the count it had, put back by a second call.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ACountNativeCodeWrites_IsWhatTheProgramFinds_AndCanBePutBack(VBExecutionEngine engine)
        => await AddressModeCompiledTests.RunAsync(Program(
            "Private m() As Long",
            "Public Function Fill() As String",
            "    Dim i As Long", "    ReDim m(1 To 5)", "    For i = 1 To 5", "        m(i) = i * 10", "    Next", "    Fill = CStr(UBound(m))",
            "End Function",
            "Public Function Look() As String",
            "    Dim v As Variant, total As Long", "    For Each v In m", "        total = total + v", "    Next",
            "    Look = CStr(UBound(m)) & \"|\" & CStr(total)",
            "End Function"), engine, ran =>
        {
            ran.EnterAddressMode();
            Assert.IsTrue(ran.Storage.TryGetProcessAddress(ran.AddressOf("m"), out var slot));
            Assert.AreEqual("5", ran.Call("Fill"));

            foreach (var (count, expected) in new[] { (3, "3|60"), (5, "5|150") })
            {
                ran.Storage.SyncBeforeNative();
                Assert.IsTrue(ProcessAddressSpace.Instance.TryWriteRange(new MemoryAddress(Read(slot) + 24), BitConverter.GetBytes(count)));
                ran.Storage.SyncAfterNative();

                Assert.AreEqual(expected, ran.Call("Look"));
            }

            if (engine is VBExecutionEngine.Compiled)
            {
                Assert.IsNotNull(ran.Compiled("Look")?.Body, "Look is compiled");
            }
        });

    // the gate: a dynamic array is imaged when its elements are. One of Variants or objects keeps the program in the external host.
    [TestMethod]
    [DataRow("Long", null)]
    [DataRow("String", null)]
    [DataRow("Inner", null)]
    [DataRow("Variant", "VarPtr")]
    [DataRow("Object", "VarPtr")]
    public async Task ARecordWithADynamicArray_IsImagedWhenItsElementsAre(string itemType, string? unimaged)
        => await ModuleWorkspace.InspectAsync([], Program(
            "Private Type Inner", "    N As Long", "    S As String", "End Type",
            "Private Type Outer", $"    A() As {itemType}", "End Type",
            "Public Function Probe() As LongPtr", "    Dim r As Outer", "    Probe = VarPtr(r)", "End Function"), (provider, _, _) =>
        {
            Assert.IsNotNull(SessionTrustedLibraries.FirstSiteIn(provider.Session, provider.Image), "the program gives an address");
            Assert.AreEqual(unimaged, SessionTrustedLibraries.FirstUnimagedSiteIn(provider.Session, provider.Image));
            return Task.CompletedTask;
        });

    private static long Read(long address)
    {
        var bytes = new byte[8];
        Assert.IsTrue(ProcessAddressSpace.Instance.TryReadRange(new MemoryAddress(address), bytes));
        return BitConverter.ToInt64(bytes);
    }
}
