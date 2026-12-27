using RDCore.External.Protocol;
using RDCore.SDK.Platform.Channels;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace RDCore.External.Native;

/// <summary>
/// Calls the functions of native libraries, in the process it runs in: the external host's side of a <c>Declare</c>, and what a runtime that makes its calls
/// in-process is given.
/// </summary>
/// <remarks>
/// <para>
/// A call arrives described: which function, what it returns, and for each argument the native type it is passed as and its value. What is left to do is the
/// machine's part - the memory an argument passed by its address lives in for the length of the call, the ANSI copy of a string, the <c>BSTR</c> and the
/// <c>VARIANT</c> - and to say afterwards what the function left in the arguments that are variables.
/// </para>
/// <para>
/// ⚠️ Native code is native code: a function declared wrongly can corrupt the process or end it. That is why this runs in the external host, except for
/// the libraries the execution policy trusts, which a host that runs one program calls in its own process (<see cref="ExternalWorld.InProcessLibraries"/>).
/// </para>
/// </remarks>
/// <param name="platform">What a call needs of the platform beyond a function and its arguments.</param>
public sealed class NativeCallService(INativePlatform platform) : INativeLibraryHost
{
    // a library is loaded into the process, whatever session or run asked for it: one table for all of them.
    private readonly NativeLibraries _libraries = new(platform);

    /// <summary>
    /// Answers the native calls that come over <paramref name="channel"/>; it is started by its owner.
    /// </summary>
    public void ServeOn(CallChannel channel) => channel.Handle<NativeCallParams, NativeCallResult>(ExternalProtocol.NativeCall, Call);

    /// <inheritdoc/>
    public NativeCallResult Call(NativeCallParams call)
    {
        if (!_libraries.TryResolve(call.Library, call.EntryPoint, out var function, out var lookup))
        {
            return new NativeCallResult { Lookup = lookup };
        }

        var frame = Frame.Take(platform, CodePagesEncodingProvider.Instance.GetEncoding(call.AnsiCodePage) ?? Encoding.Latin1);
        try
        {
            foreach (var argument in call.Arguments)
            {
                if (!frame.TryPass(argument))
                {
                    return new NativeCallResult { Lookup = NativeLookup.Unsupported };
                }
            }

            if (frame.TypeOf(call.Returns) is not { } returns)
            {
                return new NativeCallResult { Lookup = NativeLookup.Unsupported };
            }

            var returned = NativeCalls.Invoke(function, returns, frame.Slots, frame.Values, out var lastError);

            // what the arguments hold is read before anything is let go of: a string the function returned, which reading it frees, can be one of theirs.
            var written = frame.Written();
            return new NativeCallResult
            {
                Lookup = NativeLookup.Found,
                Returned = frame.Returned(returned, call.Returns),
                Written = written,
                LastDllError = lastError,
            };
        }
        finally
        {
            frame.Free();
        }
    }

    /// <inheritdoc/>
    public NativeFunction? TryBind(string library, string entryPoint, NativeSlot returns, NativeSlot[] takes)
    {
        var types = new Type[takes.Length];
        for (var index = 0; index < takes.Length; index++)
        {
            if (WordTypeOf(takes[index]) is not { } type)
            {
                return null;
            }

            types[index] = type;
        }

        var returned = returns is NativeSlot.Void ? typeof(void) : WordTypeOf(returns);
        if (returned is null || !_libraries.TryResolve(library, entryPoint, out var function, out _))
        {
            return null;
        }

        return new NativeFunction(function, returns, [.. takes], NativeCalls.WordThunkOf(returned, types));
    }

    // what a number or a pointer is passed as, natively; none of anything else, which no word holds.
    private static Type? WordTypeOf(NativeSlot slot) => slot switch
    {
        NativeSlot.Byte => typeof(byte),
        NativeSlot.Int16 => typeof(short),
        NativeSlot.Int32 => typeof(int),
        NativeSlot.Int64 => typeof(long),
        NativeSlot.Pointer => typeof(IntPtr),
        NativeSlot.Single => typeof(float),
        NativeSlot.Double => typeof(double),
        _ => null,
    };

    // what memory the system gives is zeroed from: it is never written.
    private static readonly byte[] Zeros = new byte[4096];

