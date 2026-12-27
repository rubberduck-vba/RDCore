using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.Memory;
using RDCore.SDK.Model;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Shared;
using System.Runtime.InteropServices;

namespace RDCore.Tests.Runtime.Memory;

/// <summary>
/// In address mode, native code that follows the slot of a dynamic array (a variable's, or a field's of a record) finds a <c>SAFEARRAY</c> in native
/// memory, whose <c>pvData</c> is the address <c>VarPtr</c> gives of the first element, and what it writes there is the program's. A block the session
/// frees is no longer written. A test plays native code between <see cref="SessionStorage.SyncBeforeNative"/> and
/// <see cref="SessionStorage.SyncAfterNative"/>, as a <c>Declare</c> call does.
/// </summary>
[TestClass]
public sealed class DynamicArraySlotTests
{
    private const int DescriptorSize = 32;
    private const int DataAt = 16;
    private const int BoundsAt = 24;

    private static SessionStorage Storage()
        => new(new SessionMemory(new(), PointerSize.x64, SessionMemory.FirstAddress), pointerSize: 8) { GivesProcessAddresses = true };

    // an array of Longs whose elements are 10, 20, 30... in the order of memory, its elements pinned as an address-mode program's are, or not.
    private static VBResizableArrayValue Longs(bool pinned, params (int, int)[] bounds)
    {
        using var pinning = pinned ? ValueBlock.PinNewBlocks() : default;
        var array = new VBResizableArrayValue([.. bounds], VBLongType.TypeInfo);
        for (var index = 0; index < array.Length; index++)
        {
            Assert.IsTrue(array.TrySetElementAt(index, new ValueBindingHandle(new VBRuntimeValue<int>((index + 1) * 10))));
        }

        return array;
    }

    private static VBResizableArrayValue NoDimensions() => new([], VBLongType.TypeInfo);

    private static VBUserDefinedType RecordOfArray(VBType itemType)
    {
        var uri = TestUri.TestModuleUserDefinedTypeUri("TDyn");
        var symbol = new VBUserDefinedTypeMemberSymbol(uri, uri, "TDyn", ScopeKind.Module, SourceRange.Empty, SourceRange.Empty, AccessModifier.Public);
        var field = TestUri.TestUserDefinedTypeMemberUri("A");
        return new VBUserDefinedType(symbol,
        [
            new VBUserDefinedTypeFieldSymbol(
                field, field, "A", new VBResizableArrayType(itemType), SourceRange.Empty, SourceRange.Empty, AccessModifier.Public),
        ]);
    }

    private static VBRuntimeValue<VBRuntimeArrayValue> Boxed(VBArrayValue array) => new(new VBRuntimeArrayValue(array));

    // what holds a dynamic array, whose slot native code was given the address of: a variable (Dim a() As Long), or a record's only field.
    private sealed class Holder
    {
        private readonly ValueBindingHandle? _cell;
        private readonly VBUserDefinedTypeValue? _record;

        public Holder(SessionStorage storage, bool isField, VBArrayValue array)
        {
            ValueBindingHandle bound;
            if (isField)
            {
                _record = new VBUserDefinedTypeValue(RecordOfArray(array.ItemType));
                bound = new ValueBindingHandle(new VBRuntimeValue<VBRuntimeUserDefinedTypeValue>(new VBRuntimeUserDefinedTypeValue(_record)));
                Array = array;
            }
            else
            {
                bound = _cell = new ValueBindingHandle(Boxed(array));
            }

            Assert.IsTrue(storage.TryAllocate(_record?.Size ?? array.Size, bound, out var address));
            Address = address;
            Assert.IsTrue(storage.TryGetProcessAddress(address, out var slot));
            Slot = slot;
        }

        public MemoryAddress Address { get; }

        public long Slot { get; }

        // a ReDim or an Erase stores another array where the variable or the field is.
        public VBArrayValue Array
        {
            get => _record is not null ? (VBArrayValue)_record.FieldAt(0)! : ((VBRuntimeValue<VBRuntimeArrayValue>)_cell!.Value).StoredValue.Array;
            set
            {
                if (_record is not null)
                {
                    Assert.IsTrue(_record.TrySetFieldAt(0, value));
                }
                else
                {
                    _cell!.Store(Boxed(value), isKnown: true);
                }
            }
        }
    }

