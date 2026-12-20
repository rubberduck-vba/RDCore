using NSubstitute;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.External.Native;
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
/// In address mode, a <c>String</c> is in a real <c>BSTR</c> (<c>StrPtr</c>), and <c>VarPtr</c> of it is the slot that holds the <c>BSTR</c>'s pointer, in
/// native memory. Native code sees them as the program left them before it runs (<see cref="SessionStorage.SyncBeforeNative"/>), and the program sees what
/// native code wrote after it returns (<see cref="SessionStorage.SyncAfterNative"/>): a test plays native code between the two, as a <c>Declare</c> call
/// does. The behaviour is that observed in Excel (64-bit).
/// </summary>
[TestClass]
public sealed class AddressModeStringTests
{
    private static readonly string Strings = Program(
        "Public Type Pair", "    n As Long", "    v As String", "End Type",
        "Public s As String", "Public t As String", "Public u As String", "Public r As Pair",
        "Public Sub Init()", "    s = \"alpha\"", "    t = \"bravo-longer\"", "    u = \"untouched\"", "End Sub",
        "Public Sub SetS()", "    s = \"changed!\"", "End Sub",
        "Public Sub SetT()", "    t = \"zz\"", "End Sub",
        "Public Function AddrS() As LongLong", "    AddrS = VarPtr(s)", "End Function",
        "Public Function AddrT() As LongLong", "    AddrT = VarPtr(t)", "End Function",
        "Public Function StrS() As LongLong", "    StrS = StrPtr(s)", "End Function",
        "Public Function StrT() As LongLong", "    StrT = StrPtr(t)", "End Function",
        "Public Function GetS() As String", "    GetS = s", "End Function",
        "Public Function GetT() As String", "    GetT = t", "End Function",
        "Public Function GetU() As String", "    GetU = u", "End Function",
        "Public Function NullS() As String", "    NullS = CStr(StrPtr(s) = 0) & \"|\" & CStr(s = \"\") & \"|\" & CStr(Len(s))", "End Function",
        "Public Function AddrR() As LongLong", "    r.n = 7", "    r.v = \"field\"", "    AddrR = VarPtr(r)", "End Function",
        "Public Function StrR() As LongLong", "    StrR = StrPtr(r.v)", "End Function",
        "Public Function Both() As String",
        "    s = \"abc\"", "    Mid(s, 2, 1) = \"X\"", "    Both = s & \"|\" & CStr(StrPtr(s) <> 0) & \"|\" & CStr(VarPtr(s) <> 0) & \"|\" & s",
        "End Function");

    private static string Program(params string[] body) => "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\n" + string.Join("\r\n", body) + "\r\n";

    private static VBTypeMemberSymbol Entry(EnvironmentSessionProvider provider, string name)
    {
        Assert.IsTrue(provider.Session.Symbols.TryResolveValue("Program", GlobalSymbols.UnresolvedSymbol, out var module));
        Assert.IsTrue(provider.Session.Symbols.TryResolveValue(name, module!, out var entry));
        return (VBTypeMemberSymbol)entry!;
    }

    // runs each entry in turn in one session, in address mode or not, and gives what each returned, the session's storage between two.
    private static async Task RunAsync(string program, bool addressMode, Action<Func<string, VBTypedValue>, SessionStorage> run)
        => await ModuleWorkspace.InspectAsync([], program, (provider, _, _) =>
        {
            var pipeline = RuntimeExecutionPipeline.Create(provider.Session, provider.Image, Substitute.For<IErrorDetailsRecorder>());
            if (addressMode)
            {
                ((SessionSymbols)provider.Session.Symbols).EnterAddressMode();
            }

            run(name =>
            {
                var outcome = pipeline.RunProgram(Entry(provider, name), provider.Session.Symbols.Resolver, []);
                Assert.IsTrue(outcome.IsSuccess, $"{name}: {outcome.ErrorInfo?.Description}");
                return outcome.Result!;
            }, (SessionStorage)provider.Session.Storage);
            return Task.CompletedTask;
        });

    private static long Long(VBTypedValue value) => ((VBRuntimeValue<long>)value.RuntimeValue).Value;

    private static string Text(VBTypedValue value) => ((VBRuntimeValue<string>)value.RuntimeValue).Value;

