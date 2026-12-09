using static RDCore.Tests.Cli.ModuleWorkspace;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Tests.Cli;

/// <summary>
/// A record of a user-defined type is passed by reference, to a parameter of its type: MS-VBA refuses a parameter of one declared <c>ByVal</c>
/// (<see cref="RDCore.Runtime.LanguageCore.Errors.VBCompileErrorId.UserDefinedTypeMayNotBePassedByVal"/>), a record given to a <c>Variant</c>
/// (<see cref="RDCore.Runtime.LanguageCore.Errors.VBCompileErrorId.UserDefinedTypeNotCoercibleToVariant"/>), and one given in parentheses, which is a value and no variable to pass
/// (<see cref="RDCore.Runtime.LanguageCore.Errors.VBCompileErrorId.VariableRequired"/>). Each expectation is what MS-VBA reported compiling the same code, observed in Excel,
/// where RD-VBA crashed or ran. An event's record parameter is the one MS-VBA compiles <c>ByVal</c>.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.3.1.11 Procedure Invocation Argument Processing")]
public sealed class RecordArgumentCompileErrorTests
{
    private const string ByVal = "User-defined type may not be passed ByVal";
    private const string ToVariant = "Only user-defined types defined in public object modules can be coerced to or from a variant or passed to late-bound functions";
    private const string VariableRequired = "Variable required";

    private static readonly IReadOnlyList<(string Name, string Source)> Modules =
    [
        ("Globals", StandardModule("Globals", "Option Explicit", "Public Type TPair", "    X As Long", "    Y As Long", "End Type")),
    ];

    private static async Task AssertCompileError(string expected, string procedure, params string[] body)
    {
        var errors = await LoadErrorsAsync([], Modules, string.Join("\r\n",
            [
                "Attribute VB_Name = \"Program\"",
                "Option Explicit",
                procedure,
                "Public Sub Main()",
                "    Dim t1 As TPair",
                "    t1.X = 3",
                .. body,
                "End Sub",
            ]) + "\r\n");

        Assert.HasCount(1, errors, string.Join(" | ", errors));
        Assert.StartsWith(expected, errors[0]);
    }

    [TestMethod]
    [DataRow("Private Sub F(ByVal pt As TPair)\r\nEnd Sub", "F t1", DisplayName = "of a Sub, called")]
    [DataRow("Private Sub F(ByVal pt As TPair)\r\nEnd Sub", "", DisplayName = "of a Sub, never called")]
    [DataRow("Private Function F(ByVal pt As TPair) As Long\r\nEnd Function", "", DisplayName = "of a Function")]
    [DataRow("Private Property Get Pg(ByVal t As TPair) As Long\r\nEnd Property", "", DisplayName = "of a Property Get")]
    [DataRow("Private Property Let Pl(ByVal t As TPair)\r\nEnd Property", "", DisplayName = "the value of a Property Let")]
    [DataRow("Private Property Let Pl(ByVal t As TPair, ByVal v As Long)\r\nEnd Property", "", DisplayName = "of a Property Let")]
    [DataRow("Private Declare PtrSafe Sub Zero Lib \"kernel32\" Alias \"RtlZeroMemory\" (ByVal t As TPair, ByVal n As LongPtr)", "", DisplayName = "of a Declare Sub")]
    [DataRow("Private Declare PtrSafe Function Zero Lib \"kernel32\" Alias \"RtlZeroMemory\" (ByVal t As TPair, ByVal n As LongPtr) As Long", "", DisplayName = "of a Declare Function")]
    public Task ARecordParameter_DeclaredByVal_IsRefused(string procedure, string statement)
        => AssertCompileError(ByVal, procedure, statement);

