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

namespace RDCore.Tests.Cli;

/// <summary>
/// In address mode, the address <c>VarPtr</c> gives of a variable of a scalar type is one of native memory, where native code reads what the program
/// wrote, once it is brought up to date before native code runs (<see cref="SessionStorage.SyncBeforeNative"/>), and where the program reads what native
/// code wrote, once it is read back (<see cref="SessionStorage.SyncAfterNative"/>). Outside address mode the same program computes the same results.
/// </summary>
[TestClass]
public sealed class AddressModeSlotTests
{
    private static VBTypeMemberSymbol Entry(EnvironmentSessionProvider provider, string name)
    {
        Assert.IsTrue(provider.Session.Symbols.TryResolveValue("Program", GlobalSymbols.UnresolvedSymbol, out var module));
        Assert.IsTrue(provider.Session.Symbols.TryResolveValue(name, module!, out var entry));
        return (VBTypeMemberSymbol)entry!;
    }

    private static string Program(params string[] body) => "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\n" + string.Join("\r\n", body) + "\r\n";

    // runs each entry in turn in one session, in address mode or not, and gives what each returned; between two, what the test does with the session.
    private static async Task RunAsync(string program, bool addressMode, Func<Func<string, VBTypedValue>, EnvironmentSessionProvider, Task> run)
        => await ModuleWorkspace.InspectAsync([], program, async (provider, _, _) =>
        {
            var pipeline = RuntimeExecutionPipeline.Create(provider.Session, provider.Image, Substitute.For<IErrorDetailsRecorder>());
            if (addressMode)
            {
                ((SessionSymbols)provider.Session.Symbols).EnterAddressMode();
            }

            await run(name =>
            {
                var outcome = pipeline.RunProgram(Entry(provider, name), provider.Session.Symbols.Resolver, []);
                Assert.IsTrue(outcome.IsSuccess, $"{name}: {outcome.ErrorInfo?.Description}");
                return outcome.Result!;
            }, provider);
        });

    private static long Long(VBTypedValue value) => ((VBRuntimeValue<long>)value.RuntimeValue).Value;

    private static string Text(VBTypedValue value) => ((VBRuntimeValue<string>)value.RuntimeValue).Value;

    [TestMethod]
    [DataRow("Long", "123456", 4, 123456L, -7L, "-7")]
    [DataRow("Integer", "1234", 2, 1234L, 300L, "300")]
    [DataRow("Byte", "200", 1, 200L, 9L, "9")]
    [DataRow("Boolean", "True", 2, 0xFFFFL, 0L, "0")]
    [DataRow("Single", "1.5", 4, 0x3FC00000L, 0x40100000L, "2.25")]
    [DataRow("Double", "2.5", 8, 0x4004000000000000L, unchecked((long)0xBFC0000000000000UL), "-0.125")]
    [DataRow("Currency", "3.5@", 8, 35000L, 12345L, "1.2345")]
    [DataRow("Date", "CDate(3)", 8, 0x4008000000000000L, 0x4012000000000000L, "4.5")]
    [DataRow("LongLong", "2 ^ 40", 8, 1L << 40, 5L, "5")]
    public async Task AModuleVariable_IsAtItsAddress_ReadAndWrittenThere(string type, string literal, int width, long bits, long written, string read)
        => await RunAsync(Program(
            $"Public v As {type}",
            "Public Function Addr() As LongLong", $"    v = {literal}", "    Addr = VarPtr(v)", "End Function",
            "Public Function Value() As String", "    Value = CStr(CDbl(v))", "End Function"), addressMode: true, (run, provider) =>
        {
            var address = Long(run("Addr"));

            var storage = (SessionStorage)provider.Session.Storage;
            Assert.AreNotEqual(0L, address);
            storage.SyncBeforeNative();
            Span<byte> bytes = stackalloc byte[8];
            Assert.IsTrue(ProcessAddressSpace.Instance.TryReadRange(new MemoryAddress(address), bytes[..width]));
            Assert.AreEqual(bits, BitConverter.ToInt64(bytes), "what the program wrote");

            BitConverter.TryWriteBytes(bytes, written);
            Assert.IsTrue(ProcessAddressSpace.Instance.TryWriteRange(new MemoryAddress(address), bytes[..width]));
            storage.SyncAfterNative();
            Assert.AreEqual(read, Text(run("Value")), "what native code wrote");
            return Task.CompletedTask;
        });

