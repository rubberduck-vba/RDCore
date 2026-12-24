using RDCore.External.Native;
using RDCore.External.Protocol;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace RDCore.Tests.External;

/// <summary>
/// The external host's side of a <c>Declare</c>: a call arrives described - which function, and how each argument is passed - and what comes back is what it
/// returned and what it left in the arguments that are variables. These call the C library of the platform they run on.
/// </summary>
[TestClass]
[TestCategory("External host")]
public sealed class NativeCallServiceTests
{
    // a function every platform has, under the name of its own C library.
    private static string CLibrary => OperatingSystem.IsWindows() ? "msvcrt" : OperatingSystem.IsMacOS() ? "libc.dylib" : "libc.so.6";

    private static NativeArgument Pass(NativeSlot slot, object? value, bool byReference = false, bool writesBack = false)
        => new() { Slot = slot, ByReference = byReference, Value = ExternalValues.ToWire(value, _ => 0), WritesBack = writesBack };

    // the VARIANT of a string, or an Empty for none; and what records the strings a call makes and frees.
    private static NativeArgument Image(string? text)
    {
        var bytes = new byte[16];
        bytes[0] = (byte)(text is null ? 0 : 8);
        return new() { Slot = NativeSlot.VariantImage, ByReference = true, Value = new ExternalValue { Bytes = bytes, Text = text }, WritesBack = true };
    }

    private sealed class RecordingPlatform : INativePlatform
    {
        public Dictionary<IntPtr, string> Made { get; } = [];
        public List<IntPtr> Freed { get; } = [];
        public int Cleared { get; private set; }

        // the characters of each string freed, in no particular order.
        public string[] FreedTexts => [.. Freed.Select(text => Made[text]).Order(StringComparer.Ordinal)];

        // a string a call frees is recorded, and stays allocated: a second free is recorded too, and harms nothing.
        public IntPtr AllocateText(string text)
        {
            var made = Marshal.StringToBSTR(text);
            Made.Add(made, text);
            return made;
        }

        public void FreeText(IntPtr text) => Freed.Add(text);

        // what is freed is written over, as memory given back may be.
        public void FreeString(IntPtr bstr)
        {
            Freed.Add(bstr);
            Marshal.WriteInt16(bstr, 0);
        }

        public void ClearVariant(IntPtr variant) => Cleared++;
        public void WriteVariant(object? value, IntPtr variant) { }
        public object? ReadVariant(IntPtr variant) => null;
        public bool HasAutomationTypes => true;
        public int VariantSize => IntPtr.Size == 8 ? 24 : 16;
        public bool TryGetOrdinal(IntPtr library, int ordinal, out IntPtr function) => UnsupportedNativePlatform.Instance.TryGetOrdinal(library, ordinal, out function);
        public IntPtr AllocateByteString(byte[] bytes) => AllocateText(System.Text.Encoding.Latin1.GetString(bytes));
        public byte[] ReadByteString(IntPtr bstr) => [];
    }

    // memmove(first, second, 16), with what is given after them: a VARIANT written over another.
    private static NativeCallResult MoveVariant(INativePlatform platform, params NativeArgument[] arguments)
        => MoveVariant(platform, NativeSlot.Pointer, arguments);

    // memmove returns its first argument, which returns says what to read as.
    private static NativeCallResult MoveVariant(INativePlatform platform, NativeSlot returns, NativeArgument[] arguments)
        => new NativeCallService(platform).Call(new NativeCallParams
        {
            Library = CLibrary, EntryPoint = "memmove", Returns = returns,
            Arguments = [arguments[0], arguments[1], Pass(NativeSlot.Pointer, 16L), .. arguments[2..]], AnsiCodePage = 1252,
        });

    [TestMethod]
    public void AVariantTheFunctionOnlyReads_IsSaidToBeUnchanged_AndItsStringIsFreedOnce()
    {
        var platform = new RecordingPlatform();

        var result = MoveVariant(platform, Image(null), Image("read"));

        Assert.AreEqual(NativeLookup.Found, result.Lookup);
        Assert.AreEqual("read", result.Written[0].Text);
        Assert.IsNull(result.Written[1].Bytes);
        CollectionAssert.AreEqual(new[] { "read" }, platform.FreedTexts);
    }

