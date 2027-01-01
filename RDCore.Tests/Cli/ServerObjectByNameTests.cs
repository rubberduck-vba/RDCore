using RDCore.External.Automation;
using RDCore.SDK.Runtime.Abstract.Execution;
using System.Globalization;
using System.Runtime.InteropServices;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Server.Configuration;
using RDCore.Tests.Runtime.Libraries;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// An object a server holds, reached through <c>Object</c>, <c>Variant</c> or <c>CallByName</c>, is called by the name of the member with its arguments as they
/// are written, whatever its library says its class declares: the server decides what it takes, as it does in MS-VBA (the called member validates its
/// arguments; the rows are the ones recorded in Excel). The server here is a fake that records what it is given.
/// </summary>
[TestClass]
[TestCategory(TestCategories.Slow)]
public sealed class ServerObjectByNameTests
{
    private static LibraryDescription Library(string name) => new()
    {
        Name = name,
        Classes =
        [
            new ClassDescription
            {
                Name = "Shelf",
                IsExtensible = false,
                ProgId = $"{name}.Shelf",
                IsCreatable = true,
                Members =
                [
                    new MemberDescription { Name = "Self", Kind = MemberKind.PropertyGet, Type = "Shelf" },
                    new MemberDescription { Name = "Label", Kind = MemberKind.PropertyGet, Type = "String" },
                    new MemberDescription { Name = "Label", Kind = MemberKind.PropertyLet, Parameters = [new ParameterDescription { Name = "Value", Type = "String", IsByVal = true }] },
                    new MemberDescription { Name = "Bump", Kind = MemberKind.Method, Parameters = [new ParameterDescription { Name = "K", Type = "Long" }] },
                    new MemberDescription { Name = "Take", Kind = MemberKind.Method, Parameters = [new ParameterDescription { Name = "C", Type = "Crate", IsByVal = true }] },
                    new MemberDescription
                    {
                        Name = "Pair", Kind = MemberKind.Method,
                        Parameters =
                        [
                            new ParameterDescription { Name = "A", Type = "Crate", IsByVal = true, IsOptional = true },
                            new ParameterDescription { Name = "N", Type = "Long", IsByVal = true, IsOptional = true },
                        ],
                    },
                    new MemberDescription { Name = "Far", Kind = MemberKind.Method, Parameters = [new ParameterDescription { Name = "T", Type = "Elsewhere.Thing", IsByVal = true }] },
                    new MemberDescription { Name = "Refuse", Kind = MemberKind.Method, Parameters = [new ParameterDescription { Name = "C", Type = "Crate", IsByVal = true }] },
                    new MemberDescription { Name = "Invalid", Kind = MemberKind.Method, Parameters = [new ParameterDescription { Name = "C", Type = "Crate", IsByVal = true }] },
                    new MemberDescription { Name = "Provider", Kind = MemberKind.Method, Parameters = [new ParameterDescription { Name = "C", Type = "Crate", IsByVal = true }] },
                    new MemberDescription { Name = "Own", Kind = MemberKind.Method },
                    new MemberDescription { Name = "Contents", Kind = MemberKind.PropertyLet, Parameters = [new ParameterDescription { Name = "Value", Type = "Crate", IsByVal = true }] },
                    new MemberDescription { Name = "Holder", Kind = MemberKind.PropertySet, Parameters = [new ParameterDescription { Name = "Value", Type = "Crate", IsByVal = true }] },
                    new MemberDescription
                    {
                        Name = "Range", Kind = MemberKind.PropertyGet, Type = "Cell",
                        Parameters = [new ParameterDescription { Name = "Address", Type = "String", IsByVal = true }],
                    },
                ],
            },
            new ClassDescription { Name = "Crate", ProgId = $"{name}.Crate", Members = [] },
            new ClassDescription
            {
                Name = "Cell",
                Members =
                [
                    new MemberDescription { Name = "Value", Kind = MemberKind.PropertyGet, Type = "Variant", DispId = 0 },
                    new MemberDescription { Name = "Value", Kind = MemberKind.PropertyLet, DispId = 0, Parameters = [new ParameterDescription { Name = "Value", Type = "Variant", IsByVal = true }] },
                ],
            },
        ],
    };

