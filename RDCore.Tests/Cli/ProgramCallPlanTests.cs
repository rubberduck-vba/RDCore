using RDCore.Runtime.LanguageCore.Errors;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Hosting;
using System.Text.Json.Nodes;

namespace RDCore.Tests.Cli;

/// <summary>
/// An invocation's calls and factory (<see cref="ProgramInvocation.Calls"/>, <see cref="ProgramInvocation.Factory"/>): one run that calls functions of a
/// standard module, passes their objects to the calls after them and to a factory on a class's default instance, runs the procedure on the object the
/// factory returns, and lets go of what it made at its end; and the values a machine keeps between invocations (<see cref="ProgramCall.MachineHeld"/>).
/// </summary>
[TestClass]
public sealed class ProgramCallPlanTests
{
    // a cap on a hang, not a budget: each wait is on the invocation itself.
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(2);

    // each object says in Program.Trail when it is made (lowercase) and when it is terminated (uppercase): the clock t/T, the store s/S, a controller c/C.
    private static readonly (string Name, string Source)[] Classes =
    [
        ("Ticker", ModuleWorkspace.ClassModule("Ticker",
            "Private Ticks As Long",
            "Private Sub Class_Initialize()",
            "Trail = Trail & \"t\"",
            "End Sub",
            "Private Sub Class_Terminate()",
            "Trail = Trail & \"T\"",
            "End Sub",
            "Public Function Tick() As Long",
            "Ticks = Ticks + 1",
            "Tick = Ticks",
            "End Function")),
        ("Store", ModuleWorkspace.ClassModule("Store",
            "Public Clock As Ticker",
            "Private Sub Class_Initialize()",
            "Trail = Trail & \"s\"",
            "End Sub",
            "Private Sub Class_Terminate()",
            "Trail = Trail & \"S\"",
            "End Sub")),
        ("IController", ModuleWorkspace.ClassModule("IController")),
        ("Orders", ModuleWorkspace.ClassModule("Orders",
            "Attribute VB_PredeclaredId = True",
            "Implements IController",
            "Private Held As Store",
            "Private Sub Class_Initialize()",
            "Trail = Trail & \"c\"",
            "End Sub",
            "Private Sub Class_Terminate()",
            "Trail = Trail & \"C\"",
            "End Sub",
            "Public Function Create(ByVal Repository As Store) As IController",
            "Dim Result As Orders",
            "Set Result = New Orders",
            "Set Result.Repository = Repository",
            "Set Create = Result",
            "End Function",
            "Public Function Broken() As IController",
            "End Function",
            "Public Function Number() As Long",
            "Number = 7",
            "End Function",
            "Public Property Set Repository(ByVal Value As Store)",
            "Set Held = Value",
            "End Property",
            "Public Function Count(Optional ByVal By As Long = 1) As Long",
            "Dim Index As Long",
            "For Index = 1 To By",
            "Count = Held.Clock.Tick",
            "Next",
            "End Function",
            "Public Function Fails() As Long",
            "Fails = 1 / 0",
            "End Function")),
        ("Plain", ModuleWorkspace.ClassModule("Plain",
            "Public Function Create() As Object",
            "Set Create = New Plain",
            "End Function")),
        ("Answer", ModuleWorkspace.ClassModule("Answer",
            "Public Text As String",
            "Private Sub Class_Initialize()",
            "Trail = Trail & \"a\"",
            "End Sub",
            "Private Sub Class_Terminate()",
            "Trail = Trail & \"A\"",
            "End Sub")),
        ("IBeforeHook", ModuleWorkspace.ClassModule("IBeforeHook",
            "Public Function OnRequest(ByVal Name As String) As Answer",
            "End Function")),
        ("IErrorHook", ModuleWorkspace.ClassModule("IErrorHook",
            "Public Function OnError(ByVal Number As Long, ByVal Description As String) As Answer",
            "End Function")),

        // its hooks name their parameters as they like: a hook's arguments are bound by the names of the interface's parameters. The error hook raises
        // an error of its own for error 6, and answers for error 11 only.
        ("Guarded", ModuleWorkspace.ClassModule("Guarded",
            "Attribute VB_PredeclaredId = True",
            "Implements IBeforeHook",
            "Implements IErrorHook",
            "Private Function IBeforeHook_OnRequest(ByVal Who As String) As Answer",
            "Trail = Trail & \"b\"",
            "If Who = \"stop\" Then Set IBeforeHook_OnRequest = AnswerOf(\"hooked\")",
            "End Function",
            "Private Function IErrorHook_OnError(ByVal Code As Long, ByVal Text As String) As Answer",
            "Trail = Trail & \"e\" & Code",
            "If Code = 6 Then Code = 1 / 0",
            "If Code = 11 And Len(Text) > 0 Then Set IErrorHook_OnError = AnswerOf(CStr(Code))",
            "End Function",
            "Public Function Number() As Long",
            "Trail = Trail & \"n\"",
            "Number = 7",
            "End Function",
            "Public Function Fails(Optional ByVal Code As Long = 11) As Long",
            "Trail = Trail & \"f\"",
            "If Code = 11 Then Fails = 1 / 0 Else Err.Raise Code",
            "End Function")),
        // an error hook whose number is a Variant: it answers with what the Variant holds.
        ("IVariantErrorHook", ModuleWorkspace.ClassModule("IVariantErrorHook",
            "Public Function OnError(ByVal Number As Variant) As Answer",
            "End Function")),
        ("Untyped", ModuleWorkspace.ClassModule("Untyped",
            "Attribute VB_PredeclaredId = True",
            "Implements IVariantErrorHook",
            "Private Function IVariantErrorHook_OnError(ByVal Number As Variant) As Answer",
            "Set IVariantErrorHook_OnError = AnswerOf(TypeName(Number) & \" \" & Number)",
            "End Function",
            "Public Function Fails() As Long",
            "Fails = 1 / 0",
            "End Function")),
        ("Unhooked", ModuleWorkspace.ClassModule("Unhooked",
            "Attribute VB_PredeclaredId = True",
            "Public Function Number() As Long",
            "Trail = Trail & \"n\"",
            "Number = 7",
            "End Function",
            "Public Function Fails(Optional ByVal Code As Long = 11) As Long",
            "Fails = 1 / 0",
            "End Function")),
    ];

