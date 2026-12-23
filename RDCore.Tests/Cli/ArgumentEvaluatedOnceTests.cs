using RDCore.Runtime.Compiled;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Cli;

/// <summary>
/// An argument of a call is evaluated once (MS-VBAL §5.3.1.11): a function called inside an argument that computes something of what it returns runs as many
/// times as it is written, however the member is called, and whatever type the argument is computed in. The functions that return a number, and
/// <c>MakeHolder</c>, count their calls in <c>Calls</c>.
/// </summary>
[TestClass]
public sealed class ArgumentEvaluatedOnceTests
{
    private static readonly (string Name, string Source) Taker = ("Taker", ModuleWorkspace.ClassModule("Taker",
        "Option Explicit",
        "Public Sub Take(ByVal x As Double)", "End Sub"));

    private static readonly (string Name, string Source) Listener = ("Listener", ModuleWorkspace.ClassModule("Listener",
        "Option Explicit",
        "Public WithEvents Source As Holder",
        "Private Sub Source_Changed(ByVal x As Double)", "End Sub"));

    private static readonly (string Name, string Source) Holder = ("Holder", ModuleWorkspace.ClassModule("Holder",
        "Attribute VB_PredeclaredId = True",
        "Option Explicit",
        "Implements Taker",
        "Public Event Changed(ByVal x As Double)",
        "Public Last As Double",
        "Public Last2 As Double",
        "Public Items As Variant",
        "Private mValue As Double",
        "Public Wide As Single",
        "Public Sub Take(ByVal x As Double)", "    Last = x", "End Sub",
        "Private Sub Taker_Take(ByVal x As Double)", "    Last = x", "End Sub",
        "Public Sub Take2(ByVal x As Double, ByVal y As Double)", "    Last = x", "    Last2 = y", "End Sub",
        "Public Sub TakeText(ByVal x As String)", "    Last = 1", "End Sub",
        "Public Function F2(ByVal x As Double, ByVal y As Double) As Double", "    F2 = x", "End Function",
        "Public Sub TakeOptional(Optional ByVal x As Double = 1, Optional ByVal y As Double = 1)", "End Sub",
        "Public Function F(ByVal x As Double) As Double", "    F = x", "End Function",
        "Public Sub Fire()", "    RaiseEvent Changed(G() * 1.5)", "End Sub",
        "Public Sub TakeRef(ByRef x As Double)", "End Sub",
        "Public Sub TakeMany(ParamArray a())", "End Sub",
        "Public Sub TakeS(ByVal x As Single)", "End Sub",
        "Public Sub TakeD(ByVal x As Date)", "End Sub",
        "Public Sub TakeC(ByVal x As Currency)", "End Sub",
        "Public Sub TakeL(ByVal x As Long)", "    Last = x", "End Sub",
        "Public Sub TakeV(ByVal x As Variant)", "    Last = 1", "End Sub",
        "Public Sub Widen()", "    Wide = 3E+38", "    Me.Last = Me.Wide * 10", "End Sub",
        "Public Sub Inside()", "    Me.Take G() * 1.5", "End Sub",
        "Public Property Get P(ByVal i As Double) As Double", "    P = mValue", "End Property",
        "Public Property Let P(ByVal i As Double, ByVal v As Double)", "    Last = i", "    mValue = v", "End Property",
        "Public Property Get Item(ByVal i As Double) As Double", "Attribute Item.VB_UserMemId = 0", "    Item = mValue", "End Property",
        "Public Property Let Item(ByVal i As Double, ByVal v As Double)", "Attribute Item.VB_UserMemId = 0", "    mValue = v", "End Property"));

