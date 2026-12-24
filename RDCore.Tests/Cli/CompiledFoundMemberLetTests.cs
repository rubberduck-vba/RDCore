using RDCore.Runtime.Compiled;
using static RDCore.Tests.Cli.CompiledErrorHandlingTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// A <c>Let</c> of a member of an object no variable of the procedure's holds as its class (MS-VBAL §5.4.3.8): what a property, a function or a default member
/// returns, or an <c>Object</c>. Compiled code evaluates a value that calls nothing, and the interpreter assigns it as one support call. A program prints what
/// the interpreter prints, in the same order.
/// </summary>
[TestClass]
public sealed class CompiledFoundMemberLetTests
{
    // a Box has one child, made with it, which its indexed property and default member Kid returns whatever the index is.
    private static readonly (string Name, string Source)[] Classes =
    [
        ("Box", ModuleWorkspace.ClassModule("Box",
            "Option Explicit",
            "Private mValue As Long",
            "Private mChild As Box",
            "Private mPattern As RegExp",
            "Public Sub Fill()",
            "    Set mChild = New Box",
            "    Set mPattern = New RegExp",
            "End Sub",
            "Public Property Get Child() As Box",
            "    Set Child = mChild",
            "End Property",
            "Public Property Get Pattern() As RegExp",
            "    Set Pattern = mPattern",
            "End Property",
            "Public Property Get Self() As Box",
            "    Set Self = Me",
            "End Property",
            "Public Property Get Nobody() As Box",
            "End Property",
            "Public Property Get Kid(ByVal Index As Long) As Box",
            "Attribute Kid.VB_UserMemId = 0",
            "    Set Kid = mChild",
            "End Property",
            "Public Property Get Row(ByRef N As Long) As Object",
            "    N = N + 1",
            "    Set Row = Me",
            "End Property",
            "Public Property Get Value() As Long",
            "    Value = mValue",
            "End Property",
            "Public Property Let Value(ByVal NewValue As Long)",
            "    Debug.Print \"let\" & NewValue",
            "    mValue = NewValue",
            "End Property",
            "Public Property Let Kept(ByVal NewValue As Long)",
            "    mValue = NewValue",
            "    Err.Raise 5",
            "End Property",
            "Public Property Let Deep(ByVal NewValue As Long)",
            "    mValue = mValue + NewValue",
            "    If NewValue > 0 Then Self.Deep = NewValue - 1",
            "End Property",
            "Public Property Get Sealed() As Long",
            "    Sealed = 1",
            "End Property",
            "Public Property Get Rows() As Shelf",
            "    Set Rows = New Shelf",
            "End Property")),
        // making one, and asking it for a row, each change the program's count.
        ("Shelf", ModuleWorkspace.ClassModule("Shelf",
            "Private Sub Class_Initialize()",
            "    RowCount = RowCount + 10",
            "End Sub",
            "Public Property Get Item(ByVal Index As Long) As Object",
            "Attribute Item.VB_UserMemId = 0",
            "    RowCount = RowCount + 1",
            "    Set Item = New Box",
            "End Property")),
        ("Tick", ModuleWorkspace.ClassModule("Tick",
            "Public Property Get Number() As Long",
            "Attribute Number.VB_UserMemId = 0",
            "    RowCount = RowCount + 1",
            "    Number = 1",
            "End Property")),
    ];

    // Work is given a Box that has a child and a grandchild, twice: declared as its class and as Object; it runs the statement of the row Times times.
    private static string Program(string statement, int times)
    {
        string[] lines =
        [
            "Private Type Holder",
            "    Rows As Shelf",
            "    Loose As Object",
            "End Type",
            "Private Root As Box",
            "Public RowCount As Long",
            "Public Sub Main()",
            "    Set Root = New Box",
            "    Root.Fill",
            "    Root.Child.Fill",
            $"    Work Root, Root, {times}",
            "    Debug.Print \"end\" & Root.Value & \"/\" & Root.Child.Value & \"/\" & Root.Pattern.Global",
            "End Sub",
            "Private Function BoxOf(ByVal Tag As String) As Box",
            "    Debug.Print Tag",
            "    Set BoxOf = Root",
            "End Function",
            "Private Function AddRow() As Object",
            "    RowCount = RowCount + 1",
            "    Set AddRow = Root",
            "End Function",
            "Private Function RecOf() As Holder",
            "    RowCount = RowCount + 1",
            "    Set RecOf.Loose = Root",
            "End Function",
            "Private Function Told(ByVal Tag As String, ByVal Value As Long) As Long",
            "    Debug.Print Tag",
            "    Told = Value",
            "End Function",
            "Private Function Bump(ByRef N As Long) As Long",
            "    N = N + 1",
            "    Bump = N",
            "End Function",
            "Private Sub Work(ByVal B As Box, ByVal O As Object, ByVal Times As Long)",
            "    Dim K As Long, N As Long, T As Long, D As Double",
            "    D = 1.1",
            "    For K = 1 To Times",
            "        T = T + K",
            .. statement.Split('\n').Select(static line => "        " + line),
            "    Next",
            "    Debug.Print \"t\" & T & \"/\" & N",
            "End Sub",
        ];
        return string.Join("\r\n", lines) + "\r\n";
    }

