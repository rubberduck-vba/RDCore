using RDCore.CLI.Host.Handlers;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Build;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Hosting;
using RDCore.SDK.Workspace;
using System.Text.Json.Nodes;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// The objects of a library an extension provides (<see cref="SDK.Extensibility.Libraries.IExtensionRuntime.Wrap"/>), used from RD-VBA: an object of the
/// library's class whose members its provider answers, one object for one of the library's own, what it holds kept alive for as long as it lives, and the
/// errors a provider raises for a call it cannot make, described as RD-VBA describes them.
/// </summary>
[TestClass]
public sealed class ExtensionLibraryObjectTests
{
    private static readonly (string Name, string Source)[] Egg =
    [
        ("Egg", ClassModule("Egg", "Option Explicit", "Private Sub Class_Terminate()", "    Debug.Print \"egg gone\"", "End Sub")),
    ];

    private static string Program(params string[] body) => StandardModule("Program", ["Option Explicit", "Public Sub Main()", .. body, "End Sub"]);

    [TestMethod]
    public async Task AnObjectOfTheLibrary_IsAnObjectOfItsClass_WhoseMembersItsProviderAnswers()
    {
        var output = await RunAsync([], Program(
            "Dim box As Shelf.Box",
            "Set box = Shelf.Labelled(\"eggs\")",
            "Debug.Print box.Label",
            "Debug.Print TypeName(box)",
            "Debug.Print TypeOf box Is Shelf.Box"), new ShelfLibrary().Libraries);

        CollectionAssert.AreEqual(new[] { "eggs", "Box", "True" }, output);
    }

    // the same handle is the same object, by reference: two handles that are equal records are two objects.
    [TestMethod]
    public async Task TheSameHandle_IsTheSameObject_AndTwoEqualHandles_AreTwoObjects()
    {
        var output = await RunAsync([], Program(
            "Debug.Print Shelf.Same() Is Shelf.Same()",
            "Debug.Print Shelf.Twin() Is Shelf.Twin()"), new ShelfLibrary().Libraries);

        CollectionAssert.AreEqual(new[] { "True", "False" }, output);
    }

    // the box holds the egg: the egg outlives the expression that made it, and goes with the box, which the library is then told of.
    [TestMethod]
    public async Task WhatAnObjectHolds_LivesAsLongAsTheObject_AndTheLibraryIsToldWhenItGoes()
    {
        var shelf = new ShelfLibrary();

        var output = await RunAsync(Egg, Program(
            "Dim box As Shelf.Box",
            "Set box = Shelf.Pack(New Egg)",
            "Debug.Print TypeName(box.Content)",
            "Set box = Nothing",
            "Debug.Print \"unpacked\""), shelf.Libraries);

        CollectionAssert.AreEqual(new[] { "Egg", "egg gone", "unpacked" }, output);
        Assert.HasCount(1, shelf.Released);
    }

    // the session tells the library its box goes with the turn given up; the egg's Class_Terminate is RD-VBA code, and runs with the turn all the same, as
    // the handler of an event raised during that call does.
    [TestMethod]
    public async Task TheClassTerminateOfWhatAnObjectHeld_RunsWithTheTurn()
    {
        var shelf = new ShelfLibrary();
        (string, string)[] witnessingEgg =
        [
            ("Egg", ClassModule("Egg", "Option Explicit", "Private Sub Class_Terminate()", "    Shelf.Witness", "End Sub")),
        ];

        await RunAsync(witnessingEgg, Program("Dim box As Shelf.Box", "Set box = Shelf.Pack(New Egg)", "Set box = Nothing"), shelf.Libraries);

        CollectionAssert.AreEqual(new[] { true }, shelf.Witnessed);
    }

    [TestMethod]
    public async Task AnArgumentTheProviderDoesNotTake_IsError5_DescribedAsRDVBADescribesIt()
    {
        var output = await RunAsync([], Program(
            "On Error Resume Next",
            "Shelf.Open \"not a box\"",
            "Debug.Print Err.Number",
            "Debug.Print Err.Description = Error(5)"), new ShelfLibrary().Libraries);

        CollectionAssert.AreEqual(new[] { "5", "True" }, output);
    }

    [TestMethod]
    public async Task AMemberTheProviderDoesNotHave_IsError438_DescribedAsRDVBADescribesIt()
    {
        var output = await RunAsync([], Program(
            "On Error Resume Next",
            "Shelf.Labelled(\"eggs\").Shake",
            "Debug.Print Err.Number",
            "Debug.Print Err.Description = Error(438)"), new ShelfLibrary().Libraries);

        CollectionAssert.AreEqual(new[] { "438", "True" }, output);
    }

