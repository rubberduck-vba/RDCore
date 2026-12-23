using RDCore.Runtime.Compiled;
using static RDCore.Tests.Cli.CompiledErrorHandlingTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// A <c>Let</c> or a <c>Set</c> of a property of the procedure's own class, named alone (<c>Size = 3</c>, MS-VBAL §5.4.3.8, §5.4.3.9): compiled code calls
/// the <c>Property Let</c> or the <c>Property Set</c> on the object whose code runs, a <c>Private</c> one included, as it calls it named through <c>Me</c>.
/// A program prints what the interpreter prints, whichever way the property is named.
/// </summary>
[TestClass]
public sealed class CompiledOwnPropertyLetTests
{
    private static (string Name, string Source)[] Panel(params string[] work) =>
    [
        ("Panel", ModuleWorkspace.ClassModule("Panel",
        [
            "Option Explicit",
            "Private mSize As Long",
            "Private mCaption As String",
            "Private mView As Panel",
            "Private mCalls As Long",
            "Public Property Get Size() As Long",
            "    Size = mSize",
            "End Property",
            "Public Property Let Size(ByVal Value As Long)",
            "    mSize = Value",
            "End Property",
            "Private Property Get Hidden() As Long",
            "    Hidden = mSize * 10",
            "End Property",
            "Private Property Let Hidden(ByVal Value As Long)",
            "    mSize = Value",
            "End Property",
            "Public Property Get Caption() As String",
            "    Caption = mCaption",
            "End Property",
            "Public Property Let Caption(ByVal Value As String)",
            "    mCaption = Value",
            "End Property",
            "Public Property Get View() As Panel",
            "    Set View = mView",
            "End Property",
            "Public Property Set View(ByVal Value As Panel)",
            "    Set mView = Value",
            "End Property",
            "Public Property Get Loud() As Long",
            "    Loud = mSize",
            "End Property",
            "Public Property Let Loud(ByVal Value As Long)",
            "    Debug.Print \"let\" & Value",
            "    mSize = Value",
            "End Property",
            "Public Property Let WriteOnly(ByVal Value As Double)",
            "    Debug.Print \"wrote\" & Value",
            "End Property",
            "Public Property Get Kept() As Long",
            "    Kept = mSize",
            "End Property",
            "Public Property Let Kept(ByVal Value As Long)",
            "    mSize = Value",
            "    Err.Raise 5",
            "End Property",
            "Public Property Get Depth() As Long",
            "    Depth = 40",
            "    Depth = Depth + mSize",
            "End Property",
            "Public Property Let Depth(ByVal Value As Long)",
            "    mSize = mSize + Value",
            "    If Value > 0 Then Depth = Value - 1",
            "End Property",
            "Public Function Counted() As Long",
            "    mCalls = mCalls + 1",
            "    Debug.Print \"value\" & mCalls",
            "    Counted = mCalls",
            "End Function",
            "Public Sub Lets(ByVal Times As Long)",
            "    Dim I As Long",
            "    For I = 1 To Times",
            "        Size = I * 2",
            "        Hidden = Size + I",
            "        Caption = \"c\" & I",
            "        Set View = Nothing",
            "    Next",
            "End Sub",
            "Public Sub Makes(ByVal Other As Panel, ByVal Times As Long)",
            "    Dim I As Long",
            "    For I = 1 To Times",
            "        Set View = New Panel",
            "        Set Other.View = New Panel",
            "    Next",
            "End Sub",
            "Public Sub Work()",
            .. work.Select(static line => "    " + line),
            "End Sub",
        ])),
    ];

    private static string MainOf(params string[] lines)
        => "Public Sub Main()\r\n" + string.Concat(lines.Select(static line => $"    {line}\r\n")) + "End Sub\r\n";

    // the statements of Work, one to a line of the row, run on a Panel made for them.
    private static async Task AssertWorkAsync(string work, string? expected)
        => await AssertAlikeAsync(MainOf("Dim P As Panel", "Set P = New Panel", "P.Work"), Panel(work.Split('\n')), expected);

