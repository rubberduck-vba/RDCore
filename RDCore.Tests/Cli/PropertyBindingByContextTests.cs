using NSubstitute;
using RDCore.Parsing;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.Symbols;
using System.Reflection;

namespace RDCore.Tests.Cli;

/// <summary>
/// The accessor a property access calls follows its context: a read calls the Property Get, the target of a Let statement the Property Let, the target of a
/// Set statement the Property Set (MS-VBAL §5.6.2.1, §5.4.3.8, §5.4.3.9, §5.6.12). Each accessor writes its own tag to <c>Trail</c>, which shows which
/// one ran: whatever order the accessors are declared in, in a class module and in a standard module, interpreted and compiled.
/// </summary>
[TestClass]
public sealed class PropertyBindingByContextTests
{
    private const string Get = "Get";
    private const string Let = "Let";
    private const string Set = "Set";
    private const string Read = "read";
    private const string Print = "print";

    private const string ClassModule = "class module";
    private const string ThroughObject = "class module, through an Object variable";
    private const string InsideClass = "class module, by its bare name in the class";
    private const string WithBlock = "class module, in a With block";
    private const string StandardModule = "standard module";
    private const string InsideModule = "standard module, by its bare name";

    private static readonly IReadOnlyDictionary<string, string[]> AccessorSources = new Dictionary<string, string[]>
    {
        [Get] = ["Public Property Get Value() As Variant", "    Trail = Trail & \"get \"", "    Value = 7", "End Property"],
        [Let] = ["Public Property Let Value(ByVal v As Variant)", "    Trail = Trail & \"let(\" & v & \") \"", "End Property"],
        [Set] = ["Public Property Set Value(ByVal v As Object)", "    Trail = Trail & \"set \"", "End Property"],
    };

    // the accessor pairs, each in the two orders they can be declared in.
    private static readonly string[][] Orders = [[Let, Get], [Get, Let], [Set, Get], [Get, Set]];

    private static readonly string[] Containers = [ClassModule, ThroughObject, InsideClass, WithBlock, StandardModule, InsideModule];

