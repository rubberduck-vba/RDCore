using RDCore.External.Native;
using RDCore.External.Protocol;
using RDCore.Runtime.Compiled;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.External.Native;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Server.Configuration;
using RDCore.Tests.Runtime.Libraries;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using static RDCore.Tests.Cli.CompiledDirectCallTests;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// An element of an array, or a field of a record, given by reference to a function of a trusted <c>Declare</c>, called in the process that runs the program,
/// is given where it is in the array or the record, given to the call itself or through <c>ByRef</c> parameters of the program: the function and code of the
/// program it runs see one array, as in MS-VBA. Each program runs in both engines. The library is a stand-in that reads and writes at the addresses it is
/// given; no native library is loaded.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.2.3.5 External Procedure Declaration")]
public sealed class DeclareElementAddressTests
{
    private const string Library = "standin";

    private static string Program(string[] declarations, params string[] main)
        => string.Join("\r\n",
            [$"Private Declare PtrSafe Sub Visit Lib \"{Library}\" (ByRef First As Any, ByRef Second As Any)", .. declarations, "Public Sub Main()", .. main, "End Sub"])
            + "\r\n";

    // what the function is given: the two addresses, and what runs a Sub of the program, as a callback does.
    private sealed record class Visit(IntPtr First, IntPtr Second, Action<string> Run);

