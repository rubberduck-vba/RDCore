using RDCore.External;
using RDCore.External.Automation;
using RDCore.External.Native;
using RDCore.External.Protocol;
using RDCore.Runtime.Compiled;
using RDCore.Runtime.Execution.External.Native;
using RDCore.Runtime.LanguageCore.Instructions;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Semantics;
using RDCore.SDK.Server.Configuration;
using RDCore.Tests.Runtime.Libraries;
using System.Globalization;
using System.Runtime.CompilerServices;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// What a <c>Declare</c>'s <c>As Any</c> parameter is given by value, written <c>ByVal</c> in the call or in the declaration: a floating-point number is given
/// as an integer of the same bits, and a value that is no number, no text and no address is error 50004. Each program runs in both engines, with its library
/// in the external host and in the process that runs the program.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.2.3.5 External Procedure Declaration")]
public sealed class DeclareByValueAsAnyTests
{
    private const string Library = "standin";

    // a library that notes each argument as the native type it is passed as and its bits, as a call describes it or in the words compiled code passes.
    private sealed class StandInHost : INativeLibraryHost
    {
        public List<string> Given { get; } = [];

        public int CallsOfCompiledCode { get; private set; }

        public NativeCallResult Call(NativeCallParams call)
        {
            foreach (var argument in call.Arguments)
            {
                var value = ExternalValues.FromWire(argument.Value, _ => throw new InvalidOperationException("an object was passed")) switch
                {
                    string text => text,
                    float number => Bits(BitConverter.SingleToUInt32Bits(number)),
                    double number => Bits(BitConverter.DoubleToInt64Bits(number)),
                    var number => Bits(Convert.ToInt64(number, CultureInfo.InvariantCulture)),
                };
                Given.Add($"{argument.Slot} {value}");
            }

            return new NativeCallResult { Lookup = NativeLookup.Found, Written = [.. call.Arguments.Select(_ => new ExternalValue())] };
        }

        public NativeFunction? TryBind(string library, string entryPoint, NativeSlot returns, NativeSlot[] takes)
            => new(0, returns, takes, (IntPtr _, ref long words, out int lastError) =>
            {
                CallsOfCompiledCode++;
                for (var index = 0; index < takes.Length; index++)
                {
                    Given.Add($"{takes[index]} {Bits(Unsafe.Add(ref words, index))}");
                }

                lastError = 0;
                return 0;
            });

        private static string Bits(long bits) => bits.ToString(CultureInfo.InvariantCulture);
    }

    private static readonly (VBExecutionEngine Engine, bool InProcess)[] Runs =
    [
        (VBExecutionEngine.Interpreter, false), (VBExecutionEngine.Compiled, false), (VBExecutionEngine.Interpreter, true), (VBExecutionEngine.Compiled, true),
    ];

    // runs lines in a procedure of their own, with the library in one process or the other: what it printed, and the library's stand-in there.
    private static async Task<(string[] Output, StandInHost Host)> RunAsync(VBExecutionEngine engine, bool inProcess, params string[] lines)
    {
        var (external, trusted) = (new StandInHost(), new StandInHost());
        string[] output = [];
        using var running = CompiledExecution.Running(engine);
        await InspectAsync([], string.Join("\r\n",
            [
                "Attribute VB_Name = \"Program\"",
                $"Private Declare PtrSafe Sub Look Lib \"{Library}\" (A As Any)",
                $"Private Declare PtrSafe Sub Take Lib \"{Library}\" (ByVal A As Any)",
                $"Private Declare PtrSafe Sub TakeSingle Lib \"{Library}\" (ByVal A As Single)",
                $"Private Declare PtrSafe Sub TakeDouble Lib \"{Library}\" (ByVal A As Double)",
                "Public Sub Main()", "Give", "End Sub", "Private Sub Give()", .. lines, "End Sub",
            ]) + "\r\n",
            (_, run, _) =>
            {
                output = [.. run.Output.Select(line => line.Trim())];
                return Task.CompletedTask;
            }, libraries: new WorkspaceLibraries([], new InMemoryLibrarySource(), Outside: ExternalWorld.None with { Libraries = external },
                InProcessLibraries: trusted), engine: engine, environment: profile => profile with
            {
                Is64Bit = Environment.Is64BitProcess,
                Policy = new SdkExecutionPolicyOptions { LibraryImports = new() { TrustedLibraries = inProcess ? [Library] : [] } }.ToPolicy(),
            });

        Assert.IsEmpty((inProcess ? external : trusted).Given, "the library was called in the other process");
        return (output, inProcess ? trusted : external);
    }

