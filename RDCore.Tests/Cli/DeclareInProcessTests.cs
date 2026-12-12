using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using RDCore.CLI;
using RDCore.CLI.App.Bench;
using RDCore.CLI.App.Commands;
using RDCore.External.Native;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Build;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Server.Configuration;
using RDCore.Tests.Cli.Repl;
using RDCore.Tests.Runtime.Libraries;
using System.Globalization;
using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A <c>Declare</c> of a library the execution policy trusts is called in the process that runs the program, where the host allows it and the program's
/// profile has that process's bitness; any other is called in the external host. These call the C library of the platform they run on.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.2.3.5 External Procedure Declaration")]
public sealed class DeclareInProcessTests
{
    // the C library as a Lib string names it, and the function of it that says which process called it.
    private static string CLibrary => OperatingSystem.IsWindows() ? "msvcrt" : OperatingSystem.IsMacOS() ? "libc.dylib" : "libc.so.6";

    private static string EntryPoint => OperatingSystem.IsWindows() ? "_getpid" : "getpid";

    // the program, the types its module declares, and what else it declares after Main: procedures it never calls, which the session's code holds all the
    // same.
    private static string Program(string[] types, string[] more) => "Attribute VB_Name = \"Program\"\r\n" + string.Join("\r\n",
        [
            $"Private Declare PtrSafe Function ProcessId Lib \"{CLibrary}\" Alias \"{EntryPoint}\" () As Long",
            .. types,
            "Public Sub Main()",
            "Debug.Print ProcessId",
            "Debug.Print ProcessId",
            "End Sub",
            .. more,
        ]) + "\r\n";

    // the program run with the machine's external host, and an in-process service where the host allows one, which it sets as an environment host started
    // for one program sets it.
    private static Task<string[]> Run(
        SdkLibraryImportsRuleOptions imports, bool hostAllows = true, bool otherBitness = false, string[]? more = null, string[]? types = null)
    {
        var libraries = new WorkspaceLibraries([], new InMemoryLibrarySource(), Outside: MachineExternal.World,
            InProcessLibraries: hostAllows ? new NativeCallService(UnsupportedNativePlatform.Instance) : null);
        return RunAsync(Program(types ?? [], more ?? []), libraries, profile => profile with
        {
            Is64Bit = Environment.Is64BitProcess != otherBitness,
            Policy = new SdkExecutionPolicyOptions { LibraryImports = imports }.ToPolicy(),
        });
    }

