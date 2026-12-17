using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §5.3.1.11</strong>: an array parameter is a second name for the caller's array, so a procedure given an array that is a field of a
/// record reads and writes that field: its elements, a <c>ReDim</c> and an <c>Erase</c> are the record's. Each case runs beside the same program with
/// an array variable, which prints the same, in both engines.
/// </summary>
[TestClass]
public sealed class RecordArrayFieldArgumentTests
{
    private const string Header =
        "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\n"
        + "Private Type TPt\r\n    X As Long\r\nEnd Type\r\n"
        + "Private Type TInner\r\n    Arr(0 To 2) As Long\r\nEnd Type\r\n"
        + "Private Type TFirst\r\n    Arr(0 To 2) As Long\r\n    After As Long\r\nEnd Type\r\n"
        + "Private Type TRec\r\n    Fixed(0 To 2) As Long\r\n    Dyn() As Long\r\n    S() As String\r\n    V() As Variant\r\n    O() As Object\r\n    P() As TPt\r\n"
        + "    Inner As TInner\r\nEnd Type\r\n"
        + "Private M As TRec\r\n"
        + "Private Sub Fill(A() As Long, ByVal V As Long)\r\n    A(1) = V\r\nEnd Sub\r\n"
        + "Private Sub FillS(A() As String)\r\n    A(1) = \"x\"\r\nEnd Sub\r\n"
        + "Private Sub FillV(A() As Variant)\r\n    A(1) = \"v\"\r\nEnd Sub\r\n"
        + "Private Sub FillO(A() As Object)\r\n    Set A(1) = New Collection\r\nEnd Sub\r\n"
        + "Private Sub FillP(A() As TPt)\r\n    A(1).X = 4\r\nEnd Sub\r\n"
        + "Private Sub Grow(A() As Long)\r\n    ReDim Preserve A(0 To 4)\r\n    A(4) = 8\r\nEnd Sub\r\n"
        + "Private Sub Redimmer(A() As Long)\r\n    ReDim A(0 To 4)\r\nEnd Sub\r\n"
        + "Private Sub Wipe(A() As Long)\r\n    Erase A\r\nEnd Sub\r\n"
        + "Private Sub Vp(A As Variant)\r\n    A(1) = 3\r\nEnd Sub\r\n"
        + "Private Sub PassOn(A() As Long)\r\n    Fill A, 9\r\nEnd Sub\r\n"
        + "Private Sub Two(A() As Long, B() As Long)\r\n    A(0) = 1\r\n    Debug.Print B(0)\r\nEnd Sub\r\n"
        + "Private Sub Pa(ParamArray P() As Variant)\r\n    On Error Resume Next\r\n    P(0)(1) = 5\r\n    Debug.Print Err.Number\r\nEnd Sub\r\n"
        + "Private Sub Other(A() As Integer)\r\n    A(1) = 6\r\nEnd Sub\r\n"
        + "Private Function N(A() As Long) As Long\r\n    A(0) = 3\r\n    N = UBound(A)\r\nEnd Function\r\n";

    private const string DynL = "Dim R As TRec: ReDim R.Dyn(0 To 2)";
    private const string CtlDynL = "Dim Q() As Long: ReDim Q(0 To 2)";
    private const string CtlFixL = "Dim Q(0 To 2) As Long";

    private static string Program(string main) => Header + "Public Sub Main()\r\n    On Error Resume Next\r\n    " + main + "\r\nEnd Sub\r\n";

    private static async Task<string> RunAsync(string main, VBExecutionEngine engine, IReadOnlyList<(string Name, string Source)>? classes = null)
        => string.Join("|", await ModuleWorkspace.RunAsync(classes ?? [], Program(main), engine));

