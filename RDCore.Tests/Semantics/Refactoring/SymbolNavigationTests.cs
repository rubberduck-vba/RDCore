using RDCore.LanguageServer.Services.Refactoring;
using RDCore.LanguageServer.Symbols;
using RDCore.Parsing;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Semantics.Refactoring;
using RDCore.Symbols;
using RDCore.Runtime.LanguageCore.Refactoring;

namespace RDCore.Tests.Semantics.Refactoring;

/// <summary>
/// A navigation from a name leads to where its symbol is defined (<strong>LSP 3.17</strong> §Goto Definition Request): in any module of the workspace, the name
/// bound as a rename binds it.
/// </summary>
[TestClass]
public sealed class SymbolNavigationTests
{
    private static readonly Uri Root = new("file://rdcore-test");

    private static readonly string Class1 = Lines(
        "VERSION 1.0 CLASS",
        "BEGIN",
        "  MultiUse = -1  'True",
        "END",
        "Attribute VB_Name = \"Class1\"",
        "Option Explicit",
        "Private mValue As String",
        "Public Property Get Value() As String",
        "    Value = mValue",
        "End Property",
        "Public Property Let Value(ByVal v As String)",
        "    mValue = v",
        "End Property");

    private static readonly string Helpers = Module("Helpers",
        "Option Explicit",
        "Public Total As Long",
        "Public Sub Add(ByVal amount As Long)",
        "    Total = Total + amount",
        "End Sub");

    private static readonly string Program = Module("Program",
        "Option Explicit",
        "Public Sub Main()",
        "    Dim count As Long",
        "    count = 1",
        "    Add count",
        "    Debug.Print Total",
        "    Dim c As Class1",
        "    Set c = New Class1",
        "    c.Value = \"x\"",
        "    Debug.Print c.Value",
        "    Dim o As Object",
        "    o.Value = 1",
        "    MsgBox Total",
        "End Sub");

    private static string Lines(params string[] lines) => string.Join("\r\n", lines) + "\r\n";

    private static string Module(string name, params string[] lines) => Lines([$"Attribute VB_Name = \"{name}\"", .. lines]);

    // the workspace of the modules, by name: a .cls when the source is a class's.
    private static RenameContext Compose(params (string Name, string Source)[] modules)
    {
        var parsed = modules.Select(module =>
        {
            var isClass = module.Source.StartsWith("VERSION", StringComparison.Ordinal);
            var parse = new ModuleParser().Parse(new Uri($"file:///c:/ws/{module.Name}{(isClass ? ".cls" : ".bas")}"), module.Source);
            Assert.IsTrue(parse.IsSuccess, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));
            return (Uri: ModuleUri(module.Name), Type: isClass ? ModuleType.ClassModule : ModuleType.StdModule, Parse: parse, module.Source);
        }).ToList();