    private static byte[] Read(long address, int count)
    {
        var bytes = new byte[count];
        Assert.IsTrue(ProcessAddressSpace.Instance.TryReadRange(new MemoryAddress(address), bytes), $"{count} bytes at {address:X}");
        return bytes;
    }

    private static long ReadPointer(long address) => BitConverter.ToInt64(Read(address, 8));

    private static int ReadInt(long address) => BitConverter.ToInt32(Read(address, 4));

    private static void Write(long address, byte[] bytes) => Assert.IsTrue(ProcessAddressSpace.Instance.TryWriteRange(new MemoryAddress(address), bytes));

    // what VarPtr of the first element is.
    private static long VarPtrOfFirst(SessionStorage storage, VBArrayValue array)
    {
        Assert.IsTrue(storage.TryAddressOfElement(array, 0, out var first));
        Assert.IsTrue(storage.TryGetProcessAddress(first, out var pointer));
        return pointer;
    }

    private static int LongAt(VBArrayValue array, int index) => ((VBLongValue)array.ElementAt(index)!).Value;

    // another block at the address of one the session freed, as the session's next block of its size is. Its address is given to no one, so that nothing but
    // the block that was there would have the session write it.
    private static void AllocateAt(SessionStorage storage, long freed)
    {
        for (var attempt = 0; attempt < 64; attempt++)
        {
            Assert.IsTrue(storage.TryAllocateBytes(DescriptorSize, out var address));
            if (address.Value == freed)
            {
                return;
            }
        }

        Assert.Fail("the premise: the freed block's memory is another block's");
    }

    [TestMethod]
    [DataRow(false, true, DisplayName = "a variable")]
    [DataRow(true, true, DisplayName = "a field")]
    [DataRow(false, false, DisplayName = "a variable, its elements not pinned")]
    [DataRow(true, false, DisplayName = "a field, its elements not pinned")]
    public void TheSlot_IsADescriptorWhoseElementsAreWhereVarPtrSays(bool isField, bool pinned)
    {
        var storage = Storage();
        var holder = new Holder(storage, isField, Longs(pinned, (2, 5)));

        storage.SyncBeforeNative();
        var descriptor = ReadPointer(holder.Slot);
        var data = ReadPointer(descriptor + DataAt);
        Write(data + 4, BitConverter.GetBytes(99));
        var header = Read(descriptor, DataAt);
        var bounds = (ReadInt(descriptor + BoundsAt), ReadInt(descriptor + BoundsAt + 4));
        var last = ReadInt(data + 12);
        storage.SyncAfterNative();

        Assert.AreEqual((1, 0x80, 4), ((int)BitConverter.ToInt16(header, 0), (int)BitConverter.ToInt16(header, 2), BitConverter.ToInt32(header, 4)));
        Assert.AreEqual((4, 2), bounds, "cElements, lLbound");
        Assert.AreEqual(VarPtrOfFirst(storage, holder.Array), data);
        Assert.AreEqual(40, last);
        Assert.AreEqual(99, LongAt(holder.Array, 1));
        Assert.AreEqual(10, LongAt(holder.Array, 0));
    }

    [TestMethod]
    public void TwoDimensions_AreTheLastFirst()
    {
        var storage = Storage();
        var holder = new Holder(storage, isField: false, Longs(true, (1, 3), (0, 4)));

        storage.SyncBeforeNative();
        var bounds = ReadPointer(holder.Slot) + BoundsAt;

        CollectionAssert.AreEqual(new[] { 5, 0, 3, 1 }, new[] { ReadInt(bounds), ReadInt(bounds + 4), ReadInt(bounds + 8), ReadInt(bounds + 12) });
    }