    // a library's class keeps its own answer to a late-bound Let of a property that can only be read: error 451, and its provider is not asked to read it.
    [TestMethod]
    public async Task ALateBoundLetOfAReadOnlyProperty_IsError451_AndDoesNotReadIt()
    {
        var output = await RunAsync([], Program(
            "Dim box As Object",
            "Set box = Shelf.Labelled(\"eggs\")",
            "On Error Resume Next",
            "box.Weight = 5",
            "Debug.Print Err.Number"), new ShelfLibrary().Libraries);

        CollectionAssert.AreEqual(new[] { "451" }, output);
    }

    // a member of a library's class that takes an object is given Nothing, and no Empty: a type mismatch, and its provider is not called (MS-VBA, observed in
    // Excel with MSXML), where a class written in VBA is given Nothing for it.
    [TestMethod]
    [DataRow("box.Stack Empty", "13", "", DisplayName = "late-bound call, Empty")]
    [DataRow("box.Stack Nothing", "0", "Stack", DisplayName = "control: late-bound call, Nothing")]
    [DataRow("box.Owner = Empty", "13", "", DisplayName = "late-bound Let, Empty")]
    [DataRow("box.Owner = Nothing", "0", "Owner", DisplayName = "control: late-bound Let, Nothing")]
    [DataRow("CallByName box, \"Stack\", VbMethod, Empty", "13", "", DisplayName = "CallByName, Empty")]
    [DataRow("CallByName box, \"Stack\", VbMethod, Nothing", "0", "Stack", DisplayName = "control: CallByName, Nothing")]
    public async Task TheLiteralEmpty_GivenToAnObjectParameterOfTheLibrary_IsATypeMismatch(string statement, string expected, string taken)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var shelf = new ShelfLibrary();

            var output = await RunAsync([], Program(
                "Dim box As Object",
                "Set box = Shelf.Labelled(\"eggs\")",
                "On Error Resume Next",
                statement,
                "Debug.Print Err.Number"), shelf.Libraries, engine);

