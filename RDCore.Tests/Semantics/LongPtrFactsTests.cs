using RDCore.SDK.Platform.Protocol;
using RDCore.Tests.Cli;

namespace RDCore.Tests.Semantics;

/// <summary>
/// What the host states of <c>LongPtr</c> (MS-VBAL §2.2) on the facts it sends: the bitness of the environment, the type of each declaration and parameter,
/// and whether a type is <c>LongPtr</c>.
/// </summary>
[TestClass]
public sealed class LongPtrFactsTests
{
    private static async Task<ModuleSemanticsDto> ModelAsync(string program, bool is64Bit = true, (string, string)[]? classes = null)
    {
        string[] errors = [];
        var payload = await ModuleWorkspace.SemanticsAsync(classes ?? [], program, environment: profile => profile with { Is64Bit = is64Bit },
            loadErrors: found => errors = found);

        Assert.IsEmpty(errors, string.Join(" / ", errors));
        return payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == "Program");
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task TheModule_SaysTheBitnessOfItsEnvironment(bool is64Bit)
        => Assert.AreEqual(is64Bit, (await ModelAsync(ModuleWorkspace.StandardModule("Program", "Public Sub Main()", "End Sub"), is64Bit)).Is64Bit);

    [TestMethod]
    public async Task ADeclaration_NamesItsType_AndSaysWhetherItIsLongPtr()
    {
        var model = await ModelAsync(ModuleWorkspace.StandardModule("Program",
            "Private pointer As LongPtr",
            "Private whole As LongLong",
            "Private pointers(1) As LongPtr",
            "Public Sub Main()",
            "End Sub"));

        (string?, bool?) Of(string name) => model.Declarations.Where(declaration => declaration.Name == name)
            .Select(declaration => (declaration.DeclaredType, declaration.IsLongPtr)).Single();

        Assert.AreEqual(("LongPtr", true), Of("pointer"));
        Assert.AreEqual(("LongLong", false), Of("whole"));
        Assert.AreEqual(("LongPtr", true), Of("pointers"));
        Assert.AreEqual(((string?)null, (bool?)null), Of("Main"));
    }

    [TestMethod]
    public async Task AnArgument_SaysWhatItsParameterIsDeclaredAs()
    {
        var model = await ModelAsync(ModuleWorkspace.StandardModule("Program",
            "Private Declare PtrSafe Sub Raw Lib \"kernel32\" (given As Any)",
            "Private Sub TakeAll(ByRef given() As LongPtr)",
            "End Sub",
            "Private Sub TakeMany(ParamArray given() As Variant)",
            "End Sub",
            "Public Sub Main()",
            "    Dim many() As LongPtr, n As Long",
            "    TakeAll many",
            "    TakeMany n",
            "    Raw n",
            "End Sub"));
        var arguments = model.Procedures.SelectMany(procedure => procedure.Arguments ?? []).ToArray();

        var array = arguments.Single(argument => !argument.IsParamArray && !argument.IsExternal);
        Assert.AreEqual(("LongPtr", true, true), (array.ParameterDeclaredType, array.ParameterIsArray, array.ParameterIsLongPtr));
        var many = arguments.Single(argument => argument.IsParamArray);
        Assert.AreEqual(("Variant", true, false), (many.ParameterDeclaredType, many.ParameterIsArray, many.ParameterIsLongPtr));
        var any = arguments.Single(argument => argument.IsExternal);
        Assert.AreEqual(((bool?)null, (bool?)null), (any.ParameterIsArray, any.ParameterIsLongPtr));
    }

    [TestMethod]
    public async Task ADefaultMemberDeclaredAsLongPtr_SaysSo()
    {
        var keeper = ("Keeper", ModuleWorkspace.ClassModule("Keeper", "Public Property Get Handle() As LongPtr", "Attribute Handle.VB_UserMemId = 0",
            "End Property"));
        var model = await ModelAsync(ModuleWorkspace.StandardModule("Program",
            "Public Sub Main()",
            "    Dim k As Keeper, v As Variant",
            "    Set k = New Keeper",
            "    v = k",
            "End Sub"), classes: [keeper]);

        var member = model.Procedures.SelectMany(procedure => procedure.Expressions).Select(fact => fact.DefaultMember).First(found => found is not null)!;

        Assert.AreEqual(("LongPtr", (bool?)true), (member.DeclaredType, member.IsLongPtr));
    }

    [TestMethod]
    [DataRow("LongPtr", true)]
    [DataRow("LongLong", false)]
    public async Task AVariantThatIsGivenAValue_SaysWhetherOneWasDeclaredAsLongPtr(string type, bool expected)
    {
        var model = await ModelAsync(ModuleWorkspace.StandardModule("Program",
            "Public Sub Main()",
            $"    Dim p As {type}, v As Variant",
            "    v = p",
            "    Debug.Print v",
            "End Sub"));

        Assert.AreEqual(expected, model.Declarations.Single(declaration => declaration.Name == "v").AssignedSubtypes?.HasLongPtr);
    }
}
