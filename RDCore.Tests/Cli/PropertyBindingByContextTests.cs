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

    // MS-VBAL §5.4.3.8, §5.4.3.9: a Let calls the Property Let and a Set the Property Set, and neither calls the other: the access is an error 438, and
    // the accessor the property has does not run.
    [TestMethod]
    [TestCategory("MS-VBAL 5.4.3.8 Let Statement")]
    [TestCategory("MS-VBAL 5.4.3.9 Set Statement")]
    [DynamicData(nameof(OtherAccessorGrid), DynamicDataDisplayName = nameof(OtherAccessorNameOf))]
    public async Task AnAssignmentToAPropertyWithOnlyTheOtherAccessor_ThroughAnObject_IsError438AndRunsNoAccessor(string only, VBExecutionEngine engine)
    {
        var cell = ModuleWorkspace.ClassModule("Cell", OnlyAccessor(only == Let ? LetOnly : SetOnly, only));
        var program = string.Join("\r\n",
            ["Attribute VB_Name = \"Program\"", "Option Explicit", "Public Trail As String", "Public Sub Main()", "    Dim c As Object, o As Object",
             "    Set c = New Cell", "    Set o = New Collection", "    On Error Resume Next",
             only == Let ? "    Set c.Value = o" : "    c.Value = 1",
             "    Debug.Print Err.Number & \"|\" & Trail", "End Sub", ""]);

        Assert.AreEqual("438|", string.Join(" ", await ModuleWorkspace.RunAsync([("Cell", cell)], program, engine)));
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
    // A control: it pins a refusal that does not depend on which accessors the property is missing.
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

    private static async Task<int[]> ErrorIdsOfAsync(string[] cell, params string[] body)
    {
        var program = ModuleWorkspace.StandardModule("Program",
            ["Option Explicit", "Public Sub Main()", "    Dim c As New Cell, o As Object", "    Set o = New Collection", .. body, "End Sub"]);
        var model = await ModuleWorkspace.ModelAsync([("Cell", ModuleWorkspace.ClassModule("Cell", cell))], program);
        return [.. model.CompileErrors.Select(error => error.ErrorId)];
    }

    // MS-VBAL §5.4.3.8, RD-VBAL §5.3.1.1: a Let of a property whose Property Let is Private to its class is "Method or data member not found" in the class's
    // own project (MS-VBA, observed in Excel).
    [TestMethod]
    [TestCategory("MS-VBAL 5.4.3.8 Let Statement")]
    [DataRow(new[] { "    c.Value = 5" }, DisplayName = "through a variable")]
    [DataRow(new[] { "    With c", "        .Value = 5", "    End With" }, DisplayName = "in a With block")]
    public async Task ALetBoundEarly_OfAPropertyWhosePropertyLetIsPrivate_IsMemberNotFound(string[] body)
    {
        var errors = await ErrorIdsOfAsync(LongValue("Private Property Let Value(ByVal v As Long)", "End Property"), body);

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
            "Private Property Let Value(ByVal v As Long)", "End Property", "Public Sub Go(ByVal other As Cell)", $"    {statement}", "End Sub"));

        CollectionAssert.AreEqual(isRefused ? [(int)VBCompileErrorId.MethodOrDataMemberNotFound] : Array.Empty<int>(), errors);
    }

    // MS-VBAL §5.4.3.8: a property with no Property Let is read-only, whatever Private Property Let the class has of another name. A control.
    [TestMethod]
    [TestCategory("MS-VBAL 5.4.3.8 Let Statement")]
    [DataRow(new string[0], DisplayName = "a Get only")]
    [DataRow(new[] { "Private Property Let Other(ByVal v As Long)", "End Property" }, DisplayName = "a Private Let of another property")]
    public async Task ALetBoundEarly_OfAPropertyWithNoPropertyLet_IsReadOnly(string[] more)
    {
        var errors = await ErrorIdsOfAsync(LongValue(more), "    c.Value = 5");

        CollectionAssert.AreEqual(new[] { (int)VBCompileErrorId.CantAssignToReadOnlyProperty }, errors);
    }

    // MS-VBAL §5.4.3.9: a Set of a property whose Property Set is Private is an invalid use of the property. A control: only a Let's error follows a Private
    // accessor.
    [TestMethod]
    [TestCategory("MS-VBAL 5.4.3.9 Set Statement")]
    public async Task ASetBoundEarly_OfAPropertyWhosePropertySetIsPrivate_IsAnInvalidUseOfProperty()
    {
        var errors = await ErrorIdsOfAsync(LongValue("Private Property Set Value(ByVal v As Object)", "End Property"), "    Set c.Value = o");

        CollectionAssert.AreEqual(new[] { (int)VBCompileErrorId.InvalidUseOfProperty }, errors);
    }
}
