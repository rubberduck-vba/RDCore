using RDCore.Runtime.LanguageCore.Errors;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Cli;

/// <summary>
/// A call statement with arguments on an object calls the object's default member (<strong>MS-VBAL §5.4.2.1</strong>).
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.4.2.1 Call Statement")]
public sealed class ObjectCallStatementTests
{
    private static readonly (string, string)[] Classes =
    [
        ("Bag", ModuleWorkspace.ClassModule("Bag",
            "Public Count As Long",
            "Public Got As String",
            "Public Function Item(ByVal key As Variant) As Long", "Attribute Item.VB_UserMemId = 0",
            "Count = Count + 1", "Got = Got & \"[\" & key & \"]\"", "End Function")),
        ("Pair", ModuleWorkspace.ClassModule("Pair",
            "Public Got As String",
            "Public Function Item(ByVal a As Variant, ByVal b As Variant) As Long", "Attribute Item.VB_UserMemId = 0",
            "Got = a & \",\" & b", "End Function")),
        ("Act", ModuleWorkspace.ClassModule("Act",
            "Public Got As String",
            "Public Sub Take(ByVal a As Variant)", "Attribute Take.VB_UserMemId = 0", "Got = a", "End Sub")),
        ("Boom", ModuleWorkspace.ClassModule("Boom",
            "Public Sub Take(ByVal a As Variant)", "Attribute Take.VB_UserMemId = 0", "Err.Raise a", "End Sub")),
        ("Shared1", ModuleWorkspace.ClassModule("Shared1",
            "Attribute VB_PredeclaredId = True",
            "Public Sub Take(ByVal a As Variant)", "Attribute Take.VB_UserMemId = 0", "Debug.Print \"shared \" & a", "End Sub")),
        ("Holder", ModuleWorkspace.ClassModule("Holder",
            "Private inner As Bag",
            "Public Sub Poke()", "Set inner = New Bag", "inner \"f\"", "Debug.Print inner.Count & \" \" & inner.Got", "End Sub")),
        ("Noisy", ModuleWorkspace.ClassModule("Noisy",
            "Private Sub Class_Terminate()", "Debug.Print \"gone\"", "End Sub")),
        ("Maker", ModuleWorkspace.ClassModule("Maker",
            "Public Function Make(ByVal a As Variant) As Noisy", "Attribute Make.VB_UserMemId = 0", "Set Make = New Noisy", "End Function")),
        ("Plain", ModuleWorkspace.ClassModule("Plain", "Public Count As Long")),
        ("Keeper", ModuleWorkspace.ClassModule("Keeper",
            "Public Reads As Long",
            "Public Property Get Item(ByVal i As Long) As Long", "Attribute Item.VB_UserMemId = 0", "Reads = Reads + 1", "Item = i", "End Property")),
        ("Bump", ModuleWorkspace.ClassModule("Bump",
            "Public Sub Take(ByRef a As Long)", "Attribute Take.VB_UserMemId = 0", "a = a + 1", "End Sub")),
        ("Owner", ModuleWorkspace.ClassModule("Owner", "Public Child As Keeper")),
    ];

    private static readonly (string, string)[] Modules =
    [
        ("Globals", ModuleWorkspace.StandardModule("Globals", "Public G As Bag")),
    ];

    private static string Program(string body, string members = "")
        => $"Attribute VB_Name = \"Program\"\r\n{members.Replace(" ;; ", "\r\n")}\r\nPublic Sub Main()\r\n{body.Replace(" ;; ", "\r\n")}\r\nEnd Sub\r\n";

    private static async Task<string> Run(VBExecutionEngine engine, string body, string members = "")
        => string.Join("|", await ModuleWorkspace.RunAsync(Classes, Modules, Program(body, members), engine));

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ACollection_NamedAsAStatement_CallsItsItem(VBExecutionEngine engine)
        => Assert.AreEqual("ok", await Run(engine, "Dim c As New Collection ;; c.Add 5 ;; c (1) ;; c 1 ;; Debug.Print \"ok\""));

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AStatementOnAVariableOfAnObject_CallsTheDefaultMemberWithItsArgument(VBExecutionEngine engine)
        => Assert.AreEqual("3 [1][2][k]|2 [3][4]", await Run(engine,
            "Dim b As New Bag ;; b (1) ;; b 2 ;; b \"k\" ;; Debug.Print b.Count & \" \" & b.Got" +
            " ;; Dim o As Object ;; Set o = New Bag ;; o (3) ;; o 4 ;; Debug.Print o.Count & \" \" & o.Got"));

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AStatementOnAParameterOrAModuleVariable_CallsTheDefaultMember(VBExecutionEngine engine)
        => Assert.AreEqual("[p][m][g]", await Run(engine,
            "Dim b As New Bag ;; UseIt b ;; Set M = b ;; M \"m\" ;; Set G = b ;; G \"g\" ;; Debug.Print b.Got",
            "Private M As Bag ;; Private Sub UseIt(ByVal x As Bag) ;; x \"p\" ;; End Sub"));

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ADefaultMemberWithTwoParameters_OrThatIsASub_IsCalled(VBExecutionEngine engine)
        => Assert.AreEqual("1,2|s", await Run(engine,
            "Dim p As New Pair ;; p 1, 2 ;; Debug.Print p.Got ;; Dim a As New Act ;; a \"s\" ;; Debug.Print a.Got"));

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task TheArgument_IsEvaluatedOnce(VBExecutionEngine engine)
        => Assert.AreEqual("F|1 [7]", await Run(engine,
            "Dim b As New Bag ;; b (F()) ;; Debug.Print b.Count & \" \" & b.Got",
            "Private Function F() As Long ;; Debug.Print \"F\" ;; F = 7 ;; End Function"));

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task APredeclaredClassByItsName_AndAPrivateFieldWrittenBare_CallTheDefaultMember(VBExecutionEngine engine)
        => Assert.AreEqual("shared 1|1 [f]", await Run(engine, "Shared1 1 ;; Dim h As New Holder ;; h.Poke"));

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AnErrorTheDefaultMemberRaises_ReachesTheCallersHandler_AndResumeNextGoesOn(VBExecutionEngine engine)
        => Assert.AreEqual("e5|next", await Run(engine,
            "On Error GoTo Failed ;; Dim b As New Boom ;; b 5 ;; Debug.Print \"next\" ;; Exit Sub ;; Failed: ;; Debug.Print \"e\" & Err.Number ;; Resume Next"));

