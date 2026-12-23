using RDCore.Runtime.LanguageCore.Errors;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Hosting;
using RDCore.SDK.Workspace;
using System.Text.Json.Nodes;

namespace RDCore.Tests.Cli;

/// <summary>
/// A machine of a program (<see cref="IProgramMachine"/>): a procedure invoked by name, with its arguments by their parameters' names and its value as JSON;
/// a member of a class invoked on a new object of the class; what ends an invocation otherwise; one invocation at a time; and a reset that a token cuts short,
/// in a <c>Class_Terminate</c> too.
/// </summary>
[TestClass]
public sealed class ProgramMachineTests
{
    // a cap on a hang, not a budget: each wait is on the invocation itself.
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(2);

    private static readonly (string Name, string Source)[] Classes =
    [
        ("Looping", ModuleWorkspace.ClassModule("Looping",
            "Private Sub Class_Terminate()",
            "Do",
            "Loop",
            "End Sub")),
        ("Counter", ModuleWorkspace.ClassModule("Counter",
            "Private Calls As Long",
            "Private Sub Class_Initialize()",
            "Trail = Trail & \"I\"",
            "End Sub",
            "Private Sub Class_Terminate()",
            "Trail = Trail & \"T\"",
            "End Sub",
            "Public Function Advance(ByVal By As Long) As Long",
            "Trail = Trail & \"A\"",
            "Calls = Calls + By",
            "Advance = Calls",
            "End Function",
            "Public Sub Touch()",
            "Trail = Trail & \"S\"",
            "End Sub",
            "Public Property Get Tally() As Long",
            "Tally = Calls",
            "End Property",
            "Public Property Let Limit(ByVal Value As Long)",
            "Trail = Trail & \"L\"",
            "End Property")),
        ("Keeper", ModuleWorkspace.ClassModule("Keeper",
            "Attribute VB_PredeclaredId = True",
            "Public Value As Long",
            "Private Sub Class_Initialize()",
            "Trail = Trail & \"K\"",
            "End Sub",
            "Private Sub Class_Terminate()",
            "Trail = Trail & \"X\"",
            "End Sub",
            "Public Function Raise(ByVal By As Long) As Long",
            "Value = Value + By",
            "Raise = Value",
            "End Function")),
        ("Failing", ModuleWorkspace.ClassModule("Failing",
            "Private Sub Class_Initialize()",
            "Trail = Trail & \"I\"",
            "Err.Raise 5",
            "End Sub",
            "Public Sub Touch()",
            "Trail = Trail & \"S\"",
            "End Sub")),
        ("Ending", ModuleWorkspace.ClassModule("Ending",
            "Private Sub Class_Terminate()",
            "Err.Raise 5",
            "End Sub",
            "Public Sub Touch()",
            "End Sub")),
    ];

    private static readonly string Program = string.Join("\r\n",
        "Public Trail As String",
        "Public Count As Long",
        "Public Held As Object",
        "Public Enum Shade",
        "Light = 1",
        "Dark = 2",
        "End Enum",
        "Public Sub Main()",
        "End Sub",
        "Public Function Add(ByVal A As Long, ByVal B As Long) As Long",
        "Add = A + B",
        "End Function",
        "Public Sub Bump()",
        "Count = Count + 1",
        "End Sub",
        "Public Function Current() As Long",
        "Current = Count",
        "End Function",
        "Public Function Defaulted(Optional ByVal N As Long = 7, Optional V As Variant) As String",
        "Defaulted = N & \" \" & IsMissing(V)",
        "End Function",
        "Public Function Fails() As Long",
        "Fails = 1 / 0",
        "End Function",
        "Public Sub LocalFails()",
        "Dim T As New Ending",
        "T.Touch",
        "End Sub",
        "Public Sub Ends()",
        "End",
        "End Sub",
        "Public Sub Forever()",
        "Do",
        "Loop",
        "End Sub",
        "Public Sub WriteForever(ByVal Path As String)",
        "Open Path For Output As #1",
        "Do",
        "Loop",
        "End Sub",
        "Public Function Record() As Object",
        "Set Record = CreateObject(\"Scripting.Dictionary\")",
        "Record.Add \"name\", \"x\"",
        "Record.Add \"items\", Array(1, 2)",
        "End Function",
        "Public Function Files() As Object",
        "Set Files = CreateObject(\"Scripting.FileSystemObject\")",
        "End Function",
        "Public Function ShadeOf(ByVal S As Shade) As Long",
        "ShadeOf = S * 10",
        "End Function",
        "Public Function Doubled(ByVal N As LongPtr) As LongPtr",
        "Doubled = N * 2",
        "End Function",
        "Private Function Hidden() As Long",
        "Hidden = 1",
        "End Function",
        "Public Sub Hold()",
        "Set Held = New Looping",
        "End Sub",
        "Public Function TrailOf() As String",
        "TrailOf = Trail",
        "End Function",
        "Public Sub DropKeeper()",
        "Set Keeper = Nothing",
        "End Sub",
        "Public Function KeeperValue() As Long",
        "KeeperValue = Keeper.Value",
        "End Function",
        "");