    private static string ProgramOf(string statement) => string.Join("\r\n",
        "Attribute VB_Name = \"Program\"",
        "Option Explicit",
        "Private Calls As Long",
        "Private Type Rec", "    S As Single", "End Type",
        "Public Function G() As Double", "    Calls = Calls + 1", "    G = 2", "End Function",
        "Public Function GS() As Single", "    Calls = Calls + 1", "    GS = 2", "End Function",
        "Public Function GD() As Date", "    Calls = Calls + 1", "    GD = 2", "End Function",
        "Public Function GC() As Currency", "    Calls = Calls + 1", "    GC = 2", "End Function",
        "Public Function GL() As Long", "    Calls = Calls + 1", "    GL = 2", "End Function",
        "Public Function GV() As Variant", "    Calls = Calls + 1", "    GV = 2", "End Function",
        "Public Function FailsTheSecondTime() As Double", "    Calls = Calls + 1", "    If Calls = 2 Then Err.Raise 5", "    FailsTheSecondTime = 2",
        "End Function",
        "Public Function Big() As Single", "    Calls = Calls + 1", "    Big = 16777216", "End Function",
        "Public Function Nested(ByVal depth As Long) As Double", "    Calls = Calls + 1", "    Nested = 2",
        "    If depth > 0 Then", "        Holder.Take Nested(depth - 1) * 1.5", "        Nested = Holder.Last", "    End If", "End Function",
        "Public Function DefaultHolder() As Holder", "    Set DefaultHolder = Holder", "End Function",
        "Public Function DefaultTaker() As Taker", "    Set DefaultTaker = Holder", "End Function",
        "Public Function MakeHolder() As Holder", "    Calls = Calls + 1", "    Set MakeHolder = New Holder", "End Function",
        "Public Function DefaultAfterSetting(ByRef x As Double) As Holder", "    x = 10", "    Set DefaultAfterSetting = Holder", "End Function",
        "Public Function DefaultAfterSettingObject(ByRef x As Double) As Object", "    x = 10", "    Set DefaultAfterSettingObject = Holder",
        "End Function",
        "Public Function ValueAfterSetting(ByRef x As Double) As Double", "    x = 10", "    ValueAfterSetting = 1", "End Function",
        "Public Function Huge() As Single", "    Huge = 3E+38", "End Function",
        "Private Sub Take(ByVal x As Double)", "End Sub",
        "Public Sub Main()",
        "    Dim h As Holder",
        "    Dim t As Taker",
        "    Dim n As New Holder",
        "    Dim w As New Listener",
        "    Dim o As Object",
        "    Dim x As Double",
        "    Dim s As Single",
        "    Dim r As Rec",
        "    Dim i As Long",
        "    Set h = New Holder",
        "    Set o = h",
        "    Set t = h",
        "    Set w.Source = h",
        "    Calls = 0",
        "    " + statement,
        "    Debug.Print \"<\" & Calls & \">\"",
        "End Sub",
        "");

    // what the program printed, and the error it ended with if it did.
    private static async Task<string> RunAsync(string program, VBExecutionEngine engine)
    {
        var observed = string.Empty;
        using var running = CompiledExecution.Running(engine);
        await ModuleWorkspace.InspectAsync([Taker, Holder, Listener], program, (_, run, _) =>
        {
            observed = CompiledDirectCallTests.Observed(run);
            return Task.CompletedTask;
        }, engine: engine);
        return observed;
    }

