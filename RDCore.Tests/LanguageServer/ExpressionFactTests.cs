using RDCore.LanguageServer.Symbols;
using RDCore.Parsing;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using SimpleNameExpressionNode = RDCore.SDK.Model.AST.Expressions.SimpleNameExpressionNode;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Semantics;
using RDCore.SDK.Semantics.Flags;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.Runtime.LanguageCore.Static.Abstract;
using RDCore.SDK.Workspace;
using RDCore.Symbols;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// The static pass says what it found out about each expression of a procedure: what it names, what it is bound to, and how it is written
/// (<strong>MS-VBAL §5.6.1</strong>).
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.6 Expressions")]
public sealed class ExpressionFactTests
{
    private static readonly Uri Root = new("file://rdcore-test");

    private static Uri ModuleUri(string name) => new UriBuilder(Root) { Fragment = name }.Uri;

    private static (Uri Uri, ModuleType ModuleType, ModuleParseResult Parse) Class(string name, params string[] body)
        => (ModuleUri(name), ModuleType.ClassModule, new ModuleParser().Parse(
            new Uri($"file:///c:/ws/{name}.cls"), $"Attribute VB_Name = \"{name}\"\r\n{string.Join("\r\n", body)}\r\n"));

    private static readonly (Uri Uri, ModuleType ModuleType, ModuleParseResult Parse) Widget = Class("Widget", "Public Size As Long");

    private static readonly (Uri Uri, ModuleType ModuleType, ModuleParseResult Parse) Table = Class("Table",
        "Public Property Get Item(ByVal i As Long) As Long", "Attribute Item.VB_UserMemId = 0", "Item = i", "End Property");

    // the model of Main.Run, whose body is `body`, in a module that also has `moduleLevel` declarations.
    private static (ProcedureSemanticModel Model, MemberDeclarationNode Run, WorkspaceComposition Composition) Analyze(
        string[] moduleLevel, string[] body, params (Uri Uri, ModuleType ModuleType, ModuleParseResult Parse)[] modules)
    {
        var main = (ModuleUri("Main"), ModuleType.StdModule, new ModuleParser().Parse(
            new Uri("file:///c:/ws/Main.bas"),
            $"Attribute VB_Name = \"Main\"\r\nOption Explicit\r\n{string.Join("\r\n", moduleLevel)}\r\nSub Run()\r\n{string.Join("\r\n", body)}\r\nEnd Sub\r\n"));
        Assert.IsTrue(main.Item3.IsSuccess, string.Join("; ", main.Item3.SyntaxErrors.Select(error => error.Verbose)));
        var composition = WorkspaceSymbolResolver.ComposeWithScopes(Root, [.. modules, main], new IntrinsicSymbolResolver(), true);

        Assert.IsTrue(composition.ScopeTree.TryGetScope(ModuleUri("Main.Run"), out var scope));
        var run = main.Item3.SyntaxTree!.Children.OfType<MemberDeclarationNode>().Single(member => member.Name == "Run");
        var model = StatementStaticSemanticsEvaluator.Analyze(
            new SemanticId(ModuleUri("Main.Run")), new StatementBlock([.. run.Children]), kind: run.MemberKind,
            context: new StaticEvaluationContext(composition.Resolver, scope));
        return (model, run, composition);
    }

    // the fact of the value of the last assignment of the body.
    private static ExpressionFact LastValue(string[] moduleLevel, string[] body, params (Uri Uri, ModuleType ModuleType, ModuleParseResult Parse)[] modules)
    {
        var (model, run, _) = Analyze(moduleLevel, body, modules);
        Assert.IsTrue(model.IsValid, string.Join("; ", model.CompileErrors.Select(error => error.Verbose)));
        return model.Expressions[run.Children.OfType<AssignmentStatementNode>().Last().Value.Identity];
    }

