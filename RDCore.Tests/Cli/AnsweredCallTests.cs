using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RDCore.CLI.Host.Handlers;
using RDCore.External;
using RDCore.External.Automation;
using RDCore.External.Native;
using RDCore.External.Protocol;
using RDCore.Parsing;
using RDCore.Runtime.Execution;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.Runtime.Semantics;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Server.Configuration;
using RDCore.Tests.Runtime.Libraries;
using System.Globalization;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A call that an interceptor answers (<see cref="ExternalCallDecision.Answered"/>) isn't made, whatever kind of call it is and whichever engine the session
/// runs with: the statement gets the answer's result as the member's declared type, or its error, and the arguments the answer names are written. The server
/// and the native libraries here are fakes that record every call that reaches them.
/// </summary>
[TestClass]
public sealed class AnsweredCallTests
{
    private static readonly LibraryDescription Lab = new()
    {
        Name = "Lab",
        Classes =
        [
            new ClassDescription
            {
                Name = "Beaker",
                ProgId = "Lab.Beaker",
                IsCreatable = true,
                Members =
                [
                    new MemberDescription { Name = "Volume", Kind = MemberKind.PropertyGet, Type = "Long", DispId = 0 },
                    new MemberDescription
                    {
                        Name = "Volume", Kind = MemberKind.PropertyLet, DispId = 0, Parameters = [new ParameterDescription { Name = "Value", Type = "Long", IsByVal = true }],
                    },
                    new MemberDescription
                    {
                        Name = "Fill", Kind = MemberKind.Method,
                        Parameters = [new ParameterDescription { Name = "Amount", Type = "Double", IsByVal = true }, new ParameterDescription { Name = "Spill", Type = "Long" }],
                    },
                    new MemberDescription { Name = "Level", Kind = MemberKind.Method, Parameters = [new ParameterDescription { Name = "Amount", Type = "Variant" }] },
                    new MemberDescription
                    {
                        Name = "Keep", Kind = MemberKind.Method, Parameters = [new ParameterDescription { Name = "Item", Type = "Object", IsByVal = true }],
                    },
                ],
            },
        ],
    };

    // makes an object for each class it is asked for, and records the calls of their members.
    private sealed class FakeServer : IAutomationServer
    {
        public List<string> Created { get; } = [];

        public List<string> Calls { get; } = [];

        public bool IsAvailable => true;

        public object CreateObject(string progId)
        {
            Created.Add(progId);
            return new object();
        }

        public object? Invoke(object target, string member, AutomationInvocation invocation, object?[] arguments, bool[] byReference, CultureInfo culture)
        {
            Calls.Add(member);
            return invocation is AutomationInvocation.Get ? 1 : null;
        }

        public string? ClassNameOf(object target) => "Lab.Beaker";

        public void Release(object handle)
        {
        }

        public bool MoveNext(object enumerator, out object? current)
        {
            current = null;
            return false;
        }

        public void Reset(object enumerator)
        {
        }

        public void Advise(object source, IAutomationEventSink sink)
        {
        }

        public void Unadvise(object source)
        {
        }
    }

    // answers the calls that answer gives something for, and lets every other through.
    private sealed class Faking(Func<ExternalCallRequest, ExternalCallAnswer?> answer) : IExternalCallInterceptor
    {
        public int Answered { get; private set; }

        public ExternalCallDecision Intercept(ExternalCallRequest request, IRuntimeSession session)
        {
            if (answer(request) is not { } given)
            {
                return ExternalCallDecision.Allow;
            }

            Answered++;
            return ExternalCallDecision.Answered(given);
        }
    }

    private static readonly string Header = string.Join("\r\n",
        "Attribute VB_Name = \"Program\"",
        "Private Type Pair",
        "    A As Long",
        "    B As Long",
        "End Type",
        "Public Ended As String",
        "Private Declare PtrSafe Function Measure Lib \"lab\" (ByRef A As Long, ByRef B As Long, ByVal S As String) As Integer",
        "Public Sub Main()",
        "End Sub",
        "Public Function Probe() As String",
        "");

