using RDCore.External;
using RDCore.External.Native;
using RDCore.External.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.Tests.Runtime.Libraries;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A <c>Variant</c> given to an <c>As Any</c> parameter of a <c>Declare</c> without <c>ByVal</c> is given as its <c>VARIANT</c>, whatever holds it, and the
/// variable is what the function left there. The library is a stand-in that answers in its place; no native library is loaded.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.2.3.5 External Procedure Declaration")]
public sealed class DeclareVariantAsAnyTests
{
    private const string ALong = "03000000000000007011010000000000";

    // what the function leaves in each argument is Leaves, an argument it does not write to when it has none.
    private sealed class StandInHost(params ExternalValue[] leaves) : INativeLibraryHost
    {
        public List<NativeArgument> Given { get; } = [];

        public NativeCallResult Call(NativeCallParams call)
        {
            Given.AddRange(call.Arguments);
            return new NativeCallResult
            {
                Lookup = NativeLookup.Found,
                Written = [.. call.Arguments.Select((_, index) => index < leaves.Length ? leaves[index] : new ExternalValue())],
            };
        }
    }

    private static ExternalValue Variant(string bytes, string? text = null) => new() { Bytes = Convert.FromHexString(bytes), Text = text };

    private static async Task<string[]> RunAsync(StandInHost host, VBExecutionEngine engine, string[] members, params string[] main)
    {
        string[] output = [];
        await InspectAsync([], string.Join("\r\n",
            [
                "Attribute VB_Name = \"Program\"",
                "Private Declare PtrSafe Sub Look Lib \"quack\" (A As Any)",
                "Private Declare PtrSafe Sub Both Lib \"quack\" (A As Any, B As Any)",
                .. members, "Public Sub Main()", .. main, "End Sub",
            ]) + "\r\n",
            (_, run, _) =>
            {
                output = [.. run.Output.Select(line => line.Trim())];
                return Task.CompletedTask;
            }, libraries: new WorkspaceLibraries([], new InMemoryLibrarySource(), Outside: ExternalWorld.None with { Libraries = host }), engine: engine);
        return output;
    }

    // a variable, an element, a module's variable, a function's result variable, an element of a param array, and a Variant parameter given a Long: each is a
    // VARIANT that holds a Long, and is the Long it was when the function wrote nothing.
    [TestMethod]
    [DataRow("", "Dim v As Variant\r\nv = 70000\r\nLook v\r\nDebug.Print TypeName(v) & v", DisplayName = "a variable")]
    [DataRow("", "Dim v(0 To 1) As Variant\r\nv(1) = 70000\r\nLook v(1)\r\nDebug.Print TypeName(v(1)) & v(1)", DisplayName = "an element")]
    [DataRow("Private v As Variant", "v = 70000\r\nLook v\r\nDebug.Print TypeName(v) & v", DisplayName = "a module's variable")]
    [DataRow("Private Function F() As Variant\r\nF = 70000\r\nLook F\r\nEnd Function", "Debug.Print TypeName(F()) & F()", DisplayName = "a result variable")]
    [DataRow("Private Sub Hand(ParamArray p() As Variant)\r\nLook p(0)\r\nEnd Sub", "Dim n As Long\r\nn = 70000\r\nHand n\r\nDebug.Print TypeName(n) & n",
        DisplayName = "an element of a param array")]
    [DataRow("Private Sub Hand(ParamArray p() As Variant)\r\nLook p(0)\r\nLook p(0)\r\nEnd Sub",
        "Dim n As Long\r\nn = 70000\r\nHand n\r\nDebug.Print TypeName(n) & n", DisplayName = "an element of a param array, twice")]
    [DataRow("Private Sub Hand(ByRef p As Variant)\r\nLook p\r\nEnd Sub", "Dim n As Long\r\nn = 70000\r\nHand n\r\nDebug.Print TypeName(n) & n",
        DisplayName = "a parameter given a Long")]
    public async Task AVariant_IsGivenAsItsVariant_WhateverHoldsIt(string member, string main)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var host = new StandInHost();

            var output = await RunAsync(host, engine, [member], main);