    [TestMethod]
    public void ALiteral_IsAValue_WrittenAsOne()
    {
        var fact = LastValue([], ["Dim x", "x = 5"]);

        Assert.AreEqual(ExpressionClassification.Value, fact.Classification);
        Assert.AreEqual(ValueExpressionSemanticFlags.Literal, fact.Flags);
        Assert.IsNull(fact.Binding);
        Assert.IsNotNull(fact.DeclaredType);
    }

    [TestMethod]
    public void ALocalVariable_IsAVariable_BoundToItsSymbol()
    {
        var fact = LastValue([], ["Dim x", "Dim n As Long", "x = n"]);

        Assert.AreEqual(ExpressionClassification.Variable, fact.Classification);
        Assert.AreEqual(VBLongType.TypeInfo, fact.DeclaredType);
        Assert.AreEqual(ModuleUri("Main.Run.n").AbsoluteUri, fact.Binding!.Value.Uri.AbsoluteUri, ignoreCase: true);
        Assert.AreEqual((ValueExpressionSemanticFlags)0, fact.Flags);
    }

    [TestMethod]
    public void ANameWrittenInAnotherCaseThanItsDeclaration_IsAFact()
        => Assert.IsTrue(LastValue([], ["Dim x", "Dim Total As Long", "x = TOTAL"]).Flags.HasFlag(ValueExpressionSemanticFlags.CaseMismatch));

    [TestMethod]
    public void ANameWrittenAsItIsDeclared_IsNoMismatch()
        => Assert.IsFalse(LastValue([], ["Dim x", "Dim Total As Long", "x = Total"]).Flags.HasFlag(ValueExpressionSemanticFlags.CaseMismatch));

    // MS-VBAL §5.6.2.1: a property read is its Property Get, whichever of its Let and Get is declared first.
    [TestMethod]
    [DataRow("Public Property Let Value(ByVal v As Long)\r\nEnd Property\r\nPublic Property Get Value() As Long\r\nEnd Property", DisplayName = "Let first")]
    [DataRow("Public Property Get Value() As Long\r\nEnd Property\r\nPublic Property Let Value(ByVal v As Long)\r\nEnd Property", DisplayName = "Get first")]
    public void APropertyRead_IsACallOfItsGet_WhateverTheDeclarationOrder(string members)
    {
        var fact = LastValue([], ["Dim x", "Dim c As New Pair", "x = c.Value"], Class("Pair", members.Split("\r\n")));

        Assert.AreEqual(ExpressionClassification.Property, fact.Classification);
        Assert.IsTrue(fact.Flags.HasFlag(ValueExpressionSemanticFlags.ProcedureCall));
    }

    [TestMethod]
    public void AConstant_IsAConstant()
        => Assert.AreEqual(ExpressionClassification.Constant, LastValue(["Public Const Limit As Long = 9"], ["Dim x", "x = Limit"]).Classification);

    [TestMethod]
    public void AFunctionNamedWithNoArgumentList_IsACall()
    {
        var fact = LastValue(["Public Function F() As Long", "End Function"], ["Dim x", "x = F"]);

        Assert.AreEqual(ExpressionClassification.Function, fact.Classification);
        Assert.IsTrue(fact.Flags.HasFlag(ValueExpressionSemanticFlags.ProcedureCall));
        Assert.IsNotNull(fact.Binding);
    }

    [TestMethod]
    public void AnIndexExpressionOnAFunction_IsACallOfIt()
    {
        var fact = LastValue(["Public Function G(ByVal n As Long) As Long", "End Function"], ["Dim x", "x = G(1)"]);

        Assert.AreEqual(ExpressionClassification.Value, fact.Classification);
        Assert.IsTrue(fact.Flags.HasFlag(ValueExpressionSemanticFlags.ProcedureCall));
        Assert.IsNotNull(fact.Binding);
    }

    [TestMethod]
    public void AMemberOfAClass_IsBoundToTheMember()
    {
        var fact = LastValue([], ["Dim x", "Dim w As Widget", "x = w.Size"], Widget);

        Assert.AreEqual(ExpressionClassification.Variable, fact.Classification);
        Assert.AreEqual(VBLongType.TypeInfo, fact.DeclaredType);
        Assert.IsNotNull(fact.Binding);
    }

