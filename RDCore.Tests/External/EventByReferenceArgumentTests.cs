using RDCore.External.Automation;
using RDCore.External.Windows.Automation;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace RDCore.Tests.External;

/// <summary>
/// What the handlers of a COM server's event leave in the arguments it passed by reference is what the server finds in its own memory, whatever the type of
/// the argument: the test is the server, which calls the sink of its events with arguments it laid out.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.3.1.8 Event Handler Declarations")]
[SupportedOSPlatform("windows")]
public sealed class EventByReferenceArgumentTests
{
    private const ushort Long = 3;
    private const ushort Text = 8;
    private const ushort Dispatch = 9;
    private const ushort Variant = 12;
    private const ushort Unknown = 13;
    private const ushort ByReference = 0x4000;
    private const int LocationSize = 32;
    private const int EventId = 7;

    private static readonly int VariantSize = IntPtr.Size == 8 ? 24 : 16;

    // the server's memory: the VARIANTs of an event's arguments, in the order the event declares them, and a location for each.
    private sealed class ServerMemory(int count) : IDisposable
    {
        private readonly IntPtr _variants = Zeroed(count * VariantSize);
        private readonly IntPtr[] _locations = [.. Enumerable.Range(0, count).Select(_ => Zeroed(LocationSize))];

        public IntPtr Location(int index) => _locations[index];

        // the arguments of a call are laid out last first.
        public IntPtr Argument(int index) => _variants + ((_locations.Length - 1 - index) * VariantSize);

        public ServerMemory Pass(int index, ushort kind) => Pass(index, kind, _locations[index]);

        public ServerMemory Pass(int index, ushort kind, IntPtr location)
        {
            Marshal.WriteInt16(Argument(index), unchecked((short)(ByReference | kind)));
            Marshal.WriteIntPtr(Argument(index), 8, location);
            return this;
        }

        // an argument passed by value: its value is in the VARIANT itself.
        public ServerMemory PassByValue(int index, ushort kind, IntPtr value)
        {
            Marshal.WriteInt16(Argument(index), unchecked((short)kind));
            Marshal.WriteIntPtr(Argument(index), 8, value);
            return this;
        }

        // raises the event, handled by `handler`, which is given the arguments as the session is.
        public int Raise(Action<object?[]> handler)
        {
            var receiver = new ComAutomationServer.EventReceiver(
                Guid.NewGuid(), new Dictionary<int, string> { [EventId] = "Changing" }, (_, _, arguments) => handler(arguments), value => value);
            var parameters = new ComAutomationServer.DispatchParameters { Arguments = _variants, ArgumentCount = _locations.Length };
            var noInterface = Guid.Empty;
            return receiver.Invoke(EventId, ref noInterface, 0, 1, ref parameters, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        }

        public byte[] Bytes(int index)
        {
            var bytes = new byte[LocationSize];
            Marshal.Copy(_locations[index], bytes, 0, LocationSize);
            return bytes;
        }

        // the text a location holds, which is the server's to free.
        public string? TakeText(int index)
        {
            var text = Marshal.ReadIntPtr(_locations[index]);
            Marshal.WriteIntPtr(_locations[index], IntPtr.Zero);
            var taken = text == IntPtr.Zero ? null : Marshal.PtrToStringBSTR(text);
            Marshal.FreeBSTR(text);
            return taken;
        }

        public void Dispose()
        {
            foreach (var location in _locations)
            {
                Marshal.FreeCoTaskMem(location);
            }

            Marshal.FreeCoTaskMem(_variants);
        }

        private static IntPtr Zeroed(int size)
        {
            var block = Marshal.AllocCoTaskMem(size);
            Marshal.Copy(new byte[size], 0, block, size);
            return block;
        }
    }

    // CS0618: a Currency is a CurrencyWrapper, as the automation servers' values have one.
#pragma warning disable CS0618
    private static object CurrencyOf(decimal amount) => new CurrencyWrapper(amount);
#pragma warning restore CS0618

    // what a handler leaves in an argument of a type (a VARENUM), as the session gives it: a number the language has, of the type a library's is declared as.
    private static object LeftIn(ushort kind) => kind switch
    {
        2 or 18 => (short)-2,
        3 or 19 or 22 or 23 => -2,
        4 => 2.5f,
        5 => 2.5d,
        6 => CurrencyOf(12.5m),
        7 => new DateTime(1900, 1, 1, 12, 0, 0),
        10 => new ErrorWrapper(unchecked((int)0x800A07D7)),
        11 => true,
        14 => 1.25m,
        16 or 17 => (byte)200,
        _ => -2L,
    };