    private static readonly LibraryDescription Lab = Library("Lab");

    private sealed class Shelf(string library)
    {
        public string Library { get; } = library;
    }

    private sealed class Cell(string library)
    {
        public string Library { get; } = library;
    }

    private sealed class Stranger;

    private sealed class FakeServer : IAutomationServer
    {
        // what each call was given: the member, how it was reached, and the arguments as the server sees them.
        public List<string> Calls { get; } = [];

        public bool IsAvailable => true;

        public object CreateObject(string progId) => new Shelf(progId[..progId.IndexOf('.')]);

        // a path says which library's shelf it is the file of, and which a class no library declares.
        public object GetObject(ExternalObjectRequest request) => request.PathName switch
        {
            { } path when path.StartsWith("Stranger", StringComparison.Ordinal) => new Stranger(),
            { } path when path.StartsWith("Lab2", StringComparison.Ordinal) => new Shelf("Lab2"),
            _ => new Shelf("Lab"),
        };

        public object? Invoke(object target, string member, AutomationInvocation invocation, object?[] arguments, bool[] byReference, CultureInfo culture)
        {
            Calls.Add($"{member}/{invocation}({string.Join(",", arguments.Select(Describe))})");
            switch (member.ToUpperInvariant())
            {
                case "BUMP":
                    if (byReference[0])
                    {
                        arguments[0] = Convert.ToInt32(arguments[0], CultureInfo.InvariantCulture) + 1;
                    }

                    return null;
                case "REFUSE":
                    throw new AutomationException(unchecked((int)0x80020005), "Type mismatch.");
                case "INVALID":
                    throw new AutomationException(unchecked((int)0x80070057), "The parameter is incorrect.");
                case "PROVIDER":
                    throw new AutomationException(unchecked((int)0x80020005), "Provider says no.", "Provider");
                case "OWN":
                    throw new AutomationException(unchecked((int)0x800A0D5C), "The shelf is cracked.", "Lab.Shelf");
                case "LABEL":
                    return invocation is AutomationInvocation.Get ? "empty" : null;
                case "SELF":
                    // another object of the same class, which a member of the library declares to return: the session holds it as that class.
                    return new Shelf(((Shelf)target).Library);
                case "RANGE":
                    return new Cell(((Shelf)target).Library);
                default:
                    return null;
            }
        }

        public object? Invoke(
            object target, string member, AutomationInvocation invocation, object?[] arguments, bool[] byReference, IReadOnlyList<string> names, CultureInfo culture)
            => Invoke(target, member, invocation, arguments, byReference, culture);

        // CA1416: reading what a DispatchWrapper holds runs on every platform; only wrapping an object asks COM for its IDispatch.
#pragma warning disable CA1416
        private static string Describe(object? argument) => argument switch
        {
            null => "Empty",
            DBNull => "Null",
            System.Reflection.Missing => "Missing",
            DispatchWrapper { WrappedObject: null } => "Nothing",
            string text => $"String:{text}",
            short or int or long => $"Number:{Convert.ToString(argument, CultureInfo.InvariantCulture)}",
            _ => "Object",
        };
#pragma warning restore CA1416

        public string? ClassNameOf(object target) => target switch
        {
            Shelf shelf => $"{shelf.Library}.Shelf",
            Cell cell => $"{cell.Library}.Cell",
            _ => "Zed.Thing",
        };

        public bool? IsInstanceOf(object target, string library, string className) => string.Equals(ClassNameOf(target), $"{library}.{className}", StringComparison.OrdinalIgnoreCase);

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

    private static readonly (string Name, string Source)[] Widget = [("Widget", ClassModule("Widget", "Public X As Long"))];

    // the two lists whole in the failure message, which CollectionAssert gives the first difference of.
    private static void Same(IEnumerable<string> expected, IEnumerable<string> actual, string? message = null)
        => Assert.AreEqual(string.Join(" ; ", expected), string.Join(" ; ", actual), message);