    private static readonly string Locals = Program(
        "Public g As Long",
        "Public Function Spacing() As LongLong", "    Dim a As Byte, b As Byte", "    a = 1", "    Spacing = VarPtr(b) - VarPtr(a)", "End Function",
        "Private Function AddrOf(ByRef p As Long) As LongLong", "    AddrOf = VarPtr(p)", "    p = p + 1", "End Function",
        "Public Function Aliased() As String",
        "    Dim x As Long, before As LongLong", "    x = 41", "    before = AddrOf(x)",
        "    Aliased = CStr(before = VarPtr(x)) & \"|\" & CStr(AddrOf(x) = VarPtr(x)) & \"|\" & CStr(AddrOf(g) = VarPtr(g)) & \"|\" & CStr(x)",
        "End Function",
        "Public Function Distinct(ByVal n As Long, ByVal outer As LongLong) As Boolean",
        "    Dim x As Long",
        "    If n = 0 Then Distinct = (VarPtr(x) <> outer) Else Distinct = Distinct(n - 1, VarPtr(x)) And VarPtr(x) <> outer",
        "End Function",
        "Public Function Deep() As Boolean", "    Deep = Distinct(5, 0)", "End Function",
        "Public Function Mix() As String",
        "    Dim i As Integer, d As Double, b As Boolean, c As Currency, s As Single, l As Long",
        "    For i = 1 To 4", "        d = d + i / 4", "        c = c + 0.0001@ * i", "        s = s * 2 + i", "        l = l + Fact(i)", "        b = Not b", "    Next",
        "    g = l", "    AddrOf l",
        "    Mix = CStr(d) & \"|\" & CStr(c) & \"|\" & CStr(s) & \"|\" & CStr(l) & \"|\" & CStr(b) & \"|\" & CStr(g) & \"|\" & CStr(i)",
        "End Function",
        "Private Function Fact(ByVal n As Long) As Long", "    If n <= 1 Then Fact = 1 Else Fact = n * Fact(n - 1)", "End Function");

    [TestMethod]
    public async Task TwoLocals_AreAtDifferentAddresses()
        => await RunAsync(Locals, addressMode: true, (run, _) =>
        {
            Assert.AreNotEqual(0L, Long(run("Spacing")));
            return Task.CompletedTask;
        });

    // a ByRef parameter is a second name for the caller's variable: its address, whichever name is asked first, and what the callee writes.
    [TestMethod]
    [DataRow(true, DisplayName = "address mode")]
    [DataRow(false, DisplayName = "session addresses")]
    public async Task AByRefParameter_HasTheAddressOfTheCallersVariable(bool addressMode)
        => await RunAsync(Locals, addressMode, (run, _) =>
        {
            Assert.AreEqual("True|True|True|43", Text(run("Aliased")));
            return Task.CompletedTask;
        });

    // each activation of a recursive procedure has its own variables, at addresses of their own.
    [TestMethod]
    public async Task EachActivation_HasItsOwnAddresses()
        => await RunAsync(Locals, addressMode: true, (run, _) =>
        {
            Assert.AreEqual(-1, ((VBRuntimeBooleanValue)run("Deep").RuntimeValue).StoredValue);
            return Task.CompletedTask;
        });

    [TestMethod]
    public async Task AProgram_ComputesTheSame_InAddressModeOrNot()
    {
        string? inside = null, outside = null;
        await RunAsync(Locals, addressMode: true, (run, _) => Task.FromResult(inside = Text(run("Mix"))));
        await RunAsync(Locals, addressMode: false, (run, _) => Task.FromResult(outside = Text(run("Mix"))));

        Assert.AreEqual(outside, inside);
        Assert.AreEqual("2.5|0.001|26|34|False|33|5", inside);
    }
}
