using RDCore.Runtime.LanguageCore.Errors;
using RDCore.SDK.Workspace;
using RDCore.Tests.Runtime.Libraries;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §6.1.2.11.1.22</strong> <c>Len</c> and <c>LenB</c> take "any valid string expression, or any valid variable name": a value of a declared type
/// that is neither a <c>String</c> nor a <c>Variant</c> must be a variable, or it is VBC09333, Variable required. Each row is what MS-VBA reported compiling
/// the same statement in Excel (64-bit, en-US).
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 6.1.2.11.1.22 Len / LenB")]
public sealed class LenOperandCompileErrorTests
{
    private const string VariableRequired = "Variable required";
    private const string Compiles = "";

    private static readonly IReadOnlyList<(string Name, string Source)> Classes =
    [
        ("DfltNum", ClassModule("DfltNum", "Public Property Get Value() As Long", "Attribute Value.VB_UserMemId = 0", "    Value = 42", "End Property")),
        ("DfltStr", ClassModule("DfltStr", "Public Property Get Value() As String", "Attribute Value.VB_UserMemId = 0", "    Value = \"abc\"", "End Property")),
        ("Taker", ClassModule("Taker", "Public Property Get Num() As Long", "End Property")),
        ("Inner", ClassModule("Inner", "Public Property Get Value() As String", "Attribute Value.VB_UserMemId = 0", "    Value = \"abc\"", "End Property")),
        ("Outer", ClassModule("Outer",
            "Public Property Get Value() As Inner", "Attribute Value.VB_UserMemId = 0", "    Set Value = New Inner", "End Property")),
    ];

    private static async Task AssertCompiles(string statement, string expected, bool vb6 = false)
    {
        var program = "Attribute VB_Name = \"Program\"\r\n"
            + "Private Type TRec\r\n    a As Long\r\nEnd Type\r\n"
            + "Private Function FnLong() As Long\r\nEnd Function\r\nPrivate Function FnStr() As String\r\nEnd Function\r\n"
            + "Private Function FnRec() As TRec\r\nEnd Function\r\n"
            + "Public Sub Main(ByVal pl As Long)\r\n"
            + "    Dim v As Variant, la(3) As Long, r As TRec, l As Long, d As Date\r\n    Const k As Long = 5\r\n"
            + $"    {statement}\r\nEnd Sub\r\n";
        var errors = vb6
            ? await LoadErrorsAsync(Classes, program, new WorkspaceLibraries([], ShippedLibrariesTests.Platform), SupportedLanguages.VB6)
            : await LoadErrorsAsync(Classes, program);

        if (expected.Length == 0)
        {
            Assert.IsEmpty(errors, string.Join(" | ", errors));
            return;
        }

        Assert.HasCount(1, errors, string.Join(" | ", errors));
        Assert.StartsWith(expected, errors[0]);
    }

    [TestMethod]
    [DataRow("v = Len(5)")]
    [DataRow("v = LenB(5)")]
    [DataRow("v = Len(1 + 2)")]
    [DataRow("v = Len(-l)")]
    [DataRow("v = Len(True)")]
    [DataRow("v = Len(#1/1/2000#)")]
    [DataRow("v = Len(CLng(5))")]
    [DataRow("v = Len((l + 1))")]
    [DataRow("v = Len(FnLong())")]
    [DataRow("v = Len(k)")]
    [DataRow("v = Len(vbOK)")]
    [DataRow("Dim o As DfltNum: v = Len(o)")]
    [DataRow("Dim o As DfltNum: v = LenB(o)")]
    [DataRow("Dim o As DfltNum: v = Len(o.Value)")]
    [DataRow("Dim o As Outer: v = Len(o)")]
    [DataRow("Dim o As Outer: v = LenB(o)")]
    [DataRow("Dim t As New Taker: v = Len(t.Num)")]
    public Task AValueThatIsNoStringAndNoVariable_IsVariableRequired(string statement) => AssertCompiles(statement, VariableRequired);

    [TestMethod]
    [DataRow("v = Len(l)")]
    [DataRow("v = Len((l))")]
    [DataRow("v = Len(((l)))")]
    [DataRow("v = Len(pl)")]
    [DataRow("v = Len(d)")]
    [DataRow("v = Len(la(1))")]
    [DataRow("v = Len(r)")]
    [DataRow("v = Len(r.a)")]
    [DataRow("v = Len(FnRec())")]
    [DataRow("v = Len(FnStr())")]
    [DataRow("v = Len(\"x\" & 1)")]
    [DataRow("v = Len(CStr(5))")]
    [DataRow("v = Len(vbCrLf)")]
    [DataRow("v = Len(Now)")]
    [DataRow("v = Len(Null)")]
    [DataRow("v = Len(Empty)")]
    [DataRow("v = Len(New DfltStr)")]
    [DataRow("Dim o As DfltStr: v = Len(o)")]
    [DataRow("Dim o As Object: v = Len(o)")]
    public Task AStringOrAVariable_Compiles(string statement) => AssertCompiles(statement, Compiles);

    // vb6.exe reads an object as its default member's value, taken as a Variant: Len(o) of a default Long 42 is 2. Where it and MS-VBA
    // disagree, a VB6 project follows vb6.exe: these are VariableRequired above, and compile here. What is no object stays refused.
    [TestMethod]
    [DataRow("Dim o As DfltNum: v = Len(o)", Compiles)]
    [DataRow("Dim o As DfltNum: v = LenB(o)", Compiles)]
    [DataRow("Dim o As Object: v = Len(o)", Compiles)]
    // a default that returns an object: Excel refuses it, and so does a VB6 project, which has no vb6.exe measurement that differs.
    [DataRow("Dim o As Outer: v = Len(o)", VariableRequired)]
    [DataRow("Dim o As Outer: v = LenB(o)", VariableRequired)]
    public Task InAVB6Project_AnObjectIsItsDefaultMembersValue(string statement, string expected) => AssertCompiles(statement, expected, vb6: true);

    // what the language server shows of a module is the model the host keeps of it (HostSemanticsHandler), from the static pass the host runs when it loads
    // the module: the same verdict as `rdc run`, in the language of the project.
    [TestMethod]
    [DataRow("vb6", 0)]
    [DataRow("vba", 1)]
    public async Task TheModelTheHostGivesTheLanguageServer_FollowsTheLanguageOfTheProject(string language, int errors)
    {
        var model = await ModelAsync(Classes,
            "Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\n    Dim v As Variant, o As DfltNum\r\n    v = Len(o)\r\nEnd Sub\r\n",
            language: language == "vb6" ? SupportedLanguages.VB6 : SupportedLanguages.RDVBA);

        CollectionAssert.AreEqual(
            Enumerable.Repeat((int)VBCompileErrorId.VariableRequired, errors).ToArray(), model.CompileErrors.Select(error => error.ErrorId).ToArray());
    }
}