    private static long Read(long address)
    {
        var bytes = new byte[8];
        Assert.IsTrue(ProcessAddressSpace.Instance.TryReadRange(new MemoryAddress(address), bytes));
        return BitConverter.ToInt64(bytes);
    }

    private static void Write(long address, long value)
        => Assert.IsTrue(ProcessAddressSpace.Instance.TryWriteRange(new MemoryAddress(address), BitConverter.GetBytes(value)));

    [TestMethod]
    public async Task StrPtr_IsARealBstr_ItsLengthAndCharactersAtTheAddress()
        => await RunAsync(Strings, addressMode: true, (run, _) =>
        {
            run("Init");
            var p = Long(run("StrS"));

            Assert.AreEqual(10L, Read(p - 4) & 0xFFFFFFFF, "the length prefix, in bytes");
            Assert.AreEqual("alpha", Marshal.PtrToStringBSTR((nint)p));
            Assert.AreEqual(0L, Read(p + 10) & 0xFFFF, "the null character");
        });

    // MS-VBA: every assignment makes a new BSTR, and frees the one the String was in.
    [TestMethod]
    public async Task StrPtr_IsAnotherBstrAfterAnAssignment_TheOldOneFreedOnce()
        => await RunAsync(Strings, addressMode: true, (run, storage) =>
        {
            run("Init");
            var before = Long(run("StrS"));
            Assert.AreEqual(before, Long(run("StrS")), "the same for as long as the String is held");
            var freed = storage.Native!.FreedStrings;

            run("SetS");
            var after = Long(run("StrS"));

            Assert.AreNotEqual(before, after);
            Assert.AreEqual("changed!", Marshal.PtrToStringBSTR((nint)after));
            Assert.AreEqual(freed + 1, storage.Native.FreedStrings);
        });

    [TestMethod]
    public async Task VarPtrOfAString_IsTheSlotHoldingItsBstrPointer()
        => await RunAsync(Strings, addressMode: true, (run, storage) =>
        {
            run("Init");
            var slot = Long(run("AddrS"));

            storage.SyncBeforeNative();

            Assert.AreEqual(Long(run("StrS")), Read(slot));
        });

    // what no address was given of has no image: one BSTR, s's, not u's or t's.
    [TestMethod]
    public async Task OnlyWhatAnAddressWasGivenOf_IsImaged()
        => await RunAsync(Strings, addressMode: true, (run, storage) =>
        {
            run("Init");
            _ = run("AddrS");

            storage.SyncBeforeNative();

            Assert.AreEqual(1, storage.Native!.OwnedStrings);
            Assert.AreEqual("untouched", Text(run("GetU")));
        });

    // a String assigned after its slot was written is written again before native code runs next.
    [TestMethod]
    public async Task AnAssignment_IsSeenByNativeCodeAtTheNextCall()
        => await RunAsync(Strings, addressMode: true, (run, storage) =>
        {
            run("Init");
            var slot = Long(run("AddrS"));
            storage.SyncBeforeNative();
            storage.SyncAfterNative();

            run("SetS");
            storage.SyncBeforeNative();

            Assert.AreEqual("changed!", Marshal.PtrToStringBSTR((nint)Read(slot)));
        });

    // CopyMemory swaps the pointers of two Strings: each holds the other's text and BSTR, and neither is freed.
    [TestMethod]
    public async Task TwoPointersSwapped_EachStringHoldsTheOthersBstr_NothingFreed()
        => await RunAsync(Strings, addressMode: true, (run, storage) =>
        {
            run("Init");
            var (a, b) = (Long(run("AddrS")), Long(run("AddrT")));
            storage.SyncBeforeNative();
            var (ps, pt) = (Read(a), Read(b));
            Write(a, pt);
            Write(b, ps);
            storage.SyncAfterNative();

            Assert.AreEqual("bravo-longer", Text(run("GetS")));
            Assert.AreEqual("alpha", Text(run("GetT")));
            Assert.AreEqual(pt, Long(run("StrS")));
            Assert.AreEqual(ps, Long(run("StrT")));
            Assert.AreEqual(0, storage.Native!.FreedStrings);
        });

