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

namespace RDCore.Tests.Runtime.Memory;

/// <summary>
/// The address of the process's memory that a session in address mode gives for a byte it keeps in a pinned block: the bytes
/// there are the variable's, read and written in place. What is not pinned, or not laid out as MS-VBA lays it out, keeps the session's address.
/// </summary>
[TestClass]
public sealed class ProcessAddressTests
{
    private static SessionStorage Storage() => new(new SessionMemory(new(), PointerSize.x64, SessionMemory.FirstAddress), pointerSize: 8);

    // what is made while the flow pins new blocks, as an address-mode session's program is.
    private static T Pinned<T>(Func<T> make)
    {
        using var pinning = ValueBlock.PinNewBlocks();
        return make();
    }

    private static VBFixedSizeArrayValue Longs(params int[] values)
    {
        var array = new VBFixedSizeArrayValue([(0, values.Length - 1)], VBLongType.TypeInfo);
        for (var index = 0; index < values.Length; index++)
        {
            array.TrySetElement(new ValueBindingHandle(new VBRuntimeValue<int>(values[index])), index);
        }

        return array;
    }

    private static VBUserDefinedType Record(string name, params (string Name, VBType Type)[] fields)
    {
        var uri = TestUri.TestModuleUserDefinedTypeUri(name);
        var symbol = new VBUserDefinedTypeMemberSymbol(uri, uri, name, ScopeKind.Module, SourceRange.Empty, SourceRange.Empty, AccessModifier.Public);
        return new VBUserDefinedType(symbol, [.. fields.Select(field =>
        {
            var fieldUri = TestUri.TestUserDefinedTypeMemberUri(field.Name);
            return new VBUserDefinedTypeFieldSymbol(fieldUri, fieldUri, field.Name, field.Type, SourceRange.Empty, SourceRange.Empty, AccessModifier.Public);
        })]);
    }

    // Long then Double: MS-VBA puts the Double at 8, and the record is 16 bytes, as the record's own bytes are.
    private static VBUserDefinedType Pair() => Record("TPair", ("X", VBLongType.TypeInfo), ("Y", VBDoubleType.TypeInfo));

    private static MemoryAddress Variable(SessionStorage storage, VBUserDefinedTypeValue record)
    {
        var handle = new ValueBindingHandle(new VBRuntimeValue<VBRuntimeUserDefinedTypeValue>(new VBRuntimeUserDefinedTypeValue(record)));
        Assert.IsTrue(storage.TryAllocate(record.Size, handle, out var address));
        return address;
    }

    private static int ReadInt(long pointer)
    {
        Span<byte> bytes = stackalloc byte[4];
        Assert.IsTrue(ProcessAddressSpace.Instance.TryReadRange(new MemoryAddress(pointer), bytes));
        return BitConverter.ToInt32(bytes);
    }

    [TestMethod]
    public void AnElementOfAPinnedLongArray_IsAtItsBytes_ReadAndWrittenInPlace()
    {
        var storage = Storage();
        var array = Pinned(() => Longs(10, 20, 30, 40));
        Assert.IsTrue(storage.TryAddressOfElement(array, 2, out var element));

        Assert.IsTrue(storage.TryGetProcessAddress(element, out var pointer));
        Assert.IsTrue(storage.TryGetProcessAddress(element + 4, out var next));
        Assert.IsTrue(ProcessAddressSpace.Instance.TryWriteRange(new MemoryAddress(next), BitConverter.GetBytes(99)));

        Assert.AreEqual(30, ReadInt(pointer), "the element's bytes are at the address");
        Assert.AreEqual(4, next - pointer, "the next element is 4 bytes on, as in MS-VBA");
        Assert.AreEqual(99, ((VBLongValue)array.ElementAt(3)!).Value, "a write at the address is a write of the element");
    }

