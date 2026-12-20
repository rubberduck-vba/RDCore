using NSubstitute;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.Memory;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Shared;
using System.Runtime.InteropServices;

namespace RDCore.Tests.Cli;

/// <summary>
/// In address mode, what was made before the session entered it (the variables of its modules, the <c>Static</c> locals of its standard modules' procedures,
/// with their arrays) is where native code can read and write it too: <c>VarPtr</c> and <c>StrPtr</c> of it are the process's addresses, never the session's
/// own. A test plays native code between <see cref="SessionStorage.SyncBeforeNative"/> and <see cref="SessionStorage.SyncAfterNative"/>, as a
/// <c>Declare</c> call does.
/// </summary>
[TestClass]
public sealed class AddressModeStaticAndArrayTests
{
    private static readonly string Holders = Program(
        "Public Type Pair", "    n As Long", "    m As Long", "End Type",
        "Public a(0 To 3) As Long",
        "Public sa(0 To 1) As String",
        "Public ra(0 To 1) As Pair",
        "Public o As C",
        "Public Sub Init()", "    a(2) = 1234567", "    sa(1) = \"element\"", "    ra(1).m = 77", "End Sub",
        "Public Function AddrA() As LongLong", "    AddrA = VarPtr(a(2))", "End Function",
        "Public Function GetA() As Long", "    GetA = a(2)", "End Function",
        "Public Function AddrSa() As LongLong", "    AddrSa = VarPtr(sa(1))", "End Function",
        "Public Function StrSa() As LongLong", "    StrSa = StrPtr(sa(1))", "End Function",
        "Public Function GetSa() As String", "    GetSa = sa(1)", "End Function",
        "Public Function AddrRa() As LongLong", "    AddrRa = VarPtr(ra(1))", "End Function",
        "Public Function GetRa() As Long", "    GetRa = ra(1).m", "End Function",
        "Private Function N(ByVal op As Long) As LongLong",
        "    Static v As Long", "    If op = 0 Then v = 4321", "    If op = 1 Then N = VarPtr(v)", "    If op = 2 Then N = v", "End Function",
        "Public Sub SetN()", "    N 0", "End Sub",
        "Public Function AddrN() As LongLong", "    AddrN = N(1)", "End Function",
        "Public Function GetN() As Long", "    GetN = CLng(N(2))", "End Function",
        "Private Function B(ByVal op As Long) As LongLong",
        "    Static e(0 To 3) As Long", "    If op = 0 Then e(1) = 555", "    If op = 1 Then B = VarPtr(e(1))", "    If op = 2 Then B = e(1)", "End Function",
        "Public Sub SetB()", "    B 0", "End Sub",
        "Public Function AddrB() As LongLong", "    AddrB = B(1)", "End Function",
        "Public Function GetB() As Long", "    GetB = CLng(B(2))", "End Function",
        "Private Function S(ByVal op As Long) As String",
        "    Static t As String", "    If op = 0 Then t = \"static text\"", "    If op = 1 Then S = CStr(VarPtr(t))", "    If op = 2 Then S = CStr(StrPtr(t))",
        "    If op = 3 Then S = t", "End Function",
        "Public Sub SetS()", "    S 0", "End Sub",
        "Public Function AddrS() As LongLong", "    AddrS = CLngLng(S(1))", "End Function",
        "Public Function StrS() As LongLong", "    StrS = CLngLng(S(2))", "End Function",
        "Public Function GetS() As String", "    GetS = S(3)", "End Function",
        "Public Sub SetX()", "    Set o = New C", "    o.Bump", "End Sub",
        "Public Function AddrX() As LongLong", "    AddrX = o.AddrX()", "End Function",
        "Public Function GetX() As Long", "    GetX = o.GetX()", "End Function",
        "Public Function AddrC() As LongLong", "    AddrC = o.Kept(1)", "End Function",
        "Public Function GetC() As Long", "    GetC = CLng(o.Kept(2))", "End Function",
        "Public Function Compute() As String",
        "    Init", "    SetN", "    SetB", "    SetS", "    SetX",
        "    Compute = GetA() & \"|\" & GetSa() & \"|\" & GetRa() & \"|\" & GetN() & \"|\" & GetB() & \"|\" & GetS() & \"|\" & GetX() & \"|\" & GetC()",
        "End Function");