            CollectionAssert.AreEqual(new[] { "Long70000" }, output, $"{engine}");
            Assert.IsNotEmpty(host.Given, $"{engine}");
            foreach (var given in host.Given)
            {
                Assert.AreEqual(NativeSlot.VariantImage, given.Slot, $"{engine}");
                Assert.AreEqual(ALong, Convert.ToHexString(given.Value.Bytes!), $"{engine}");
            }
        }
    }

    // an element of a param array given a variable of another type is the VARIANT of what the variable holds.
    [TestMethod]
    [DataRow("String", "x = \"abc\"", "08000000000000000000000000000000", "abc", "x", "abc")]
    [DataRow("Double", "x = 1.5", "0500000000000000000000000000F83F", null, "x = 1.5", "True")]
    [DataRow("Object", "Set x = Nothing", "09000000000000000000000000000000", null, "x Is Nothing", "True")]
    public async Task AnElementOfAParamArray_IsTheVariantOfWhatItsVariableHolds(
        string type, string assign, string image, string? text, string shown, string expected)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var host = new StandInHost();

            var output = await RunAsync(host, engine, ["Private Sub Hand(ParamArray p() As Variant)", "Look p(0)", "End Sub"],
                $"Dim x As {type}", assign, "Hand x", $"Debug.Print {shown}");

            var given = Assert.ContainsSingle(host.Given, $"{engine}");
            Assert.AreEqual(NativeSlot.VariantImage, given.Slot, $"{engine}");
            Assert.AreEqual(image, Convert.ToHexString(given.Value.Bytes!), $"{engine}");
            Assert.AreEqual(text, given.Value.Text, $"{engine}");
            CollectionAssert.AreEqual(new[] { expected }, output, $"{engine}");
        }
    }

    // a value the function did not write to is the value it was, of its type.
    [TestMethod]
    public async Task AVariantTheFunctionOnlyReads_IsWhatItWas()
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var output = await RunAsync(new StandInHost(), engine, [],
                "Dim v As Variant",
                "v = CDec(1.5)", "Look v", "Debug.Print TypeName(v) & (v = 1.5)",
                "v = CVErr(2000)", "Look v", "Debug.Print TypeName(v) & (v = CVErr(2000))",
                "v = \"abc\"", "Look v", "Debug.Print TypeName(v) & v");

            CollectionAssert.AreEqual(new[] { "DecimalTrue", "ErrorTrue", "Stringabc" }, output, $"{engine}");
        }
    }

    // what the function leaves is a value of its own type, whatever the variable held.
    [TestMethod]
    public async Task WhatTheFunctionLeaves_IsTheVariables_OfTheTypeItLeft()
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var host = new StandInHost(Variant(ALong), Variant("08000000000000000000000000000000", "left"));

            var output = await RunAsync(host, engine, [],
                "Dim v As Variant, w(0 To 1) As Variant", "w(1) = 1", "Both v, w(1)", "Debug.Print TypeName(v) & v & TypeName(w(1)) & w(1)");

            CollectionAssert.AreEqual(new[] { "Long70000Stringleft" }, output, $"{engine}");
        }
    }

    // a type the language has no value of is error 5: the call was made, so what it left in the other argument is taken all the same.
    [TestMethod]
    public async Task AValueTheLanguageDoesNotHave_IsError5_AndTheVariableKeepsItsOwn()
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var host = new StandInHost(Variant("63000000000000000100000000000000"), Variant(ALong));

            var output = await RunAsync(host, engine, [],
                "Dim v As Variant, w As Variant", "v = \"kept\"", "On Error Resume Next", "Both v, w", "Debug.Print Err.Number & v & w");

            CollectionAssert.AreEqual(new[] { "5kept70000" }, output, $"{engine}");
        }
    }

    // the VARIANT of a parameter declared Variant, or of an element of a param array, that was given a Long is a copy: what the function writes there is not
    // the Long's.
    [TestMethod]
    [DataRow("ByRef p As Variant", "p", DisplayName = "a parameter")]
    [DataRow("ParamArray p() As Variant", "p(0)", DisplayName = "an element of a param array")]
    public async Task AVariantParameterGivenALong_IsACopyOfIt(string parameter, string argument)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var output = await RunAsync(new StandInHost(Variant("03000000000000000900000000000000")), engine,
                [$"Private Sub Hand({parameter})", $"Look {argument}", "End Sub"], "Dim n As Long", "n = 70000", "Hand n", "Debug.Print TypeName(n) & n");

            CollectionAssert.AreEqual(new[] { "Long70000" }, output, $"{engine}");
        }
    }
}