    [TestMethod]
    public void AMemberOfAnObjectOfNoParticularClass_IsLateBound()
    {
        var fact = LastValue([], ["Dim x", "Dim o As Object", "x = o.Anything"]);

        Assert.AreEqual(ExpressionClassification.UnboundMember, fact.Classification);
        Assert.IsTrue(fact.Flags.HasFlag(ValueExpressionSemanticFlags.LateBound));
        Assert.IsNull(fact.Binding);
    }

    [TestMethod]
    public void IndexingAnObject_IsACallOfItsDefaultMember()
    {
        var fact = LastValue([], ["Dim x", "Dim t As Table", "x = t(3)"], Table);

        Assert.IsTrue(fact.Flags.HasFlag(ValueExpressionSemanticFlags.DefaultMember));
        Assert.IsNotNull(fact.Binding);
    }

    [TestMethod]
    public void ADictionaryAccess_IsOneAndLateBoundOnAnObject()
    {
        var fact = LastValue([], ["Dim x", "Dim o As Object", "x = o!Name"]);

        Assert.IsTrue(fact.Flags.HasFlag(ValueExpressionSemanticFlags.DictionaryAccess));
        Assert.IsTrue(fact.Flags.HasFlag(ValueExpressionSemanticFlags.LateBound));
    }

    // MS-VBAL §5.6.14: the name after the ! is an argument of the default member, whatever members the class has.
    [TestMethod]
    public void TheKeyOfACollection_IsNoMember()
    {
        var fact = LastValue([], ["Dim x", "Dim k As New Keyed", "x = k!Count"], Class("Keyed",
            "Public Property Get Item(ByVal key As String) As Long", "Attribute Item.VB_UserMemId = 0", "End Property",
            "Public Property Get Count() As Long", "End Property"));

        Assert.IsNull(fact.Binding);
        Assert.AreEqual(ExpressionClassification.Unknown, fact.Classification);
        Assert.AreEqual(ValueExpressionSemanticFlags.DictionaryAccess, fact.Flags);
    }

    [TestMethod]
    [DataRow("Call Work", true)]
    [DataRow("Work", false)]
    public void TheCalleeOfACallStatement_RecordsWhetherTheCallKeywordWasWritten(string statement, bool explicitCall)
    {
        var (model, run, _) = Analyze(["Public Sub Work()", "End Sub"], [statement]);

        var call = run.Children.OfType<CallStatementNode>().Single();
        Assert.AreEqual(explicitCall, model.Expressions[call.Callee.Identity].Flags.HasFlag(ValueExpressionSemanticFlags.ExplicitCallKeyword));
    }

    [TestMethod]
    [DataRow("Public Function Work() As Long", "End Function", "Work", true)]
    [DataRow("Public Function Work(ByVal n As Long) As Long", "End Function", "Work 1", true)]
    [DataRow("Public Function Work(ByVal n As Long) As Long", "End Function", "Call Work(1)", true)]
    [DataRow("Public Property Get Work() As Long", "End Property", "Work", false)]
    [DataRow("Public Sub Work()", "End Sub", "Work", false)]
    [DataRow("Public Sub Work()", "End Sub", "Call Work", false)]
    public void TheCalleeOfACallStatement_RecordsWhetherTheValueItReturnsIsDiscarded(string declaration, string end, string statement, bool discarded)
    {
        var (model, run, _) = Analyze([declaration, end], [statement]);

        var call = run.Children.OfType<CallStatementNode>().Single();
        Assert.AreEqual(discarded, model.Expressions[call.Callee.Identity].Flags.HasFlag(ValueExpressionSemanticFlags.ResultDiscarded));
    }

