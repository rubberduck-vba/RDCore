using NSubstitute;
using RDCore.External.Native;
using RDCore.External.Protocol;
using RDCore.Runtime.Compiled;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.External.Native;
using RDCore.Runtime.Execution.Memory;
using RDCore.Runtime.LanguageCore.Instructions;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Model;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Server.Configuration;
using RDCore.Tests.Runtime.Libraries;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// In address mode, a compiled procedure and native code see the same variable: native code reads what the program last assigned, and the program reads
/// what native code wrote. The rows vary where the variable is held, where its address is taken, and whether compiled code, the interpreter or a callee
/// makes the native call. Each program runs with both engines, and native code is the C library's <c>memcpy</c>, called in this process.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.2.3.5 External Procedure Declaration")]
public sealed class AddressModeCompiledTests
{
    private static string CLibrary => OperatingSystem.IsWindows() ? "ucrtbase" : OperatingSystem.IsMacOS() ? "libc.dylib" : "libc.so.6";

    // Peek and Poke take the address by value, which compiled code passes itself; Copy is given it with ByVal, which leaves the call to the interpreter.
    private static readonly string[] Declares =
    [
        $"Private Declare PtrSafe Sub Peek Lib \"{CLibrary}\" Alias \"memcpy\" (ByRef Dest As Any, ByVal Source As LongPtr, ByVal N As LongPtr)",
        $"Private Declare PtrSafe Sub Poke Lib \"{CLibrary}\" Alias \"memcpy\" (ByVal Dest As LongPtr, ByRef Source As Any, ByVal N As LongPtr)",
        $"Private Declare PtrSafe Sub Copy Lib \"{CLibrary}\" Alias \"memcpy\" (ByRef Dest As Any, ByRef Source As Any, ByVal N As LongPtr)",
    ];

    internal static string Program(IEnumerable<string> lines)
        => "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\n" + string.Join("\r\n", Declares.Concat(lines)) + "\r\n";

    // what a session does with the program: runs a function and gives the String it returns, says what compiling it made, enters address mode,
    // says where a variable of the module is, and gives its memory.
    internal sealed record class Ran(
        Func<string, string> Call, Func<string, CompilationResult?> Compiled, Action EnterAddressMode,
        Func<string, MemoryAddress> AddressOf, SessionStorage Storage);

    internal static async Task RunAsync(string program, VBExecutionEngine engine, Action<Ran> run)
    {
        CompiledExecutionTests.RequirePayloads();
        var host = new NativeCallService(UnsupportedNativePlatform.Instance);
        var imports = new SdkLibraryImportsRuleOptions { TrustedLibraries = [CLibrary] };
        using var running = CompiledExecution.Running(engine);
        await InspectAsync([], program, (provider, _, _) =>
        {
            var session = provider.Session;
            var pipeline = RuntimeExecutionPipeline.Create(session, provider.Image, Substitute.For<IErrorDetailsRecorder>(),
                outside: RDCore.External.ExternalWorld.None with { InProcessLibraries = host });

            // the trusted library is called in this process, as the decision is for a program that gives no address: made here for no procedure at all.
            Assert.IsNull(SessionTrustedLibraries.Of(session).Decide(session, new Dictionary<SemanticId, InstructionList>()));
            run(new Ran(
                name =>
                {
                    var outcome = pipeline.RunProgram(Entry(provider, name), session.Symbols.Resolver, []);
                    Assert.IsTrue(outcome.IsSuccess, $"{name} ({engine}): {outcome.ErrorInfo?.Description} {outcome.ErrorInfo?.Verbose}");
                    return ((VBRuntimeValue<string>)outcome.Result!.RuntimeValue).Value;
                },
                name => CompiledExecutionTests.ByName(provider).GetValueOrDefault(name),
                ((SessionSymbols)session.Symbols).EnterAddressMode,
                name =>
                {
                    Assert.IsTrue(session.Symbols.TryResolveValue("Program", GlobalSymbols.UnresolvedSymbol, out var module));
                    Assert.IsTrue(session.Symbols.TryResolveValue(name, module!, out var variable));
                    Assert.IsTrue(session.Symbols.Resolver.TryGetAddress(variable!, out var address), name);
                    return address;
                },
                (SessionStorage)session.Storage));
            return Task.CompletedTask;
        }, engine: engine, environment: profile => profile with
        {
            Is64Bit = Environment.Is64BitProcess,
            Policy = new SdkExecutionPolicyOptions { LibraryImports = imports }.ToPolicy(),
        }, libraries: new WorkspaceLibraries([], new InMemoryLibrarySource(), InProcessLibraries: host));
    }