    // the swap in three calls (a temporary): s's BSTR is in no slot after the second, so it is leaked, never freed, even when t takes it and is assigned.
    [TestMethod]
    public async Task ABstrWhosePointerLeftItsSlot_IsNeverFreed()
        => await RunAsync(Strings, addressMode: true, (run, storage) =>
        {
            run("Init");
            var (a, b) = (Long(run("AddrS")), Long(run("AddrT")));
            storage.SyncBeforeNative();
            var (ps, pt) = (Read(a), Read(b));
            storage.SyncAfterNative();

            storage.SyncBeforeNative();
            Write(a, pt);
            storage.SyncAfterNative();
            Assert.AreEqual("bravo-longer", Text(run("GetS")));

            storage.SyncBeforeNative();
            Write(b, ps);
            storage.SyncAfterNative();
            Assert.AreEqual("alpha", Text(run("GetT")));
            Assert.AreEqual(ps, Long(run("StrT")));

            // a BSTR is let go of when its holder's slot is next written: the next call.
            run("SetT");
            storage.SyncBeforeNative();
            Assert.AreEqual(0, storage.Native!.FreedStrings, "ps left s's slot");
            run("SetS");
            storage.SyncBeforeNative();
            Assert.AreEqual(1, storage.Native.FreedStrings, "pt is s's, which the assignment frees");
        });

    // a zero pointer is vbNullString.
    [TestMethod]
    public async Task AZeroPointer_IsVbNullString()
        => await RunAsync(Strings, addressMode: true, (run, storage) =>
        {
            run("Init");
            var slot = Long(run("AddrS"));
            storage.SyncBeforeNative();
            Write(slot, 0);
            storage.SyncAfterNative();

            Assert.AreEqual("True|True|0", Text(run("NullS")));
        });

    // native code reallocates the BSTR in the slot (SysReAllocString) and frees the old one: the String is the new text, at the new BSTR, and the
    // old one is not read or freed again.
    [TestMethod]
    public async Task ABstrNativeCodeReallocated_IsTheNewText_TheOldOneNotFreedAgain()
        => await RunAsync(Strings, addressMode: true, (run, storage) =>
        {
            run("Init");
            var slot = Long(run("AddrS"));
            storage.SyncBeforeNative();
            var old = Read(slot);
            var reallocated = Marshal.StringToBSTR("a longer text than alpha");
            Write(slot, reallocated);
            Marshal.FreeBSTR((nint)old);
            storage.SyncAfterNative();

            Assert.AreEqual("a longer text than alpha", Text(run("GetS")));
            Assert.AreEqual((long)reallocated, Long(run("StrS")), "M2: the slot's BSTR is the String's");
            Assert.AreEqual(0, storage.Native!.FreedStrings);
            Assert.AreEqual(0, storage.Native.OwnedStrings);
            Marshal.FreeBSTR(reallocated);
        });

    // native code changes a BSTR in place, keeping its pointer (SysReAllocString where the allocation has room): the String is as long as its prefix says
    // after each call, longer or shorter. The BSTR is native code's, with room for 100 characters, put in the slot first.
    [TestMethod]
    public async Task ABstrChangedInPlace_IsAsLongAsItsPrefixSays()
        => await RunAsync(Strings, addressMode: true, (run, storage) =>
        {
            static void Put(long characters, string text)
            {
                Write(characters - 4, text.Length * 2);
                Assert.IsTrue(ProcessAddressSpace.Instance.TryWriteRange(
                    new MemoryAddress(characters), System.Text.Encoding.Unicode.GetBytes(text + "\0")));
            }

            run("Init");
            var slot = Long(run("AddrS"));
            var owned = Marshal.StringToBSTR(new string('x', 100));
            storage.SyncBeforeNative();
            Put(owned, "hello");
            Write(slot, owned);
            storage.SyncAfterNative();
            Assert.AreEqual("hello", Text(run("GetS")));

            storage.SyncBeforeNative();
            Put(owned, "hello, grown in place");
            storage.SyncAfterNative();
            Assert.AreEqual("hello, grown in place", Text(run("GetS")), "longer");

            storage.SyncBeforeNative();
            Put(owned, "hell");
            storage.SyncAfterNative();
            Assert.AreEqual("hell", Text(run("GetS")), "shorter");
            Assert.AreEqual((long)owned, Long(run("StrS")));
            Marshal.FreeBSTR(owned);
        });