    private static readonly string Program = string.Join("\r\n",
        "Public Trail As String",
        "Public Sub Main()",
        "End Sub",
        "Public Function TrailOf() As String",
        "TrailOf = Trail",
        "End Function",
        "Public Function ErrNumber() As Long",
        "ErrNumber = Err.Number",
        "End Function",
        "");

    private static readonly (string Name, string Source)[] Modules =
    [
        ("Services", ModuleWorkspace.StandardModule("Services",
            "Public Function MakeClock() As Ticker",
            "Set MakeClock = New Ticker",
            "End Function",
            "Public Function MakeStore(ByVal Clock As Ticker) As Store",
            "Set MakeStore = New Store",
            "Set MakeStore.Clock = Clock",
            "End Function",
            "Public Function MakeNumber() As Long",
            "MakeNumber = 7",
            "End Function",
            "Public Function Count(ByVal Clock As Ticker) As Long",
            "Count = Clock.Tick",
            "End Function",
            "Public Function Wants(ByVal N As Long) As Object",
            "Set Wants = New Ticker",
            "End Function",
            "Public Sub Touch()",
            "End Sub",
            "Public Function AnswerOf(ByVal Text As String) As Answer",
            "Set AnswerOf = New Answer",
            "AnswerOf.Text = Text",
            "End Function",
            "Public Function Guard(ByVal Name As String) As Answer",
            "Trail = Trail & \"g\"",
            "If Name = \"stop\" Then Set Guard = AnswerOf(\"guarded\")",
            "End Function",
            "Public Function Describe(ByVal Value As Variant) As String",
            "If IsObject(Value) Then Describe = \"answer:\" & Value.Text Else Describe = \"value:\" & Value",
            "End Function")),
    ];