    private static int[] ProcessIds(IEnumerable<string> output)
        => [.. output.Where(line => int.TryParse(line, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            .Select(line => int.Parse(line, CultureInfo.InvariantCulture))];

    [TestMethod]
    public async Task ALibraryThePolicyTrusts_IsCalledInTheProcessThatRunsTheProgram()
    {
        var output = await Run(new() { TrustedLibraries = [CLibrary] });

        CollectionAssert.AreEqual(new[] { Environment.ProcessId, Environment.ProcessId }, ProcessIds(output));
        Assert.HasCount(2, output, "nothing is said of a library that runs where it is trusted to");
    }

    [TestMethod]
    public async Task ALibraryThePolicyDoesNotTrust_IsCalledInTheExternalHost()
    {
        var output = await Run(new());

        Assert.HasCount(2, ProcessIds(output));
        Assert.IsFalse(ProcessIds(output).Contains(Environment.ProcessId));
    }

    [TestMethod]
    public async Task AFunctionThePolicyWithdraws_FromALibraryItTrusts_IsCalledInTheExternalHost()
    {
        var output = await Run(new() { TrustedLibraries = [CLibrary], UntrustedFunctions = [$"{CLibrary}!{EntryPoint}"] });

        Assert.HasCount(2, ProcessIds(output));
        Assert.IsFalse(ProcessIds(output).Contains(Environment.ProcessId));
    }

    // a handle one function of a library gives out is valid only in the process that loaded the library: a session that declares a function whose trust
    // is withdrawn calls the whole library in the external host, though it never calls that function, and is told once.
    [TestMethod]
    public async Task ATrustedLibrary_OfWhichTheSessionDeclaresAWithdrawnFunction_IsCalledInTheExternalHost_AndSaidOnce()
    {
        var output = await Run(new() { TrustedLibraries = [CLibrary], UntrustedFunctions = [$"{CLibrary}!abs"] },
            types: [$"Private Declare PtrSafe Function Absolute Lib \"{CLibrary}\" Alias \"abs\" (ByVal n As Long) As Long"]);

        Assert.HasCount(2, ProcessIds(output));
        Assert.IsFalse(ProcessIds(output).Contains(Environment.ProcessId));
        var said = output.Where(line => !int.TryParse(line, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)).ToArray();
        Assert.HasCount(1, said, string.Join("; ", output));
        StringAssert.Contains(said[0], CLibrary);
        StringAssert.Contains(said[0], "Absolute");
    }

    // no host allows it: a grant alone changes nothing.
    [TestMethod]
    public async Task ALibraryThePolicyTrusts_WhereTheHostAllowsNoneInProcess_IsCalledInTheExternalHost()
    {
        var output = await Run(new() { TrustedLibraries = [CLibrary] }, hostAllows: false);

        Assert.HasCount(2, ProcessIds(output));
        Assert.IsFalse(ProcessIds(output).Contains(Environment.ProcessId));
    }

    // a program written for the other bitness declares its handles another width: it keeps the external host, and is told so once, however many calls.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ALibraryThePolicyTrusts_ForAProfileOfTheOtherBitness_IsCalledInTheExternalHost_AndSaidOnce()
    {
        var output = await Run(new() { TrustedLibraries = [CLibrary] }, otherBitness: true);

        Assert.HasCount(2, ProcessIds(output));
        Assert.IsFalse(ProcessIds(output).Contains(Environment.ProcessId));
        var said = output.Where(line => !int.TryParse(line, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)).ToArray();
        Assert.HasCount(1, said, string.Join("; ", output));
        StringAssert.Contains(said[0], CLibrary);
    }

    // the session's code gives the program an address of the session's own, which native code in this process could not read, wherever it is written: its
    // trusted libraries keep the external host for the whole session, which is told once, naming what it uses.
    [TestMethod]
    [DataRow("VarPtr", "Dim x As Long", "Debug.Print VarPtr(x)")]
    [DataRow("VarPtr", "Dim x As Long", "Debug.Print VBA.VarPtr(x)")]
    [DataRow("StrPtr", "Dim s As String", "Debug.Print StrPtr(s)")]
    [DataRow("ObjPtr", "Dim c As New Collection", "Debug.Print ObjPtr(c)")]
    [DataRow("AddressOf", "Dim f As LongPtr", "f = Held(AddressOf NeverCalled)")]
    public async Task ATrustedLibrary_OfASessionWhoseCodeTakesAnAddress_IsCalledInTheExternalHost_AndSaidOnce(string function, string declared, string use)
    {
        // Held passes on what it is given, as the FARPROC idiom does an AddressOf that native code is then given.
        var output = await Run(new() { TrustedLibraries = [CLibrary] },
            more: ["Private Sub NeverCalled()", declared, use, "End Sub", "Private Function Held(ByVal f As LongPtr) As LongPtr", "Held = f", "End Function"]);

        Assert.HasCount(2, ProcessIds(output));
        Assert.IsFalse(ProcessIds(output).Contains(Environment.ProcessId));
        var said = output.Where(line => !int.TryParse(line, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)).ToArray();
        Assert.HasCount(1, said, string.Join("; ", output));
        StringAssert.Contains(said[0], CLibrary);
        StringAssert.Contains(said[0], function);
    }

    // a procedure of the project's own of the same name is not the library's: it takes no address.
    [TestMethod]
    public async Task ATrustedLibrary_OfASessionWithAProcedureOfItsOwnNamedVarPtr_IsCalledInTheProcessThatRunsTheProgram()
    {
        var output = await Run(new() { TrustedLibraries = [CLibrary] },
            more:
            [
                "Private Function VarPtr(ByVal x As Long) As Long", "VarPtr = x", "End Function",
                "Private Sub NeverCalled()", "Debug.Print VarPtr(1)", "End Sub",
            ]);

        CollectionAssert.AreEqual(new[] { Environment.ProcessId, Environment.ProcessId }, ProcessIds(output));
        Assert.HasCount(2, output, string.Join("; ", output));
    }

    // LSet copies a record's bytes, and an object field's bytes are the address of the object's interface, the session's own; a record of numbers has none.
    [TestMethod]
    [DataRow("Thing As Collection", false)]
    [DataRow("Things(1) As Collection", false)]
    [DataRow("Inner As Holder", false)]
    [DataRow("Count As Long", true)]
    public async Task ATrustedLibrary_OfASessionThatLSetsARecord_RunsInProcess_OnlyWhereTheSourceHoldsNoObject(string field, bool inProcess)
    {
        var output = await Run(new() { TrustedLibraries = [CLibrary] },
            types:
            [
                "Private Type Holder", "    Thing As Collection", "End Type",
                "Private Type RecordFrom", $"    {field}", "End Type",
                "Private Type RecordInto", "    A As Long", "    B As Long", "End Type",
            ],
            more: ["Private Sub NeverCalled()", "Dim s As RecordFrom, t As RecordInto", "LSet t = s", "End Sub"]);

        Assert.AreEqual(inProcess, ProcessIds(output).All(id => id == Environment.ProcessId), string.Join("; ", output));
        Assert.HasCount(2, ProcessIds(output));
        Assert.HasCount(inProcess ? 2 : 3, output, string.Join("; ", output));
    }

    // rdc run runs one program in a process of its own, and calls a library the program's policy trusts there.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ATrustedLibrary_OfAProgramRdcRuns_IsCalledInRdcsProcess()
    {
        var file = Path.Combine(Path.GetTempPath(), "rdcore-inproc-run", "Program.bas");
        var fileSystem = new MockFileSystem();
        fileSystem.Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        fileSystem.File.WriteAllText(file, Program([], []));
        var environment = RuntimeEnvironmentProfile.Default with
        {
            Is64Bit = Environment.Is64BitProcess,
            Policy = new SdkExecutionPolicyOptions { LibraryImports = new() { TrustedLibraries = [CLibrary] } }.ToPolicy(),
        };
        var (output, error) = (new StringWriter(), new StringWriter());
        var runner = new BenchRunner(environment, fileSystem, Substitute.For<IErrorDetailsRecorder>(), NullLoggerFactory.Instance,
            new DirectoryLibrarySource(new FileSystem(), string.Empty));
        var command = new RunCommand(fileSystem, TestProjectFileLoader.Of(fileSystem), runner, Substitute.For<IErrorDetailsRecorder>(), output, error,
            new ScriptedKeys(interactive: false), Options.Create(new AppOptions()));

        Assert.AreEqual(ProgramRunner.Completed, await command.ExecuteAsync([file], CancellationToken.None), error.ToString());
        CollectionAssert.AreEqual(new[] { Environment.ProcessId, Environment.ProcessId }, ProcessIds(output.ToString().Split('\n')), output.ToString());
    }
}
