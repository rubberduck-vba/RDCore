using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RDCore.CLI.Host.Handlers;
using RDCore.External.Automation;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.Tests.Runtime.Libraries;
using System.Globalization;
using System.Reflection;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// <c>CreateObject</c> and <c>GetObject</c> get an object of a server by the name of its class, whether or not the project references a library that declares
/// it: an object no referenced library declares is late-bound, and its members are reached by name, through what the object answers to. The server here is a
/// fake that holds plain objects, so what is under test is the runtime's side of it - the request, the late-bound members, the errors - on any platform.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 6.1.2.8.1.4 CreateObject")]
[TestCategory("MS-VBAL 6.1.2.8.1.9 GetObject")]
public sealed class CreateObjectTests
{
    // a library that declares the class, for a project that references it.
    private static readonly LibraryDescription Lab = new()
    {
        Name = "Lab",
        Classes =
        [
            new ClassDescription
            {
                Name = "Shelf",
                ProgId = "Lab.Shelf",
                IsCreatable = true,
                Members =
                [
                    new MemberDescription { Name = "Label", Kind = MemberKind.PropertyGet, Type = "String" },
                    new MemberDescription { Name = "Blank", Kind = MemberKind.PropertyGet, Type = "String" },
                    new MemberDescription { Name = "Stamp", Kind = MemberKind.PropertyGet, Type = "Date" },
                ],
            },
        ],
    };

    // the server's side of it: a plain object, called by the name of the member.
    private sealed class Shelf
    {
        public string Label { get; set; } = "empty";

        // what a server returns where it says nothing - a null BSTR, as Microsoft Forms' Text of an empty TextBox is - for a String and a Date.
        public string? Blank => null;

        public object? Stamp => null;

        // the member the server calls its default one (DISPID_VALUE).
        public object? Value { get; set; } = 42;

        // an Error, as a COM server returns one: VT_ERROR, with the HRESULT of the error code in VBA's facility (#DIV/0!, 2007).
        public object Failure => new System.Runtime.InteropServices.ErrorWrapper(unchecked((int)0x800A07D7));

        public Shelf? Next { get; set; }

        public Shelf Self => this;

        public List<object?> Items { get; } = ["a", 2, true];

        public string Describe(object? first, object? second) => $"{first}/{second}";

        // what a server is given for each argument, by the kind of thing it is.
        public string KindsOf(object? first, object? second) => $"{first?.GetType().Name ?? "null"}/{second?.GetType().Name ?? "null"}";

        // an object a member with arguments returns, as Excel's Cells(1, 1) returns a Range.
        public Shelf Child(int index) => new() { Label = $"child {index}" };

        public void Bump(ref object? amount) => amount = Convert.ToInt32(amount, System.Globalization.CultureInfo.InvariantCulture) + 1;
    }

    private sealed class FakeServer : IAutomationServer
    {
        public List<object> Created { get; } = [];

        public List<object> Released { get; } = [];

        public List<ExternalObjectRequest> Requests { get; } = [];

        // the object that is running, for GetObject(, "Lab.Shelf").
        public Shelf Running { get; } = new() { Label = "running" };

        public bool IsAvailable => true;

        public object CreateObject(string progId)
        {
            var created = string.Equals(progId, "Lab.Shelf", StringComparison.OrdinalIgnoreCase)
                ? new Shelf()
                : throw new AutomationException(unchecked((int)0x80040154), $"'{progId}' is not registered.");
            Created.Add(created);
            return created;
        }

        public object GetObject(ExternalObjectRequest request)
        {
            Requests.Add(request);
            return request switch
            {
                { Source: ExternalObjectSource.Create, ServerName: "faraway" } => throw new AutomationException(unchecked((int)0x800706BA), "The RPC server is unavailable."),
                { Source: ExternalObjectSource.Create } => CreateObject(request.ProgId!),
                { Source: ExternalObjectSource.Running, ProgId: "Lab.Shelf" } => Running,
                { Source: ExternalObjectSource.Running } => throw new AutomationException(unchecked((int)0x800401E3), "Operation unavailable."),
                { PathName: "missing.shelf" } => throw new AutomationException(unchecked((int)0x800401EA), "Moniker cannot open file."),
                _ => new Shelf { Label = $"{request.PathName}|{request.ProgId}" },
            };
        }