    private static async Task<(string[] Output, List<string> Calls)> Ran(VBExecutionEngine engine, ExecutionPolicy? policy, params string[] lines)
    {
        if (engine is VBExecutionEngine.Compiled)
        {
            CompiledExecutionTests.RequirePayloads();
        }

        var server = new FakeServer();
        ExecuteResult? ran = null;
        await InspectAsync(Widget, $"Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\n{string.Join("\r\n", lines)}\r\nEnd Sub\r\n", (_, run, _) =>
        {
            ran = run;
            return Task.CompletedTask;
        }, libraries: new WorkspaceLibraries(["Lab", "Lab2"], new InMemoryLibrarySource(Lab, Library("Lab2")), server, true), engine: engine,
            environment: policy is null ? null : profile => profile with { Policy = policy });
        // the call that made o is the setup's.
        return ([.. ran!.Output.Select(line => line.Trim())], [.. server.Calls.Where(call => call != "Self/Get()")]);
    }

    private static Task<(string[] Output, List<string> Calls)> Ran(VBExecutionEngine engine, params string[] lines) => Ran(engine, null, lines);

    private const string Shelves = "Dim t As Lab.Shelf, o As Object, w As Widget, k As Long, p As String";

    // t is a shelf CreateObject made, which the session holds with no class; o is one a member of the library returned, which it holds as a Lab.Shelf, whose
    // members the library describes and which the program reaches through Object.
    private const string MakeShelf = "Set t = CreateObject(\"Lab.Shelf\"): Set o = t.Self: Set w = New Widget";

    // a variable passed to a ByRef parameter is the variable the server writes (MS-VBAL §5.3.1.5), however the call is made: written in source, late-bound or by name.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, "o.Bump k")]
    [DataRow(VBExecutionEngine.Compiled, "o.Bump k")]
    [DataRow(VBExecutionEngine.Interpreter, "CallByName t, \"Bump\", VbMethod, k")]
    [DataRow(VBExecutionEngine.Compiled, "CallByName t, \"Bump\", VbMethod, k")]
    [DataRow(VBExecutionEngine.Interpreter, "CallByName o, \"Bump\", VbMethod, k")]
    [DataRow(VBExecutionEngine.Compiled, "CallByName o, \"Bump\", VbMethod, k")]
    public async Task AVariableGivenToAByRefParameter_IsWrittenByTheServer_InEveryWayTheCallIsMade(VBExecutionEngine engine, string call)
    {
        var (output, _) = await Ran(engine, Shelves, MakeShelf, $"k = 5: {call}: Debug.Print k");

        Same(new[] { "6" }, output);
    }

    // the parameter's class is the server's to check, so the argument reaches it as written: a number, a String, Empty, Null, Nothing, an object of another class
    // (MS-VBA, observed in Excel and MSXML: the server answers).
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AnArgumentOfAnyKind_ReachesTheServerAsItIsWritten_ForAParameterOfAClass(VBExecutionEngine engine)
    {
        var (output, calls) = await Ran(engine, "On Error Resume Next", Shelves, MakeShelf,
            "o.Take 5", "o.Take \"x\"", "o.Take Empty", "o.Take Null", "o.Take Nothing", "o.Take w",
            "CallByName o, \"Take\", VbMethod, 5", "CallByName o, \"Take\", VbMethod, \"x\"", "CallByName o, \"Take\", VbMethod, Empty",
            "CallByName o, \"Take\", VbMethod, Null", "CallByName o, \"Take\", VbMethod, Nothing", "CallByName o, \"Take\", VbMethod, w",
            "Debug.Print Err.Number");

        string[] given = ["Take/Get(Number:5)", "Take/Get(String:x)", "Take/Get(Empty)", "Take/Get(Null)", "Take/Get(Nothing)", "Take/Get(Object)"];
        Same(new[] { "0" }, output);
        Same(given.Concat(given).ToArray(), calls);
    }

    // a value assigned to a property whose parameter is a class reaches the server as it is, by Let or by Set.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AValueAssignedToAPropertyOfAClass_ReachesTheServerAsItIsWritten(VBExecutionEngine engine)
    {
        var (output, calls) = await Ran(engine, "On Error Resume Next", Shelves, MakeShelf,
            "o.Contents = 5", "Set o.Holder = Nothing",
            "CallByName o, \"Contents\", VbLet, 5", "CallByName o, \"Holder\", VbSet, Nothing",
            "Debug.Print Err.Number");

        Same(new[] { "0" }, output);
        Same(new[] { "Contents/Let(Number:5)", "Holder/Set(Nothing)", "Contents/Let(Number:5)", "Holder/Set(Nothing)" }, calls);
    }

