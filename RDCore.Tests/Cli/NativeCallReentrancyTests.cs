using RDCore.External.Native;
using RDCore.External.Protocol;
using RDCore.Runtime.Compiled;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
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
/// A function of a trusted <c>Declare</c> may run code of the program while it runs, which may make the very same call again: each call keeps its own
/// arguments, as in MS-VBA. The library is a stand-in that runs the program's procedure from inside the call; no native library is loaded.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.2.3.5 External Procedure Declaration")]
public sealed class NativeCallReentrancyTests
{
    private const string Library = "standin";

    private static readonly string Source = string.Join("\r\n",
    [
        $"Private Declare PtrSafe Function Enter Lib \"{Library}\" (ByRef Into As Long, ByVal Text As String, ByRef Items As Any, ByVal N As Long) As Long",
        "Public Sub Main()",
        "    Dim I As Long",
        "    For I = 1 To 3",
        "        Outer 2",
        "    Next",
        "End Sub",
        "Public Sub Outer(ByVal N As Long)",
        "    Dim A As Long, S As String, B(0 To 3) As Long, R As Long",
        "    A = N * 10",
        "    S = \"abc\"",
        "    B(0) = N",
        "    R = Enter(A, S, B(0), N)",
        "    Debug.Print N & \" \" & A & \" \" & S & \" \" & B(0) & \" \" & R",
        "End Sub",
    ]) + "\r\n";

    [TestMethod]
    public async Task ACallMadeWhileTheSameCallRuns_LeavesItsArgumentsApart()
    {
        CompiledExecutionTests.RequirePayloads();
        var host = new StandInHost();
        var libraries = new WorkspaceLibraries([], new InMemoryLibrarySource(), Outside: MachineExternal.World, InProcessLibraries: host);
        var imports = new SdkLibraryImportsRuleOptions { TrustedLibraries = [Library] };
        var succeeded = new List<bool>();
        var observed = string.Empty;
        var binds = 0;
        CompilationResult? outer = null;

        using var running = CompiledExecution.Running(VBExecutionEngine.Compiled);
        await InspectAsync([], Source, async (provider, _, runAgain) =>
        {
            host.During = n => succeeded.Add(CallOuter(provider, n));
            host.Binds = 0;
            observed = Observed(await runAgain());
            binds = host.Binds;
            outer = CompiledExecutionTests.ByName(provider).GetValueOrDefault("Outer");
        }, libraries: libraries, engine: VBExecutionEngine.Compiled, environment: profile => profile with
        {
            Is64Bit = Environment.Is64BitProcess,
            Policy = new SdkExecutionPolicyOptions { LibraryImports = imports }.ToPolicy(),
        });

        const string Once = "0 1 Abc 100 0 ; 1 12 Bbc 101 1 ; 2 23 Cbc 102 2";
        StringAssert.Contains(observed, $"| {Once} ; {Once} ; {Once} |");
        Assert.HasCount(6, succeeded);
        Assert.IsTrue(succeeded.All(ok => ok));
        Assert.IsNotNull(outer?.Body, "Outer was not compiled");

        // under the random walk-back an activation may be handed to the interpreter before any call, which is what that run is for.
        if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.IsGreaterThan(0, outer.Body.NativeCallsMade);

            // a site for each depth, not one for each nested call.
            Assert.IsLessThanOrEqualTo(3, binds);
        }
    }

    // Outer called from inside the function, through the running program's own bindings, as a callback or an event raised by a message pump calls it.
    private static bool CallOuter(EnvironmentSessionProvider provider, int n)
    {
        var session = (RuntimeSession)provider.Session;
        if (!session.Symbols.TryResolveValue("Program", GlobalSymbols.UnresolvedSymbol, out var module)
            || !session.Symbols.TryResolveValue("Outer", module!, out var outer))
        {
            return false;
        }

        return session.Callables!.ForMember((VBTypeMemberSymbol)outer!).Call(session.Symbols.Resolver, [new VBLongValue(n).RuntimeValue]).IsSuccess;
    }

    private sealed class StandInHost : INativeLibraryHost
    {
        public Action<int>? During { get; set; }

        public int Binds { get; set; }

        public NativeCallResult Call(NativeCallParams call) => throw new InvalidOperationException("compiled code makes every call of this test");

        public NativeFunction? TryBind(string library, string entryPoint, NativeSlot returns, NativeSlot[] takes)
        {
            Binds++;
            return new NativeFunction(0, returns, takes, Enter);
        }

        // the arguments are read first, as a native function's are loaded, then the program runs, then the function writes through its pointers.
        private long Enter(IntPtr function, ref long words, out int lastError)
        {
            var into = (IntPtr)words;
            var text = (IntPtr)Unsafe.Add(ref words, 1);
            var items = (IntPtr)Unsafe.Add(ref words, 2);
            var n = (int)Unsafe.Add(ref words, 3);
            if (n > 0)
            {
                During?.Invoke(n - 1);
            }

            Marshal.WriteInt32(into, Marshal.ReadInt32(into) + n + 1);
            Marshal.WriteByte(text, (byte)('A' + n));
            Marshal.WriteInt32(items, Marshal.ReadInt32(items) + 100);
            lastError = 0;
            return n;
        }
    }
}
