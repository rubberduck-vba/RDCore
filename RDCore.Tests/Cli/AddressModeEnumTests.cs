using NSubstitute;
using RDCore.Runtime.Compiled;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.Memory;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;

namespace RDCore.Tests.Cli;

/// <summary>
/// In address mode, a variable declared as an <c>Enum</c> is where native code reads and writes it, as the <c>Long</c> it is, wherever it is held and
/// wherever the <c>Enum</c> is declared: <c>VarPtr</c> of it is the process's address, though the variable was made before the session entered the mode.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.2.3.4 Enum Declarations")]
public sealed class AddressModeEnumTests
{
    // each holder has a Set, an Addr and a Get procedure, and is given its value before address mode.
    private static readonly (string Holder, int Value)[] Holders =
        [("Module", 2), ("Static", 2), ("Other", 5), ("Library", 3), ("ByRef", 2), ("Element", 2), ("Field", 2)];

    private static readonly string Palette = ModuleWorkspace.StandardModule("Palette", "Public Enum Tint\r\n    Pale = 4\r\n    Deep\r\nEnd Enum");

    private static readonly string Program = string.Join("\r\n",
        "Attribute VB_Name = \"Program\"", "Option Explicit",
        "Public Enum Shade", "    Light = 1", "    Dark", "End Enum",
        "Private Type Rec", "    Pad As Byte", "    X As Shade", "End Type",
        "Private m As Shade", "Private o As Tint", "Private d As VbDayOfWeek", "Private b As Shade", "Private a(0 To 3) As Shade", "Private r As Rec",
        "Private Function Held(ByVal op As Long) As LongLong",
        "    Static s As Shade", "    If op = 0 Then s = Dark", "    If op = 1 Then Held = VarPtr(s)", "    If op = 2 Then Held = s", "End Function",
        "Private Function AddrOf(ByRef v As Shade) As LongLong", "    AddrOf = VarPtr(v)", "End Function",
        "Public Sub SetModule()", "    m = Dark", "End Sub",
        "Public Function AddrModule() As LongLong", "    AddrModule = VarPtr(m)", "End Function",
        "Public Function GetModule() As Long", "    GetModule = m", "End Function",
        "Public Sub SetStatic()", "    Held 0", "End Sub",
        "Public Function AddrStatic() As LongLong", "    AddrStatic = Held(1)", "End Function",
        "Public Function GetStatic() As Long", "    GetStatic = CLng(Held(2))", "End Function",
        "Public Sub SetOther()", "    o = Deep", "End Sub",
        "Public Function AddrOther() As LongLong", "    AddrOther = VarPtr(o)", "End Function",
        "Public Function GetOther() As Long", "    GetOther = o", "End Function",
        "Public Sub SetLibrary()", "    d = vbTuesday", "End Sub",
        "Public Function AddrLibrary() As LongLong", "    AddrLibrary = VarPtr(d)", "End Function",
        "Public Function GetLibrary() As Long", "    GetLibrary = d", "End Function",
        "Public Sub SetByRef()", "    b = Dark", "End Sub",
        "Public Function AddrByRef() As LongLong", "    AddrByRef = AddrOf(b)", "End Function",
        "Public Function GetByRef() As Long", "    GetByRef = b", "End Function",
        "Public Sub SetElement()", "    a(1) = Dark", "End Sub",
        "Public Function AddrElement() As LongLong", "    AddrElement = VarPtr(a(1))", "End Function",
        "Public Function GetElement() As Long", "    GetElement = a(1)", "End Function",
        "Public Sub SetField()", "    r.X = Dark", "End Sub",
        "Public Function AddrField() As LongLong", "    AddrField = VarPtr(r.X)", "End Function",
        "Public Function GetField() As Long", "    GetField = r.X", "End Function") + "\r\n";

    // the test plays native code between the two syncs, as a call of a Declare does, and only at an address that is not the session's own: that one would be
    // a wild pointer.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AnEnumVariable_IsTheOneNativeCodeReadsAndWrites(VBExecutionEngine engine)
    {
        if (engine is VBExecutionEngine.Compiled)
        {
            CompiledExecutionTests.RequirePayloads();
        }

        await ModuleWorkspace.InspectAsync([], Program, (provider, _, _) =>
        {
            var pipeline = RuntimeExecutionPipeline.Create(provider.Session, provider.Image, Substitute.For<IErrorDetailsRecorder>());
            var storage = (SessionStorage)provider.Session.Storage;
            foreach (var (holder, _) in Holders)
            {
                _ = Run($"Set{holder}");
            }

            ((SessionSymbols)provider.Session.Symbols).EnterAddressMode();

            Assert.AreEqual(
                string.Join("\n", Holders.Select(one => $"{one.Holder}: {one.Value}|-9")),
                string.Join("\n", Holders.Select(one => $"{one.Holder}: {Exchanged(one.Holder)}")));
            if (engine is VBExecutionEngine.Compiled)
            {
                Assert.IsNotNull(CompiledExecutionTests.ByName(provider)["GetModule"].Body, "GetModule is compiled");
            }

            return Task.CompletedTask;

            // what native code reads of the holder, and what the program reads of it once native code wrote -9 there.
            string Exchanged(string holder)
            {
                var at = new MemoryAddress(((VBRuntimeValue<long>)Run($"Addr{holder}").RuntimeValue).Value);
                if (storage.TryGetProcessAddress(at, out var pointer) ? pointer != at.Value : storage.TryRead(at, out _))
                {
                    return "the session's own address";
                }

                var bytes = new byte[sizeof(int)];
                storage.SyncBeforeNative();
                Assert.IsTrue(ProcessAddressSpace.Instance.TryReadRange(at, bytes), holder);
                Assert.IsTrue(ProcessAddressSpace.Instance.TryWriteRange(at, BitConverter.GetBytes(-9)), holder);
                storage.SyncAfterNative();
                return $"{BitConverter.ToInt32(bytes)}|{((VBRuntimeValue<int>)Run($"Get{holder}").RuntimeValue).Value}";
            }

            VBTypedValue Run(string name)
            {
                Assert.IsTrue(provider.Session.Symbols.TryResolveValue("Program", GlobalSymbols.UnresolvedSymbol, out var module));
                Assert.IsTrue(provider.Session.Symbols.TryResolveValue(name, module!, out var entry), name);
                var outcome = pipeline.RunProgram((VBTypeMemberSymbol)entry!, provider.Session.Symbols.Resolver, []);
                Assert.IsTrue(outcome.IsSuccess, $"{name}: {outcome.ErrorInfo?.Description}");
                return outcome.Result!;
            }
        }, engine: engine, modules: [("Palette", Palette)]);
    }
}