    private static Task WithMachineAsync(Func<IProgramMachine, Task> act)
        => ModuleWorkspace.InspectAsync(Classes, Program, async (provider, first, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.Completed, first.Outcome, first.ErrorMessage);
            await using var machine = new ProgramMachine(provider, NSubstitute.Substitute.For<IErrorDetailsRecorder>(), ownsSession: false);
            await act(machine);
        });

    private static Task<ProgramInvocationResult> Invoke(IProgramMachine machine, string procedure, string arguments = "{}", CancellationToken token = default)
        => InvokeIn(machine, "Program", procedure, arguments, token);

    private static Task<ProgramInvocationResult> InvokeIn(
        IProgramMachine machine, string module, string procedure, string arguments = "{}", CancellationToken token = default)
        => machine.InvokeAsync(new ProgramInvocation(module, procedure, Arguments(arguments)), token).WaitAsync(Patience);

    private static Dictionary<string, JsonNode?> Arguments(string json)
        => JsonNode.Parse(json)!.AsObject().ToDictionary(pair => pair.Key, pair => pair.Value?.DeepClone(), StringComparer.Ordinal);

    private static void AssertReturned(string expected, ProgramInvocationResult result)
    {
        Assert.AreEqual(ExecutionOutcome.Completed, result.Outcome, result.ErrorMessage);
        Assert.IsTrue(result.HasValue, "a Function returns a value");
        Assert.AreEqual(expected, result.Value?.ToJsonString() ?? "null");
    }

    private static void AssertError(VBRuntimeErrorId expected, ProgramInvocationResult result)
    {
        Assert.AreEqual(ExecutionOutcome.RuntimeError, result.Outcome, result.ErrorMessage);
        Assert.AreEqual((int)expected, result.ErrorNumber, result.ErrorMessage);
    }

    // the module and the arguments are named as RD-VBA compares names, whatever the dictionary's comparer, in any order.
    [TestMethod]
    public Task AFunction_InvokedByName_ReturnsItsValue_ItsArgumentsMatchedToItsParametersByName()
        => WithMachineAsync(async machine =>
        {
            var invocation = new ProgramInvocation("program", "ADD", Arguments("""{"b":2,"A":40}"""));

            AssertReturned("42", await machine.InvokeAsync(invocation, default).WaitAsync(Patience));
        });

    // a Sub returns no value, and what it does is the machine's until a reset.
    [TestMethod]
    public Task ASub_CompletesWithNoValue_AndTheNextInvocationSeesWhatItDid()
        => WithMachineAsync(async machine =>
        {
            var bumped = await Invoke(machine, "Bump");
            await Invoke(machine, "Bump");

            Assert.AreEqual(ExecutionOutcome.Completed, bumped.Outcome, bumped.ErrorMessage);
            Assert.IsFalse(bumped.HasValue, "a Sub returns no value");
            AssertReturned("2", await Invoke(machine, "Current"));
        });

    // an Optional parameter given nothing is what a call that omits it passes: its default, or a missing Variant.
    [TestMethod]
    public Task AnOptionalParameterGivenNothing_IsWhatACallThatOmitsItPasses()
        => WithMachineAsync(async machine =>
        {
            AssertReturned("\"7 True\"", await Invoke(machine, "Defaulted"));
            AssertReturned("\"3 False\"", await Invoke(machine, "Defaulted", """{"n":3,"v":null}"""));
        });

    // the errors a call raises at its arguments, before the procedure runs: it does not run. The result names the parameter that is given nothing, or a value
    // it does not take, as the procedure declares it, and none for an argument that names no parameter, or one that is named already.
    [TestMethod]
    [DataRow("""{"A":1,"B":2,"C":3}""", VBRuntimeErrorId.NamedArgumentNotFound, null, DisplayName = "an argument no parameter has")]
    [DataRow("""{"A":1}""", VBRuntimeErrorId.ArgumentNotOptional, "B", DisplayName = "a parameter that is not Optional, given nothing")]
    [DataRow("""{"a":"x","B":2}""", VBRuntimeErrorId.TypeMismatch, "A", DisplayName = "a value of no parameter's type")]
    [DataRow("""{"A":null,"B":2}""", VBRuntimeErrorId.InvalidUseOfNull, "A", DisplayName = "null for a Long")]
    [DataRow("""{"A":1,"a":2,"B":3}""", VBRuntimeErrorId.NamedArgumentNotFound, null, DisplayName = "one parameter named twice")]
    public Task AnArgumentThatDoesNotBind_IsARunTimeError_RaisedBeforeTheProcedureRuns(string arguments, VBRuntimeErrorId expected, string? named)
        => WithMachineAsync(async machine =>
        {
            await Invoke(machine, "Bump");
            var refused = await Invoke(machine, "Add", arguments);

            AssertError(expected, refused);
            Assert.AreEqual(named, refused.RefusedArgument);

            // an error at the arguments ends nothing: what the program did is still there.
            AssertReturned("1", await Invoke(machine, "Current"));
        });

    // what an error at the arguments says beyond its description is the result's ErrorVerbose, as it is a run's.
    [TestMethod]
    public Task AnArgumentThatDoesNotBind_SaysWhichInErrorVerbose()
        => WithMachineAsync(async machine =>
        {
            var refused = await Invoke(machine, "Add", """{"A":1,"B":2,"C":3}""");

            AssertError(VBRuntimeErrorId.NamedArgumentNotFound, refused);
            Assert.AreEqual(string.Format(RDCore.Runtime.Support.Resources.Host_NamedArgumentNotFound_Verbose, "Add", "C"), refused.ErrorVerbose);
        });

    // MS-VBAL §5.2.3.4: an argument of an Enum parameter is a Long.
    [TestMethod]
    public Task AnEnumParameter_TakesANumber()
        => WithMachineAsync(async machine => AssertReturned("20", await Invoke(machine, "ShadeOf", """{"S":2}""")));

    // MS-VBAL §2.2: a LongPtr parameter takes a number and a LongPtr Function returns one, as wide as LongLong in the 64-bit environment the workspace
    // runs in: 3000000000 is past a Long's range.
    [TestMethod]
    public Task ALongPtrParameter_TakesANumber_AndALongPtrReturnedIsOne()
        => WithMachineAsync(async machine => AssertReturned("6000000000", await Invoke(machine, "Doubled", """{"N":3000000000}""")));

    // the value a Function returns is JSON, as JsonValues writes it; one that has none is error 13.
    [TestMethod]
    public Task AnObjectReturned_IsItsJsonValue_AndOneThatHasNoneIsATypeMismatch()
        => WithMachineAsync(async machine =>
        {
            AssertReturned("""{"name":"x","items":[1,2]}""", await Invoke(machine, "Record"));
            var files = await Invoke(machine, "Files");

            AssertError(VBRuntimeErrorId.TypeMismatch, files);
            Assert.IsNull(files.RefusedArgument, "the value returned is no argument");
        });

    // a procedure the module does not declare as one of its public procedures, or a module the program does not have.
    [TestMethod]
    [DataRow("Program", "Nothing", DisplayName = "no such procedure")]
    [DataRow("Program", "Hidden", DisplayName = "a Private procedure")]
    [DataRow("Program", "Count", DisplayName = "a variable")]
    [DataRow("Elsewhere", "Add", DisplayName = "no such module")]
    [DataRow("Looping", "Class_Terminate", DisplayName = "a Private procedure of a class")]
    [DataRow("Counter", "Calls", DisplayName = "a variable of a class")]
    [DataRow("Counter", "Limit", DisplayName = "a Property Let of a class")]
    [DataRow("Collection", "Count", DisplayName = "a class of a library")]
    public Task AProcedureThatIsNotThere_IsNotFound(string module, string procedure)
        => WithMachineAsync(async machine =>
        {
            var result = await machine.InvokeAsync(new ProgramInvocation(module, procedure, new Dictionary<string, JsonNode?>()), default).WaitAsync(Patience);

            Assert.AreEqual(ExecutionOutcome.NotFound, result.Outcome, result.ErrorMessage);
            Assert.IsFalse(string.IsNullOrEmpty(result.ErrorMessage), "the result says what is not there");
            Assert.IsFalse(result.EndedProgram, "nothing ran");
        });

    // a member of a class that is not predeclared runs on a new object of the class, made for the invocation: its Class_Initialize runs before the member,
    // and its Class_Terminate once the value is taken, before the invocation ends. What the member did to the object goes with it.
    [TestMethod]
    public Task AMemberOfAClass_RunsOnANewObject_InitializedBeforeItAndTerminatedAfterIt()
        => WithMachineAsync(async machine =>
        {
            AssertReturned("2", await InvokeIn(machine, "Counter", "Advance", """{"By":2}"""));
            AssertReturned("3", await InvokeIn(machine, "counter", "ADVANCE", """{"by":3}"""));

            AssertReturned("\"IATIAT\"", await Invoke(machine, "TrailOf"));
        });

    // a Sub and a Property Get of a class are invoked as a Function is.
    [TestMethod]
    public Task ASubAndAPropertyGetOfAClass_AreInvokedOnANewObject()
        => WithMachineAsync(async machine =>
        {
            var touched = await InvokeIn(machine, "Counter", "Touch");

            Assert.AreEqual(ExecutionOutcome.Completed, touched.Outcome, touched.ErrorMessage);
            Assert.IsFalse(touched.HasValue, "a Sub returns no value");
            AssertReturned("0", await InvokeIn(machine, "Counter", "Tally"));
            AssertReturned("\"ISTIT\"", await Invoke(machine, "TrailOf"));
        });

    // MS-VBAL §5.2.4.1.2: a member of a class whose VB_PredeclaredId is True runs on the class's default instance, the program's: the first reference makes
    // it and its Class_Initialize runs then, once. It keeps its state from one invocation to the next, and no invocation terminates it.
    [TestMethod]
    public Task AMemberOfAPredeclaredClass_RunsOnItsDefaultInstance_WhichKeepsItsStateBetweenInvocations()
        => WithMachineAsync(async machine =>
        {
            AssertReturned("2", await InvokeIn(machine, "Keeper", "Raise", """{"By":2}"""));
            AssertReturned("5", await InvokeIn(machine, "keeper", "RAISE", """{"by":3}"""));

            AssertReturned("5", await Invoke(machine, "KeeperValue"));
            AssertReturned("\"K\"", await Invoke(machine, "TrailOf"));
        });

    // a default instance the program sets to Nothing is let go of, and its Class_Terminate runs: the next invocation's reference makes another, initialized
    // again. A reset lets go of it as well.
    [TestMethod]
    public Task ADefaultInstanceSetToNothingOrReset_IsMadeAgainByTheNextInvocation()
        => WithMachineAsync(async machine =>
        {
            AssertReturned("2", await InvokeIn(machine, "Keeper", "Raise", """{"By":2}"""));
            await Invoke(machine, "DropKeeper");
            AssertReturned("3", await InvokeIn(machine, "Keeper", "Raise", """{"By":3}"""));
            AssertReturned("\"KXK\"", await Invoke(machine, "TrailOf"));

            Assert.IsTrue(await machine.ResetAsync(default).WaitAsync(Patience), "the machine is reset");
            AssertReturned("4", await InvokeIn(machine, "Keeper", "Raise", """{"By":4}"""));
        });

    // an error the Class_Initialize leaves unhandled is the invocation's run-time error, raised before the member runs; it ends nothing of the program.
    [TestMethod]
    public Task AnErrorTheClassInitializeLeavesUnhandled_IsARunTimeError_AndTheMemberDoesNotRun()
        => WithMachineAsync(async machine =>
        {
            var failed = await InvokeIn(machine, "Failing", "Touch");

            AssertError(VBRuntimeErrorId.InvalidProcedureCallOrArgument, failed);
            Assert.IsNull(failed.RefusedArgument, "the error is the object's, and no argument's");
            var trail = await Invoke(machine, "TrailOf");
            Assert.AreEqual(ExecutionOutcome.Completed, trail.Outcome, trail.ErrorMessage);
            var said = trail.Value!.GetValue<string>();
            StringAssert.StartsWith(said, "I", "the Class_Initialize ran");
            Assert.DoesNotContain("S", said, "the member did not run");
        });

    // the arguments of a member of a class bind as a standard module's do, and its Me is no parameter an argument names. A name no parameter has is refused
    // before the object is made; a value that does not convert, or none for a parameter that is not Optional, once it is made, and it is let go of. The
    // member runs in none of them.
    [TestMethod]
    [DataRow("""{"Me":null,"By":1}""", VBRuntimeErrorId.NamedArgumentNotFound, null, "", DisplayName = "an argument named Me")]
    [DataRow("""{"By":1,"Step":2}""", VBRuntimeErrorId.NamedArgumentNotFound, null, "", DisplayName = "an argument no parameter has")]
    [DataRow("""{"By":"x"}""", VBRuntimeErrorId.TypeMismatch, "By", "IT", DisplayName = "a value of no parameter's type")]
    [DataRow("{}", VBRuntimeErrorId.ArgumentNotOptional, "By", "IT", DisplayName = "a parameter that is not Optional, given nothing")]
    public Task AnArgumentOfAMemberOfAClassThatDoesNotBind_IsARunTimeError_AndTheMemberDoesNotRun(
        string arguments, VBRuntimeErrorId expected, string? named, string trail)
        => WithMachineAsync(async machine =>
        {
            var refused = await InvokeIn(machine, "Counter", "Advance", arguments);

            AssertError(expected, refused);
            Assert.AreEqual(named, refused.RefusedArgument);
            AssertReturned($"\"{trail}\"", await Invoke(machine, "TrailOf"));
        });

    // a document module's object is its host's document: a machine invokes no member of one.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public Task AMemberOfADocumentModule_IsNotFound()
        => ModuleWorkspace.InspectAsync([], "Public Sub Main()\r\nEnd Sub\r\n", async (provider, first, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.Completed, first.Outcome, first.ErrorMessage);
            await using var machine = new ProgramMachine(provider, NSubstitute.Substitute.For<IErrorDetailsRecorder>(), ownsSession: false);

            var result = await InvokeIn(machine, "GameSheet", "Answer");

            Assert.AreEqual(ExecutionOutcome.NotFound, result.Outcome, result.ErrorMessage);
        }, libraries: DocumentModuleTests.Excel,
            documents: [("GameSheet", "Option Explicit\r\nPublic Function Answer() As Long\r\nAnswer = 1\r\nEnd Function\r\n", DocClassType.ExcelWorksheet)]);

    // an error nothing handled is the program's run-time error, with its code; an End ends the program.
    [TestMethod]
    public Task AnUnhandledError_IsARunTimeError_AndAnEndHalts()
        => WithMachineAsync(async machine =>
        {
            var failed = await Invoke(machine, "Fails");
            var ended = await Invoke(machine, "Ends");

            AssertError(VBRuntimeErrorId.DivisionByZero, failed);
            Assert.IsFalse(string.IsNullOrEmpty(failed.ErrorCode), "the error has its diagnostic code");
            Assert.IsNull(failed.RefusedArgument, "the error is the procedure's, and no argument's");
            Assert.AreEqual(ExecutionOutcome.Halted, ended.Outcome, ended.ErrorMessage);
        });

    // the result says the invocation ended the program exactly when the program's state is gone: an End, or an error nothing handled in the procedure, one
    // that a Class_Terminate leaves in it included. An error met before the procedure runs, or once it has, ends nothing: an argument that does not bind, a
    // Class_Initialize, a value with no JSON. Neither does one that a Class_Terminate leaves as the run lets go of its object.
    [TestMethod]
    [DataRow("Program", "Fails", "{}", ExecutionOutcome.RuntimeError, true, DisplayName = "an error in the procedure")]
    [DataRow("Program", "LocalFails", "{}", ExecutionOutcome.RuntimeError, true, DisplayName = "an error in the Class_Terminate of a local's object")]
    [DataRow("Program", "Ends", "{}", ExecutionOutcome.Halted, true, DisplayName = "an End")]
    [DataRow("Program", "Add", """{"A":"","B":2}""", ExecutionOutcome.RuntimeError, false, DisplayName = "a value of no parameter's type")]
    [DataRow("Program", "Add", """{"A":1}""", ExecutionOutcome.RuntimeError, false, DisplayName = "a parameter that is not Optional, given nothing")]
    [DataRow("Failing", "Touch", "{}", ExecutionOutcome.RuntimeError, false, DisplayName = "an error in the Class_Initialize of the invocation's object")]
    [DataRow("Program", "Files", "{}", ExecutionOutcome.RuntimeError, false, DisplayName = "a value with no JSON")]
    [DataRow("Ending", "Touch", "{}", ExecutionOutcome.Completed, false, DisplayName = "an error in the Class_Terminate of the invocation's object")]
    public Task AnInvocation_SaysItEndedTheProgram_ExactlyWhenTheProgramsStateIsGone(
        string module, string procedure, string arguments, ExecutionOutcome outcome, bool ended)
        => WithMachineAsync(async machine =>
        {
            await Invoke(machine, "Bump");

            var result = await InvokeIn(machine, module, procedure, arguments);

            Assert.AreEqual(outcome, result.Outcome, result.ErrorMessage);
            Assert.AreEqual<bool?>(ended, result.EndedProgram);
            AssertReturned(ended ? "0" : "1", await Invoke(machine, "Current"));
        });

    // the token stops the invocation between two instructions: a loop with no end is interrupted.
    [TestMethod]
    public Task TheToken_InterruptsTheInvocation()
        => WithMachineAsync(async machine =>
        {
            await Invoke(machine, "Bump");
            var interrupted = await Invoke(machine, "Forever", token: new CancellationToken(canceled: true));

            Assert.AreEqual(ExecutionOutcome.Interrupted, interrupted.Outcome, interrupted.ErrorMessage);
            Assert.IsFalse(interrupted.EndedProgram, "an interruption ends nothing of the program");
            AssertReturned("1", await Invoke(machine, "Current"));
        });

    // one invocation at a time: another, or a reset, while one runs is refused, and the one that runs is not disturbed.
    [TestMethod]
    public Task AnInvocationOrAReset_WhileOneRuns_IsRefused()
        => WithMachineAsync(async machine =>
        {
            using var stop = new CancellationTokenSource();
            var running = machine.InvokeAsync(new ProgramInvocation("Program", "Forever", new Dictionary<string, JsonNode?>()), stop.Token);

            var refused = await Invoke(machine, "Current");
            var reset = await machine.ResetAsync(default).WaitAsync(Patience);
            await stop.CancelAsync();
            var interrupted = await running.WaitAsync(Patience);

            Assert.AreEqual(ExecutionOutcome.Refused, refused.Outcome, refused.ErrorMessage);
            Assert.IsFalse(refused.EndedProgram, "the program that runs goes on");
            Assert.IsFalse(reset, "a reset while an invocation runs");
            Assert.AreEqual(ExecutionOutcome.Interrupted, interrupted.Outcome, interrupted.ErrorMessage);
        });

    // a reset returns the machine to the state it was made in.
    [TestMethod]
    public Task AReset_ReturnsTheMachineToItsFirstState()
        => WithMachineAsync(async machine =>
        {
            await Invoke(machine, "Bump");
            await Invoke(machine, "Bump");

            Assert.IsTrue(await machine.ResetAsync(default).WaitAsync(Patience));
            AssertReturned("0", await Invoke(machine, "Current"));
        });

    // the token reaches the Terminate a reset runs: one that never ends is cut short, and the reset says so.
    [TestMethod]
    public Task TheToken_CutsShortATerminateTheResetRuns()
        => WithMachineAsync(async machine =>
        {
            var held = await Invoke(machine, "Hold");

            Assert.AreEqual(ExecutionOutcome.Completed, held.Outcome, held.ErrorMessage);
            Assert.IsFalse(await machine.ResetAsync(new CancellationToken(canceled: true)).WaitAsync(Patience));
        });

    [TestMethod]
    public Task ADisposedMachine_RefusesToBeUsed()
        => WithMachineAsync(async machine =>
        {
            await machine.DisposeAsync();

            await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => Invoke(machine, "Current"));
            await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => machine.ResetAsync(default));
        });

    // a machine disposed while an invocation runs lets go of its session only once the invocation ends: the file the procedure opened is still open, and the
    // invocation ends as its token says. A dispose after that end, the machine's owner's, changes nothing.
    [TestMethod]
    public Task AMachineDisposedWhileItRuns_LetsGoOfItsSessionOnceTheInvocationEnds()
        => ModuleWorkspace.InspectAsync(Classes, Program, async (provider, first, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.Completed, first.Outcome, first.ErrorMessage);
            var machine = new ProgramMachine(provider, NSubstitute.Substitute.For<IErrorDetailsRecorder>(), ownsSession: true);
            var path = Path.Combine(Path.GetTempPath(), $"rdcore-machine-{Guid.NewGuid():N}.txt");
            using var stop = new CancellationTokenSource();
            var running = machine.InvokeAsync(
                new ProgramInvocation("Program", "WriteForever", new Dictionary<string, JsonNode?> { ["Path"] = JsonValue.Create(path) }), stop.Token);
            try
            {
                // what is waited on is the file being open, not a time.
                while (!provider.Session.Files.Open.Any() && !running.IsCompleted)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(10));
                }

                Assert.IsFalse(running.IsCompleted, "the invocation runs until its token stops it");
                await machine.DisposeAsync();

                Assert.IsTrue(provider.Session.Files.Open.Any(), "the session of a machine disposed while it runs is let go of only once the invocation ends");
            }
            finally
            {
                await stop.CancelAsync();
            }

            var interrupted = await running.WaitAsync(Patience);
            Assert.AreEqual(ExecutionOutcome.Interrupted, interrupted.Outcome, interrupted.ErrorMessage);
            Assert.IsFalse(provider.Session.Files.Open.Any(), "the session is let go of once the invocation ends, and its files close with it");
            await machine.DisposeAsync();
            await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => Invoke(machine, "Current"));
            File.Delete(path);
        });
}
