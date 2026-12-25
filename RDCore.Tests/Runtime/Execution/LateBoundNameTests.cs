using System.Globalization;
using System.IO.Abstractions.TestingHelpers;
using NSubstitute;
using RDCore.External.Automation;
using RDCore.Runtime.Execution.External;
using RDCore.Runtime.Execution.External.Automation;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Runtime.Shared;
using RDCore.Tests.Cli;
using RDCore.Tests.Runtime.Libraries;

namespace RDCore.Tests.Runtime.Execution;

/// <summary>
/// A late-bound name is the member's own: one that no member can have is error 438 and reaches nothing, and the execution policy decides a call by the
/// member that is called (RD-VBAL §2.6.3), whatever names it and whatever the object is declared as.
/// </summary>
/// <remarks>
/// The programs' files are in memory: <c>a</c> is a file that is there, and <c>d</c> a folder that is not.
/// </remarks>
[TestClass]
public sealed class LateBoundNameTests
{
    private static readonly string Root = OperatingSystem.IsWindows() ? @"C:\data" : "/data";
    private static readonly string FileA = Path.Combine(Root, "a.txt");

    private static readonly ExecutionPolicy NoWrites = ExecutionPolicy.Default with { FileSystemWrite = new(ExecutionPolicyMode.Block) };
    private static readonly ExecutionPolicy NoReads = ExecutionPolicy.Default with { FileSystemRead = new(ExecutionPolicyMode.Block) };

    // why a row is not run: the provider of a Scripting object takes the call of CallByName itself, whose first argument the object is, for a call of the
    // object's member (ScriptingCallProvider.CanDispatch), and the run ends there.
    private const string CallByNameOfScripting = "CallByName on an object of the Scripting library ends the run with an internal error, whatever the member";

    // a library of the workspace's own, whose IUnknown any object is one of, as every library's is.
    private static readonly LibraryDescription Lab = new()
    {
        Name = "Lab",
        Classes =
        [
            new ClassDescription
            {
                Name = "IUnknown",
                Members =
                [
                    new MemberDescription { Name = "DeleteFile", Kind = MemberKind.Method, Parameters = [new ParameterDescription { Name = "FileSpec", Type = "String", IsByVal = true }] },
                    new MemberDescription { Name = "x.DeleteFile", Kind = MemberKind.Method, Parameters = [new ParameterDescription { Name = "FileSpec", Type = "String", IsByVal = true }] },
                ],
            },
        ],
    };

    private static Task<(string Printed, bool IsThere)> RunAsync(ExecutionPolicy policy, VBExecutionEngine engine, params string[] lines)
        => RunAsync(policy, engine, UnavailableAutomationServer.Instance, lines);

    // what the program printed, and whether the file is still there after it. A program that stops before its end fails the test with what the run says.
    private static async Task<(string Printed, bool IsThere)> RunAsync(
        ExecutionPolicy policy, VBExecutionEngine engine, IAutomationServer server, params string[] lines)
    {
        if (engine is VBExecutionEngine.Compiled)
        {
            CompiledExecutionTests.RequirePayloads();
        }

        var disk = new MockFileSystem(new Dictionary<string, MockFileData> { [FileA] = new("one") }, Root);
        var printed = string.Empty;
        await ModuleWorkspace.InspectAsync([], string.Join("\r\n",
        [
            "Attribute VB_Name = \"Program\"",
            "Option Explicit",
            "Public Sub Main()",
            "    Dim fso As Object, f As Object, v As Variant, u As Lab.IUnknown, a As String, d As String",
            "    On Error Resume Next",
            $"    a = \"{FileA}\"",
            $"    d = \"{Path.Combine(Root, "d")}\"",
            "    Set fso = CreateObject(\"Scripting.FileSystemObject\")",
            .. lines.Select(line => "    " + line),
            "End Sub",
            "",
        ]), (_, run, _) =>
        {
            printed = string.Join(" ", run.Output.Select(line => line.Trim()));
            Assert.AreEqual(ExecutionOutcome.Completed, run.Outcome,
                $"{string.Join(" | ", lines)}: {run.ErrorMessage} {string.Join("; ", run.Diagnostics ?? [])} It printed \"{printed}\".");
            return Task.CompletedTask;
        }, libraries: new ModuleWorkspace.WorkspaceLibraries(["Lab"], new InMemoryLibrarySource(Lab), server),
            engine: engine, environment: profile => profile with { Policy = policy }, sessionFileSystem: disk);
        return (printed, disk.File.Exists(FileA));
    }