    // both hold one string after the call: it is read through both, and freed once, by the argument it was made for.
    [TestMethod]
    public void AVariantCopiedOverAnother_IsReadInBoth_AndTheStringTheyShareIsFreedOnce()
    {
        var platform = new RecordingPlatform();

        var result = MoveVariant(platform, Image("over"), Image("shared"));

        Assert.AreEqual("shared", result.Written[0].Text);
        CollectionAssert.AreEqual(new[] { "shared" }, platform.FreedTexts);
    }

    // a VARIANT the function cleared holds no string any more: it freed it, or moved it.
    [TestMethod]
    public void AVariantTheFunctionCleared_IsEmpty_AndItsStringIsNotFreedAgain()
    {
        var platform = new RecordingPlatform();

        var result = MoveVariant(platform, Image("moved"), Image(null));

        CollectionAssert.AreEqual(new byte[16], result.Written[0].Bytes);
        Assert.IsEmpty(platform.Freed);
    }

    // a parameter declared As Variant is cleared when the call is over, which would free the string a second time.
    [TestMethod]
    public void AStringCopiedToAParameterDeclaredVariant_IsFreedByTheArgumentItWasMadeForOnly()
    {
        var platform = new RecordingPlatform();

        MoveVariant(platform, Pass(NativeSlot.Variant, null, byReference: true), Image("shared"));

        Assert.AreEqual(0, platform.Cleared);
        CollectionAssert.AreEqual(new[] { "shared" }, platform.FreedTexts);
    }

    // the VARIANT's pointer lands in the String field of a record, which is freed when the call is over: not a string made for another argument.
    [TestMethod]
    public void AStringCopiedToARecordsStringField_IsFreedByTheArgumentItWasMadeForOnly()
    {
        var platform = new RecordingPlatform();
        var record = new NativeRecord
        {
            Size = 16,
            Fields = [new NativeField { Offset = 0, Slot = NativeSlot.Int64 }, new NativeField { Offset = 8, Slot = NativeSlot.AnsiBstr }],
            Values = ExternalValues.ToWire(new object?[] { 0L, "over" }, _ => 0),
        };

        var result = MoveVariant(platform, new NativeArgument { Slot = NativeSlot.Record, ByReference = true, Record = record }, Image("shared"));

        Assert.AreEqual(NativeLookup.Found, result.Lookup);
        CollectionAssert.AreEqual(new[] { "shared" }, platform.FreedTexts);
    }

    // the function returns its first argument, as a String: the memory freed as the result is the first VARIANT's own, which was read before.
    [TestMethod]
    public void WhatTheFunctionReturned_IsFreedAfterTheArgumentsAreRead()
    {
        var platform = new RecordingPlatform();

        var result = MoveVariant(platform, NativeSlot.AnsiBstr, [Image(null), Image("read")]);

        Assert.HasCount(2, platform.Freed, "the result, and the string of the second argument");
        Assert.AreEqual("read", result.Written[0].Text);
    }

    [TestMethod]
    public void AnArgumentThatCannotBePassed_FreesTheStringOfTheOneBeforeIt_Once()
    {
        var platform = new RecordingPlatform();

        var result = MoveVariant(platform, Image("before"), new NativeArgument { Slot = NativeSlot.VariantImage, ByReference = true });

        Assert.AreEqual(NativeLookup.Unsupported, result.Lookup);
        CollectionAssert.AreEqual(new[] { "before" }, platform.FreedTexts);
    }

    // more VARIANTs than the memory a call keeps for its arguments holds: the memory of the others is there until each string is let go of.
    [TestMethod]
    public void ManyVariants_AreEachFreedOnce()
    {
        var platform = new RecordingPlatform();
        var texts = Enumerable.Range(10, 20).Select(index => $"text {index}").ToArray();

        var result = MoveVariant(platform, [Image(null), Image("first"), .. texts.Select(Image)]);

        Assert.AreEqual(NativeLookup.Found, result.Lookup);
        string[] expected = ["first", .. texts];
        CollectionAssert.AreEqual(expected, platform.FreedTexts);
    }

    [TestMethod]
    public void AStringByValue_IsPassedAsAnAnsiCopy_AndWhatTheFunctionReturnsIsItsNumber()
    {
        var service = new NativeCallService(UnsupportedNativePlatform.Instance);

        var result = service.Call(new NativeCallParams
        {
            Library = CLibrary, EntryPoint = "strlen", Returns = NativeSlot.Pointer, Arguments = [Pass(NativeSlot.AnsiBuffer, "quack")], AnsiCodePage = 1252,
        });

        Assert.AreEqual(NativeLookup.Found, result.Lookup);
        Assert.AreEqual(5L, ExternalValues.FromWire(result.Returned, _ => new object()));
    }

