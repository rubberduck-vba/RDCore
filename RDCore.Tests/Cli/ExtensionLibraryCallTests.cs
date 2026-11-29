using Microsoft.Extensions.Logging.Abstractions;
using RDCore.CLI.Host.Handlers;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A call of RD-VBA code to a procedure of a library an extension provides (<see cref="SDK.Extensibility.Libraries.IExtensionLibraryFactory"/>): the
/// extension's provider answers it, in the session's own terms, and what the extension throws is an error of the call.
/// </summary>
[TestClass]
public sealed class ExtensionLibraryCallTests
{
    private static string Program(string compare, params string[] body)
        => StandardModule("Program", [$"Option Compare {compare}", "Public Sub Main()", .. body, "End Sub"]);

    // MS-VBAL §5.6.9.5: the library compares through the session's operator, which reads the Option Compare of the module whose procedure made the call.
    [TestMethod]
    [DataRow("Binary", "False")]
    [DataRow("Text", "True")]
    public async Task AProcedureOfAnExtensionsLibrary_AnswersACallFromRDVBA_ComparingAsTheCallingModuleCompares(string compare, string expected)
    {
        var output = await RunAsync([], Program(compare, "Debug.Print Probe.SameText(\"duck\", \"DUCK\")"), new ProbeLibrary().Libraries);

        CollectionAssert.AreEqual(new[] { expected }, output);
    }

    [TestMethod]
    public async Task WhatTheLibraryThrows_IsARunTimeErrorOfTheCall_ThatNamesTheLibrary()
    {
        var ran = await RunUnattendedAsync([], Program("Binary", "Probe.Boom"), new ProbeLibrary().Libraries);

        Assert.AreEqual(ExecutionOutcome.RuntimeError, ran.Outcome, ran.ErrorMessage);
        StringAssert.Contains(ran.ErrorVerbose, $"'{ProbeLibrary.Name}'");
    }

    // a debugger runs the program in the environment host's own session, as the debug adapter's launch does: the library answers there too, once the
    // program goes on from where it waited.
    [TestMethod]
    public async Task AProcedureOfAnExtensionsLibrary_AnswersACallOfAProgramUnderTheDebugger()
        => await InspectAsync([], Program("Text", "Stop", "Debug.Print Probe.SameText(\"duck\", \"DUCK\")"), async (provider, first, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, first.Outcome, first.ErrorMessage);

            var resumed = await new HostDebugResumeHandler(provider, NullLogger<HostDebugResumeHandler>.Instance)
                .Handle(new HostDebugResumeParams(), CancellationToken.None).WaitAsync(TimeSpan.FromMinutes(2));

            Assert.AreEqual(ExecutionOutcome.Completed, resumed.Outcome, resumed.ErrorMessage);
            CollectionAssert.AreEqual(new[] { "True" }, resumed.Output.Select(line => line.Trim()).ToArray());
        }, debug: true, libraries: new ProbeLibrary().Libraries);

    // a program that handles the error goes on, as it goes on after any error it handles.
    [TestMethod]
    public async Task WhatTheLibraryThrows_IsAnErrorTheProgramCanHandle()
    {
        var output = await RunAsync([], Program("Binary", "On Error Resume Next", "Probe.Boom", "Debug.Print Err.Number <> 0"), new ProbeLibrary().Libraries);

        CollectionAssert.AreEqual(new[] { "True" }, output);
    }
}