    // the bytes are those of the type and no more: what follows the location is the server's too.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [DataRow((ushort)2, "FEFF", DisplayName = "VT_I2")]
    [DataRow((ushort)3, "FEFFFFFF", DisplayName = "VT_I4")]
    [DataRow((ushort)4, "00002040", DisplayName = "VT_R4")]
    [DataRow((ushort)5, "0000000000000440", DisplayName = "VT_R8")]
    [DataRow((ushort)6, "48E8010000000000", DisplayName = "VT_CY")]
    [DataRow((ushort)7, "0000000000000440", DisplayName = "VT_DATE")]
    [DataRow((ushort)10, "D7070A80", DisplayName = "VT_ERROR")]
    [DataRow((ushort)11, "FFFF", DisplayName = "VT_BOOL")]
    [DataRow((ushort)14, "00000200000000007D00000000000000", DisplayName = "VT_DECIMAL")]
    [DataRow((ushort)16, "C8", DisplayName = "VT_I1")]
    [DataRow((ushort)17, "C8", DisplayName = "VT_UI1")]
    [DataRow((ushort)18, "FEFF", DisplayName = "VT_UI2")]
    [DataRow((ushort)19, "FEFFFFFF", DisplayName = "VT_UI4")]
    [DataRow((ushort)20, "FEFFFFFFFFFFFFFF", DisplayName = "VT_I8")]
    [DataRow((ushort)21, "FEFFFFFFFFFFFFFF", DisplayName = "VT_UI8")]
    [DataRow((ushort)22, "FEFFFFFF", DisplayName = "VT_INT")]
    [DataRow((ushort)23, "FEFFFFFF", DisplayName = "VT_UINT")]
    public void ANumberLeftInAnArgumentPassedByReference_IsWhatTheServerFinds(ushort kind, string expected)
    {
        using var memory = new ServerMemory(1).Pass(0, kind);
        var size = expected.Length / 2;
        for (var offset = size; offset < LocationSize; offset++)
        {
            Marshal.WriteByte(memory.Location(0), offset, 0xAA);
        }

        var status = memory.Raise(arguments => arguments[0] = LeftIn(kind));

        Assert.AreEqual(0, status);
        var bytes = memory.Bytes(0);
        Assert.AreEqual(expected, Convert.ToHexString(bytes.AsSpan(0, size)));
        Assert.IsTrue(bytes.Skip(size).All(value => value == 0xAA), "nothing is written past the argument's own bytes");
    }

    // the text is a BSTR of its own, whose length is not where a null character is; one is put where the server passed none.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [DataRow("SELECT 2", "SELECT 1", DisplayName = "another text")]
    [DataRow("SELECT 2", "", DisplayName = "an empty text")]
    [DataRow("SELECT 2", "a\0b", DisplayName = "a text with a null character")]
    [DataRow(null, "SELECT 1", DisplayName = "a text where there was none")]
    public void ATextLeftInAnArgumentPassedByReference_IsWhatTheServerFinds(string? passed, string left)
    {
        using var memory = new ServerMemory(1).Pass(0, Text);
        Marshal.WriteIntPtr(memory.Location(0), Marshal.StringToBSTR(passed));

        var status = memory.Raise(arguments => arguments[0] = left);

        Assert.AreEqual(0, status);
        Assert.AreEqual(left, memory.TakeText(0));
    }

