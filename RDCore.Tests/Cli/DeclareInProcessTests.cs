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
    // the C library as a Lib string names it, and the function of it that says which process called it. On Windows it is the Universal CRT, the same on
    // every architecture: the msvcrt of ARM64 exports no _getpid.
    private static string CLibrary => OperatingSystem.IsWindows() ? "ucrtbase" : OperatingSystem.IsMacOS() ? "libc.dylib" : "libc.so.6";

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

    // a library other than the C library, with a function that writes where a pointer points: modf(x, p) writes x's whole part at p.
    // On Windows it is msvcrt, which exports modf on every architecture.
    private static string MathLibrary => OperatingSystem.IsWindows() ? "msvcrt" : OperatingSystem.IsMacOS() ? "libm.dylib" : "libm.so.6";

    // a block the C library allocates, which the math library writes in and the C library reads: a pointer one library gives out, given to another, as a
    // clipboard handle is. It prints the whole part, 3, then the process that runs the C library.
    private static string Crossing() => "Attribute VB_Name = \"Program\"\r\n" + string.Join("\r\n",
        [
            $"Private Declare PtrSafe Function ProcessId Lib \"{CLibrary}\" Alias \"{EntryPoint}\" () As Long",
            $"Private Declare PtrSafe Function Allocate Lib \"{CLibrary}\" Alias \"malloc\" (ByVal size As LongPtr) As LongPtr",
            $"Private Declare PtrSafe Sub Release Lib \"{CLibrary}\" Alias \"free\" (ByVal block As LongPtr)",
            $"Private Declare PtrSafe Function CopyOut Lib \"{CLibrary}\" Alias \"memcpy\" "
                + "(ByRef target As Double, ByVal source As LongPtr, ByVal size As LongPtr) As LongPtr",
            $"Private Declare PtrSafe Function Fraction Lib \"{MathLibrary}\" Alias \"modf\" (ByVal x As Double, ByVal whole As LongPtr) As Double",
            "Public Sub Main()",
            "Dim block As LongPtr, part As Double, whole As Double",
            "block = Allocate(8)",
            "part = Fraction(3.25, block)",
            "CopyOut whole, block, 8",
            "Release block",
            "Debug.Print whole",
            "Debug.Print ProcessId",
            "End Sub",
        ]) + "\r\n";

    private static WorkspaceLibraries Libraries(bool hostAllows) => new([], new InMemoryLibrarySource(), Outside: MachineExternal.World,
        InProcessLibraries: hostAllows ? new NativeCallService(UnsupportedNativePlatform.Instance) : null);

    private static Func<RuntimeEnvironmentProfile, RuntimeEnvironmentProfile> Profile(SdkLibraryImportsRuleOptions imports, bool otherBitness = false)
        => profile => profile with
        {
            Is64Bit = Environment.Is64BitProcess != otherBitness,
            Policy = new SdkExecutionPolicyOptions { LibraryImports = imports }.ToPolicy(),
        };

    // the program run with the machine's external host, and an in-process service where the host allows one, which it sets as an environment host started
    // for one program sets it.
    private static Task<string[]> Run(
        SdkLibraryImportsRuleOptions imports, bool hostAllows = true, bool otherBitness = false, string[]? more = null, string[]? types = null,
        string? program = null)
        => RunAsync(program ?? Program(types ?? [], more ?? []), Libraries(hostAllows), Profile(imports, otherBitness));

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

    // a handle a library gives out is valid only in the process that loaded it, and another library may be given it: the session's trusted libraries run in
    // process only where the settings trust every library it declares. One they do not trust keeps them all in the external host, said once, and the
    // pointer that crosses from one library to the other is read where it was written.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task TrustedLibraries_RunInProcess_OnlyWhereEveryLibraryTheSessionDeclaresIsTrusted(bool mathTrusted)
    {
        var output = await Run(new() { TrustedLibraries = mathTrusted ? [CLibrary, MathLibrary] : [CLibrary] }, program: Crossing());

        var values = ProcessIds(output);
        Assert.HasCount(2, values, string.Join("; ", output));
        Assert.AreEqual(3, values[0], "the whole part, written by one library in a block of the other's");
        Assert.AreEqual(mathTrusted, values[1] == Environment.ProcessId, string.Join("; ", output));
        var said = output.Where(line => !int.TryParse(line, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)).ToArray();
        Assert.HasCount(mathTrusted ? 0 : 1, said, string.Join("; ", output));
        if (!mathTrusted)
        {
            StringAssert.Contains(said[0], MathLibrary);
        }
    }

    // a Declare the policy refuses never runs: it raises error 70 where it is reached, on every host. It is not trusted, so a session that declares one
    // calls its trusted libraries in the external host, and is told once, by the refused Declare.
    [TestMethod]
    public async Task ADeclareThePolicyRefuses_RaisesPermissionDenied_AndKeepsTheTrustedLibrariesInTheExternalHost()
    {
        var imports = new SdkLibraryImportsRuleOptions { TrustedLibraries = [CLibrary] };
        imports.Rules[$"{CLibrary}!abs"] = new() { Mode = ExecutionPolicyMode.Block };
        var program = "Attribute VB_Name = \"Program\"\r\n" + string.Join("\r\n",
            [
                $"Private Declare PtrSafe Function ProcessId Lib \"{CLibrary}\" Alias \"{EntryPoint}\" () As Long",
                $"Private Declare PtrSafe Function Absolute Lib \"{CLibrary}\" Alias \"abs\" (ByVal n As Long) As Long",
                "Public Sub Main()",
                "On Error Resume Next",
                "Debug.Print Absolute(-5)",
                "Debug.Print Err.Number",
                "On Error GoTo 0",
                "Debug.Print ProcessId",
                "End Sub",
            ]) + "\r\n";

        var output = await Run(imports, program: program);

        var values = ProcessIds(output);
        Assert.HasCount(2, values, string.Join("; ", output));
        Assert.AreEqual(70, values[0], "the refused call, which never ran");
        Assert.AreNotEqual(Environment.ProcessId, values[1], string.Join("; ", output));
        var said = output.Where(line => !int.TryParse(line, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)).ToArray();
        Assert.HasCount(1, said, string.Join("; ", output));
        StringAssert.Contains(said[0], "Absolute");
        StringAssert.Contains(said[0], CLibrary);
    }

    // a function whose trust the settings withdraw is not trusted: a session that declares one calls every library in the external host, though it never
    // calls that function, and is told once.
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

    // a ByRef parameter given a place in a record that is passed in a copy is that place in the copy, and a plain variable is itself: a record with an array
    // holds the array elsewhere, and a fixed-length String is half as long in the copy as in memory.
    [TestMethod]
    [DataRow("    Hand R.A(1), R.A(0), 8", "112 00abc 0 00", DisplayName = "two elements of an array field")]
    [DataRow("    Hand B(0).A(2), R.A(0), 8", "120 00abc 0 12", DisplayName = "an element of an array field of an element")]
    [DataRow("    With R\r\n        Hand .A(2), R.A(0), 4\r\n    End With", "121 00abc 0 00", DisplayName = "two elements of an array field, one through With")]
    [DataRow("    Hand S(0).N, S(1).N, 4", "120 50abc 0 00", DisplayName = "a field after a fixed-length String")]
    [DataRow("    Hand N, M, 4", "120 00abc 4 00", DisplayName = "a variable")]
    public async Task APlaceHandedOnByRef_IsWrittenByATrustedFunction(string call, string expected)
    {
        var output = await Run(new() { TrustedLibraries = [CLibrary] }, program: string.Join("\r\n",
        [
            "Private Type Box", "    A(0 To 2) As Long", "End Type",
            "Private Type Named", "    T As String * 3", "    N As Long", "    M As Long", "End Type",
            $"Private Declare PtrSafe Function Move Lib \"{CLibrary}\" Alias \"memmove\" "
                + "(ByRef target As Any, ByRef source As Any, ByVal size As LongPtr) As LongPtr",
            "Private Sub Hand(ByRef target As Long, ByRef source As Long, ByVal size As Long)",
            "    Move target, source, size",
            "End Sub",
            "Public Sub Main()",
            "    Dim R As Box, B(0 To 1) As Box, S(0 To 1) As Named, N As Long, M As Long",
            "    R.A(0) = 1",
            "    R.A(1) = 2",
            "    S(0).T = \"abc\"",
            "    S(1).N = 5",
            "    S(1).M = 9",
            "    M = 4",
            call,
            "    Debug.Print R.A(0) & R.A(1) & R.A(2) & \" \" & S(0).N & S(0).M & S(0).T & \" \" & N & \" \" & B(0).A(2) & B(1).A(0)",
            "End Sub",
        ]) + "\r\n");

        CollectionAssert.AreEqual(new[] { expected }, output);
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
