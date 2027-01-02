using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A variable declared <c>String * n</c> is a fixed-length string of <em>n</em> characters (<strong>MS-VBAL §5.2.3.1.4</strong>), wherever it is declared - a
/// local, a module variable, a field of a user-defined type, the elements of an array - and whether <em>n</em> is a number or the name of a constant.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.2.3.1.4 Variable Type Declarations")]
public sealed class FixedLengthStringTests
{
    private static Task<string[]> Run(string declarations, params string[] lines)
        => RunAsync([], $"Attribute VB_Name = \"Program\"\r\n{declarations}\r\nPublic Sub Main()\r\n{string.Join("\r\n", lines)}\r\nEnd Sub\r\n");

    [TestMethod]
    public async Task ALocal_IsAsLongAsItIsDeclared_AndWhatIsAssignedIsPaddedOrCut()
        => CollectionAssert.AreEqual(new[] { "4", "[ab  ]", "[abcd]" }, await Run(
            string.Empty,
            "Dim code As String * 4",
            "Debug.Print Len(code)",
            "code = \"ab\"",
            "Debug.Print \"[\" & code & \"]\"",
            "code = \"abcdefgh\"",
            "Debug.Print \"[\" & code & \"]\""));

    [TestMethod]
    public async Task TheLength_MayBeTheNameOfAConstant()
        => CollectionAssert.AreEqual(new[] { "16", "16" }, await Run(
            "Private Const Size = 16\r\nPrivate Label As String * Size",
            "Dim name As String * Size",
            "Debug.Print Len(name)",
            "Debug.Print Len(Label)"));

    private static readonly IReadOnlyList<(string Name, string Source)> Other = [("Other", StandardModule("Other",
        "Public Const Limit = 5", "Public Const Half As Integer = 2.5", "Public Enum Sizes", "    Small = 4", "    Big", "End Enum"))];

    private static async Task<string> Printed(VBExecutionEngine engine, string declarations, params string[] lines)
        => string.Join(" | ", await RunAsync([], Other,
            StandardModule("Program", ["Option Explicit", .. declarations.Split(": "), "Public Sub Main()", .. lines, "End Sub"]), engine));

    // MS-VBA prints the same numbers (64-bit, en-US).
    [TestMethod]
    [DoNotParallelize]
    [DataRow(VBExecutionEngine.Compiled)]
    [DataRow(VBExecutionEngine.Interpreter)]
    public async Task TheLength_MayBeAConstantMadeOfAnotherModulesByItsName(VBExecutionEngine engine)
        => Assert.AreEqual("6  6  6  5  5  6 | 6  4  6  10", await Printed(engine,
            "Private Const Size = Other.Limit + 1: Private Const Member = Other.Sizes.Big: Private Const Bare = Sizes.Small: Private S As String * Size: "
                + "Private A(1) As String * Size: Private Type R: F As String * Size: G As String * Member: H(1 To Other.Limit) As Long: End Type: Private M(1 To Size) As Long",
            "Dim L As String * Size, x As R, B As String * Bare",
            "Static T As String * Size",
            "Const Near = Other.Limit * 2",
            "Dim N As String * Near",
            "Debug.Print Len(S); Len(A(1)); Len(x.F); Len(x.G); UBound(x.H); UBound(M)",
            "Debug.Print Len(L); Len(B); Len(T); Len(N)"));

    // MS-VBA prints the same numbers.
    [TestMethod]
    public async Task TheLength_IsThePrivateConstant_ThatHidesAnotherModules()
        => Assert.AreEqual("2  5", await Printed(VBExecutionEngine.Compiled,
            "Private Const Limit = 2: Private Const Far = Other.Limit: Private S As String * Limit: Private F As String * Far", "Debug.Print Len(S); Len(F)"));

