using System.Globalization;
using RDCore.External.Automation;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Server.Configuration;
using RDCore.Tests.Cli;
using RDCore.Tests.Runtime.Libraries;

namespace RDCore.Tests.Runtime.Execution;

/// <summary>
/// A rule of the execution policy for one class decides every object of it that a program asks for by name: by any name the class is registered under, or by
/// a moniker (RD-VBAL §2.6.3). A file's path names no class, and is not decided by one.
/// </summary>
/// <remarks>
/// The automation server is a stand-in, which reads a name as Windows does: up to a null character, without the backslashes it ends with, in any case.
/// </remarks>
[TestClass]
public sealed class RequestedClassNameTests
{
    private const string Shelf = "{11111111-1111-1111-1111-111111111111}";
    private const string OtherShelf = "{22222222-2222-2222-2222-222222222222}";
    private const string Table = "{33333333-3333-3333-3333-333333333333}";
    private const string Unnamed = "{55555555-5555-5555-5555-555555555555}";

    private sealed class NamedClasses(bool fails = false) : IAutomationServer
    {
        private static readonly Dictionary<string, string> Classes = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Lab.Shelf"] = Shelf,
            ["Lab.Shelf.1"] = Shelf,
            ["Lab.Table"] = Table,
            ["labpath"] = "{44444444-4444-4444-4444-444444444444}",
            // the names Windows registers for its own monikers.
            ["new"] = "{66666666-6666-6666-6666-666666666666}",
            ["clsid"] = "{77777777-7777-7777-7777-777777777777}",
            ["file"] = "{88888888-8888-8888-8888-888888888888}",
        };

        public List<string> Asked { get; } = [];

        public List<string> Made { get; } = [];

        public bool IsAvailable => true;

        public IReadOnlyList<string>? RegisteredNamesOf(string name)
        {
            Asked.Add(name);
            if (fails)
            {
                throw new AutomationException(unchecked((int)0x80080005), "The external host cannot be started.");
            }

            var classId = Guid.TryParseExact(name, "B", out _) ? name : Classes.GetValueOrDefault(name.Split('\0')[0].TrimEnd('\\'));
            return classId switch
            {
                null => null,
                OtherShelf => ["Lab.Shelf.1", "Lab.Shelf"],
                _ => [.. Classes.Where(known => known.Value == classId).Select(known => known.Key)],
            };
        }

        public object CreateObject(string progId) => MadeFor(progId);

        public object GetObject(ExternalObjectRequest request) => MadeFor(request.PathName ?? request.ProgId!);

        private object MadeFor(string asked)
        {
            Made.Add(asked);
            return new object();
        }

        public object? Invoke(object target, string member, AutomationInvocation invocation, object?[] arguments, bool[] byReference, CultureInfo culture) => null;

        public string? ClassNameOf(object target) => null;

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