    // a skipped Optional argument is Missing to the server, which makes it Nothing for an object parameter, and does not raise 13 (observed in Excel).
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ASkippedOptionalObjectArgument_IsMissingToTheServer_NotATypeMismatch(VBExecutionEngine engine)
    {
        var (output, calls) = await Ran(engine, "On Error Resume Next", Shelves, MakeShelf,
            "o.Pair , 4", "CallByName o, \"Pair\", VbMethod, , 4", "Debug.Print Err.Number");

        Same(new[] { "0" }, output);
        Same(new[] { "Pair/Get(Missing,Number:4)", "Pair/Get(Missing,Number:4)" }, calls);
    }

    // the class is not extensible, so `t.Extra` does not compile on a variable of the class; an Object holds the object, which answers to the names it has, as a
    // worksheet does to the name of a control on it.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AMemberTheClassDoesNotDeclare_ReachesTheServerThroughAnObject_ThoughTheClassIsNotExtensible(VBExecutionEngine engine)
    {
        var (output, calls) = await Ran(engine, "On Error Resume Next", Shelves, MakeShelf,
            "o.Extra 1", "p = o.Extra", "o.Extra = 2", "CallByName o, \"Extra\", VbMethod, 3", "Debug.Print Err.Number");

        Same(new[] { "0" }, output);
        Same(new[] { "Extra/Get(Number:1)", "Extra/Get()", "Extra/Let(Number:2)", "Extra/Get(Number:3)" }, calls);
    }

    // a parameter of a class that resolves nowhere is no more a reason to refuse than one that does: a direct call and CallByName agree.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AParameterOfAClassThatResolvesNowhere_IsGivenAsWritten_ByACallAndByCallByName(VBExecutionEngine engine)
    {
        var (output, calls) = await Ran(engine, "On Error Resume Next", Shelves, MakeShelf,
            "o.Far 5", "CallByName o, \"Far\", VbMethod, 5", "Debug.Print Err.Number");

        Same(new[] { "0" }, output);
        Same(new[] { "Far/Get(Number:5)", "Far/Get(Number:5)" }, calls);
    }

    // a failure the server reports is the error VBA names: DISP_E_TYPEMISMATCH with no error information is 13, E_INVALIDARG 5; one that comes with error information
    // is the server's own error, its number and its source as written, and only its number through CallByName (observed in Excel with MSXML and ADODB).
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AFailureTheServerReports_IsTheErrorVbaNames_AndItsOwnErrorKeepsWhatItSaid(VBExecutionEngine engine)
    {
        var (output, _) = await Ran(engine, "On Error Resume Next", Shelves, MakeShelf,
            "Err.Raise 5: p = Err.Source: Err.Clear",
            "o.Refuse 1: Debug.Print Err.Number & \"|\" & (Err.Source = p): Err.Clear",
            "o.Invalid Nothing: Debug.Print Err.Number & \"|\" & (Err.Source = p): Err.Clear",
            "o.Provider 1: Debug.Print Err.Number & \"|\" & Err.Source & \"|\" & Err.Description: Err.Clear",
            "o.Own: Debug.Print Err.Number & \"|\" & Err.Source & \"|\" & Err.Description: Err.Clear",
            "t.Own: Debug.Print Err.Number & \"|\" & Err.Source & \"|\" & Err.Description: Err.Clear",
            "CallByName o, \"Refuse\", VbMethod, 1: Debug.Print Err.Number & \"|\" & (Err.Source = p): Err.Clear",
            "CallByName o, \"Invalid\", VbMethod, Nothing: Debug.Print Err.Number & \"|\" & (Err.Source = p): Err.Clear",
            "CallByName o, \"Provider\", VbMethod, 1: Debug.Print Err.Number & \"|\" & (Err.Source = p): Err.Clear",
            "CallByName o, \"Own\", VbMethod: Debug.Print Err.Number & \"|\" & (Err.Source = p) & \"|\" & Err.Description: Err.Clear");

        Same(new[]
        {
            "13|True", "5|True", "-2147352571|Provider|Provider says no.", "3420|Lab.Shelf|The shelf is cracked.", "3420|Lab.Shelf|The shelf is cracked.",
            "13|True", "5|True", "13|True", "3420|True|Application-defined or object-defined error",
        }, output);
    }