    // memory the system gave, zeroed from Zeros in as many copies as its length takes: no array is made as long as it is.
    internal static void Zero(IntPtr at, int size)
    {
        for (var done = 0; done < size; done += Zeros.Length)
        {
            Marshal.Copy(Zeros, 0, at + done, Math.Min(Zeros.Length, size - done));
        }
    }

    // One call's arguments as the function takes them, the memory they live in for the length of the call, and what the function left in them. A thread
    // keeps its frame for its next call, lists and cells and all; a call made while the thread's frame is in use, a callback's own, gets a frame of its own.
    private sealed class Frame(INativePlatform platform, Encoding ansi)
    {
        [ThreadStatic]
        private static Frame? t_kept;

        private readonly List<Type> _slots = [];
        private readonly List<Func<ExternalValue>?> _written = [];
        private readonly List<Action> _free = [];
        private readonly Dictionary<int, IntPtr> _records = [];

        // the strings made for VARIANTs given as their bytes: the argument each was made for is the only one that frees it (PassVariantImage).
        private readonly List<IntPtr> _texts = [];

        // the cells that did not fit in _cells: freed last, since what lets go of an argument reads its cell.
        private readonly List<IntPtr> _farCells = [];
        private object?[] _arguments = [];

        // the cells of the arguments passed by their address that fit, side by side, 8 bytes apart: memory the collector never moves.
        private readonly byte[] _cells = GC.AllocateArray<byte>(256, pinned: true);
        private int _cellsUsed;

        public static Frame Take(INativePlatform platform, Encoding ansi)
        {
            var frame = t_kept ?? new Frame(platform, ansi);
            t_kept = null;
            frame.For(platform, ansi);
            return frame;
        }

        public ReadOnlySpan<Type> Slots => CollectionsMarshal.AsSpan(_slots);

        // the arguments, from the first; what follows them is null.
        public object?[] Values => _arguments;

        public ExternalValue[] Written()
        {
            var written = new ExternalValue[_written.Count];
            for (var index = 0; index < written.Length; index++)
            {
                written[index] = _written[index]?.Invoke() ?? new ExternalValue();
            }

            return written;
        }

        // what the call held is let go of, and the frame is the thread's again.
        public void Free()
        {
            foreach (var free in _free)
            {
                free();
            }

            foreach (var cell in _farCells)
            {
                Marshal.FreeHGlobal(cell);
            }

            _slots.Clear();
            _written.Clear();
            _free.Clear();
            _records.Clear();
            _texts.Clear();
            _farCells.Clear();
            Array.Clear(_arguments);
            _cellsUsed = 0;
            t_kept = this;
        }

        private void For(INativePlatform calling, Encoding encoding) => (platform, ansi) = (calling, encoding);

        // a cell zeroed for the length of the call: the frame's own while it has room, the system's past that.
        private IntPtr Cell(int size)
        {
            var at = (_cellsUsed + 7) & ~7;
            if (at + size <= _cells.Length)
            {
                _cellsUsed = at + size;
                _cells.AsSpan(at, size).Clear();
                return Marshal.UnsafeAddrOfPinnedArrayElement(_cells, at);
            }

            var cell = Marshal.AllocHGlobal(size);
            _farCells.Add(cell);
            Zero(cell, size);
            return cell;
        }

        public bool TryPass(NativeArgument argument)
        {
            Func<ExternalValue>? written = null;
            var passed = argument.Slot switch
            {
                NativeSlot.AnsiBuffer => PassBuffer(argument, out written),
                NativeSlot.AnsiBstr => platform.HasAutomationTypes && PassBstr(argument, out written),
                NativeSlot.Variant => platform.HasAutomationTypes && PassVariant(argument, out written),
                NativeSlot.Record => PassRecord(argument, out written),
                NativeSlot.VariantImage => PassVariantImage(argument, out written),
                _ => PassScalar(argument, out written),
            };

            _written.Add(argument.WritesBack ? written : null);
            return passed;
        }