    // the server's old text is freed, and the new one is the server's. A block of 4 MB is a region of memory of its own, which Windows takes back as it is freed:
    // it is MEM_FREE unless something else is given the address first. The last old text is freed after every new text is made, so nothing the write allocates
    // takes it, and no other test runs beside this one; one free address of the eight is enough.
    [TestMethod]
    [DoNotParallelize]
    [OSCondition(OperatingSystems.Windows)]
    public void ATextWritten_FreesTheServersOldText_AndNotTheNewOne()
    {
        const int Texts = 8;
        const int Length = 2 << 20;
        var large = new string('b', Length);
        using var memory = new ServerMemory(Texts);
        var replaced = new IntPtr[Texts];
        for (var index = 0; index < Texts; index++)
        {
            replaced[index] = Marshal.StringToBSTR(new string('a', Length));
            Marshal.WriteIntPtr(memory.Location(index), replaced[index]);
            _ = memory.Pass(index, Text);
        }

        Assert.IsFalse(replaced.Any(IsFree));

        var status = memory.Raise(arguments =>
        {
            for (var index = 0; index < Texts; index++)
            {
                // the last is written last, and is as large as the old ones.
                arguments[index] = index == Texts - 1 ? large : "short";
            }
        });

        // asked before anything else is allocated here.
        var freed = replaced.Count(IsFree);

        Assert.AreEqual(0, status);
        Assert.IsGreaterThan(0, freed, "none of the server's old texts was freed");
        Assert.IsFalse(IsFree(Marshal.ReadIntPtr(memory.Location(Texts - 1))), "the server's new text was freed");
        Assert.AreEqual(large, memory.TakeText(Texts - 1));
        for (var index = 0; index < Texts - 1; index++)
        {
            Assert.AreEqual("short", memory.TakeText(index));
        }
    }

    private static bool IsFree(IntPtr address)
    {
        const uint Free = 0x10000; // MEM_FREE
        Assert.AreNotEqual(0, VirtualQuery(address, out var region, Marshal.SizeOf<MemoryRegion>()));
        return region.State == Free;
    }