    // the program run in each engine, during being what the function does: what the program prints. The function is called by compiled code where compiled
    // says so.
    private static async Task AssertBothAsync(string program, string expected, Action<Visit> during, bool compiled = true)
    {
        CompiledExecutionTests.RequirePayloads();
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var host = new StandInHost();
            var observed = string.Empty;
            long made = 0;
            using var running = CompiledExecution.Running(engine);
            await InspectAsync([], program, async (provider, _, runAgain) =>
            {
                host.During = (first, second) => during(new Visit(first, second, name => Call(provider, name)));
                observed = Observed(await runAgain());
                made = CompiledExecutionTests.ByName(provider).GetValueOrDefault("Main")?.Body?.NativeCallsMade ?? 0;
            }, libraries: new WorkspaceLibraries([], new InMemoryLibrarySource(), Outside: MachineExternal.World, InProcessLibraries: host), engine: engine,
                environment: profile => profile with
                {
                    Is64Bit = Environment.Is64BitProcess,
                    Policy = new SdkExecutionPolicyOptions { LibraryImports = new SdkLibraryImportsRuleOptions { TrustedLibraries = [Library] } }.ToPolicy(),
                });

            StringAssert.Contains(observed, $"| {expected} |", $"{engine}");
            Assert.IsGreaterThan(0, host.Visits, $"{engine}: the function was not given two addresses");
            if (compiled && engine is VBExecutionEngine.Compiled && !CompiledExecution.HandsOverAtRandom)
            {
                Assert.IsGreaterThan(0L, made, "compiled code did not make the call");
            }
        }
    }

    // a Sub of the program run from inside the function.
    private static void Call(EnvironmentSessionProvider provider, string name)
    {
        var session = (RuntimeSession)provider.Session;
        Assert.IsTrue(session.Symbols.TryResolveValue("Program", GlobalSymbols.UnresolvedSymbol, out var module));
        Assert.IsTrue(session.Symbols.TryResolveValue(name, module!, out var member));
        _ = session.Callables!.ForMember((VBTypeMemberSymbol)member!).Call(session.Symbols.Resolver, []);
    }

    // an element the callback assigned is what it assigned once the function returned, which wrote another one; and the function reads what the callback
    // assigned, past the element it was given.
    [TestMethod]
    public async Task WhatACallbackAssigns_StaysAssigned_AndTheFunctionReadsIt()
    {
        var read = new List<int>();
        await AssertBothAsync(
            Program(["Private A(0 To 3) As Long", "Public Sub Assign()", "    A(3) = 9", "End Sub"],
                "    A(3) = 1",
                "    Visit A(1), A(2)",
                "    Debug.Print A(0) & \" \" & A(1) & \" \" & A(2) & \" \" & A(3)"),
            "0 0 7 9",
            visit =>
            {
                visit.Run("Assign");
                read.Add(Marshal.ReadInt32(visit.First, 2 * sizeof(int)));
                Marshal.WriteInt32(visit.Second, 7);
            });
        CollectionAssert.AreEqual(new[] { 9, 9 }, read);
    }

    // two elements of one array, the last one included, are as far apart as they are in the array, whatever the type of number: the function copies one to
    // the other.
    [TestMethod]
    [DataRow("Byte", 1, "200")]
    [DataRow("Integer", 2, "-300")]
    [DataRow("Boolean", 2, "-1")]
    [DataRow("Long", 4, "70000")]
    [DataRow("LongLong", 8, "-70000")]
    [DataRow("LongPtr", 0, "5")]
    [DataRow("Single", 4, "1.5")]
    [DataRow("Double", 8, "-2.25")]
    [DataRow("Currency", 8, "1.2345")]
    [DataRow("Date", 8, "2.5")]
    public async Task TwoElementsOfOneArray_AreInTheArray(string type, int width, string value)
    {
        var wide = width == 0 ? IntPtr.Size : width;
        var apart = new List<long>();
        await AssertBothAsync(
            Program([],
                $"    Dim A(0 To 3) As {type}",
                $"    A(1) = {value}",
                "    Visit A(1), A(3)",
                "    Debug.Print CDbl(A(0)) & \" \" & CDbl(A(1)) & \" \" & CDbl(A(2)) & \" \" & CDbl(A(3))"),
            $"0 {value} 0 {value}",
            visit =>
            {
                apart.Add(visit.Second - visit.First);
                for (var at = 0; at < wide; at++)
                {
                    Marshal.WriteByte(visit.Second, at, Marshal.ReadByte(visit.First, at));
                }
            });
        CollectionAssert.AreEqual(new[] { 2L * wide, 2L * wide }, apart);
    }

    // a function that has a BOOL of its own leaves 1 in a Boolean, which is True, -1, to both engines.
    [TestMethod]
    public async Task ABooleanTheFunctionLeaves1In_IsTrue()
        => await AssertBothAsync(
            Program([],
                "    Dim F(0 To 2) As Boolean",
                "    Visit F(1), F(2)",
                "    Debug.Print CInt(F(0)) & \" \" & CInt(F(1)) & \" \" & (F(1) = True) & \" \" & CInt(F(2))"),
            "0 -1 True 0",
            visit => Marshal.WriteInt16(visit.First, 1));

    // the garbage collector moves an array to compact memory, but not while the function has its address.
    [TestMethod]
    public async Task AnArrayTheFunctionHasTheAddressOf_DoesNotMove()
        => await AssertBothAsync(
            Program([],
                "    Dim A() As Long, B() As Long",
                "    ReDim A(0 To 99)",
                "    A(0) = 5",
                "    ReDim B(0 To 99)",
                "    B(0) = 6",
                "    Visit A(1), B(1)",
                "    Debug.Print A(0) & \" \" & A(1) & \" \" & B(0) & \" \" & B(1)"),
            "5 7 6 8",
            visit =>
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                Marshal.WriteInt32(visit.First, 7);
                Marshal.WriteInt32(visit.Second, 8);
            });

    // a callback that gives the variable another array, or raises an error, leaves the function the elements it was given.
    [TestMethod]
    [DataRow("ReDim A(0 To 0)")]
    [DataRow("Erase A")]
    [DataRow("Err.Raise 5")]
    public async Task AnArrayACallbackReplaces_IsStillTheFunctions(string callback)
    {
        var read = new List<int>();
        await AssertBothAsync(
            Program(["Private A() As Long", "Public Sub Replace()", $"    {callback}", "End Sub"],
                "    ReDim A(0 To 99)",
                "    A(98) = 5",
                "    A(99) = 6",
                "    Visit A(98), A(99)",
                "    Debug.Print \"returned\""),
            "returned",
            visit =>
            {
                visit.Run("Replace");
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                read.Add(Marshal.ReadInt32(visit.First));
                read.Add(Marshal.ReadInt32(visit.Second));
                Marshal.WriteInt32(visit.Second, 7);
            });
        CollectionAssert.AreEqual(new[] { 5, 6, 5, 6 }, read);
    }

    // an element that is a record, and a field of another one, are in one array: records of numbers alone are laid out in it as MS-VBA lays them out. The
    // interpreter makes the call.
    [TestMethod]
    public async Task ARecordOfNumbers_AndAFieldOfAnother_AreInTheArray()
    {
        var apart = new List<long>();
        await AssertBothAsync(
            Program(["Private Type Item", "    N As Long", "    F As Boolean", "    P As Long", "End Type", "Private A(0 To 2) As Item",
                "Public Sub Assign()", "    A(2).N = 9", "End Sub"],
                "    Visit A(0), A(1).P",
                "    Debug.Print A(0).N & \" \" & CInt(A(0).F) & \" \" & A(1).N & \" \" & A(1).P & \" \" & A(2).N"),
            "1 -1 2 3 9",
            visit =>
            {
                visit.Run("Assign");
                apart.Add(visit.Second - visit.First);
                Marshal.WriteInt32(visit.First, 1);
                Marshal.WriteInt16(visit.First, 4, 1);
                Marshal.WriteInt32(visit.First, 12, 2);
                Marshal.WriteInt32(visit.Second, 3);
            }, compiled: false);
        CollectionAssert.AreEqual(new[] { 20L, 20L }, apart);
    }

    private const string Item = "Private Type Item\r\n    X As Long\r\n    Y As Long\r\nEnd Type";

    // the program run in both engines, the function given two places apart bytes from each other and writing 5 in the first Long and 7 in the one 4 bytes after
    // it. The interpreter makes the call: a parameter given an element or a field is one it reads.
    private static async Task AssertWrittenInPlaceAsync(string[] declarations, string[] main, int apart, string expected)
    {
        var found = new List<long>();
        await AssertBothAsync(Program(declarations, main), expected,
            visit =>
            {
                found.Add(visit.Second - visit.First);
                Marshal.WriteInt32(visit.First, 5);
                Marshal.WriteInt32(visit.First, sizeof(int), 7);
            }, compiled: false);
        CollectionAssert.AreEqual(new long[] { apart, apart }, found);
    }

    // MS-VBAL §5.3.1.11: a ByRef parameter given an element is the element, through one procedure or two, given to As Any or to a parameter of its type.
    [TestMethod]
    [DataRow("Private Sub Hand(ByRef F As Long, ByRef S As Long)\r\n    Visit F, S\r\nEnd Sub", DisplayName = "one procedure")]
    [DataRow("Private Sub Hand(ByRef F As Long, ByRef S As Long)\r\n    Again F, S\r\nEnd Sub\r\n"
        + "Private Sub Again(ByRef F As Long, ByRef S As Long)\r\n    Visit F, S\r\nEnd Sub", DisplayName = "two procedures")]
    [DataRow("Private Declare PtrSafe Sub VisitLongs Lib \"standin\" (ByRef First As Long, ByRef Second As Long)\r\n"
        + "Private Sub Hand(ByRef F As Long, ByRef S As Long)\r\n    VisitLongs F, S\r\nEnd Sub", DisplayName = "to a Long")]
    public async Task AnElementHandedOnByRef_IsInTheArray(string hand)
        => await AssertWrittenInPlaceAsync([hand],
            ["    Dim A(0 To 3) As Long", "    Hand A(1), A(3)", "    Debug.Print A(0) & \" \" & A(1) & \" \" & A(2) & \" \" & A(3)"],
            apart: 8, "0 5 7 0");

    [TestMethod]
    public async Task AnElementHandedOn_AndOneGivenDirectly_AreInOneArray()
        => await AssertWrittenInPlaceAsync(["Private A(0 To 3) As Long", "Private Sub Hand(ByRef F As Long)", "    Visit F, A(3)", "End Sub"],
            ["    Hand A(1)", "    Debug.Print A(0) & \" \" & A(1) & \" \" & A(2) & \" \" & A(3)"],
            apart: 8, "0 5 7 0");

    // the field is where it is in its element, and what is after it is the next element.
    [TestMethod]
    public async Task AFieldOfAnElementHandedOn_IsInTheElement()
        => await AssertWrittenInPlaceAsync([Item, "Private Sub Hand(ByRef F As Long, ByRef S As Long)", "    Visit F, S", "End Sub"],
            ["    Dim R(0 To 2) As Item", "    Hand R(1).Y, R(2).X", "    Debug.Print R(1).X & \" \" & R(1).Y & \" \" & R(2).X & \" \" & R(2).Y"],
            apart: 4, "0 5 7 0");

    // a place in a record and the record itself, or another place in it, given to one call are in the variable, whichever way each is given: what the function
    // writes through one is not undone by the other.
    [TestMethod]
    [DataRow("Private Sub Hand(ByRef F As Long, ByRef S As Long)\r\n    Visit F, S\r\nEnd Sub", "Hand R.X, R.Y", 4, DisplayName = "two fields handed on")]
    [DataRow("Private Sub Hand(ByRef F As Long)\r\n    Visit F, R\r\nEnd Sub", "Hand R.X", 0, DisplayName = "a field handed on, and the record")]
    [DataRow("Private Sub Hand(ByRef F As Long)\r\n    Visit F, R.Y\r\nEnd Sub", "Hand R.X", 4, DisplayName = "a field handed on, and one given directly")]
    [DataRow("", "Visit R.X, R", 0, DisplayName = "a field given directly, and the record")]
    public async Task AFieldOfARecordVariable_IsInTheRecord(string hand, string call, int apart)
        => await AssertWrittenInPlaceAsync([Item, "Private R As Item", hand], [$"    {call}", "    Debug.Print R.X & \" \" & R.Y"], apart, "5 7");

    // a ByRef parameter that is a record names an element of an array: a field of it is in the array, as the parameter itself is.
    [TestMethod]
    [DataRow("    Visit P.Y, P", DisplayName = "named in full")]
    [DataRow("    With P\r\n        Visit .Y, P\r\n    End With", DisplayName = "through a With block")]
    public async Task AFieldOfAParameterThatIsAnElement_IsInTheArray(string visit)
        => await AssertWrittenInPlaceAsync([Item, "Private Sub Hand(ByRef P As Item)", visit, "End Sub"],
            ["    Dim R(0 To 2) As Item", "    Hand R(1)", "    Debug.Print R(1).X & \" \" & R(1).Y & \" \" & R(2).X & \" \" & R(2).Y"],
            apart: -4, "0 5 7 0");

    // what an array does not hold as the bytes MS-VBA has is passed in a copy: an element of an array inside a record, a String, a record that holds one, and a
    // Variant's value.
    [TestMethod]
    [DataRow("R.A(1), S(0)", NativeSlot.Record, NativeSlot.AnsiBstr)]
    [DataRow("N(0), V(0)", NativeSlot.Record, NativeSlot.Int32)]
    public async Task AnElementNotHeldAsMsVbaHoldsIt_IsPassedInACopy(string arguments, NativeSlot first, NativeSlot second)
    {
        CompiledExecutionTests.RequirePayloads();
        var program = Program(["Private Type Box", "    A(0 To 1) As Long", "End Type", "Private Type Named", "    N As Long", "    T As String", "End Type"],
            "    Dim R As Box, S(0 To 1) As String, N(0 To 1) As Named, V(0 To 1) As Variant",
            "    V(0) = 70000",
            $"    Visit {arguments}");
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var host = new StandInHost();
            using var running = CompiledExecution.Running(engine);
            await InspectAsync([], program, (_, _, _) => Task.CompletedTask,
                libraries: new WorkspaceLibraries([], new InMemoryLibrarySource(), Outside: MachineExternal.World, InProcessLibraries: host), engine: engine,
                environment: profile => profile with
                {
                    Is64Bit = Environment.Is64BitProcess,
                    Policy = new SdkExecutionPolicyOptions { LibraryImports = new SdkLibraryImportsRuleOptions { TrustedLibraries = [Library] } }.ToPolicy(),
                });
            CollectionAssert.AreEqual(new[] { first, second }, host.Slots, $"{engine}");
        }
    }

    // an array whose element was given is the garbage collector's to free once the call is over.
    [TestMethod]
    public void AReleasedElement_KeepsNoArray()
    {
        var bytes = PinAndRelease();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
        Assert.IsFalse(bytes.IsAlive);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference PinAndRelease()
    {
        var cell = (BlockBytesCell)new VBFixedSizeArrayValue([(0, 3)], VBLongType.TypeInfo).CellAt(1)!;
        var element = new PinnedElement(cell.Block, cell.Offset, cell.Encoding);
        element.Release();
        return new WeakReference(cell.Block.Bytes);
    }

    // the library, called by either engine: what the function does is During, once there is one, given two addresses.
    private sealed class StandInHost : INativeLibraryHost
    {
        public Action<IntPtr, IntPtr>? During { get; set; }

        public int Visits { get; private set; }

        // how the interpreter passed the arguments of its last call.
        public NativeSlot[] Slots { get; private set; } = [];

        public NativeCallResult Call(NativeCallParams call)
        {
            Slots = [.. call.Arguments.Select(argument => argument.Slot)];
            Enter(AddressIn(call.Arguments[0]), AddressIn(call.Arguments[1]));
            return new NativeCallResult { Lookup = NativeLookup.Found };
        }

        public NativeFunction? TryBind(string library, string entryPoint, NativeSlot returns, NativeSlot[] takes) => new(0, returns, takes, Thunk);

        private long Thunk(IntPtr function, ref long words, out int lastError)
        {
            lastError = 0;
            Enter((IntPtr)words, (IntPtr)Unsafe.Add(ref words, 1));
            return 0;
        }

        private void Enter(IntPtr first, IntPtr second)
        {
            if (During is { } during && first != 0 && second != 0)
            {
                Visits++;
                during(first, second);
            }
        }

        // the address an argument is; 0 for one passed as anything else, which has none here.
        private static IntPtr AddressIn(NativeArgument argument)
            => argument is { Slot: NativeSlot.Pointer, ByReference: false }
                ? (IntPtr)(long)ExternalValues.FromWire(argument.Value, _ => throw new InvalidOperationException("no object is passed"))!
                : 0;
    }
}