        // the address of a record, each field written where the runtime laid it out; what the function left in the fields is read back from the same places.
        private bool PassRecord(NativeArgument argument, out Func<ExternalValue>? written)
        {
            written = null;

            // a place in an earlier argument's record is an address in its block: the function reads and writes the one block through both, and what it
            // left there is told once, as the earlier argument's.
            if (argument.RecordOf is { } owner)
            {
                if (!_records.TryGetValue(owner, out var shared))
                {
                    return false;
                }

                Add(typeof(IntPtr), shared + argument.Offset);
                return true;
            }

            if (argument.Record is not { } record || ValuesOf(record) is not { } values)
            {
                return false;
            }

            var fields = record.Fields;
            var size = Math.Max(record.Size, 1);
            var block = Marshal.AllocHGlobal(size);
            Zero(block, size);
            var fieldsFreed = new List<Action>();
            try
            {
                if (!TryCopyRunsIn(record, block))
                {
                    return false;
                }

                var next = 0;
                foreach (var (field, at) in Placed(fields, block))
                {
                    if (next == values.Length || !TryWriteField(at, field, values[next++], fieldsFreed))
                    {
                        return false;
                    }
                }
            }
            finally
            {
                // what a field holds is let go of before the record it is in.
                _free.AddRange(fieldsFreed);
                _free.Add(() => Marshal.FreeHGlobal(block));
            }

            // the address of the record, or of the element of an array's data the argument is. Every argument before this one is passed first, so its
            // index is how many there are.
            _records[_written.Count] = block;
            Add(typeof(IntPtr), block + argument.Offset);
            written = () => ExternalValues.FieldsToWire(
                [.. Placed(fields, block).Select(placed => ReadField(placed.At, placed.Field))], RunsOut(fields, block), Unhandled);
            return true;
        }

        // the runs that cross as their memory (NativeField.AsBytes), each copied in from the record's bytes with one copy, where the runtime laid it out. A
        // run that is not numbers of a fixed width side by side, or whose bytes are not all there, cannot be passed.
        private static bool TryCopyRunsIn(NativeRecord record, IntPtr block)
        {
            var bytes = record.Values.Bytes ?? [];
            var from = 0;
            foreach (var field in record.Fields)
            {
                if (!field.AsBytes)
                {
                    continue;
                }

                if (BytesOf(field) is not { } length || field.Offset < 0 || field.Offset + length > record.Size || from + length > bytes.Length)
                {
                    return false;
                }

                Marshal.Copy(bytes, from, block + field.Offset, length);
                from += length;
            }

            return true;
        }

        // what the function left in the runs that cross as their memory, one after the other with one copy each; none for a record that has none.
        private static byte[]? RunsOut(NativeField[] fields, IntPtr block)
        {
            var (any, length) = (false, 0);
            foreach (var field in fields)
            {
                if (field.AsBytes)
                {
                    (any, length) = (true, length + (BytesOf(field) ?? 0));
                }
            }

            if (!any)
            {
                return null;
            }

            var bytes = new byte[length];
            var to = 0;
            foreach (var field in fields)
            {
                if (field.AsBytes && BytesOf(field) is { } run)
                {
                    Marshal.Copy(block + field.Offset, bytes, to, run);
                    to += run;
                }
            }

            return bytes;
        }

        // how many bytes a run that crosses as its memory is: its numbers side by side, each as wide as its slot. None for a run of pointers, whose width is
        // the platform's, of anything but numbers, or of numbers spaced apart; nor on a machine that does not hold numbers little-endian, as the bytes are.
        private static int? BytesOf(NativeField field)
        {
            var width = field.Slot switch
            {
                NativeSlot.Byte => 1,
                NativeSlot.Int16 => 2,
                NativeSlot.Int32 or NativeSlot.Single => 4,
                NativeSlot.Int64 or NativeSlot.Double => 8,
                _ => 0,
            };
            return width > 0 && field.Stride == width && field.Count > 0 && BitConverter.IsLittleEndian ? field.Count * width : null;
        }

        // the value of each field of a record, as it crossed; none when one is an object, which has no handle here.
        private static object?[]? ValuesOf(NativeRecord record)
        {
            try
            {
                return ExternalValues.FieldsFromWire(record.Values, Unhandled);
            }
            catch (NotSupportedException)
            {
                return null;
            }
        }

        // every field of a record that crosses as a value, a run as each of its fields, and where it is in the record's memory.
        private static IEnumerable<(NativeField Field, IntPtr At)> Placed(NativeField[] fields, IntPtr block)
        {
            foreach (var field in fields)
            {
                for (var index = 0; !field.AsBytes && index < field.Count; index++)
                {
                    yield return (field, block + field.Offset + (index * field.Stride));
                }
            }
        }