    // the bits of 1.5 are those Excel passes in the integer register, and on the stack, for each type.
    [TestMethod]
    [DataRow("Single", "1.5", "Int64 1069547520")]
    [DataRow("Double", "1.5", "Int64 4609434218613702656")]
    [DataRow("Date", "1.5", "Int64 4609434218613702656")]
    [DataRow("Currency", "1.5", "Int64 15000")]
    [DataRow("Long", "5", "Int32 5")]
    [DataRow("Integer", "-2", "Int16 -2")]
    public async Task ANumber_ByValueToAsAny_IsPassedAsAnIntegerOfItsBits(string type, string value, string expected)
    {
        CompiledExecutionTests.RequirePayloads();
        foreach (var (engine, inProcess) in Runs)
        {
            var (_, host) = await RunAsync(engine, inProcess, $"Dim x As {type}", $"x = {value}", "Look ByVal x", "Take x");

            CollectionAssert.AreEqual(new[] { expected, expected }, host.Given, $"{engine}, in process: {inProcess}");
            if (inProcess && engine is VBExecutionEngine.Compiled && !CompiledExecution.HandsOverAtRandom)
            {
                Assert.AreEqual(1, host.CallsOfCompiledCode, "compiled code makes the call whose declaration says ByVal");
            }
        }
    }

    // a parameter declared as a floating-point type takes the number as one, which a calling convention passes in a register of its own.
    [TestMethod]
    public async Task ANumber_ByValueToAFloatingPointParameter_IsPassedAsTheNumber()
    {
        CompiledExecutionTests.RequirePayloads();
        foreach (var (engine, inProcess) in Runs)
        {
            var (_, host) = await RunAsync(engine, inProcess, "Dim s As Single, d As Double", "s = 1.5", "d = 1.5", "TakeSingle s", "TakeDouble d");

            CollectionAssert.AreEqual(new[] { "Single 1069547520", "Double 4609434218613702656" }, host.Given, $"{engine}, in process: {inProcess}");
        }
    }

    // the value a Variant holds is passed as a variable of its type is, Empty and Nothing as a zero as wide as a pointer.
    [TestMethod]
    [DataRow("v = 1.5!", "Int64 1069547520", DisplayName = "a Single")]
    [DataRow("v = 1.5#", "Int64 4609434218613702656", DisplayName = "a Double")]
    [DataRow("v = CDate(1.5)", "Int64 4609434218613702656", DisplayName = "a Date")]
    [DataRow("v = Empty", "Pointer 0", DisplayName = "Empty")]
    [DataRow("Set v = Nothing", "Pointer 0", DisplayName = "Nothing")]
    [DataRow("v = \"abc\"", "AnsiBuffer abc", DisplayName = "a String")]
    public async Task AVariant_ByValueToAsAny_IsPassedAsTheValueItHolds(string assignment, string expected)
    {
        foreach (var (engine, inProcess) in Runs)
        {
            var (_, host) = await RunAsync(engine, inProcess, "Dim v As Variant", assignment, "Look ByVal v", "Take v");

            CollectionAssert.AreEqual(new[] { expected, expected }, host.Given, $"{engine}, in process: {inProcess}");
        }
    }

    // what is no number, no text and no address is a trappable error, whatever holds it, and the function is not called.
    [TestMethod]
    public async Task AValueNoFunctionTakesByValue_IsError50004_AndTheFunctionIsNotCalled()
    {
        string[] calls =
        [
            "Look ByVal n", "Take n", "Look ByVal Null",
            "Look ByVal d", "Take d", "Look ByVal CDec(1)",
            "Look ByVal e", "Take e", "Look ByVal CVErr(5)",
            "Look ByVal a", "Take a",
            "Look ByVal o", "Take o", "Look ByVal c", "Take c",
        ];
        foreach (var (engine, inProcess) in Runs)
        {
            var (output, host) = await RunAsync(engine, inProcess,
            [
                "Dim n As Variant, d As Variant, e As Variant, a As Variant, o As Variant, c As Collection",
                "n = Null", "d = CDec(1.5)", "e = CVErr(2000)", "a = Array(1, 2)", "Set c = New Collection", "Set o = c",
                "On Error Resume Next",
                .. calls.SelectMany(call => new[] { call, "Debug.Print Err.Number", "Err.Clear" }),
            ]);

            Assert.HasCount(calls.Length, output, $"{engine}, in process: {inProcess}: {string.Join("; ", output)}");
            CollectionAssert.AreEqual(calls.Select(call => $"{call} 50004").ToArray(), calls.Zip(output, (call, error) => $"{call} {error}").ToArray(),
                $"{engine}, in process: {inProcess}");
            Assert.IsEmpty(host.Given, $"{engine}, in process: {inProcess}");
        }
    }