        public object? Invoke(object target, string member, AutomationInvocation invocation, object?[] arguments, bool[] byReference, CultureInfo culture)
        {
            var shelf = (Shelf)target;
            if (member == "[DISPID=-4]")
            {
                return shelf.Items.GetEnumerator();
            }

            var name = member == "[DISPID=0]" ? nameof(Shelf.Value) : member;
            var flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase | invocation switch
            {
                AutomationInvocation.Get => BindingFlags.GetProperty | BindingFlags.InvokeMethod,
                AutomationInvocation.Let or AutomationInvocation.Set => BindingFlags.SetProperty,
                _ => BindingFlags.InvokeMethod,
            };

            try
            {
                return typeof(Shelf).InvokeMember(name, flags, null, shelf, arguments, CultureInfo.InvariantCulture);
            }
            catch (MissingMemberException)
            {
                throw new AutomationException(unchecked((int)0x80020006), "Unknown name.");
            }
        }

        public string? ClassNameOf(object target) => target is Shelf ? "Lab.Shelf" : null;

        public void Release(object handle) => Released.Add(handle);

        public bool MoveNext(object enumerator, out object? current)
        {
            var moved = ((System.Collections.IEnumerator)enumerator).MoveNext();
            current = moved ? ((System.Collections.IEnumerator)enumerator).Current : null;
            return moved;
        }

        public void Reset(object enumerator) => ((System.Collections.IEnumerator)enumerator).Reset();

        public void Advise(object source, IAutomationEventSink sink)
        {
        }

        public void Unadvise(object source)
        {
        }
    }

    private static async Task<(string[] Output, FakeServer Server)> Run(bool allowAutomation, string[] references, params string[] lines)
    {
        var server = new FakeServer();
        var output = await RunAsync([], $"Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\n{string.Join("\r\n", lines)}\r\nEnd Sub\r\n",
            new WorkspaceLibraries(references, new InMemoryLibrarySource(Lab), server, allowAutomation));
        return (output, server);
    }

    // a project that references nothing: every object is late-bound.
    private static async Task<string[]> Run(params string[] lines) => (await Run(true, [], lines)).Output;

    [TestMethod]
    public async Task AnObjectOfAClassNoLibraryDeclares_IsCreated_AndItsMembersAreReachedByName()
        => CollectionAssert.AreEqual(new[] { "empty", "full", "x/2" }, await Run(
            "Dim s As Object",
            "Set s = CreateObject(\"Lab.Shelf\")",
            "Debug.Print s.Label",
            "s.Label = \"full\"",
            "Debug.Print s.Label",
            "Debug.Print s.Describe(\"x\", 2)"));

    // VarType of an object is that of its default member's value, which is a Long here (MS-VBAL 5.5.1.2.13).
    // an Error is an HRESULT in a VARIANT, and a standard error code is the one in VBA's facility: 0x800A0000 and the code (MS-VBAL §2.1). Excel takes nothing
    // else for an error value of a cell: CVErr(2007) is #DIV/0!.
    [TestMethod]
    public async Task AnErrorGivenToAServer_IsTheHResultOfItsErrorCode()
    {
        var (_, server) = await Run(true, [], "Dim s As Object", "Set s = CreateObject(\"Lab.Shelf\")", "s.Value = CVErr(2007)");

        Assert.AreEqual(unchecked((int)0x800A07D7), Assert.IsInstanceOfType<System.Runtime.InteropServices.ErrorWrapper>(((Shelf)server.Created[0]).Value).ErrorCode);
    }

    [TestMethod]
    public async Task AnErrorInAnArrayGivenToAServer_IsTheHResultOfItsErrorCode()
    {
        var (_, server) = await Run(true, [], "Dim s As Object", "Set s = CreateObject(\"Lab.Shelf\")", "Dim a(1 To 2) As Variant", "a(1) = CVErr(2042)", "a(2) = 1", "s.Value = a");

        var given = Assert.IsInstanceOfType<Array>(((Shelf)server.Created[0]).Value);
        Assert.AreEqual(unchecked((int)0x800A07FA), Assert.IsInstanceOfType<System.Runtime.InteropServices.ErrorWrapper>(given.GetValue(1)).ErrorCode);
    }

