using RDCore.Runtime.Compiled;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.CompiledDirectCallTests;
using static RDCore.Tests.Cli.CompiledErrorHandlingTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// The reference compiled code gives a variable, a parameter or a function result is the one it read, as it is (MS-VBAL §5.4.3.9, §5.5.2.2): each names the
/// same object, whatever object type it is declared as, an object of a class that is not of that type is refused, and each object is let go of, its
/// <c>Terminate</c> run, where the interpreter lets go of it. Nothing is allocated to pass a reference on.
/// </summary>
[TestClass]
public sealed class CompiledObjectReferenceTests
{
    private static readonly (string Name, string Source)[] Classes =
    [
        ("IShape", ModuleWorkspace.ClassModule("IShape", "Option Explicit", "Public Function Sides() As Long", "End Function")),
        ("Widget", ModuleWorkspace.ClassModule("Widget",
            "Option Explicit",
            "Implements IShape",
            "Public Name As String",
            "Public Size As Long",
            "Public Function Itself() As Widget",
            "    Set Itself = Me",
            "End Function",
            "Private Function IShape_Sides() As Long",
            "    IShape_Sides = 4",
            "End Function")),
        ("Plain", ModuleWorkspace.ClassModule("Plain", "Option Explicit", "Public Name As String")),

        // one that calls for an object while it is destroyed, in a statement of its own.
        ("Noisy", ModuleWorkspace.ClassModule("Noisy",
            "Option Explicit",
            "Public Name As String",
            "Private Sub Class_Terminate()",
            "    Debug.Print \"bye \" & PlainOf(Name).Name",
            "End Sub")),
    ];

    private const string Functions = """
        Private Sub TakeWidget(ByVal W As Widget)
        End Sub
        Private Sub TakeShape(ByVal S As IShape)
        End Sub
        Private Sub TakeObject(ByVal O As Object)
        End Sub
        Private Function SameWidget(ByVal W As Widget) As Widget
            Set SameWidget = W
        End Function
        Private Function ShapeOf(ByVal O As Object) As IShape
            Set ShapeOf = O
        End Function
        Private Function ObjectOf(ByVal S As IShape) As Object
            Set ObjectOf = S
        End Function
        Private Sub WithinSub(ByVal W As Widget)
            With W
            End With
        End Sub
        Private Function WithinWidget(ByVal W As Widget) As Widget
            With W
                Set WithinWidget = .Itself()
            End With
        End Function
        Private Sub Grow(ByVal W As Widget)
            W.Size = W.Size + 1
        End Sub
        Private Function SizedWidget(ByVal W As Widget) As Widget
            Set SizedWidget = W
            SizedWidget.Size = SizedWidget.Size + 1
        End Function
        Private Function NoWidget(ByVal W As Widget) As Widget
            Set NoWidget = W
            Set NoWidget = Nothing
        End Function
        Public Function PlainOf(ByVal Name As String) As Plain
            Dim Made As Plain
            Set Made = New Plain
            Made.Name = Name
            Set PlainOf = Made
        End Function
        Private Function NoisyOf(ByVal Name As String) As Noisy
            Dim Made As Noisy
            Set Made = New Noisy
            Made.Name = Name
            Set NoisyOf = Made
        End Function
        """;

    // the program, Main with the statements given and the functions above, run both ways: each prints what is expected.
    private static async Task AssertPrintsAsync(string expected, params string[] statements)
        => _ = await AssertAlikeAsync(Program(["Public Sub Main()", .. statements, "End Sub", .. Functions.Split('\n').Select(line => line.TrimEnd('\r'))]),
            classes: Classes, expected: $"| {expected} |");

    // a parameter and a function result of a class, of an interface it implements and of Object are given the same object.
    [TestMethod]
    public Task AReferenceGivenOn_IsTheSameObject_WhateverObjectTypeItIsDeclaredAs()
        => AssertPrintsAsync("True True True 4 ; duck",
            "    Dim W As Widget, S As IShape, O As Object",
            "    Set W = New Widget",
            "    W.Name = \"duck\"",
            "    Set S = ShapeOf(W)",
            "    Set O = ObjectOf(S)",
            "    Debug.Print S Is W; \" \"; O Is W; \" \"; SameWidget(W).Itself() Is ObjectOf(W); S.Sides()",
            "    Set W = Nothing",
            "    Set W = O",
            "    Debug.Print W.Name");

    // MS-VBAL §5.5.2.2: a value that is not an object of the declared type is error 13, and one that is not an object at all error 424. Nothing is assigned.
    [TestMethod]
    public Task AValueThatIsNotAnObjectOfTheDeclaredType_IsRefused_AndLeavesWhatWasHeld()
        => AssertPrintsAsync("13 True ; 13 True ; 424 True",
            "    Dim S As IShape, W As Widget, O As Object, V As Variant",
            "    Set W = New Widget",
            "    Set S = W",
            "    Set O = New Plain",
            "    V = 5",
            "    On Error Resume Next",
            "    Set S = ShapeOf(O)",
            "    Debug.Print Trim$(Err.Number); \" \"; S Is W",
            "    Err.Clear",
            "    Set S = O",
            "    Debug.Print Trim$(Err.Number); \" \"; S Is W",
            "    Err.Clear",
            "    Set S = V",
            "    Debug.Print Trim$(Err.Number); \" \"; S Is W");