    [TestMethod]
    [DataRow(false, DisplayName = "a variable")]
    [DataRow(true, DisplayName = "a field")]
    public void ANeverDimensionedOrErasedArray_IsZero(bool isField)
    {
        var storage = Storage();
        var holder = new Holder(storage, isField, NoDimensions());

        storage.SyncBeforeNative();
        var never = ReadPointer(holder.Slot);
        storage.SyncAfterNative();
        holder.Array = Longs(true, (0, 2));
        storage.SyncBeforeNative();
        var dimensioned = ReadPointer(holder.Slot);
        storage.SyncAfterNative();
        holder.Array = NoDimensions();
        storage.SyncBeforeNative();

        Assert.AreEqual(0L, never);
        Assert.AreNotEqual(0L, dimensioned);
        Assert.AreEqual(0L, ReadPointer(holder.Slot));
    }

    // MS-VBA: the descriptor stays where it is across a ReDim (A06), its elements elsewhere.
    [TestMethod]
    [DataRow(false, DisplayName = "a variable")]
    [DataRow(true, DisplayName = "a field")]
    public void AReDimBetweenTwoCalls_IsWhatTheSecondFinds(bool isField)
    {
        var storage = Storage();
        var holder = new Holder(storage, isField, Longs(true, (0, 2)));
        storage.SyncBeforeNative();
        var descriptor = ReadPointer(holder.Slot);
        storage.SyncAfterNative();

        holder.Array = Longs(true, (5, 9));
        storage.SyncBeforeNative();
        var data = ReadPointer(descriptor + DataAt);

        Assert.AreEqual(descriptor, ReadPointer(holder.Slot));
        Assert.AreEqual((5, 5), (ReadInt(descriptor + BoundsAt), ReadInt(descriptor + BoundsAt + 4)));
        Assert.AreEqual(VarPtrOfFirst(storage, holder.Array), data);
        Assert.AreEqual(50, ReadInt(data + 16));
    }

    [TestMethod]
    [DataRow(false, DisplayName = "a variable")]
    [DataRow(true, DisplayName = "a field")]
    public void APointerWrittenInTheSlot_IsTheArrayItPointsAt(bool isField)
    {
        var storage = Storage();
        var one = new Holder(storage, isField, Longs(true, (0, 2)));
        var other = new Holder(storage, isField, Longs(true, (0, 5)));

        storage.SyncBeforeNative();
        Write(other.Slot, Read(one.Slot, 8));
        storage.SyncAfterNative();
        Assert.AreSame(one.Array, other.Array, "another array's descriptor");

        storage.SyncBeforeNative();
        Write(other.Slot, new byte[8]);
        storage.SyncAfterNative();
        Assert.IsFalse(other.Array.IsInitialized, "0");
        Assert.AreEqual(3, one.Array.Length);

        storage.SyncBeforeNative();
        var unknown = one.Slot;
        Write(one.Slot, BitConverter.GetBytes(unknown));
        storage.SyncAfterNative();
        Assert.AreEqual(3, one.Array.Length, "what is no descriptor of the session's: the array is what it was");
        storage.SyncBeforeNative();
        Assert.AreEqual(unknown, ReadPointer(one.Slot), "and the pointer is kept");
    }

    [TestMethod]
    [DataRow(false, DisplayName = "a variable")]
    [DataRow(true, DisplayName = "a field")]
    public void TwoSlotsSwapped_EachHoldsTheOthersArray(bool isField)
    {
        var storage = Storage();
        var (first, second) = (Longs(true, (0, 2)), Longs(true, (0, 5)));
        var (one, other) = (new Holder(storage, isField, first), new Holder(storage, isField, second));

        storage.SyncBeforeNative();
        var (a, b) = (ReadPointer(one.Slot), ReadPointer(other.Slot));
        Write(one.Slot, BitConverter.GetBytes(b));
        Write(other.Slot, BitConverter.GetBytes(a));
        storage.SyncAfterNative();

        Assert.AreSame(second, one.Array);
        Assert.AreSame(first, other.Array);
        storage.SyncBeforeNative();
        Assert.AreEqual((b, a), (ReadPointer(one.Slot), ReadPointer(other.Slot)));
    }

