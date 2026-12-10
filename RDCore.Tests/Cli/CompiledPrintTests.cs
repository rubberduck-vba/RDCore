using static RDCore.Tests.Cli.CompiledArrayFieldTests;
using static RDCore.Tests.Cli.CompiledDirectCallTests;
using static RDCore.Tests.Cli.CompiledErrorHandlingTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// <c>Debug.Print</c> of Strings and numbers, compiled: each item an expression of Strings, written as it is, or a number of a whole type, a <c>Single</c> or a
/// <c>Double</c>, written as its text with a space on each side; separated by <c>;</c> or by nothing, and the line ended after the last item when no separator
/// follows it (MS-VBAL §5.4.5.8). <c>TypeName</c> of an object variable, of <c>Me</c> or of <c>Nothing</c>, the library's <c>Replace</c> given Strings, and a
/// <c>String</c> constant (<c>vbNullString</c> among them) are compiled code's too. A program runs the same either way.
/// </summary>
[TestClass]
public sealed class CompiledPrintTests
{
    // a class that says it is going, as a game's view adapter does.
    private static (string Name, string Source)[] Adapters()
        =>
        [
            ("Adapter", ModuleWorkspace.ClassModule("Adapter", ["Option Explicit",
                "Private Sub Class_Terminate()",
                "    Debug.Print TypeName(Me) & \" is terminating\"",
                "End Sub"])),
            ("Thing", ModuleWorkspace.ClassModule("Thing", ["Option Explicit", "Public Id As Long"])),
        ];

    // Class_Terminate names its class through TypeName(Me) and prints it, compiled, where the last reference to the object goes.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ClassTerminate_PrintsTypeNameOfMe_Compiled()
        => await AssertCompiledAsync(Program(
            "Public Sub Main()",
            "    Dim A As Adapter",
            "    Set A = New Adapter",
            "    Set A = Nothing",
            "    Debug.Print \"done\"",
            "End Sub"), Adapters(), "| Adapter is terminating ; done |",
            ("Class_Terminate", 0));

    // items separated by ; are written one after the other; a ; after the last leaves the line open for the next Print, a Print of nothing ends a line,
    // and a String constant is the text it holds: vbNullString none.
    [TestMethod]
    public async Task ItemsSeparatedBySemicolons_AreWrittenAsTheyAre_AndATrailingSemicolonLeavesTheLineOpen()
        => await AssertCompiledAsync(Program(
            "Private Const Sep As String = \"-\"",
            "Public Sub Main()",
            "    Show \"x\"",
            "End Sub",
            "Private Sub Show(ByVal S As String)",
            "    Debug.Print \"<\"; S;",
            "    Debug.Print Sep; vbNullString; \">\"",
            "    Debug.Print",
            "    Debug.Print S & Sep & S",
            "End Sub"), [], "| <x-> ;  ; x-x |",
            ("Show", 0));

    // Replace given Strings, nested, and vbNullString to replace with, as a coordinate is parsed from its text: the library's function, called by
    // compiled code.
    [TestMethod]
    public async Task ReplaceGivenStrings_IsCalledByCompiledCode()
        => await AssertCompiledAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Stripped(\"(3,4)\")",
            "End Sub",
            "Private Function Stripped(ByVal Coord As String) As String",
            "    Coord = Replace(Replace(Coord, \"(\", vbNullString), \")\", vbNullString)",
            "    Stripped = Coord & \"|\" & Replace(\"aXbX\", \"X\", \"\")",
            "End Function"), [], "| 3,4|ab |",
            ("Stripped", 0));

    // TypeName of an object variable that holds Nothing, of Nothing itself, and of an object of a class of the workspace.
    [TestMethod]
    public async Task TypeNameOfAnObjectVariable_AndOfNothing_IsCompiled()
        => await AssertCompiledAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Named()",
            "End Sub",
            "Private Function Named() As String",
            "    Dim O As Thing, S As String",
            "    S = TypeName(O) & \" \" & TypeName(Nothing)",
            "    Set O = New Thing",
            "    S = S & \" \" & TypeName(O)",
            "    Named = S",
            "End Function"), Adapters(), "| Nothing Nothing Thing |",
            ("Named", 0));

    // a number of each whole type, a constant, a literal, a negative one and one a function returns: each written with a space on each side, the first where
    // a positive number's sign would be, which a negative number's sign takes. A String after it keeps its last space on the line.
    [TestMethod]
    public async Task AWholeNumber_IsWrittenWithASpaceOnEachSide_TheFirstTakenByTheSignOfANegativeOne()
        => await AssertCompiledAsync(Program(
            "Private Const Limit As Long = 10",
            "Public Sub Main()",
            "    Show 7",
            "End Sub",
            "Private Function Twice(ByVal N As Long) As Long",
            "    Twice = N * 2",
            "End Function",
            "Private Sub Show(ByVal L As Long)",
            "    Dim B As Byte, I As Integer, LL As LongLong",
            "    B = 255",
            "    I = -12",
            "    LL = L",
            "    LL = LL * 1000000000",
            "    Debug.Print \"<\"; B; I; L; \">\"",
            "    Debug.Print \"<\"; -L; LL; Limit; 0; \">\"",
            "    Debug.Print Twice(L); \"|\"",
            "    Debug.Print L",
            "End Sub"), [], "| < 255 -12  7 > ; <-7  7000000000  10  0 > ; 14 | ; 7 |",
            ("Show", 0));

    // every item is evaluated before the first is written: one that overflows, a number or a String joined to one, gives the interpreter the statement,
    // which writes the items before it, the first with what its call returned, then raises the error the handler takes. Nothing is written twice, and the
    // call that writes "c" is made once.
    [TestMethod]
    [DataRow("I * 1000", DisplayName = "a number")]
    [DataRow("\"=\" & I * 1000", DisplayName = "a String joined to one")]
    public async Task AnItemThatOverflows_LeavesTheItemsBeforeItWrittenOnce(string overflowing)
    {
        var compiled = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Show 100",
            "End Sub",
            "Private Function Counted(ByVal N As Integer) As String",
            "    Debug.Print \"c\";",
            "    Counted = \"<\" & N",
            "End Function",
            "Private Sub Show(ByVal I As Integer)",
            "    On Error GoTo Failed",
            $"    Debug.Print Counted(I); {overflowing}; \">\"",
            "    Exit Sub",
            "Failed:",
            "    Debug.Print \"!\"",
            "End Sub"), expected: "| c<100! |");
        Assert.IsTrue(compiled.TryGetValue("Show", out var result), "Show was not called");
        Assert.IsNotNull(result.Body, string.Join("; ", result.Reasons.Select(reason => $"{reason.Kind} {reason.Detail}")));
        Assert.IsEmpty(result.Stepped, string.Join("; ", result.Stepped.Select(reason => $"{reason.Kind} {reason.Detail}")));
    }
}