    [TestMethod]
    [DataRow("Dim b As Bag ;; b 1", "91", DisplayName = "Nothing")]
    [DataRow("Dim o As Object ;; o 1", "91", DisplayName = "Nothing, bound late")]
    [DataRow("Dim o As Object ;; Set o = New Plain ;; o 1", "438", DisplayName = "no default member")]
    public async Task AnObjectThatCannotBeCalled_IsARunTimeError(string body, string error)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            Assert.AreEqual(error, await Run(engine, $"On Error Resume Next ;; {body} ;; Debug.Print Err.Number"), engine.ToString());
        }
    }

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task TooManyArgumentsBoundLate_IsTheErrorTheExpressionRaises(VBExecutionEngine engine)
        => Assert.AreEqual("True|0", await Run(engine,
            "On Error Resume Next ;; Dim o As Object ;; Set o = New Bag ;; Dim x As Variant, first As Long ;; x = o(1, 2, 3) ;; first = Err.Number ;; Err.Clear" +
            " ;; o 1, 2, 3 ;; Debug.Print (Err.Number = first And first <> 0) ;; Debug.Print o.Count"));

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AnObjectTheDefaultMemberReturns_IsReleasedWhenTheStatementEnds(VBExecutionEngine engine)
        => Assert.AreEqual("gone|after", await Run(engine, "Dim m As New Maker ;; m 1 ;; Debug.Print \"after\""));

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AByRefParameterOfTheDefaultMember_WritesTheVariable_ButNotOneInParentheses(VBExecutionEngine engine)
        => Assert.AreEqual("8|8", await Run(engine,
            "Dim b As New Bump, n As Long ;; n = 7 ;; b n ;; Debug.Print n ;; b (n) ;; Debug.Print n"));

    [TestMethod]
    [DataRow("h (1)", DisplayName = "in parentheses")]
    [DataRow("h 1", DisplayName = "without parentheses")]
    [DataRow("Call h(1)", DisplayName = "with Call")]
    public async Task ADefaultPropertyNamedAsAStatement_IsAnInvalidUseOfProperty(string statement)
    {
        // the default method, and the property read in an expression, are valid: the one error is the statement's.
        var model = await ModuleWorkspace.ModelAsync(Classes,
            Program($"Dim b As New Bag ;; b (1) ;; Dim h As New Keeper ;; Dim x As Long ;; x = h(1) ;; {statement}"));

        CollectionAssert.AreEqual(new[] { (int)VBCompileErrorId.InvalidUseOfProperty }, model.CompileErrors.Select(error => error.ErrorId).ToArray());
    }

    [TestMethod]
    public async Task AFieldWithADefaultPropertyNamedAsAStatement_IsNoProcedure()
    {
        // the field's default property read in an expression is valid: the one error is the statement's.
        var model = await ModuleWorkspace.ModelAsync(Classes,
            Program("Dim o As New Owner ;; Set o.Child = New Keeper ;; Dim x As Long ;; x = o.Child(1) ;; o.Child 1"));

        CollectionAssert.AreEqual(new[] { (int)VBCompileErrorId.ExpectedProcedureNotVariable }, model.CompileErrors.Select(error => error.ErrorId).ToArray());
    }

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ADefaultPropertyBoundLate_IsRunTimeError450_AndIsNotRead(VBExecutionEngine engine)
        => Assert.AreEqual("e450|0|e0 1", await Run(engine,
            "On Error Resume Next ;; Dim o As Object ;; Set o = New Keeper ;; o (1) ;; Debug.Print \"e\" & Err.Number ;; Debug.Print o.Reads" +
            " ;; Err.Clear ;; Set o = New Bag ;; o (1) ;; Debug.Print \"e\" & Err.Number & \" \" & o.Count"));

    [TestMethod]
    [DataRow("Dim v As Variant ;; v (1)", DisplayName = "a Variant")]
    [DataRow("Dim a(1) As Long ;; a (1)", DisplayName = "an array")]
    public async Task AStatementOnAVariableThatIsNoObject_IsStillACompileError(string body)
    {
        var model = await ModuleWorkspace.ModelAsync(Classes, Program(body));

        CollectionAssert.AreEqual(new[] { (int)VBCompileErrorId.ExpectedSubFunctionOrProperty }, model.CompileErrors.Select(error => error.ErrorId).ToArray());
    }
}