            Assert.AreEqual(expected, string.Join(" | ", output), engine.ToString());
            Assert.AreEqual(taken, string.Join(" ", shelf.Taken), engine.ToString());
        }
    }

    // a machine a host leaves after a break (the run's deadline) is disposed: what its program held, in a local of the activation the break left on the
    // stack or in a module variable, is let go of then, so that a library's object (a transaction, a connection) is given back. Before the dispose, the
    // break lets go of nothing: the session stays as the program made it.
    [TestMethod]
    [DataRow("Local", VBExecutionEngine.Interpreter)]
    [DataRow("Local", VBExecutionEngine.Compiled)]
    [DataRow("Kept", VBExecutionEngine.Interpreter)]
    [DataRow("Kept", VBExecutionEngine.Compiled)]
    public async Task AnObjectOfTheLibrary_HeldByAMachineLeftAfterABreak_IsLetGoOfWhenTheMachineIsDisposed(string procedure, VBExecutionEngine engine)
    {
        var shelf = new ShelfLibrary();
        var program = StandardModule("Program", [
            "Option Explicit",
            "Private Held As Shelf.Box",
            "Public Sub Main()",
            "End Sub",
            "Public Sub Local()",
            "Dim box As Shelf.Box",
            "Set box = Shelf.Labelled(\"local\")",
            "Shelf.Break",
            "Debug.Print \"not reached\"",
            "End Sub",
            "Public Sub Kept()",
            "Set Held = Shelf.Labelled(\"kept\")",
            "Shelf.Break",
            "End Sub"]);

        await InspectAsync([], program, async (provider, first, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.Completed, first.Outcome, first.ErrorMessage);
            var machine = new ProgramMachine(provider, NSubstitute.Substitute.For<IErrorDetailsRecorder>(), ownsSession: true);

            var invocation = new ProgramInvocation("Program", procedure, new Dictionary<string, JsonNode?>());
            var broken = await machine.InvokeAsync(invocation, CancellationToken.None).WaitAsync(AnswerGuard);
            Assert.AreEqual(ExecutionOutcome.Interrupted, broken.Outcome, broken.ErrorMessage);
            Assert.IsEmpty(shelf.Released, "a break lets go of nothing");

            await machine.DisposeAsync();

            Assert.HasCount(1, shelf.Released);
        }, libraries: shelf.Libraries, engine: engine);
    }

    // a class the library does not have is the provider's defect: the call fails as a call that throws does, naming the library.
    [TestMethod]
    public async Task AnObjectOfAClassTheLibraryDoesNotHave_IsAnErrorOfTheCall_ThatNamesTheLibrary()
    {
        var ran = await RunUnattendedAsync([], Program("Dim crate As Object", "Set crate = Shelf.Crate()"), new ShelfLibrary().Libraries);

        Assert.AreEqual(ExecutionOutcome.RuntimeError, ran.Outcome, ran.ErrorMessage);
        StringAssert.Contains(ran.ErrorVerbose, $"'{ShelfLibrary.Name}'");
    }

    // a library's own error is trapped as any other, with its number, description and source; with none given, the description is RD-VBA's for the
    // number (Application-defined or object-defined error for one RD-VBA does not describe) and the source the project's, as Err.Raise gives them.
    // "same" is what Err.Raise of the number with no description and no source gives.
    [TestMethod]
    [DataRow("vbObjectError + 4001", ", \"A row with this key already exists.\", \"RDData\"", "-2147217503|A row with this key already exists.|RDData")]
    [DataRow("5", "", "5|same|same")]
    [DataRow("vbObjectError + 4001", "", "-2147217503|same|same")]
    [DataRow("vbObjectError + 4001", ", , \"RDData\"", "-2147217503|same|RDData")]
    public async Task ALibrarysOwnError_HasItsNumberDescriptionAndSource_OrThoseOfErrRaise(string number, string rest, string expected)
    {
        var output = await RunAsync([], Program(
            "Dim description As String, source As String",
            "On Error Resume Next",
            "Err.Raise " + number,
            "description = Err.Description",
            "source = Err.Source",
            "Err.Clear",
            "Shelf.Fail " + number + rest,
            "Debug.Print Err.Number & \"|\" & IIf(Err.Description = description, \"same\", Err.Description) & \"|\" & _",
            "    IIf(Err.Source = source, \"same\", Err.Source)"),
            new ShelfLibrary().Libraries);

        CollectionAssert.AreEqual(new[] { expected }, output);
    }

    // RDJson's own conversions, given to the library: a Dictionary as the JSON text JsonValue.Serialize writes, a Date through typed leaves back as a
    // Date (text would read back as a String), and an object of the workspace filled from a JSON object.
    [TestMethod]
    public async Task TheLibrarysJson_IsRDJsons()
    {
        (string, string)[] account = [("Account", ClassModule("Account", "Option Explicit", "Public Name As String"))];

        var output = await RunAsync(account, Program(
            "Dim d As Object",
            "Set d = CreateObject(\"Scripting.Dictionary\")",
            "d.Add \"a\", 1",
            "Debug.Print Shelf.Json(d)",
            "Debug.Print TypeName(Shelf.Typed(#12/18/2026 2:30:15 PM#)) & \" \" & Shelf.Typed(#12/18/2026 2:30:15 PM#)",
            "Dim a As New Account",
            "Shelf.Fill a, \"{\"\"Name\"\":\"\"x\"\",\"\"Unknown\"\":1}\"",
            "Debug.Print a.Name"), new ShelfLibrary().Libraries);

        CollectionAssert.AreEqual(new[] { "{\"a\":1}", "Date 12/18/2026 2:30:15 PM", "x" }, output);
    }

    // a JSON number given to a String is written as an assignment writes it, by the session's regional settings.
    [TestMethod]
    [DataRow(".")]
    [DataRow(",")]
    public async Task AJsonNumber_ForAString_IsWrittenByTheSessionsRegionalSettings(string decimalSymbol)
    {
        var output = await RunAsync(Program("Debug.Print Shelf.AsText(\"1.5\")"), new ShelfLibrary().Libraries,
            profile => profile with { RegionalSettings = RDCore.SDK.Runtime.RegionalSettings.Default with { DecimalSymbol = decimalSymbol } });

        CollectionAssert.AreEqual(new[] { $"1{decimalSymbol}5" }, output);
    }

    // a library's call is given the run's cancellation, which ending the run cancels: a call that waits on a server ends with the run.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public Task ALibrarysCall_IsGivenTheRunsCancellation(VBExecutionEngine engine)
    {
        var shelf = new ShelfLibrary();
        return InspectAsync([], Program("Do While Shelf.Spin()", "Loop"), (_, first, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.Interrupted, first.Outcome, first.ErrorMessage);
            Assert.IsTrue(shelf.Given.All(token => token.CanBeCanceled), "each call is given the run's");
            Assert.IsTrue(shelf.Given[^1].IsCancellationRequested, "the run's, which ending the run cancelled");
            return Task.CompletedTask;
        }, cancelWhen: _ => shelf.Spun.Task, libraries: shelf.Libraries, engine: engine);
    }

    // a run that is not under a debugger, cancelled while it is in a library's call: the program is interrupted, whatever the library answers once cancelled,
    // and what it made of the session stays, as after any break. An error the library raises for the cancellation is not the program's.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, WaitEnd.Returns)]
    [DataRow(VBExecutionEngine.Interpreter, WaitEnd.RaisesAnError)]
    [DataRow(VBExecutionEngine.Interpreter, WaitEnd.Throws)]
    [DataRow(VBExecutionEngine.Compiled, WaitEnd.Returns)]
    [DataRow(VBExecutionEngine.Compiled, WaitEnd.RaisesAnError)]
    [DataRow(VBExecutionEngine.Compiled, WaitEnd.Throws)]
    public Task ALibrarysCallInProgress_WhenTheRunIsCancelled_InterruptsTheProgram(VBExecutionEngine engine, WaitEnd cancelled)
    {
        var shelf = new ShelfLibrary { OnCancelled = cancelled, Holds = true };
        var program = StandardModule("Program", ["Option Explicit", "Public Runs As Long", "Public Sub Main()", "Runs = Runs + 1",
            "Debug.Print Runs & \"|\" & Err.Number", "Shelf.Wait", "Debug.Print \"after\"", "End Sub"]);
        return InspectAsync([], program, async (_, first, runAgain) =>
        {
            Assert.IsTrue(shelf.WaitCancelled, "the call was ended by its cancellation");
            Assert.AreEqual(ExecutionOutcome.Interrupted, first.Outcome, first.ErrorMessage);
            Assert.AreEqual("1|0", string.Join(";", first.Output.Select(line => line.Trim())));

            shelf.Holds = false;
            var again = await runAgain().WaitAsync(AnswerGuard);
            Assert.AreEqual(ExecutionOutcome.Completed, again.Outcome, again.ErrorMessage);
            Assert.AreEqual("2|0;after", string.Join(";", again.Output.Select(line => line.Trim())));
        }, cancelWhen: _ => shelf.Waiting.Task, libraries: shelf.Libraries, engine: engine);
    }

    // a program run under a debugger with the run's cancellation (a host's deadline) breaks there and waits; resumed, it goes on, and the calls it makes
    // from then on are given no cancellation: the one they had is cancelled, and would end each of them at once.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public Task ALibrarysCall_AfterTheProgramIsResumedFromItsCancellation_IsGivenNone(VBExecutionEngine engine)
    {
        var shelf = new ShelfLibrary();
        var program = StandardModule("Program", ["Option Explicit", "Public Sub Main()", "End Sub", "Public Sub Spinning()", "Do While Shelf.Spin()", "Loop",
            "End Sub"]);
        return InspectAsync([], program, async (provider, first, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.Completed, first.Outcome, first.ErrorMessage);
            var entry = ProgramRunner.EntryPointOf(provider.Session, ["Program"], new ProjectBuild { EntryPoint = "Program.Spinning" }, out var refusal);
            Assert.IsNotNull(entry, refusal);
            using var deadline = new CancellationTokenSource();
            var pipeline = RuntimeExecutionPipeline.Create(
                provider.Session, provider.Image, NSubstitute.Substitute.For<IErrorDetailsRecorder>(), deadline.Token, outside: provider.Outside);

            var running = provider.Execution.RunAsync(_ => pipeline, entry.Value.Procedure, debug: true, CancellationToken.None);
            await shelf.Spun.Task.WaitAsync(AnswerGuard);
            await deadline.CancelAsync();
            var broken = await running.WaitAsync(AnswerGuard);

            Assert.AreEqual(ExecutionOutcome.Suspended, broken.Outcome, broken.ErrorMessage);
            shelf.Resumed = true;
            var resumed = await provider.Execution.ResumeAsync(step: null, CancellationToken.None).WaitAsync(AnswerGuard);

            Assert.AreEqual(ExecutionOutcome.Completed, resumed.Outcome, resumed.ErrorMessage);
            Assert.IsFalse(shelf.Given[^1].IsCancellationRequested, "the call after the resume is not given the cancelled token");
        }, libraries: shelf.Libraries, engine: engine);
    }

    // the debugger's End of a program under it cancels the library's call the program is in, which ends at once instead of waiting on its server; the
    // program is ended, saying no error, whatever the library answers once cancelled and whatever handler the program has.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, WaitEnd.Returns, false)]
    [DataRow(VBExecutionEngine.Interpreter, WaitEnd.RaisesAnError, false)]
    [DataRow(VBExecutionEngine.Interpreter, WaitEnd.Throws, false)]
    [DataRow(VBExecutionEngine.Interpreter, WaitEnd.Returns, true)]
    [DataRow(VBExecutionEngine.Interpreter, WaitEnd.RaisesAnError, true)]
    [DataRow(VBExecutionEngine.Interpreter, WaitEnd.Throws, true)]
    [DataRow(VBExecutionEngine.Compiled, WaitEnd.Returns, false)]
    [DataRow(VBExecutionEngine.Compiled, WaitEnd.RaisesAnError, false)]
    [DataRow(VBExecutionEngine.Compiled, WaitEnd.Throws, false)]
    [DataRow(VBExecutionEngine.Compiled, WaitEnd.Returns, true)]
    [DataRow(VBExecutionEngine.Compiled, WaitEnd.RaisesAnError, true)]
    [DataRow(VBExecutionEngine.Compiled, WaitEnd.Throws, true)]
    public Task ALibrarysCallInProgress_UnderADebugger_IsCancelledByTheDebuggersEnd(VBExecutionEngine engine, WaitEnd cancelled, bool resumeNext)
    {
        var shelf = new ShelfLibrary { OnCancelled = cancelled };
        string[] body = ["Debug.Print \"before\"", "Shelf.Wait", "Debug.Print \"after\""];
        return InspectAsync([], Program(resumeNext ? ["On Error Resume Next", .. body] : body), async (provider, first, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Completed, first.Outcome, first.ErrorMessage);
            shelf.Holds = true;
            var running = runAgain();
            try
            {
                await shelf.Waiting.Task.WaitAsync(AnswerGuard);
                var ended = await new HostDebugTerminateHandler(provider).Handle(new HostDebugTerminateParams(), CancellationToken.None).WaitAsync(AnswerGuard);

                Assert.IsTrue(ended.Acted);
                Assert.IsTrue(shelf.WaitedOn.IsCancellationRequested, "the call waits on what the debugger's End cancels");
                var result = await running.WaitAsync(AnswerGuard);
                Assert.AreEqual(ExecutionOutcome.Halted, result.Outcome, result.ErrorMessage);
                Assert.IsTrue(shelf.WaitCancelled, "the call was ended by its cancellation, and not by its server");
            }
            finally
            {
                shelf.Let.Set();
            }
        }, debug: true, libraries: shelf.Libraries, engine: engine);
    }

    // a program the debugger's End ends there, once its library's call raised an error for its cancellation, keeps what it made of the session, or is
    // wiped as an End wipes it, as the End asked: the error is not the program's, and does not wipe it of its own.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, true, "1")]
    [DataRow(VBExecutionEngine.Interpreter, false, "3")]
    [DataRow(VBExecutionEngine.Compiled, true, "1")]
    [DataRow(VBExecutionEngine.Compiled, false, "3")]
    public Task ALibrarysCallInProgress_ThatRaisesAnErrorWhenTheDebuggerEndsTheProgram_WipesTheSessionAsTheEndAsked(
        VBExecutionEngine engine, bool wipe, string third)
    {
        var shelf = new ShelfLibrary { OnCancelled = WaitEnd.RaisesAnError };
        var program = StandardModule("Program",
            ["Option Explicit", "Public Runs As Long", "Public Sub Main()", "Runs = Runs + 1", "Debug.Print Runs", "Shelf.Wait", "End Sub"]);
        return InspectAsync([], program, async (provider, first, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Completed, first.Outcome, first.ErrorMessage);
            shelf.Holds = true;
            var running = runAgain();
            try
            {
                await shelf.Waiting.Task.WaitAsync(AnswerGuard);
                _ = await new HostDebugTerminateHandler(provider).Handle(new HostDebugTerminateParams { Wipe = wipe }, CancellationToken.None).WaitAsync(AnswerGuard);
                Assert.AreEqual(ExecutionOutcome.Halted, (await running.WaitAsync(AnswerGuard)).Outcome);
            }
            finally
            {
                shelf.Let.Set();
            }

            shelf.Holds = false;
            var after = await runAgain().WaitAsync(AnswerGuard);
            Assert.AreEqual(ExecutionOutcome.Completed, after.Outcome, after.ErrorMessage);
            Assert.AreEqual(third, string.Join("|", after.Output.Select(line => line.Trim())));
        }, debug: true, libraries: shelf.Libraries, engine: engine);
    }

    // a pause of a program under a debugger is not its end: the library's call the program is in goes on until its server answers, and the program then
    // waits.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public Task ALibrarysCallInProgress_UnderADebugger_IsNotCancelledByAPause(VBExecutionEngine engine)
    {
        var shelf = new ShelfLibrary();
        return InspectAsync([], Program("Debug.Print \"before\"", "Shelf.Wait", "Debug.Print \"after\""), async (provider, first, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Completed, first.Outcome, first.ErrorMessage);
            shelf.Holds = true;
            var running = runAgain();
            try
            {
                await shelf.Waiting.Task.WaitAsync(AnswerGuard);
                var paused = await new HostDebugPauseHandler(provider).Handle(new HostDebugPauseParams(), CancellationToken.None).WaitAsync(AnswerGuard);

                Assert.IsTrue(paused.Acted);
                Assert.IsTrue(shelf.WaitedOn.CanBeCanceled && !shelf.WaitedOn.IsCancellationRequested, "the call waits on the run's end, which a pause is not");
                shelf.Let.Set();
                var result = await running.WaitAsync(AnswerGuard);
                Assert.AreEqual(ExecutionOutcome.Suspended, result.Outcome, result.ErrorMessage);
                Assert.IsFalse(shelf.WaitCancelled, "the call was ended by its server");
            }
            finally
            {
                shelf.Let.Set();
                _ = await new HostDebugTerminateHandler(provider).Handle(new HostDebugTerminateParams(), CancellationToken.None).WaitAsync(AnswerGuard);
            }
        }, debug: true, libraries: shelf.Libraries, engine: engine);
    }

    // a program the debugger ends or pauses while it is in a library's call stops before the instruction after the call, as the interpreter stops it.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, true, "Shelf.Wait")]
    [DataRow(VBExecutionEngine.Interpreter, false, "Shelf.Wait")]
    [DataRow(VBExecutionEngine.Compiled, true, "Shelf.Wait")]
    [DataRow(VBExecutionEngine.Compiled, false, "Shelf.Wait")]
    [DataRow(VBExecutionEngine.Interpreter, false, "done = Shelf.Waited()")]
    [DataRow(VBExecutionEngine.Compiled, true, "done = Shelf.Waited()")]
    [DataRow(VBExecutionEngine.Compiled, false, "done = Shelf.Waited()")]
    public Task ALibrarysCallInProgress_WhenTheDebuggerEndsOrPausesTheProgram_NothingAfterItRuns(VBExecutionEngine engine, bool end, string call)
    {
        if (engine is VBExecutionEngine.Compiled)
        {
            CompiledExecutionTests.RequirePayloads();
        }

        var shelf = new ShelfLibrary();
        return InspectAsync([], Program("Dim done As Boolean", "Debug.Print \"before\"", call, "Debug.Print \"after\""), async (provider, first, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Completed, first.Outcome, first.ErrorMessage);
            shelf.Holds = true;
            var running = runAgain();
            try
            {
                await shelf.Waiting.Task.WaitAsync(AnswerGuard);
                var stopping = end
                    ? new HostDebugTerminateHandler(provider).Handle(new HostDebugTerminateParams(), CancellationToken.None)
                    : new HostDebugPauseHandler(provider).Handle(new HostDebugPauseParams(), CancellationToken.None);
                Assert.IsTrue((await stopping.WaitAsync(AnswerGuard)).Acted);
                shelf.Let.Set();
                var result = await running.WaitAsync(AnswerGuard);

                Assert.AreEqual(end ? ExecutionOutcome.Halted : ExecutionOutcome.Suspended, result.Outcome, result.ErrorMessage);
                Assert.AreEqual("before", string.Join("|", result.Output.Select(line => line.Trim())));
            }
            finally
            {
                shelf.Let.Set();
                _ = await new HostDebugTerminateHandler(provider).Handle(new HostDebugTerminateParams(), CancellationToken.None).WaitAsync(AnswerGuard);
            }
        }, debug: true, libraries: shelf.Libraries, engine: engine);
    }
}