    [TestMethod]
    [TestCategory("MS-VBAL 5.3.1.11 Procedure Invocation Argument Processing")]
    [DataRow("h.Take G() * 1.5", 1, DisplayName = "a product, passed by value")]
    [DataRow("h.Take G() + G()", 2, DisplayName = "a sum of two calls")]
    [DataRow("h.Take x:=G() * 1.5", 1, DisplayName = "a named argument")]
    [DataRow("h.TakeRef G() * 1.5", 1, DisplayName = "a product, given to a ByRef parameter")]
    [DataRow("h.TakeMany G() * 1.5, G() * 2", 2, DisplayName = "two arguments of a ParamArray")]
    [DataRow("h.P(G() * 1.5) = 1", 1, DisplayName = "the index of a Property Let")]
    [DataRow("h.P(1) = G() * 1.5", 1, DisplayName = "the value of a Property Let")]
    [DataRow("CallByName h, \"Take\", VbMethod, G() * 1.5", 1, DisplayName = "an argument of CallByName")]
    [DataRow("Debug.Print G() * 1.5;", 1, DisplayName = "an expression Debug.Print prints")]
    [DataRow("x = h(G() * 1.5)", 1, DisplayName = "the index of a default member that is read")]
    [DataRow("h(1) = G() * 1.5", 1, DisplayName = "the value a default member is assigned")]
    [DataRow("Take G() * 1.5", 1, DisplayName = "a procedure of the module")]
    [DataRow("o.Take G() * 1.5", 1, DisplayName = "a late-bound call")]
    [DataRow("h.Inside", 1, DisplayName = "a call through Me")]
    [DataRow("h.TakeS GS() * 1.5", 1, DisplayName = "a Single")]
    [DataRow("h.TakeD GD() + 1", 1, DisplayName = "a Date")]
    [DataRow("h.TakeC GC() * 1.5", 1, DisplayName = "a Currency")]
    [DataRow("h.TakeL GL() * 2", 1, DisplayName = "a Long")]
    [DataRow("h.TakeV GV() * 1.5", 1, DisplayName = "a Variant")]
    [DataRow("h.Take -G()", 1, DisplayName = "a negated call")]
    [DataRow("h.Take (G() * 1.5)", 1, DisplayName = "a product in parentheses")]
    [DataRow("h.Take CDbl(G() * 1.5)", 1, DisplayName = "a product inside a conversion")]
    [DataRow("x = h.F(G() * 1.5)", 1, DisplayName = "a Function called in an expression")]
    [DataRow("x = h.P(G() * 1.5)", 1, DisplayName = "the index of a Property Get")]
    [DataRow("h.Items = Array(0, 1, 2, 3): x = h.Items(G() * 1.5)", 1, DisplayName = "the subscript of an array a public variable holds")]
    [DataRow("Call h.Take(G() * 1.5)", 1, DisplayName = "a Call statement")]
    [DataRow("With h: .Take G() * 1.5: End With", 1, DisplayName = "the object of a With block")]
    [DataRow("With MakeHolder(): .Take G() * 1.5: End With", 2, DisplayName = "the object a call gives a With block")]
    [DataRow("t.Take G() * 1.5", 1, DisplayName = "a member of an interface")]
    [DataRow("n.Take G() * 1.5", 1, DisplayName = "a variable declared As New")]
    [DataRow("Holder.Take G() * 1.5", 1, DisplayName = "the default instance of a class")]
    [DataRow("h.TakeOptional G() * 1.5", 1, DisplayName = "an Optional parameter")]
    [DataRow("h.Take2 G() * 1.5, G() * 2", 2, DisplayName = "two parameters")]
    [DataRow("h.TakeText G() * 1.5", 1, DisplayName = "a product, given to a String parameter")]
    [DataRow("h.Fire", 1, DisplayName = "an argument of RaiseEvent")]
    [DataRow("h.Take FailsTheSecondTime() * 1.5", 1, DisplayName = "a function that raises an error the second time it runs")]
    public Task AFunctionCalledInsideAnArgument_RunsOnceForEachTimeItIsWritten(string statement, int calls)
        => AssertPrintsAsync(statement, $"<{calls}>");

    // what the member is given, or the error of the call, in brackets, then the calls made. A floating-point argument of a member bound early is converted
    // to the type of its parameter once, from its 80 bits (RD-VBAL §5.6.9.3; Excel: ExtendedIntermediateTests' rows for a parameter).
    [TestMethod]
    [TestCategory("MS-VBAL 5.3.1.11 Procedure Invocation Argument Processing")]
    [DataRow("x = 1 / 2 ^ 60: h.TakeL G() + 0.5 + x: Debug.Print \"[\" & h.Last & \"]\";", "[3]<1>",
        DisplayName = "a sum just over 2.5, given to a Long, is 3")]
    [DataRow("On Error Resume Next: h.TakeL G() * 10000000000#: Debug.Print \"[\" & Err.Number & \"]\";", "[6]<1>",
        DisplayName = "a product past the range of a Long overflows")]
    [DataRow("t.Take Big() + 1: Debug.Print \"[\" & h.Last & \"]\";", "[16777217]<1>",
        DisplayName = "a Single sum that makes a call, given to a Double through an interface")]
    [DataRow("For i = 1 To 2: h.Take G() * i: Debug.Print \"[\" & h.Last & \"]\";: Next", "[2][4]<2>",
        DisplayName = "a product evaluated again by each turn of a loop")]
    [DataRow("h.Take Nested(2) * 1.5: Debug.Print \"[\" & h.Last & \"]\";", "[6.75]<3>",
        DisplayName = "a statement that runs again inside its own argument")]
    public Task WhatAnArgumentEvaluatedOnceGives_IsWhatTheCallIsGiven(string statement, string expected)
        => AssertPrintsAsync(statement, expected);