    // a class whose field and Static local are made with its object, in the run.
    private static readonly string Class = ModuleWorkspace.ClassModule("C",
        "Option Explicit",
        "Private x As Long",
        "Public Sub Bump()", "    x = 888", "    Kept 0", "End Sub",
        "Public Function AddrX() As LongLong", "    AddrX = VarPtr(x)", "End Function",
        "Public Function GetX() As Long", "    GetX = x", "End Function",
        "Public Function Kept(ByVal op As Long) As LongLong",
        "    Static w As Long", "    If op = 0 Then w = 999", "    If op = 1 Then Kept = VarPtr(w)", "    If op = 2 Then Kept = w", "End Function");

    private static string Program(params string[] body) => "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\n" + string.Join("\r\n", body) + "\r\n";

    private static VBTypeMemberSymbol Entry(EnvironmentSessionProvider provider, string name)
    {
        Assert.IsTrue(provider.Session.Symbols.TryResolveValue("Program", GlobalSymbols.UnresolvedSymbol, out var module));
        Assert.IsTrue(provider.Session.Symbols.TryResolveValue(name, module!, out var entry));
        return (VBTypeMemberSymbol)entry!;
    }

    // runs each entry in turn in one session, in address mode or not, and gives what each returned, the session's storage between two: the entries before
    // run first, in the same session, before it enters address mode (a program run before, whose values the session keeps).
    private static async Task RunAsync(bool addressMode, Action<Func<string, VBTypedValue>, SessionStorage> run, params string[] before)
        => await ModuleWorkspace.InspectAsync([("C", Class)], Holders, (provider, _, _) =>
        {
            var pipeline = RuntimeExecutionPipeline.Create(provider.Session, provider.Image, Substitute.For<IErrorDetailsRecorder>());
            VBTypedValue Run(string name)
            {
                var outcome = pipeline.RunProgram(Entry(provider, name), provider.Session.Symbols.Resolver, []);
                Assert.IsTrue(outcome.IsSuccess, $"{name}: {outcome.ErrorInfo?.Description}");
                return outcome.Result!;
            }

            foreach (var entry in before)
            {
                _ = Run(entry);
            }

            if (addressMode)
            {
                ((SessionSymbols)provider.Session.Symbols).EnterAddressMode();
            }

            run(Run, (SessionStorage)provider.Session.Storage);
            return Task.CompletedTask;
        });

    private static readonly string[] Setters = ["Init", "SetN", "SetB", "SetS", "SetX"];

    private static long Long(VBTypedValue value) => ((VBRuntimeValue<long>)value.RuntimeValue).Value;

    private static int Int(VBTypedValue value) => ((VBRuntimeValue<int>)value.RuntimeValue).Value;

    private static string Text(VBTypedValue value) => ((VBRuntimeValue<string>)value.RuntimeValue).Value;

    // an address the program was given is the process's: one of the session's native memory, or no address of the session's at all (pinned bytes). The
    // session's own would be a wild pointer, which a raw read must never be tried at.
    private static long ProcessAddress(SessionStorage storage, long given)
    {
        var at = new MemoryAddress(given);
        Assert.IsTrue(
            storage.TryGetProcessAddress(at, out var pointer) ? pointer == given : !storage.TryRead(at, out _), $"{given:X} is the session's own address");
        return given;
    }

    private static long Read(long address)
    {
        var bytes = new byte[8];
        Assert.IsTrue(ProcessAddressSpace.Instance.TryReadRange(new MemoryAddress(address), bytes));
        return BitConverter.ToInt64(bytes);
    }

    private static void Write(long address, int value)
        => Assert.IsTrue(ProcessAddressSpace.Instance.TryWriteRange(new MemoryAddress(address), BitConverter.GetBytes(value)));