    private static VBTypeMemberSymbol Entry(EnvironmentSessionProvider provider, string name)
    {
        Assert.IsTrue(provider.Session.Symbols.TryResolveValue("Program", GlobalSymbols.UnresolvedSymbol, out var module));
        Assert.IsTrue(provider.Session.Symbols.TryResolveValue(name, module!, out var entry));
        return (VBTypeMemberSymbol)entry!;
    }

    // each function called in address mode, with both engines: what it returns, and whether the procedures named are compiled.
    internal static async Task CheckAsync(string program, IReadOnlyList<(string Function, string Expected)> functions, IReadOnlyList<string> compiled,
        IReadOnlyList<string>? interpreted = null)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            await RunAsync(program, engine, ran =>
            {
                ran.EnterAddressMode();
                var observed = functions.Select(function => $"{function.Function}: {ran.Call(function.Function)}").ToArray();
                Assert.AreEqual(string.Join("\n", functions.Select(function => $"{function.Function}: {function.Expected}")), string.Join("\n", observed), $"{engine}");
                if (engine is not VBExecutionEngine.Compiled)
                {
                    return;
                }

                foreach (var name in compiled)
                {
                    var result = ran.Compiled(name);
                    Assert.IsNotNull(result?.Body, $"{name}: {string.Join("; ", result?.Reasons.Select(reason => $"{reason.Kind} {reason.Detail}") ?? [])}");
                }

                foreach (var name in interpreted ?? [])
                {
                    CollectionAssert.AreEqual(new[] { IneligibilityKind.ResultGivenToCall }, ran.Compiled(name)!.Reasons.Select(reason => reason.Kind).ToArray(), name);
                }
            });
        }
    }

    // each scalar type: its width, the value it starts with, the one the program assigns, the one native code writes, and what CStr(CDbl()) says of the last two.
    private static readonly (string Type, int Width, string First, string Assigned, string Written, string Expected)[] Scalars =
    [
        ("Byte", 1, "1", "200", "9", "200|9"),
        ("Integer", 2, "1", "-1234", "300", "-1234|300"),
        ("Long", 4, "1", "123456", "-7", "123456|-7"),
        ("LongLong", 8, "1", "1099511627776^", "5", "1099511627776|5"),
        ("Boolean", 2, "False", "True", "False", "-1|0"),
        ("Single", 4, "1", "1.5", "2.25", "1.5|2.25"),
        ("Double", 8, "1", "2.5", "-0.125", "2.5|-0.125"),
        ("Currency", 8, "1", "3.5@", "1.2345@", "3.5|1.2345"),
        ("Date", 8, "1", "4.5", "2.25", "4.5|2.25"),
    ];

    // native code reads the value assigned after the address was taken, and writes one the program reads, once and then in a loop, which counts what it
    // finds stale. {x} is the variable.
    private static string[] Exchange((string Type, int Width, string First, string Assigned, string Written, string Expected) scalar, string x) =>
    [
        $"    Dim y As {scalar.Type}, z As {scalar.Type}, seen As {scalar.Type}, p As LongPtr, i As Long, stale As Long",
        $"    {x} = {scalar.First}",
        $"    p = VarPtr({x})",
        $"    {x} = {scalar.Assigned}",
        $"    Peek y, p, {scalar.Width}",
        $"    z = {scalar.Written}",
        $"    Poke p, z, {scalar.Width}",
        $"    seen = {x}",
        "    For i = 1 To 3",
        $"        {x} = {scalar.Assigned}",
        $"        Peek y, p, {scalar.Width}",
        $"        If y <> {x} Then stale = stale + 1",
        $"        Poke p, z, {scalar.Width}",
        $"        If {x} <> z Then stale = stale + 1",
        "    Next",
        "    Told = CStr(CDbl(y)) & \"|\" & CStr(CDbl(seen)) & \"|\" & CStr(stale)",
    ];

    [TestMethod]
    [DataRow("local")]
    [DataRow("ByVal")]
    [DataRow("ByRef")]
    [DataRow("module")]
    [DataRow("Static")]
    [DataRow("field")]
    [DataRow("element")]
    public async Task AScalarOfEachType_IsTheOneNativeCodeReadsAndWrites(string held)
    {
        var lines = new List<string> { "Private Told As String" };
        lines.AddRange(Scalars.SelectMany(scalar => new[] { $"Private Type R{scalar.Type}", "    Pad As Byte", $"    X As {scalar.Type}", "End Type" }));
        lines.AddRange(Scalars.Select(scalar => $"Private m{scalar.Type} As {scalar.Type}"));
        foreach (var scalar in Scalars)
        {
            var type = scalar.Type;
            var (parameter, declared, variable) = held switch
            {
                "local" => ("", $"    Dim x As {type}", "x"),
                "ByVal" => ($"ByVal x As {type}", "", "x"),
                "ByRef" => ($"ByRef x As {type}", "", "x"),
                "module" => ("", "", $"m{type}"),
                "Static" => ("", $"    Static x As {type}", "x"),
                "field" => ("", $"    Dim r As R{type}", "r.X"),
                _ => ("", $"    Dim a(0 To 3) As {type}", "a(2)"),
            };
            lines.AddRange([$"Private Sub Do{type}({parameter})", declared, .. Exchange(scalar, variable), "End Sub"]);
            lines.AddRange(
            [
                $"Public Function Run{type}() As String", $"    Dim v As {type}", $"    Do{type}{(parameter.Length > 0 ? " v" : "")}",
                $"    Run{type} = Told{(held == "ByRef" ? $" & \"|\" & CStr(v = {scalar.Written})" : "")}", "End Function",
            ]);
        }

        await CheckAsync(Program(lines),
            [.. Scalars.Select(scalar => ($"Run{scalar.Type}", $"{scalar.Expected}|0{(held == "ByRef" ? "|True" : "")}"))],
            [.. Scalars.Select(scalar => $"Do{scalar.Type}")]);
    }

    // native code reads each count and moves the counter on, which the next Next counts from: the passes are
    // of 1, 5 and 9, and the loop ends at 13. CLng, since a LongLong is not let-coerced to a Long (MS-VBAL 5.5.1.1).
    [TestMethod]
    public async Task AForCounter_IsTheOneNativeCodeReadsAndWrites()
    {
        var counting = Scalars.Where(scalar => scalar.Type is not ("Boolean" or "Date")).ToArray();
        await CheckAsync(Program(counting.SelectMany(scalar => new[]
        {
            $"Public Function Run{scalar.Type}() As String",
            $"    Dim x As {scalar.Type}, y As {scalar.Type}, p As LongPtr, read As Long, passes As Long",
            "    p = VarPtr(x)",
            "    For x = 1 To 10",
            $"        Peek y, p, {scalar.Width}",
            "        read = read * 10 + CLng(y)",
            "        passes = passes + 1",
            "        y = y + 3",
            $"        Poke p, y, {scalar.Width}",
            "    Next",
            $"    Run{scalar.Type} = CStr(read) & \"|\" & CStr(passes) & \"|\" & CStr(CDbl(x))",
            "End Function",
        })), [.. counting.Select(scalar => ($"Run{scalar.Type}", "159|3|13"))], [.. counting.Select(scalar => $"Run{scalar.Type}")]);
    }

    // where the address of a Long is taken - in the procedure, in a callee compiled code calls, in one the interpreter calls - and who makes the native
    // calls: compiled code, the interpreter, or a callee, with the address kept in a module variable.
    [TestMethod]
    [DataRow("x", "    Dim x As Long")]
    [DataRow("m", "")]
    [DataRow("x", "    Static x As Long")]
    [DataRow("r.X", "    Dim r As Rec")]
    [DataRow("a(2)", "    Dim a(0 To 3) As Long")]
    public async Task AnAddressTakenAnywhere_IsUsedByAnyCaller(string x, string declared)
    {
        var places = new[] { ("Here", $"gp = VarPtr({x})"), ("Callee", $"Keep {x}"), ("Stepped", $"c.Add Kept({x})") };
        var callers = new[]
        {
            ("Compiled", "Peek y, gp, 4", "Poke gp, z, 4"),
            ("Interpreted", "Copy y, ByVal gp, 4", "Copy ByVal gp, z, 4"),
            ("InCallee", "y = PeekKept()", "PokeKept z"),
        };
        var cases = (from place in places from caller in callers select (Name: place.Item1 + caller.Item1, Take: place.Item2, Read: caller.Item2, Write: caller.Item3)).ToArray();
        await CheckAsync(Program(
        [
            "Private Type Rec", "    Pad As Byte", "    X As Long", "End Type",
            "Private gp As LongPtr", "Private m As Long",
            "Private Sub Keep(ByRef v As Long)", "    gp = VarPtr(v)", "End Sub",
            "Private Function Kept(ByRef v As Long) As Long", "    gp = VarPtr(v)", "    Kept = 1", "End Function",
            "Private Function PeekKept() As Long", "    Dim y As Long", "    Peek y, gp, 4", "    PeekKept = y", "End Function",
            "Private Sub PokeKept(ByVal z As Long)", "    Poke gp, z, 4", "End Sub",
            .. cases.SelectMany(one => new[]
            {
                $"Public Function {one.Name}() As String", declared,
                "    Dim c As Collection, i As Long, y As Long, z As Long, read As Long, written As Long",
                "    Set c = New Collection",
                $"    {one.Take}",
                "    For i = 1 To 3",
                $"        {x} = i * 10",
                $"        {one.Read}",
                "        read = read * 100 + y",
                "        z = i",
                $"        {one.Write}",
                $"        written = written * 10 + {x}",
                "    Next",
                $"    {one.Name} = CStr(read) & \"|\" & CStr(written)",
                "End Function",
            }),
        ]), [.. cases.Select(one => (one.Name, "102030|123"))], [.. cases.Select(one => one.Name), "PeekKept", "PokeKept"]);
    }

    // a String's variable holds the address of its characters: what was appended, or replaced by a Mid statement, is there whenever native code runs,
    // and what native code writes into the characters is what the program reads.
    [TestMethod]
    public async Task AString_IsTheOneNativeCodeReadsAndWrites()
        => await CheckAsync(Program(
        [
            "Private gp As LongPtr",
            "Private Sub Keep(ByRef v As String)", "    gp = VarPtr(v)", "End Sub",
            "Private Function CharAt(ByVal variable As LongPtr, ByVal index As Long) As Long",
            "    Dim q As LongPtr, c As Integer", "    Peek q, variable, 8", "    Peek c, q + 2 * index, 2", "    CharAt = c", "End Function",
            "Public Function Appended() As String",
            "    Dim s As String, p As LongPtr", "    s = \"ab\"", "    p = VarPtr(s)", "    s = s & \"c\"", "    s = s & \"d\"", "    Appended = CStr(CharAt(p, 3)) & s",
            "End Function",
            "Public Function KeptThenAppended() As String",
            "    Dim s As String", "    s = \"ab\"", "    Keep s", "    s = s & \"c\"", "    s = s & \"d\"", "    KeptThenAppended = CStr(CharAt(gp, 3)) & s",
            "End Function",
            "Public Function Replaced() As String",
            "    Dim s As String, n As Long", "    s = \"abcd\"", "    Keep s", "    Mid$(s, 2, 1) = \"Z\"", "    n = CharAt(gp, 1)", "    Mid$(s, 3, 1) = \"Y\"",
            "    Replaced = CStr(n) & CStr(CharAt(gp, 2)) & s",
            "End Function",
            "Public Function Written() As String",
            "    Dim s As String, q As LongPtr, c As Integer, i As Long", "    s = \"abcd\"", "    c = 88",
            "    For i = 1 To 3", "        q = StrPtr(s)", "        Poke q + 2 * i, c, 2", "        s = s & \"!\"", "    Next", "    Written = s",
            "End Function",
        ]),
        [("Appended", "100abcd"), ("KeptThenAppended", "100abcd"), ("Replaced", "9089aZYd"), ("Written", "aXXX!!!")],
        ["Appended", "KeptThenAppended", "Replaced", "Written", "CharAt"]);

    // the result variable of a function whose address it gives is in no cell compiled code holds: the interpreter runs the function.
    [TestMethod]
    public async Task AFunctionThatGivesTheAddressOfItsResult_IsInterpreted()
        => await CheckAsync(Program(
        [
            "Private Function Whole() As Long",
            "    Dim p As LongPtr, y As Long", "    p = VarPtr(Whole)", "    Whole = 5", "    Peek y, p, 4", "    y = y * 10", "    Poke p, y, 4", "    Whole = Whole + 1",
            "End Function",
            "Private Function Text() As String",
            "    Dim q As LongPtr, c As Integer", "    Text = \"abc\"", "    q = StrPtr(Text)", "    c = 88", "    Poke q, c, 2", "    Text = Text & \"d\"",
            "End Function",
            "Public Function Run() As String", "    Dim n As Long, s As String", "    n = Whole()", "    s = Text()", "    Run = CStr(n) & s", "End Function",
        ]), [("Run", "51Xbcd")], ["Run"], ["Whole", "Text"]);

    // a body compiled for a session outside address mode holds its variables where no address reaches them: the session compiles it again in address mode.
    [TestMethod]
    public async Task AProcedureCompiledOutsideAddressMode_IsCompiledAgainInIt()
        => await RunAsync(Program(
        [
            "Private m As Long",
            "Public Function Run() As String",
            "    Dim x As Long, y As Long, p As LongPtr, inRead As Long",
            "    x = 1", "    m = m + 1", "    p = VarPtr(x)", "    x = 5",
            "    If m = 2 Then Peek y, p, 4",
            "    inRead = y", "    Run = CStr(m) & \"|\" & CStr(inRead)",
            "End Function",
        ]), VBExecutionEngine.Compiled, ran =>
        {
            Assert.AreEqual("1|0", ran.Call("Run"));
            var outside = ran.Compiled("Run");
            Assert.IsNotNull(outside?.Body);

            ran.EnterAddressMode();

            Assert.AreEqual("2|5", ran.Call("Run"));
            Assert.AreNotSame(outside.Body, ran.Compiled("Run")?.Body);
        });

    // an element of an array is given where it is: what the function writes through an address of another element, taken before, is there after the call.
    [TestMethod]
    public async Task AnElementGivenByReference_IsWhereVarPtrSaysItIs()
        => await CheckAsync(Program(
        [
            "Public Function Run() As String",
            "    Dim a(0 To 4) As Long, p As LongPtr",
            "    a(4) = 4", "    p = VarPtr(a(0))", "    Poke p, a(4), 4", "    Peek a(3), p, 4",
            "    Run = CStr(a(0)) & \"|\" & CStr(a(3))",
            "End Function",
        ]), [("Run", "4|4")], ["Run"]);

    // outside address mode, a call of a Declare compiled code makes brings nothing up to date: twice as many calls allocate no more, given variables or
    // elements of an array.
    [TestMethod]
    [DataRow("        Copy y, i, 4")]
    [DataRow("        a(1) = i\r\n        Copy a(3), a(1), 4\r\n        y = a(3)")]
    public async Task ANativeCallOutsideAddressMode_AllocatesNothing(string copy)
        => await RunAsync(Program(
        [
            "Private Function Calls(ByVal n As Long) As Long",
            "    Dim i As Long, y As Long, z As Long, a(0 To 3) As Long", "    For i = 1 To n", copy, "        z = z + y", "    Next", "    Calls = z",
            "End Function",
            "Public Function Few() As String", "    Few = CStr(Calls(2000))", "End Function",
            "Public Function Many() As String", "    Many = CStr(Calls(4000))", "End Function",
        ]), VBExecutionEngine.Compiled, ran =>
        {
            Assert.AreEqual("8002000", ran.Call("Many"));
            Assert.AreEqual("2001000", ran.Call("Few"));
            if (CompiledExecution.HandsOverAtRandom)
            {
                Assert.Inconclusive("an activation handed to the interpreter at random allocates what the interpreter does");
            }

            Assert.AreEqual(6000L, ran.Compiled("Calls")!.Body!.NativeCallsMade);

            // what every call allocates is in the least of the measurements, and what is allocated once now and then, whatever the calls, is not. What the calls
            // fill, and is made larger now and then, is in the total: these are 30,000 calls, and all of it is less than a byte for each.
            const int Rounds = 5;
            var (few, many, total) = (long.MaxValue, long.MaxValue, 0L);
            for (var round = 0; round < Rounds; round++)
            {
                var (fewer, more) = (Allocated("Few"), Allocated("Many"));
                (few, many, total) = (Math.Min(few, fewer), Math.Min(many, more), total + fewer + more);
            }

            Assert.AreEqual(few, many);
            Assert.IsLessThan(Rounds * (2000 + 4000), total - Rounds * (few + many));

            long Allocated(string name)
            {
                var before = GC.GetAllocatedBytesForCurrentThread();
                _ = ran.Call(name);
                return GC.GetAllocatedBytesForCurrentThread() - before;
            }
        });
}