    // the interpreter runs no statement of the procedure, neither on its own nor as a support call.
    [TestMethod]
    [DataRow("Lets", "P.Lets 3: Debug.Print P.Size & \"/\" & P.Caption & \"/\" & (P.View Is Nothing)", "9/c3/True")]
    [DataRow("Makes", "P.Makes Q, 3: Debug.Print TypeName(P.View) & \"/\" & TypeName(Q.View) & \"/\" & (P.View Is Q.View)", "Panel/Panel/False")]
    public async Task APropertyNamedAlone_IsAssignedByCompiledCodeAlone(string procedure, string line, string expected)
    {
        var compiled = await AssertAlikeAsync(MainOf("Dim P As Panel, Q As Panel", "Set P = New Panel", "Set Q = New Panel", line), Panel(), expected);

        Assert.IsTrue(compiled.TryGetValue(procedure, out var result), $"{procedure} was not called");
        var body = result.Body ?? throw new AssertFailedException($"{procedure}: {string.Join("; ", result.Reasons.Select(reason => $"{reason.Kind} {reason.Detail}"))}");

        // under the random walk-back any activation may be handed to the interpreter, which is what that run is for.
        if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.AreEqual("stepped 0, recoveries 0, walk-backs 0, support calls 0",
                $"stepped {result.Stepped.Count}, recoveries {body.Recoveries}, walk-backs {body.WalkBacks}, support calls {body.SupportCallsMade}");
        }
    }

    // each row is run with the property named alone and through Me: both print the same.
    [TestMethod]
    [DataRow("~Size = 3\nDebug.Print \"v\" & Size", "v3")]
    [DataRow("~Caption = \"a\" & Size\nDebug.Print Caption", "a0")]
    [DataRow("Set ~View = New Panel\nView.Size = 7\nDebug.Print View.Size & \"/\" & Size\nSet ~View = Nothing\nDebug.Print View Is Nothing", "7/0 ; True")]
    [DataRow("Set ~View = Me\nDebug.Print View Is Me\nSet ~View = Nothing", "True")]
    [DataRow("~Depth = 3\nDebug.Print \"v\" & Depth", "v46")]
    [DataRow("~WriteOnly = 2.5", "wrote2.5")]
    [DataRow("Dim E As Boolean\nE = True\n~Size = E\nDebug.Print \"v\" & Size", "v-1")]
    public async Task APropertyNamedAlone_IsAssignedAsItIsThroughMe(string work, string expected)
    {
        await AssertWorkAsync(work.Replace("~", ""), $"Completed | {expected} |");
        await AssertWorkAsync(work.Replace("~", "Me."), $"Completed | {expected} |");
    }

    // MS-VBA evaluates the value, its calls made once, then calls the property (observed in Excel).
    [TestMethod]
    [DataRow("~Loud = Counted()", "value1 ; let1")]
    [DataRow("~Loud = Counted() * 5 + 1", "value1 ; let6")]
    public async Task AValueThatCalls_IsEvaluatedOnceBeforeThePropertyIsCalled(string work, string expected)
    {
        await AssertWorkAsync(work.Replace("~", ""), $"Completed | {expected} |");
        await AssertWorkAsync(work.Replace("~", "Me."), $"Completed | {expected} |");
    }

    // an error raised in the property is the statement's, which is not run again; and a value the parameter does not hold is not given to the property.
    [TestMethod]
    [DataRow("On Error Resume Next\nKept = 7\nDebug.Print Err.Number & \"/\" & Size", "5/7")]
    [DataRow("Dim L As Double\nL = 3000000000#\nSize = 4\nOn Error Resume Next\nSize = L\nDebug.Print Err.Number & \"/\" & Size", "6/4")]
    [DataRow("Dim T As String\nT = \"x\"\nSize = 4\nOn Error Resume Next\nSize = T\nDebug.Print Err.Number & \"/\" & Size", "13/4")]
    public async Task AnErrorOfTheAssignment_IsRaisedOnce(string work, string expected)
        => await AssertWorkAsync(work, $"Completed | {expected} |");

    // the error names the same line, and the same procedures on the stack, in both runs.
    [TestMethod]
    public async Task AnErrorNothingHandles_IsRaisedAtItsStatement()
        => await AssertWorkAsync("Size = 1\nKept = 2\nSize = 3", " | 5 ");

    // values the interpreter assigns: a Variant, and a Double expression given to a property that has no Property Get.
    [TestMethod]
    [DataRow("Dim V As Variant\nV = 3\nSize = V\nDebug.Print \"v\" & Size")]
    [DataRow("Dim D As Double\nD = 0.1\nWriteOnly = D * 3")]
    public async Task AValueCompiledCodeDoesNotGive_IsWhatTheInterpreterGives(string work)
        => await AssertWorkAsync(work, expected: null);

    // MS-VBAL §5.3.1.1: a Private property is reached by its name alone, from the class's own code.
    [TestMethod]
    public async Task APrivateProperty_IsAssigned()
        => await AssertWorkAsync("Hidden = 3\nDebug.Print \"v\" & Hidden", "Completed | v30 |");

    // MS-VBAL §5.6.10: a local variable of the property's name is the variable, and the property is called through Me.
    [TestMethod]
    public async Task ALocalOfThePropertysName_IsTheVariable()
        => await AssertWorkAsync("Dim Loud As Long\nLoud = 3\nDebug.Print \"v\" & Loud & \"/\" & Size", "Completed | v3/0 |");
}
