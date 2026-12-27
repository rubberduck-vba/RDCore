using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// RD-VBAL §5.4.2.10, MS-VBAL §5.4.2.10: of an object, the selector of a <c>Select Case</c> is the value of its default member, read once at the
/// <c>Select</c>, and an error reading it is the <c>Select</c>'s. Each row runs on both engines.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.4.2.10 Select Case Statement")]
public sealed class SelectCaseObjectSelectorTests
{
    private static readonly (string Name, string Source)[] Classes =
    [
        ("Counter", ClassModule("Counter", "Public N As Long", "Public Fails As Boolean",
            "Public Property Get Value() As Long", "Attribute Value.VB_UserMemId = 0",
            "    N = N + 1", "    If Fails Then Err.Raise 1000", "    Value = 2", "End Property")),
        ("Box", ClassModule("Box", "Public Held As Variant", "Public N As Long",
            "Public Property Get Value() As Variant", "Attribute Value.VB_UserMemId = 0",
            "    N = N + 1", "    If IsObject(Held) Then Set Value = Held Else Value = Held", "End Property",
            "Private Sub Class_Terminate()", "    Debug.Print \"terminated\"", "End Sub")),
        ("Plain", ClassModule("Plain", "Public X As Long")),
    ];

    private static async Task AssertBothAsync(string expected, params string[] main)
    {
        CompiledExecutionTests.RequirePayloads();

        var program = StandardModule("Program",
        [
            "Private b As Box",
            "Private Function Make(ByVal held As Variant) As Box", "    Set Make = New Box",
            "    If IsObject(held) Then Set Make.Held = held Else Make.Held = held", "End Function",
            "Private Function Change() As Long", "    b.Held = 9", "    Set b = Make(9)", "    Change = 99", "End Function",
            "Private Function Release(ByRef o As Box) As Long", "    Set o = Nothing", "    Debug.Print \"released\"", "    Release = 99", "End Function",
            "Private Function Say(ByVal line As String) As Long", "    Debug.Print line", "    Say = 99", "End Function",
            "Private Function Er() As String", "    Er = Err.Number", "    Err.Clear", "End Function",
            "Public Sub Main()", .. main, "End Sub",
        ]);

        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var printed = await RunAsync(Classes, program, engine);
            Assert.AreEqual(expected, string.Join("/", printed), engine.ToString());
        }
    }

    // execution goes on after End Select, in no Case. Observed in Excel for Nothing, for a default member that raises and for a Collection held by an Object.
    [TestMethod]
    [DataRow("Dim o As Counter", "91", DisplayName = "Nothing, declared as its class")]
    [DataRow("Dim o As Object", "91", DisplayName = "Nothing, an Object")]
    [DataRow("Dim o As Variant: Set o = Nothing", "91", DisplayName = "Nothing, a Variant")]
    [DataRow("Dim o As New Counter: o.Fails = True", "1000", DisplayName = "the default member raises")]
    [DataRow("Dim o As Object: Set o = New Collection", "450", DisplayName = "a Collection held by an Object")]
    [DataRow("Dim o As New Collection", "450", DisplayName = "a Collection")]
    [DataRow("Dim o As New Plain", "438", DisplayName = "no default member")]
    [DataRow("Dim o As Box: Set o = Make(New Plain)", "13/terminated", DisplayName = "the default member returns an object with no value")]
    public async Task ASelectorWithNoValue_IsTheSelectsError(string declared, string expected)
        => await AssertBothAsync(expected,
            "    On Error Resume Next",
            $"    {declared}",
            "    Select Case o",
            "    Case 1: Debug.Print \"first\"",
            "    Case Else: Debug.Print \"else\"",
            "    End Select",
            "    Debug.Print Er()");

    // one read, however many Cases compare it, and when none does. Observed in Excel, also with only a Case Else; the Select with no Case follows the same
    // rule.
    [TestMethod]
    [DataRow("Dim o As Counter: Set o = c", DisplayName = "declared as its class")]
    [DataRow("Dim o As Object: Set o = c", DisplayName = "an Object")]
    [DataRow("Dim o As Variant: Set o = c", DisplayName = "a Variant")]
    public async Task TheDefaultMember_IsReadOnce(string declared)
        => await AssertBothAsync("else/1/else/1/1",
            "    Dim c As New Counter",
            $"    {declared}",
            "    Select Case o",
            "    Case 5, 6: Debug.Print \"first\"",
            "    Case 7 To 8: Debug.Print \"second\"",
            "    Case Is > 9: Debug.Print \"third\"",
            "    Case Else: Debug.Print \"else\"",
            "    End Select",
            "    Debug.Print c.N: c.N = 0",
            "    Select Case o",
            "    Case Else: Debug.Print \"else\"",
            "    End Select",
            "    Debug.Print c.N: c.N = 0",
            "    Select Case o",
            "    End Select",
            "    Debug.Print c.N");

    // observed in Excel: the value a default member As Variant returns is a Variant's.
    [TestMethod]
    [DataRow("Box", "1.7", DisplayName = "declared as its class, a fraction")]
    [DataRow("Box", "\"2.0\"", DisplayName = "declared as its class, a text")]
    [DataRow("Object", "1.7", DisplayName = "an Object, a fraction")]
    [DataRow("Object", "\"2.0\"", DisplayName = "an Object, a text")]
    [DataRow("Variant", "1.7", DisplayName = "a Variant, a fraction")]
    [DataRow("Variant", "\"2.0\"", DisplayName = "a Variant, a text")]
    public async Task AVariantsValue_IsComparedAsItIs(string declared, string value)
        => await AssertBothAsync("else/terminated",
            $"    Dim o As {declared}",
            "    Set o = Make(2)",
            "    Select Case o",
            $"    Case {value}: Debug.Print \"matched\"",
            "    Case Else: Debug.Print \"else\"",
            "    End Select");

    [TestMethod]
    [DataRow("Box", DisplayName = "declared as its class")]
    [DataRow("Object", DisplayName = "an Object")]
    public async Task ACaseThatChangesTheValueAndTheVariable_DoesNotChangeTheSelector(string declared)
        => await AssertBothAsync("old/terminated/terminated",
            "    Set b = Make(1)",
            $"    Dim o As {declared}",
            "    Set o = b",
            "    Select Case o",
            "    Case Change(): Debug.Print \"99\"",
            "    Case 1: Debug.Print \"old\"",
            "    Case 9: Debug.Print \"new\"",
            "    End Select",
            "    Set o = Nothing",
            "    Set b = Nothing");

    [TestMethod]
    public async Task ADefaultMemberThatReturnsAnObject_IsReadThroughIt_OnceEach()
        => await AssertBothAsync("matched/1/1/terminated/terminated",
            "    Dim inner As Box, outer As Box",
            "    Set inner = Make(5)",
            "    Set outer = Make(inner)",
            "    Select Case outer",
            "    Case 4: Debug.Print \"first\"",
            "    Case 5: Debug.Print \"matched\"",
            "    End Select",
            "    Debug.Print outer.N: Debug.Print inner.N");

    // RD-VBAL §5.4.2.10: a Null selector goes to Case Else without evaluating a Case.
    [TestMethod]
    public async Task ADefaultMemberThatReturnsNull_GoesToCaseElse()
        => await AssertBothAsync("terminated/else",
            "    Select Case Make(Null)",
            "    Case Say(\"evaluated\"): Debug.Print \"first\"",
            "    Case Else: Debug.Print \"else\"",
            "    End Select");

    // observed in Excel: the object a function returned ends right after the read, before the first Case, and a variable's when the variable lets go of it.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task TheObject_IsNotHeldByTheSelectCase(VBExecutionEngine engine)
    {
        CompiledExecutionTests.RequirePayloads();

        var thing = ClassModule("Thing", "Public N As Long",
            "Public Property Get Value() As Long", "Attribute Value.VB_UserMemId = 0", "    Told = Told & \"read \"", "    Value = N", "End Property",
            "Private Sub Class_Terminate()", "    Told = Told & \"END \"", "End Sub");
        var program = StandardModule("Program",
            "Public Told As String",
            "Private Function Make() As Thing", "    Set Make = New Thing", "    Make.N = 2", "End Function",
            "Private Function Say(ByVal s As String, ByVal n As Long) As Long", "    Told = Told & s & \" \": Say = n", "End Function",
            "Public Sub Main()",
            "    Dim o As Object",
            "    Select Case Make()",
            "        Case Say(\"c5\", 5): Told = Told & \"five \"",
            "        Case Say(\"c2\", 2): Told = Told & \"body \": Told = Told & \"body2 \"",
            "        Case Else: Told = Told & \"else \"",
            "    End Select",
            "    Debug.Print Told & \"after\": Told = \"\"",
            "    Select Case Make()",
            "        Case Say(\"c5\", 5): Told = Told & \"five \"",
            "    End Select",
            "    Debug.Print Told & \"after\": Told = \"\"",
            "    Select Case Make()",
            "        Case Else: Told = Told & \"else \"",
            "    End Select",
            "    Debug.Print Told & \"after\": Told = \"\"",
            "    Set o = Make()",
            "    Select Case o",
            "        Case Say(\"c5\", 5): Told = Told & \"five \"",
            "        Case Say(\"c1\", 1), Say(\"c2\", 2): Set o = Nothing: Told = Told & \"body \"",
            "    End Select",
            "    Debug.Print Told & \"after\"",
            "End Sub");

        CollectionAssert.AreEqual(
            new[] { "read END c5 c2 body body2 after", "read END c5 after", "read END else after", "read c5 c1 c2 END body after" },
            await RunAsync([("Thing", thing)], program, engine));
    }

    [TestMethod]
    public async Task AnObjectACaseLetsGoOf_EndsThere()
        => await AssertBothAsync("terminated/released/matched",
            "    Dim o As Box",
            "    Set o = Make(5)",
            "    Select Case o",
            "    Case Release(o): Debug.Print \"first\"",
            "    Case 5: Debug.Print \"matched\"",
            "    End Select");
}
