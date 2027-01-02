using RDCore.Runtime.Compiled;
using RDCore.Runtime.Execution.External.Extensions;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.CompiledDirectCallTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// A call compiled code makes of a procedure of an extension's library (<see cref="ProbeLibrary"/>), as a statement or for a scalar inside an expression: the
/// library is called once and told where the call is written, as the interpreter calls it; what it reports, compares and raises, and where, is as when the
/// interpreter makes the call.
/// </summary>
[TestClass]
public sealed class CompiledExtensionCallTests
{
    // what each compiled body counted in a run: the frames made of its activations after they were entered, the statements the interpreter ran for it as
    // support calls, the calls of a library it made, and the activations of it made.
    private sealed record class Counts(long Frames, long SupportCalls, long LibraryCalls, long Activations)
    {
        public static readonly Counts None = new(0, 0, 0, 0);

        public static Counts Of(CompiledBody body) => new(body.FramesMade, body.SupportCallsMade, body.LibraryCallsMade, body.ActivationsMade);

        public static Counts operator -(Counts after, Counts before)
            => new(after.Frames - before.Frames, after.SupportCalls - before.SupportCalls, after.LibraryCalls - before.LibraryCalls,
                after.Activations - before.Activations);
    }

    // a run: what it did (Observed), what the probe reported in it, each report's message, module, line and character, and what each body compiled counted.
    private sealed record class Run(
        string Observed, string Reports, IReadOnlyDictionary<string, CompilationResult> Compiled, IReadOnlyDictionary<string, Counts> Counted);

    // the program run with engine, the probe its library. With reports, it is run again in the same session, which collects what the probe reports as a run
    // session does: the run is that second one, and what the bodies counted is what they counted in it, the second run's own bodies when it made new ones.
    private static async Task<Run> RunAsync(string program, VBExecutionEngine engine, ProbeLibrary probe, bool reports,
        IReadOnlyList<(string Name, string Source)>? modules = null)
    {
        Run? made = null;
        using var running = CompiledExecution.Running(engine);
        await ModuleWorkspace.InspectAsync([], program, async (provider, first, runAgain) =>
        {
            if (!reports)
            {
                made = new Run(Observed(first), string.Empty, CompiledExecutionTests.ByName(provider), CountsOf(provider, before: null));
                return;
            }

            var before = CompiledExecutionTests.ByName(provider).Where(entry => entry.Value.Body is not null)
                .ToDictionary(entry => entry.Key, entry => (entry.Value.Body!, Counts.Of(entry.Value.Body!)));
            var collected = SessionRunReports.Collect(provider.Session);
            var second = await runAgain();
            made = new Run(Observed(second),
                string.Join(" ; ", collected.Take().Select(report => $"{report.Kind} {report.Message} {report.ModuleName}@{report.Line}:{report.Character}")),
                CompiledExecutionTests.ByName(provider), CountsOf(provider, before));
        }, libraries: probe.Libraries, engine: engine, modules: modules);
        return made ?? throw new AssertFailedException("the program did not run");
    }

    // what each compiled body counted, less what it had counted before when it is the body it was then.
    private static Dictionary<string, Counts> CountsOf(
        EnvironmentSessionProvider provider, IReadOnlyDictionary<string, (CompiledBody Body, Counts Counts)>? before)
        => CompiledExecutionTests.ByName(provider).Where(entry => entry.Value.Body is not null).ToDictionary(entry => entry.Key,
            entry => Counts.Of(entry.Value.Body!) - (before is not null && before.TryGetValue(entry.Key, out var earlier)
                && ReferenceEquals(earlier.Body, entry.Value.Body) ? earlier.Counts : Counts.None));

    // the program run both ways, each with a probe of its own: the compiled run does and reports what the interpreted one does, which is returned.
    private static async Task<Run> AssertAlikeAsync(string program, bool reports = false, IReadOnlyList<(string Name, string Source)>? modules = null)
    {
        CompiledExecutionTests.RequirePayloads();
        var interpreted = await RunAsync(program, VBExecutionEngine.Interpreter, new ProbeLibrary(), reports, modules);
        var compiled = await RunAsync(program, VBExecutionEngine.Compiled, new ProbeLibrary(), reports, modules);
        Assert.AreEqual(interpreted.Observed, compiled.Observed);
        Assert.AreEqual(interpreted.Reports, compiled.Reports);
        return compiled;
    }

    // what the procedure named counted, compiled; nothing is asserted of it under the random walk-back, where the interpreter may run any of it.
    private static Counts? Counted(Run run, string name)
    {
        Assert.IsTrue(run.Compiled.TryGetValue(name, out var result), $"{name} was not called");
        Assert.IsNotNull(result.Body, $"{name}: {string.Join("; ", result.Reasons.Select(reason => $"{reason.Kind} {reason.Detail}"))}");
        return CompiledExecution.HandsOverAtRandom ? null : run.Counted[name];
    }