    [TestMethod]
    [DataRow("x = Len(\"abc\")", true)]
    [DataRow("x = VBA.Strings.Len(\"abc\")", true)]
    [DataRow("x = vbYes", true)]
    [DataRow("x = Work", false)]
    [DataRow("x = Work + 1", false)]
    public void ANameBoundToWhatALibraryDeclares_SaysSo(string assignment, bool library)
        => Assert.AreEqual(library, LastValue(["Public Function Work() As Long", "End Function"], ["Dim x As Long", assignment])
            .Flags.HasFlag(ValueExpressionSemanticFlags.BoundToLibrary));

    [TestMethod]
    public void ALibraryFunctionCalledAsAStatement_IsBoundToTheLibrary_AndDiscardsItsResult()
    {
        var (model, run, _) = Analyze([], ["MsgBox \"hello\""]);

        var flags = model.Expressions[run.Children.OfType<CallStatementNode>().Single().Callee.Identity].Flags;
        Assert.IsTrue(flags.HasFlag(ValueExpressionSemanticFlags.BoundToLibrary));
        Assert.IsTrue(flags.HasFlag(ValueExpressionSemanticFlags.ResultDiscarded));
    }

    [TestMethod]
    public void AFunctionCalledInAnExpression_DoesNotDiscardTheValueItReturns()
        => Assert.IsFalse(LastValue(["Public Function Work() As Long", "End Function"], ["Dim x As Long", "x = Work"])
            .Flags.HasFlag(ValueExpressionSemanticFlags.ResultDiscarded));

    [TestMethod]
    public void AnOperand_HasAFactOfItsOwn()
    {
        var (model, run, _) = Analyze([], ["Dim x", "Dim n As Long", "x = n + 1"]);
        var sum = (RDCore.SDK.Model.AST.Expressions.VBBinaryOperatorExpressionNode)run.Children.OfType<AssignmentStatementNode>().Last().Value;

        Assert.AreEqual(ExpressionClassification.Variable, model.Expressions[sum.Left.Identity].Classification);
        Assert.AreEqual(ExpressionClassification.Value, model.Expressions[sum.Right.Identity].Classification);
        Assert.IsTrue(model.Expressions[sum.Identity].Flags == 0);
    }

    [TestMethod]
    public void AnExpressionThatIsAnError_HasAFactThatSaysSo()
    {
        var (model, run, _) = Analyze([], ["Dim x", "x = Undeclared"]);

        var fact = model.Expressions[run.Children.OfType<AssignmentStatementNode>().Last().Value.Identity];
        Assert.IsNull(fact.DeclaredType);
        Assert.IsNotNull(fact.Error);
    }

    [TestMethod]
    public void WhatIsPrinted_IsAnExpressionLikeAnyOther()
    {
        var (model, _, _) = Analyze([], ["Debug.Print Undeclared"]);

        Assert.IsFalse(model.IsValid, "a name that refers to nothing, in an output list, is as wrong as anywhere else");
    }

    [TestMethod]
    public void WithNoWorkspaceToResolveNamesIn_TheModelHasNoExpressionFacts()
    {
        var parse = new ModuleParser().Parse(new Uri("file:///c:/ws/Main.bas"), "Sub Run()\r\nDim x\r\nx = 5\r\nEnd Sub\r\n");
        var run = parse.SyntaxTree!.Children.OfType<MemberDeclarationNode>().Single();

        var model = StatementStaticSemanticsEvaluator.Analyze(new SemanticId(ModuleUri("Main.Run")), new StatementBlock([.. run.Children]));

        Assert.IsEmpty(model.Expressions);
    }

    // the names of the body's variables that are flagged as written to, in the order they are written.
    private static string[] Written(params string[] body) => WrittenWith([], body);

    private static string[] WrittenWith((Uri Uri, ModuleType ModuleType, ModuleParseResult Parse)[] modules, string[] body)
    {
        var (model, run, _) = Analyze([], body, modules);
        var names = run.Descendants().OfType<SimpleNameExpressionNode>().ToDictionary(name => name.Identity);
        return [.. model.Expressions.Values
            .Where(fact => names.ContainsKey(fact.Node) && fact.Flags.HasFlag(ValueExpressionSemanticFlags.AssignmentTarget))
            .OrderBy(fact => fact.Location.Range.Start)
            .Select(fact => names[fact.Node].IdentifierName)];
    }