    // Excel, row LBSC: the function that reaches the target sets x from 2 to 10. An expression is read before the target runs, by a call bound early or
    // late; a variable given by value as it is, before it by a call bound early and after it by one bound late.
    [TestMethod]
    [TestCategory("MS-VBAL 5.3.1.11 Procedure Invocation Argument Processing")]
    // LBS13
    [DataRow("x = 2: DefaultAfterSetting(x).Take x * 1.5: Debug.Print \"[\" & Holder.Last & \"]\";", "[3]<0>",
        DisplayName = "LBS13 an expression, early bound")]
    // LBS14
    [DataRow("x = 2: DefaultAfterSettingObject(x).Take x * 1.5: Debug.Print \"[\" & Holder.Last & \"]\";", "[3]<0>",
        DisplayName = "LBS14 an expression, late bound")]
    // LBS15
    [DataRow("x = 2: DefaultAfterSetting(x).Take x: Debug.Print \"[\" & Holder.Last & \"]\";", "[2]<0>",
        DisplayName = "LBS15 a bare variable, early bound")]
    [DataRow("x = 2: DefaultAfterSettingObject(x).Take x: Debug.Print \"[\" & Holder.Last & \"]\";", "[10]<0>",
        DisplayName = "LBS15 a bare variable, late bound")]
    // LBSC, the two-argument forms
    [DataRow("x = 2: DefaultAfterSetting(x).Take2 x * 1.5, x: Debug.Print \"[\" & Holder.Last & \"][\" & Holder.Last2 & \"]\";", "[3][2]<0>",
        DisplayName = "LBSC an expression and a bare variable, early bound")]
    [DataRow("x = 2: DefaultAfterSettingObject(x).Take2 x * 1.5, x: Debug.Print \"[\" & Holder.Last & \"][\" & Holder.Last2 & \"]\";", "[3][10]<0>",
        DisplayName = "LBSC an expression and a bare variable, late bound")]
    // LBS16
    [DataRow("x = 2: Holder.Take2 ValueAfterSetting(x), x * 1.5: Debug.Print \"[\" & Holder.Last2 & \"]\";", "[15]<0>",
        DisplayName = "LBS16 an argument after a call that changes its variable")]
    // Excel, row LBSD: an expression given to a Function and to a Property Let bound late, and a variable in parentheses, are read before the target runs.
    [DataRow("x = 2: s = DefaultAfterSettingObject(x).F2(x * 1.5, 1): Debug.Print \"[\" & s & \"]\";", "[3]<0>",
        DisplayName = "LBS17 a Function in an expression, late bound")]
    [DataRow("x = 2: DefaultAfterSettingObject(x).P(x * 1.5) = 1: Debug.Print \"[\" & Holder.Last & \"]\";", "[3]<0>",
        DisplayName = "LBS18 the index of a Property Let, late bound")]
    [DataRow("x = 2: DefaultAfterSettingObject(x).Take (x): Debug.Print \"[\" & Holder.Last & \"]\";", "[2]<0>",
        DisplayName = "LBS22 a variable in parentheses, late bound")]
    [DataRow("x = 2: DefaultAfterSetting(x).Take (x): Debug.Print \"[\" & Holder.Last & \"]\";", "[2]<0>",
        DisplayName = "LBS22 a variable in parentheses, early bound")]
    public Task AnArgumentOfAVariableACallChanges_IsReadWhenExcelReadsIt(string statement, string expected)
        => AssertPrintsAsync(statement, expected);