    // MEMORY_BASIC_INFORMATION.
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryRegion
    {
        public IntPtr BaseAddress;
        public IntPtr AllocationBase;
        public uint AllocationProtect;
        public IntPtr RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [DllImport("kernel32.dll")]
    private static extern nint VirtualQuery(IntPtr address, out MemoryRegion region, nint length);

    // an argument passed by value has no location: its value is not an address to write at, even when it could be one, as here, where it is memory of the test's.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public void AnArgumentPassedByValue_IsNeverWrittenThrough()
    {
        using var memory = new ServerMemory(1);
        for (var offset = 0; offset < LocationSize; offset++)
        {
            Marshal.WriteByte(memory.Location(0), offset, 0xAA);
        }

        _ = memory.PassByValue(0, Long, memory.Location(0));
        object? given = null;

        // 5 is odd, which the low half of the address of an allocation is not: the value is changed.
        var status = memory.Raise(arguments =>
        {
            given = arguments[0];
            arguments[0] = 5;
        });

        Assert.AreEqual(0, status);
        Assert.IsInstanceOfType<int>(given);
        Assert.IsTrue(memory.Bytes(0).All(value => value == 0xAA), "the value of the argument was used as an address");
        Assert.AreEqual(memory.Location(0), Marshal.ReadIntPtr(memory.Argument(0), 8));
    }

    // a library's Variant can be a location of a text to the server: the value is made a text, as Automation makes one.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public void AValueOfAnotherTypeLeftInATextArgument_IsItsText()
    {
        using var memory = new ServerMemory(3).Pass(0, Text).Pass(1, Text).Pass(2, Text);

        _ = memory.Raise(arguments =>
        {
            arguments[0] = true;
            arguments[1] = CurrencyOf(12.5m);
            arguments[2] = 5;
        });

        Assert.AreEqual("True", memory.TakeText(0));
        Assert.AreEqual("12.5", memory.TakeText(1));
        Assert.AreEqual("5", memory.TakeText(2));
    }

    // the server's location is given a value it has no room or no form for: it keeps its own, and the arguments before and after it are written.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [DataRow((ushort)2, 70000, DisplayName = "a Long out of the range of a VT_I2")]
    [DataRow((ushort)7, "no date", DisplayName = "a text in a VT_DATE")]
    [DataRow(Dispatch, 5, DisplayName = "a number in a VT_DISPATCH")]
    [DataRow(Unknown, 5, DisplayName = "a number in a VT_UNKNOWN")]
    public void AValueThatCannotBeLeftInAnArgument_LeavesItAsItWas_AndTheOthersAreWritten(ushort kind, object left)
    {
        using var memory = new ServerMemory(3).Pass(0, Text).Pass(1, kind).Pass(2, Text);

        var status = memory.Raise(arguments =>
        {
            arguments[0] = "before";
            arguments[1] = left;
            arguments[2] = "after";
        });

        Assert.AreEqual(0, status);
        Assert.AreEqual("before", memory.TakeText(0));
        Assert.IsTrue(memory.Bytes(1).All(value => value == 0));
        Assert.AreEqual("after", memory.TakeText(2));
    }

    // an interface pointer that is not replaced is not let go of.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public void ANumberLeftInAnObjectArgument_IsRefused_AndTheServersReferenceIsStillHeld()
    {
        using var memory = new ServerMemory(1).Pass(0, Unknown);
        var held = Marshal.GetIUnknownForObject(new object());
        Marshal.WriteIntPtr(memory.Location(0), held);
        var count = ReferencesTo(held);

        _ = Assert.ThrowsExactly<AutomationException>(() => ByReferenceArgument.Write(5, memory.Argument(0)));

        Assert.AreEqual(held, Marshal.ReadIntPtr(memory.Location(0)));
        Assert.AreEqual(count, ReferencesTo(held));
        _ = Marshal.Release(held);
    }

    private static int ReferencesTo(IntPtr unknown)
    {
        _ = Marshal.AddRef(unknown);
        return Marshal.Release(unknown);
    }

    // VT_VECTOR and VT_RESERVED are not types an event passes: what such a location holds is not known, so nothing is written in it.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [DataRow((ushort)0x1003, DisplayName = "VT_VECTOR | VT_I4")]
    [DataRow((ushort)0x8003, DisplayName = "VT_RESERVED | VT_I4")]
    [DataRow((ushort)0, DisplayName = "VT_EMPTY, an untyped address")]
    public void AnArgumentOfATypeThatIsNotKnown_IsNotWritten_AndSaysSo(ushort kind)
    {
        using var memory = new ServerMemory(1).Pass(0, kind);

        _ = Assert.ThrowsExactly<AutomationException>(() => ByReferenceArgument.Write(5, memory.Argument(0)));

        Assert.IsTrue(memory.Bytes(0).All(value => value == 0));
    }

    // a null address has nothing to read, and nowhere to write: the argument is one left out.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [DataRow(Long)]
    [DataRow(Text)]
    [DataRow(Dispatch)]
    [DataRow(Variant)]
    [DataRow((ushort)6)]
    [DataRow((ushort)10)]
    public void AnArgumentPassedByANullAddress_IsLeftOut_AndTheOthersAreWritten(ushort kind)
    {
        using var memory = new ServerMemory(2).Pass(0, kind, IntPtr.Zero).Pass(1, Text);
        object? given = null;

        var status = memory.Raise(arguments =>
        {
            given = arguments[0];
            arguments[0] = 5;
            arguments[1] = "after";
        });

        Assert.AreEqual(0, status);
        Assert.AreSame(Missing.Value, given);
        Assert.AreEqual("after", memory.TakeText(1));
    }

    // what crosses to another process and back is an equal value in another wrapper. The server changes its own location while the event is handled, which a
    // write of what it passed would undo.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [DataRow(true, DisplayName = "a Currency")]
    [DataRow(false, DisplayName = "an Error")]
    public void AnArgumentTheHandlersDidNotChange_IsNotWritten(bool currency)
    {
        object Passed() => currency ? CurrencyOf(12.5m) : new ErrorWrapper(unchecked((int)0x800A07D7));
        using var memory = new ServerMemory(1).Pass(0, Variant);
        NativeVariant.Write(Passed(), memory.Location(0));

        _ = memory.Raise(arguments =>
        {
            NativeVariant.Write(99, memory.Location(0));
            arguments[0] = Passed();
        });

        Assert.AreEqual(99, NativeVariant.Read(memory.Location(0)));
    }

    // a Variant takes the type of what is left in it, and what it held is let go of.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public void ADecimalLeftInAVariant_IsADecimal_AndTheObjectTheVariantHeldIsLetGoOf()
    {
        using var memory = new ServerMemory(1).Pass(0, Variant);
        var held = Marshal.GetIUnknownForObject(new object());
        _ = Marshal.AddRef(held);
        Marshal.WriteInt16(memory.Location(0), (short)Unknown);
        Marshal.WriteIntPtr(memory.Location(0), 8, held);
        var count = ReferencesTo(held);

        ByReferenceArgument.Write(1.25m, memory.Argument(0));

        Assert.AreEqual(1.25m, NativeVariant.Read(memory.Location(0)));
        Assert.AreEqual(count - 1, ReferencesTo(held));
        _ = Marshal.Release(held);
    }
}
