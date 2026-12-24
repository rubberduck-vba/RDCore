using RDCore.External.Automation;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.Tests.Runtime.Libraries;
using System.Globalization;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// One behaviour for each of the cards that waited for library types to be known from the start: what MS-VBA does, in both engines. The server is a fake.
/// </summary>
[TestClass]
public sealed class DefaultMemberPartBCardTests
{
    private static ParameterDescription Parameter(string name, string type, bool byVal = true, bool optional = false)
        => new() { Name = name, Type = type, IsByVal = byVal, IsOptional = optional };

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
                    new MemberDescription { Name = "Self", Kind = MemberKind.PropertyGet, Type = "Shelf" },
                    new MemberDescription { Name = "Block", Kind = MemberKind.PropertyGet, Type = "Range" },
                    new MemberDescription { Name = "Peer", Kind = MemberKind.PropertySet, Parameters = [Parameter("Value", "Shelf")] },
                    new MemberDescription { Name = "Far", Kind = MemberKind.Method, Parameters = [Parameter("T", "Elsewhere.Thing")] },
                    new MemberDescription { Name = "LinkRef", Kind = MemberKind.Method, Parameters = [Parameter("Other", "Crate", byVal: false)] },
                ],
            },
            new ClassDescription { Name = "Crate", ProgId = "Lab.Crate", Members = [] },
            // Excel declares a Range's default member so: two optional indexes, and for the Let the value after them.
            new ClassDescription
            {
                Name = "Range",
                Members =
                [
                    new MemberDescription
                    {
                        Name = "_Default", Kind = MemberKind.PropertyGet, Type = "Variant", DispId = 0,
                        Parameters = [Parameter("RowIndex", "Variant", optional: true), Parameter("ColumnIndex", "Variant", optional: true)],
                    },
                    new MemberDescription
                    {
                        Name = "_Default", Kind = MemberKind.PropertyLet, DispId = 0,
                        Parameters =
                        [
                            Parameter("RowIndex", "Variant", optional: true), Parameter("ColumnIndex", "Variant", optional: true), Parameter("Value", "Variant"),
                        ],
                    },
                ],
            },
        ],
    };

    private sealed class Shelf;

    // three cells in a column, A1 to A3.
    private sealed class Block
    {
        public string[] Cells { get; } = ["0", "0", "0"];
    }

    private sealed class FakeServer : IAutomationServer
    {
        // each call of a shelf's member with what it was given; after each Let on the block, its three cells.
        public List<string> Calls { get; } = [];

        public bool IsAvailable => true;

        public object CreateObject(string progId) => new Shelf();

        public object GetObject(ExternalObjectRequest request)
            => request.PathName?.Contains("Block", StringComparison.Ordinal) == true ? new Block() : new Shelf();

        public object? Invoke(object target, string member, AutomationInvocation invocation, object?[] arguments, bool[] byReference, CultureInfo culture)
        {
            if (target is Block block && member is "_Default" or "[DISPID=0]" && invocation is AutomationInvocation.Let)
            {
                // as Excel: with no index the value goes to every cell, with one to that cell.
                var index = arguments[..^1].FirstOrDefault(argument => argument is not null and not System.Reflection.Missing);
                for (var cell = 0; cell < block.Cells.Length; cell++)
                {
                    if (index is null || cell == Convert.ToInt32(index, CultureInfo.InvariantCulture) - 1)
                    {
                        block.Cells[cell] = Describe(arguments[^1]);
                    }
                }

                Calls.Add(string.Join(",", block.Cells));
                return null;
            }

            Calls.Add($"{member}/{invocation}({string.Join(",", arguments.Select(Describe))})");
            return member.ToUpperInvariant() switch
            {
                "SELF" => new Shelf(),
                "BLOCK" => new Block(),
                _ => null,
            };
        }

        public object? Invoke(
            object target, string member, AutomationInvocation invocation, object?[] arguments, bool[] byReference, IReadOnlyList<string> names, CultureInfo culture)
            => Invoke(target, member, invocation, arguments, byReference, culture);

        private static string Describe(object? argument) => argument switch
        {
            null => "Empty",
            DBNull => "Null",
            IConvertible value => value.ToString(CultureInfo.InvariantCulture),
            _ => "Object",
        };

        public string? ClassNameOf(object target) => target is Block ? "Lab.Range" : "Lab.Shelf";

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

    private static void RequireEngine(VBExecutionEngine engine)
    {
        if (engine is VBExecutionEngine.Compiled)
        {
            CompiledExecutionTests.RequirePayloads();
        }
    }

    // what the program printed, and what the server was given apart from the members that hand out the objects.
    private static async Task<(string Printed, string Calls)> Ran(VBExecutionEngine engine, params string[] lines)
    {
        RequireEngine(engine);
        var server = new FakeServer();
        var printed = await RunAsync([], StandardModule("Program", ["Public Sub Main()", "On Error Resume Next", .. lines, "End Sub"]),
            new WorkspaceLibraries(["Lab"], new InMemoryLibrarySource(Lab), server, true), engine);
        return (string.Join(" | ", printed), string.Join(" ; ", server.Calls.Where(call => call is not ("Self/Get()" or "Block/Get()"))));
    }

    // t is a shelf the session holds with no class; o is one a member of the library returned, which it holds as a Lab.Shelf.
    private const string MakeShelves = "Dim t As Lab.Shelf, o As Object, k As Long: Set t = CreateObject(\"Lab.Shelf\"): Set o = t.Self";

    // card callbyname-unresolvable-parameter-class: the called member checks its argument, whatever class its library names.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AParameterOfAnUnknownClass_IsGivenAsWritten_ByACallAndByCallByName(VBExecutionEngine engine)
    {
        var (printed, calls) = await Ran(engine, MakeShelves, "o.Far 5", "CallByName o, \"Far\", VbMethod, 5", "Debug.Print Err.Number");

        Assert.AreEqual("0", printed);
        Assert.AreEqual("Far/Get(5) ; Far/Get(5)", calls);
    }

    // card late-bound-byref-non-object-reaches-server: the same for a parameter passed by reference.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ANonObjectForAByRefObjectParameter_ReachesTheServer(VBExecutionEngine engine)
    {
        var (printed, calls) = await Ran(engine, MakeShelves, "k = 6",
            "o.LinkRef 5", "o.LinkRef k", "CallByName o, \"LinkRef\", VbMethod, 5", "CallByName o, \"LinkRef\", VbMethod, k",
            "Debug.Print Err.Number");

        Assert.AreEqual("0", printed);
        Assert.AreEqual("LinkRef/Get(5) ; LinkRef/Get(6) ; LinkRef/Get(5) ; LinkRef/Get(6)", calls);
    }

    // card library-property-set-own-class-error-13: an object of the property's own class is no type mismatch.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, "Set t.Peer = t")]
    [DataRow(VBExecutionEngine.Compiled, "Set t.Peer = t")]
    [DataRow(VBExecutionEngine.Interpreter, "Dim p As Lab.Shelf: Set p = t.Self: Set p.Peer = p")]
    [DataRow(VBExecutionEngine.Compiled, "Dim p As Lab.Shelf: Set p = t.Self: Set p.Peer = p")]
    [DataRow(VBExecutionEngine.Interpreter, "Set o.Peer = o")]
    [DataRow(VBExecutionEngine.Compiled, "Set o.Peer = o")]
    [DataRow(VBExecutionEngine.Interpreter, "CallByName o, \"Peer\", VbSet, o")]
    [DataRow(VBExecutionEngine.Compiled, "CallByName o, \"Peer\", VbSet, o")]
    public async Task ALibraryPropertySetOfItsOwnClass_TakesAnObjectOfThatClass(VBExecutionEngine engine, string statement)
    {
        var (printed, calls) = await Ran(engine, MakeShelves, statement, "Debug.Print Err.Number");

        Assert.AreEqual("0", printed);
        Assert.AreEqual("Peer/Set(Object)", calls);
    }

    // card excel-range-default-let-check: what Excel did to three cells A1 to A3, over a fake of the Range's default member.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, "Dim s As Lab.Shelf: Set s = CreateObject(\"Lab.Shelf\"): Set r = s.Block")]
    [DataRow(VBExecutionEngine.Compiled, "Dim s As Lab.Shelf: Set s = CreateObject(\"Lab.Shelf\"): Set r = s.Block")]
    [DataRow(VBExecutionEngine.Interpreter, "Set r = GetObject(\"C:\\Data\\Block.lab\")")]
    [DataRow(VBExecutionEngine.Compiled, "Set r = GetObject(\"C:\\Data\\Block.lab\")")]
    public async Task ALetWithoutSetToARange_GoesToItsDefaultMember(VBExecutionEngine engine, string make)
    {
        var (printed, calls) = await Ran(engine, "Dim r As Lab.Range, o As Object, v As Variant", make,
            "r = 5", "r(2) = 6", "r(1) = 7",
            "Set v = r: v = 1: Debug.Print TypeName(v)",
            "Set v = r: v(1) = 9",
            "Set o = r: o = 8", "o(2) = 4",
            "r = Empty", "r = Null",
            "Debug.Print Err.Number");

        Assert.AreEqual("Integer | 0", printed);
        Assert.AreEqual("5,5,5 ; 5,6,5 ; 7,6,5 ; 9,6,5 ; 8,8,8 ; 8,4,8 ; Empty,Empty,Empty ; Null,Null,Null", calls);
    }

    private static readonly (string Name, string Source)[] Classes =
    [
        ("Holder", ClassModule("Holder",
            "Public O As Object",
            "Public I As IThing",
            "Public Inner As Holder",
            "Public Sub AssignThroughMe()", "Me.I.V = 7", "End Sub",
            "Public Sub ThroughMe()", "On Error Resume Next", "Dim x As Variant", "x = Me.O.P(1)", "Debug.Print Err.Number", "End Sub")),
        ("Plain", ClassModule("Plain", "Public Property Get P() As Long", "P = 5", "End Property")),
        ("IThing", ClassModule("IThing", "Public Property Let V(ByVal x As Long)", "End Property", "Public Property Get V() As Long", "End Property")),
        ("Thing", ClassModule("Thing",
            "Implements IThing",
            "Private Property Let IThing_V(ByVal x As Long)", "Debug.Print \"interface let\"", "End Property",
            "Private Property Get IThing_V() As Long", "Debug.Print \"interface get\"", "End Property",
            "Public Property Let V(ByVal x As Long)", "Debug.Print \"own let\"", "End Property",
            "Public Property Get V() As Long", "Debug.Print \"own get\"", "End Property")),
    ];

    private static async Task<string> Printed(VBExecutionEngine engine, params string[] lines)
    {
        RequireEngine(engine);
        var printed = await RunAsync(Classes, StandardModule("Program", ["Public Sub Main()", "Dim c As New Holder", .. lines, "End Sub"]), engine);
        return string.Join(" | ", printed);
    }

    // card declared-owner-type-ignores-with-and-scope: a member that takes no arguments, given one late, is 451 (LateBoundParameterlessMemberTests), however
    // the object before it is written.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ALateBoundMemberOfAWithMember_GivenAnArgumentItCannotTake_IsError451(VBExecutionEngine engine)
        => Assert.AreEqual("451", await Printed(engine,
            "Set c.O = New Plain", "On Error Resume Next", "Dim x As Variant", "With c: x = .O.P(1): End With", "Debug.Print Err.Number"));

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ALateBoundMemberOfAMeMember_GivenAnArgumentItCannotTake_IsError451(VBExecutionEngine engine)
        => Assert.AreEqual("451", await Printed(engine, "Set c.O = New Plain", "c.ThroughMe"));

    // card nested-with-typed-without-outer-blocks: the inner block's expression is declared as the interface, so its members are the interface's
    // (MS-VBAL §5.6.12).
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, ".V = 7", "interface let")]
    [DataRow(VBExecutionEngine.Compiled, ".V = 7", "interface let")]
    [DataRow(VBExecutionEngine.Interpreter, "x = .V", "interface get")]
    [DataRow(VBExecutionEngine.Compiled, "x = .V", "interface get")]
    public async Task AMemberOfAnInnerWithBlock_IsTheDeclaredInterfaces(VBExecutionEngine engine, string statement, string printed)
        => Assert.AreEqual(printed, await Printed(engine,
            "Set c.I = New Thing", "Dim x As Long", "With c", "With .I", statement, "End With", "End With"));

    // the same for an object reached through a member with no object before the dot, through Me, and in a block two blocks deep.
    [TestMethod]
    [DataRow("With c: .I.V = 7: End With", DisplayName = "a member of the block's object")]
    [DataRow("c.AssignThroughMe", DisplayName = "a member of Me")]
    [DataRow("With c: With .Inner: With .I: .V = 7: End With: End With: End With", DisplayName = "three blocks")]
    public async Task AnAssignmentThroughAnInterfaceField_IsTheInterfaces_HoweverItsObjectIsWritten(string statement)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            Assert.AreEqual("interface let", await Printed(engine,
                "Set c.I = New Thing", "Set c.Inner = New Holder", "Set c.Inner.I = c.I", statement), engine.ToString());
        }
    }
}
