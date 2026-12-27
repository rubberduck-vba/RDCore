using RDCore.Runtime.LanguageCore.Errors;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A value written out that no run could ever give its destination is a compile error: the literal <c>Null</c>, the library's <c>CVErr</c>, and a String
/// literal with no digit and no <c>&amp;</c> given to a number, an Enum or a Date. MS-VBA compiles each of these and raises 13 or 94 when it runs
/// (recorded in Excel); RD-VBA refuses it (RD-VBAL 5.5.1.1).
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.5.1.1 Let-coercion static semantics")]
public sealed class LiteralNeverConvertsTests
{
    private const string Mismatch = "Type mismatch";
    private const string NullUse = "Invalid use of Null";

    private static readonly IReadOnlyList<(string Name, string Source)> Classes =
    [
        ("Box", ClassModule("Box", "Option Explicit", "Public N As Long",
            "Public Property Let Size(ByVal v As Long)", "End Property")),
        ("TakesLong", ClassModule("TakesLong", "Option Explicit",
            "Public Property Get V() As Long", "Attribute V.VB_UserMemId = 0", "End Property",
            "Public Property Let V(ByVal x As Long)", "Attribute V.VB_UserMemId = 0", "End Property")),
        ("TakesVariant", ClassModule("TakesVariant", "Option Explicit",
            "Public Property Get V() As Variant", "Attribute V.VB_UserMemId = 0", "End Property",
            "Public Property Let V(ByVal x As Variant)", "Attribute V.VB_UserMemId = 0", "End Property")),
    ];

    private static readonly IReadOnlyList<(string Name, string Source)> Modules =
    [
        ("Globals", StandardModule("Globals", "Option Explicit",
            "Public Type TPair", "    X As Long", "End Type",
            "Public Enum Color", "    Red", "End Enum",
            "Public Sub TakesValue(ByVal v As Long)", "End Sub",
            "Public Sub TakesText(ByVal v As String)", "End Sub",
            "Public Sub TakesAny(ByVal v As Variant)", "End Sub")),
    ];

    private static Task<string[]> Load(string procedures, string body)
        => LoadErrorsAsync(Classes, Modules, string.Join("\r\n",
            "Attribute VB_Name = \"Program\"",
            "Option Explicit",
            procedures,
            "Public Sub Main()",
            body.Replace(" ;; ", "\r\n"),
            "End Sub") + "\r\n");

    private static async Task AssertOneError(string expected, string body, string procedures = "")
    {
        var errors = await Load(procedures, body);

        Assert.HasCount(1, errors, string.Join(" | ", errors));
        Assert.StartsWith(expected, errors[0]);
    }

    [TestMethod]
    [DataRow("Dim x As Byte ;; x = \"abc\"", DisplayName = "a Byte")]
    [DataRow("Dim x As Integer ;; x = \"abc\"", DisplayName = "an Integer")]
    [DataRow("Dim x As Long ;; x = \"abc\"", DisplayName = "a Long")]
    [DataRow("Dim x As LongPtr ;; x = \"abc\"", DisplayName = "a LongPtr")]
    [DataRow("Dim x As Single ;; x = \"abc\"", DisplayName = "a Single")]
    [DataRow("Dim x As Double ;; x = \"abc\"", DisplayName = "a Double")]
    [DataRow("Dim x As Currency ;; x = \"abc\"", DisplayName = "a Currency")]
    [DataRow("Dim x As Color ;; x = \"abc\"", DisplayName = "an Enum")]
    [DataRow("Dim x As Date ;; x = \"abc\"", DisplayName = "a Date")]
    [DataRow("Dim x As Long ;; x = \"True\"", DisplayName = "True, which is no number")]
    [DataRow("Dim x As Long ;; x = \"\"", DisplayName = "an empty String to a Long")]
    [DataRow("Dim x As Date ;; x = \"\"", DisplayName = "an empty String to a Date")]
    [DataRow("Dim a(1) As Long ;; a(0) = \"abc\"", DisplayName = "an element")]
    [DataRow("Dim t As TPair ;; t.X = \"abc\"", DisplayName = "a field of a record")]
    [DataRow("Dim b As New Box ;; b.Size = \"abc\"", DisplayName = "a Property Let")]
    [DataRow("Dim b As New Box ;; b.N = \"abc\"", DisplayName = "a public variable of a class")]
    [DataRow("TakesValue \"abc\"", DisplayName = "a ByVal argument")]
    [DataRow("Debug.Print Left(\"abc\", \"x\")", DisplayName = "a library's Long parameter")]
    [DataRow("Dim h As New TakesLong ;; h = \"abc\"", DisplayName = "a default Property Let that takes a Long")]
    [DataRow("On Error Resume Next ;; Dim x As Long ;; x = \"abc\"", DisplayName = "under On Error Resume Next")]
    [DataRow("Const K As Long = \"abc\"", DisplayName = "a constant")]
    public Task AStringThatIsNeverANumberOrADate_IsRefused(string body) => AssertOneError(Mismatch, body);

    [TestMethod]
    public Task AStringThatIsNeverANumber_GivenAsAFunctionsResult_IsRefused()
        => AssertOneError(Mismatch, "", "Private Function F() As Long\r\n    F = \"abc\"\r\nEnd Function");

    [TestMethod]
    public Task AStringThatIsNeverANumber_InAProcedureNothingCalls_IsRefused()
        => AssertOneError(Mismatch, "", "Private Sub Unused()\r\n    Dim x As Long\r\n    x = \"abc\"\r\nEnd Sub");

