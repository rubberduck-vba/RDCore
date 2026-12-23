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
}