    // 300 is 0x012C and 255 0x00FF: a count read a byte at a time would be 511, which is refused, then 44.
    [TestMethod]
    public void ACountNativeCodeChanged_IsReadWhole()
    {
        var storage = Storage();
        var holder = new Holder(storage, isField: false, Longs(true, (0, 299)));

        storage.SyncBeforeNative();
        Write(ReadPointer(holder.Slot) + BoundsAt, BitConverter.GetBytes(255));
        storage.SyncAfterNative();

        Assert.AreEqual(255, holder.Array.Length);
        Assert.AreEqual(2550, LongAt(holder.Array, 254));
    }

    // the elements past a smaller count stay in the memory, where native code reads and writes them, and are the program's again when the count is put back.
    [TestMethod]
    [DataRow(true, DisplayName = "pinned")]
    [DataRow(false, DisplayName = "not pinned")]
    public void ACountNativeCodePutsBack_GivesTheArrayItsElementsBack(bool pinned)
    {
        var storage = Storage();
        var holder = new Holder(storage, isField: false, Longs(pinned, (0, 4)));
        storage.SyncBeforeNative();
        var count = ReadPointer(holder.Slot) + BoundsAt;
        var data = ReadPointer(ReadPointer(holder.Slot) + DataAt);
        Write(count, BitConverter.GetBytes(2));
        storage.SyncAfterNative();
        Assert.AreEqual(2, holder.Array.Length);

        storage.SyncBeforeNative();
        var found = (ReadInt(count), ReadInt(data + 12), ReadInt(data + 16));
        Write(data + 16, BitConverter.GetBytes(99));
        storage.SyncAfterNative();

        // a call of its own: the element was written, and read back, while it was past the count.
        storage.SyncBeforeNative();
        Write(count, BitConverter.GetBytes(5));
        storage.SyncAfterNative();

        Assert.AreEqual((2, 40, 50), found, "the count, and two elements past it");
        Assert.AreEqual(5, holder.Array.Length);
        Assert.AreEqual((40, 99), (LongAt(holder.Array, 3), LongAt(holder.Array, 4)));
        storage.SyncBeforeNative();
        Assert.AreEqual((5, 99), (ReadInt(count), ReadInt(data + 16)));
    }

    [TestMethod]
    public void AStringPastTheCount_IsStillWhereNativeCodeFindsIt()
    {
        var storage = Storage();
        var array = new VBResizableArrayValue([(0, 1)], VBStringType.TypeInfo);
        Assert.IsTrue(array.TrySetElementAt(0, new ValueBindingHandle(new VBRuntimeValue<string>("alpha"))));
        Assert.IsTrue(array.TrySetElementAt(1, new ValueBindingHandle(new VBRuntimeValue<string>("bravo"))));
        var holder = new Holder(storage, isField: false, array);
        storage.SyncBeforeNative();
        var count = ReadPointer(holder.Slot) + BoundsAt;
        var data = ReadPointer(ReadPointer(holder.Slot) + DataAt);
        Write(count, BitConverter.GetBytes(1));
        storage.SyncAfterNative();

        storage.SyncBeforeNative();
        var text = Marshal.PtrToStringBSTR((nint)ReadPointer(data + 8));
        Write(data + 8, Read(data, 8));
        storage.SyncAfterNative();

        storage.SyncBeforeNative();
        Write(count, BitConverter.GetBytes(2));
        storage.SyncAfterNative();

        Assert.AreEqual("bravo", text);
        Assert.AreEqual("alpha", ((VBRuntimeValue<string>)holder.Array.CellAt(1)!.Value).Value, "its pointer, written while it was past the count");
    }

    // 2,097,152 is 2 to the 21st: the product of three is 2 to the 63rd, which is a negative number in a long.
    [TestMethod]
    public void CountsWhoseProductIsMoreThanALongHolds_AreRefused()
    {
        var storage = Storage();
        var holder = new Holder(storage, isField: false, Longs(true, (0, 1), (0, 1), (0, 1)));
        storage.SyncBeforeNative();
        var bounds = ReadPointer(holder.Slot) + BoundsAt;

        for (var dimension = 0; dimension < 3; dimension++)
        {
            Write(bounds + 8 * dimension, BitConverter.GetBytes(2_097_152));
        }

        storage.SyncAfterNative();

        Assert.AreEqual(8, holder.Array.Length);
        Assert.AreEqual(80, LongAt(holder.Array, 7));
    }