        public void Release(object handle)
        {
        }
    }

    private static ExecutionPolicy Blocking(string key) => Ruled(key, new SdkExecutionChildRuleOptions { Mode = ExecutionPolicyMode.Block });

    // a policy that allows Automation, with a rule for one class.
    private static ExecutionPolicy Ruled(string key, SdkExecutionChildRuleOptions rule)
    {
        var options = new SdkExecutionPolicyOptions();
        options.Automation.Rules[key] = rule;
        var policy = options.ToPolicy(out var issues);
        Assert.IsEmpty(issues, string.Join("; ", issues));
        return policy;
    }

    // Err.Number after each `Set o = <expression>`, in order.
    private static async Task<string[]> ErrorsAsync(
        ExecutionPolicy policy, IAutomationServer server, string[] expressions, VBExecutionEngine engine = VBExecutionEngine.Interpreter)
    {
        if (engine is VBExecutionEngine.Compiled)
        {
            CompiledExecutionTests.RequirePayloads();
        }

        string[] printed = [];
        var kit = new LibraryDescription { Name = "Kit", Classes = [new ClassDescription { Name = "Rack", ProgId = "Lab.Shelf", IsCreatable = true }] };
        await ModuleWorkspace.InspectAsync([], string.Join("\r\n",
        [
            "Attribute VB_Name = \"Program\"",
            "Option Explicit",
            "Public Sub Main()",
            "    Dim o As Object",
            "    On Error Resume Next",
            .. expressions.Select(expression => $"    Set o = {expression}: Debug.Print Err.Number: Err.Clear"),
            "End Sub",
            "",
        ]), (_, run, _) =>
        {
            printed = [.. run.Output.Select(line => line.Trim())];
            return Task.CompletedTask;
        }, libraries: new ModuleWorkspace.WorkspaceLibraries(["Kit"], new InMemoryLibrarySource(kit), server),
            engine: engine, environment: profile => profile with { Policy = policy });
        return printed;
    }

    private static string[] Each(string[] expressions, string error) => [.. expressions.Select(expression => $"{expression} => {error}")];

    private static async Task AssertEachAsync(string error, ExecutionPolicy policy, IAutomationServer server, string[] expressions,
        VBExecutionEngine engine = VBExecutionEngine.Interpreter)
    {
        var errors = await ErrorsAsync(policy, server, expressions, engine);
        CollectionAssert.AreEqual(Each(expressions, error), expressions.Zip(errors, (expression, got) => $"{expression} => {got}").ToArray());
    }

    // the class a rule names is refused, whatever names it, and no object is asked for.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AClassARuleNames_IsRefused_ByEveryNameAndMonikerOfIt(VBExecutionEngine engine)
    {
        var server = new NamedClasses();

        await AssertEachAsync("70", Blocking("Lab.Shelf"), server,
        [
            "CreateObject(\"Lab.Shelf.1\")",
            "CreateObject(\"Lab.Shelf\\\")",
            "GetObject(, \"Lab.Shelf\\\")",
            "GetObject(\"a.shelf\", \"Lab.Shelf\\\")",
            "GetObject(\"new:Lab.Shelf\")",
            "GetObject(\"NEW:lab.shelf.1\")",
            "GetObject(\" new: Lab.Shelf \")",
            "GetObject(\"new\\:Lab.Shelf\")",
            "GetObject(\"new:Lab.Shelf\" & Chr$(0) & \"x\")",
            $"GetObject(\"new:{Shelf}\")",
            $"GetObject(\"new:{OtherShelf}\")",
            $"GetObject(\"clsid:{Shelf}\")",
            $"GetObject(\"CLSID:{Shelf.Trim('{', '}')}:\")",
        ], engine);

        Assert.IsEmpty(server.Made);
    }

    // a rule can name the version, and the program the class without it.
    [TestMethod]
    public async Task AClassARuleNamesByItsVersion_IsRefused_ByItsNameWithoutIt()
    {
        var server = new NamedClasses();

        await AssertEachAsync("70", Blocking("Lab.Shelf.1"), server,
        [
            "CreateObject(\"Lab.Shelf\")", "GetObject(, \"Lab.Shelf\")", "GetObject(\"a.shelf\", \"Lab.Shelf\")", "New Kit.Rack", "GetObject(\"new:Lab.Shelf\")",
        ]);

        Assert.IsEmpty(server.Made);
    }

    // a moniker whose class can't be told could be one of the class a rule names: refused where there is such a rule, and only there.
    [TestMethod]
    public async Task AMonikerOfNoKnownClass_IsRefused_OnlyWhereAClassHasAStricterRule()
    {
        string[] monikers =
        [
            "GetObject(\"new:Lab.Nothing\")", "GetObject(\"new:\")", "GetObject(\"clsid:Lab.Table\")", "GetObject(\"nothing:x\")",
            $"GetObject(\"Elevation:Highest!new:{Table}\")", "GetObject(\"labpath:x!NEW:Lab.Table\")", $"GetObject(\"labpath:x!clsid:{Table}\")",
            $"GetObject(\"clsid:{Table}:!new:Lab.Table\")", "GetObject(\"@new!Lab.Table\")",
            "GetObject(\"@new/Lab.Table\")", "GetObject(\"labpath:x!new\\:Lab.Table\")", $"GetObject(\"labpath:x!clsid\\ :{Table}\")",
        ];
        var server = new NamedClasses();

        await AssertEachAsync("70", Blocking("Lab.Shelf"), server, monikers);
        Assert.IsEmpty(server.Made);

        await AssertEachAsync("0", Ruled("Lab.Shelf", new SdkExecutionChildRuleOptions { Audit = ExecutionAuditLevel.Refused }), server, monikers);
        Assert.HasCount(monikers.Length, server.Made);
    }

    // a rule that halts stops the program at such a moniker, and nothing after it runs.
    [TestMethod]
    public async Task AMonikerOfNoKnownClass_StopsTheProgram_WhereTheStricterRuleHalts()
    {
        var server = new NamedClasses();

        var printed = await ErrorsAsync(Ruled("Lab.Shelf", new SdkExecutionChildRuleOptions { Mode = ExecutionPolicyMode.Halt }), server,
            ["CreateObject(\"Lab.Table\")", "GetObject(\"nothing:x\")", "CreateObject(\"Lab.Table\")"]);

        CollectionAssert.AreEqual(new[] { "0" }, printed);
        CollectionAssert.AreEqual(new[] { "Lab.Table" }, server.Made);
    }

    // the prefix of a moniker is the class that reads the rest of it.
    [TestMethod]
    public async Task AMonikersPrefix_IsRefused_WhereARuleNamesIt()
        => await AssertEachAsync("70", Blocking("labpath"), new NamedClasses(),
            ["GetObject(\"labpath:\")", "GetObject(\"LabPath:{a=b}!\\\\.\\root:c\")", "GetObject(\"@labpath!x\")", "GetObject(\"@labpath/x\")"]);

    // no other class is refused, one that no name is registered for included.
    [TestMethod]
    public async Task AnotherClass_IsNotRefused_HoweverItIsNamed()
        => await AssertEachAsync("0", Blocking("Lab.Shelf"), new NamedClasses(),
        [
            "CreateObject(\"Lab.Table\")", "GetObject(, \"Lab.Table\")", "GetObject(\"new:Lab.Table\")", $"GetObject(\"new:{Table}\")",
            $"GetObject(\"new:{Unnamed}\")", $"GetObject(\"clsid:{Unnamed}\")", "GetObject(\"labpath:\")", "GetObject(\"labpath:{a=b}!\\\\.\\root:c\")",
            "GetObject(\"@labpath!x\")", "GetObject(\"@data.xlsx\")",
            "GetObject(\"labpath:x\" & Chr$(0) & \"new:\")",
        ]);

    // a path is a file's under a rule for a class as with none: it reaches the server as it is written, and no class is looked up for it.
    [TestMethod]
    public async Task AFilesPath_ReachesTheServerAsItIsWritten()
    {
        string[] paths =
        [
            @"C:\Data\Book.xlsx", @"c:Book.xlsx", @" C:\Data 2026\My book.xlsx", @"C:\Data\Book.xlsx!Sheet1!A1:B2", @"\\server\share\Book.xlsx",
            @"\\?\C:\Data\Book.xlsx", "Book.xlsx", @"..\new\Book.xlsx", "Book.xlsx!Sheet1!A1:B2", "/data/book.xlsx", "file:///C:/Data/Book.xlsx",
            "FILE://server/Book.xlsx", "http://example.test/Book.xlsx", "https://example.test/new:Book.xlsx",
        ];
        var server = new NamedClasses();

        await AssertEachAsync("0", Blocking("Lab.Shelf"), server, [.. paths.Select(path => $"GetObject(\"{path}\")")]);

        CollectionAssert.AreEqual(paths, server.Made);
        Assert.IsEmpty(server.Asked);
    }

    // a name is looked up only where a rule for a class could refuse what the name and the category's rule do not.
    [TestMethod]
    public async Task AName_IsNotLookedUp_WhereNoRuleCouldDecideByIt()
    {
        var server = new NamedClasses();
        string[] asked = ["CreateObject(\"Lab.Shelf\")", "GetObject(\"new:Lab.Shelf\")"];

        await AssertEachAsync("0", ExecutionPolicy.Default, server, asked);
        await AssertEachAsync("0", Ruled("Lab.Shelf", new SdkExecutionChildRuleOptions { Audit = ExecutionAuditLevel.Refused }), server, asked);
        await AssertEachAsync("70", Blocking("Lab.Shelf"), server, asked[..1]);

        Assert.IsEmpty(server.Asked);
    }

    // a lookup that fails is the failure of the call it is made for: no object is made without it.
    [TestMethod]
    public async Task ALookupThatFails_FailsTheCall()
    {
        var server = new NamedClasses(fails: true);

        await AssertEachAsync("429", Blocking("Lab.Shelf"), server, ["CreateObject(\"Lab.Table\")", "GetObject(\"new:Lab.Table\")"]);

        Assert.IsEmpty(server.Made);
    }
}