    [TestMethod]
    public async Task AnErrorAServerReturns_IsTheErrorOfItsCode()
        => CollectionAssert.AreEqual(new[] { "True", "2007", "Error 2007" }, await Run(
            "Dim s As Object",
            "Set s = CreateObject(\"Lab.Shelf\")",
            "Debug.Print IsError(s.Failure)",
            "Debug.Print CLng(s.Failure)",
            "Debug.Print CStr(s.Failure)"));

    [TestMethod]
    public async Task AnErrorGivenToAServer_IsTheSameErrorWhenItComesBack()
        => CollectionAssert.AreEqual(new[] { "Error 2042", "True" }, await Run(
            "Dim s As Object",
            "Set s = CreateObject(\"Lab.Shelf\")",
            "s.Value = CVErr(2042)",
            "Debug.Print CStr(s.Value)",
            "Debug.Print s.Value = CVErr(2042)"));

    [TestMethod]
    public async Task ALateBoundObject_IsAnObjectOfTheClassTheServerSaysItIs()
        => CollectionAssert.AreEqual(new[] { "Shelf", "3", "True" }, await Run(
            "Dim s As Object",
            "Set s = CreateObject(\"Lab.Shelf\")",
            "Debug.Print TypeName(s)",
            "Debug.Print VarType(s)",
            "Debug.Print IsObject(s)"));

    [TestMethod]
    public async Task AnObjectAssignedToAMemberOfALateBoundObject_IsSetAssigned_AndIsTheSameObject()
        => CollectionAssert.AreEqual(new[] { "True", "True" }, await Run(
            "Dim s As Object",
            "Dim t As Object",
            "Set s = CreateObject(\"Lab.Shelf\")",
            "Set t = CreateObject(\"Lab.Shelf\")",
            "Set s.Next = t",
            "Debug.Print s.Next Is t",
            "Debug.Print s.Self Is s"));

    [TestMethod]
    public async Task TheDefaultMemberOfALateBoundObject_IsWhatTheObjectIsAsAValue()
        => CollectionAssert.AreEqual(new[] { "42", "43" }, await Run(
            "Dim s As Object",
            "Set s = CreateObject(\"Lab.Shelf\")",
            "Debug.Print s",
            "Dim v As Variant",
            "v = CreateObject(\"Lab.Shelf\")",
            "Debug.Print v + 1"));

    // an object given to a member of a late-bound object is the object, not its default member's value: Excel's Range(Cells(1, 1), Cells(2, 2)) is given two
    // Ranges, and is error 1004 when it is given their Values.
    [TestMethod]
    [DataRow("s.KindsOf(s.Self, s.Self)", DisplayName = "a property that returns an object")]
    [DataRow("s.KindsOf(s.Child(1), s.Child(2))", DisplayName = "a member with arguments that returns an object, as Cells(1, 1) is")]
    [DataRow("s.KindsOf(t, t)", DisplayName = "an object variable")]
    public async Task AnObjectGivenToALateBoundMember_IsTheObject(string call)
        => CollectionAssert.AreEqual(new[] { "Shelf/Shelf" }, await Run(
            "Dim s As Object",
            "Dim t As Object",
            "Set s = CreateObject(\"Lab.Shelf\")",
            "Set t = CreateObject(\"Lab.Shelf\")",
            $"Debug.Print {call}"));

    [TestMethod]
    public async Task ForEach_OverALateBoundObject_IsDrivenByTheEnumeratorItGives()
        => CollectionAssert.AreEqual(new[] { "a", "2", "True" }, await Run(
            "Dim s As Object",
            "Dim item As Variant",
            "Set s = CreateObject(\"Lab.Shelf\")",
            "For Each item In s",
            "Debug.Print item",
            "Next"));

    [TestMethod]
    public async Task CallByName_ReachesAMemberOfALateBoundObject()
        => CollectionAssert.AreEqual(new[] { "empty", "z", "p/q" }, await Run(
            "Dim s As Object",
            "Set s = CreateObject(\"Lab.Shelf\")",
            "Debug.Print CallByName(s, \"Label\", VbGet)",
            "CallByName s, \"Label\", VbLet, \"z\"",
            "Debug.Print s.Label",
            "Debug.Print CallByName(s, \"Describe\", VbMethod, \"p\", \"q\")"));