    [TestMethod]
    [DataRow("Private Sub G(ByVal v As Variant)\r\nEnd Sub", "G t1", DisplayName = "ByVal")]
    [DataRow("Private Sub G(v As Variant)\r\nEnd Sub", "G t1", DisplayName = "ByRef")]
    [DataRow("Private Sub G(a)\r\nEnd Sub", "G t1", DisplayName = "untyped")]
    [DataRow("Private Sub G(ParamArray a() As Variant)\r\nEnd Sub", "G t1", DisplayName = "a ParamArray")]
    [DataRow("", "Dim c As New Collection: c.Add t1", DisplayName = "a library's")]
    [DataRow("", "Dim v As Variant: v = t1", DisplayName = "assigned")]
    [DataRow("Private Sub G(v As Variant)\r\nEnd Sub", "G v:=t1", DisplayName = "a named argument")]
    [DataRow("", "Debug.Print TypeName(t1)", DisplayName = "to TypeName")]
    [DataRow("", "Debug.Print VarType(t1)", DisplayName = "to VarType")]
    [DataRow("", "Debug.Print IsEmpty(t1)", DisplayName = "to IsEmpty")]
    [DataRow("Private Sub G(v As Variant)\r\nEnd Sub", "Dim ts(2) As TPair: G ts", DisplayName = "an array of records, to a parameter")]
    [DataRow("", "Dim ts(2) As TPair, v As Variant: v = ts", DisplayName = "an array of records, assigned")]
    public Task ARecordGivenToAVariant_IsRefused(string procedure, string statement)
        => AssertCompileError(ToVariant, procedure, statement);

    [TestMethod]
    [DataRow("Public Sub Show(ByVal pt As TPair)\r\nEnd Sub", DisplayName = "of a Public Sub of a class")]
    [DataRow("Friend Sub Show(ByVal pt As TPair)\r\nEnd Sub", DisplayName = "of a Friend Sub of a class")]
    [DataRow("Public Function Show(ByVal pt As TPair) As Long\r\nEnd Function", DisplayName = "of a Public Function of a class")]
    [DataRow("Public Property Let Origin(ByVal pt As TPair)\r\nEnd Property", DisplayName = "the value of a Public Property Let of a class")]
    [DataRow("Public Property Get Origin(ByVal pt As TPair) As Long\r\nEnd Property", DisplayName = "of a Public Property Get of a class")]
    [DataRow("Public Property Set Origin(ByVal pt As TPair)\r\nEnd Property", DisplayName = "the value of a Public Property Set of a class")]
    [DataRow("Public Sub Show(ByVal n As Long, ByVal pt As TPair)\r\nEnd Sub", DisplayName = "after another parameter")]
    [DataRow("Public Sub Show(ByVal n As Long, _\r\n    ByVal pt As TPair)\r\nEnd Sub", DisplayName = "after a line continuation")]
    [DataRow("Public Sub Show(Optional ByVal n As Long, ByVal pt As TPair)\r\nEnd Sub", DisplayName = "after an optional parameter")]
    [DataRow("Public Sub Show(ParamArray v() As Variant)\r\nEnd Sub\r\nPublic Sub Other(ByVal pt As TPair)\r\nEnd Sub",
        DisplayName = "after a procedure that has a ParamArray")]
    [DataRow("Private Declare PtrSafe Sub Zero Lib \"kernel32\" Alias \"RtlZeroMemory\" (ByVal pt As TPair, ByVal n As LongPtr)",
        DisplayName = "of a Declare of a class")]
    public async Task ARecordParameter_DeclaredByVal_OfAClassMember_IsRefused(string procedure)
    {
        var errors = await LoadErrorsAsync([("Box", ClassModule("Box", "Option Explicit", procedure))], Modules,
            "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\nPublic Sub Main()\r\nEnd Sub\r\n");

        Assert.HasCount(1, errors, string.Join(" | ", errors));
        Assert.StartsWith(ByVal, errors[0]);
    }

    [TestMethod]
    public async Task ARecordParameter_DeclaredByVal_OfAnImplementedInterfaceMember_IsRefused()
    {
        var errors = await LoadErrorsAsync(
            [
                ("IShow", ClassModule("IShow", "Option Explicit", "Public Sub Show(ByVal pt As TPair)", "End Sub")),
                ("Box", ClassModule("Box", "Option Explicit", "Implements IShow", "Private Sub IShow_Show(ByVal pt As TPair)", "End Sub")),
            ], Modules,
            "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\nPublic Sub Main()\r\nEnd Sub\r\n");

        Assert.IsNotEmpty(errors);
        Assert.IsTrue(errors.All(e => e.StartsWith(ByVal)), string.Join(" | ", errors));
    }