    // declaration of the record, the field it is given as, the same as a variable, what the procedure does (@ is the array), and what both print.
    public static IEnumerable<object[]> Cases()
    {
        yield return ["fixed field, element written", "Dim R As TRec", "R.Fixed", CtlFixL, "Fill @, 5: Debug.Print @(1)", "5"];
        yield return ["resizable field, element written", DynL, "R.Dyn", CtlDynL, "Fill @, 5: Debug.Print @(1)", "5"];
        yield return ["resizable field, ReDim Preserve in the procedure", DynL, "R.Dyn", CtlDynL, "Grow @: Debug.Print UBound(@); @(4)", "4  8"];
        yield return ["resizable field, ReDim in the procedure", DynL, "R.Dyn", CtlDynL, "Redimmer @: Debug.Print UBound(@)", "4"];
        yield return ["resizable field, Erase in the procedure", DynL, "R.Dyn", CtlDynL, "Wipe @: Debug.Print UBound(@): Debug.Print Err.Number", "9"];
        yield return ["fixed field, ReDim in the procedure", "Dim R As TRec", "R.Fixed", CtlFixL, "Redimmer @: Debug.Print Err.Number; UBound(@)", "10  2"];
        yield return ["String elements", "Dim R As TRec: ReDim R.S(0 To 2)", "R.S", "Dim Q() As String: ReDim Q(0 To 2)", "FillS @: Debug.Print @(1)", "x"];
        yield return ["Variant elements", "Dim R As TRec: ReDim R.V(0 To 2)", "R.V", "Dim Q() As Variant: ReDim Q(0 To 2)", "FillV @: Debug.Print @(1)", "v"];
        yield return ["object elements", "Dim R As TRec: ReDim R.O(0 To 2)", "R.O", "Dim Q() As Object: ReDim Q(0 To 2)", "FillO @: Debug.Print TypeName(@(1))", "Collection"];
        yield return ["record elements", "Dim R As TRec: ReDim R.P(0 To 2)", "R.P", "Dim Q() As TPt: ReDim Q(0 To 2)", "FillP @: Debug.Print @(1).X", "4"];
        yield return ["a Variant parameter, fixed field", "Dim R As TRec", "R.Fixed", CtlFixL, "Vp @: Debug.Print @(1)", null!];
        yield return ["a Variant parameter, resizable field", DynL, "R.Dyn", CtlDynL, "Vp @: Debug.Print @(1)", null!];
        yield return ["a ParamArray element", DynL, "R.Dyn", CtlDynL, "Pa @: Debug.Print @(1)", null!];
        yield return ["an array of another type", "Dim R As TRec", "R.Fixed", CtlFixL, "Other @: Debug.Print @(1)", null!];
        yield return ["passed on", DynL, "R.Dyn", CtlDynL, "PassOn @: Debug.Print @(1)", "9"];
        yield return ["the same field twice in a call", "Dim R As TRec", "R.Fixed", CtlFixL, "Two @, @", "1"];
        yield return ["the field read in the statement", "Dim R As TRec", "R.Fixed", CtlFixL, "Debug.Print N(@) + @(0)", "5"];
        yield return ["a library function that reads", "Dim R As TRec", "R.Fixed", CtlFixL, "Debug.Print UBound(@)", "2"];
        yield return ["Join of a String field", "Dim R As TRec: ReDim R.S(0 To 1): R.S(0) = \"a\": R.S(1) = \"b\"", "R.S", "Dim Q() As String: ReDim Q(0 To 1): Q(0) = \"a\": Q(1) = \"b\"", "Debug.Print Join(@, \",\")", "a,b"];
        yield return ["a module's record", "ReDim M.Dyn(0 To 2)", "M.Dyn", CtlDynL, "Fill @, 5: Debug.Print @(1)", "5"];
        yield return ["a record in a record", "Dim R As TRec", "R.Inner.Arr", CtlFixL, "Fill @, 5: Debug.Print @(1)", "5"];
        yield return ["an element of an array of records", "Dim RS(1 To 2) As TRec", "RS(2).Fixed", CtlFixL, "Fill @, 5: Debug.Print @(1)", "5"];
        yield return ["the first field of a record", "Dim F As TFirst", "F.Arr", CtlFixL, "Fill @, 5: Debug.Print @(1); F.After", "5  0"];
        yield return ["a field after others", "Dim R As TRec", "R.Fixed", CtlFixL, "Fill @, 5: Debug.Print @(1)", "5"];
    }

    public static string CaseName(System.Reflection.MethodInfo method, object[] data) => (string)data[0];

    [TestMethod]
    [DynamicData(nameof(Cases), DynamicDataDisplayName = nameof(CaseName))]
    public async Task AnArrayFieldGivenToAnArrayParameter_IsTheCallersArray_AsAVariableIs(
        string name, string declaration, string field, string controlDeclaration, string operation, string? expected)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var control = await RunAsync(controlDeclaration + ": " + operation.Replace("@", "Q"), engine);
            var written = await RunAsync(declaration + ": " + operation.Replace("@", field), engine);
            Assert.AreEqual(control, written, $"{name}, {engine}: the field and a variable");
            if (expected is not null)
            {
                Assert.AreEqual(expected, written, $"{name}, {engine}");
            }
        }
    }

    [TestMethod]
    [DataRow("With R: Fill .Fixed, 5: Debug.Print .Fixed(1): End With", "5", DisplayName = "With r")]
    [DataRow("With RS(1): Fill .Fixed, 5: Debug.Print .Fixed(1): End With", "5", DisplayName = "With an element of an array of records")]
    [DataRow("With R: Fill .Fixed, 5: End With: Debug.Print R.Fixed(1)", "5", DisplayName = "With r, read after")]
    public async Task AnArrayFieldInAWithBlock_IsTheCallersArray(string body, string expected)
    {
        var main = "Dim R As TRec, RS(1 To 2) As TRec: " + body;
        Assert.AreEqual(expected, await RunAsync(main, VBExecutionEngine.Interpreter), "interpreted");
        Assert.AreEqual(expected, await RunAsync(main, VBExecutionEngine.Compiled), "compiled");
    }

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AnArrayFieldOfTheRecordOfMe_IsTheCallersArray(VBExecutionEngine engine)
    {
        var holder = "Option Explicit\r\nPrivate Type TH\r\n    Fixed(0 To 2) As Long\r\nEnd Type\r\nPrivate R As TH\r\n"
            + "Private Sub Fill(A() As Long, ByVal V As Long)\r\n    A(1) = V\r\nEnd Sub\r\n"
            + "Public Sub Run()\r\n    Fill Me.R.Fixed, 5\r\n    Fill R.Fixed, R.Fixed(1) + 1\r\n    Debug.Print R.Fixed(1)\r\nEnd Sub\r\n";
        var classes = new[] { ("Holder", "Attribute VB_Name = \"Holder\"\r\n" + holder) };
        Assert.AreEqual("6", await RunAsync("Dim H As New Holder: H.Run", engine, classes));
    }
}