    private static void WritePrefix(long characters, int length)
        => Assert.IsTrue(ProcessAddressSpace.Instance.TryWriteRange(new MemoryAddress(characters - 4), BitConverter.GetBytes(length)));

    // native code corrupts or frees the BSTR a String still holds, so that its length prefix is not a String's length: the read is refused as an unreadable
    // BSTR is, before anything is allocated or read, and the String keeps what it was. The BSTR is the session's own, or native code's put in the slot.
    [TestMethod]
    [DataRow(0x7FFFFFF0, false)]
    [DataRow(0x7FFFFFFF, false)]
    [DataRow(0x7FFFFFFD, true)]
    [DataRow(-1, true)]
    [DataRow(int.MinValue, false)]
    public async Task AHeldBstrWithAWildPrefix_IsNotRead_TheStringKeepsItsText(int wild, bool native)
        => await RunAsync(Strings, addressMode: true, (run, storage) =>
        {
            run("Init");
            var slot = Long(run("AddrS"));
            storage.SyncBeforeNative();
            var characters = Read(slot);
            nint foreign = 0;
            if (native)
            {
                foreign = Marshal.StringToBSTR("alpha");
                Write(slot, foreign);
                storage.SyncAfterNative();
                characters = foreign;
            }

            Assert.AreEqual("alpha", Text(run("GetS")));
            storage.SyncBeforeNative();
            WritePrefix(characters, wild);
            storage.SyncAfterNative();
            Assert.AreEqual("alpha", Text(run("GetS")), "the String keeps its text");

            WritePrefix(characters, 10);
            storage.SyncAfterNative();
            Assert.AreEqual("alpha", Text(run("GetS")));
            if (native)
            {
                Marshal.FreeBSTR(foreign);
            }
        });

    // native code puts a BSTR whose prefix is not a String's length in a slot: it is not adopted, as an unreadable one is not, and the String keeps its text.
    [TestMethod]
    [DataRow(0x7FFFFFF0)]
    [DataRow(0x7FFFFFFF)]
    [DataRow(-1)]
    public async Task AForeignBstrWithAWildPrefix_IsNotAdopted_TheStringKeepsItsText(int wild)
        => await RunAsync(Strings, addressMode: true, (run, storage) =>
        {
            run("Init");
            var slot = Long(run("AddrS"));
            storage.SyncBeforeNative();
            var foreign = Marshal.StringToBSTR("native");
            WritePrefix(foreign, wild);
            Write(slot, foreign);
            storage.SyncAfterNative();
            Assert.AreEqual("alpha", Text(run("GetS")), "the String keeps its text");

            WritePrefix(foreign, 12);
            Marshal.FreeBSTR(foreign);
        });

#if DEBUG
    // the debug check (a Release build has none, and these rows are not in it): after a native call the session's rendering of every image and BSTR is what
    // native memory holds, so a change the session did not see is a coherence bug.
    [TestMethod]
    public async Task ABstrNativeCodeChangedThatTheSyncMissed_IsACoherenceBug()
        => await RunAsync(Strings, addressMode: true, (run, storage) =>
        {
            run("Init");
            var characters = Long(run("StrS"));
            storage.SyncBeforeNative();
            storage.SyncAfterNative();
            storage.AssertCoherent();

            Assert.IsTrue(ProcessAddressSpace.Instance.TryWriteRange(new MemoryAddress(characters), "Z"u8.ToArray()));
            var bug = Assert.ThrowsExactly<InvalidOperationException>(storage.AssertCoherent);
            StringAssert.Contains(bug.Message, "a BSTR");
        });

    [TestMethod]
    public async Task ASlotNativeCodeChangedThatTheSyncMissed_IsACoherenceBug()
        => await RunAsync(Strings, addressMode: true, (run, storage) =>
        {
            run("Init");
            var slot = Long(run("AddrS"));
            storage.SyncBeforeNative();
            storage.SyncAfterNative();
            var pointer = Read(slot);

            Write(slot, 0);
            var bug = Assert.ThrowsExactly<InvalidOperationException>(storage.AssertCoherent);
            StringAssert.Contains(bug.Message, "an image");
            Write(slot, pointer);
            storage.AssertCoherent();
        });

