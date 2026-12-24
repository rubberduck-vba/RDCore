using RDCore.External;
using RDCore.External.Automation;
using RDCore.External.Native;
using RDCore.External.Protocol;
using RDCore.Runtime.Execution.External.Native;
using RDCore.Runtime.LanguageCore.Instructions;
using RDCore.Runtime.StdLib;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Semantics;
using RDCore.SDK.Server.Configuration;
using RDCore.Tests.Runtime.Libraries;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// An address <c>VarPtr</c> or <c>StrPtr</c> returned means nothing to a library in the external host: passed by value as a number as wide as a pointer, it
/// is error 50004 and the function is not called.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.2.3.5 External Procedure Declaration")]
public sealed class DeclareAddressInExternalHostTests
{
    private sealed class Recording : INativeLibraryHost
    {
        public List<string> Called { get; } = [];

        public NativeCallResult Call(NativeCallParams call)
        {
            Called.Add(call.EntryPoint);
            return new NativeCallResult { Lookup = NativeLookup.Found };
        }
    }

    private static string Declares(string visibility) => string.Join("\r\n",
    [
        $"{visibility} Declare PtrSafe Sub Ptr Lib \"quack\" (ByVal p As LongPtr)",
        $"{visibility} Declare PtrSafe Sub Wide Lib \"quack\" (ByVal p As LongLong)",
        $"{visibility} Declare PtrSafe Sub Narrow Lib \"quack\" (ByVal n As Long)",
        $"{visibility} Declare PtrSafe Sub AsAny Lib \"quack\" (a As Any)",
        $"{visibility} Declare PtrSafe Sub Var Lib \"quack\" (ByVal v As Variant)",
        $"{visibility} Declare PtrSafe Sub Text Lib \"quack\" (ByVal s As String)",
    ]);

    // each call, and the Err.Number after it, under On Error Resume Next.
    private static string Program(params string[] calls) => "Attribute VB_Name = \"Program\"\r\n" + string.Join("\r\n",
    [
        Declares("Private"),
        "Private Type Held",
        "P As LongPtr",
        "End Type",
        "Public Sub Main()",
        "Dim x As Long, s As String, p As LongPtr, v As Variant, r As Held, o As Collection",
        "s = \"abc\"",
        "Set o = New Collection",
        "On Error Resume Next",
        "p = VarPtr(x)",
        "v = VarPtr(x)",
        "r.P = StrPtr(s)",
        .. calls.SelectMany(call => new[] { call, "Debug.Print Err.Number", "Err.Clear" }),
        "End Sub",
        "Private Sub Passes(ByVal q As LongPtr)",
        "Ptr q",
        "End Sub",
    ]) + "\r\n";

    private static async Task<(string[] Output, List<string> Called)> RunAsync(
        string program, VBExecutionEngine engine, bool is64Bit = true, IReadOnlyList<(string Name, string Source)>? classes = null)
    {
        var host = new Recording();
        var libraries = new WorkspaceLibraries([], new InMemoryLibrarySource(),
            Outside: ExternalWorld.None with { Libraries = host });
        string[] output = [];
        await InspectAsync(classes ?? [], program, (_, run, _) =>
        {
            // Debug.Print writes a number between spaces.
            output = [.. run.Output.Select(line => line.Trim())];
            return Task.CompletedTask;
        }, libraries: libraries, engine: engine, environment: profile => profile with { Is64Bit = is64Bit });
        return (output, host.Called);
    }

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AnAddressByValue_IsError50004_AndTheFunctionIsNotCalled(VBExecutionEngine engine)
    {
        string[] calls =
        [
            "Ptr VarPtr(x)",
            "Ptr StrPtr(s)",
            "AsAny ByVal VarPtr(x)",
            "AsAny ByVal StrPtr(s)",
            "Ptr p",
            "AsAny ByVal p",
            "Wide VarPtr(x)",
            "Ptr v",
            "AsAny ByVal v",
            "Ptr r.P",
            "Passes VarPtr(x)",
        ];

        var (output, called) = await RunAsync(Program(calls), engine);

        Assert.HasCount(calls.Length, output);
        CollectionAssert.AreEqual(calls.Select(call => $"{call} 50004").ToArray(), calls.Zip(output, (call, error) => $"{call} {error}").ToArray());
        Assert.IsEmpty(called);
    }

    // what is not an address, not passed by value, or not as wide as a pointer, is passed as it always was.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task WhatIsNotAnAddressByValue_ReachesTheFunction(VBExecutionEngine engine)
    {
        string[] calls =
        [
            "Ptr ObjPtr(o)",
            "Ptr 0",
            "AsAny ByVal 0",
            "Ptr StrPtr(vbNullString)",
            "Text vbNullString",
            "Text s",
            "Narrow CLng(p)",
            "Var CLngLng(p)",
            "AsAny x",
            "AsAny p",
            "Ptr p + 1",
        ];

        var (output, called) = await RunAsync(Program(calls), engine);

        Assert.HasCount(calls.Length, output);
        CollectionAssert.AreEqual(calls.Select(call => $"{call} 0").ToArray(), calls.Zip(output, (call, error) => $"{call} {error}").ToArray());
        Assert.HasCount(calls.Length, called);
    }

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ObjPtrOfMe_ReachesTheFunction_WhereTheProgramAlsoTookAnAddress(VBExecutionEngine engine)
    {
        var thing = ClassModule("Thing", Declares("Private"),
            "Public Sub Hand()", "Dim x As Long, p As LongPtr", "p = VarPtr(x)", "Ptr ObjPtr(Me)", "End Sub");
        var program = StandardModule("Program", "Public Sub Main()", "Dim t As New Thing", "t.Hand", "Debug.Print Err.Number", "End Sub");

        var (output, called) = await RunAsync(program, engine, classes: [("Thing", thing)]);

        CollectionAssert.AreEqual(new[] { "0" }, output);
        CollectionAssert.AreEqual(new[] { "Ptr" }, called);
    }