    // a name with a dot is no member's: the call and the assignment, however they are written, are 438 under a policy that refuses the member the name ends
    // with as under one that refuses nothing, and the file is as it was.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, "CallByName fso, \"x.DeleteFile\", VbMethod, a", IgnoreMessage = CallByNameOfScripting)]
    [DataRow(VBExecutionEngine.Compiled, "CallByName fso, \"x.DeleteFile\", VbMethod, a", IgnoreMessage = CallByNameOfScripting)]
    [DataRow(VBExecutionEngine.Interpreter, "fso.[x.DeleteFile] a")]
    [DataRow(VBExecutionEngine.Compiled, "fso.[x.DeleteFile] a")]
    [DataRow(VBExecutionEngine.Interpreter, "fso.[x.DeleteFile] FileSpec:=a")]
    [DataRow(VBExecutionEngine.Interpreter, "CallByName f, \"x.Name\", VbLet, \"c.txt\"", IgnoreMessage = CallByNameOfScripting)]
    [DataRow(VBExecutionEngine.Interpreter, "f.[x.Name] = \"c.txt\"")]
    [DataRow(VBExecutionEngine.Compiled, "f.[x.Name] = \"c.txt\"")]
    [DataRow(VBExecutionEngine.Interpreter, "Set u = fso: u.[x.DeleteFile] a")]
    public async Task ANameWithADot_Is438_AndReachesNoFile_WhateverThePolicy(VBExecutionEngine engine, string statement)
    {
        string[] program = ["Set f = fso.GetFile(a)", "Debug.Print Err.Number", statement, "Debug.Print Err.Number"];

        var refusing = await RunAsync(NoWrites, engine, program);
        var allowing = await RunAsync(ExecutionPolicy.Default, engine, program);

        Assert.AreEqual(("0 438", true), refusing);
        Assert.AreEqual(("0 438", true), allowing);
    }

    // CallByName calls the member of the name it is given, as it is given it, under the policy the platform has by default.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, "CallByName f, \"Stock\", VbMethod, a", "Stock")]
    [DataRow(VBExecutionEngine.Compiled, "CallByName f, \"Stock\", VbMethod, a", "Stock")]
    [DataRow(VBExecutionEngine.Interpreter, "v = CallByName(f, \"Stock\", VbGet)", "Stock")]
    [DataRow(VBExecutionEngine.Interpreter, "CallByName f, \"Stock\", VbLet, \"c\"", "Stock")]
    [DataRow(VBExecutionEngine.Interpreter, "CallByName f, \"Stock \", VbMethod, a", "Stock ")]
    [DataRow(VBExecutionEngine.Interpreter, "CallByName f, \"Stock\" & Chr$(9), VbMethod, a", "Stock\t")]
    [DataRow(VBExecutionEngine.Interpreter, "CallByName f, \"Stock/let\", VbMethod, a", "Stock/let")]
    [DataRow(VBExecutionEngine.Interpreter, "CallByName f, \"[Stock]\", VbMethod, a", "[Stock]")]
    [DataRow(VBExecutionEngine.Interpreter, "CallByName f, ChrW$(-205) & \"tock\", VbMethod, a", "\uFF33tock")]
    public async Task CallByName_GivesAServerTheNameAsItIs(VBExecutionEngine engine, string statement, string name)
    {
        var (printed, called) = await RunOnAServerAsync(engine, statement);

        Assert.AreEqual("0 0", printed);
        Assert.AreEqual(name, called.Single());
    }

    // a name no member can have is no member's by CallByName either.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, "CallByName f, \"x.Stock\", VbMethod, a")]
    [DataRow(VBExecutionEngine.Compiled, "CallByName f, \"x.Stock\", VbMethod, a")]
    [DataRow(VBExecutionEngine.Interpreter, "v = CallByName(f, \"x.Stock\", VbGet)")]
    [DataRow(VBExecutionEngine.Interpreter, "CallByName f, \"x.Stock\", VbLet, \"c\"")]
    [DataRow(VBExecutionEngine.Interpreter, "CallByName f, \"x.Stock\", VbSet, fso")]
    [DataRow(VBExecutionEngine.Interpreter, "CallByName f, \"Stock\" & Chr$(0), VbMethod, a")]
    [DataRow(VBExecutionEngine.Interpreter, "CallByName f, \"\", VbMethod, a")]
    [DataRow(VBExecutionEngine.Interpreter, "CallByName f, \".Stock\", VbMethod, a")]
    [DataRow(VBExecutionEngine.Interpreter, "CallByName f, \"Stock.\", VbMethod, a")]
    public async Task CallByName_OfANameNoMemberHas_Is438_AndReachesNoServer(VBExecutionEngine engine, string statement)
    {
        var (printed, called) = await RunOnAServerAsync(engine, statement);

        Assert.AreEqual("0 438", printed);
        Assert.IsEmpty(called);
    }

