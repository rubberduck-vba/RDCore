using RDCore.External.Native;
using RDCore.External.Protocol;
using RDCore.Runtime.Compiled;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Server.Configuration;
using RDCore.Tests.Runtime.Libraries;
using static RDCore.Tests.Cli.CompiledDirectCallTests;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A <c>Variant</c> written <c>ByVal</c> for an <c>As Any</c> parameter gives the library the value the <c>Variant</c> holds (RD-VBAL §5.2.3.5; MS-VBA gives
/// its type number, which RDC11061 says). The library is a stand-in that keeps what it is given; no native library is loaded.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.2.3.5 External Procedure Declaration")]
public sealed class DeclareByValVariantTests
{
    private const string Library = "standin";

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, "5&", NativeSlot.Int32, ExternalValueKind.Long, "5", DisplayName = "interpreter: a Long")]
    [DataRow(VBExecutionEngine.Compiled, "5&", NativeSlot.Int32, ExternalValueKind.Long, "5", DisplayName = "compiled: a Long")]
    [DataRow(VBExecutionEngine.Interpreter, "2.5", NativeSlot.Int64, ExternalValueKind.LongLong, "4612811918334230528", DisplayName = "interpreter: a Double")]
    [DataRow(VBExecutionEngine.Compiled, "2.5", NativeSlot.Int64, ExternalValueKind.LongLong, "4612811918334230528", DisplayName = "compiled: a Double")]
    [DataRow(VBExecutionEngine.Interpreter, "\"quack\"", NativeSlot.AnsiBuffer, ExternalValueKind.String, "quack", DisplayName = "interpreter: a String")]
    [DataRow(VBExecutionEngine.Compiled, "\"quack\"", NativeSlot.AnsiBuffer, ExternalValueKind.String, "quack", DisplayName = "compiled: a String")]
    public async Task AVariantWrittenByVal_ToAnAsAnyParameter_GivesTheLibraryItsValue(
        VBExecutionEngine engine, string literal, NativeSlot slot, ExternalValueKind kind, string text)
    {
        if (engine == VBExecutionEngine.Compiled)
        {
            CompiledExecutionTests.RequirePayloads();
        }

        var source = Program(
            $"Private Declare PtrSafe Sub Take Lib \"{Library}\" (A As Any)",
            "Public Sub Main()",
            "    Dim v As Variant",
            $"    v = {literal}",
            "    Take ByVal v",
            "    Debug.Print \"done\"",
            "End Sub");
        var host = new KeepingHost();
        var libraries = new WorkspaceLibraries([], new InMemoryLibrarySource(), Outside: MachineExternal.World, InProcessLibraries: host);
        var imports = new SdkLibraryImportsRuleOptions { TrustedLibraries = [Library] };
        var observed = string.Empty;

        using var running = CompiledExecution.Running(engine);
        await InspectAsync([], source, (_, run, _) =>
        {
            observed = Observed(run);
            return Task.CompletedTask;
        }, libraries: libraries, engine: engine, environment: profile => profile with
        {
            Is64Bit = Environment.Is64BitProcess,
            Policy = new SdkExecutionPolicyOptions { LibraryImports = imports }.ToPolicy(),
        });

        StringAssert.Contains(observed, "| done |");
        Assert.IsNotNull(host.Taken, "the library was not called");
        Assert.AreEqual((slot, false, kind, text), (host.Taken.Slot, host.Taken.ByReference, host.Taken.Value.Kind, host.Taken.Value.Text));
    }

    private sealed class KeepingHost : INativeLibraryHost
    {
        public NativeArgument? Taken { get; private set; }

        public NativeCallResult Call(NativeCallParams call)
        {
            Taken = call.Arguments.Single();
            return new NativeCallResult { Lookup = NativeLookup.Found };
        }
    }
}