        private bool TryWriteField(IntPtr at, NativeField field, object? value, List<Action> freed)
        {
            switch (field.Slot)
            {
                case NativeSlot.AnsiFixed:
                    var bytes = ansi.GetBytes(value as string ?? string.Empty);
                    Marshal.Copy(bytes, 0, at, Math.Min(bytes.Length, field.Length));
                    return true;
                case NativeSlot.AnsiBstr when platform.HasAutomationTypes:
                    Marshal.WriteIntPtr(at, platform.AllocateByteString(ansi.GetBytes(value as string ?? string.Empty)));
                    freed.Add(() => FreeString(Marshal.ReadIntPtr(at)));
                    return true;
                case NativeSlot.Variant when platform.HasAutomationTypes:
                    try
                    {
                        platform.WriteVariant(value, at);
                    }
                    catch (NotSupportedException)
                    {
                        return false;
                    }

                    freed.Add(() => ClearVariant(at));
                    return true;
                case NativeSlot.AnsiBstr or NativeSlot.Variant:
                    return false;
            }

            if (ScalarTypeOf(field.Slot) is not { } slot || Scalar(slot, value) is not { } scalar)
            {
                return false;
            }

            Write(at, scalar);
            return true;
        }

        // a VARIANT the function left holding an object has no handle here: it is read back as Empty.
        private object? ReadField(IntPtr at, NativeField field) => field.Slot switch
        {
            NativeSlot.AnsiFixed => ReadAnsi(at, field.Length),
            NativeSlot.AnsiBstr => ansi.GetString(platform.ReadByteString(Marshal.ReadIntPtr(at))),
            NativeSlot.Variant => ExternalValues.FromWire(Neutral(platform.ReadVariant(at)), Unhandled),
            _ => Unpointed(Read(at, ScalarTypeOf(field.Slot)!)),
        };

        private string ReadAnsi(IntPtr at, int length)
        {
            var bytes = new byte[length];
            Marshal.Copy(at, bytes, 0, length);
            return ansi.GetString(bytes);
        }

        // a number, or the address of one: what the function left there is read back as the same native type.
        private bool PassScalar(NativeArgument argument, out Func<ExternalValue>? written)
        {
            written = null;
            if (ScalarTypeOf(argument.Slot) is not { } slot || Scalar(slot, ExternalValues.FromWire(argument.Value, Unhandled)) is not { } value)
            {
                return false;
            }

            if (!argument.ByReference)
            {
                Add(slot, value);
                return true;
            }

            var cell = Cell(8);
            Write(cell, value);
            Add(typeof(IntPtr), cell);
            written = () => ExternalValues.ToWire(Unpointed(Read(cell, slot)), Unhandled);
            return true;
        }

        private static void Write(IntPtr cell, object value)
        {
            switch (value)
            {
                case byte number: Marshal.WriteByte(cell, number); break;
                case short number: Marshal.WriteInt16(cell, number); break;
                case int number: Marshal.WriteInt32(cell, number); break;
                case long number: Marshal.WriteInt64(cell, number); break;
                case IntPtr pointer: Marshal.WriteIntPtr(cell, pointer); break;
                case float number: Marshal.WriteInt32(cell, BitConverter.SingleToInt32Bits(number)); break;
                case double number: Marshal.WriteInt64(cell, BitConverter.DoubleToInt64Bits(number)); break;
            }
        }

        // each boxed as what it is: a conditional of numbers would make every one of them a double.
        private static object Read(IntPtr cell, Type slot)
            => slot == typeof(byte) ? (object)Marshal.ReadByte(cell)
            : slot == typeof(short) ? (object)Marshal.ReadInt16(cell)
            : slot == typeof(int) ? (object)Marshal.ReadInt32(cell)
            : slot == typeof(IntPtr) ? (object)Marshal.ReadIntPtr(cell)
            : slot == typeof(float) ? (object)BitConverter.Int32BitsToSingle(Marshal.ReadInt32(cell))
            : slot == typeof(double) ? (object)BitConverter.Int64BitsToDouble(Marshal.ReadInt64(cell))
            : (object)Marshal.ReadInt64(cell);