    [TestMethod]
    public void ALowerBoundWhoseUpperBoundIsNoLong_IsRefused()
    {
        var storage = Storage();
        var holder = new Holder(storage, isField: false, Longs(true, (0, 2)));
        storage.SyncBeforeNative();
        var lower = ReadPointer(holder.Slot) + BoundsAt + 4;
        Write(lower, BitConverter.GetBytes(int.MaxValue - 1));
        storage.SyncAfterNative();
        Assert.AreEqual((0, 3), (holder.Array.Dimensions[0].LowerBound, holder.Array.Length), "the last element would be at 2,147,483,648");

        storage.SyncBeforeNative();
        Write(lower, BitConverter.GetBytes(int.MaxValue - 2));
        storage.SyncAfterNative();

        Assert.AreEqual((int.MaxValue, 3), (holder.Array.Dimensions[0].UpperBound, holder.Array.Length), "the last element is at the largest Long");
    }

    [TestMethod]
    public void TheElementsOfAStringArray_AreBstrs()
    {
        var storage = Storage();
        var array = new VBResizableArrayValue([(0, 1)], VBStringType.TypeInfo);
        Assert.IsTrue(array.TrySetElementAt(1, new ValueBindingHandle(new VBRuntimeValue<string>("bravo"))));
        var holder = new Holder(storage, isField: false, array);

        storage.SyncBeforeNative();
        var data = ReadPointer(ReadPointer(holder.Slot) + DataAt);
        var text = Marshal.PtrToStringBSTR((nint)ReadPointer(data + 8));
        Write(data, Read(data + 8, 8));
        storage.SyncAfterNative();

        Assert.AreEqual("bravo", text);
        Assert.AreEqual("bravo", ((VBRuntimeValue<string>)holder.Array.CellAt(0)!.Value).Value, "the first element's pointer is now the second's");
    }

    // each array is found while the one before it is written: an array of records, each of which holds an array.
    [TestMethod]
    public void AnArrayInAnElementOfAnArray_IsWrittenToo()
    {
        var storage = Storage();
        var outer = new VBResizableArrayValue([(0, 1)], RecordOfArray(VBLongType.TypeInfo));
        Assert.IsTrue(((VBUserDefinedTypeValue)outer.ElementAt(1)!).TrySetFieldAt(0, Longs(true, (0, 2))));
        var holder = new Holder(storage, isField: false, outer);

        storage.SyncBeforeNative();
        var records = ReadPointer(ReadPointer(holder.Slot) + DataAt);
        var inner = ReadPointer(records + 8);

        Assert.AreEqual(0L, ReadPointer(records), "the first record's array has no dimensions");
        Assert.AreEqual(30, ReadInt(ReadPointer(inner + DataAt) + 8));
    }

    [TestMethod]
    public void APointerWrittenInAnElementsField_IsTheArrayItPointsAt()
    {
        var storage = Storage();
        var outer = new VBResizableArrayValue([(0, 1)], RecordOfArray(VBLongType.TypeInfo));
        var array = Longs(true, (0, 2));
        Assert.IsTrue(((VBUserDefinedTypeValue)outer.ElementAt(1)!).TrySetFieldAt(0, array));
        var holder = new Holder(storage, isField: false, outer);

        storage.SyncBeforeNative();
        var records = ReadPointer(ReadPointer(holder.Slot) + DataAt);
        Write(records, Read(records + 8, 8));
        storage.SyncAfterNative();

        Assert.AreSame(array, ((VBUserDefinedTypeValue)outer.ElementAt(0)!).FieldAt(0));
        Assert.AreSame(array, ((VBUserDefinedTypeValue)outer.ElementAt(1)!).FieldAt(0));
    }

