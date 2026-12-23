using RDCore.Diagnostics.Analyzers;
using RDCore.Parsing;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Semantics;
using RDCore.SDK.Server.ProtocolExtensions;
using RDCore.Tests.Cli;

namespace RDCore.Tests.Diagnostics;

/// <summary>
/// A field of a user-defined type (<strong>MS-VBAL §5.2.3.3</strong>) has a declaration fact: what it is declared as and where, and no count of what reads it.
/// </summary>
[TestClass]
public sealed class RecordFieldFactTests
{
    private static readonly string[] Records =
    [
        "Option Explicit",
        "Private Type Inner",
        "    Cell As Long",
        "End Type",
        "Private Type Outer",
        "    Cell As String",
        "    Nested As Inner",
        "    Grid(1) As Integer",
        "End Type",
        "Private Cell As Double",
        "Public Sub Main()",
        "End Sub",
    ];

    [TestMethod]
    [DataRow(false, DisplayName = "a standard module")]
    [DataRow(true, DisplayName = "a class module")]
    public async Task EachFieldOfARecord_HasAFactOfItsOwn(bool isClass)
    {
        var name = isClass ? "Holder" : "Program";
        var source = isClass ? ModuleWorkspace.ClassModule(name, Records) : ModuleWorkspace.StandardModule(name, Records);
        var payload = await ModuleWorkspace.SemanticsAsync(isClass ? [(name, source)] : [],
            isClass ? ModuleWorkspace.StandardModule("Program", "Public Sub Main()", "End Sub") : source);
        var model = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == name);
        var lines = source.Split("\r\n");

        var fields = model.Declarations.Where(declaration => declaration.Kind is DeclarationKind.TypeMember)
            .OrderBy(declaration => declaration.Location.Range.Start)
            .ToArray();

        CollectionAssert.AreEqual(
            new[]
            {
                ("Cell", "Cell As Long", (DeclaredTypeKind?)DeclaredTypeKind.Intrinsic, "Long", false, false),
                ("Cell", "Cell As String", DeclaredTypeKind.Intrinsic, "String", false, false),
                ("Nested", "Nested As Inner", DeclaredTypeKind.UserDefinedType, "Inner", false, false),
                ("Grid", "Grid(1) As Integer", DeclaredTypeKind.Intrinsic, "Integer", true, true),
            },
            fields.Select(field => (field.Name, lines[field.Location.Range.Start.Line].Trim(), field.TypeKind,
                field.DeclaredType!, field.IsArray, field.IsFixedSize)).ToArray());
        Assert.IsTrue(fields.All(field => field.References is null && field.ReferencedFrom is null), "what reads a field is not counted");
        Assert.AreEqual(fields.Length, fields.Select(field => field.Symbol.AbsoluteUri).Distinct().Count(), "a fact is of one field, whatever its name");
        var variable = model.Declarations.Single(declaration => declaration is { Name: "Cell", Kind: DeclarationKind.Variable });
        Assert.AreEqual("Double", variable.DeclaredType, "the module's variable of the same name");
        Assert.IsNotNull(variable.References);
    }

    private static async Task<AnalyzerFinding[]> FindingsAsync(IModuleAnalyzer analyzer, string name, params string[] lines)
    {
        var isClass = name != "Program";
        var source = isClass ? ModuleWorkspace.ClassModule(name, lines) : ModuleWorkspace.StandardModule(name, lines);
        string[] errors = [];
        var payload = await ModuleWorkspace.SemanticsAsync(isClass ? [(name, source)] : [],
            isClass ? ModuleWorkspace.StandardModule("Program", "Public Sub Main()", "End Sub") : source, loadErrors: found => errors = found);
        Assert.IsEmpty(errors, string.Join(" / ", errors));
        var model = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == name);
        var uri = new Uri(Path.Combine(ModuleWorkspace.Root, $"{name}.{(isClass ? "cls" : "bas")}"));
        return [.. analyzer.Analyze(new ModuleAnalysisContext(uri, new ModuleParser().Parse(uri, source), model))];
    }

    private static async Task<string> FixedAsync(IModuleAnalyzer analyzer, string name, params string[] lines)
    {
        var fix = (await FindingsAsync(analyzer, name, lines)).Select(finding => finding.Fixes?.Edits.SingleOrDefault()).Distinct().Single();
        Assert.IsNotNull(fix);
        return fix.Edits.ApplyTo(name == "Program" ? ModuleWorkspace.StandardModule(name, lines) : ModuleWorkspace.ClassModule(name, lines));
    }

    // a field's name is the record's: the name a fix gives a new declaration of the module is not taken by one.
    [TestMethod]
    public async Task TheLocalForAResult_MayHaveTheNameOfAField()
        => StringAssert.Contains(await FixedAsync(new ImplicitResultLocalAnalyzer(), "Program",
            "Option Explicit",
            "Private Type Row",
            "    result As Long",
            "End Type",
            "Public Function Total() As Long",
            "    Total = 1",
            "    Total = Total + 1",
            "End Function"), "Dim result As Long");

    [TestMethod]
    public async Task TheLocalCopyOfAParameter_MayHaveTheNameOfAField()
        => StringAssert.Contains(await FixedAsync(new AssignedByValParameterAnalyzer(), "Program",
            "Option Explicit",
            "Private Type Row",
            "    localN As Long",
            "End Type",
            "Public Sub Work(ByVal n As Long)",
            "    n = n + 1",
            "    Debug.Print n",
            "End Sub"), "Dim localN As Long");

    [TestMethod]
    public async Task TheVariableOfAPropertyGet_MayHaveTheNameOfAField()
        => StringAssert.Contains(await FixedAsync(new WriteOnlyPropertyAnalyzer(), "Shape",
            "Option Explicit",
            "Private Type Row",
            "    mSize As Long",
            "End Type",
            "Public Property Let Size(ByVal value As Long)",
            "    Debug.Print value",
            "End Property"), "Private mSize As Long\r\n");

    [TestMethod]
    public async Task AFieldDeclaredAsNew_IsNotReportedAsAVariableIs()
        => Assert.IsEmpty(await FindingsAsync(new NewOfAClassNotCreatableAnalyzer(), "Program",
            "Option Explicit",
            "Private Type Row",
            "    Failure As New ErrObject",
            "End Type",
            "Public Sub Main()",
            "    Dim r As Row",
            "End Sub"));
}