    // a read or a call of `o.Range("A1") = 7` goes through the member the class declares and the default member of what it returns, as it does early-bound.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AnAssignmentToTheDefaultMemberOfWhatAMemberReturns_GoesThroughThatMember_LateBoundAsEarlyBound(VBExecutionEngine engine)
    {
        var (output, calls) = await Ran(engine, "On Error Resume Next", Shelves, MakeShelf,
            "t.Range(\"A1\") = 7", "o.Range(\"A1\") = 7", "Debug.Print Err.Number");

        Same(new[] { "0" }, output);
        Same(new[] { "Range/Let(String:A1,Number:7)", "Range/Let(String:A1,Number:7)" }, calls);
    }

    private static ExecutionPolicy RuleOn(string key)
    {
        var options = new SdkExecutionPolicyOptions();
        options.Automation.Rules[key] = new SdkExecutionChildRuleOptions { Mode = ExecutionPolicyMode.Block };
        var policy = options.ToPolicy(out var issues);
        Assert.IsEmpty(issues, string.Join("; ", issues));
        return policy;
    }

    // the rules of the execution policy for a class match a member of an object the session holds as an instance of it (what a member of the library returned),
    // reached by name as they match the member called early-bound; the class of the same name in another library, an object held with no class (what GetObject
    // gave) and one of a class no library declares have no rule to match (RD-VBAL §2.6.3).
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ARuleOnAClass_RefusesItsMembers_ReachedByNameInEveryWay(VBExecutionEngine engine)
    {
        var (output, calls) = await Ran(engine, RuleOn("Lab.Cell"),
            "On Error Resume Next", "Dim t As Lab.Shelf, o As Object, s As String",
            "Set t = GetObject(\"C:\\Data\\Shelf.lab\"): Set o = t.Range(\"A1\")",
            "s = o.Value: Debug.Print Err.Number: Err.Clear",
            "o.Value = \"x\": Debug.Print Err.Number: Err.Clear",
            "s = o.Value(Index:=1): Debug.Print Err.Number: Err.Clear",
            "s = CallByName(o, \"Value\", VbGet): Debug.Print Err.Number: Err.Clear",
            "CallByName o, \"Value\", VbLet, \"y\": Debug.Print Err.Number: Err.Clear",
            "Dim z As Object: Set z = GetObject(\"Stranger.lab\")",
            "s = z.Value: Debug.Print Err.Number: Err.Clear",
            "Dim u As Object: Set u = GetObject(\"C:\\Data\\Shelf.lab\")",
            "s = u.Label: Debug.Print Err.Number: Err.Clear",
            "Dim b As Lab2.Shelf, c As Object: Set b = GetObject(\"Lab2.lab\"): Set c = b.Range(\"B2\")",
            "s = c.Value: Debug.Print Err.Number: Err.Clear");

        Same(new[] { "70", "70", "70", "70", "70", "0", "0", "0" }, output);
        Same(new[] { "Range/Get(String:A1)", "Value/Get()", "Label/Get()", "Range/Get(String:B2)", "Value/Get()" }, calls, "only what no rule names is called");
    }

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task WithNoRuleForTheClass_TheSameCalls_AreMade(VBExecutionEngine engine)
    {
        var (output, calls) = await Ran(engine, RuleOn("Lab2.Cell"),
            "On Error Resume Next", "Dim t As Lab.Shelf, o As Object, s As String",
            "Set t = GetObject(\"C:\\Data\\Shelf.lab\"): Set o = t.Range(\"A1\")",
            "s = o.Value: Debug.Print Err.Number: Err.Clear",
            "o.Value = \"x\": Debug.Print Err.Number: Err.Clear",
            "s = CallByName(o, \"Value\", VbGet): Debug.Print Err.Number: Err.Clear");

        Same(new[] { "0", "0", "0" }, output);
        Same(new[] { "Range/Get(String:A1)", "Value/Get()", "Value/Let(String:x)", "Value/Get()" }, calls);
    }
}