    // an object of the program's own, which says in Ended that it was destroyed.
    private static readonly (string Name, string Source)[] Classes =
    [
        ("Widget", ClassModule("Widget", "Public Tag As String", "Private Sub Class_Terminate()", "    Ended = Ended & Tag & \";\"", "End Sub")),
    ];

    // the libraries of a session whose outside world has the interceptor.
    private static WorkspaceLibraries Intercepted(WorkspaceLibraries libraries, IExternalCallInterceptor interceptor)
        => libraries with { Outside = libraries.Outside! with { Interceptors = [interceptor] } };

    // what Probe returned, run with engine in a session that has the interceptor.
    private static async Task<string?> ProbeAsync(VBExecutionEngine engine, WorkspaceLibraries libraries, IExternalCallInterceptor interceptor, string[] body)
    {
        string? probed = null;
        await InspectAsync(Classes, $"{Header}{string.Join("\r\n", body)}\r\nEnd Function\r\n", (provider, _, _) =>
        {
            var session = provider.Session;
            Assert.IsTrue(session.Symbols.TryResolveValue("Program", GlobalSymbols.UnresolvedSymbol, out var module));
            Assert.IsTrue(session.Symbols.TryResolveValue("Probe", module!, out var entry));
            var pipeline = RuntimeExecutionPipeline.Create(session, provider.Image, Substitute.For<IErrorDetailsRecorder>(), outside: provider.Outside);
            var outcome = pipeline.RunProgram((VBTypeMemberSymbol)entry!, session.Symbols.Resolver, []);
            Assert.IsTrue(outcome.IsSuccess, $"{engine}: {outcome.ErrorInfo?.ErrorId} {outcome.ErrorInfo?.Description} {outcome.ErrorInfo?.Verbose}");
            probed = ((VBStringValue)outcome.Result!).Value;
            return Task.CompletedTask;
        }, libraries: Intercepted(libraries, interceptor), engine: engine, environment: profile => profile with
        {
            // the policy trusts the native library, whose calls compiled code makes itself where nothing but the policy sees them.
            Policy = new SdkExecutionPolicyOptions { LibraryImports = new() { TrustedLibraries = ["lab"] } }.ToPolicy(),
        });
        return probed;
    }

    // Probe returns expected in both engines, times calls answered in each, the server having created the objects named and nothing else having been called.
    private static async Task AssertAnsweredAsync(string expected, int times, string[] created, Func<ExternalCallRequest, ExternalCallAnswer?> answer, params string[] body)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var server = new FakeServer();
            var native = Substitute.For<INativeLibraryHost>();
            var interceptor = new Faking(answer);

            var probed = await ProbeAsync(engine, new WorkspaceLibraries(["Lab"], new InMemoryLibrarySource(Lab), Outside: new ExternalWorld(server, native),
                InProcessLibraries: native), interceptor, body);