    // an object CreateObject returned is held with no class of its own: whether a variable of a class holds it is what its server says it is, as for a Set
    // written in source (MS-VBAL §5.5.2.2.1).
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, DisplayName = "interpreted")]
    [DataRow(VBExecutionEngine.Compiled, DisplayName = "compiled")]
    public async Task CallByName_SetsAPublicVariableOfAClass_ToAnObjectTheServerSaysIsOfIt(VBExecutionEngine engine)
    {
        var output = await RunAsync(
            [("Holder", ClassModule("Holder", "Option Explicit", "Public OfLab As Lab.Shelf", "Public OfOwn As Holder"))],
            string.Join("\r\n",
                "Attribute VB_Name = \"Program\"",
                "Public Sub Main()",
                "    Dim h As New Holder, x As Object",
                "    Set x = CreateObject(\"Lab.Shelf\")",
                "    On Error Resume Next",
                "    CallByName h, \"OfLab\", VbSet, x",
                "    Debug.Print Err.Number & \"|\" & (h.OfLab Is x)",
                "    Err.Clear",
                "    CallByName h, \"OfOwn\", VbSet, x",
                "    Debug.Print Err.Number & \"|\" & (h.OfOwn Is Nothing)",
                "End Sub",
                string.Empty),
            new WorkspaceLibraries(["Lab"], new InMemoryLibrarySource(Lab), new FakeServer(), true), engine);

        Assert.AreEqual("0|True ; 13|True", string.Join(" ; ", output));
    }

    [TestMethod]
    public async Task AMemberALateBoundObjectHasNot_IsObjectDoesntSupportThisPropertyOrMethod()
        => CollectionAssert.AreEqual(new[] { "438" }, await Run(
            "Dim s As Object",
            "Set s = CreateObject(\"Lab.Shelf\")",
            "On Error Resume Next",
            "s.Nope",
            "Debug.Print Err.Number"));

    // the error of a call the server refused says which call it was, its arguments included: whatever they are, the program is told the error.
    [TestMethod]
    [DataRow("Dim a(1 To 2) As Variant", "s.Nope = a", DisplayName = "an array of a fixed size, assigned")]
    [DataRow("Dim a(1 To 2) As Variant", "s.Nope a", DisplayName = "an array of a fixed size, given")]
    [DataRow("Dim a() As Variant: ReDim a(1 To 2)", "s.Nope = a", DisplayName = "a dynamic array, assigned")]
    [DataRow("Dim a As Variant: a = 1", "s.Nope a", DisplayName = "a variable, given by reference")]
    public async Task ACallTheServerRefuses_IsItsError_WhateverItsArguments(string declaration, string call)
        => CollectionAssert.AreEqual(new[] { "438" }, await Run(
            "Dim s As Object",
            "Set s = CreateObject(\"Lab.Shelf\")",
            declaration,
            "On Error Resume Next",
            call,
            "Debug.Print Err.Number"));

    // a late-bound member's arguments are a param array, whose elements are the variables they are given (MS-VBAL §5.3.1.5): the server is given a variable
    // by reference, and what it writes is the variable's, as MS-VBA passes it.
    [TestMethod]
    [DataRow("Variant", "s.Bump n", "2", DisplayName = "a Variant")]
    [DataRow("Long", "s.Bump n", "2", DisplayName = "a Long, given as a Long")]
    [DataRow("Variant", "s.Bump (n)", "1", DisplayName = "in parentheses, a copy")]
    public async Task AVariablePassedToALateBoundMember_IsTheVariableTheServerWritesTo(string declared, string call, string expected)
        => CollectionAssert.AreEqual(new[] { expected }, await Run(
            "Dim s As Object",
            $"Dim n As {declared}",
            "n = 1",
            "Set s = CreateObject(\"Lab.Shelf\")",
            call,
            "Debug.Print n"));

    [TestMethod]
    public async Task WhenTheLastReferenceToALateBoundObjectIsLetGo_TheServerIsToo()
    {
        var (output, server) = await Run(true, [],
            "Dim s As Object",
            "Set s = CreateObject(\"Lab.Shelf\")",
            "Set s = Nothing",
            "Debug.Print \"gone\"");

        CollectionAssert.AreEqual(new[] { "gone" }, output);
        Assert.HasCount(1, server.Released);
        Assert.AreSame(server.Created[0], server.Released[0]);
    }

    // an object something outside the workspace holds is let go of by the interpreter, in compiled code too: the Set that lets go of its last reference is
    // declined, and the server lets go of it there.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, DisplayName = "interpreted")]
    [DataRow(VBExecutionEngine.Compiled, DisplayName = "compiled")]
    public async Task WhenCompiledCodeLetsGoOfTheLastReferenceToALateBoundObject_TheInterpreterDoes(VBExecutionEngine engine)
    {
        CompiledExecutionTests.RequirePayloads();
        var server = new FakeServer();
        string[] output = [];
        long? recoveries = null;
        using (RDCore.Runtime.Compiled.CompiledExecution.Running(engine))
        {
            await InspectAsync([], string.Join("\r\n",
                "Attribute VB_Name = \"Program\"",
                "Public Sub Main()",
                "    Work",
                "    Debug.Print \"back\"",
                "End Sub",
                "Private Sub Work()",
                "    Dim s As Object",
                "    Set s = CreateObject(\"Lab.Shelf\")",
                "    Set s = Nothing",
                "    Debug.Print \"gone\"",
                "End Sub",
                ""), (provider, run, _) =>
                {
                    output = [.. run.Output.Select(line => line.Trim())];
                    recoveries = CompiledExecutionTests.ByName(provider).TryGetValue("Work", out var work) ? work.Body?.Recoveries : null;
                    return Task.CompletedTask;
                }, libraries: new WorkspaceLibraries([], new InMemoryLibrarySource(Lab), server, true), engine: engine);
        }

        CollectionAssert.AreEqual(new[] { "gone", "back" }, output);
        Assert.HasCount(1, server.Released);
        Assert.AreSame(server.Created[0], server.Released[0]);
        if (engine == VBExecutionEngine.Compiled && !RDCore.Runtime.Compiled.CompiledExecution.HandsOverAtRandom)
        {
            Assert.AreEqual(1L, recoveries);
        }
    }

    // what a member declared As String returns where the server said nothing is "" - not the text of the number 0 - and a Date's is day 0.
    [TestMethod]
    public async Task NothingReturnedForAStringOrADate_IsTheirDefault()
        => CollectionAssert.AreEqual(new[] { "[]", "0", "True" }, (await Run(true, ["Lab"],
            "Dim s As Lab.Shelf",
            "Set s = CreateObject(\"Lab.Shelf\")",
            "Debug.Print \"[\" & s.Blank & \"]\"",
            "Debug.Print Len(s.Blank)",
            "Debug.Print s.Stamp = 0")).Output);

    [TestMethod]
    public async Task AnObjectOfAClassAReferencedLibraryDeclares_IsAnObjectOfThatClass()
        => CollectionAssert.AreEqual(new[] { "Shelf", "empty" }, (await Run(true, ["Lab"],
            "Dim s As Lab.Shelf",
            "Set s = CreateObject(\"Lab.Shelf\")",
            "Debug.Print TypeName(s)",
            "Debug.Print s.Label")).Output);

    [TestMethod]
    public async Task WhenTheEnvironmentRefusesAutomation_NoObjectIsMade_AndTheRefusalIsPermissionDenied()
    {
        var (output, server) = await Run(false, [],
            "On Error Resume Next",
            "Dim s As Object",
            "Set s = CreateObject(\"Lab.Shelf\")",
            "Debug.Print Err.Number");

        Assert.IsEmpty(server.Requests);
        CollectionAssert.AreEqual(new[] { "70" }, output);
    }

    [TestMethod]
    public async Task AClassNoServerHas_IsAnObjectTheComponentCannotCreate()
        => CollectionAssert.AreEqual(new[] { "429" }, await Run(
            "On Error Resume Next",
            "Dim s As Object",
            "Set s = CreateObject(\"No.Such\")",
            "Debug.Print Err.Number"));

    // MS-VBA reports a machine that is not there by its HRESULT, not as error 462 (observed in Excel).
    [TestMethod]
    public async Task AnObjectOnAMachineThatIsNotThere_IsTheServersHResult()
    {
        var (output, server) = await Run(true, [],
            "On Error Resume Next",
            "Dim s As Object",
            "Set s = CreateObject(\"Lab.Shelf\", \"faraway\")",
            "Debug.Print Err.Number");

        CollectionAssert.AreEqual(new[] { "-2147023174" }, output);
        Assert.AreEqual(new ExternalObjectRequest(ExternalObjectSource.Create, "Lab.Shelf", ServerName: "faraway"), server.Requests.Single());
    }

    [TestMethod]
    public async Task GetObject_WithAClassAndNoPath_IsTheObjectThatIsRunning()
        => CollectionAssert.AreEqual(new[] { "running" }, await Run(
            "Dim s As Object",
            "Set s = GetObject(, \"Lab.Shelf\")",
            "Debug.Print s.Label"));

    [TestMethod]
    public async Task GetObject_WithAClassThatIsNotRunning_IsAnObjectTheComponentCannotCreate()
        => CollectionAssert.AreEqual(new[] { "429" }, await Run(
            "On Error Resume Next",
            "Dim s As Object",
            "Set s = GetObject(, \"Lab.Idle\")",
            "Debug.Print Err.Number"));

    [TestMethod]
    public async Task GetObject_WithAPath_IsTheObjectOfThatFile_OpenedByTheClassGivenIfAny()
        => CollectionAssert.AreEqual(new[] { "a.shelf|", "b.shelf|Lab.Shelf" }, await Run(
            "Dim s As Object",
            "Set s = GetObject(\"a.shelf\")",
            "Debug.Print s.Label",
            "Set s = GetObject(\"b.shelf\", \"Lab.Shelf\")",
            "Debug.Print s.Label"));

    [TestMethod]
    public async Task GetObject_WithAFileThatCannotBeOpened_IsFileOrClassNameNotFound()
        => CollectionAssert.AreEqual(new[] { "432" }, await Run(
            "On Error Resume Next",
            "Dim s As Object",
            "Set s = GetObject(\"missing.shelf\")",
            "Debug.Print Err.Number"));

    // an empty path is a new object of the class (observed in Excel).
    [TestMethod]
    public async Task GetObject_WithAnEmptyPathAndAClass_IsANewObject()
    {
        var (output, server) = await Run(true, [],
            "Dim s As Object",
            "Set s = GetObject(\"\", \"Lab.Shelf\")",
            "Debug.Print s.Label");

        CollectionAssert.AreEqual(new[] { "empty" }, output);
        Assert.AreEqual(ExternalObjectSource.Create, server.Requests.Single().Source);
    }

    [TestMethod]
    public async Task GetObject_WithNeitherAPathNorAClass_IsATypeMismatch()
        => CollectionAssert.AreEqual(new[] { "13" }, await Run(
            "On Error Resume Next",
            "Dim s As Object",
            "Set s = GetObject()",
            "Debug.Print Err.Number"));

    // code loaded while the program waits at a break, as an edit loads it, leaves the program the outside world it was run with.
    [TestMethod]
    public async Task AModuleLoadedAtABreak_LeavesTheProgramItsServers()
    {
        var program = "Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\n    Stop\r\n    Dim s As Object\r\n"
            + "    Set s = CreateObject(\"Lab.Shelf\")\r\n    Debug.Print s.Label\r\nEnd Sub\r\n";
        ExecuteResult? resumed = null;
        await InspectAsync([], program, async (provider, stopped, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
            var parse = new RDCore.Parsing.ModuleParser().Parse(new Uri(Path.Combine(Root, "Program.bas")), program);
            Assert.IsTrue(provider.Session.Symbols.TryResolveValue("Program", GlobalSymbols.UnresolvedSymbol, out var module));
            Assert.IsEmpty(new ModuleLoader(provider.Session, provider.Image, Substitute.For<IErrorDetailsRecorder>()).Load(module!, parse));

            resumed = await new HostDebugResumeHandler(provider, NullLogger<HostDebugResumeHandler>.Instance)
                .Handle(new HostDebugResumeParams(), CancellationToken.None).WaitAsync(TimeSpan.FromMinutes(5));
        }, debug: true, libraries: new WorkspaceLibraries([], new InMemoryLibrarySource(Lab), new FakeServer()));

        Assert.IsNotNull(resumed);
        Assert.AreEqual(ExecutionOutcome.Completed, resumed.Outcome, resumed.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "empty" }, resumed.Output.Select(line => line.Trim()).ToArray());
    }

    [TestMethod]
    public async Task GetObject_WithAnEmptyPathAndNoClass_IsAnInvalidProcedureCall()
        => CollectionAssert.AreEqual(new[] { "5" }, await Run(
            "On Error Resume Next",
            "Dim s As Object",
            "Set s = GetObject(\"\")",
            "Debug.Print Err.Number"));
}
