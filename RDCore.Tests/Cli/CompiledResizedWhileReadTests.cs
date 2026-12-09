using static RDCore.Tests.Cli.CompiledDirectCallTests;
using static RDCore.Tests.Cli.CompiledErrorHandlingTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// An array parameter that is a second name for a module's array variable (<strong>MS-VBAL §5.3.1.11</strong>), compiled, while a function of the standard
/// library given an object reads the default member of the object, which gives the variable another array (<strong>MS-VBAL §5.4.3.3</strong>): what compiled
/// code reads and writes after it is in that array. A program runs the same either way.
/// </summary>
[TestClass]
public sealed class CompiledResizedWhileReadTests
{
    private static readonly (string Name, string Source)[] Resizing =
    [
        ("Resizer", ModuleWorkspace.ClassModule("Resizer",
            "Option Explicit",
            "Public Reads As Long",
            "Public Property Get Value() As String",
            "Attribute Value.VB_UserMemId = 0",
            "    Reads = Reads + 1",
            "    Resize",
            "    Value = CStr(Reads)",
            "End Property")),
    ];

    // the default member gives the array another of three elements the first time it is read.
    private static string Resized(string type, params string[] body) => Changing(type, "If UBound(Items) = 2 Then ReDim Items(1 To 3)", body);

    // the default member gives the array another, one element longer, each time it is read, keeping the elements it had.
    private static string Grown(string type, params string[] body) => Changing(type, "ReDim Preserve Items(1 To UBound(Items) + 1)", body);

    private static string Changing(string type, string resize, string[] body) => Program([
        "Private Items() As " + type,
        "Public Sub Main()",
        "    ReDim Items(1 To 2)",
        "    Changed Items, New Resizer",
        "    Debug.Print \"<\" & Items(1) & \"|\" & Items(2) & \"|\" & UBound(Items) & \">\"",
        "End Sub",
        "Public Sub Resize()",
        "    " + resize,
        "End Sub",
        "Private Sub Changed(ByRef A() As " + type + ", ByVal V As Variant)",
        "    Dim S As String, N As Long",
        .. body,
        "End Sub"]);

    // MS-VBAL §5.4.3.8: the value is evaluated, then the element is found and assigned. The element assigned is the new array's, whose other element is as
    // the ReDim made it.
    [TestMethod]
    [DataRow("String", "\"9\"", "CStr(V)", "| <1||3> |", DisplayName = "a String")]
    [DataRow("Long", "9", "CLng(V)", "| <1|0|3> |", DisplayName = "a Long")]
    [DataRow("Variant", "9", "CLng(V)", "| <1||3> |", DisplayName = "a Variant")]
    public async Task AnElementAssignedWhatTheDefaultMemberGives_IsTheNewArrays(string type, string old, string value, string expected)
    {
        var compiled = await AssertAlikeAsync(Resized(type,
            "    A(1) = " + old,
            "    A(2) = " + old,
            "    A(1) = " + value), classes: Resizing, expected: expected);

        Assert.IsNotNull(compiled["Changed"].Body, "Changed is compiled");
    }

    // an element read before the function is given the object and after it, in a statement of its own: the second is the new array's.
    [TestMethod]
    [DataRow("String", "\"9\"", "S = CStr(V)", "| 9, ; <||3> |", DisplayName = "Strings, the default member read by a String Let")]
    [DataRow("Long", "9", "N = CLng(V)", "| 9,0 ; <0|0|3> |", DisplayName = "Longs, the default member read by a Long Let")]
    [DataRow("Long", "9", "If CLng(V) = 1 Then N = 1", "| 9,0 ; <0|0|3> |", DisplayName = "Longs, the default member read by a condition")]
    [DataRow("Variant", "9", "N = CLng(V)", "| 9, ; <||3> |", DisplayName = "Variants, the default member read by a Long Let")]
    public async Task AnElementReadAfterTheDefaultMember_IsTheNewArrays(string type, string old, string statement, string expected)
    {
        var compiled = await AssertAlikeAsync(Resized(type,
            "    Dim X As " + type + ", Y As " + type,
            "    A(2) = " + old,
            "    X = A(2)",
            "    " + statement,
            "    Y = A(2)",
            "    Debug.Print X & \",\" & Y"), classes: Resizing, expected: expected);

        Assert.IsNotNull(compiled["Changed"].Body, "Changed is compiled");
    }

    // a subscript and a value that both read the default member, which grows the array each time it is read: the value is read first, then the array its
    // holder holds, then the subscript, which grows it again, and the element is assigned in the array read before the subscript, as the interpreter assigns
    // it. The row pins the two engines to one order; which array MS-VBA assigns the element in is for an Excel row to say, and both engines follow it.
    [TestMethod]
    [DataRow("String", "CStr(V)", DisplayName = "a String")]
    [DataRow("Long", "CLng(V)", DisplayName = "a Long")]
    [DataRow("Variant", "CLng(V)", DisplayName = "a Variant")]
    public async Task AnElementWhoseSubscriptAndValueGrowTheArray_IsAssignedAsTheInterpreterAssignsIt(string type, string value)
    {
        var compiled = await AssertAlikeAsync(Grown(type, "    A(CLng(V)) = " + value), classes: Resizing);

        Assert.IsNotNull(compiled["Changed"].Body, "Changed is compiled");
    }

    // an element that is not there is error 9 once the value is evaluated (MS-VBAL §5.4.3.8), the default member read once; and so is a subscript that reads
    // one: once for the value, once for the subscript.
    [TestMethod]
    [DataRow("A(N) = CStr(V)", "| 9 read 1 ", DisplayName = "the subscript outside the dimension")]
    [DataRow("A(CLng(V)) = CStr(V)", "| 0 read 2 ", DisplayName = "a subscript that reads the default member too")]
    public async Task ADefaultMemberALetReads_IsReadOnceForEachTimeItIsWritten(string statement, string expected)
        => await AssertAlikeAsync(Resized("String",
            "    Dim R As Resizer",
            "    Set R = V",
            "    N = 5",
            "    On Error Resume Next",
            "    " + statement,
            "    Debug.Print Err.Number & \" read \" & R.Reads"), classes: Resizing, expected: expected);
}