    [TestMethod]
    [DataRow("Dim x As Long ;; x = CVErr(5)", DisplayName = "a Long")]
    [DataRow("Dim x As String ;; x = CVErr(5)", DisplayName = "a String")]
    [DataRow("Dim x As Boolean ;; x = VBA.CVErr(5)", DisplayName = "a Boolean, by CVErr named through its library")]
    [DataRow("Dim x As Date ;; x = CVErr(5)", DisplayName = "a Date")]
    [DataRow("Dim h As New TakesLong ;; h = CVErr(5)", DisplayName = "a default Property Let that takes a Long")]
    [DataRow("TakesValue CVErr(5)", DisplayName = "a ByVal argument")]
    public Task AnErrorValueWrittenOut_IsRefused(string body) => AssertOneError(Mismatch, body);

    [TestMethod]
    [DataRow("Dim x As Byte ;; x = Null", DisplayName = "a Byte")]
    [DataRow("Dim x As Integer ;; x = Null", DisplayName = "an Integer")]
    [DataRow("Dim x As Long ;; x = Null", DisplayName = "a Long")]
    [DataRow("Dim x As LongPtr ;; x = Null", DisplayName = "a LongPtr")]
    [DataRow("Dim x As LongLong ;; x = Null", DisplayName = "a LongLong")]
    [DataRow("Dim x As Single ;; x = Null", DisplayName = "a Single")]
    [DataRow("Dim x As Double ;; x = Null", DisplayName = "a Double")]
    [DataRow("Dim x As Currency ;; x = Null", DisplayName = "a Currency")]
    [DataRow("Dim x As Date ;; x = Null", DisplayName = "a Date")]
    [DataRow("Dim x As Boolean ;; x = Null", DisplayName = "a Boolean")]
    [DataRow("Dim x As String ;; x = Null", DisplayName = "a String")]
    [DataRow("Dim x As String * 3 ;; x = Null", DisplayName = "a fixed-length String")]
    [DataRow("Dim x As Color ;; x = Null", DisplayName = "an Enum")]
    [DataRow("Dim t As TPair ;; t.X = Null", DisplayName = "a field of a record")]
    [DataRow("Dim a(1) As Long ;; a(0) = Null", DisplayName = "an element")]
    [DataRow("TakesValue Null", DisplayName = "a ByVal Long argument")]
    [DataRow("TakesText Null", DisplayName = "a ByVal String argument")]
    [DataRow("Dim h As New TakesLong ;; h = Null", DisplayName = "a default Property Let that takes a Long")]
    public Task ANullWrittenOut_GivenToWhatCannotHoldIt_IsRefused(string body) => AssertOneError(NullUse, body);

    [TestMethod]
    public Task ANullWrittenOut_GivenAsAFunctionsResult_IsRefused()
        => AssertOneError(NullUse, "", "Private Function F() As Long\r\n    F = Null\r\nEnd Function");

    // a value that converts under some regional setting, or that is not written out, is what the run makes of it.
    [TestMethod]
    [DataRow("Dim x As Long ;; x = \"1,5\"", DisplayName = "a decimal comma")]
    [DataRow("Dim x As Long ;; x = \"$5\"", DisplayName = "a currency symbol")]
    [DataRow("Dim x As Long ;; x = \"&HFF\"", DisplayName = "a hexadecimal number")]
    [DataRow("Dim x As Date ;; x = \"5 mai\"", DisplayName = "a month's name in another language")]
    [DataRow("Dim x As Long ;; x = \"12abc\"", DisplayName = "a text with a digit")]
    [DataRow("Dim x As Boolean ;; x = \"abc\"", DisplayName = "text to a Boolean")]
    [DataRow("Dim x As String ;; x = \"abc\"", DisplayName = "text to a String")]
    [DataRow("Dim x As String * 3 ;; x = \"abc\"", DisplayName = "text to a fixed-length String")]
    [DataRow("Dim x As Variant ;; x = \"abc\" ;; x = Null ;; x = CVErr(5)", DisplayName = "a Variant")]
    [DataRow("Dim b() As Byte ;; b = \"abc\"", DisplayName = "a Byte array")]
    [DataRow("Dim o As Object ;; o = \"abc\"", DisplayName = "an Object's default member")]
    [DataRow("Dim x As Long ;; x = (\"abc\")", DisplayName = "text in parentheses")]
    [DataRow("Dim x As Long ;; x = \"a\" & \"bc\"", DisplayName = "text concatenated")]
    [DataRow("Const S = \"abc\" ;; Dim x As Long ;; x = S", DisplayName = "text named by a constant")]
    [DataRow("Dim x As Long ;; x = (Null)", DisplayName = "Null in parentheses")]
    [DataRow("Dim x As Long, v As Variant ;; v = Null ;; x = v", DisplayName = "a Variant that holds Null")]
    [DataRow("Dim a(1) As Variant ;; a(0) = Null ;; Dim t As Variant ;; t = Null", DisplayName = "Null to a Variant element")]
    [DataRow("TakesAny Null ;; TakesAny \"abc\" ;; TakesAny CVErr(5) ;; Debug.Print IsNull(Null)", DisplayName = "Variant arguments")]
    [DataRow("Dim h As New TakesVariant ;; h = Null", DisplayName = "a default Property Let that takes a Variant")]
    public async Task AValueTheRunDecides_OrThatItsDestinationHolds_Compiles(string body)
    {
        var errors = await Load("", body);

        Assert.IsEmpty(errors, string.Join(" | ", errors));
    }
}