    [TestMethod]
    public async Task TheError_NamesTheProcedure_TheParameter_AndWhatWasGiven()
    {
        var host = new StandInHost();
        var program = StandardModule("Program", $"Public Declare PtrSafe Sub Swallow Lib \"{Library}\" (ByVal Morsel As Any)", "Public Sub Main()", "End Sub");
        (VBTypedValue Value, string Name)[] refused =
        [
            (VBNullValue.Null, "Null"),
            (new VBDecimalValue(1.5m), "Decimal"),
            (new VBErrorValue(2000), "Error"),
            (new VBFixedSizeArrayValue([(0, 1)], VBLongType.TypeInfo), "Long()"),
            (new VBObjectValue(new VBRuntimeObjectId()), "Object"),
        ];

        await InspectAsync([], program, (provider, _, _) =>
        {
            var session = provider.Session;
            Assert.IsTrue(session.Symbols.TryResolveValue("Program", GlobalSymbols.UnresolvedSymbol, out var module));
            Assert.IsTrue(session.Symbols.TryResolveValue("Swallow", module!, out var declared));
            var calls = new DeclaredProcedureProvider(session, new ExternalWorld(UnavailableAutomationServer.Instance, host),
                new Dictionary<SemanticId, InstructionList>());
            foreach (var (value, name) in refused)
            {
                var result = calls.Dispatch(
                    new ExternalCallRequest((VBTypeMemberSymbol)declared!, [new VBVariantValue(value).RuntimeValue]), session.Symbols.Resolver);

                Assert.AreEqual(50004, result.ErrorInfo?.ErrorId, name);
                var said = result.ErrorInfo!.Verbose;
                StringAssert.Contains(said, "Swallow");
                StringAssert.Contains(said, "Morsel");
                StringAssert.Contains(said, $" {name}");
            }

            return Task.CompletedTask;
        });

        Assert.IsEmpty(host.Given);
    }

    // the C library's llabs takes its argument from an integer register, on every platform: what it is given is the bits of the number.
    [TestMethod]
    public async Task AFunctionThatTakesAnInteger_IsGivenTheBitsOfANumber_ByValueToAsAny()
    {
        var library = OperatingSystem.IsWindows() ? "ucrtbase" : OperatingSystem.IsMacOS() ? "libc.dylib" : "libc.so.6";
        var program = StandardModule("Program",
            $"Private Declare PtrSafe Function BitsOf Lib \"{library}\" Alias \"llabs\" (ByVal N As Any) As LongLong",
            $"Private Declare PtrSafe Function BitsGiven Lib \"{library}\" Alias \"llabs\" (N As Any) As LongLong",
            "Public Sub Main()",
            "Dim s As Single, d As Double, t As Date, q As LongLong",
            "s = 1.5",
            "d = 1.5",
            "t = 1.5",
            "q = BitsOf(s)",
            "Debug.Print q",
            "q = BitsOf(d)",
            "Debug.Print q",
            "q = BitsOf(t)",
            "Debug.Print q",
            "q = BitsGiven(ByVal d)",
            "Debug.Print q",
            "End Sub");
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            string[] output = [];
            using var running = CompiledExecution.Running(engine);
            await InspectAsync([], program, (_, run, _) =>
            {
                output = [.. run.Output.Select(line => line.Trim())];
                return Task.CompletedTask;
            }, libraries: new WorkspaceLibraries([], new InMemoryLibrarySource(), Outside: ExternalWorld.None,
                InProcessLibraries: new NativeCallService(UnsupportedNativePlatform.Instance)), engine: engine, environment: profile => profile with
            {
                Is64Bit = Environment.Is64BitProcess,
                Policy = new SdkExecutionPolicyOptions { LibraryImports = new() { TrustedLibraries = [library] } }.ToPolicy(),
            });

            CollectionAssert.AreEqual(new[] { "1069547520", "4609434218613702656", "4609434218613702656", "4609434218613702656" }, output, $"{engine}");
        }
    }
}
