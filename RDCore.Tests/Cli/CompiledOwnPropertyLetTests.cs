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
            "Public Property Get Sealed() As Variant",
            "    Sealed = 1",
            "End Property",
            "Public Property Let WriteOnly(ByVal Value As Long)",
            "    Debug.Print \"wrote\" & Value",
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

    // MS-VBA evaluates the value, its calls made once, then calls the property (observed in Excel).
    [TestMethod]
    [DataRow("~Loud = Counted()", "value1 ; let1")]
    [DataRow("~Loud = Counted() * 5 + 1", "value1 ; let6")]
    public async Task AValueThatCalls_IsEvaluatedOnceBeforeThePropertyIsCalled(string work, string expected)
    {
        await AssertWorkAsync(work.Replace("~", ""), $"Completed | {expected} |");
        await AssertWorkAsync(work.Replace("~", "Me."), $"Completed | {expected} |");
    }

    // the property holds what it was given before the error, and a value its parameter does not hold is not given to it.
    [TestMethod]
    [DataRow("On Error Resume Next\nKept = 7\nDebug.Print Err.Number & \"/\" & Size", "5/7")]
    [DataRow("Dim L As Double\nL = 3000000000#\nSize = 4\nOn Error Resume Next\nSize = L\nDebug.Print Err.Number & \"/\" & Size", "6/4")]
    [DataRow("Dim T As String\nT = \"x\"\nSize = 4\nOn Error Resume Next\nSize = T\nDebug.Print Err.Number & \"/\" & Size", "13/4")]
    public async Task AnErrorOfTheAssignment_IsGivenToTheHandler(string work, string expected)
        => await AssertWorkAsync(work, $"Completed | {expected} |");

    // the error names the same line, and the same procedures on the stack, in both runs.
    [TestMethod]
    public async Task AnErrorNothingHandles_IsRaisedAtItsStatement()
        => await AssertWorkAsync("Size = 1\nKept = 2\nSize = 3", " | 5 ");

    // a property of the Variant type with no Property Let is an error of the statement as it runs, where one of a scalar type is refused as it compiles.
    [TestMethod]
    public async Task APropertyWithNoPropertyLet_IsWhatTheInterpreterSays()
        => await AssertWorkAsync("On Error Resume Next\nSealed = 3\nDebug.Print \"e\" & Err.Number", expected: null);

    // the name of the property inside its own Property Let is the property, called again: 40 + 3 + 2 + 1 + 0.
    [TestMethod]
    public async Task APropertyLetThatAssignsItsOwnProperty_CallsItself()
        => await AssertWorkAsync("Depth = 3\nDebug.Print \"v\" & Depth", "Completed | v46 |");

    // MS-VBAL §5.3.1.1: a Private property is reached by its name alone, from the class's own code.
    [TestMethod]
    public async Task APrivateProperty_IsAssigned()
        => await AssertWorkAsync("Hidden = 3\nDebug.Print \"v\" & Hidden", "Completed | v30 |");

    // MS-VBAL §5.6.10: a local variable of the property's name is the variable, and the property is not called.
    [TestMethod]
    public async Task ALocalOfThePropertysName_IsTheVariable()
        => await AssertWorkAsync("Dim Loud As Long\nLoud = 3\nDebug.Print \"v\" & Loud & \"/\" & Size", "Completed | v3/0 |");

    // the product is a little less than 3.5 in the extended format, and 3.5 as a Double: given to a property that has no Property Get, it is converted once,
    // to the type of the Property Let's parameter, and is 3 (observed in Excel).
    [TestMethod]
    public async Task AProductGivenToAPropertyThatCannotBeRead_IsRoundedAsTheInterpreterRoundsIt()
        => await AssertWorkAsync("Dim D As Double, E As Double\nD = 1 + 2 ^ -27\nE = 3.5 - 3.5 * 2 ^ -27\nWriteOnly = D * E", expected: null);
}