    // MS-VBA prints the same numbers: each constant has the value its declared type gives it, which the next one reads.
    [TestMethod]
    [DataRow("Private Const J As Long = 2.6: Private Const K = J * 2", "6", DisplayName = "a Long")]
    [DataRow("Private Const J As Integer = 2.5: Private Const K = J * 3", "6", DisplayName = "an Integer")]
    [DataRow("Private Const K As Currency = 2.50004", "2", DisplayName = "a Currency")]
    [DataRow("Private Const K = Other.Half * 3", "6", DisplayName = "an Integer of another module")]
    [DataRow("Private Const I = Other.Half: Private Const J = I * 2: Private Const K = J + 1", "5", DisplayName = "a chain of constants")]
    [DataRow("Private Const K = Project1.Other.Limit", "5", DisplayName = "a constant named with its project")]
    [DataRow("Private Const K = 4 Or 3", "7", DisplayName = "Or")]
    [DataRow("Private Const K = 6 And 3", "2", DisplayName = "And")]
    [DataRow("Private Const K = Not -6", "5", DisplayName = "Not")]
    [DataRow("Private Const K = 6 Xor 3", "5", DisplayName = "Xor")]
    [DataRow("Private Const K = \"1\" & \"2\"", "12", DisplayName = "a concatenation")]
    [DataRow("Private Const K = -(3 > 2)", "1", DisplayName = "a comparison")]
    [DataRow("Private Const K = vbNo + 1", "8", DisplayName = "a constant of the standard library")]
    [DataRow("Private Const J As Sizes = 4: Private Const K = J + 1", "5", DisplayName = "a constant typed as an Enum")]
    [DataRow("Private Const K = \"1\" + \"2\"", "12", DisplayName = "texts added")]
    [DataRow("Private Const K As Long = \"5\"", "5", DisplayName = "a text given to a Long")]
    [DataRow("Private Const J As String = 5: Private Const K = J", "5", DisplayName = "a number given to a String")]
    [DataRow("Private Const J As String = 2.5: Private Const K = J", "2", DisplayName = "a fraction given to a String")]
    [DataRow("Private Const K As Date = 5", "5", DisplayName = "a number given to a Date")]
    [DataRow("Private Const J As Boolean = \"5\": Private Const K = -J", "1", DisplayName = "a text given to a Boolean")]
    [DataRow("Private Const K As Byte = True", "255", DisplayName = "True given to a Byte")]
    // MS-VBA has no row for an empty text: it is no length and is not refused, as before.
    [DataRow("Private Const K = \"\"", "0", DisplayName = "an empty text")]
    public async Task TheLength_IsTheValueOfTheConstantExpression(string declarations, string expected)
        => Assert.AreEqual(expected, await Printed(VBExecutionEngine.Compiled, declarations, "Dim s As String * K", "Debug.Print Len(s)"));

    // MS-VBA refuses a ReDim of a Variant as a String * n, and RD-VBA runs it: the length is the same, written as a number or as a constant.
    [TestMethod]
    public async Task TheElementsAReDimGivesAVariant_AreAsLongAsTheConstantItNames()
        => Assert.AreEqual("6  6", await Printed(VBExecutionEngine.Compiled, "Private Const Size = Other.Limit + 1",
            "Dim v As Variant, w As Variant", "ReDim v(1) As String * Size", "ReDim w(1) As String * 6", "Debug.Print Len(v(1)); Len(w(1))"));

    [TestMethod]
    public async Task AFieldOfAUserDefinedType_IsAsLongAsItIsDeclared()
        => CollectionAssert.AreEqual(new[] { "8", "12", "[duck    ]" }, await Run(
            "Private Type Tag\r\n    Id As Long\r\n    Name As String * 8\r\nEnd Type",
            "Dim t As Tag",
            "Debug.Print Len(t.Name)",
            "Debug.Print Len(t)",
            "t.Name = \"duck\"",
            "Debug.Print \"[\" & t.Name & \"]\""));

    [TestMethod]
    [TestCategory("MS-VBAL 5.4.3.6 LSet Statement")]
    public async Task LSetBetweenRecords_KeepsALoneSurrogateInAFieldOfOneCharacter()
        // a record is copied "as stored in memory", so the field keeps its data, 00 D8, whatever character that makes: the Byte()
        // gives the field a lone surrogate, and the Byte() it is read back into has the same two bytes, not FD FF.
        => CollectionAssert.AreEqual(new[] { "0", "216" }, await Run(
            "Private Type Tag\r\n    Code As String * 1\r\nEnd Type\r\nPrivate A As Tag\r\nPrivate B As Tag\r\nPrivate Data() As Byte",
            "ReDim Data(1)",
            "Data(1) = &HD8",
            "A.Code = Data",
            "LSet B = A",
            "Data = B.Code",
            "Debug.Print Data(0)",
            "Debug.Print Data(1)"));

    [TestMethod]
    public async Task TheElementsOfAnArray_AreEachAsLongAsTheyAreDeclared()
        => CollectionAssert.AreEqual(new[] { "[abc]", "3" }, await Run(
            string.Empty,
            "Dim names(1) As String * 3",
            "names(0) = \"abcdef\"",
            "Debug.Print \"[\" & names(0) & \"]\"",
            "Debug.Print Len(names(1))"));
}