        // a copy in the ANSI code page, which the function may write into; a variable's buffer takes it back, the length it was.
        private bool PassBuffer(NativeArgument argument, out Func<ExternalValue>? written)
        {
            var bytes = ansi.GetBytes(argument.Value.Text ?? string.Empty);
            var buffer = Marshal.AllocHGlobal(bytes.Length + 1);
            _free.Add(() => Marshal.FreeHGlobal(buffer));
            Marshal.Copy(bytes, 0, buffer, bytes.Length);
            Marshal.WriteByte(buffer, bytes.Length, 0);
            Add(typeof(IntPtr), buffer);

            written = () =>
            {
                var back = new byte[bytes.Length];
                Marshal.Copy(buffer, back, 0, back.Length);
                return ExternalValues.ToWire(ansi.GetString(back), Unhandled);
            };
            return true;
        }

        // the address of a BSTR of ANSI characters, which the function may replace.
        private bool PassBstr(NativeArgument argument, out Func<ExternalValue>? written)
        {
            var cell = Cell(IntPtr.Size);
            Marshal.WriteIntPtr(cell, platform.AllocateByteString(ansi.GetBytes(argument.Value.Text ?? string.Empty)));
            _free.Add(() => FreeString(Marshal.ReadIntPtr(cell)));

            Add(typeof(IntPtr), cell);
            written = () => ExternalValues.ToWire(ansi.GetString(platform.ReadByteString(Marshal.ReadIntPtr(cell))), Unhandled);
            return true;
        }

        // a VARIANT, by value or by its address.
        private bool PassVariant(NativeArgument argument, out Func<ExternalValue>? written)
        {
            written = null;
            object? value;
            try
            {
                value = ExternalValues.FromWire(argument.Value, Unhandled);
            }
            catch (NotSupportedException)
            {
                return false;
            }

            var buffer = Cell(platform.VariantSize);
            platform.WriteVariant(value, buffer);
            _free.Add(() => ClearVariant(buffer));

            if (argument.ByReference)
            {
                Add(typeof(IntPtr), buffer);
                written = () => Neutral(platform.ReadVariant(buffer));
                return true;
            }

            if (IntPtr.Size == 8)
            {
                Add(typeof(NativeVariant64), Marshal.PtrToStructure<NativeVariant64>(buffer));
            }
            else
            {
                Add(typeof(NativeVariant32), Marshal.PtrToStructure<NativeVariant32>(buffer));
            }

            return true;
        }

        // where the data of a VARIANT begins, how many of its bytes a value is in, and the type of one that holds a string.
        private const int VariantDataOffset = 8;
        private const int VariantUsedSize = 16;
        private const short VariantText = 8;

        // the address of a VARIANT given as its bytes, in a cell as large as a VARIANT is to the function, with a BSTR made of the characters of a string.
        // What the function left is told only when it is not what was given, so that a call that only reads leaves the variable as it is.
        private bool PassVariantImage(NativeArgument argument, out Func<ExternalValue>? written)
        {
            written = null;
            if (argument.Value.Bytes is not { Length: VariantUsedSize } image)
            {
                return false;
            }

            var cell = Cell(IntPtr.Size == 8 ? 24 : VariantUsedSize);
            Marshal.Copy(image, 0, cell, image.Length);
            var given = argument.Value.Text;
            if (Marshal.ReadInt16(cell) == VariantText && given is not null)
            {
                var text = platform.AllocateText(given);
                _texts.Add(text);
                Marshal.WriteIntPtr(cell, VariantDataOffset, text);

                // the function may have freed the string, or given it to another VARIANT: it is this argument's to free only while its own cell still holds
                // it. It is left otherwise, and so is a string the function put there, whose owner is not known: memory lost, but none freed twice.
                _free.Add(() =>
                {
                    if (TextIn(cell) == text)
                    {
                        platform.FreeText(text);
                    }
                });
            }

            var passed = BytesAt(cell);
            Add(typeof(IntPtr), cell);
            written = () =>
            {
                var left = BytesAt(cell);
                var pointer = TextIn(cell);
                var text = pointer == IntPtr.Zero ? null : Marshal.PtrToStringBSTR(pointer);
                return left.AsSpan().SequenceEqual(passed) && text == given
                    ? new ExternalValue()
                    : new ExternalValue { Bytes = left[..VariantUsedSize], Text = text };
            };
            return true;

            static byte[] BytesAt(IntPtr cell)
            {
                var bytes = new byte[IntPtr.Size == 8 ? 24 : VariantUsedSize];
                Marshal.Copy(cell, bytes, 0, bytes.Length);
                return bytes;
            }
        }