    /// <summary>
    /// The grid: the accessor order, the use, the container of the property, the engine.
    /// </summary>
    public static IEnumerable<object[]> Grid()
        => from engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled }
           from container in Containers
           from order in Orders
           from use in order.Contains(Let) ? new[] { Read, Print, Let } : [Read, Print, Set]
           select new object[] { order, use, container, engine };

    public static string NameOf(MethodInfo method, object[] row)
        => $"{string.Join(" then ", (string[])row[0])}, {row[1]}, {row[2]}, {row[3]}";

    // what a use prints, from the rule: the accessor of the use's context ran, and no other one did.
    private static string ExpectedOf(string use) => use switch
    {
        Read => "get",
        Print => "7 get",
        Let => "let(1)",
        _ => "set",
    };

    private static async Task<string> RunAsync(string[] order, string use, string container, VBExecutionEngine engine)
    {
        var accessors = order.SelectMany(kind => AccessorSources[kind]).ToArray();
        var inClassModule = container is ClassModule or ThroughObject or InsideClass or WithBlock;
        var written = container switch
        {
            InsideClass or InsideModule => string.Empty,
            WithBlock => ".",
            StandardModule => "Program.",
            _ => "c.",
        };
        string[] uses =
        [
            $"    Dim x As Variant, o As Object",
            "    Set o = New Collection",
            use switch
            {
                Read => $"    x = {written}Value",
                Print => $"    Debug.Print {written}Value",
                Let => $"    {written}Value = 1",
                _ => $"    Set {written}Value = o",
            },
        ];

        string[] cell = container == InsideClass
            ? ["Option Explicit", .. accessors, "Public Sub Run()", .. uses, "End Sub"]
            : ["Option Explicit", .. accessors];
        var classes = inClassModule ? new[] { ("Cell", ModuleWorkspace.ClassModule("Cell", cell)) } : [];
        string[] main = container switch
        {
            InsideClass => ["    Dim c As New Cell", "    c.Run"],
            WithBlock => ["    Dim c As New Cell", .. uses.Take(2), "    With c", .. uses.Skip(2), "    End With"],
            ThroughObject => ["    Dim c As Object", "    Set c = New Cell", .. uses],
            ClassModule => ["    Dim c As New Cell", .. uses],
            _ => uses,
        };

        var program = string.Join("\r\n",
            ["Attribute VB_Name = \"Program\"", "Option Explicit", "Public Trail As String", .. (inClassModule ? [] : accessors),
             "Public Sub Main()", .. main, "    Debug.Print Trail", "End Sub", ""]);
        return string.Join(" ", await ModuleWorkspace.RunAsync(classes, program, engine));
    }

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.2.1 Evaluation to a data value")]
    [TestCategory("MS-VBAL 5.4.3.8 Let Statement")]
    [TestCategory("MS-VBAL 5.4.3.9 Set Statement")]
    [DynamicData(nameof(Grid), DynamicDataDisplayName = nameof(NameOf))]
    public async Task APropertyAccess_CallsTheAccessorOfItsContext(string[] order, string use, string container, VBExecutionEngine engine)
        => Assert.AreEqual(ExpectedOf(use), await RunAsync(order, use, container, engine));

    // MS-VBAL §5.6.2.1: a constant of a module, reached by the module's name, is read as a data value.
    [TestMethod]
    [TestCategory("MS-VBAL 5.6.2.1 Evaluation to a data value")]
    [DataRow(VBExecutionEngine.Interpreter, DisplayName = "interpreted")]
    [DataRow(VBExecutionEngine.Compiled, DisplayName = "compiled")]
    public async Task APublicConstOfAStandardModule_ReadThroughTheModuleName_IsItsValue(VBExecutionEngine engine)
    {
        var program = ModuleWorkspace.StandardModule("Program", "Public Sub Main()", "    Debug.Print Module1.C", "End Sub");
        var module1 = ("Module1", ModuleWorkspace.StandardModule("Module1", "Public Const C As Long = 5"));

        Assert.AreEqual("5", string.Join(" ", await ModuleWorkspace.RunAsync([], [module1], program, engine)));
    }

    // MS-VBAL §5.6.2.1: the member a read of a name binds to is the constant the module declares, a data value.
    [TestMethod]
    [TestCategory("MS-VBAL 5.6.2.1 Evaluation to a data value")]
    public void APublicConstOfAModule_IsWhatAReadBindsTo()
    {
        var module = TestUri.TestModuleUri();
        var parsed = new ModuleParser().Parse(module, "Public Const C As Long = 5");
        var symbols = new SyntaxTreeSymbolProvider(TestUri.WorkspaceRoot(), module, ModuleType.StdModule, parsed, Substitute.For<ISymbolResolver>())
            .ProvideSymbols().OfType<VBConstantMemberSymbol>().ToArray();

        Assert.AreSame(Assert.ContainsSingle(symbols), PropertyBinding.Bind(symbols, PropertyUse.Read));
    }

    // MS-VBAL §5.4.2.1, §5.6.13: the argument list of `Call c.Bags(1)` is not one the Property Get Bags can take, so it indexes the object Bags returns, on
    // its default member; the Property Let, which takes its value, takes no part in a call of it.
    [TestMethod]
    [TestCategory("MS-VBAL 5.4.2.1 Call Statement")]
    [DataRow(new[] { Let, Get }, DisplayName = "a Let then a Get")]
    [DataRow(new[] { Get, Let }, DisplayName = "a Get then a Let")]
    public async Task ACallStatementGivenAnArgumentListForWhatAPropertyGetReturns_IsValid(string[] order)
    {
        (string, string)[] classes =
        [
            ("Bag", ModuleWorkspace.ClassModule("Bag",
                "Public Function Item(ByVal key As Variant) As String", "Attribute Item.VB_UserMemId = 0", "Item = \"<\" & key & \">\"", "End Function")),
            ("Cell", ModuleWorkspace.ClassModule("Cell", [.. order.SelectMany(kind => kind == Get
                ? new[] { "Public Property Get Bags() As Bag", "    Set Bags = New Bag", "End Property" }
                : ["Public Property Let Bags(ByVal v As Variant)", "End Property"])])),
        ];
        var program = ModuleWorkspace.StandardModule("Program", "Public Sub Main()", "    Dim c As New Cell", "    Call c.Bags(1)", "End Sub");

        Assert.IsEmpty((await ModuleWorkspace.ModelAsync(classes, program)).CompileErrors);
    }

    private static readonly (string Name, string Source) Slot =("Slot", ModuleWorkspace.ClassModule("Slot",
        "Option Explicit",
        "Public Property Get Value() As Variant", "Attribute Value.VB_UserMemId = 0", "End Property",
        "Public Property Let Value(ByVal v As Variant)", "Attribute Value.VB_UserMemId = 0", "    Trail = Trail & \"slot(\" & v & \") \"", "End Property"));

    private static readonly IReadOnlyDictionary<string, string[]> SlotAccessors = new Dictionary<string, string[]>
    {
        [Get] = ["Public Property Get Value() As Slot", "    Trail = Trail & \"get \"", "    Set Value = mSlot", "End Property"],
        [Set] = ["Public Property Set Value(ByVal v As Slot)", "    Trail = Trail & \"set \"", "End Property"],
    };

    /// <summary>
    /// The grid of a Let of a property that has a Property Get and a Property Set, and no Property Let.
    /// </summary>
    public static IEnumerable<object[]> LetThroughGrid()
        => from engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled }
           from container in new[] { ClassModule, ThroughObject }
           from order in new[] { new[] { Set, Get }, [Get, Set] }
           select new object[] { order, container, engine };

    public static string LetThroughNameOf(MethodInfo method, object[] row) => $"{string.Join(" then ", (string[])row[0])}, {row[1]}, {row[2]}";

    // MS-VBAL §5.4.3.8: a Let of a property that has no Property Let assigns the default member of what its Property Get returns.
    [TestMethod]
    [TestCategory("MS-VBAL 5.4.3.8 Let Statement")]
    [DynamicData(nameof(LetThroughGrid), DynamicDataDisplayName = nameof(LetThroughNameOf))]
    public async Task ALetTargetWithNoPropertyLet_CallsItsPropertyGetThenTheDefaultMemberOfWhatItReturns(
        string[] order, string container, VBExecutionEngine engine)
    {
        var cell = ModuleWorkspace.ClassModule("Cell", ["Option Explicit", "Private mSlot As New Slot", .. order.SelectMany(kind => SlotAccessors[kind])]);
        var program = string.Join("\r\n",
            ["Attribute VB_Name = \"Program\"", "Option Explicit", "Public Trail As String", "Public Sub Main()",
             $"    Dim c As {(container == ThroughObject ? "Object" : "Cell")}", "    Set c = New Cell", "    c.Value = 1",
             "    Debug.Print Trail", "End Sub", ""]);

        Assert.AreEqual("get slot(1)", string.Join(" ", await ModuleWorkspace.RunAsync([Slot, ("Cell", cell)], program, engine)));
    }

    // a class whose properties have accessors of several access levels, each of which writes its tag to Trail.
    private static readonly (string Name, string Source) Mixed = ("Mixed", ModuleWorkspace.ClassModule("Mixed",
        "Option Explicit", "Public Kid As Object",
        "Public Property Get N() As Long", "    Trail = Trail & \"get\"", "End Property",
        "Private Property Let N(ByVal v As Long)", "    Trail = Trail & \"let\" & v", "End Property",
        "Public Property Get V() As Variant", "    Trail = Trail & \"get\"", "    V = 7", "End Property",
        "Private Property Let V(ByVal x As Variant)", "    Trail = Trail & \"let\" & x", "End Property",
        "Public Property Get P() As Object", "    Trail = Trail & \"get\"", "End Property",
        "Private Property Set P(ByVal v As Object)", "    Trail = Trail & \"set\"", "End Property",
        "Private Property Get R() As Long", "    Trail = Trail & \"get\"", "End Property",
        "Public Property Let R(ByVal v As Long)", "    Trail = Trail & \"let\" & v", "End Property",
        "Public Property Get At(ByVal i As Long) As Long", "    Trail = Trail & \"get\"", "End Property",
        "Private Property Let At(ByVal i As Long, ByVal v As Long)", "    Trail = Trail & \"let\" & i & v", "End Property",
        "Public Property Get D() As Long", "Attribute D.VB_UserMemId = 0", "    Trail = Trail & \"get\"", "End Property",
        "Private Property Let D(ByVal v As Long)", "    Trail = Trail & \"let\" & v", "End Property",
        "Public Property Get F() As Long", "    Trail = Trail & \"get\"", "End Property",
        "Friend Property Let F(ByVal v As Long)", "    Trail = Trail & \"let\" & v", "End Property",
        "Friend Property Get A() As Long", "    Trail = Trail & \"get\"", "End Property",
        "Friend Property Let A(ByVal v As Long)", "    Trail = Trail & \"let\" & v", "End Property",
        "Friend Property Get G() As Long", "    Trail = Trail & \"get\"", "End Property",
        "Private Property Let G(ByVal v As Long)", "    Trail = Trail & \"let\" & v", "End Property",
        "Private Property Get H() As Long", "    Trail = Trail & \"get\"", "End Property",
        "Private Property Let H(ByVal v As Long)", "    Trail = Trail & \"let\" & v", "End Property",
        "Public Property Get T() As Long", "    Trail = Trail & \"get\"", "    T = 7", "End Property",
        "Public Property Get I(ByVal n As Long) As Long", "    Trail = Trail & \"get\" & n", "End Property",
        "Public Property Get E() As Long", "    Trail = Trail & \"get\"", "    Err.Raise 1000", "End Property",
        "Public Property Get W(ParamArray a() As Variant) As Long", "    Trail = Trail & \"get\"", "End Property",
        "Public Sub ThroughMe()", "    Dim o As Object", "    Set o = Me", "    o.N = 5", "End Sub"));

    // what the lines raise, then the tags of the accessors that ran: b is a Mixed whose Kid holds another one, o and v are b in an Object and a Variant.
    private static async Task<string> RunMixedAsync(string lines, VBExecutionEngine engine)
    {
        var program = ModuleWorkspace.StandardModule("Program",
            ["Option Explicit", "Public Trail As String", "Public Sub Main()", "    Dim b As Mixed, o As Object, v As Variant, x As Variant",
             "    Set b = New Mixed", "    Set b.Kid = New Mixed", "    Set o = b", "    Set v = b", "    On Error Resume Next",
             .. lines.Split('|'), "    Debug.Print Err.Number & \"|\" & Trail", "End Sub"]);
        return string.Join(" ", await ModuleWorkspace.RunAsync([Mixed], program, engine));
    }

    // RD-VBAL §5.3.1.1: a late-bound access of a property that has a Public accessor runs the one of its context, a Private or a Friend one too (MS-VBA,
    // observed in Excel). The object a variable holds, assigned through its default member, is inferred from the plain variable's row. A property with no
    // Public accessor is reached where all its accessors are Friend, and is error 438 where all are Private: controls.
    [TestMethod]
    [TestCategory("MS-VBAL 5.3.1.1 Procedure Scope")]
    [DataRow("v.N = 5", "0|let5", DisplayName = "a Let through a Variant")]
    [DataRow("o.N = 5", "0|let5", DisplayName = "a Let through an Object")]
    [DataRow("o.V = 5", "0|let5", DisplayName = "a Let of a property declared Variant")]
    [DataRow("Set o.P = New Collection", "0|set", DisplayName = "a Set")]
    [DataRow("x = o.R", "0|get", DisplayName = "a read of a Private Get")]
    [DataRow("b.ThroughMe", "0|let5", DisplayName = "Me in an Object")]
    [DataRow("With o|.N = 5|End With", "0|let5", DisplayName = "a With block")]
    [DataRow("With b|.Kid.N = 5|End With", "0|let5", DisplayName = "a member of a With block that holds an object")]
    [DataRow("With b|With .Kid|.N = 5|End With|End With", "0|let5", DisplayName = "a With block of a member of the block around it")]
    [DataRow("With b|With .Kid|Set .P = New Collection|End With|End With", "0|set", DisplayName = "a Set in a With block inside another")]
    [DataRow("With o|With .Kid|.N = 5|End With|End With", "0|let5", DisplayName = "a With block of a late-bound member of the block around it")]
    [DataRow("o.At(1) = 5", "0|let15", DisplayName = "an indexed property")]
    [DataRow("o = 5", "0|let5", DisplayName = "the default member")]
    [DataRow("b.Kid = 5", "0|let5", DisplayName = "the default member of the object a public variable holds")]
    [DataRow("o.F = 5", "0|let5", DisplayName = "a Friend Let")]
    [DataRow("o.A = 5", "0|let5", DisplayName = "control: every accessor is Friend")]
    [DataRow("o.H = 5", "438|", DisplayName = "control: a Let, every accessor is Private")]
    [DataRow("x = o.H", "438|", DisplayName = "control: a read, every accessor is Private")]
    public async Task ALateBoundAccess_RunsThePrivateAccessorOfAPropertyWithAPublicOne(string lines, string expected)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            Assert.AreEqual(expected, await RunMixedAsync(lines, engine), engine.ToString());
        }
    }

    // RD-VBAL §5.3.1.1: a Private Let is not run late-bound where the only other accessor is a Friend Get: the assignment is an error.
    [TestMethod]
    [TestCategory("MS-VBAL 5.3.1.1 Procedure Scope")]
    [DataRow("o.G = 5", DisplayName = "late-bound, the Get is Friend")]
    public async Task ALetOfAPropertyWhosePrivateLetIsOutOfReach_IsAnError_AndDoesNotRunIt(string lines)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var told = await RunMixedAsync(lines, engine);

            Assert.AreNotEqual("0", told.Split('|')[0], engine.ToString());
            Assert.DoesNotContain("let", told, engine.ToString());
        }
    }

    // RD-VBAL §5.4.3.8: a late-bound Let of a property that can only be read runs its Property Get, then is error 451 (MS-VBA, observed in Excel, through an
    // Object). The Variant and the With blocks are inferred. A Set runs nothing: a control.
    [TestMethod]
    [TestCategory("MS-VBAL 5.4.3.8 Let Statement")]
    [DataRow("o.T = 5", "451|get", DisplayName = "through an Object")]
    [DataRow("v.T = 5", "451|get", DisplayName = "through a Variant")]
    [DataRow("With o|.T = 5|End With", "451|get", DisplayName = "a With block")]
    [DataRow("With b|.Kid.T = 5|End With", "451|get", DisplayName = "a member of a With block that holds an object")]
    [DataRow("With b|With .Kid|.T = 5|End With|End With", "451|get", DisplayName = "a With block of a member of the block around it")]
    [DataRow("Set o.T = New Collection", "450|", DisplayName = "control: a Set")]
    public async Task ALateBoundLetOfAReadOnlyProperty_RunsItsGet_ThenIsError451(string lines, string expected)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            Assert.AreEqual(expected, await RunMixedAsync(lines, engine), engine.ToString());
        }
    }

    // a Get given its argument is observed in Excel, and the others are inferred: what the assignment does by CallByName, it does written in source.
    [TestMethod]
    [TestCategory("MS-VBAL 5.4.3.8 Let Statement")]
    [DataRow("o.I(1) = 5", "CallByName o, \"I\", VbLet, 1, 5", "451|get1", DisplayName = "a Get given its argument")]
    [DataRow("o.I(1, 2) = 5", "CallByName o, \"I\", VbLet, 1, 2, 5", "451|", DisplayName = "a Get given an argument too many")]
    [DataRow("o.W(1, 2) = 5", "CallByName o, \"W\", VbLet, 1, 2, 5", "451|get", DisplayName = "a Get that takes a ParamArray")]
    [DataRow("o.E = 5", "CallByName o, \"E\", VbLet, 5", "1000|get", DisplayName = "a Get that raises an error")]
    public async Task ALetOfAReadOnlyProperty_IsTheSame_LateBoundAndByCallByName(string lateBound, string byName, string expected)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            StringAssert.StartsWith(await RunMixedAsync(lateBound, engine), expected, engine.ToString());
            StringAssert.StartsWith(await RunMixedAsync(byName, engine), expected, engine.ToString());
        }
    }

    private const string LetOnly = "Public Property Let Value(ByVal v As Object)";
    private const string SetOnly = "Public Property Set Value(ByVal v As Object)";

    private static string[] OnlyAccessor(string header, string tag) => ["Option Explicit", header, $"    Trail = Trail & \"{tag} \"", "End Property"];

    /// <summary>
    /// The grid of an assignment to a property that has only the other assignment's accessor: its engine, and the accessor it has.
    /// </summary>
    public static IEnumerable<object[]> OtherAccessorGrid()
        => from engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled }
           from only in new[] { Let, Set }
           select new object[] { only, engine };

    public static string OtherAccessorNameOf(MethodInfo method, object[] row) => $"a {row[0]} only, {row[1]}";

    // MS-VBAL §5.4.3.8, §5.4.3.9: a Let calls the Property Let and a Set the Property Set, and neither calls the other: the access is an error 450, and
    // the accessor the property has does not run (MS-VBA, observed in Excel).
    [TestMethod]
    [TestCategory("MS-VBAL 5.4.3.8 Let Statement")]
    [TestCategory("MS-VBAL 5.4.3.9 Set Statement")]
    [DynamicData(nameof(OtherAccessorGrid), DynamicDataDisplayName = nameof(OtherAccessorNameOf))]
    public async Task AnAssignmentToAPropertyWithOnlyTheOtherAccessor_ThroughAnObject_IsError450AndRunsNoAccessor(string only, VBExecutionEngine engine)
    {
        var cell = ModuleWorkspace.ClassModule("Cell", OnlyAccessor(only == Let ? LetOnly : SetOnly, only));
        var program = string.Join("\r\n",
            ["Attribute VB_Name = \"Program\"", "Option Explicit", "Public Trail As String", "Public Sub Main()", "    Dim c As Object, o As Object",
             "    Set c = New Cell", "    Set o = New Collection", "    On Error Resume Next",
             only == Let ? "    Set c.Value = o" : "    c.Value = 1",
             "    Debug.Print Err.Number & \"|\" & Trail", "End Sub", ""]);

        Assert.AreEqual("450|", string.Join(" ", await ModuleWorkspace.RunAsync([("Cell", cell)], program, engine)));
    }

    // what the statement raises through an Object variable c, and the trail of the accessors that ran; v is a Variant that holds 5.
    private static async Task<string> RunLateAsync(string classAccessor, string tag, string statement, VBExecutionEngine engine)
    {
        var cell = ModuleWorkspace.ClassModule("Cell", OnlyAccessor(classAccessor, tag));
        var program = string.Join("\r\n",
            ["Attribute VB_Name = \"Program\"", "Option Explicit", "Public Trail As String", "Public Sub Main()", "    Dim c As Object, v As Variant",
             "    Set c = New Cell", "    v = 5", "    On Error Resume Next", $"    {statement}", "    Debug.Print Err.Number & \"|\" & Trail", "End Sub", ""]);
        return string.Join(" ", await ModuleWorkspace.RunAsync([("Cell", cell)], program, engine));
    }

    // MS-VBAL §5.4.3.9: through an Object, a Set of a property that has only a Property Let is error 424 for a value that is not an object, and 450 for an
    // object (MS-VBA, observed in Excel). A number, Empty or Null written in the statement is refused when the module compiles.
    [TestMethod]
    [TestCategory("MS-VBAL 5.4.3.9 Set Statement")]
    [DataRow("v = \"x\": Set c.Value = v", "424|", DisplayName = "a Variant that holds a String")]
    [DataRow("v = Empty: Set c.Value = v", "424|", DisplayName = "a Variant that holds Empty")]
    [DataRow("v = Null: Set c.Value = v", "424|", DisplayName = "a Variant that holds Null")]
    [DataRow("Set c.Value = v", "424|", DisplayName = "a Variant that holds a number")]
    [DataRow("Set c.Value = Nothing", "450|", DisplayName = "Nothing")]
    public async Task ASetThroughAnObject_OfAPropertyWithOnlyAPropertyLet_IsTheErrorOfItsValue(string statement, string expected)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            Assert.AreEqual(expected, await RunLateAsync(LetOnly, Let, statement, engine), engine.ToString());
        }
    }

    // MS-VBAL §5.4.3.8: through an Object, a Let of a property that has only a Property Set is error 450 whatever is let (MS-VBA, observed in Excel).
    [TestMethod]
    [TestCategory("MS-VBAL 5.4.3.8 Let Statement")]
    [DataRow("c.Value = Nothing", DisplayName = "Nothing")]
    [DataRow("c.Value = Empty", DisplayName = "Empty")]
    [DataRow("c.Value = Null", DisplayName = "Null")]
    [DataRow("c.Value = v", DisplayName = "a Variant that holds a number")]
    public async Task ALetThroughAnObject_OfAPropertyWithOnlyAPropertySet_IsError450(string statement)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            Assert.AreEqual("450|", await RunLateAsync(SetOnly, Set, statement, engine), engine.ToString());
        }
    }

    // MS-VBAL §5.4.3.8: a name that is no member of the object at all stays error 438. A control.
    [TestMethod]
    [TestCategory("MS-VBAL 5.4.3.8 Let Statement")]
    public async Task ALetThroughAnObject_OfANameThatIsNoMember_IsStillError438()
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            Assert.AreEqual("438|", await RunLateAsync(SetOnly, Set, "c.Missing = 5", engine), engine.ToString());
        }
    }

    /// <summary>
    /// The grid of an early-bound assignment to a property that has only the other assignment's accessor: the accessor it has, what is assigned, and where
    /// the statement is written.
    /// </summary>
    public static IEnumerable<object[]> OtherAccessorBoundEarlyGrid()
        => from only in new[] { Let, Set }
           from value in new[] { "5", "o", "Nothing" }
           from container in new[] { ClassModule, WithBlock, InsideClass }
           select new object[] { only, value, container };

    public static string OtherAccessorBoundEarlyNameOf(MethodInfo method, object[] row) => $"a {row[0]} only, of {row[1]}, {row[2]}";

    // MS-VBAL §5.4.3.8, §5.4.3.9: a Let of a property that has only a Property Set, and a Set of one that has only a Property Let, are compile errors where
    // the object's class is known, whatever is assigned (MS-VBA, observed in Excel: "Invalid use of property").
    [TestMethod]
    [TestCategory("MS-VBAL 5.4.3.8 Let Statement")]
    [TestCategory("MS-VBAL 5.4.3.9 Set Statement")]
    [DynamicData(nameof(OtherAccessorBoundEarlyGrid), DynamicDataDisplayName = nameof(OtherAccessorBoundEarlyNameOf))]
    public async Task AnAssignmentToAPropertyWithOnlyTheOtherAccessor_BoundEarly_IsAnInvalidUseOfProperty(string only, string value, string container)
    {
        var owner = container switch
        {
            InsideClass => "Me.",
            WithBlock => ".",
            _ => "c.",
        };
        var assignment = only == Let ? $"    Set {owner}Value = {value}" : $"    {owner}Value = {value}";
        string[] locals = ["    Dim o As Object", "    Set o = New Collection"];
        string[] inside = container == InsideClass ? ["Public Sub Run()", .. locals, assignment, "End Sub"] : [];
        string[] main = container switch
        {
            InsideClass => ["    c.Run"],
            WithBlock => [.. locals, "    With c", assignment, "    End With"],
            _ => [.. locals, assignment],
        };
        var cell = ModuleWorkspace.ClassModule("Cell", [.. OnlyAccessor(only == Let ? LetOnly : SetOnly, only), .. inside]);
        var program = ModuleWorkspace.StandardModule("Program",
            ["Option Explicit", "Public Trail As String", "Public Sub Main()", "    Dim c As New Cell", .. main, "End Sub"]);

        var model = await ModuleWorkspace.ModelAsync([("Cell", cell)], program, moduleName: container == InsideClass ? "Cell" : "Program");

        CollectionAssert.AreEqual(new[] { (int)VBCompileErrorId.InvalidUseOfProperty }, model.CompileErrors.Select(error => error.ErrorId).ToArray());
    }

    // MS-VBAL §5.4.3.8, §5.4.3.9: a property that has both assignments' accessors and no Property Get takes both statements. A control.
    [TestMethod]
    [TestCategory("MS-VBAL 5.4.3.8 Let Statement")]
    [TestCategory("MS-VBAL 5.4.3.9 Set Statement")]
    public async Task AnAssignmentToAPropertyWithBothAccessorsAndNoPropertyGet_IsValid()
    {
        var cell = ModuleWorkspace.ClassModule("Cell", [.. OnlyAccessor(LetOnly, Let), .. OnlyAccessor(SetOnly, Set).Skip(1)]);
        var program = ModuleWorkspace.StandardModule("Program",
            "Option Explicit", "Public Trail As String", "Public Sub Main()", "    Dim c As New Cell, o As Object",
            "    Set o = New Collection", "    c.Value = o", "    Set c.Value = o", "End Sub");

        Assert.IsEmpty((await ModuleWorkspace.ModelAsync([("Cell", cell)], program)).CompileErrors);
    }

    // RD-VBAL §5.4.3.9: MS-VBA compiles a Set of Empty or Null to a property and always raises error 424 when it runs; RD-VBA refuses it when it compiles.
    // A control: the property has a Property Set, so what is refused is the value.
    [TestMethod]
    [TestCategory("MS-VBAL 5.4.3.9 Set Statement")]
    [DataRow("Empty")]
    [DataRow("Null")]
    public async Task ASetOfAPropertyToAValueThatIsNoObject_IsACompileError(string value)
    {
        var cell = ModuleWorkspace.ClassModule("Cell", OnlyAccessor(SetOnly, Set));
        var program = ModuleWorkspace.StandardModule("Program",
            "Option Explicit", "Public Trail As String", "Public Sub Main()", "    Dim c As New Cell", $"    Set c.Value = {value}", "End Sub");

        var model = await ModuleWorkspace.ModelAsync([("Cell", cell)], program);

        CollectionAssert.AreEqual(new[] { (int)VBCompileErrorId.TypeMismatch }, model.CompileErrors.Select(error => error.ErrorId).ToArray());
    }

    // a class whose Value has a Property Get As Long, and whatever else is given.
    private static string[] LongValue(params string[] more)
        => ["Option Explicit", "Public Property Get Value() As Long", "    Value = 7", "End Property", .. more];

    private static async Task<int[]> ErrorIdsOfAsync(string[] cell, string[] body, string moduleName = "Program")
    {
        var program = ModuleWorkspace.StandardModule("Program",
            ["Option Explicit", "Public Sub Main()", "    Dim c As New Cell, o As Object", "    Set o = New Collection", .. body, "End Sub"]);
        var model = await ModuleWorkspace.ModelAsync([("Cell", ModuleWorkspace.ClassModule("Cell", cell))], program, moduleName: moduleName);
        return [.. model.CompileErrors.Select(error => error.ErrorId)];
    }

    // MS-VBAL §5.4.3.8, RD-VBAL §5.3.1.1: a Let of a property whose Property Let is Private to its class is "Method or data member not found" in the class's
    // own project (MS-VBA, observed in Excel).
    [TestMethod]
    [TestCategory("MS-VBAL 5.4.3.8 Let Statement")]
    [DataRow(new[] { "    c.Value = 5" }, DisplayName = "through a variable")]
    [DataRow(new[] { "    With c", "        .Value = 5", "    End With" }, DisplayName = "in a With block")]
    [DataRow(new[] { "    With c", "        With .Twin", "            .Value = 5", "        End With", "    End With" }, DisplayName = "in a With block inside another")]
    public async Task ALetBoundEarly_OfAPropertyWhosePropertyLetIsPrivate_IsMemberNotFound(string[] body)
    {
        var errors = await ErrorIdsOfAsync(LongValue(
            "Private Property Let Value(ByVal v As Long)", "End Property", "Public Property Get Twin() As Cell", "End Property"), body);

        CollectionAssert.AreEqual(new[] { (int)VBCompileErrorId.MethodOrDataMemberNotFound }, errors);
    }

    // RD-VBAL §5.3.1.1: the same inside the class, where only the bare name reaches the Private Property Let (MS-VBA, observed in Excel).
    [TestMethod]
    [TestCategory("MS-VBAL 5.4.3.8 Let Statement")]
    [DataRow("Me.Value = 5", true, DisplayName = "through Me")]
    [DataRow("other.Value = 5", true, DisplayName = "through another object of the class")]
    [DataRow("Value = 5", false, DisplayName = "by its bare name, a control")]
    public async Task ALetInsideTheClass_OfItsPrivatePropertyLet_IsMemberNotFoundThroughAnObject(string statement, bool isRefused)
    {
        var errors = await ErrorIdsOfAsync(LongValue(
            "Private Property Let Value(ByVal v As Long)", "End Property", "Public Sub Go(ByVal other As Cell)", $"    {statement}", "End Sub"), [], "Cell");

        CollectionAssert.AreEqual(isRefused ? [(int)VBCompileErrorId.MethodOrDataMemberNotFound] : Array.Empty<int>(), errors);
    }

    // MS-VBAL §5.4.3.8: a property with no Property Let is read-only, whatever Private Property Let the class has of another name. A control.
    [TestMethod]
    [TestCategory("MS-VBAL 5.4.3.8 Let Statement")]
    [DataRow(new string[0], DisplayName = "a Get only")]
    [DataRow(new[] { "Private Property Let Other(ByVal v As Long)", "End Property" }, DisplayName = "a Private Let of another property")]
    public async Task ALetBoundEarly_OfAPropertyWithNoPropertyLet_IsReadOnly(string[] more)
    {
        var errors = await ErrorIdsOfAsync(LongValue(more), ["    c.Value = 5"]);

        CollectionAssert.AreEqual(new[] { (int)VBCompileErrorId.CantAssignToReadOnlyProperty }, errors);
    }

    // MS-VBAL §5.4.3.8, RD-VBAL §5.3.1.1: a Private Property Let is "Method or data member not found" whatever the Property Get returns (MS-VBA, observed in
    // Excel).
    [TestMethod]
    [TestCategory("MS-VBAL 5.4.3.8 Let Statement")]
    [DataRow("Variant")]
    [DataRow("Object")]
    public async Task ALetBoundEarly_OfAPrivatePropertyLet_IsMemberNotFound_WhateverThePropertyGetReturns(string type)
    {
        var errors = await ErrorIdsOfAsync(["Option Explicit", $"Public Property Get Value() As {type}", "End Property",
            $"Private Property Let Value(ByVal v As {type})", "End Property"], ["    c.Value = 5"]);

        CollectionAssert.AreEqual(new[] { (int)VBCompileErrorId.MethodOrDataMemberNotFound }, errors);
    }

    // RD-VBAL §5.3.1.1: the same when the target is written with arguments (MS-VBA, observed in Excel).
    [TestMethod]
    [TestCategory("MS-VBAL 5.4.3.8 Let Statement")]
    [DataRow("", "Long", "c.Value(0) = 5", DisplayName = "arguments of a property that takes none")]
    [DataRow("ByVal k As Long", "Long", "c.Value(1) = 5", DisplayName = "an indexed property")]
    [DataRow("ByVal k As Long", "Variant", "c.Value(1) = 5", DisplayName = "an indexed property declared Variant")]
    public async Task ALetBoundEarly_OfAPrivatePropertyLet_WrittenWithArguments_IsMemberNotFound(string parameters, string type, string statement)
    {
        var value = parameters.Length == 0 ? $"ByVal v As {type}" : $"{parameters}, ByVal v As {type}";
        var errors = await ErrorIdsOfAsync(["Option Explicit", $"Public Property Get Value({parameters}) As {type}", "End Property",
            $"Private Property Let Value({value})", "End Property"], [$"    {statement}"]);

        CollectionAssert.AreEqual(new[] { (int)VBCompileErrorId.MethodOrDataMemberNotFound }, errors);
    }

    // MS-VBAL §5.4.3.8: what compiles beside the refusals. A Friend Property Let of the own project is reached, an object declared As Object or Variant is
    // bound when it runs, and arguments given to a property that takes none and returns a Variant index what it returns.
    [TestMethod]
    [TestCategory("MS-VBAL 5.4.3.8 Let Statement")]
    [DataRow("Friend", new[] { "    c.Value = 5" }, DisplayName = "a Friend Property Let")]
    [DataRow("Private", new[] { "    Dim late As Object", "    Set late = c", "    late.Value = 5" }, DisplayName = "through an Object")]
    [DataRow("Private", new[] { "    Dim held As Variant", "    Set held = c", "    held.Value = 5" }, DisplayName = "through a Variant")]
    [DataRow("Private", new[] { "    c.Value(0) = 5" }, DisplayName = "an index of what the property returns")]
    [DataRow("Private", new[] { "    Set c.Value = o" }, DisplayName = "a Set, which calls no Property Let")]
    public async Task ALetThatReachesAPropertyLet_OrIsNotBoundToIt_Compiles(string access, string[] body)
    {
        var errors = await ErrorIdsOfAsync(["Option Explicit", "Public Property Get Value() As Variant", "End Property",
            $"{access} Property Let Value(ByVal v As Variant)", "End Property"], body);

        Assert.IsEmpty(errors);
    }

    // MS-VBAL §5.4.3.8: with no Property Let, a Let of a property that returns an object assigns that object's default member.
    [TestMethod]
    [TestCategory("MS-VBAL 5.4.3.8 Let Statement")]
    public async Task ALetThroughAPropertyGet_ToTheDefaultMemberOfWhatItReturns_Compiles()
    {
        var box = ModuleWorkspace.ClassModule("Box", "Option Explicit",
            "Public Property Get Item() As Long", "Attribute Item.VB_UserMemId = 0", "End Property",
            "Public Property Let Item(ByVal v As Long)", "Attribute Item.VB_UserMemId = 0", "End Property");
        var cell = ModuleWorkspace.ClassModule("Cell", "Option Explicit", "Public Property Get Value() As Box", "    Set Value = New Box", "End Property");
        var program = ModuleWorkspace.StandardModule("Program",
            "Option Explicit", "Public Sub Main()", "    Dim c As New Cell", "    c.Value = 5", "End Sub");

        Assert.IsEmpty((await ModuleWorkspace.ModelAsync([("Box", box), ("Cell", cell)], program)).CompileErrors);
    }

    // MS-VBAL §5.6.10: without Option Explicit, the bare name of another module's property whose Property Let is Private is not reported as undefined. A control.
    [TestMethod]
    [TestCategory("MS-VBAL 5.4.3.8 Let Statement")]
    public async Task ALetByBareName_OfAStandardModulesPrivatePropertyLet_WithoutOptionExplicit_Compiles()
        => Assert.IsEmpty(await ModuleWorkspace.LoadErrorsAsync([], [("Store", StoreWith("Variant", "Private"))],
            ModuleWorkspace.StandardModule("Program", "Public Sub Main()", "    M = 5", "End Sub")));

    // a standard module whose M has a Property Get and a Property Let of the given access, and whose Go assigns it from inside.
    private static string StoreWith(string type, string access)
        => ModuleWorkspace.StandardModule("Store", "Option Explicit", $"Public Property Get M() As {type}", "End Property",
            $"{access} Property Let M(ByVal v As {type})", "End Property", "Public Sub Go()", "    M = 5", "    Store.M = 5", "End Sub");

    private static Task<string[]> LoadErrorsWithStoreAsync(string type, string access, string statement)
        => ModuleWorkspace.LoadErrorsAsync([], [("Store", StoreWith(type, access))],
            ModuleWorkspace.StandardModule("Program", "Option Explicit", "Public Sub Main()", "    Go", $"    {statement}", "End Sub"));

    // MS-VBAL §5.3.1.1, §5.4.3.8: a standard module's Private Property Let, from another module (MS-VBA, observed in Excel).
    [TestMethod]
    [TestCategory("MS-VBAL 5.4.3.8 Let Statement")]
    [DataRow("Long", "Store.M = 5", "Method or data member not found", DisplayName = "through the module")]
    [DataRow("Variant", "Store.M = 5", "Method or data member not found", DisplayName = "a Variant one, through the module")]
    [DataRow("Long", "M = 5", "Variable not defined", DisplayName = "by its bare name")]
    [DataRow("Variant", "M = 5", "Variable not defined", DisplayName = "a Variant one, by its bare name")]
    public async Task ALetOfAStandardModulesPrivatePropertyLet_FromAnotherModule_IsRefused(string type, string statement, string expected)
    {
        var errors = await LoadErrorsWithStoreAsync(type, "Private", statement);

        Assert.HasCount(1, errors, string.Join("; ", errors));
        StringAssert.Contains(errors[0], expected);
    }

    // MS-VBAL §5.3.1.1: a Public one is assigned from another module. A control: the module's own assignments compile in both.
    [TestMethod]
    [TestCategory("MS-VBAL 5.4.3.8 Let Statement")]
    [DataRow("Store.M = 5")]
    [DataRow("M = 5")]
    public async Task ALetOfAStandardModulesPublicPropertyLet_FromAnotherModule_Compiles(string statement)
        => Assert.IsEmpty(await LoadErrorsWithStoreAsync("Long", "Public", statement));
}