    [TestMethod]
    public void ABufferTheFunctionWritesInto_IsWhatItLeft_TheLengthItWas()
    {
        var service = new NativeCallService(UnsupportedNativePlatform.Instance);

        // strcpy(destination, source): the function writes "duck" and its terminator over the first five of the destination's eight characters.
        var result = service.Call(new NativeCallParams
        {
            Library = CLibrary, EntryPoint = "strcpy", Returns = NativeSlot.Pointer,
            Arguments = [Pass(NativeSlot.AnsiBuffer, "........", writesBack: true), Pass(NativeSlot.AnsiBuffer, "duck")],
            AnsiCodePage = 1252,
        });

        Assert.AreEqual("duck\0...", ExternalValues.FromWire(result.Written[0], _ => new object()));
        Assert.AreEqual(ExternalValueKind.Empty, result.Written[1].Kind, "an argument that does not write back says nothing");
    }

    [TestMethod]
    public void ANumberByReference_IsTheNumberTheFunctionLeftAtItsAddress()
    {
        var service = new NativeCallService(UnsupportedNativePlatform.Instance);

        // time(&seconds): the function writes the time at the address it is given, and returns it.
        var result = service.Call(new NativeCallParams
        {
            Library = CLibrary, EntryPoint = OperatingSystem.IsWindows() ? "_time64" : "time", Returns = NativeSlot.Int64,
            Arguments = [Pass(NativeSlot.Int64, 0L, byReference: true, writesBack: true)],
            AnsiCodePage = 1252,
        });

        var written = Convert.ToInt64(ExternalValues.FromWire(result.Written[0], _ => new object()), CultureInfo.InvariantCulture);
        Assert.IsGreaterThan(1_700_000_000L, written);
        Assert.AreEqual(written, ExternalValues.FromWire(result.Returned, _ => new object()));
    }

    [TestMethod]
    public void APlaceInAnEarlierArgumentsRecord_IsAnAddressInItsBlock_SoTheFunctionCopiesWithinTheOneRecord()
    {
        var service = new NativeCallService(UnsupportedNativePlatform.Instance);
        var quad = new NativeRecord
        {
            Size = 16,
            Fields = [.. Enumerable.Range(0, 4).Select(index => new NativeField { Offset = index * 4, Slot = NativeSlot.Int32 })],
            Values = ExternalValues.ToWire(new object?[] { 1, 2, 3, 4 }, _ => 0),
        };

        // memmove(&r.B, &r.A, 12): the two places overlap in the one record, and the copy shifts it by one field.
        var result = service.Call(new NativeCallParams
        {
            Library = CLibrary, EntryPoint = "memmove", Returns = NativeSlot.Pointer,
            Arguments =
            [
                new() { Slot = NativeSlot.Record, ByReference = true, Record = quad, Offset = 4, WritesBack = true },
                new() { Slot = NativeSlot.Record, ByReference = true, RecordOf = 0 },
                Pass(NativeSlot.Pointer, 12L),
            ],
            AnsiCodePage = 1252,
        });

        Assert.AreEqual(NativeLookup.Found, result.Lookup);
        var fields = (object?[])ExternalValues.FromWire(result.Written[0], _ => new object())!;
        CollectionAssert.AreEqual(new[] { 1L, 1L, 2L, 3L }, fields.Select(field => Convert.ToInt64(field, CultureInfo.InvariantCulture)).ToArray());
    }

    // a record of 16 bytes: a Long that crosses as a value at 0, the run, and another at 12.
    private static NativeRecord BetweenTwoLongs(NativeField run, byte[] bytes) => new()
    {
        Size = 16,
        Fields = [new NativeField { Offset = 0, Slot = NativeSlot.Int32 }, run, new NativeField { Offset = 12, Slot = NativeSlot.Int32 }],
        Values = ExternalValues.ToWire(new object?[] { 7, 9 }, _ => 0) with { Bytes = bytes },
    };