    // SyncAfterNative runs the check itself: a String the program changed after native memory was written, with no SyncBeforeNative between.
    [TestMethod]
    public async Task AChangeTheSessionDidNotWriteToNativeMemory_IsFoundBySyncAfterNative()
        => await RunAsync(Strings, addressMode: true, (run, storage) =>
        {
            run("Init");
            run("AddrS");
            storage.SyncBeforeNative();
            storage.SyncAfterNative();
            run("SetS");
            run("StrS");

            Assert.ThrowsExactly<InvalidOperationException>(storage.SyncAfterNative);
        });
#endif

    // native code writes the characters of a BSTR two Strings point at: both read it.
    [TestMethod]
    public async Task CharactersNativeCodeWrote_AreEveryHoldersString()
        => await RunAsync(Strings, addressMode: true, (run, storage) =>
        {
            run("Init");
            var (a, b) = (Long(run("AddrS")), Long(run("AddrT")));
            storage.SyncBeforeNative();
            var p = Read(a);
            Write(b, p);
            Assert.IsTrue(ProcessAddressSpace.Instance.TryWriteRange(new MemoryAddress(p), "Z"u8.ToArray()));
            storage.SyncAfterNative();

            Assert.AreEqual("Zlpha", Text(run("GetS")));
            Assert.AreEqual("Zlpha", Text(run("GetT")));
        });

    // VarPtr of a record with a String field: its image holds the field's BSTR pointer where MS-VBA lays it out.
    [TestMethod]
    public async Task ARecordsStringField_HoldsItsBstrPointer()
        => await RunAsync(Strings, addressMode: true, (run, storage) =>
        {
            var record = Long(run("AddrR"));
            storage.SyncBeforeNative();

            Assert.AreEqual(7L, Read(record) & 0xFFFFFFFF);
            Assert.AreEqual(Long(run("StrR")), Read(record + 8));
        });

    [TestMethod]
    public async Task AProgram_ComputesTheSame_InAddressModeOrNot()
    {
        string? imaged = null, outside = null;
        await RunAsync(Strings, addressMode: true, (run, _) => imaged = Text(run("Both")));
        await RunAsync(Strings, addressMode: false, (run, storage) =>
        {
            outside = Text(run("Both"));
            Assert.IsNull(storage.Native, "no native memory outside address mode");
        });

        Assert.AreEqual("aXc|True|True|aXc", imaged);
        Assert.AreEqual(outside, imaged);
    }

    // the gate: a program that takes the address of what address mode keeps no image of stays in the external host.
    [TestMethod]
    [DataRow("Dim x As String: Probe = StrPtr(x)", null)]
    [DataRow("Dim x As String: Probe = VarPtr(x)", null)]
    [DataRow("Dim x As Long: Probe = VarPtr(x)", null)]
    [DataRow("Dim x As Pair: Probe = VarPtr(x)", null)]
    [DataRow("Dim x(3) As String: Probe = VarPtr(x(1))", null)]
    [DataRow("Dim x As Variant: Probe = VarPtr(x)", "VarPtr")]
    [DataRow("Dim x As Object: Probe = VarPtr(x)", "VarPtr")]
    [DataRow("Dim x As Holder: Probe = VarPtr(x)", "VarPtr")]
    [DataRow("Dim x As Collection: Probe = ObjPtr(x)", "ObjPtr")]
    [DataRow("Dim x As Long: Probe = StrPtr(\"a\") + VarPtr(x) + ObjPtr(Nothing)", "ObjPtr")]
    public async Task AnAddressOfWhatIsNotImaged_KeepsTheExternalHost(string body, string? unimaged)
        => await ModuleWorkspace.InspectAsync([], Program(
            "Public Type Pair", "    n As Long", "    v As String", "End Type",
            "Public Type Holder", "    n As Long", "    v As Variant", "End Type",
            "Public Function Probe() As LongLong", "    " + body, "End Function"), (provider, _, _) =>
        {
            Assert.IsNotNull(SessionTrustedLibraries.FirstSiteIn(provider.Session, provider.Image), "the program gives an address");
            Assert.AreEqual(unimaged, SessionTrustedLibraries.FirstUnimagedSiteIn(provider.Session, provider.Image));
            return Task.CompletedTask;
        });
}
