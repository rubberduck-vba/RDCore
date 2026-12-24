using System.IO.Abstractions.TestingHelpers;
using NSubstitute;
using RDCore.External.Automation;
using RDCore.Runtime.Execution.External;
using RDCore.Runtime.Execution.External.Automation;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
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

    // what the program printed, and whether the file is still there after it.
    private static async Task<(string Printed, bool IsThere)> RunAsync(ExecutionPolicy policy, VBExecutionEngine engine, params string[] lines)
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
            return Task.CompletedTask;
        }, libraries: new ModuleWorkspace.WorkspaceLibraries(["Lab"], new InMemoryLibrarySource(Lab), UnavailableAutomationServer.Instance),
            engine: engine, environment: profile => profile with { Policy = policy }, sessionFileSystem: disk);
        return (printed, disk.File.Exists(FileA));
    }

    // a name with a dot is no member's: the call and the assignment, however they are written, are 438 under a policy that refuses the member the name ends
    // with as under one that refuses nothing, and the file is as it was.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, "CallByName fso, \"x.DeleteFile\", VbMethod, a")]
    [DataRow(VBExecutionEngine.Compiled, "CallByName fso, \"x.DeleteFile\", VbMethod, a")]
    [DataRow(VBExecutionEngine.Interpreter, "fso.[x.DeleteFile] a")]
    [DataRow(VBExecutionEngine.Compiled, "fso.[x.DeleteFile] a")]
    [DataRow(VBExecutionEngine.Interpreter, "fso.[x.DeleteFile] FileSpec:=a")]
    [DataRow(VBExecutionEngine.Interpreter, "CallByName f, \"x.Name\", VbLet, \"c.txt\"")]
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

    // a name that is nearly a member's is not the member's: 438 for each, under a policy that would let the member be called.
    [TestMethod]
    public async Task ANameThatIsNearlyAMembers_Is438_AndReachesNoFile()
    {
        string[] names =
        [
            "\"\"", "\".DeleteFile\"", "\"DeleteFile.\"", "\"DeleteFile \"", "\"DeleteFile/let\"", "\"[DeleteFile]\"", "\"DeleteFile\" & Chr$(0)",
            "\"DeleteFile\" & Chr$(9)", "ChrW$(-220) & \"eleteFile\"",
        ];

        var ran = await RunAsync(ExecutionPolicy.Default, VBExecutionEngine.Interpreter,
            [.. names.Select(name => $"CallByName fso, {name}, VbMethod, a: Debug.Print Err.Number: Err.Clear")]);

        Assert.AreEqual((string.Join(" ", names.Select(_ => "438")), true), ran);
    }

    // arguments given to a member that takes none go to the default member of the collection it returns, which reads the folder or the machine's drives:
    // the policy decides the call by that member. The collection alone is no read.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, "Set v = f.Files(\"a.txt\")")]
    [DataRow(VBExecutionEngine.Compiled, "Set v = f.Files(\"a.txt\")")]
    [DataRow(VBExecutionEngine.Interpreter, "Set v = f.SubFolders(\"e\")")]
    [DataRow(VBExecutionEngine.Interpreter, "Set v = fso.Drives(\"C\")")]
    [DataRow(VBExecutionEngine.Interpreter, "Set v = CallByName(f, \"Files\", VbGet, \"a.txt\")")]
    public async Task ArgumentsGivenToACollectionsMember_AreDecidedAsTheItemTheyRead(VBExecutionEngine engine, string statement)
    {
        string[] program = ["Set f = fso.CreateFolder(d)", "Set v = f.Files", "Debug.Print Err.Number", statement, "Debug.Print Err.Number"];

        var refusing = await RunAsync(NoReads, engine, program);
        var allowing = await RunAsync(ExecutionPolicy.Default, engine, program);

        Assert.AreEqual("0 70", refusing.Printed);
        Assert.AreNotEqual("0 70", allowing.Printed);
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

    private static int? ErrorOf(StandInServer server, VBTypeMemberSymbol member)
    {
        var session = Substitute.For<IRuntimeSession>();
        session.Environment.Returns(new RuntimeEnvironmentProfile(Is64Bit: true, 0, 1252, false));
        return ExternalCallPipeline.For(session, [server], [server])
            .Invoke(new ExternalCallRequest(member, []), Substitute.For<IRuntimeSymbolResolver>()).ErrorInfo?.ErrorId;
    }

    private static VBTypeMemberSymbol Late(string name) => LateBinding.MemberOf(LateBinding.ClassNamed("Zed.Thing"), name, AutomationInvocation.Get);

    // a server reads a name up to its first null character, and [DISPID=n] as the identifier n: neither is the name the call was seen under.
    [TestMethod]
    public void ANameNoMemberHas_Is438_AndReachesNoServerNorInterceptor()
    {
        foreach (var name in new[] { "x.Run", "Run.", "", "Run\0", "Run\0x", "[DISPID=3]", "[dispid=0]" })
        {
            foreach (var named in new[] { false, true })
            {
                var server = new StandInServer();

                var error = ErrorOf(server, named ? LateBinding.WithArgumentNames(Late(name), ["Speed"]) : Late(name));

                var row = $"'{name.Replace("\0", "<NUL>")}'{(named ? " with a named argument" : "")}";
                Assert.AreEqual((int)VBRuntimeErrorId.ObjectDoesntSupportThisPropertyOrMethod, error, row);
                Assert.IsEmpty(server.Called, row);
                Assert.IsEmpty(server.Seen, row);
            }
        }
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

        Assert.IsNull(ErrorOf(server, Late(name)));
        Assert.AreEqual(name, server.Called.Single());
    }
}
