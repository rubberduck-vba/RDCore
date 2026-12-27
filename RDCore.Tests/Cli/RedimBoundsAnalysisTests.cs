namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §5.4.3.3</strong>: the bounds of a <c>ReDim</c> are expressions, and what is wrong in one is found when the program compiles, as in any
/// other expression (§5.6).
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.4.3.3 ReDim Statement")]
public sealed class RedimBoundsAnalysisTests
{
    private static string Program(string declarations, string body, string options = "Option Explicit")
        => $"Attribute VB_Name = \"Program\"\r\n{options}\r\n{declarations.Replace(" ;; ", "\r\n")}\r\nPublic Sub Main()\r\n{body.Replace(" ;; ", "\r\n")}\r\nEnd Sub\r\n";

    [TestMethod]
    [DataRow("Dim a() As Long ;; ReDim a(1 To missing)", DisplayName = "the upper bound")]
    [DataRow("Dim a() As Long ;; ReDim a(missing To 9)", DisplayName = "the lower bound")]
    [DataRow("Dim a() As Long ;; ReDim a(missing)", DisplayName = "the only bound")]
    [DataRow("Dim a() As Long ;; ReDim a(1 To 2, 1 To missing)", DisplayName = "the second dimension")]
    [DataRow("Dim a() As Long, b() As Long ;; ReDim a(1), b(missing)", DisplayName = "the second array of the statement")]
    [DataRow("Dim a() As Long ;; ReDim a(1) ;; ReDim Preserve a(UBound(a) + missing)", DisplayName = "an operand, with Preserve")]
    [DataRow("Dim a() As Long ;; ReDim a(Abs(missing))", DisplayName = "an argument")]
    [DataRow("ReDim a(1 To missing) As Long", DisplayName = "a ReDim that declares its array")]
    [DataRow("Dim r As TRow ;; ReDim r.A(missing)", DisplayName = "an array field")]
    public async Task ANameNothingDeclares_InABound_IsVariableNotDefined(string body)
    {
        var errors = await ModuleWorkspace.LoadErrorsAsync([], Program("Private Type TRow ;; A() As Long ;; End Type", body));

        CollectionAssert.AreEqual(new[] { "Variable not defined: missing" }, errors, string.Join(" | ", errors));
    }

    // MS-VBAL §5.6.2.1: a function named without the argument it needs, where its value is taken.
    [TestMethod]
    [TestCategory("MS-VBAL 5.6.2.1 Evaluation to a data value")]
    public async Task AFunctionThatTakesAnArgument_NamedWithoutItInABound_IsArgumentNotOptional()
    {
        var errors = await ModuleWorkspace.LoadErrorsAsync([],
            Program("Private Function F(ByVal n As Long) As Long ;; F = n ;; End Function", "Dim a() As Long ;; ReDim a(1 To F)"));

        Assert.HasCount(1, errors, string.Join(" | ", errors));
        StringAssert.StartsWith(errors[0], "Argument not optional");
    }

    private const string Declarations =
        "Private Const Size As Long = 3 ;; Private Enum Sizes ;; Big = 4 ;; End Enum ;; Private Type TRow ;; N As Long ;; A() As Long ;; End Type ;; "
        + "Private Function F(ByVal n As Long) As Long ;; F = n ;; End Function ;; Private Function Six() As Long ;; Six = 6 ;; End Function";

    [TestMethod]
    [DataRow("Dim a() As Long, n As Long ;; n = 2 ;; ReDim a(1 To n) ;; Debug.Print UBound(a)", "2", DisplayName = "a local")]
    [DataRow("Dim a() As Long ;; ReDim a(Size) ;; Debug.Print UBound(a)", "3", DisplayName = "a constant")]
    [DataRow("Dim a() As Long ;; ReDim a(Sizes.Big) ;; Debug.Print UBound(a)", "4", DisplayName = "a member of an Enum")]
    [DataRow("Dim a() As Long ;; ReDim a(F(5)) ;; Debug.Print UBound(a)", "5", DisplayName = "a function given its argument")]
    [DataRow("Dim a() As Long ;; ReDim a(Six) ;; Debug.Print UBound(a)", "6", DisplayName = "a function that needs none")]
    [DataRow("Dim a() As Long ;; ReDim a(1) ;; ReDim Preserve a(UBound(a) + 1) ;; Debug.Print UBound(a)", "2", DisplayName = "the array's own bound")]
    [DataRow("Dim r As TRow ;; r.N = 7 ;; With r ;; ReDim .A(.N) ;; End With ;; Debug.Print UBound(r.A)", "7", DisplayName = "a member of the object of a With")]
    [DataRow("Dim a() As Long, v As Variant ;; v = \"8\" ;; ReDim a(v) ;; Debug.Print UBound(a)", "8", DisplayName = "a Variant that holds a String")]
    [DataRow("Dim a() As Long ;; ReDim a(1) ;; #If False Then ;; ReDim a(missing) ;; #End If ;; Debug.Print UBound(a)", "1", DisplayName = "a name in a branch that is not live")]
    public async Task ABoundThatIsRight_Compiles(string body, string printed)
    {
        var program = Program(Declarations, body);

        CollectionAssert.AreEqual(Array.Empty<string>(), await ModuleWorkspace.LoadErrorsAsync([], program));
        CollectionAssert.AreEqual(new[] { printed }, await ModuleWorkspace.RunAsync([], program));
    }

    // MS-VBAL §5.6.10: without Option Explicit the use of the name declares it, an Empty Variant.
    [TestMethod]
    [TestCategory("MS-VBAL 5.6.10 Simple Name Expressions")]
    public async Task WithoutOptionExplicit_ANameInABound_IsDeclaredThere()
    {
        var program = Program(string.Empty, "Dim a() As Long ;; ReDim a(missing) ;; Debug.Print UBound(a)", options: string.Empty);

        CollectionAssert.AreEqual(Array.Empty<string>(), await ModuleWorkspace.LoadErrorsAsync([], program));
        CollectionAssert.AreEqual(new[] { "0" }, await ModuleWorkspace.RunAsync([], program));
    }
}