    // MS-VBAL §5.4.2.1: a recursion whose leaf calls a procedure of an extension's library as a statement, twice. Compiled code makes the call with no
    // frame made of any activation on the stack: the library is given where the call is written, and its report reads the module of the calling procedure
    // from the activation that runs.
    [TestMethod]
    public async Task AnExtensionCalledAtTheLeafOfARecursion_IsCalledWithNoFrame()
    {
        const int Deep = 50;
        var run = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            $"    Descend {Deep}",
            $"    Descend {Deep}",
            "End Sub",
            "Private Sub Descend(ByVal N As Long)",
            "    If N = 0 Then",
            "        Probe.Mark \"leaf\"",
            "    Else",
            "        Descend N - 1",
            "    End If",
            "End Sub"), reports: true);

        StringAssert.StartsWith(run.Observed, nameof(ExecutionOutcome.Completed), run.Observed);
        CollectionAssert.AreEqual(new[] { "Passed leaf Program", "Passed leaf Program" },
            run.Reports.Split(" ; ").Select(report => report.Split('@')[0]).ToArray());
        if (Counted(run, "Descend") is { } descend)
        {
            Assert.AreEqual((0L, 0L, 2L), (descend.Frames, descend.SupportCalls, descend.LibraryCalls),
                "frames made of Descend's activations, statements the interpreter ran for it, and the probe's calls it made");
            Assert.IsLessThanOrEqualTo(Deep + 1L, descend.Activations, "Descend's activations: one for each place on the stack, at most one made again");
        }
    }

    // what the library reports is located where the call is written, in the module of the procedure that makes it: a call statement, and one an If runs.
    [TestMethod]
    public async Task WhatAnExtensionReports_IsWhereTheCompiledCallIsWritten()
    {
        var run = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Dim I As Long",
            "    For I = 1 To 2",
            "        Probe.Mark \"each\"",
            "        If I = 2 Then Probe.Mark \"last\"",
            "    Next",
            "End Sub"), reports: true);

        CollectionAssert.AreEqual(new[] { "Passed each Program", "Passed each Program", "Passed last Program" },
            run.Reports.Split(" ; ").Select(report => report.Split('@')[0]).ToArray());
        if (Counted(run, "Main") is { } main)
        {
            Assert.AreEqual(3L, main.LibraryCalls, "the probe's calls Main made");
        }
    }

    // MS-VBAL §5.6.9.5: the library compares through the session's operator, which reads the Option Compare of the module whose procedure made the call.
    [TestMethod]
    [DataRow("Binary", "False")]
    [DataRow("Text", "True")]
    public async Task AnExtensionThatCompares_ComparesAsTheModuleOfTheCompiledCaller(string compare, string expected)
    {
        var run = await AssertAlikeAsync(ModuleWorkspace.StandardModule("Program",
            $"Option Compare {compare}",
            "Public Sub Main()",
            "    Dim I As Long",
            "    For I = 1 To 2",
            "        Probe.Matches \"duck\", \"DUCK\"",
            "    Next",
            "End Sub"), reports: true);

        CollectionAssert.AreEqual(new[] { $"Passed {expected} Program", $"Passed {expected} Program" },
            run.Reports.Split(" ; ").Select(report => report.Split('@')[0]).ToArray());
        if (Counted(run, "Main") is { } main)
        {
            Assert.AreEqual(2L, main.LibraryCalls, "the probe's calls Main made");
        }
    }

    // MS-VBAL §5.6.9.5: a recursion in a module that compares text, whose leaf compares through the library, called from a module that compares binary. The
    // library compares as the module of the procedure that makes the call, read with no frame made of any activation on the stack.
    [TestMethod]
    public async Task AnExtensionThatComparesAtTheLeafOfARecursion_ComparesAsItsCallersModule_WithNoFrame()
    {
        const int Deep = 20;
        var run = await AssertAlikeAsync(ModuleWorkspace.StandardModule("Program",
            "Option Compare Binary",
            "Public Sub Main()",
            $"    Descend {Deep}",
            "End Sub"), reports: true, modules: [("Texts", ModuleWorkspace.StandardModule("Texts",
            "Option Compare Text",
            "Public Sub Descend(ByVal N As Long)",
            "    If N = 0 Then",
            "        Probe.Matches \"duck\", \"DUCK\"",
            "    Else",
            "        Descend N - 1",
            "    End If",
            "End Sub"))]);

        CollectionAssert.AreEqual(new[] { "Passed True Texts" }, run.Reports.Split(" ; ").Select(report => report.Split('@')[0]).ToArray());
        if (Counted(run, "Descend") is { } descend)
        {
            Assert.AreEqual((0L, 0L, 1L), (descend.Frames, descend.SupportCalls, descend.LibraryCalls),
                "frames made of Descend's activations, statements the interpreter ran for it, and the probe's calls it made");
        }
    }

    // what the library throws is error 51 of the call, which the compiled procedure's handler takes with the line of the call (Erl), as the interpreted
    // procedure's does.
    [TestMethod]
    public async Task WhatAnExtensionThrows_IsHandledByTheCompiledCaller()
    {
        var run = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Dim I As Long",
            "    On Error GoTo Failed",
            "    For I = 1 To 2",
            "        Probe.Boom",
            "    Next",
            "    Exit Sub",
            "Failed:",
            "    Debug.Print Err.Number & \":\" & I & \":\" & Erl",
            "End Sub"));

        StringAssert.Contains(run.Observed, "| 51:1:");
        if (Counted(run, "Main") is { } main)
        {
            Assert.AreEqual(2L, main.LibraryCalls, "the probe's call Main made, and its handler's of Erl");
        }
    }

    // a call compiled code made is never made again, even when the instruction it is in fails after it and the handler takes the error. Tally counts its
    // calls and Quiet's.
    [TestMethod]
    public async Task AnExtensionCall_IsMadeOnce()
    {
        var run = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Dim I As Long, X As Double, Zero As Long",
            "    On Error GoTo Handled",
            "    For I = 1 To 1",
            "        Probe.Quiet",
            "        X = Probe.Tally() + 1 / Zero",
            "    Next",
            "    Exit Sub",
            "Handled:",
            "    Debug.Print Err.Number & \":\" & Probe.Tally()",
            "End Sub"));

        StringAssert.Contains(run.Observed, "| 11:3 |");
        if (Counted(run, "Main") is { } main)
        {
            Assert.IsGreaterThanOrEqualTo(2L, main.LibraryCalls, "the probe's calls Main made: Quiet's and the first Tally's, and the handler's if it made it");
        }
    }

    // a call of an extension that fails is made once, though it may have done something before it failed: the handler takes its error, and the instruction
    // is not run again. Refuse counts its call and fails it with error 5; Tally counts them.
    [TestMethod]
    public async Task AnExtensionCallThatFails_IsMadeOnce()
    {
        var run = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Dim R As Long",
            "    On Error Resume Next",
            "    R = 1 + Probe.Refuse()",
            "    Debug.Print Err.Number; Probe.Tally()",
            "End Sub"));

        StringAssert.Contains(run.Observed, " 5  2 ");
    }

    // a call the library answers with no value and no error, an internal error of the library's, is made as many times as the interpreter makes it:
    // compiled code does not give it to the interpreter to make again. How the run ends is the same in either engine.
    [TestMethod]
    public async Task AnExtensionCallAnsweredWithNothing_IsMadeAsTheInterpreterMakesIt()
    {
        CompiledExecutionTests.RequirePayloads();
        var program = Program(
            "Public Sub Main()",
            "    Dim I As Long",
            "    For I = 1 To 2",
            "        Probe.Unanswered",
            "    Next",
            "End Sub");
        ProbeLibrary interpretedProbe = new(), compiledProbe = new();
        var interpreted = await RunAsync(program, VBExecutionEngine.Interpreter, interpretedProbe, reports: false);
        var compiled = await RunAsync(program, VBExecutionEngine.Compiled, compiledProbe, reports: false);

        Assert.AreEqual(interpreted.Observed, compiled.Observed);
        Assert.IsGreaterThan(0, interpretedProbe.Counted, "the interpreter made no call of the probe");
        Assert.AreEqual(interpretedProbe.Counted, compiledProbe.Counted, "the probe's calls made, interpreted and compiled");
        if (Counted(compiled, "Main") is { } main)
        {
            Assert.AreEqual(compiledProbe.Counted, main.LibraryCalls, "the probe's calls Main made");
        }
    }

    // a function and a Sub of more than three parameters: each argument is given to its own parameter, in order, and the call is made once.
    [TestMethod]
    public async Task AnExtensionGivenFiveArguments_IsGivenEachInItsPlace()
    {
        var run = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Dim I As Long, R As Long, V As Variant, S As String",
            "    V = 2.5: S = \"s\"",
            "    For I = 1 To 2",
            "        R = Probe.Measure(I, I + 5, I + 10, I / 2, I + 7) + R",
            "        Probe.Note R, S & I, I, V, S",
            "    Next",
            "End Sub"), reports: true);

        CollectionAssert.AreEqual(new[] { "Passed 1/6/11/0.5/8 Program", "Passed 5/s1/1/2.5/s Program", "Passed 2/7/12/1/9 Program", "Passed 12/s2/2/2.5/s Program" },
            run.Reports.Split(" ; ").Select(report => report.Split('@')[0]).ToArray());
        if (Counted(run, "Main") is { } main)
        {
            Assert.AreEqual(4L, main.LibraryCalls, "the probe's calls Main made");
        }
    }
}