    // FADF_HAVEIID (0x40) says the 16 bytes before the descriptor are an interface identifier (SAFEARRAY, oaidl.h): the session writes none there.
    [TestMethod]
    public void AnArrayOfObjects_DoesNotSayItHasAnInterfaceIdentifier()
    {
        var storage = Storage();
        var holder = new Holder(storage, isField: true, new VBResizableArrayValue([(0, 1)], VBObjectType.TypeInfo));

        storage.SyncBeforeNative();

        Assert.AreEqual((short)0x400, BitConverter.ToInt16(Read(ReadPointer(holder.Slot) + 2, 2)), "FADF_DISPATCH alone");
    }

    // a descriptor that is freed is no longer written, nor read back: its memory is another block's.
    [TestMethod]
    [DataRow(false, "Erase")]
    [DataRow(true, "Erase")]
    [DataRow(false, "ReDim")]
    [DataRow(true, "ReDim")]
    [DataRow(false, "scope exit")]
    [DataRow(true, "scope exit")]
    public void AFreedDescriptor_IsNotWrittenAgain(bool isField, string how)
    {
        var storage = Storage();
        var array = Longs(true, (0, 2));
        var holder = new Holder(storage, isField, array);

        // what is allocated between the two keeps the descriptor's memory a free block of its own.
        Assert.IsTrue(storage.TryAllocateBytes(DescriptorSize, out _));
        storage.SyncBeforeNative();
        var descriptor = ReadPointer(holder.Slot);
        storage.SyncAfterNative();

        switch (how)
        {
            case "Erase":
                holder.Array = NoDimensions();
                storage.SyncBeforeNative();
                break;

            case "ReDim":
                // its elements are allocated just after the descriptor is freed: they are too many bytes to fit where it was.
                holder.Array = Longs(true, (0, 2), (0, 2));
                Assert.IsGreaterThan(DescriptorSize, holder.Array.Length * 4, "the premise: the descriptor's memory is still free for AllocateAt");
                storage.SyncBeforeNative();
                Assert.AreNotEqual(descriptor, ReadPointer(holder.Slot), "a descriptor of two dimensions is a longer one");
                break;

            default:
                Assert.IsTrue(storage.TryDeallocate(holder.Address));
                break;
        }

        AllocateAt(storage, descriptor);
        var others = Enumerable.Repeat((byte)0xAB, DescriptorSize).ToArray();
        Write(descriptor, others);
        storage.SyncBeforeNative();

        CollectionAssert.AreEqual(others, Read(descriptor, DescriptorSize));
        GC.KeepAlive(array);
    }

    // the same for the elements of an array that are not pinned, freed with every array's.
    [TestMethod]
    public void FreedElements_AreNotWrittenAgain()
    {
        var storage = Storage();
        var array = Longs(pinned: false, (0, 7));
        Assert.AreEqual(DescriptorSize, array.Length * 4, "the premise: AllocateAt allocates as much");
        var data = VarPtrOfFirst(storage, array);
        storage.SyncBeforeNative();
        Assert.AreEqual(80, ReadInt(data + 28));
        Assert.AreEqual(1, storage.ImagedBlocks);

        storage.ForgetElementBlocks();

        Assert.AreEqual(0, storage.ImagedBlocks);
        AllocateAt(storage, data);
        var others = Enumerable.Repeat((byte)0xAB, DescriptorSize).ToArray();
        Write(data, others);
        storage.SyncBeforeNative();
        CollectionAssert.AreEqual(others, Read(data, DescriptorSize));
        GC.KeepAlive(array);
    }

    // outside address mode, a dynamic array variable has no bytes and no descriptor is in native memory.
    [TestMethod]
    public void OutsideAddressMode_AVariableHasNoSlot()
    {
        var storage = new SessionStorage(new SessionMemory(new(), PointerSize.x64, SessionMemory.FirstAddress), pointerSize: 8);
        Assert.IsTrue(storage.TryAllocate(0, new ValueBindingHandle(Boxed(Longs(false, (0, 2)))), out var address));

        storage.SyncBeforeNative();

        Assert.IsFalse(storage.TryPoke(address, 0));
        Assert.AreEqual(0, storage.ImagedBlocks);
    }
}