    // VarPtr of a fixed-width holder: native code reads what the program holds there, and the program sees what native code writes there.
    [TestMethod]
    [DataRow("A", 1234567, false, DisplayName = "an element of a module array of Long")]
    [DataRow("N", 4321, false, DisplayName = "a Static Long local")]
    [DataRow("B", 555, false, DisplayName = "an element of a Static array of Long")]
    [DataRow("X", 888, false, DisplayName = "a field of an object")]
    [DataRow("C", 999, false, DisplayName = "a Static Long local of a member of a class")]
    [DataRow("A", 1234567, true, DisplayName = "an element of a module array of Long, given an address before address mode")]
    [DataRow("N", 4321, true, DisplayName = "a Static Long local, given an address before address mode")]
    [DataRow("B", 555, true, DisplayName = "an element of a Static array of Long, given an address before address mode")]
    [DataRow("X", 888, true, DisplayName = "a field of an object, given an address before address mode")]
    [DataRow("C", 999, true, DisplayName = "a Static Long local of a member of a class, given an address before address mode")]
    public async Task VarPtrOfAFixedWidthHolder_IsItsBytesInTheProcess_ThroughASyncPair(string holder, int value, bool before)
        => await RunAsync(addressMode: true, (run, storage) =>
        {
            if (!before)
            {
                Array.ForEach(Setters, entry => run(entry));
            }

            var at = ProcessAddress(storage, Long(run("Addr" + holder)));

            storage.SyncBeforeNative();
            Assert.AreEqual(value, (int)Read(at), "native code reads the program's value");
            Write(at, -9);
            storage.SyncAfterNative();

            Assert.AreEqual(-9, Int(run("Get" + holder)), "the program sees native code's write");
        }, before ? [.. Setters, "Addr" + holder] : []);

    // VarPtr of a record element of a module array: its second field is 4 bytes in.
    [TestMethod]
    [DataRow(false, DisplayName = "made in address mode")]
    [DataRow(true, DisplayName = "given an address before address mode")]
    public async Task VarPtrOfARecordElementOfAModuleArray_IsItsBytesInTheProcess(bool before)
        => await RunAsync(addressMode: true, (run, storage) =>
        {
            if (!before)
            {
                run("Init");
            }

            var at = ProcessAddress(storage, Long(run("AddrRa")));

            storage.SyncBeforeNative();
            Assert.AreEqual(77, (int)Read(at + 4));
            Write(at + 4, 31);
            storage.SyncAfterNative();

            Assert.AreEqual(31, Int(run("GetRa")));
        }, before ? ["Init", "AddrRa"] : []);

    // VarPtr of a String holder is the slot of its BSTR's pointer; StrPtr is that BSTR.
    [TestMethod]
    [DataRow("Sa", "element", false, DisplayName = "an element of a module array of String")]
    [DataRow("S", "static text", false, DisplayName = "a Static String local")]
    [DataRow("Sa", "element", true, DisplayName = "an element of a module array of String, given its addresses before address mode")]
    [DataRow("S", "static text", true, DisplayName = "a Static String local, given its addresses before address mode")]
    public async Task VarPtrOfAStringHolder_IsTheSlotOfItsBstr_StrPtrTheBstr(string holder, string value, bool before)
        => await RunAsync(addressMode: true, (run, storage) =>
        {
            if (!before)
            {
                Array.ForEach(Setters, entry => run(entry));
            }

            var slot = ProcessAddress(storage, Long(run("Addr" + holder)));
            var bstr = Long(run("Str" + holder));

            storage.SyncBeforeNative();
            Assert.AreEqual(bstr, Read(slot), "the slot holds the BSTR's pointer");
            Assert.AreEqual(value, Marshal.PtrToStringBSTR((nint)bstr));
            var replaced = Marshal.StringToBSTR("from native");
            Assert.IsTrue(ProcessAddressSpace.Instance.TryWriteRange(new MemoryAddress(slot), BitConverter.GetBytes((long)replaced)));
            storage.SyncAfterNative();

            Assert.AreEqual("from native", Text(run("Get" + holder)));
        }, before ? [.. Setters, "Addr" + holder, "Str" + holder] : []);

    // the same program computes the same, in address mode or not.
    [TestMethod]
    [DataRow(true, DisplayName = "in address mode")]
    [DataRow(false, DisplayName = "not in address mode")]
    public async Task TheProgram_ComputesTheSame_InAddressModeOrNot(bool addressMode)
        => await RunAsync(addressMode, (run, storage) =>
        {
            Assert.AreEqual("1234567|element|77|4321|555|static text|888|999", Text(run("Compute")));
            Assert.AreEqual(addressMode, storage.Native is not null);
        });
}