            Assert.AreEqual(expected, probed, $"{engine}");
            Assert.AreEqual(times, interceptor.Answered, $"{engine}: each call is answered once");
            CollectionAssert.AreEqual(created, server.Created, $"{engine}: the objects the server created");
            Assert.IsEmpty(server.Calls, $"{engine}: a member the server ran");
            native.DidNotReceive().Call(Arg.Any<NativeCallParams>());
        }
    }

    private static ExternalCallAnswer Returning(int value) => ExternalCallAnswer.Returning(new VBLongValue(value));

    private static bool Reads(ExternalCallRequest request, string member) => request.Member is VBPropertyGetMemberSymbol && request.Member.Name == member;

    private static ExternalCallAnswer Writing(ExternalCallAnswer answer, params (int Index, VBTypedValue Value)[] written)
        => answer with { Assignments = [.. written.Select(given => new ExternalCallAssignment(given.Index, given.Value))] };

    // the result is an Integer, as the Declare says, given a Long; the text written to a Long is a number; the argument the answer doesn't name is as it was.
    [TestMethod]
    public Task ADeclaredFunction_ReturnsTheAnswerAsItsType_AndWritesOnlyTheVariablesNamed()
        => AssertAnsweredAsync("7 Integer 5 9 filled", times: 1, created: [],
            request => request.IsLibraryImport ? Writing(Returning(7), (0, new VBStringValue("5")), (2, new VBStringValue("filled"))) : null,
            "Dim L As Long, K As Long, S As String, V As Variant",
            "K = 9: S = \"empty\"",
            "V = Measure(L, K, S)",
            "Probe = V & \" \" & TypeName(V) & \" \" & L & \" \" & K & \" \" & S");

    [TestMethod]
    public Task ADeclaredFunction_WritesTheElementAndTheFieldGivenByReference()
        => AssertAnsweredAsync("0 5 0 6", times: 1, created: [],
            request => request.IsLibraryImport ? Writing(Returning(0), (0, new VBLongValue(5)), (1, new VBLongValue(6))) : null,
            "Dim E(1) As Long, R As Pair, N As Long",
            "N = Measure(E(1), R.B, \"\")",
            "Probe = E(0) & \" \" & E(1) & \" \" & R.A & \" \" & R.B");

    // the arguments are written before the error is raised, which a handler sees with all it says.
    [TestMethod]
    public Task AnAnswerThatRaises_IsTheMembersOwnError()
        => AssertAnsweredAsync("1234 Lab Boom 5", times: 1, created: [],
            request => request.IsLibraryImport
                ? Writing(ExternalCallAnswer.Raising(new VBApplicationErrorInfo(1234, default, "Boom", string.Empty) { Source = "Lab" }), (0, new VBLongValue(5)))
                : null,
            "Dim L As Long, K As Long, N As Long",
            "On Error GoTo Failed",
            "N = Measure(L, K, \"\")",
            "Exit Function",
            "Failed:",
            "Probe = Err.Number & \" \" & Err.Source & \" \" & Err.Description & \" \" & L");

    // a value that isn't one of the member's type is the call's error.
    [TestMethod]
    public Task AnAnswerThatIsNotOfTheMembersType_IsATypeMismatch()
        => AssertAnsweredAsync("13", times: 1, created: [],
            request => request.IsLibraryImport ? ExternalCallAnswer.Returning(new VBStringValue("many")) : null,
            "Dim L As Long, K As Long, N As Long",
            "On Error Resume Next",
            "N = Measure(L, K, \"\")",
            "Probe = Err.Number");

    // compiled code works out Len and CLng itself; both engines work out Abs, CLng and Sgn of an extended intermediate (X * Y) without a call.
    [TestMethod]
    [DataRow("Len", "Len(S)")]
    [DataRow("CLng", "CLng(S)")]
    [DataRow("Abs", "Abs(X * Y)")]
    [DataRow("CLng", "CLng(X * Y)")]
    [DataRow("Sgn", "Sgn(X * Y)")]
    public Task AFunctionOfTheStandardLibrary_ReturnsTheAnswer(string member, string call)
        => AssertAnsweredAsync("43", times: 1, created: [], request => request.Member.Name == member ? Returning(42) : null,
            "Dim S As String, X As Double, Y As Double, N As Long",
            "S = \"3\": X = 2: Y = 3",
            $"N = {call} + 1",
            "Probe = N");

    // the argument's own error comes before the call, which is not made and so not answered.
    [TestMethod]
    public Task AnArgumentThatDividesByZero_RaisesItsOwnError_AndTheCallIsNotAnswered()
        => AssertAnsweredAsync("11", times: 0, created: [], request => request.Member.Name == "Abs" ? Returning(42) : null,
            "Dim X As Double, Y As Double, N As Double",
            "X = 1",
            "On Error Resume Next",
            "N = Abs(X / Y)",
            "Probe = Err.Number");

    // the interpreter replaces the overflow the library's own Abs raises of the least Integer in a Variant, which is no answer's.
    [TestMethod]
    public Task AnOverflowThatAbsIsAnsweredWith_IsRaised()
        => AssertAnsweredAsync("6", times: 1, created: [],
            request => request.Member.Name == "Abs" ? ExternalCallAnswer.Raising(VBRuntimeErrorInfo.For(VBRuntimeErrorId.Overflow, default, string.Empty)) : null,
            "Dim V As Variant, W As Variant",
            "V = CInt(-32768)",
            "On Error Resume Next",
            "W = Abs(V)",
            "Probe = Err.Number");

    // the receiver is argument 0. Volume is the default member: read by its name, as the value of the object, and by CallByName.
    [TestMethod]
    public Task AMemberOfALibrarysObject_IsAnswered_HoweverItIsReached()
        => AssertAnsweredAsync("42 42 42 5 6 Long", times: 6, created: ["Lab.Beaker"],
            request => request.Member.Name switch
            {
                "Volume" => request.Member is VBPropertyLetMemberSymbol ? ExternalCallAnswer.Returning(null) : Returning(42),
                "Fill" => Writing(ExternalCallAnswer.Returning(null), (2, new VBLongValue(5))),
                "Level" => Writing(ExternalCallAnswer.Returning(null), (1, new VBStringValue("6"))),
                _ => null,
            },
            "Dim B As Lab.Beaker, L As Long, M As Long, N As Long",
            "Set B = New Lab.Beaker",
            "B.Volume = 3",
            "N = B",
            "B.Fill 2.5, L",
            "B.Level M",
            "Probe = B.Volume & \" \" & N & \" \" & CallByName(B, \"Volume\", VbGet) & \" \" & L & \" \" & M & \" \" & TypeName(M)");

    // the variable lets go of the object it held, which nothing else holds, and holds the one it is given, which nothing else holds once N is Nothing.
    [TestMethod]
    public Task AnObjectWrittenToAnArgument_IsHeldByTheVariable_WhichLetsGoOfTheOneItHeld()
    {
        VBObjectValue? kept = null;
        return AssertAnsweredAsync("old;new", times: 2, created: ["Lab.Beaker"],
            request =>
            {
                switch (request.Member.Name)
                {
                    case "Keep":
                        kept = new VBObjectValue(((VBRuntimeValue<VBRuntimeObjectId>)request.Arguments[1]).StoredValue);
                        return ExternalCallAnswer.Returning(null);
                    case "Level":
                        return Writing(ExternalCallAnswer.Returning(null), (1, kept!));
                    default:
                        return null;
                }
            },
            "Dim B As Lab.Beaker, W As Object, N As Object",
            "Set B = New Lab.Beaker",
            "Set W = New Widget",
            "W.Tag = \"old\"",
            "Set N = New Widget",
            "N.Tag = \"new\"",
            "B.Keep N",
            "B.Level W",
            "Set N = Nothing",
            "Probe = Ended & W.Tag");
    }

    [TestMethod]
    public Task ACreationThatIsAnswered_MakesAnObjectWhoseMembersTheInterceptorAnswers()
        => AssertAnsweredAsync("False 42", times: 2, created: [],
            request => request.IsCreation ? ExternalCallAnswer.Returning(null) : Reads(request, "Volume") ? Returning(42) : null,
            "Dim B As Lab.Beaker",
            "Set B = New Lab.Beaker",
            "Probe = (B Is Nothing) & \" \" & B.Volume");

    // a statement of the Immediate window runs in a pipeline of its own, composed on the session of the program that waits: its call is answered, and so are
    // the ones the program makes when it goes on.
    [TestMethod]
    public async Task AStatementRunWhileTheProgramWaits_IsAnswered_AndSoIsWhatTheProgramCallsNext()
    {
        var server = new FakeServer();
        var interceptor = new Faking(
            request => request.IsCreation ? ExternalCallAnswer.Returning(null) : Reads(request, "Volume") ? Returning(42) : null);
        var world = new ExternalWorld(server, Substitute.For<INativeLibraryHost>());
        var libraries = new WorkspaceLibraries(["Lab"], new InMemoryLibrarySource(Lab), Outside: world);

        await InspectAsync([], StandardModule("Program",
            "Public Sub Main()",
            "    Dim B As Lab.Beaker, C As Lab.Beaker",
            "    Set B = New Lab.Beaker",
            "    Stop",
            "    Set C = New Lab.Beaker",
            "    Debug.Print \"after \" & C.Volume",
            "End Sub"), async (provider, _, _) =>
        {
            var printed = await new HostDebugExecuteHandler(provider, Substitute.For<IErrorDetailsRecorder>())
                .Handle(new HostDebugExecuteParams { FrameId = 0, Json = PlatformJson.Serialize(Statement("Debug.Print B.Volume")) }, CancellationToken.None);
            var resumed = await new HostDebugResumeHandler(provider, NullLogger<HostDebugResumeHandler>.Instance)
                .Handle(new HostDebugResumeParams(), CancellationToken.None);

            Assert.IsTrue(printed.Success, printed.Error);
            CollectionAssert.AreEqual(new[] { "42" }, printed.Output.Select(line => line.Trim()).ToArray());
            Assert.AreEqual(ExecutionOutcome.Completed, resumed.Outcome, resumed.ErrorMessage);
            CollectionAssert.Contains(resumed.Output.Select(line => line.Trim()).ToArray(), "after 42");
        }, debug: true, libraries: Intercepted(libraries, interceptor));

        Assert.AreEqual(4, interceptor.Answered, "two creations, and a read by each of the statement and the program");
        Assert.IsEmpty(server.Created, "the objects the server created");
        Assert.IsEmpty(server.Calls, "a member the server ran");
    }

    // the statement the language server makes of a line of the Immediate window: the one statement of a procedure written for the purpose.
    private static SyntaxNode Statement(string text)
        => new ModuleParser().Parse(new Uri("file:///c:/ws/Execute.bas"), $"Public Sub E()\r\n{text}\r\nEnd Sub\r\n")
            .SyntaxTree!.Children.SelectMany(member => member.Children).OfType<StatementNode>().Single();

    // the object CreateObject is answered with is the one the program made with New, held in a Variant.
    [TestMethod]
    public Task AnObjectObtainedByName_IsTheAnswers()
    {
        VBObjectValue? made = null;
        return AssertAnsweredAsync("True", times: 2, created: ["Lab.Beaker"],
            request =>
            {
                if (request.Obtains is not null)
                {
                    return ExternalCallAnswer.Returning(new VBVariantValue(made!));
                }

                if (!Reads(request, "Volume"))
                {
                    return null;
                }

                made = new VBObjectValue(((VBRuntimeValue<VBRuntimeObjectId>)request.Arguments[0]).StoredValue);
                return Returning(0);
            },
            "Dim B As Lab.Beaker, O As Object, N As Long",
            "Set B = New Lab.Beaker",
            "N = B.Volume",
            "Set O = CreateObject(\"Lab.Other\")",
            "Probe = (O Is B)");
    }

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AProcedureOfAnExtensionsLibrary_IsAnswered(VBExecutionEngine engine)
    {
        var shelf = new ShelfLibrary();
        var interceptor = new Faking(request => request.Member.Name switch
        {
            "Witness" => ExternalCallAnswer.Returning(null),
            "Spin" => ExternalCallAnswer.Returning(new VBStringValue("True")),
            _ => null,
        });

        var probed = await ProbeAsync(engine, shelf.Libraries, interceptor, ["Dim V As Variant", "Shelf.Witness", "V = Shelf.Spin()", "Probe = V & \" \" & TypeName(V)"]);

        Assert.AreEqual("True Boolean", probed);
        Assert.AreEqual(2, interceptor.Answered);
        Assert.IsEmpty(shelf.Witnessed, "the library ran Witness");
        Assert.IsEmpty(shelf.Given, "the library ran Spin");
    }
}