    [TestMethod]
    [DataRow("Globals.TPair", DisplayName = "qualified by its module")]
    [DataRow("tpair", DisplayName = "in another case")]
    public async Task ARecordParameter_DeclaredByVal_OfANamedPublicType_IsRefused(string typeName)
    {
        var errors = await LoadErrorsAsync([("Box", ClassModule("Box", "Option Explicit", $"Public Sub Show(ByVal pt As {typeName})", "End Sub"))], Modules,
            "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\nPublic Sub Main()\r\nEnd Sub\r\n");

        Assert.HasCount(1, errors, string.Join(" | ", errors));
        Assert.StartsWith(ByVal, errors[0]);
    }

    [TestMethod]
    [DataRow("Private Sub Show(ByVal s As TState)\r\nEnd Sub", DisplayName = "of a Private Sub")]
    [DataRow("Private Sub Show(ByVal s As Box.TState)\r\nEnd Sub", DisplayName = "of a Private Sub, qualified by the class")]
    public async Task ARecordParameter_DeclaredByVal_OfAPrivateTypeOfItsClass_IsRefused(string procedure)
    {
        var errors = await LoadErrorsAsync(
            [("Box", ClassModule("Box", "Option Explicit", "Private Type TState", "    X As Long", "End Type", "Private This As TState", procedure))], Modules,
            "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\nPublic Sub Main()\r\nEnd Sub\r\n");

        Assert.HasCount(1, errors, string.Join(" | ", errors));
        Assert.StartsWith(ByVal, errors[0]);
    }

    // a public member declared with a private type is refused by itself (VBC09336, recorded in Excel: lab/oracle/s61 G22, G23); both errors are MS-VBA's.
    [TestMethod]
    [DataRow("Public Sub Show(ByVal s As TState)\r\nEnd Sub", DisplayName = "of a Public Sub")]
    [DataRow("Public Property Let State(ByVal s As TState)\r\nEnd Property", DisplayName = "the value of a Public Property Let")]
    public async Task ARecordParameter_DeclaredByVal_OfAPrivateTypeOfAPublicMember_IsRefusedAsByValAndAsPrivate(string procedure)
    {
        var errors = await LoadErrorsAsync(
            [("Box", ClassModule("Box", "Option Explicit", "Private Type TState", "    X As Long", "End Type", "Private This As TState", procedure))], Modules,
            "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\nPublic Sub Main()\r\nEnd Sub\r\n");

        Assert.HasCount(2, errors, string.Join(" | ", errors));
        Assert.IsTrue(errors.Any(error => error.StartsWith(ByVal)), string.Join(" | ", errors));
        Assert.IsTrue(errors.Any(error => error.StartsWith("Private Enum and user defined types cannot be used")), string.Join(" | ", errors));
    }

    [TestMethod]
    [DataRow("Public Sub Show(ByVal pt As TPair)\r\nEnd Sub", DisplayName = "of a Public Sub")]
    [DataRow("Public Property Let Origin(ByVal pt As TPair)\r\nEnd Property", DisplayName = "the value of a Public Property Let")]
    public async Task ARecordParameter_DeclaredByVal_IsInTheDeclarationErrors_OfTheModelOfItsModule(string procedure)
    {
        var payload = await SemanticsAsync(
            [("Box", ClassModule("Box", "Option Explicit", procedure))],
            "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\nPublic Sub Main()\r\nEnd Sub\r\n", "Box", modules: Modules);

        var errors = payload.Modules.Single().DeclarationErrors;
        Assert.IsTrue(
            errors.Any(error => error.Id == VBCompileErrorId.UserDefinedTypeMayNotBePassedByVal), string.Join(" | ", errors.Select(error => error.Id)));
    }

    [TestMethod]
    public async Task ARecordParameter_DeclaredByVal_OfAFormMember_IsRefused()
    {
        var payload = await SemanticsAsync(
            [], "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\nPublic Sub Main()\r\nEnd Sub\r\n", "ExampleView", modules: Modules,
            libraries: new WorkspaceLibraries(["MSForms"], UnattendedRunTests.Shipped),
            forms: [UnattendedRunTests.ExampleView(
                "Public Function Create(ByVal Context As Object, ByRef Dims As TPair, ByVal pt As TPair) As Object\r\nEnd Function\r\n")]);

        var errors = payload.Modules.Single().DeclarationErrors.Where(error => error.Id == VBCompileErrorId.UserDefinedTypeMayNotBePassedByVal).ToArray();
        Assert.HasCount(1, errors, "only pt is ByVal");
    }

