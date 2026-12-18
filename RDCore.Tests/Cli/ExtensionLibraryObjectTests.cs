using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Hosting;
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
}