    // MS-VBAL §5.3.1: the function result variable is what it was last Set to, Nothing included, and a member of Nothing is error 91.
    [TestMethod]
    public Task AFunctionResultSetToNothingLast_IsNothing()
        => AssertPrintsAsync("True ; 91 ; duck",
            "    Dim W As Widget",
            "    Set W = New Widget",
            "    W.Name = \"duck\"",
            "    Debug.Print NoWidget(W) Is Nothing",
            "    On Error Resume Next",
            "    Debug.Print NoWidget(W).Name",
            "    Debug.Print Trim$(Err.Number)",
            "    Debug.Print W.Name");

    // MS-VBAL §5.3.1.10: what a statement's calls returned is let go of when the statement is over, in the order it was returned in. A Terminate that runs
    // then calls for an object too, which its own statement lets go of; an object a variable holds as well is let go of with the variable.
    [TestMethod]
    public Task WhatAStatementsCallsReturned_IsLetGoOfAfterIt_WhileEachTerminateCallsForAnObject()
        => AssertPrintsAsync("ab ; bye a ; bye b ; c ; bye c ; kept ; bye d ; kept ; bye kept ; end",
            "    Dim K As Noisy, P As Plain",
            "    Debug.Print NoisyOf(\"a\").Name & NoisyOf(\"b\").Name",
            "    Debug.Print NoisyOf(\"c\").Name",
            "    Set K = NoisyOf(\"kept\")",
            "    Debug.Print K.Name",
            "    Set P = PlainOf(NoisyOf(\"d\").Name)",
            "    Debug.Print K.Name",
            "    Set K = Nothing",
            "    Debug.Print \"end\"");

    // each loop gives a reference on, as many times as it turns: a long loop allocates no more than a short one.
    // no other test runs beside it: a collection that another test's allocations bring on in the middle of a loop shows in what the thread of the run
    // allocated.
    [TestMethod]
    [DoNotParallelize]
    [DataRow("TakeWidget W", DisplayName = "to a parameter of its class")]
    [DataRow("TakeShape W", DisplayName = "to a parameter of an interface it implements")]
    [DataRow("TakeObject W", DisplayName = "to a parameter declared As Object")]
    [DataRow("Set R = W: Set R = Other", DisplayName = "to a variable")]
    [DataRow("Set S = W: Set S = Other", DisplayName = "to a variable of an interface it implements")]
    [DataRow("Set R = W: Set R = Nothing", DisplayName = "to a variable, and Nothing")]
    [DataRow("Set R = SameWidget(W): Set R = SameWidget(Other)", DisplayName = "to a function result")]
    [DataRow("Set R = W.Itself(): Set R = Other.Itself()", DisplayName = "to a function result, Me")]
    [DataRow("Set R = NoWidget(W)", DisplayName = "to a function result, then Nothing")]
    [DataRow("WithinSub W", DisplayName = "to a With block")]
    [DataRow("Set R = WithinWidget(W): Set R = WithinWidget(Other)", DisplayName = "to a function result, a member of a With block")]
    [DataRow("Set R = SizedWidget(W): Set R = SizedWidget(Other)", DisplayName = "to a function result, its member assigned through the function's name")]
    [DataRow("Grow W: Grow Other", DisplayName = "to a parameter, its member read and assigned, two objects in turn")]
    public async Task GivingAReferenceOn_AllocatesNothing(string statement)
    {
        CompiledExecutionTests.RequirePayloads();
        const int Short = 100;
        const int Long = 2100;
        const int Longs = 3;
        var probe = new ProbeLibrary();
        var program = Program(["Public Sub Main()", $"    Turn {Short}", $"    Turn {Short}", .. Enumerable.Repeat($"    Turn {Long}", Longs), "End Sub",
            "Private Sub Turn(ByVal N As Long)",
            "    Dim I As Long, W As Widget, Other As Widget, R As Widget, S As IShape",
            "    Set W = New Widget",
            "    Set Other = New Widget",
            "    Probe.Mark \"begun\"",
            "    For I = 1 To N",
            $"        {statement}",
            "    Next",
            "    Probe.Mark \"done\"",
            "End Sub",
            .. Functions.Split('\n').Select(line => line.TrimEnd('\r'))]);
        await ModuleWorkspace.InspectAsync(Classes, program, (_, run, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.Completed, run.Outcome, run.ErrorMessage);
            return Task.CompletedTask;
        }, libraries: probe.Libraries, engine: VBExecutionEngine.Compiled);

        // the first run makes what the others use again. Under the random walk-back the interpreter runs some of the turns, which is what that run is for.
        Assert.HasCount(2 * (2 + Longs), probe.AllocatedAtMarks, "a mark before each loop and one after it");
        if (!CompiledExecution.HandsOverAtRandom)
        {
            // what each turn allocates shows in every long loop; what is done once in a run, such as a look at the stack that gives the loop's activation its
            // frame, shows in one.
            var marks = probe.AllocatedAtMarks;
            var each = Enumerable.Range(2, Longs)
                .Select(loop => (marks[(2 * loop) + 1] - marks[2 * loop] - (marks[3] - marks[2])) / (double)(Long - Short))
                .ToArray();
            Assert.IsLessThan(1d, each.Min(), $"each turn allocated {string.Join(", ", each.Select(one => $"{one:N1}"))} bytes in the long loops");
        }
    }
}
