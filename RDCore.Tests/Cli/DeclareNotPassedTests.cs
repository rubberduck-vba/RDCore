using RDCore.External;
using RDCore.External.Automation;
using RDCore.External.Native;
using RDCore.External.Protocol;
using RDCore.Runtime.Compiled;
using RDCore.Runtime.Execution.External.Native;
using RDCore.Runtime.LanguageCore.Instructions;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Semantics;
using RDCore.SDK.Server.Configuration;
using RDCore.Tests.Runtime.Libraries;
using System.Globalization;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A <c>Declare</c> whose argument or result no library function can be given or return is error 50004, and one the library's process cannot make is error 48:
/// each is trappable, and none is an internal error. Each program runs in both engines, with its library in the external host and in the process that runs the
/// program. No native function is called: a stand-in is the library.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.2.3.5 External Procedure Declaration")]
public sealed class DeclareNotPassedTests
{
    private const string Library = "standin";

    // notes each call made, and refuses the one named Refuses as a process that cannot make a call does.
    private sealed class StandInHost : INativeLibraryHost
    {
        public List<string> Called { get; } = [];

        public NativeCallResult Call(NativeCallParams call)
        {
            Called.Add(call.EntryPoint);
            return new NativeCallResult { Lookup = call.EntryPoint == "Refuses" ? NativeLookup.Unsupported : NativeLookup.Found };
        }
    }

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, false)]
    [DataRow(VBExecutionEngine.Compiled, false)]
    [DataRow(VBExecutionEngine.Interpreter, true)]
    [DataRow(VBExecutionEngine.Compiled, true)]
    public async Task ACallThatCannotBeMade_IsATrappableError_AndTheProgramGoesOn(VBExecutionEngine engine, bool inProcess)
    {
        CompiledExecutionTests.RequirePayloads();
        (string Call, int Error)[] calls =
        [
            ("Look c", 50004),
            ("Look holdsObject", 50004),
            ("Look holdsArray", 50004),
            ("Look Null", 50004),
            ("Look Empty", 50004),
            ("Take c", 50004),
            ("TakeVariant c", 50004),
            ("Set r = Find()", 50004),
            ("Refuses", 48),
        ];
        var (external, trusted) = (new StandInHost(), new StandInHost());
        string[] output = [];
        using var running = CompiledExecution.Running(engine);
        await InspectAsync([], string.Join("\r\n",
            [
                "Attribute VB_Name = \"Program\"",
                $"Private Declare PtrSafe Sub Look Lib \"{Library}\" (A As Any)",
                $"Private Declare PtrSafe Sub Take Lib \"{Library}\" (ByVal A As Object)",
                $"Private Declare PtrSafe Sub TakeVariant Lib \"{Library}\" (ByVal A As Variant)",
                $"Private Declare PtrSafe Function Find Lib \"{Library}\" () As Object",
                $"Private Declare PtrSafe Sub Refuses Lib \"{Library}\" ()",
                "Public Sub Main()",
                "Dim c As Collection, r As Object, holdsObject As Variant, holdsArray As Variant",
                "Set c = New Collection",
                "Set holdsObject = c",
                "holdsArray = Array(1, 2)",
                "On Error Resume Next",
                .. calls.SelectMany(call => new[] { call.Call, "Debug.Print Err.Number", "Err.Clear" }),
                "End Sub",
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

        CollectionAssert.AreEqual(calls.Select(call => $"{call.Call} {call.Error}").ToArray(),
            calls.Zip(output, (call, error) => $"{call.Call} {error}").ToArray(), string.Join("; ", output));
        CollectionAssert.AreEqual(new[] { "Refuses" }, (inProcess ? trusted : external).Called);
        Assert.IsEmpty((inProcess ? external : trusted).Called);
    }

    [TestMethod]
    [DataRow("Swallow")]
    [DataRow("Store")]
    [DataRow("Find")]
    [DataRow("Refuses")]
    public async Task TheError_NamesWhatWasRefused(string name)
    {
        var program = StandardModule("Program",
            $"Public Declare PtrSafe Sub Swallow Lib \"{Library}\" (ByVal Morsel As Object)",
            $"Public Declare PtrSafe Sub Store Lib \"{Library}\" (ByVal Morsel As Variant)",
            $"Public Declare PtrSafe Function Find Lib \"{Library}\" () As Object",
            $"Public Declare PtrSafe Sub Refuses Lib \"{Library}\" ()",
            "Public Sub Main()", "End Sub");

        await InspectAsync([], program, (provider, _, _) =>
        {
            var session = provider.Session;
            Assert.IsTrue(session.Symbols.TryResolveValue("Program", GlobalSymbols.UnresolvedSymbol, out var module));
            Assert.IsTrue(session.Symbols.TryResolveValue(name, module!, out var declared));
            var calls = new DeclaredProcedureProvider(session, new ExternalWorld(UnavailableAutomationServer.Instance, new StandInHost()),
                new Dictionary<SemanticId, InstructionList>());
            var given = new VBObjectValue(new VBRuntimeObjectId());
            IRuntimeValue[] arguments = name switch
            {
                "Swallow" => [given.RuntimeValue],
                "Store" => [new VBVariantValue(given).RuntimeValue],
                _ => [],
            };
            var request = new ExternalCallRequest((VBTypeMemberSymbol)declared!, [.. arguments]);

            var result = calls.Dispatch(request, session.Symbols.Resolver);

            var (number, expected) = name switch
            {
                "Swallow" or "Store" => (50004, string.Format(CultureInfo.CurrentCulture, RDCore.Runtime.Exceptions.VBDeclare_ArgumentNotPassed_Verbose,
                    request.Describe(), "Morsel", "Object")),
                "Find" => (50004, string.Format(CultureInfo.CurrentCulture, RDCore.Runtime.Exceptions.VBDeclare_ResultNotReturned_Verbose, request.Describe(), "Object")),
                _ => (48, string.Format(CultureInfo.CurrentCulture, RDCore.Runtime.Exceptions.VBDeclare_NotCalled_Verbose, request.Describe(), Library)),
            };
            Assert.AreEqual(number, result.ErrorInfo?.ErrorId);
            Assert.AreEqual(expected, result.ErrorInfo!.Verbose);
            return Task.CompletedTask;
        });
    }
}
