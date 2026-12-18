using NSubstitute;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Hosting;

namespace RDCore.Tests.Cli;

/// <summary>
/// A .NET exception that goes by a running program (memory run out, or a defect of the platform) is not an error of RD-VBA's: no handler of the program is
/// given it. The call stack is left as deep as the call it goes by found it, so what catches it goes on with the calls that were there, and the next run,
/// and the next request of a machine that is kept, start on an empty stack.
/// </summary>
[TestClass]
public sealed class PlatformExceptionTests
{
    // Main calls the library four activations deep, the innermost three of which are calls compiled code makes directly; Within is a procedure the library
    // calls back, which calls the library again from another such call.
    private static readonly string Program = string.Join("\r\n",
        "Public Sub Main()",
        "    Debug.Print Outer(2)",
        "End Sub",
        "Public Function Outer(ByVal n As Long) As Long",
        "    On Error Resume Next",
        "    Dim r As Long",
        "    r = Middle(n + 1)",
        "    Outer = r + 1",
        "End Function",
        "Private Function Middle(ByVal n As Long) As Long",
        "    Dim r As Long",
        "    r = Inner(n + 1)",
        "    Middle = r + 1",
        "End Function",
        "Private Function Inner(ByVal n As Long) As Long",
        "    Probe.CallBack",
        "    Inner = n",
        "End Function",
        "Public Function Within() As Long",
        "    Dim r As Long",
        "    r = Deeper(5)",
        "    Within = r",
        "End Function",
        "Private Function Deeper(ByVal n As Long) As Long",
        "    Probe.CallBack",
        "    Deeper = n",
        "End Function") + "\r\n";

    private const string Own = "thrown by the probe of the tests";

    private static void Exhausted() => throw new OutOfMemoryException(Own);

    // Within, called as a library that calls the program back calls it.
    private static void CallWithin(EnvironmentSessionProvider provider)
    {
        var session = provider.Session;
        Assert.IsTrue(session.Symbols.TryResolveValue("Program", GlobalSymbols.UnresolvedSymbol, out var module));
        Assert.IsTrue(session.Symbols.TryResolveValue("Within", module!, out var within));
        var pipeline = RuntimeExecutionPipeline.Create(session, provider.Image, Substitute.For<IErrorDetailsRecorder>(), outside: provider.Outside);
        _ = pipeline.Invoker.Invoke((VBTypeMemberSymbol)within!, session.Symbols.Resolver, []);
    }

    // the exception is thrown in the library the innermost procedure calls, or in the one a procedure the library called back calls: it goes by one call
    // made from outside compiled code, or by two.
    [TestMethod]
    [DataRow(VBExecutionEngine.Compiled, false, DisplayName = "compiled, through one call from outside")]
    [DataRow(VBExecutionEngine.Compiled, true, DisplayName = "compiled, through two calls from outside")]
    [DataRow(VBExecutionEngine.Interpreter, false, DisplayName = "interpreted, through one call from outside")]
    [DataRow(VBExecutionEngine.Interpreter, true, DisplayName = "interpreted, through two calls from outside")]
    public async Task TheRunAfterOneAnExceptionEnded_IsRight(VBExecutionEngine engine, bool calledBack)
    {
        var probe = new ProbeLibrary();
        await ModuleWorkspace.InspectAsync([], Program, async (provider, first, runAgain) =>
        {
            AssertRight(first);
            probe.CalledBack = calledBack
                ? () =>
                {
                    probe.CalledBack = Exhausted;
                    CallWithin(provider);
                }
                : Exhausted;
            // the request that ran the program fails with it, in the exception of the protocol.
            var failed = await Assert.ThrowsAsync<Exception>(runAgain);
            StringAssert.Contains(failed.ToString(), Own);
            Assert.AreEqual(0, provider.Session.CallStack.Depth, "the program's own call left the stack as it found it");

            probe.CalledBack = null;
            AssertRight(await runAgain());
        }, libraries: probe.Libraries, engine: engine);
    }

    // the library catches what the procedure it called back let out, and the program goes on, in the activations it was in.
    [TestMethod]
    [DataRow(VBExecutionEngine.Compiled)]
    [DataRow(VBExecutionEngine.Interpreter)]
    public async Task AnExceptionCaughtByWhatCalledBack_LeavesTheProgramItsActivations(VBExecutionEngine engine)
    {
        var probe = new ProbeLibrary();
        await ModuleWorkspace.InspectAsync([], Program, async (provider, first, runAgain) =>
        {
            AssertRight(first);
            var (before, after) = (0, 0);
            probe.CalledBack = () =>
            {
                probe.CalledBack = Exhausted;
                before = provider.Session.CallStack.Depth;
                Assert.ThrowsExactly<OutOfMemoryException>(() => CallWithin(provider));
                after = provider.Session.CallStack.Depth;
            };
            AssertRight(await runAgain());
            Assert.AreEqual(4, before, "Main, Outer, Middle and Inner");
            Assert.AreEqual(before, after);
        }, libraries: probe.Libraries, engine: engine);
    }

    // a machine kept from one request to the next, as a web server keeps one.
    [TestMethod]
    [DataRow(false, DisplayName = "through one call from outside")]
    [DataRow(true, DisplayName = "through two calls from outside")]
    public async Task TheInvocationAfterOneAnExceptionEnded_IsRight(bool calledBack)
    {
        var probe = new ProbeLibrary();
        await ModuleWorkspace.InspectAsync([], Program, async (provider, first, _) =>
        {
            AssertRight(first);
            await using var machine = new ProgramMachine(provider, Substitute.For<IErrorDetailsRecorder>(), ownsSession: false);
            Task<ProgramInvocationResult> Outer() => machine.InvokeAsync(
                new ProgramInvocation("Program", "Outer", new Dictionary<string, System.Text.Json.Nodes.JsonNode?> { ["n"] = 2 }), CancellationToken.None);

            Assert.AreEqual("6", (await Outer()).Value?.ToJsonString());
            probe.CalledBack = calledBack
                ? () =>
                {
                    probe.CalledBack = Exhausted;
                    CallWithin(provider);
                }
                : Exhausted;
            await Assert.ThrowsExactlyAsync<OutOfMemoryException>(Outer);

            probe.CalledBack = null;
            Assert.AreEqual("6", (await Outer()).Value?.ToJsonString());
        }, libraries: probe.Libraries);
    }

    private static void AssertRight(ExecuteResult run)
    {
        Assert.AreEqual(ExecutionOutcome.Completed, run.Outcome, run.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "6" }, run.Output.Select(line => line.Trim()).ToArray());
    }
}
