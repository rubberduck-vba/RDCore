using RDCore.Diagnostics;
using static RDCore.Tests.Diagnostics.CodeActionFixture;

namespace RDCore.Tests.Diagnostics;

/// <summary>
/// The fixes of <c>RDC00106</c> and <c>RDC00117</c> state the type the code gives a declaration (RD-VBAL §2.4.4): a local, the type its writes resolve to,
/// when that changes nothing the program does; a constant, the type of its literal value. Anything else is declared as it was.
/// </summary>
[TestClass]
public sealed class MaterializedTypeFixTests
{
    private static Task AssertLocalDeclaredAsync(string[] body, string declared)
        => AssertFixedAsync(RDCoreDiagnosticId.ImplicitVariantDeclaration,
            ["Public Sub Main()", "    Dim x", .. body, "End Sub"], ["Public Sub Main()", $"    Dim x As {declared}", .. body, "End Sub"], runs: true);

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("    x = \"a\"|    Debug.Print x", "String", DisplayName = "one subtype")]
    [DataRow("    x = 1|    x = 40000|    Debug.Print x", "Long", DisplayName = "the widest number")]
    [DataRow("    Set x = New Collection|    x.Add 1|    Debug.Print x.Count", "Collection", DisplayName = "one class")]
    public async Task ALocalWhoseWritesResolveToOneType_IsDeclaredAsThatType(string body, string declared)
        => await AssertLocalDeclaredAsync(body.Split('|'), declared);

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("    x = True|    x = 1|    Debug.Print x", DisplayName = "a Boolean and a number")]
    [DataRow("    x = CVar(1)|    Debug.Print x", DisplayName = "a value of no known subtype")]
    [DataRow("    If Rnd > 2 Then x = 1|    Debug.Print TypeName(x)", DisplayName = "a read that may find the initial value")]
    public async Task ALocalWhoseWritesResolveToNoType_IsDeclaredAsVariant(string body)
        => await AssertLocalDeclaredAsync(body.Split('|'), "Variant");

    // a Static local keeps its value from one call to the next, which the procedure's writes alone do not tell.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AStaticLocal_IsDeclaredAsVariant()
        => await AssertFixedAsync(RDCoreDiagnosticId.ImplicitVariantDeclaration,
            ["Public Sub Main()", "    Static x", "    x = \"a\"", "    Debug.Print x", "End Sub"],
            ["Public Sub Main()", "    Static x As Variant", "    x = \"a\"", "    Debug.Print x", "End Sub"]);

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("Private Const C = 40000", "Private Const C As Long = 40000", DisplayName = "a Long")]
    [DataRow("Private Const C = -40000", "Private Const C As Long = -40000", DisplayName = "a negated number")]
    [DataRow("Private Const C = 1.5", "Private Const C As Double = 1.5", DisplayName = "a Double")]
    [DataRow("Private Const C = \"a\"", "Private Const C As String = \"a\"", DisplayName = "a String")]
    [DataRow("Private Const C = True", "Private Const C As Boolean = True", DisplayName = "a Boolean")]
    [DataRow("Private Const C = #1/2/2000#", "Private Const C As Date = #1/2/2000#", DisplayName = "a Date")]
    public async Task AConstantOfALiteral_IsDeclaredAsTheTypeOfItsValue(string declaration, string written)
        => await AssertFixedAsync(RDCoreDiagnosticId.ImplicitConstantType,
            [declaration, "Public Sub Main()", "    Debug.Print C", "End Sub"], [written, "Public Sub Main()", "    Debug.Print C", "End Sub"], runs: true);

    // RDC00201 reports an As Integer, and a code action spawns no new diagnostic; As Long would change the arithmetic the code does with it.
    [TestMethod]
    public async Task AConstantOfAnInteger_HasNoFix()
        => await AssertNoFixAsync(RDCoreDiagnosticId.ImplicitConstantType, "Private Const C = 1", "Public Sub Main()", "    Debug.Print C", "End Sub");

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ALocalWhoseWritesResolveToInteger_IsDeclaredAsVariant()
        => await AssertLocalDeclaredAsync(["    x = 1", "    Debug.Print x"], "Variant");

    [TestMethod]
    public async Task AConstantOfAnExpression_HasNoFix()
        => await AssertNoFixAsync(RDCoreDiagnosticId.ImplicitConstantType, "Private Const C = 1 + 2", "Public Sub Main()", "    Debug.Print C", "End Sub");
}