    // what a statement writes to is a fact of it, whichever statement it is: the target of an assignment, and of every statement that gives a variable a value.
    [TestMethod]
    [DataRow(new[] { "Dim s As String", "s = \"abc\"" }, new[] { "s" }, DisplayName = "an assignment")]
    [DataRow(new[] { "Dim s As String", "Dim n As Long", "Mid(s, n, 1) = \"x\"" }, new[] { "s" }, DisplayName = "the string a Mid statement replaces a part of, and not its start")]
    [DataRow(new[] { "Dim s As String", "Dim t As String", "Input #1, s, t" }, new[] { "s", "t" }, DisplayName = "the variables of an Input # statement")]
    [DataRow(new[] { "Dim s As String", "Line Input #1, s" }, new[] { "s" }, DisplayName = "the variable of a Line Input # statement")]
    [DataRow(new[] { "Dim s As String", "Dim r As Long", "Get #1, r, s" }, new[] { "s" }, DisplayName = "the variable of a Get # statement, and not its record number")]
    [DataRow(new[] { "Dim s As String", "Get #1, , s" }, new[] { "s" }, DisplayName = "the variable of a Get # statement with no record number")]
    [DataRow(new[] { "Dim a() As Long", "Dim b() As Long", "Erase a, b" }, new[] { "a", "b" }, DisplayName = "the arrays of an Erase statement")]
    public void WhatAStatementWritesTo_IsFlaggedAsAnAssignmentTarget(string[] body, string[] expected)
        => CollectionAssert.AreEqual(expected, Written(body));

    private static readonly (Uri Uri, ModuleType ModuleType, ModuleParseResult Parse) Holder = Class("Holder",
        "Public Property Get Value() As Long", "Attribute Value.VB_UserMemId = 0", "End Property",
        "Public Property Let Value(ByVal v As Long)", "End Property");

    private static readonly (Uri Uri, ModuleType ModuleType, ModuleParseResult Parse) Bag = Class("Bag",
        "Public Property Get Item(ByVal i As Long) As Long", "Attribute Item.VB_UserMemId = 0", "End Property",
        "Public Property Let Item(ByVal i As Long, ByVal v As Long)", "End Property");

    // MS-VBAL §5.4.3.8: a Let-assignment to a variable of a class or Object is a Let-assignment to the default property of the object it holds, which the
    // variable is read for; an argument list given to an object is its default member's (§5.6.13). A Set assigns the variable, and so does a Let of a Variant
    // or of an element of an array of values.
    [TestMethod]
    [DataRow(new[] { "Dim h As New Holder", "h = 5" }, new string[0], DisplayName = "a Let of an object, to its default property")]
    [DataRow(new[] { "Dim o As Object", "o = 5" }, new string[0], DisplayName = "a Let of an Object, to the default property of what it holds")]
    [DataRow(new[] { "Dim b As New Bag", "b(1) = 5" }, new string[0], DisplayName = "an argument list given to an object, its default property's")]
    [DataRow(new[] { "Dim hs(1) As Holder", "hs(0) = 5" }, new string[0], DisplayName = "a Let of an element of an array of objects")]
    [DataRow(new[] { "Dim h As Holder", "Set h = New Holder" }, new[] { "h" }, DisplayName = "a Set of an object")]
    [DataRow(new[] { "Dim v As Variant", "v = 5" }, new[] { "v" }, DisplayName = "a Let of a Variant")]
    [DataRow(new[] { "Dim a(1) As Long", "a(0) = 5" }, new[] { "a" }, DisplayName = "a Let of an element of an array of values")]
    public void ALetThroughADefaultMember_ReadsTheVariable_AndDoesNotAssignIt(string[] body, string[] expected)
        => CollectionAssert.AreEqual(expected, WrittenWith([Holder, Bag], body), string.Join(", ", WrittenWith([Holder, Bag], body)));
}