    private static async Task<CompilationResult> AssertWorkAsync(string statement, int times, string? expected)
    {
        var compiled = await AssertAlikeAsync(Program(statement, times), Classes, expected);
        Assert.IsTrue(compiled.TryGetValue("Work", out var result), "Work was not called");
        Assert.IsNotNull(result.Body, string.Join("; ", result.Reasons.Select(reason => $"{reason.Kind} {reason.Detail}")));
        return result;
    }

    private static async Task AssertAssignedAsync(string statement, string? expected)
    {
        var result = await AssertWorkAsync(statement, times: 3, expected);

        // under the random walk-back any activation may be handed to the interpreter, which is what that run is for.
        if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.AreEqual("stepped 0, recoveries 0, walk-backs 0",
                $"stepped {result.Stepped.Count}, recoveries {result.Body!.Recoveries}, walk-backs {result.Body.WalkBacks}");
        }
    }

    [TestMethod]
    [DataRow("B.Child.Value = K", "let1 ; let2 ; let3 ; t6/0 ; end0/3/False")]
    [DataRow("B.Kid(K).Value = K", "let1 ; let2 ; let3 ; t6/0 ; end0/3/False")]
    [DataRow("B(K).Value = K", "let1 ; let2 ; let3 ; t6/0 ; end0/3/False")]
    [DataRow("O.Value = K", "let1 ; let2 ; let3 ; t6/0 ; end3/0/False")]
    [DataRow("B.Pattern.Global = True", "t6/0 ; end0/0/True")]
    [DataRow("Dim Q(1 To 3) As Object\nSet Q(K) = B\nQ(K).Value = K", "let1 ; let2 ; let3 ; t6/0 ; end3/0/False")]
    [DataRow("Const First As Long = 1\nDim Q(1 To 1) As Object\nSet Q(First) = B\nQ(First).Value = K", "let1 ; let2 ; let3 ; t6/0 ; end3/0/False")]
    [DataRow("Dim R As Holder\nSet R.Loose = B\nR.Loose.Value = K", "let1 ; let2 ; let3 ; t6/0 ; end3/0/False")]
    public async Task AMemberOfAnObjectFoundByTheStatement_IsAssignedByCompiledCode(string statement, string expected)
        => await AssertAssignedAsync(statement, $"Completed | {expected} |");

    [TestMethod]
    public async Task AMemberOfAMember_InAWithBlock_IsAssigned()
        => await AssertWorkAsync("With B\n.Child.Value = K\nEnd With", times: 3, "Completed | let1 ; let2 ; let3 ; t6/0 ; end0/3/False |");

    // MS-VBA calls the function that returns the object once the value is evaluated, then the property (observed in Excel).
    [TestMethod]
    [DataRow("BoxOf(\"t\").Value = K", "t ; let1 ; t1/0 ; end1/0/False")]
    [DataRow("BoxOf(\"t\").Value = Told(\"v\", 5)", "v ; t ; let5 ; t1/0 ; end5/0/False")]
    public async Task TheObjectAFunctionReturns_IsFoundAfterTheValue(string statement, string expected)
        => await AssertWorkAsync(statement, times: 1, $"Completed | {expected} |");

    // MS-VBA makes the calls among the arguments of the object before it evaluates the value (observed in Excel): compiled code gives a constant, which they
    // do not change.
    [TestMethod]
    [DataRow("B.Kid(Told(\"i\", 1)).Value = 5")]
    [DataRow("B.Kid(Bump(N)).Value = 5")]
    public async Task AConstant_GivenToAMemberOfAnObjectWhoseArgumentsCall_IsAssignedByCompiledCode(string statement)
        => await AssertAssignedAsync(statement, expected: null);

    // the calls among the object's arguments can change the value, or the value calls too: it is evaluated after them. A product a little less than 3.5 in the
    // extended format, and 3.5 as a Double, is given to a Long as the interpreter gives it.
    [TestMethod]
    [DataRow("B.Kid(Bump(N)).Value = N", null)]
    [DataRow("B.Kid(Told(\"i\", 1)).Value = Told(\"v\", 5)", "i ; v ; let5")]
    [DataRow("B.Kid(Told(\"i\", 1)).Kid(Told(\"j\", 2)).Value = 5", null)]
    [DataRow("Dim E As Double\nD = 1 + 2 ^ -27\nE = 3.5 - 3.5 * 2 ^ -27\nB.Child.Value = D * E", null)]
    public async Task AValue_IsEvaluatedAfterTheObjectsArguments(string statement, string? expected)
        => await AssertWorkAsync(statement, times: 1, expected);

    // a member bound late is given a variable as itself (RD-VBAL §5.3.1.11), read once its object is found, and finding the object can run code that changes
    // it: a function, a property, a default member, Class_Initialize, or a subscript that is an object.
    [TestMethod]
    [DataRow("AddRow().Value = RowCount", "let1 ; t1/0 ; end1/0/False")]
    [DataRow("AddRow.Value = RowCount", "let1 ; t1/0 ; end1/0/False")]
    [DataRow("B.Row(N).Value = N", "let1 ; t1/1 ; end1/0/False")]
    [DataRow("B.Child.Row(N).Value = N", "let1 ; t1/1 ; end0/1/False")]
    [DataRow("B.Rows(1).Value = RowCount", "let11 ; t1/0 ; end0/0/False")]
    [DataRow("Dim R As Holder\nSet R.Rows = New Shelf\nR.Rows(1).Value = RowCount", "let11 ; t1/0 ; end0/0/False")]
    [DataRow("Dim A(1 To 1) As Shelf\nSet A(1) = New Shelf\nA(1)(2).Value = RowCount", "let11 ; t1/0 ; end0/0/False")]
    [DataRow("RecOf().Loose.Value = RowCount", "let1 ; t1/0 ; end1/0/False")]
    [DataRow("Dim W As New Shelf\nW(1).Value = RowCount", "let11 ; t1/0 ; end0/0/False")]
    [DataRow("Dim Q(1 To 1) As Object\nDim V As Variant\nSet Q(1) = B\nSet V = New Tick\nQ(V).Value = RowCount", "let1 ; t1/0 ; end1/0/False")]
    public async Task AValue_GivenToALateBoundObjectThatCodeFinds_IsReadOnceItIsFound(string statement, string expected)
        => await AssertWorkAsync(statement, times: 1, $"Completed | {expected} |");

    [TestMethod]
    [DataRow("AddRow().Value = 5", "let5 ; let5 ; let5 ; t6/0 ; end5/0/False")]
    [DataRow("B.Row(N).Value = 5", "let5 ; let5 ; let5 ; t6/3 ; end5/0/False")]
    public async Task AConstant_GivenToALateBoundObjectACallReturns_IsAssignedByCompiledCode(string statement, string expected)
        => await AssertAssignedAsync(statement, $"Completed | {expected} |");

    // an owner that is Nothing, a value the property's type does not hold, and an error the property raises once it is assigned: the handler is given the
    // error, and the property holds what it held, or what it was given before the error.
    [TestMethod]
    [DataRow("B.Nobody.Value = K", "91/0")]
    [DataRow("B.Child.Value = 4\nD = 3000000000#\nB.Child.Value = D", "let4 ; 6/4")]
    [DataRow("Dim V As Variant\nV = \"x\"\nB.Child.Value = 4\nB.Child.Value = V", "let4 ; 13/4")]
    [DataRow("B.Child.Kept = 7", "5/7")]
    public async Task AnErrorOfTheAssignment_IsGivenToTheHandler(string statements, string expected)
        => await AssertWorkAsync($"On Error Resume Next\n{statements}\nDebug.Print Err.Number & \"/\" & B.Child.Value", times: 1,
            $"Completed | {expected} ; t1/0 ;");

    // the error names the same line, and the same procedures on the stack, in both runs.
    [TestMethod]
    public async Task AnErrorNothingHandles_IsRaisedAtItsStatement()
        => await AssertWorkAsync("B.Nobody.Value = K", times: 1, " | 91 ");

    // a property of an Object that has no Property Let is an error of the statement as it runs.
    [TestMethod]
    public async Task APropertyWithNoPropertyLet_IsWhatTheInterpreterSays()
        => await AssertWorkAsync("On Error Resume Next\nO.Sealed = K\nDebug.Print \"e\" & Err.Number", times: 1, expected: null);

    // a Property Let that assigns itself on the object a property returns: 3 + 2 + 1 + 0.
    [TestMethod]
    public async Task APropertyLetThatAssignsItself_IsCalledAgain()
        => await AssertWorkAsync("B.Child.Deep = 3", times: 1, "Completed | t1/0 ; end0/6/False |");
}