    // a common length or flag, 65536 say, is not an address: a session's addresses begin far above the numbers a program passes, whatever it took the address
    // of. A number that is exactly an address the program took is still refused, whatever it was meant as.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ANumberThatIsNoAddress_ReachesTheFunction_AndIsFarBelowTheAddressesOfTheProgram(VBExecutionEngine engine)
    {
        var program = "Attribute VB_Name = \"Program\"\r\n" + Declares("Private")
            + "\r\nPrivate Held As Long\r\nPublic Sub Main()\r\nDim x As Long, a(1) As Long, s As String\r\ns = \"abc\"\r\nOn Error Resume Next\r\n"
            + "Debug.Print VarPtr(Held) > &HFFFFFF And VarPtr(x) > &HFFFFFF And VarPtr(a(0)) > &HFFFFFF And StrPtr(s) > &HFFFFFF\r\n"
            + "Ptr 65536\r\nDebug.Print Err.Number\r\nEnd Sub\r\n";

        var (output, called) = await RunAsync(program, engine);

        CollectionAssert.AreEqual(new[] { "True", "0" }, output);
        CollectionAssert.AreEqual(new[] { "Ptr" }, called);
    }

    // where pointers are 32 bits, a Long is as wide as one.
    [TestMethod]
    public async Task InA32BitProfile_AnAddressPassedAsALong_IsError50004()
    {
        var (output, called) = await RunAsync(Program("Narrow VarPtr(x)"), VBExecutionEngine.Interpreter, is64Bit: false);

        CollectionAssert.AreEqual(new[] { "50004" }, output);
        Assert.IsEmpty(called);
    }

    [TestMethod]
    public async Task TheError_SaysWhy()
    {
        var (output, _) = await RunAsync(
            "Attribute VB_Name = \"Program\"\r\n" + Declares("Private") + "\r\nPublic Sub Main()\r\nDim x As Long\r\nOn Error Resume Next\r\n"
            + "Ptr VarPtr(x)\r\nDebug.Print Err.Description\r\nEnd Sub\r\n", VBExecutionEngine.Interpreter);

        CollectionAssert.AreEqual(new[] { "Argument that a library in another process can't use" }, output);
    }

    // a library called in the process that runs the program can read the address: nothing is refused there. No program gets there today (one that takes an
    // address keeps the external host, and none is run once its libraries were decided to run in process), so the call is dispatched by itself.
    [TestMethod]
    public async Task ALibraryInTheProcessThatRunsTheProgram_IsGivenTheAddress_WhichTheExternalHostIsNot()
    {
        var inProcess = new Recording();
        var external = new Recording();
        var program = StandardModule("Program", Declares("Public"), "Public Sub Main()", "End Sub");

        await InspectAsync([], program, (provider, _, _) =>
        {
            var session = provider.Session;
            var none = new Dictionary<SemanticId, InstructionList>();
            Assert.IsNull(SessionTrustedLibraries.Of(session).Decide(session, none));
            var address = new StdHidden(session).VarPtr(new VBLongLongValue(0x12345)).Result!;
            Assert.IsTrue(session.Symbols.TryResolveValue("Program", GlobalSymbols.UnresolvedSymbol, out var module));
            Assert.IsTrue(session.Symbols.TryResolveValue("Ptr", module!, out var declared));
            var call = new ExternalCallRequest((VBTypeMemberSymbol)declared!, [address.RuntimeValue]);
            var trusted = new ExternalWorld(UnavailableAutomationServer.Instance, external) { InProcessLibraries = inProcess };
            var untrusted = new ExternalWorld(UnavailableAutomationServer.Instance, external);

            var given = new DeclaredProcedureProvider(session, trusted, none).Dispatch(call, session.Symbols.Resolver);
            var refused = new DeclaredProcedureProvider(session, untrusted, none).Dispatch(call, session.Symbols.Resolver);

            Assert.IsTrue(given.IsSuccess, given.ErrorInfo?.Verbose);
            Assert.AreEqual(50004, refused.ErrorInfo?.ErrorId);
            return Task.CompletedTask;
        }, environment: profile => profile with
        {
            Is64Bit = Environment.Is64BitProcess,
            Policy = new SdkExecutionPolicyOptions { LibraryImports = new() { TrustedLibraries = ["quack"] } }.ToPolicy(),
        });

        CollectionAssert.AreEqual(new[] { "Ptr" }, inProcess.Called);
        Assert.IsEmpty(external.Called);
    }
}