    // what the program printed before and after the statement, where f is an object of a server, and the names of the members the server was asked to call.
    private static async Task<(string Printed, List<string> Called)> RunOnAServerAsync(VBExecutionEngine engine, string statement)
    {
        var called = new List<string>();
        var server = Substitute.For<IAutomationServer>();
        server.IsAvailable.Returns(true);
        server.GetObject(Arg.Any<ExternalObjectRequest>()).Returns(_ => new object());
        server.Invoke(Arg.Any<object>(), Arg.Any<string>(), Arg.Any<AutomationInvocation>(), Arg.Any<object?[]>(), Arg.Any<bool[]>(), Arg.Any<CultureInfo>())
            .Returns(call =>
            {
                called.Add(call.ArgAt<string>(1));
                return null;
            });

        var (printed, _) = await RunAsync(ExecutionPolicy.Default, engine, server,
            "Set f = CreateObject(\"Lab.Shelf\")", "Debug.Print Err.Number", statement, "Debug.Print Err.Number");
        return (printed, called);
    }

    [TestMethod]
    [Ignore(CallByNameOfScripting)]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task CallByName_OnAFileSystemObject_IsDecidedAsTheMemberItNames(VBExecutionEngine engine)
    {
        string[] program = ["Debug.Print Err.Number", "CallByName fso, \"DeleteFile\", VbMethod, a", "Debug.Print Err.Number"];

        var refusing = await RunAsync(NoWrites, engine, program);
        var allowing = await RunAsync(ExecutionPolicy.Default, engine, program);

        Assert.AreEqual(("0 70", true), refusing);
        Assert.AreEqual(("0 0", false), allowing);
    }

    // arguments given to a member that takes none go to the default member of the collection it returns, which reads the folder or the machine's drives:
    // the policy decides the call by that member. The collection alone is no read. Where the policy lets it read, the folder is empty: no such file is 53 and
    // no such folder 76; which drives there are is the machine's to say.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, "Set v = f.Files(\"a.txt\")", "0 53")]
    [DataRow(VBExecutionEngine.Compiled, "Set v = f.Files(\"a.txt\")", "0 53")]
    [DataRow(VBExecutionEngine.Interpreter, "Set v = f.SubFolders(\"e\")", "0 76")]
    [DataRow(VBExecutionEngine.Interpreter, "Set v = fso.Drives(\"C\")", null)]
    [DataRow(VBExecutionEngine.Interpreter, "Set v = CallByName(f, \"Files\", VbGet, \"a.txt\")", "0 53", IgnoreMessage = CallByNameOfScripting)]
    public async Task ArgumentsGivenToACollectionsMember_AreDecidedAsTheItemTheyRead(VBExecutionEngine engine, string statement, string? allowed)
    {
        string[] program = ["Set f = fso.CreateFolder(d)", "Set v = f.Files", "Debug.Print Err.Number", statement, "Debug.Print Err.Number"];

        var refusing = await RunAsync(NoReads, engine, program);
        var allowing = await RunAsync(ExecutionPolicy.Default, engine, program);

        Assert.AreEqual("0 70", refusing.Printed);
        if (allowed is null)
        {
            Assert.AreNotEqual("0 70", allowing.Printed);
        }
        else
        {
            Assert.AreEqual(allowed, allowing.Printed);
        }
    }

    // an object is of its own class, whatever class of the workspace's libraries it is declared as: the policy decides the call by the object's.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AMemberCalledThroughAnotherLibrarysClass_IsDecidedAsTheObjectsOwn(VBExecutionEngine engine)
    {
        string[] program = ["Set u = fso", "Debug.Print Err.Number", "u.DeleteFile a", "Debug.Print Err.Number"];

        var refusing = await RunAsync(NoWrites, engine, program);
        var allowing = await RunAsync(ExecutionPolicy.Default, engine, program);

        Assert.AreEqual(("0 70", true), refusing);
        Assert.AreEqual(("0 0", false), allowing, "the same call where the policy lets files be written");
    }

    // what stands for a server: it runs every call, and says which it was given.
    private sealed class StandInServer : IExternalCallProvider, IExternalCallInterceptor
    {
        public List<string> Called { get; } = [];

        public List<string> Seen { get; } = [];

        public bool CanDispatch(ExternalCallRequest request) => true;

        public RuntimeSemanticsEvaluationResult Dispatch(ExternalCallRequest request, IRuntimeSymbolResolver resolver)
        {
            Called.Add(request.Member.Name);
            return RuntimeSemanticsEvaluationResult.Success(new VBLongValue(1));
        }

        public ExternalCallDecision Intercept(ExternalCallRequest request, IRuntimeSession session)
        {
            Seen.Add(request.Member.Name);
            return ExternalCallDecision.Allow;
        }
    }

    private static int? ErrorOf(StandInServer server, VBTypeMemberSymbol member) => ErrorOf(server, new ExternalCallRequest(member, []));