    // a ByRef parameter keeps the cell of the element or the field it was given, and the cell the value it last read.
    [TestMethod]
    public void ACellReadBeforeNativeCodeWroteItsBytes_ReadsThemAgainAfterIt()
    {
        var storage = Storage();
        var array = Pinned(() => Longs(10, 20));
        var record = Pinned(() => new VBUserDefinedTypeValue(Pair()));
        record.TrySetFieldAt(0, new VBLongValue(77));
        Assert.IsTrue(storage.TryAddressOfElement(array, 1, out var element));
        var (elementCell, fieldCell) = (array.CellAt(1)!, record.GetFieldHandle("X")!);
        Assert.AreEqual((20, 77), (Read(elementCell), Read(fieldCell)));

        storage.SyncBeforeNative();
        foreach (var (address, written) in new[] { (element, 21), (Variable(storage, record), 78) })
        {
            Assert.IsTrue(storage.TryGetProcessAddress(address, out var pointer));
            Assert.IsTrue(ProcessAddressSpace.Instance.TryWriteRange(new MemoryAddress(pointer), BitConverter.GetBytes(written)));
        }

        storage.SyncAfterNative();

        Assert.AreEqual((21, 78), (Read(elementCell), Read(fieldCell)));

        static int Read(IBindingHandle cell) => ((VBRuntimeValue<int>)cell.Value).Value;
    }

    [TestMethod]
    public void AnArrayMadeUnpinned_KeepsTheSessionsAddress()
    {
        var storage = Storage();
        var array = Longs(10, 20);
        Assert.IsTrue(storage.TryAddressOfElement(array, 1, out var element));

        Assert.IsFalse(storage.TryGetProcessAddress(element, out _));
    }

    [TestMethod]
    public void APinnedRecordOfBytesFields_IsAtItsBytes_AFieldAtItsMsVbaOffset()
    {
        var storage = Storage();
        var record = Pinned(() => new VBUserDefinedTypeValue(Pair()));
        record.TrySetFieldAt(0, new VBLongValue(77));
        record.TrySetFieldAt(1, new VBDoubleValue(2.5));
        var address = Variable(storage, record);

        Assert.IsTrue(storage.TryGetProcessAddress(address, out var pointer));
        Assert.IsTrue(storage.TryGetProcessAddress(address + 8, out var y));
        Span<byte> bytes = stackalloc byte[8];
        Assert.IsTrue(ProcessAddressSpace.Instance.TryReadRange(new MemoryAddress(y), bytes));

        Assert.AreEqual(77, ReadInt(pointer));
        Assert.AreEqual(8, y - pointer);
        Assert.AreEqual(2.5, BitConverter.ToDouble(bytes));
    }

    [TestMethod]
    public void ARecordElementOfAPinnedArray_IsAtItsBytes()
    {
        var storage = Storage();
        // an array's block is made when an element is first read or written: in the flow that pins, as the program's are.
        var array = Pinned(() =>
        {
            var made = new VBFixedSizeArrayValue([(0, 1)], Pair());
            ((VBUserDefinedTypeValue)made.ElementAt(1)!).TrySetFieldAt(0, new VBLongValue(7));
            return made;
        });
        Assert.IsTrue(storage.TryAddressOfElement(array, 0, out var first));
        Assert.IsTrue(storage.TryAddressOfElement(array, 1, out var second));

        Assert.IsTrue(storage.TryGetProcessAddress(first, out var zero));
        Assert.IsTrue(storage.TryGetProcessAddress(second, out var one));

        Assert.AreEqual(16, one - zero, "a record element is as wide as MS-VBA lays it out");
        Assert.AreEqual(7, ReadInt(one));
    }

    // a String and a Variant field are held outside the record's bytes, which are then not the record MS-VBA lays out (a BSTR pointer, a VARIANT).
    [TestMethod]
    [DataRow("variant", DisplayName = "a Variant field")]
    [DataRow("string", DisplayName = "a String field")]
    public void ARecordNotLaidOutAsMsVba_KeepsTheSessionsAddress(string kind)
    {
        var storage = Storage();
        var type = kind == "variant"
            ? Record("TAny", ("L", VBLongType.TypeInfo), ("V", VBVariantType.TypeInfo))
            : Record("TNamed", ("L", VBLongType.TypeInfo), ("S", VBStringType.TypeInfo));
        var record = Pinned(() => new VBUserDefinedTypeValue(type));
        var address = Variable(storage, record);

        Assert.IsFalse(storage.TryGetProcessAddress(address, out _));
    }
}