    // memmove(&r + destination, &r + source, count), the record the first argument.
    private static NativeCallParams MoveWithin(NativeRecord record, int destination, int source, long count) => new()
    {
        Library = CLibrary, EntryPoint = "memmove", Returns = NativeSlot.Pointer,
        Arguments =
        [
            new() { Slot = NativeSlot.Record, ByReference = true, Record = record, Offset = destination, WritesBack = true },
            new() { Slot = NativeSlot.Record, ByReference = true, RecordOf = 0, Offset = source },
            Pass(NativeSlot.Pointer, count),
        ],
        AnsiCodePage = 1252,
    };

    [TestMethod]
    public void ARunThatCrossesAsItsMemory_IsCopiedInAtItsOffset_BesideTheValues_AndBackOutAsTheFunctionLeftIt()
    {
        var service = new NativeCallService(UnsupportedNativePlatform.Instance);
        var run = new NativeField { Offset = 4, Slot = NativeSlot.Int16, Count = 4, Stride = 2, AsBytes = true };

        // the function copies the first Long over the first two Integers of the run.
        var result = service.Call(MoveWithin(BetweenTwoLongs(run, [1, 0, 2, 0, 3, 0, 4, 0]), 4, 0, 4));

        Assert.AreEqual(NativeLookup.Found, result.Lookup);
        var values = (object?[])ExternalValues.FromWire(result.Written[0], _ => new object())!;
        CollectionAssert.AreEqual(new[] { 7L, 9L }, values.Select(value => Convert.ToInt64(value, CultureInfo.InvariantCulture)).ToArray(),
            "the fields that cross as values");
        CollectionAssert.AreEqual(new byte[] { 7, 0, 0, 0, 3, 0, 4, 0 }, result.Written[0].Bytes,
            "the run: the Long's bytes, then the Integers it did not reach");
    }

    // each run is refused for one reason only; the call would copy nothing (a count of 0) if it were made.
    [TestMethod]
    [DataRow(NativeSlot.Pointer, 1, 8, 8, DisplayName = "a run of pointers, whose width is the platform's")]
    [DataRow(NativeSlot.Int16, 2, 4, 8, DisplayName = "numbers spaced apart")]
    [DataRow(NativeSlot.Int16, 4, 2, 6, DisplayName = "fewer bytes than the run")]
    [DataRow(NativeSlot.Int16, 8, 2, 16, DisplayName = "a run past the end of the record")]
    public void ARunThatCannotCrossAsItsMemory_IsNotPassed(NativeSlot slot, int count, int stride, int bytes)
    {
        var service = new NativeCallService(UnsupportedNativePlatform.Instance);
        var run = new NativeField { Offset = 4, Slot = slot, Count = count, Stride = stride, AsBytes = true };

        Assert.AreEqual(NativeLookup.Unsupported, service.Call(MoveWithin(BetweenTwoLongs(run, new byte[bytes]), 0, 0, 0)).Lookup);
    }

    // the service the comparer of a qsort calls, what those calls made, and whether one of them came back wrong: the comparer runs on the thread that called
    // qsort, inside that call.
    [ThreadStatic]
    private static NativeCallService? _calledBack;

    [ThreadStatic]
    private static int _nestedCalls;

    [ThreadStatic]
    private static bool _nestedWrong;

    // a function that calls back into code that makes a call of its own through the same service, on the same thread: the nested call has arguments of its
    // own, and the outer call's are its own when the function returns. qsort sorts the record it was given, and each strcpy fills its own buffer.
    [TestMethod]
    public void ACallMadeFromACallback_LeavesTheArgumentsOfTheCallThatCalledBack()
    {
        var service = new NativeCallService(UnsupportedNativePlatform.Instance);
        var four = new NativeRecord
        {
            Size = 16,
            Fields = [.. Enumerable.Range(0, 4).Select(index => new NativeField { Offset = index * 4, Slot = NativeSlot.Int32 })],
            Values = ExternalValues.ToWire(new object?[] { 3, 1, 4, 2 }, _ => 0),
        };
        var compare = typeof(NativeCallServiceTests).GetMethod(nameof(Compare), BindingFlags.NonPublic | BindingFlags.Static)!
            .MethodHandle.GetFunctionPointer();
        (_calledBack, _nestedCalls, _nestedWrong) = (service, 0, false);
        NativeCallResult result;
        try
        {
            // qsort(&four, 4, 4, Compare)
            result = service.Call(new NativeCallParams
            {
                Library = CLibrary, EntryPoint = "qsort", Returns = NativeSlot.Void,
                Arguments =
                [
                    new() { Slot = NativeSlot.Record, ByReference = true, Record = four, WritesBack = true },
                    Pass(NativeSlot.Pointer, 4L),
                    Pass(NativeSlot.Pointer, 4L),
                    Pass(NativeSlot.Pointer, (long)compare),
                ],
                AnsiCodePage = 1252,
            });
        }
        finally
        {
            _calledBack = null;
        }

        Assert.IsGreaterThan(0, _nestedCalls, "qsort called the comparer, which made its own call");
        Assert.IsFalse(_nestedWrong, "a nested call came back with what another call's arguments make");
        Assert.AreEqual(NativeLookup.Found, result.Lookup);
        Assert.HasCount(4, result.Written);
        var fields = (object?[])ExternalValues.FromWire(result.Written[0], _ => new object())!;
        CollectionAssert.AreEqual(new[] { 1L, 2L, 3L, 4L }, fields.Select(field => Convert.ToInt64(field, CultureInfo.InvariantCulture)).ToArray());
    }