        var composition = WorkspaceSymbolResolver.ComposeWithScopes(Root, [.. parsed.Select(module => (module.Uri, module.Type, module.Parse))], new IntrinsicSymbolResolver(), true);
        return new RenameContext(composition.Resolver, composition.ScopeTree, [.. parsed.Select(module => new RenameModule(module.Uri, module.Parse.SyntaxTree!, module.Source))]);
    }

    private static RenameContext Workspace() => Compose(("Class1", Class1), ("Helpers", Helpers), ("Program", Program));

    private static Uri ModuleUri(string name) => new UriBuilder(Root) { Fragment = name }.Uri;

    // the position of the `occurrence`th `text` on the first line that has `line`, in the module.
    private static SourcePosition At(RenameContext context, string module, string line, string text, int occurrence = 1)
    {
        var lines = Source(context, module);
        var index = Array.FindIndex(lines, candidate => candidate.Contains(line, StringComparison.Ordinal));
        Assert.IsTrue(index >= 0, $"no line has '{line}'");
        var character = -1;
        for (var found = 0; found < occurrence; found++)
        {
            character = lines[index].IndexOf(text, character + 1, StringComparison.Ordinal);
        }

        Assert.IsTrue(character >= 0, $"'{line}' has no {occurrence} '{text}'");
        return new SourcePosition(index, character + 1);
    }

    private static string[] Source(RenameContext context, string module)
        => context.Modules.Single(candidate => candidate.Module.Fragment == "#" + module).Source.Split("\r\n");

    // what the site selects, as it is written in the module that declares it.
    private static string Selected(RenameContext context, SymbolSite site)
    {
        var line = Source(context, site.Module.Fragment.TrimStart('#'))[site.SelectionRange.Start.Line];
        return line[site.SelectionRange.Start.Character..site.SelectionRange.End.Character];
    }

    private static SymbolSite SingleSite(RenameContext context, string module, string line, string text, int occurrence = 1)
    {
        var target = SymbolNavigation.DefinitionsAt(context, ModuleUri(module), At(context, module, line, text, occurrence));
        Assert.IsNotNull(target, $"'{text}' on '{line}' leads nowhere");
        return target.Sites.Single();
    }

    [TestMethod]
    public void ALocalVariable_IsDefinedByItsDim()
    {
        var context = Workspace();
        var site = SingleSite(context, "Program", "count = 1", "count");

        Assert.AreEqual("#Program", site.Module.Fragment);
        Assert.AreEqual(At(context, "Program", "Dim count", "count").Line, site.SelectionRange.Start.Line);
        Assert.AreEqual("count", Selected(context, site));
    }

    [TestMethod]
    public void AProcedureOfAnotherModule_IsDefinedThere_FromItsFirstLineToItsEnd()
    {
        var context = Workspace();
        var site = SingleSite(context, "Program", "Add count", "Add");

        Assert.AreEqual("#Helpers", site.Module.Fragment);
        Assert.AreEqual("Add", Selected(context, site));
        var lines = Source(context, "Helpers");
        Assert.StartsWith("Public Sub Add", lines[site.Range.Start.Line]);
        Assert.AreEqual("End Sub", lines[site.Range.End.Line].Trim());
    }

    [TestMethod]
    public void AVariableOfAnotherModule_IsDefinedThere()
    {
        var context = Workspace();
        var site = SingleSite(context, "Program", "Debug.Print Total", "Total");

        Assert.AreEqual("#Helpers", site.Module.Fragment);
        Assert.AreEqual("Total", Selected(context, site));
    }

    // MS-VBAL §5.6.12: the Enum, and its module, qualify a member of it.
    [TestMethod]
    [DataRow("Debug.Print Color.Red", DisplayName = "after its Enum")]
    [DataRow("Debug.Print Paints.Color.Red", DisplayName = "after its module and its Enum")]
    public void AMemberOfAnEnum_IsDefinedInTheEnum_HoweverItIsQualified(string line)
    {
        var context = Compose(
            ("Paints", Module("Paints", "Public Enum Color", "    Red", "End Enum")),
            ("Main", Module("Main", "Public Sub One()", $"    {line}", "End Sub")));

        var site = SingleSite(context, "Main", line, "Red");

        Assert.AreEqual("#Paints", site.Module.Fragment);
        Assert.AreEqual(At(context, "Paints", "    Red", "Red").Line, site.SelectionRange.Start.Line);
    }

    [TestMethod]
    public void AParameter_IsDefinedInTheSignature()
    {
        var context = Workspace();
        var site = SingleSite(context, "Helpers", "Total = Total + amount", "amount");

        Assert.AreEqual(At(context, "Helpers", "Public Sub Add", "amount").Line, site.SelectionRange.Start.Line);
        Assert.AreEqual("amount", Selected(context, site));
    }

    // a property is defined by each of its procedures: what an access calls is not known from the name alone.
    [TestMethod]
    [DataRow("c.Value = \"x\"", DisplayName = "assigned")]
    [DataRow("Debug.Print c.Value", DisplayName = "read")]
    public void APropertyOfAClass_IsDefinedByEachOfItsProcedures(string line)
    {
        var context = Workspace();
        var target = SymbolNavigation.DefinitionsAt(context, ModuleUri("Program"), At(context, "Program", line, "Value"));

        Assert.IsNotNull(target);
        Assert.IsTrue(target.Sites.All(site => site.Module.Fragment == "#Class1"));
        CollectionAssert.AreEqual(new[] { "Public Property Get Value() As String", "Public Property Let Value(ByVal v As String)" },
            target.Sites.Select(site => Source(context, "Class1")[site.Range.Start.Line]).ToArray());
        Assert.IsTrue(target.Sites.All(site => Selected(context, site) == "Value"));
    }

    [TestMethod]
    [DataRow("Dim c As Class1", DisplayName = "a declared type")]
    [DataRow("Set c = New Class1", DisplayName = "a New")]
    public void AClass_IsDefinedByItsModule(string line)
    {
        var context = Workspace();
        var site = SingleSite(context, "Program", line, "Class1");

        Assert.AreEqual("#Class1", site.Module.Fragment);
        Assert.AreEqual(default, site.SelectionRange.Start);
    }

    [TestMethod]
    public void ADeclaration_IsItsOwnDefinition()
    {
        var context = Workspace();
        var site = SingleSite(context, "Program", "Dim count", "count");

        Assert.AreEqual(At(context, "Program", "Dim count", "count").Line, site.SelectionRange.Start.Line);
    }

    [TestMethod]
    public void TheNavigation_StartsFromTheNameAsItIsWritten()
    {
        var context = Workspace();
        var position = At(context, "Program", "Debug.Print Total", "Total");
        var target = SymbolNavigation.DefinitionsAt(context, ModuleUri("Program"), position)!;

        Assert.AreEqual(new SourceRange(position.Line, position.Character - 1, position.Line, position.Character + 4), target.Origin);
    }

    // a member accessed late-bound is not known to be any symbol's.
    [TestMethod]
    public void ALateBoundMember_LeadsNowhere()
    {
        var context = Workspace();

        Assert.IsNull(SymbolNavigation.DefinitionsAt(context, ModuleUri("Program"), At(context, "Program", "o.Value = 1", "Value")));
    }

    [TestMethod]
    public void AMemberOfTheLibrary_IsNoPlaceOfTheWorkspace()
    {
        var context = Workspace();
        var target = SymbolNavigation.DefinitionsAt(context, ModuleUri("Program"), At(context, "Program", "MsgBox Total", "MsgBox"));

        Assert.IsEmpty(target?.Sites ?? []);
    }

    [TestMethod]
    public void NoName_LeadsNowhere()
    {
        var context = Workspace();

        Assert.IsNull(SymbolNavigation.DefinitionsAt(context, ModuleUri("Program"), At(context, "Program", "count = 1", "=")));
    }

    // MS-VBAL 3.4: a name declared in each branch of an #If is defined by each branch the precompiler has not excluded.
    [TestMethod]
    public void ANameDeclaredInEachBranchOfAnIf_IsDefinedByEach()
    {
        var context = Compose(("Module1", Module("Module1",
            "#If VBA7 Then",
            "Private Value As LongPtr",
            "#Else",
            "Private Value As Long",
            "#End If",
            "Public Sub Main()",
            "    Value = 1",
            "End Sub")));

        var target = SymbolNavigation.DefinitionsAt(context, ModuleUri("Module1"), At(context, "Module1", "    Value = 1", "Value"));

        Assert.IsNotNull(target);
        CollectionAssert.AreEqual(new[] { 2, 4 }, target.Sites.Select(site => site.SelectionRange.Start.Line).ToArray());
    }

    // --- textDocument/declaration: the one place that declares the symbol, the same whichever branch is compiled ---

    [TestMethod]
    public void ANameDeclaredInEachBranchOfAnIf_IsDeclaredByTheFirst()
    {
        var context = Compose(("Module1", Module("Module1",
            "#If VBA7 Then",
            "Private Value As LongPtr",
            "#Else",
            "Private Value As Long",
            "#End If",
            "Public Sub Main()",
            "    Value = 1",
            "End Sub")));

        var target = SymbolNavigation.DeclarationAt(context, ModuleUri("Module1"), At(context, "Module1", "    Value = 1", "Value"));

        Assert.IsNotNull(target);
        Assert.AreEqual(2, target.Sites.Single().SelectionRange.Start.Line);
    }

    [TestMethod]
    public void AProperty_IsDeclaredByItsFirstProcedure()
    {
        var context = Workspace();
        var site = SymbolNavigation.DeclarationAt(context, ModuleUri("Program"), At(context, "Program", "c.Value = \"x\"", "Value"))!.Sites.Single();

        Assert.AreEqual("#Class1", site.Module.Fragment);
        Assert.AreEqual("Public Property Get Value() As String", Source(context, "Class1")[site.Range.Start.Line]);
        Assert.AreEqual("Value", Selected(context, site));
    }

    [TestMethod]
    [DataRow("count = 1", "count", "Program", DisplayName = "a local")]
    [DataRow("Add count", "Add", "Helpers", DisplayName = "a procedure")]
    [DataRow("Dim c As Class1", "Class1", "Class1", DisplayName = "a class")]
    public void ASymbolDeclaredOnce_IsDeclaredWhereItIsDefined(string line, string text, string module)
    {
        var context = Workspace();
        var position = At(context, "Program", line, text);
        var declaration = SymbolNavigation.DeclarationAt(context, ModuleUri("Program"), position)!;
        var definition = SymbolNavigation.DefinitionsAt(context, ModuleUri("Program"), position)!;

        Assert.AreEqual("#" + module, declaration.Sites.Single().Module.Fragment);
        Assert.AreEqual(definition.Sites.Single(), declaration.Sites.Single());
        Assert.AreEqual(definition.Origin, declaration.Origin);
    }

    [TestMethod]
    public void AMemberOfTheLibrary_IsDeclaredNowhereInTheWorkspace()
    {
        var context = Workspace();

        Assert.IsEmpty(SymbolNavigation.DeclarationAt(context, ModuleUri("Program"), At(context, "Program", "MsgBox Total", "MsgBox"))?.Sites ?? []);
        Assert.IsNull(SymbolNavigation.DeclarationAt(context, ModuleUri("Program"), At(context, "Program", "o.Value = 1", "Value")));
    }

    // --- textDocument/references: every name that refers to the symbol, in every module ---

    // each site of a reference, as module:line, in the order answered.
    private static string[] Referenced(RenameContext context, SymbolNavigationTarget? target)
    {
        Assert.IsNotNull(target);
        Assert.IsTrue(target.Sites.All(site => site.Range == site.SelectionRange && Selected(context, site).Length > 0), "a reference is the name");
        return [.. target.Sites.Select(site => $"{site.Module.Fragment.TrimStart('#')}:{Source(context, site.Module.Fragment.TrimStart('#'))[site.Range.Start.Line].Trim()}")];
    }

    [TestMethod]
    public void AVariableOfAModule_IsReferredTo_InEveryModule()
    {
        var context = Workspace();
        var position = At(context, "Program", "Debug.Print Total", "Total");

        CollectionAssert.AreEqual(new[]
        {
            "Helpers:Public Total As Long", "Helpers:Total = Total + amount", "Helpers:Total = Total + amount",
            "Program:Debug.Print Total", "Program:MsgBox Total",
        }, Referenced(context, SymbolNavigation.ReferencesAt(context, ModuleUri("Program"), position)));

        Assert.HasCount(4, SymbolNavigation.ReferencesAt(context, ModuleUri("Program"), position, includeDeclaration: false)!.Sites);
    }

    // MS-VBAL §5.6.7, §5.6.8: New and TypeOf ... Is name a type, whatever variable has its name.
    [TestMethod]
    public void AClass_IsDefinedAndReferredTo_WhereItIsNamed_AndNotWhereAVariableOfItsNameIs()
    {
        var context = Compose(("Class1", Class1), ("Main", Module("Main",
            "Public Sub Main(ByVal x As Object)",
            "    Dim Class1 As Object",
            "    Set Class1 = New Class1",
            "    If TypeOf x Is Class1 Then Class1.Value = 1",
            "End Sub")));
        var main = ModuleUri("Main");

        Assert.AreEqual("#Class1", SingleSite(context, "Main", "Set Class1", "Class1", occurrence: 2).Module.Fragment);
        Assert.AreEqual("#Class1", SingleSite(context, "Main", "If TypeOf", "Class1").Module.Fragment);
        Assert.AreEqual("#Main", SingleSite(context, "Main", "Set Class1", "Class1").Module.Fragment);

        CollectionAssert.AreEqual(new[] { "Main:Set Class1 = New Class1", "Main:If TypeOf x Is Class1 Then Class1.Value = 1" },
            Referenced(context, SymbolNavigation.ReferencesAt(context, main, At(context, "Main", "Set Class1", "Class1", 2), includeDeclaration: false)));
        CollectionAssert.AreEqual(new[] { "Main:Set Class1 = New Class1", "Main:If TypeOf x Is Class1 Then Class1.Value = 1" },
            Referenced(context, SymbolNavigation.ReferencesAt(context, main, At(context, "Main", "Set Class1", "Class1"), includeDeclaration: false)));
    }

    // MS-VBAL §2.1: nothing declares an intrinsic type, and no rename changes its name.
    [TestMethod]
    public void AnIntrinsicType_HasNoReferences()
    {
        var context = Workspace();
        var (program, position) = (ModuleUri("Program"), At(context, "Program", "Dim count As Long", "Long"));

        Assert.IsEmpty(SymbolNavigation.ReferencesAt(context, program, position)!.Sites);
        Assert.IsEmpty(SymbolNavigation.OccurrencesAt(context, program, position)!.Sites);
    }

    // a bound of a declared array is an expression of the tree like any other (SyntaxNodeWalk): the constant it names is referred to there.
    [TestMethod]
    public void AConstant_IsReferredTo_InTheBoundsOfTheArraysDeclaredWithIt()
    {
        var context = Compose(("Sizes", Module("Sizes",
            "Option Explicit",
            "Private Const Size As Long = 3",
            "Private Type Grid",
            "    Cells(1 To Size) As Long",
            "End Type",
            "Private Rows(Size) As Long",
            "Public Sub Main()",
            "    Dim Columns(0 To Size - 1, 2) As Long",
            "End Sub")));

        CollectionAssert.AreEqual(new[]
        {
            "Sizes:Private Const Size As Long = 3", "Sizes:Cells(1 To Size) As Long", "Sizes:Private Rows(Size) As Long", "Sizes:Dim Columns(0 To Size - 1, 2) As Long",
        }, Referenced(context, SymbolNavigation.ReferencesAt(context, ModuleUri("Sizes"), At(context, "Sizes", "Const Size", "Size"))));
    }

    // MS-VBAL §3.3.5.3: a foreign name may have a dot, as the address of a symbol has between two names.
    [TestMethod]
    [DataRow("Public Enum E|[1.5 mm] = 1|End Enum|Public Sub Run()|Debug.Print [1.5 mm]|Debug.Print E.[1.5 mm]|End Sub", DisplayName = "an Enum's constant")]
    [DataRow("Private [1.5 mm] As Long|Public Sub Run()|[1.5 mm] = 1|Debug.Print [1.5 mm]|End Sub", DisplayName = "a field")]
    [DataRow("Public Sub Run()|Dim [1.5 mm] As Long|[1.5 mm] = 1|Debug.Print [1.5 mm]|End Sub", DisplayName = "a local")]
    [DataRow("Private Const [1.5 mm] = 2|Public Sub Run()|Debug.Print [1.5 mm]|Debug.Print -[1.5 mm]|End Sub", DisplayName = "a Const")]
    public void ANameWithADot_IsReferredTo_WhereItIsWritten(string lines)
    {
        var source = Module("Main", lines.Split('|'));
        var context = Compose(("Main", source));
        var written = source.Split("\r\n").Where(line => line.Contains("1.5 mm", StringComparison.Ordinal)).ToArray();

        Assert.HasCount(3, written);
        foreach (var line in written)
        {
            CollectionAssert.AreEqual(written.Select(each => $"Main:{each}").ToArray(),
                Referenced(context, SymbolNavigation.ReferencesAt(context, ModuleUri("Main"), At(context, "Main", line, "1.5 mm"))), $"from '{line}'");
        }
    }

    [TestMethod]
    public void ALocal_IsReferredTo_InItsProcedure()
        => CollectionAssert.AreEqual(new[] { "Program:Dim count As Long", "Program:count = 1", "Program:Add count" },
            Referenced(Workspace(), SymbolNavigation.ReferencesAt(Workspace(), ModuleUri("Program"), At(Workspace(), "Program", "count = 1", "count"))));

    // each procedure of a property is referred to by the names that call it; a member accessed late-bound is not known to be it.
    [TestMethod]
    public void AnAssignmentOfAProperty_RefersToItsLet_AndNotByALateBoundOne()
    {
        var context = Workspace();

        CollectionAssert.AreEqual(new[] { "Class1:Public Property Let Value(ByVal v As String)", "Program:c.Value = \"x\"" },
            Referenced(context, SymbolNavigation.ReferencesAt(context, ModuleUri("Program"), At(context, "Program", "c.Value = \"x\"", "Value"))));
    }

    [TestMethod]
    public void AReadOfAProperty_RefersToItsGet_AsTheResultItsGetAssignsDoes()
    {
        var context = Workspace();

        CollectionAssert.AreEqual(new[] { "Class1:Public Property Get Value() As String", "Class1:Value = mValue", "Program:Debug.Print c.Value" },
            Referenced(context, SymbolNavigation.ReferencesAt(context, ModuleUri("Program"), At(context, "Program", "Debug.Print c.Value", "Value"))));
        CollectionAssert.AreEqual(new[] { "Class1:Value = mValue", "Program:Debug.Print c.Value" },
            Referenced(context, SymbolNavigation.ReferencesAt(context, ModuleUri("Class1"), At(context, "Class1", "Property Get Value", "Value"), includeDeclaration: false)),
            "from the name the Get declares");
    }

    [TestMethod]
    public void EveryNameOfAProperty_IsWhatARenameRenames_WhicheverProcedureItCalls()
    {
        var context = Workspace();

        CollectionAssert.AreEqual(new[]
        {
            "Class1:Public Property Get Value() As String", "Class1:Value = mValue", "Class1:Public Property Let Value(ByVal v As String)",
            "Program:c.Value = \"x\"", "Program:Debug.Print c.Value",
        }, Referenced(context, SymbolNavigation.OccurrencesAt(context, ModuleUri("Program"), At(context, "Program", "c.Value = \"x\"", "Value"))));
    }

    [TestMethod]
    public void ASetAssignmentOfAProperty_RefersToItsSet_ALetAssignmentToItsLet()
    {
        var bag = Lines(
            "VERSION 1.0 CLASS",
            "BEGIN",
            "  MultiUse = -1  'True",
            "END",
            "Attribute VB_Name = \"Bag\"",
            "Option Explicit",
            "Private mItem As Variant",
            "Public Property Get Item() As Variant",
            "    Item = mItem",
            "End Property",
            "Public Property Let Item(ByVal v As Variant)",
            "    mItem = v",
            "End Property",
            "Public Property Set Item(ByVal v As Object)",
            "    Set mItem = v",
            "End Property");
        var user = Module("User",
            "Option Explicit",
            "Public Sub Use(ByVal b As Bag)",
            "    b.Item = 1",
            "    Set b.Item = Nothing",
            "    Set b.Item = b",
            "    Debug.Print b.Item",
            "End Sub");
        var context = Compose(("Bag", bag), ("User", user));
        string[] Of(string line) => Referenced(context, SymbolNavigation.ReferencesAt(context, ModuleUri("Bag"), At(context, "Bag", line, "Item"), includeDeclaration: false));

        CollectionAssert.AreEqual(new[] { "Bag:Item = mItem", "User:Debug.Print b.Item" }, Of("Property Get Item"), "the result the Get assigns, and its read");
        CollectionAssert.AreEqual(new[] { "User:b.Item = 1" }, Of("Property Let Item"));
        CollectionAssert.AreEqual(new[] { "User:Set b.Item = Nothing", "User:Set b.Item = b" }, Of("Property Set Item"));
    }

    [TestMethod]
    public void TheResultAFunctionAssigns_IsAReferenceOfIt_AsACallOfItIs()
    {
        var context = Compose(("Maths", Module("Maths",
            "Option Explicit",
            "Public Function Twice(ByVal n As Long) As Long",
            "    Twice = n * 2",
            "End Function",
            "Public Sub Use()",
            "    Debug.Print Twice(2)",
            "End Sub")));

        CollectionAssert.AreEqual(new[] { "Maths:Twice = n * 2", "Maths:Debug.Print Twice(2)" },
            Referenced(context, SymbolNavigation.ReferencesAt(context, ModuleUri("Maths"), At(context, "Maths", "Function Twice", "Twice"), includeDeclaration: false)));
    }

    // MS-VBAL §5.6.2.1: a name that refers to the enclosing function evaluates to its return value; with an argument list, it calls the function again. Either
    // way it is the function's name, which a rename renames: each is a reference of the function.
    [TestMethod]
    public void TheResultAFunctionReads_AndARecursiveCall_AreReferencesOfIt()
    {
        var context = Compose(("Maths", Module("Maths",
            "Option Explicit",
            "Public Function Fact(ByVal n As Long) As Long",
            "    If n <= 1 Then",
            "        Fact = 1",
            "    Else",
            "        Fact = n * Fact(n - 1)",
            "    End If",
            "End Function",
            "Public Function Counter() As Long",
            "    Counter = Counter + 1",
            "    Debug.Print Counter",
            "End Function")));
        string[] Of(string line, string name) => Referenced(context,
            SymbolNavigation.ReferencesAt(context, ModuleUri("Maths"), At(context, "Maths", line, name), includeDeclaration: false));

        CollectionAssert.AreEqual(new[] { "Maths:Fact = 1", "Maths:Fact = n * Fact(n - 1)", "Maths:Fact = n * Fact(n - 1)" }, Of("Function Fact", "Fact"),
            "the result it assigns, and the recursive call");
        CollectionAssert.AreEqual(new[] { "Maths:Counter = Counter + 1", "Maths:Counter = Counter + 1", "Maths:Debug.Print Counter" },
            Of("Function Counter", "Counter"), "what its body assigns and reads");
        CollectionAssert.AreEqual(new[]
        {
            "Maths:Public Function Counter() As Long", "Maths:Counter = Counter + 1", "Maths:Counter = Counter + 1", "Maths:Debug.Print Counter",
        }, Referenced(context, SymbolNavigation.OccurrencesAt(context, ModuleUri("Maths"), At(context, "Maths", "Function Counter", "Counter"))),
            "a rename renames the result too");
    }

    // MS-VBAL §5.4.2.1: a call statement calls the function its name refers to, whether it is written with the Call keyword or not, with arguments or not.
    [TestMethod]
    public void ACallStatementOfTheEnclosingFunction_IsAReferenceOfIt()
    {
        var context = Compose(("Maths", Module("Maths",
            "Option Explicit",
            "Public Function Loop1(Optional ByVal n As Long) As Long",
            "    If n > 0 Then",
            "        Loop1 n - 1",
            "        Loop1",
            "        Call Loop1(n - 1)",
            "    End If",
            "    Loop1 = n",
            "End Function")));

        CollectionAssert.AreEqual(new[] { "Maths:Loop1 n - 1", "Maths:Loop1", "Maths:Call Loop1(n - 1)", "Maths:Loop1 = n" }, Referenced(context,
            SymbolNavigation.ReferencesAt(context, ModuleUri("Maths"), At(context, "Maths", "Function Loop1", "Loop1"), includeDeclaration: false)));
    }

    [TestMethod]
    public void TheCounterOfALoop_IsReferredTo_ByTheNextThatNamesIt()
    {
        var context = Compose(("Loops", Module("Loops",
            "Public Sub Spin(ByVal items As Collection)",
            "    Dim index As Long",
            "    For index = 1 To 3",
            "    Next index",
            "    Dim entry As Variant",
            "    For Each entry In items",
            "    Next entry",
            "End Sub")));

        CollectionAssert.AreEqual(new[] { "Loops:For index = 1 To 3", "Loops:Next index" },
            Referenced(context, SymbolNavigation.ReferencesAt(context, ModuleUri("Loops"), At(context, "Loops", "Dim index", "index"), includeDeclaration: false)));
        CollectionAssert.AreEqual(new[] { "Loops:Dim entry As Variant", "Loops:For Each entry In items", "Loops:Next entry" },
            Referenced(context, SymbolNavigation.OccurrencesAt(context, ModuleUri("Loops"), At(context, "Loops", "Next entry", "entry"))),
            "what a highlight from the Next shows");
    }

    [TestMethod]
    public void ANameWrittenInBrackets_IsReferredToWithThem()
    {
        var context = Compose(("Main", Module("Main", "Public Sub Run()", "    Dim Moved As Long", "    [Moved] = 1", "End Sub")));

        var target = SymbolNavigation.OccurrencesAt(context, ModuleUri("Main"), At(context, "Main", "Dim Moved", "Moved"));

        Assert.IsNotNull(target);
        CollectionAssert.AreEqual(new[] { "Moved", "[Moved]" }, target.Sites.Select(site => Selected(context, site)).ToArray());
    }

    [TestMethod]
    public void AClass_IsReferredTo_WhereATypeNamesIt()
    {
        var context = Workspace();

        CollectionAssert.AreEqual(new[] { "Class1:Attribute VB_Name = \"Class1\"", "Program:Dim c As Class1", "Program:Set c = New Class1" },
            Referenced(context, SymbolNavigation.ReferencesAt(context, ModuleUri("Program"), At(context, "Program", "Dim c As Class1", "Class1"))));
    }

    [TestMethod]
    public void AClass_IsReferredTo_FromItsVBName_AsFromAUse()
    {
        var context = Workspace();
        var (module, name) = (ModuleUri("Class1"), At(context, "Class1", "VB_Name", "Class1"));

        CollectionAssert.AreEqual(new[] { "Class1:Attribute VB_Name = \"Class1\"", "Program:Dim c As Class1", "Program:Set c = New Class1" },
            Referenced(context, SymbolNavigation.ReferencesAt(context, module, name)));
        CollectionAssert.AreEqual(new[] { "Program:Dim c As Class1", "Program:Set c = New Class1" },
            Referenced(context, SymbolNavigation.ReferencesAt(context, module, name, includeDeclaration: false)));
    }

    [TestMethod]
    public void ALateBoundMember_HasNoReferences()
        => Assert.IsNull(SymbolNavigation.ReferencesAt(Workspace(), ModuleUri("Program"), At(Workspace(), "Program", "o.Value = 1", "Value")));

    // a class whose event has the name of a Sub of the class, of a local and of a parameter, and of another class.
    private static RenameContext Raising() => Compose(
        ("Spinner", Lines(
            "VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", "Attribute VB_Name = \"Spinner\"",
            "Public Event Changed(ByVal amount As Long)",
            "Public Sub Changed()",
            "End Sub",
            "Public Sub Go(ByVal n As Long)",
            "    Changed",
            "    RaiseEvent Changed(n)",
            "End Sub",
            "Public Sub Local()",
            "    Dim Changed As Long",
            "    RaiseEvent changed(Changed + 1)",
            "End Sub",
            "Public Sub Given(ByVal Changed As Long)",
            "    If Changed > 1 Then RaiseEvent [Changed](2)",
            "End Sub")),
        ("Changed", Lines(
            "VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", "Attribute VB_Name = \"Changed\"",
            "Public Event Changed()",
            "Public Sub Go()",
            "    RaiseEvent Changed",
            "End Sub")));

    private static readonly string[] Raises = ["Spinner:RaiseEvent Changed(n)", "Spinner:RaiseEvent changed(Changed + 1)", "Spinner:If Changed > 1 Then RaiseEvent [Changed](2)"];

    // MS-VBAL §5.4.2.20: whatever else has the event's name where it is raised.
    [TestMethod]
    [DataRow("RaiseEvent Changed(n)", "Changed", DisplayName = "a Sub of the class has the event's name")]
    [DataRow("RaiseEvent changed", "changed", DisplayName = "a local has the event's name")]
    [DataRow("RaiseEvent [Changed]", "[Changed", DisplayName = "a parameter has the event's name")]
    public void ARaiseEvent_NamesTheEventOfItsClass(string line, string text)
    {
        var context = Raising();
        var at = At(context, "Spinner", line, text);

        var definition = SymbolNavigation.DefinitionsAt(context, ModuleUri("Spinner"), at);
        Assert.AreEqual(At(context, "Spinner", "Public Event Changed", "Changed").Line, definition?.Sites.Single().SelectionRange.Start.Line, "the event is found");
        CollectionAssert.AreEqual(Raises, Referenced(context, SymbolNavigation.ReferencesAt(context, ModuleUri("Spinner"), at, includeDeclaration: false)));
    }

    [TestMethod]
    public void AnEvent_IsReferredToWhereItsClassRaisesIt_AsItsLensCounts()
    {
        var context = Raising();

        CollectionAssert.AreEqual(Raises, Referenced(context,
            SymbolNavigation.UsersAt(context, ModuleUri("Spinner"), At(context, "Spinner", "Public Event Changed", "Changed"))));
        CollectionAssert.AreEqual(new[] { "Spinner:Changed" }, Referenced(context,
            SymbolNavigation.UsersAt(context, ModuleUri("Spinner"), At(context, "Spinner", "Public Sub Changed", "Changed"))), "the Sub of the same name");
        CollectionAssert.AreEqual(new[] { "Changed:RaiseEvent Changed" }, Referenced(context,
            SymbolNavigation.UsersAt(context, ModuleUri("Changed"), At(context, "Changed", "Public Event Changed", "Changed"))), "the event of another class");
    }

    // a raised name is never a variable's, nor a class's: an event its class does not declare is none.
    [TestMethod]
    [DataRow("Public Sub Go()|    Dim Total As Long|    RaiseEvent Total|End Sub", "Total", DisplayName = "a local's")]
    [DataRow("Public Sub Go()|    RaiseEvent Source|End Sub", "Source", DisplayName = "the class's own")]
    public void ARaiseEvent_OfAnEventItsClassDoesNotDeclare_NamesNothing(string lines, string name)
    {
        var context = Compose(("Source", Lines([
            "VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", "Attribute VB_Name = \"Source\"", .. lines.Split('|')])));

        Assert.IsNull(SymbolNavigation.DefinitionsAt(context, ModuleUri("Source"), At(context, "Source", "RaiseEvent", name)));
    }

    // what an edit may change the meaning of, and is checked for, includes the event.
    [TestMethod]
    public void TheNamesARaiseEventWrites_AreItsEventAndItsArguments()
    {
        var context = Raising();
        var line = At(context, "Spinner", "RaiseEvent Changed(n)", "Changed").Line;

        CollectionAssert.AreEqual(new[] { "Changed", "n" },
            NameOccurrences.NamesIn(context.Modules.Single(module => module.Module.Fragment == "#Spinner"), new SourceRange(line, 0, line + 1, 0)).ToArray());
    }

    // the types of a variable are none of an event's, declared or not.
    [TestMethod]
    public void TheNameARaiseEventWrites_HasNoCandidateTypes()
    {
        var context = Compose(("Source", Lines(
            "VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", "Attribute VB_Name = \"Source\"", "Public Sub Go()", "    Dim Total As Object", "    Set Total = New Source",
            "    RaiseEvent Total", "    RaiseEvent Other(Total)", "End Sub")));
        NameCandidate? Candidates(string line) => NameCandidates.At(context, ModuleUri("Source"), At(context, "Source", line, "Total"), document: null, described: null);

        Assert.IsNotNull(Candidates("Set Total"), "the variable has some");
        Assert.IsNull(Candidates("RaiseEvent Total"));
        Assert.IsNotNull(Candidates("RaiseEvent Other"), "the variable given to an event is the variable");
    }

    // a member is named in its own signature, which its parameter may also name: the name written as the member's is the member, never what its own
    // procedure declares by that name.
    [TestMethod]
    [DataRow("Public Sub Work(ByVal Work As Long)", "", "Debug.Print Work", DisplayName = "a parameter")]
    [DataRow("Public Sub Work()", "Dim Work As Long", "Debug.Print Work", DisplayName = "a local")]
    [DataRow("Public Sub Work()", "Static Work As Long", "Debug.Print Work", DisplayName = "a Static local")]
    [DataRow("Public Sub Work()", "Const Work As Long = 1", "Debug.Print Work", DisplayName = "a local Const")]
    public void AMemberNamedAsItsOwnParameterOrLocal_IsTheMember_AndTheParameterOrLocalIsNot(string header, string declaration, string use)
    {
        var context = Compose(("Named", Module("Named", "Option Explicit", header, declaration, use, "End Sub", "Public Sub Main()", "    Work 1", "End Sub")));
        var declared = declaration.Length > 0 ? declaration : header;

        var member = SymbolNavigation.ReferencesAt(context, ModuleUri("Named"), At(context, "Named", "Sub Work", "Work"));
        CollectionAssert.AreEqual(new[] { "Named:" + header, "Named:Work 1" }, Referenced(context, member), "the member's name leaves its parameter or local alone");

        var inner = SymbolNavigation.ReferencesAt(context, ModuleUri("Named"), At(context, "Named", use, "Work"));
        CollectionAssert.AreEqual(new[] { "Named:" + declared, "Named:" + use }, Referenced(context, inner), "and the parameter or local's leaves the member alone");
    }

    // a Property Let whose value is named as the property: the implementations and lenses of the member are those of the interface's member.
    [TestMethod]
    [DataRow("Property Let", "Private Property Let IShape_Name(ByVal Name As String)", "End Property", DisplayName = "a Property Let")]
    [DataRow("Property Set", "Private Property Set IShape_Name(ByVal Name As Object)", "End Property", DisplayName = "a Property Set")]
    [DataRow("Sub", "Private Sub IShape_Name(ByVal Name As String)", "End Sub", DisplayName = "a Sub")]
    public void AnInterfaceMemberNamedAsItsParameter_HasItsImplementation(string kind, string implementation, string end)
    {
        var type = kind == "Property Set" ? "Object" : "String";
        var context = Compose(
            ("IShape", Lines("VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", "Attribute VB_Name = \"IShape\"", "Option Explicit",
                $"Public {kind} Name(ByVal Name As {type})", end)),
            ("Square", Lines("VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", "Attribute VB_Name = \"Square\"", "Option Explicit",
                "Implements IShape", implementation, end)));

        var implementations = SymbolNavigation.ImplementationsAt(context, ModuleUri("IShape"), At(context, "IShape", $"{kind} Name", "Name"));

        Assert.IsNotNull(implementations);
        Assert.AreEqual("#Square", implementations.Sites.Single().Module.Fragment);
        Assert.IsNotNull(SymbolLenses.ImplementationsOf(context, ModuleUri("IShape"), At(context, "IShape", $"{kind} Name", "Name")));
    }

    // a Function's name is also its result inside its body; that stays the function.
    [TestMethod]
    public void AFunctionWhoseNameIsUsedInItsBody_StaysTheFunction()
    {
        var context = Compose(("Named", Module("Named", "Option Explicit", "Public Function Work() As Long", "    Work = 1", "End Function", "Public Sub Main()",
            "    Debug.Print Work", "End Sub")));

        CollectionAssert.AreEqual(new[] { "Named:Public Function Work() As Long", "Named:Work = 1", "Named:Debug.Print Work" },
            Referenced(context, SymbolNavigation.ReferencesAt(context, ModuleUri("Named"), At(context, "Named", "Function Work", "Work"))));
    }

    // two procedures of one name are a compile error of their own; the editor answers all the same, where both use a name that nothing declares.
    [TestMethod]
    [DataRow(true, "A", DisplayName = "the procedure, under Option Explicit")]
    [DataRow(false, "A", DisplayName = "the procedure")]
    [DataRow(false, "y", DisplayName = "the name of another procedure")]
    public void AProcedureWrittenTwice_IsNavigatedFrom_WithAndWithoutOptionExplicit(bool optionExplicit, string name)
    {
        string[] options = optionExplicit ? ["Option Explicit"] : [];
        var context = Compose(("Twice", Module("Twice",
            [.. options, "Public Sub A()", "    x = 1", "End Sub", "Public Sub A()", "    x = 2", "End Sub", "Public Sub Other()", "    y = 1", "End Sub"])));
        var position = At(context, "Twice", name == "A" ? "Sub A" : "y = 1", name);

        Assert.IsNotNull(SymbolNavigation.DefinitionsAt(context, ModuleUri("Twice"), position));
        Assert.IsNotNull(SymbolNavigation.ReferencesAt(context, ModuleUri("Twice"), position));
        var preparation = SymbolRename.Prepare(context, ModuleUri("Twice"), position);
        Assert.IsTrue(preparation.Target is not null || preparation.Refusal is not null);
    }
}