    [TestMethod]
    public async Task ARecordParameter_DeclaredByVal_OfADocumentMember_IsRefused()
    {
        var payload = await SemanticsAsync(
            [], "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\nPublic Sub Main()\r\nEnd Sub\r\n", "GameSheet", modules: Modules,
            libraries: DocumentModuleTests.Excel,
            documents:
            [
                ("GameSheet", "Option Explicit\r\nPublic Sub Show(ByVal pt As TPair)\r\nEnd Sub\r\n", RDCore.SDK.Workspace.DocClassType.ExcelWorksheet),
            ]);

        var errors = payload.Modules.Single().DeclarationErrors.Where(error => error.Id == VBCompileErrorId.UserDefinedTypeMayNotBePassedByVal).ToArray();
        Assert.HasCount(1, errors);
    }

    [TestMethod]
    public async Task ARecordParameter_DeclaredByVal_OfATypeOfItsOwnModule_IsRefused()
    {
        var errors = await LoadErrorsAsync([], [],
            "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\nPublic Type TPt\r\n    X As Long\r\nEnd Type\r\n"
            + "Public Sub Show(ByVal pt As TPt)\r\nEnd Sub\r\nPublic Sub Main()\r\nEnd Sub\r\n");

        Assert.HasCount(1, errors, string.Join(" | ", errors));
        Assert.StartsWith(ByVal, errors[0]);
    }

    [TestMethod]
    public async Task ARecordParameter_DeclaredByVal_OfAnEvent_Compiles()
    {
        var errors = await LoadErrorsAsync([("Box", ClassModule("Box", "Option Explicit", "Public Event Changed(ByVal t As TPair)"))], Modules,
            "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\nPublic Sub Main()\r\nEnd Sub\r\n");

        Assert.IsEmpty(errors, string.Join(" | ", errors));
    }

    [TestMethod]
    [DataRow("F (t1)", DisplayName = "F (t1)")]
    [DataRow("Call F((t1))", DisplayName = "Call F((t1))")]
    public Task ARecordGivenInParentheses_IsAValue_AndNoVariableToPass(string statement)
        => AssertCompileError(VariableRequired, "Private Sub F(pt As TPair)\r\n    pt.X = pt.X + 1\r\nEnd Sub", statement);

    [TestMethod]
    public Task ARecordGivenInParentheses_BeforeAnotherArgument_IsAValue_AndNoVariableToPass()
        => AssertCompileError(VariableRequired, "Private Sub F(pt As TPair, n As Long)\r\nEnd Sub", "F (t1), 1");

    [TestMethod]
    [DataRow("Len", DisplayName = "Len")]
    [DataRow("LenB", DisplayName = "LenB")]
    public async Task TheLengthOfARecord_IsNoVariantOfIt(string function)
    {
        var errors = await LoadErrorsAsync([], Modules, $"Attribute VB_Name = \"Program\"\r\nOption Explicit\r\nPublic Sub Main()\r\n    Dim t1 As TPair\r\n    Debug.Print {function}(t1)\r\nEnd Sub\r\n");

        Assert.IsEmpty(errors, string.Join(" | ", errors));
    }

    [TestMethod]
    public async Task ARecordGivenToAParameterOfItsType_ByRef_IsPassed()
        => CollectionAssert.AreEqual(new[] { "4" },
            await RunAsync([], Modules, string.Join("\r\n",
                [
                    "Attribute VB_Name = \"Program\"",
                    "Option Explicit",
                    "Private Sub F(pt As TPair)",
                    "    pt.X = pt.X + 1",
                    "End Sub",
                    "Public Sub Main()",
                    "    Dim t1 As TPair",
                    "    t1.X = 3",
                    "    F t1",
                    "    Debug.Print t1.X",
                    "End Sub",
                ]) + "\r\n"));
}