    // compares two Int32s, after strcpy(buffer, "duck") through the service the test called qsort with. Nothing may escape to native code.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Compare(IntPtr left, IntPtr right)
    {
        try
        {
            var nested = _calledBack!.Call(new NativeCallParams
            {
                Library = CLibrary, EntryPoint = "strcpy", Returns = NativeSlot.Pointer,
                Arguments = [Pass(NativeSlot.AnsiBuffer, "......", writesBack: true), Pass(NativeSlot.AnsiBuffer, "duck")],
                AnsiCodePage = 1252,
            });
            _nestedCalls++;
            _nestedWrong |= nested.Lookup is not NativeLookup.Found || nested.Written.Length != 2
                || ExternalValues.FromWire(nested.Written[0], _ => new object()) is not "duck\0.";
        }
        catch (Exception)
        {
            _nestedWrong = true;
        }

        return Marshal.ReadInt32(left).CompareTo(Marshal.ReadInt32(right));
    }

    [TestMethod]
    public void ALibraryThatIsNotThere_AndAFunctionItDoesNotExport_AreToldApart()
    {
        var service = new NativeCallService(UnsupportedNativePlatform.Instance);

        Assert.AreEqual(NativeLookup.NoLibrary, service.Call(new NativeCallParams { Library = "no-such-library-quack", EntryPoint = "quack" }).Lookup);
        Assert.AreEqual(NativeLookup.NoEntryPoint, service.Call(new NativeCallParams { Library = CLibrary, EntryPoint = "no_such_function_quack" }).Lookup);
    }

    [TestMethod]
    public void OnAPlatformWithNoBstrs_AByRefString_CannotBePassed_AndNoOrdinalIsFound()
    {
        var service = new NativeCallService(UnsupportedNativePlatform.Instance);

        var byReference = service.Call(new NativeCallParams
        {
            Library = CLibrary, EntryPoint = "strlen", Returns = NativeSlot.Pointer, Arguments = [Pass(NativeSlot.AnsiBstr, "quack", byReference: true)],
        });
        var ordinal = service.Call(new NativeCallParams { Library = CLibrary, EntryPoint = "#1" });

        Assert.AreEqual(NativeLookup.Unsupported, byReference.Lookup);
        Assert.AreEqual(NativeLookup.NoEntryPoint, ordinal.Lookup);
    }

    // one thread's calls, one after the other: each passes its own arguments to a function of its own signature, and is told what its own were left.
    [TestMethod]
    public void CallsOneAfterAnother_EachPassItsOwnArguments_AndAreToldWhatTheirOwnWereLeft()
    {
        var service = new NativeCallService(UnsupportedNativePlatform.Instance);

        var copied = service.Call(new NativeCallParams
        {
            Library = CLibrary, EntryPoint = "strcpy", Returns = NativeSlot.Pointer,
            Arguments = [Pass(NativeSlot.AnsiBuffer, "........", writesBack: true), Pass(NativeSlot.AnsiBuffer, "duck")],
            AnsiCodePage = 1252,
        });
        var counted = service.Call(new NativeCallParams
        {
            Library = CLibrary, EntryPoint = "strlen", Returns = NativeSlot.Pointer, Arguments = [Pass(NativeSlot.AnsiBuffer, "quack")], AnsiCodePage = 1252,
        });
        var small = service.Call(new NativeCallParams
        {
            Library = CLibrary, EntryPoint = "abs", Returns = NativeSlot.Int32, Arguments = [Pass(NativeSlot.Int32, -5)],
        });
        var large = service.Call(new NativeCallParams
        {
            Library = CLibrary, EntryPoint = OperatingSystem.IsWindows() ? "_abs64" : "llabs", Returns = NativeSlot.Int64,
            Arguments = [Pass(NativeSlot.Int64, -5_000_000_000L)],
        });

        Assert.AreEqual("duck\0...", ExternalValues.FromWire(copied.Written[0], _ => new object()));
        Assert.AreEqual(5L, ExternalValues.FromWire(counted.Returned, _ => new object()));
        Assert.HasCount(1, counted.Written);
        Assert.AreEqual(5L, Convert.ToInt64(ExternalValues.FromWire(small.Returned, _ => new object()), CultureInfo.InvariantCulture));
        Assert.AreEqual(5_000_000_000L, Convert.ToInt64(ExternalValues.FromWire(large.Returned, _ => new object()), CultureInfo.InvariantCulture));
    }