        // the string a VARIANT holds; none in one of another type.
        private static IntPtr TextIn(IntPtr variant)
            => Marshal.ReadInt16(variant) == VariantText ? Marshal.ReadIntPtr(variant, VariantDataOffset) : IntPtr.Zero;

        // frees a string an argument or the function's result holds, unless it was made for a VARIANT given as its bytes (_texts).
        private void FreeString(IntPtr text)
        {
            if (!_texts.Contains(text))
            {
                platform.FreeString(text);
            }
        }

        // clears a VARIANT an argument or the function's result is, unless the string it holds was made for one given as its bytes (_texts).
        private void ClearVariant(IntPtr variant)
        {
            if (!_texts.Contains(TextIn(variant)))
            {
                platform.ClearVariant(variant);
            }
        }

        // what a function returns, natively; a BSTR and a VARIANT are a platform's to have.
        public Type? TypeOf(NativeSlot returns) => returns switch
        {
            NativeSlot.Void => typeof(void),
            NativeSlot.AnsiBstr when platform.HasAutomationTypes => typeof(IntPtr),
            NativeSlot.Variant when platform.HasAutomationTypes => IntPtr.Size == 8 ? typeof(NativeVariant64) : typeof(NativeVariant32),
            NativeSlot.AnsiBstr or NativeSlot.Variant or NativeSlot.AnsiBuffer => null,
            _ => ScalarTypeOf(returns),
        };

        public ExternalValue Returned(object? returned, NativeSlot returns)
        {
            switch (returns)
            {
                case NativeSlot.Void:
                    return new ExternalValue();
                case NativeSlot.AnsiBstr:
                    var bstr = (IntPtr)returned!;
                    var text = ansi.GetString(platform.ReadByteString(bstr));
                    FreeString(bstr);
                    return ExternalValues.ToWire(text, Unhandled);
                case NativeSlot.Variant:
                    var buffer = Marshal.AllocHGlobal(platform.VariantSize);
                    try
                    {
                        Marshal.StructureToPtr(returned!, buffer, fDeleteOld: false);
                        var value = platform.ReadVariant(buffer);
                        ClearVariant(buffer);
                        return Neutral(value);
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(buffer);
                    }

                default:
                    return ExternalValues.ToWire(Unpointed(returned), Unhandled);
            }
        }

        private void Add(Type slot, object? value)
        {
            _slots.Add(slot);
            if (_slots.Count > _arguments.Length)
            {
                Array.Resize(ref _arguments, Math.Max(8, 2 * _arguments.Length));
            }

            _arguments[_slots.Count - 1] = value;
        }

        // a VARIANT that holds an object holds what no handle is the handle of here: it crosses as nothing.
        private static ExternalValue Neutral(object? value)
        {
            try
            {
                return ExternalValues.ToWire(value, Unhandled);
            }
            catch (NotSupportedException)
            {
                return new ExternalValue();
            }
        }

        private static Type? ScalarTypeOf(NativeSlot slot) => slot switch
        {
            NativeSlot.Byte => typeof(byte),
            NativeSlot.Int16 => typeof(short),
            NativeSlot.Int32 => typeof(int),
            NativeSlot.Int64 => typeof(long),
            NativeSlot.Pointer => typeof(IntPtr),
            NativeSlot.Single => typeof(float),
            NativeSlot.Double => typeof(double),
            _ => null,
        };

        // the value of a number as the native type it is passed as.
        private static object? Scalar(Type slot, object? value)
        {
            if (value is null or DBNull)
            {
                value = 0;
            }

            return slot == typeof(IntPtr)
                ? (IntPtr)Convert.ToInt64(value, CultureInfo.InvariantCulture)
                : Convert.ChangeType(value, slot, CultureInfo.InvariantCulture);
        }

        // a pointer crosses as the number it is.
        private static object? Unpointed(object? value) => value is IntPtr pointer ? (long)pointer : value;

        // what a native call passes is values, never objects: there is no handle for one, either way.
        private static long Unhandled(object value) => throw new NotSupportedException();

        private static object Unhandled(long handle) => throw new NotSupportedException();
    }
}