    private static Task WithMachineAsync(Func<IProgramMachine, Task> act)
        => ModuleWorkspace.InspectAsync(Classes, Program, async (provider, first, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.Completed, first.Outcome, first.ErrorMessage);
            await using var machine = new ProgramMachine(provider, NSubstitute.Substitute.For<IErrorDetailsRecorder>(), ownsSession: false);
            await act(machine);
        }, modules: Modules);

    private static ProgramCall Clock(bool held = false) => new("clock", "Services", "MakeClock", [], held);

    private static ProgramCall StoreOf(string clock) => new("store", "Services", "MakeStore", [new ProgramCallArgument("Clock", clock)]);

    private static ProgramFactoryCall Create() => new("Create", [new ProgramCallArgument("Repository", "store")]);

    private static ProgramValueArgument Value(string parameter, JsonNode? value) => new(parameter, value);

    // a result call that says what the run's value is: the text of an Answer, or the value itself.
    private static ProgramCall Describe(string name = "described") => new(name, "Services", "Describe", [new ProgramResultArgument("Value")]);

    // a request as a host makes one: a clock and a store of it, the controller the factory makes of the store, and its Count.
    private static ProgramInvocation Request(bool heldClock = false, string procedure = "Count", ProgramFactoryCall? factory = null, string arguments = "{}")
        => new("Orders", procedure, Arguments(arguments)) { Calls = [Clock(heldClock), StoreOf("clock")], Factory = factory ?? Create() };

    private static Task<ProgramInvocationResult> Invoke(IProgramMachine machine, ProgramInvocation invocation)
        => machine.InvokeAsync(invocation, default).WaitAsync(Patience);

    private static Task<ProgramInvocationResult> TrailOf(IProgramMachine machine)
        => Invoke(machine, new ProgramInvocation("Program", "TrailOf", Arguments("{}")));

    private static Dictionary<string, JsonNode?> Arguments(string json)
        => JsonNode.Parse(json)!.AsObject().ToDictionary(pair => pair.Key, pair => pair.Value?.DeepClone(), StringComparer.Ordinal);

    private static void AssertReturned(string expected, ProgramInvocationResult result)
    {
        Assert.AreEqual(ExecutionOutcome.Completed, result.Outcome, result.ErrorMessage);
        Assert.AreEqual(expected, result.Value?.ToJsonString() ?? "null");
    }

    private static void AssertError(VBRuntimeErrorId expected, ProgramInvocationResult result)
    {
        Assert.AreEqual(ExecutionOutcome.RuntimeError, result.Outcome, result.ErrorMessage);
        Assert.AreEqual((int)expected, result.ErrorNumber, result.ErrorMessage);
    }

    // the calls run in order, each given the value of the one before it; the factory runs on the default instance with the store, and the procedure on the
    // object it returns, with the invocation's arguments. The run's end lets go of the controller, then the store, then the clock: each runs its
    // Class_Terminate then. The default instance is made once, by the first factory, and kept.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public Task AFactoryOnTheDefaultInstance_MakesTheObjectTheProcedureRunsOn_AndTheRunsEndLetsGoOfWhatItMade()
        => WithMachineAsync(async machine =>
        {
            AssertReturned("2", await Invoke(machine, Request(arguments: """{"By":2}""")));
            AssertReturned("1", await Invoke(machine, Request()));

            AssertReturned("\"tsccCSTtscCST\"", await TrailOf(machine));
        });

    // a call the machine holds is made by the first invocation and passed to the next as it is, without being made again or let go of; the store made of it
    // is the run's, made and let go of each time.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public Task AMachineHeldCall_IsMadeOnce_AndItsValueIsKeptBetweenInvocations()
        => WithMachineAsync(async machine =>
        {
            AssertReturned("1", await Invoke(machine, Request(heldClock: true)));
            AssertReturned("2", await Invoke(machine, Request(heldClock: true)));

            AssertReturned("\"tsccCSscCS\"", await TrailOf(machine));
        });

    // a reset lets go of what the machine holds, and an error that ends a run wipes it with the session: the next invocation makes the clock again.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow(false, DisplayName = "a reset")]
    [DataRow(true, DisplayName = "an error that ends the run")]
    public Task AMachineHeldValue_IsMadeAgainAfterAResetOrAnErrorThatEndsTheRun(bool error)
        => WithMachineAsync(async machine =>
        {
            AssertReturned("1", await Invoke(machine, Request(heldClock: true)));
            if (error)
            {
                AssertError(VBRuntimeErrorId.DivisionByZero, await Invoke(machine, Request(heldClock: true, procedure: "Fails")));
            }
            else
            {
                Assert.IsTrue(await machine.ResetAsync(default).WaitAsync(Patience), "the machine is reset");
            }

            AssertReturned("1", await Invoke(machine, Request(heldClock: true)));
        });

    // what the factory returns is not an object the procedure can run on: a run-time error, and the procedure does not run. The calls' values, and the object
    // when there is one, are let go of all the same.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("Broken", "Count", VBRuntimeErrorId.ObjectVariableOrWithBlockVariableNotSet, "\"tscST\"", DisplayName = "Nothing")]
    [DataRow("Number", "Count", VBRuntimeErrorId.TypeMismatch, "\"tscST\"", DisplayName = "a value that is not an object")]
    [DataRow("Create", "Missing", VBRuntimeErrorId.ObjectDoesntSupportThisPropertyOrMethod, "\"tsccCST\"", DisplayName = "an object with no such procedure")]
    public Task AFactoryValueTheProcedureCannotRunOn_IsARunTimeError_AndWhatTheRunMadeIsLetGoOf(
        string factory, string procedure, VBRuntimeErrorId expected, string trail)
        => WithMachineAsync(async machine =>
        {
            var arguments = factory == "Create" ? Create().Arguments : [];
            var result = await Invoke(machine, Request(procedure: procedure, factory: new ProgramFactoryCall(factory, arguments)));

            AssertError(expected, result);
            Assert.IsFalse(result.EndedProgram, "an error that refuses the invocation ends nothing");
            AssertReturned(trail, await TrailOf(machine));
        });

    // MS-VBAL §5.6.7: a call's value is passed to a parameter of a class it is of; one of another class, or of a type that holds no object, is error 13,
    // and so is a call whose value is not an object. What the run made is let go of.
    [TestMethod]
    [DataRow("MakeStore", "Clock", "clock", "\"tsST\"", false, DisplayName = "an object of its class")]
    [DataRow("Count", "Clock", "store", "\"tsST\"", true, DisplayName = "an object of another class")]
    [DataRow("Wants", "N", "clock", "\"tsST\"", true, DisplayName = "a parameter that holds no object")]
    [DataRow("MakeNumber", null, null, "\"tsST\"", true, DisplayName = "a call whose value is no object")]
    public Task ACallsValue_IsPassedOnlyToAParameterItCanBeAssignedTo(string function, string? parameter, string? passed, string trail, bool refused)
        => WithMachineAsync(async machine =>
        {
            ProgramArgument[] arguments = parameter is null ? [] : [new ProgramCallArgument(parameter, passed!)];
            var invocation = new ProgramInvocation("Program", "TrailOf", Arguments("{}"))
            {
                Calls = [Clock(), StoreOf("clock"), new ProgramCall("third", "Services", function, arguments)],
            };

            var result = await Invoke(machine, invocation);

            if (refused)
            {
                AssertError(VBRuntimeErrorId.TypeMismatch, result);
                Assert.IsFalse(result.EndedProgram, "an error that refuses the invocation ends nothing");
            }
            else
            {
                // a second store of the same clock, made and let go of with the others.
                AssertReturned("\"tss\"", result);
                trail = "\"tssSST\"";
            }

            AssertReturned(trail, await TrailOf(machine));
        });

    // a call with no procedure makes a new object of its class, as New makes one: its Class_Initialize runs then, and the run's end lets go of it.
    [TestMethod]
    public Task ACallWithNoProcedure_MakesANewObjectOfItsClass()
        => WithMachineAsync(async machine =>
        {
            var invocation = new ProgramInvocation("Program", "TrailOf", Arguments("{}"))
            {
                Calls = [new ProgramCall("clock", "Ticker", null, []), StoreOf("clock")],
            };

            AssertReturned("\"ts\"", await Invoke(machine, invocation));

            AssertReturned("\"tsST\"", await TrailOf(machine));
        });

    // MS-VBAL §5.2.4.1.2: a call of a predeclared class runs on the class's default instance, which the first call makes and every later one finds: the
    // second run makes no default instance again.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public Task ACallOfAPredeclaredClass_RunsOnTheClassesDefaultInstance()
        => WithMachineAsync(async machine =>
        {
            var invocation = new ProgramInvocation("Program", "TrailOf", Arguments("{}"))
            {
                Calls = [Clock(), StoreOf("clock"), new ProgramCall("controller", "Orders", "Create", [new ProgramCallArgument("Repository", "store")])],
            };

            AssertReturned("\"tscc\"", await Invoke(machine, invocation));
            AssertReturned("\"tsccCSTtsc\"", await Invoke(machine, invocation));

            AssertReturned("\"tsccCSTtscCST\"", await TrailOf(machine));
        });

    // the procedure is given a call's value as a call is; a parameter that its JSON arguments name as well is named twice: error 448.
    [TestMethod]
    [DataRow(false, DisplayName = "a call's value")]
    [DataRow(true, DisplayName = "a parameter named twice")]
    public Task AProceduresArgument_PassesACallsValue(bool alsoAsJson)
        => WithMachineAsync(async machine =>
        {
            var invocation = new ProgramInvocation("Services", "Count", Arguments(alsoAsJson ? """{"clock":1}""" : "{}"))
            {
                Calls = [Clock()],
                ProcedureArguments = [new ProgramCallArgument("Clock", "clock")],
            };

            var result = await Invoke(machine, invocation);

            if (alsoAsJson)
            {
                AssertError(VBRuntimeErrorId.NamedArgumentNotFound, result);
            }
            else
            {
                AssertReturned("1", result);
            }
        });

    // a guard that returns an object answers for the procedure, which does not run: the object is the run's value, which the result call is given, and
    // the run's end lets go of it. A guard that returns Nothing lets the procedure run.
    [TestMethod]
    [DataRow("stop", "\"answer:guarded\"", "\"gaA\"", DisplayName = "a guard that answers")]
    [DataRow("go", "\"value:7\"", "\"gn\"", DisplayName = "a guard that returns Nothing")]
    public Task AGuardThatReturnsAnObject_AnswersForTheProcedure(string name, string expected, string trail)
        => WithMachineAsync(async machine =>
        {
            var invocation = new ProgramInvocation("Guarded", "Number", Arguments("{}"))
            {
                Guards = [new ProgramCall("guard", "Services", "Guard", [Value("Name", name)])],
                ResultCalls = [Describe()],
            };

            AssertReturned(expected, await Invoke(machine, invocation));

            AssertReturned(trail, await TrailOf(machine));
        });

    // MS-VBAL §5.2.4.2, §5.6.7: the hook before the procedure runs only on an object that implements its interface, given its arguments by the names of
    // the interface's parameters; an object it returns answers for the procedure, and Nothing lets the procedure run.
    [TestMethod]
    [DataRow("Guarded", "stop", "\"answer:hooked\"", "\"baA\"", DisplayName = "a hook that answers")]
    [DataRow("Guarded", "go", "\"value:7\"", "\"bn\"", DisplayName = "a hook that returns Nothing")]
    [DataRow("Unhooked", "stop", "\"value:7\"", "\"n\"", DisplayName = "an object that does not implement the interface")]
    public Task TheHookBeforeTheProcedure_RunsOnAnObjectThatImplementsItsInterface(string module, string name, string expected, string trail)
        => WithMachineAsync(async machine =>
        {
            var invocation = new ProgramInvocation(module, "Number", Arguments("{}"))
            {
                BeforeProcedure = new ProgramHookCall("IBeforeHook", "OnRequest", [Value("Name", name)]),
                ResultCalls = [Describe()],
            };

            AssertReturned(expected, await Invoke(machine, invocation));

            AssertReturned(trail, await TrailOf(machine));
        });

    private static ProgramHookCall ErrorHook()
        => new("IErrorHook", "OnError",
            [new ProgramErrorArgument("Number", ProgramErrorPart.Number), new ProgramErrorArgument("Description", ProgramErrorPart.Description)]);

    // MS-VBAL §6.1.3.2.1.1: the error hook handles the procedure's error as a caller's error handler does: given the error's number and description, it
    // answers for the procedure, the run goes on to its result call with what the run made, and the error is cleared.
    [TestMethod]
    public Task AnErrorHookThatAnswers_HandlesTheProceduresError()
        => WithMachineAsync(async machine =>
        {
            var invocation = new ProgramInvocation("Guarded", "Fails", Arguments("{}")) { OnError = ErrorHook(), ResultCalls = [Describe()] };

            var result = await Invoke(machine, invocation);

            AssertReturned("\"answer:11\"", result);
            Assert.IsFalse(result.EndedProgram, "an error that is handled ends nothing");
            AssertReturned("\"fe11aA\"", await TrailOf(machine));
            AssertReturned("0", await Invoke(machine, new ProgramInvocation("Program", "ErrNumber", Arguments("{}"))));
        });

    // the error's number is a Long, as Err.Number is (MS-VBAL §6.1.3.2): a hook that takes it in a Variant holds a Long, whatever its value.
    [TestMethod]
    public Task TheErrorNumberAHookIsGiven_IsALong()
        => WithMachineAsync(async machine =>
        {
            var invocation = new ProgramInvocation("Untyped", "Fails", Arguments("{}"))
            {
                OnError = new("IVariantErrorHook", "OnError", [new ProgramErrorArgument("Number", ProgramErrorPart.Number)]),
                ResultCalls = [Describe()],
            };

            AssertReturned("\"answer:Long 11\"", await Invoke(machine, invocation));
        });

    // the procedure's error stands, and ends the run, when the error hook returns Nothing or the object does not implement the hook's interface; an error
    // that the hook raises ends the run in its place.
    [TestMethod]
    [DataRow("Guarded", 5, 5, DisplayName = "a hook that returns Nothing")]
    [DataRow("Guarded", 6, 11, DisplayName = "a hook that raises an error")]
    [DataRow("Unhooked", 11, 11, DisplayName = "an object that does not implement the interface")]
    public Task AnErrorTheHookDoesNotAnswerFor_EndsTheRun(string module, int code, int expected)
        => WithMachineAsync(async machine =>
        {
            var invocation = new ProgramInvocation(module, "Fails", Arguments($$"""{"Code":{{code}}}""")) { OnError = ErrorHook() };

            var result = await Invoke(machine, invocation);

            AssertError((VBRuntimeErrorId)expected, result);
            Assert.IsTrue(result.EndedProgram, "an error nothing handles ends the program");

            // the run's end wiped the program's state.
            AssertReturned("\"\"", await TrailOf(machine));
        });

    // the result names a parameter for the invocation's own arguments only: one of a call, or a call's value the procedure does not take, is the host's.
    [TestMethod]
    [DataRow(true, DisplayName = "a value for a call's parameter")]
    [DataRow(false, DisplayName = "a call's value for the procedure's parameter")]
    public Task AnArgumentThatIsNotOneOfTheInvocations_IsRefused_AndNotNamed(bool ofACall)
        => WithMachineAsync(async machine =>
        {
            var invocation = ofACall
                ? new ProgramInvocation("Program", "TrailOf", Arguments("{}")) { Calls = [new ProgramCall("made", "Services", "Wants", [Value("N", "x")])] }
                : new ProgramInvocation("Services", "Count", Arguments("{}"))
                {
                    Calls = [Clock(), StoreOf("clock")],
                    ProcedureArguments = [new ProgramCallArgument("Clock", "store")],
                };

            var result = await Invoke(machine, invocation);

            AssertError(VBRuntimeErrorId.TypeMismatch, result);
            Assert.IsNull(result.RefusedArgument, "no JSON value of the invocation was refused");
        });

    // the argument of a procedure that runs on a factory's object is named as any other's is, and what the run made is let go of.
    [TestMethod]
    public Task AnArgumentRefusedAfterTheFactory_IsNamed_AndWhatTheRunMadeIsLetGoOf()
        => WithMachineAsync(async machine =>
        {
            var result = await Invoke(machine, Request(arguments: """{"By":"x"}"""));

            AssertError(VBRuntimeErrorId.TypeMismatch, result);
            Assert.AreEqual("By", result.RefusedArgument);
            AssertReturned("\"tsccCST\"", await TrailOf(machine));
        });

    // the error hook is not asked about an argument that is refused: the procedure did not run. An error of the procedure's, with the same number, is not an
    // argument's.
    [TestMethod]
    public Task ARefusedArgument_IsNamed_WithoutTheErrorHook_AndTheProceduresOwnErrorIsNot()
        => WithMachineAsync(async machine =>
        {
            await Invoke(machine, new ProgramInvocation("Guarded", "Number", Arguments("{}")));

            var refused = await Invoke(machine, new ProgramInvocation("Guarded", "Fails", Arguments("""{"Code":"x"}""")) { OnError = ErrorHook() });
            var trail = await TrailOf(machine);
            var raised = await Invoke(machine, new ProgramInvocation("Guarded", "Fails", Arguments("""{"Code":13}""")) { OnError = ErrorHook() });

            AssertError(VBRuntimeErrorId.TypeMismatch, refused);
            Assert.AreEqual("Code", refused.RefusedArgument);
            AssertReturned("\"n\"", trail);
            AssertError(VBRuntimeErrorId.TypeMismatch, raised);
            Assert.IsNull(raised.RefusedArgument, "the error is the procedure's, and no argument's");
        });

    // each result call is given the run's value, Empty for a Sub, and its own value is the run's from then on: the last one's is the invocation's.
    [TestMethod]
    [DataRow("Program", "Main", 1, "\"value:\"", DisplayName = "a Sub")]
    [DataRow("Guarded", "Number", 1, "\"value:7\"", DisplayName = "a function")]
    [DataRow("Guarded", "Number", 2, "\"value:value:7\"", DisplayName = "two result calls")]
    public Task AResultCall_IsGivenTheRunsValue_AndItsValueIsTheInvocations(string module, string procedure, int results, string expected)
        => WithMachineAsync(async machine =>
        {
            var invocation = new ProgramInvocation(module, procedure, Arguments("{}"))
            {
                ResultCalls = [.. Enumerable.Range(0, results).Select(index => Describe($"described{index}"))],
            };

            AssertReturned(expected, await Invoke(machine, invocation));
        });

    // a call, or a factory, that is not there ends the invocation as not found, before anything runs.
    [TestMethod]
    [DataRow("Plain", "Create", "Orders", "Create", DisplayName = "a call of a class that is not predeclared")]
    [DataRow("Services", null, "Orders", "Create", DisplayName = "a new object of a standard module")]
    [DataRow("Nope.Services", "MakeClock", "Orders", "Create", DisplayName = "a module of no library")]
    [DataRow("Services", "Touch", "Orders", "Create", DisplayName = "a call of a Sub")]
    [DataRow("Services", "Nothing", "Orders", "Create", DisplayName = "a call of no such function")]
    [DataRow("Services", "MakeClock", "Plain", "Create", DisplayName = "a factory of a class that is not predeclared")]
    [DataRow("Services", "MakeClock", "Orders", "Repository", DisplayName = "a factory that is no function of the class")]
    public Task ACallOrAFactoryThatIsNotThere_IsNotFound_AndNothingRuns(string module, string? function, string factoryClass, string factory)
        => WithMachineAsync(async machine =>
        {
            var invocation = new ProgramInvocation(factoryClass, "Count", Arguments("{}"))
            {
                Calls = [new ProgramCall("clock", module, function, [])],
                Factory = new ProgramFactoryCall(factory, []),
            };

            var result = await Invoke(machine, invocation);

            Assert.AreEqual(ExecutionOutcome.NotFound, result.Outcome, result.ErrorMessage);
            AssertReturned("\"\"", await TrailOf(machine));
        });

    // the shape of the invocation is the host's to get right, and the machine checks it (ProgramInvocation.Validate, whose rules the SDK tests) before
    // anything runs: it throws, and nothing has run.
    [TestMethod]
    public Task AnInvocationOfAShapeNoMachineRuns_Throws_AndNothingRuns()
        => WithMachineAsync(async machine =>
        {
            var invocation = new ProgramInvocation("Program", "TrailOf", Arguments("{}")) { Calls = [Clock(), Clock()] };

            await Assert.ThrowsExactlyAsync<ArgumentException>(() => machine.InvokeAsync(invocation, default));

            AssertReturned("\"\"", await TrailOf(machine));
        });

    // a hook whose interface, or whose member, is not there ends the invocation as not found, before anything runs.
    [TestMethod]
    [DataRow("INope", "OnRequest", false, DisplayName = "no such interface")]
    [DataRow("IBeforeHook", "Nope", false, DisplayName = "no such member")]
    [DataRow("INope", "OnError", true, DisplayName = "no such interface for the error hook")]
    public Task AHookThatIsNotThere_IsNotFound_AndNothingRuns(string @interface, string member, bool onError)
        => WithMachineAsync(async machine =>
        {
            var hook = new ProgramHookCall(@interface, member, []);
            var invocation = new ProgramInvocation("Guarded", "Number", Arguments("{}"))
            {
                BeforeProcedure = onError ? null : hook,
                OnError = onError ? hook : null,
            };

            var result = await Invoke(machine, invocation);

            Assert.AreEqual(ExecutionOutcome.NotFound, result.Outcome, result.ErrorMessage);
            AssertReturned("\"\"", await TrailOf(machine));
        });
}