    // Excel, rows LBSA and LBSB: a call bound early converts an argument to its parameter's type from the 80 bits; a call bound late stores it in the type of its
    // expression first, and the member is not entered when that overflows.
    [TestMethod]
    [TestCategory("MS-VBAL 5.3.1.11 Procedure Invocation Argument Processing")]
    [DataRow("s = 1: h.Take s / 3: Debug.Print \"[\" & h.Last & \"]\";", "[0.333333333333333]<0>",
        DisplayName = "LBS01 early bound")]
    [DataRow("s = 1: o.Take s / 3: Debug.Print \"[\" & h.Last & \"]\";", "[0.333333343267441]<0>",
        DisplayName = "LBS02 late bound")]
    [DataRow("s = 1: o.Take2 s / 3, 10: Debug.Print \"[\" & h.Last & \"]\";", "[0.333333343267441]<0>",
        DisplayName = "LBS03 late bound, two arguments")]
    [DataRow("s = 1: x = o.F2(s / 3, 10): Debug.Print \"[\" & x & \"]\";", "[0.333333343267441]<0>",
        DisplayName = "LBS04 late bound, a Function in an expression")]
    [DataRow("s = 1: DefaultHolder().Take s / 3: Debug.Print \"[\" & Holder.Last & \"]\";", "[0.333333333333333]<0>",
        DisplayName = "LBS05 early bound, a target that makes a call")]
    [DataRow("s = 1: DefaultTaker().Take s / 3: Debug.Print \"[\" & Holder.Last & \"]\";", "[0.333333333333333]<0>",
        DisplayName = "LBS06 through an interface")]
    [DataRow("s = 16777216: DefaultTaker().Take s + 1: Debug.Print \"[\" & Holder.Last & \"]\";", "[16777217]<0>",
        DisplayName = "LBS07 a sum through an interface")]
    [DataRow("s = 1: DefaultHolder().P(s / 3) = 1: Debug.Print \"[\" & Holder.Last & \"]\";", "[0.333333333333333]<0>",
        DisplayName = "LBS08 the index of a Property Let, early bound")]
    [DataRow("s = 1: o.P(s / 3) = 1: Debug.Print \"[\" & h.Last & \"]\";", "[0.333333343267441]<0>",
        DisplayName = "LBS09 the index of a Property Let, late bound")]
    [DataRow("s = 1: CallByName o, \"Take\", VbMethod, s / 3: Debug.Print \"[\" & h.Last & \"]\";", "[0.333333343267441]<0>",
        DisplayName = "LBS10 CallByName")]
    [DataRow("h.Last = -1: On Error Resume Next: o.Take Huge() * 10: Debug.Print \"[\" & Err.Number & \" \" & h.Last & \"]\";", "[6 -1]<0>",
        DisplayName = "LBS12 late bound, past a Single")]
    // an argument not bound with its call, and a With block on a class.
    [DataRow("r.S = 1: DefaultTaker().Take r.S / 3: Debug.Print \"[\" & Holder.Last & \"]\";", "[0.333333333333333]<0>",
        DisplayName = "a record's field through an interface")]
    [DataRow("r.S = 1: DefaultHolder().P(r.S / 3) = 1: Debug.Print \"[\" & Holder.Last & \"]\";", "[0.333333333333333]<0>",
        DisplayName = "a record's field as the index of a Property Let, early bound")]
    [DataRow("s = 1: Set h.Items = h: With h: .Items.Take s / 3: End With: Debug.Print \"[\" & h.Last & \"]\";", "[0.333333343267441]<0>",
        DisplayName = "late bound, in the With block of a class")]
    public Task AFloatingPointExpression_IsConvertedFromWhatTheCallTakes(string statement, string expected)
        => AssertPrintsAsync(statement, expected);

    // LBS11: a product past a Single is an error only where a Single is what is taken of it.
    [TestMethod]
    [TestCategory("MS-VBAL 5.3.1.11 Procedure Invocation Argument Processing")]
    [DataRow("h.Take Huge() * 10: Debug.Print \"[\" & h.Last & \"]\";", "[3.00000000549776E+39]<0>",
        DisplayName = "LBS11 given early bound to a Double")]
    [DataRow("h.Last = -1: On Error Resume Next: h.TakeV Huge() * 10: Debug.Print \"[\" & Err.Number & \" \" & h.Last & \"]\";", "[6 -1]<0>",
        DisplayName = "given to a Variant")]
    [DataRow("h.Last = -1: On Error Resume Next: h.TakeText Huge() * 10: Debug.Print \"[\" & Err.Number & \" \" & h.Last & \"]\";", "[6 -1]<0>",
        DisplayName = "given to a String")]
    [DataRow("h.Widen: Debug.Print \"[\" & h.Last & \"]\";", "[3.00000000549776E+39]<0>",
        DisplayName = "assigned to a Double through Me")]
    [DataRow("On Error Resume Next: o.Take2 Huge() * 10, G(): Debug.Print \"[\" & Err.Number & \"]\";", "[6]<0>",
        DisplayName = "late bound, raised before the next argument")]
    public Task AProductPastASingle_IsAnErrorWhereASingleIsTaken(string statement, string expected)
        => AssertPrintsAsync(statement, expected);

    private static async Task AssertPrintsAsync(string statement, string expected)
    {
        CompiledExecutionTests.RequirePayloads();
        var program = ProgramOf(statement);
        var interpreted = await RunAsync(program, VBExecutionEngine.Interpreter);
        var compiled = await RunAsync(program, VBExecutionEngine.Compiled);
        Assert.IsTrue(interpreted.Contains(expected) && compiled.Contains(expected),
            $"{statement}: expected '{expected}', interpreter '{interpreted}', compiled '{compiled}'");
    }
}