    // each number passed by its address has a cell of its own for the length of the call, however many there are. The function reads the first argument
    // only: a 64-bit calling convention leaves the arguments past what a function takes to the caller.
    [TestMethod]
    public void ManyNumbersByReference_EachHaveACellOfTheirOwn()
    {
        var service = new NativeCallService(UnsupportedNativePlatform.Instance);
        var numbers = Enumerable.Range(1, 40).Select(number => (long)number).ToArray();

        var result = service.Call(new NativeCallParams
        {
            Library = CLibrary, EntryPoint = "strlen", Returns = NativeSlot.Pointer,
            Arguments =
            [
                Pass(NativeSlot.AnsiBuffer, "quack"),
                .. numbers.Select(number => Pass(NativeSlot.Int64, number, byReference: true, writesBack: true)),
            ],
            AnsiCodePage = 1252,
        });

        Assert.AreEqual(5L, ExternalValues.FromWire(result.Returned, _ => new object()));
        CollectionAssert.AreEqual(
            numbers,
            result.Written.Skip(1).Select(written => Convert.ToInt64(ExternalValues.FromWire(written, _ => new object()), CultureInfo.InvariantCulture))
                .ToArray());
    }

    // a record whose every field crosses as its memory: nothing of it crosses as a value, either way, and what the function left in it comes back as its bytes.
    [TestMethod]
    public void ARecordWhoseEveryFieldCrossesAsItsMemory_ComesBackAsTheBytesTheFunctionLeft()
    {
        var service = new NativeCallService(UnsupportedNativePlatform.Instance);
        var record = new NativeRecord
        {
            Size = 16,
            Fields = [new NativeField { Offset = 0, Slot = NativeSlot.Int32, Count = 4, Stride = 4, AsBytes = true }],
            Values = ExternalValues.FieldsToWire([], [1, 0, 0, 0, 2, 0, 0, 0, 3, 0, 0, 0, 4, 0, 0, 0], _ => 0),
        };

        // the function copies the first Long over the third.
        var result = service.Call(MoveWithin(record, 8, 0, 4));

        Assert.AreEqual(NativeLookup.Found, result.Lookup);
        Assert.AreEqual(ExternalValueKind.Empty, result.Written[0].Kind, "no field crosses back as a value");
        CollectionAssert.AreEqual(new byte[] { 1, 0, 0, 0, 2, 0, 0, 0, 1, 0, 0, 0, 4, 0, 0, 0 }, result.Written[0].Bytes);
    }

    // the memory a record or a cell is given is zeroed, however long it is, and not a byte past it: from one array of zeros, in as many copies as its
    // length takes. The memory starts as other bytes, and the collector never moves it.
    [TestMethod]
    [DataRow(1)]
    [DataRow(4096)]
    [DataRow(10_000)]
    public void TheMemoryARecordIsGiven_IsZeroed_HoweverLongItIs(int size)
    {
        var memory = GC.AllocateArray<byte>(size + 1, pinned: true);
        Array.Fill(memory, (byte)0xCC);

        NativeCallService.Zero(System.Runtime.InteropServices.Marshal.UnsafeAddrOfPinnedArrayElement(memory, 0), size);

        CollectionAssert.AreEqual(new byte[size], memory[..size], "every byte of it");
        Assert.AreEqual((byte)0xCC, memory[size], "the byte past it");
    }
}