    private static int? ErrorOf(StandInServer server, ExternalCallRequest request)
    {
        var session = Substitute.For<IRuntimeSession>();
        session.Environment.Returns(new RuntimeEnvironmentProfile(Is64Bit: true, 0, 1252, false));
        return ExternalCallPipeline.For(session, [server], [server])
            .Invoke(request, Substitute.For<IRuntimeSymbolResolver>()).ErrorInfo?.ErrorId;
    }

    // the members of a class are kept for the process: each test has classes of its own.
    private static VBTypeMemberSymbol Late(string className, string name, bool named = false)
    {
        var member = LateBinding.MemberOf(LateBinding.ClassNamed(className), name, AutomationInvocation.Get);
        return named ? LateBinding.WithArgumentNames(member, ["Speed"]) : member;
    }

    // a server reads a name up to its first null character (<NUL> here), and [DISPID=n] as the identifier n: neither is the name the call was seen under.
    [TestMethod]
    [DataRow("x.Run", false)]
    [DataRow("x.Run", true)]
    [DataRow("Run.", false)]
    [DataRow("Run.", true)]
    [DataRow("", false)]
    [DataRow("", true)]
    [DataRow("Run<NUL>", false)]
    [DataRow("Run<NUL>x", true)]
    [DataRow("[DISPID=3]", false)]
    [DataRow("[DISPID=3]", true)]
    [DataRow("[dispid=0]", false)]
    public void ANameNoMemberHas_Is438_AndReachesNoServerNorInterceptor(string name, bool named)
    {
        var server = new StandInServer();

        var error = ErrorOf(server, Late("RefusedNames", name.Replace("<NUL>", "\0"), named));

        Assert.AreEqual((int)VBRuntimeErrorId.ObjectDoesntSupportThisPropertyOrMethod, error);
        Assert.IsEmpty(server.Called);
        Assert.IsEmpty(server.Seen);
    }

    // a server says which names its object has: every name a member can have reaches it, and so do the default member's and the enumerator's own.
    [TestMethod]
    [DataRow("Run")]
    [DataRow("Libellé")]
    [DataRow("[Total Due]")]
    [DataRow(LateBinding.DefaultMemberName)]
    [DataRow(LateBinding.EnumerationMemberName)]
    public void ANameAMemberCanHave_ReachesTheServer(string name)
    {
        var server = new StandInServer();

        Assert.IsNull(ErrorOf(server, Late("ReachedNames", name)));
        Assert.AreEqual(name, server.Called.Single());
    }

    // the default member's own name and another spelling of it are two names, whichever a program gives first.
    [TestMethod]
    [DataRow("RefusedFirst", false, "[dispid=0]", LateBinding.DefaultMemberName)]
    [DataRow("ReachedFirst", false, LateBinding.DefaultMemberName, "[dispid=0]")]
    [DataRow("RefusedFirstNamed", true, "[dispid=0]", LateBinding.DefaultMemberName)]
    [DataRow("ReachedFirstNamed", true, LateBinding.DefaultMemberName, "[dispid=0]")]
    public void ANameNoMemberHas_LeavesTheDefaultMemberAsItIs_InEitherOrder(string className, bool named, string first, string second)
    {
        foreach (var name in new[] { first, second })
        {
            var server = new StandInServer();

            var error = ErrorOf(server, Late(className, name, named));

            Assert.AreEqual(name == LateBinding.DefaultMemberName ? null : (int?)VBRuntimeErrorId.ObjectDoesntSupportThisPropertyOrMethod, error, name);
        }
    }

    // a server reads a ProgID up to its first null character: with one, it is no class's, however the object is asked for. The last is New of a class a
    // library describes.
    [TestMethod]
    [DataRow(ExternalObjectSource.Create)]
    [DataRow(ExternalObjectSource.Running)]
    [DataRow(ExternalObjectSource.File)]
    [DataRow(null)]
    public void AProgIdWithANullCharacter_Is429_AndReachesNoServerNorInterceptor(ExternalObjectSource? source)
    {
        const string ProgId = "Lab.Shelf\0";
        var request = source is { } obtains
            ? ExternalCallRequest.ForObject(new ExternalObjectRequest(obtains, ProgId, PathName: obtains is ExternalObjectSource.File ? "a.shelf" : null))
            : new ExternalCallRequest(ClassLifecycleInterface.Initialize, [],
                Creates: (VBClassModuleSymbol)LateBinding.ClassNamed("Rack").With(SymbolProperties.ProgId, ProgId));
        var server = new StandInServer();

        var error = ErrorOf(server, request);

        Assert.AreEqual((int)VBRuntimeErrorId.ActiveXComponentCantCreateObject, error);
        Assert.IsEmpty(server.Called);
        Assert.IsEmpty(server.Seen);
    }
}
