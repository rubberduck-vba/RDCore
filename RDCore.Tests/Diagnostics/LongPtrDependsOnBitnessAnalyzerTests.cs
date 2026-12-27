using System.Globalization;
using RDCore.Diagnostics;
using RDCore.Diagnostics.Analyzers;
using RDCore.Diagnostics.Model;
using RDCore.Parsing;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Platform.Protocol;
using RDCore.Tests.Cli;

namespace RDCore.Tests.Diagnostics;

/// <summary>
/// <c>RDC01029</c>: a returned <c>LongPtr</c>, whose type the text does not say, given to what shows it, has another type in the other bitness
/// (<strong>MS-VBAL §2.2</strong>).
/// </summary>
[TestClass]
public sealed class LongPtrDependsOnBitnessAnalyzerTests
{
    private static readonly Uri Document = new(Path.Combine(ModuleWorkspace.Root, "Program.bas"));

    private static (string, string)[] Classes(string type) =>
    [
        ("Holder", ModuleWorkspace.ClassModule("Holder",
            $"Public Kept As {type}",
            $"Public Property Get Handle() As {type}",
            "End Property",
            "Public Property Let VariantProperty(ByVal value As Variant)",
            "End Property",
            "Public Property Let PtrProperty(ByVal value As LongPtr)",
            "End Property",
            $"Public Property Let Both(ByVal value As {type})",
            "End Property",
            $"Public Property Get Both() As {type}",
            "End Property",
            "Public Sub Work()",
            "    Dim v As Variant",
            "    v = Me.Kept",
            "    With Me",
            "        v = .Kept",
            "    End With",
            "    v = Me.Handle",
            "End Sub")),
        ("Keeper", ModuleWorkspace.ClassModule("Keeper",
            $"Public Property Get Handle() As {type}",
            "Attribute Handle.VB_UserMemId = 0",
            "End Property")),
    ];

    private static (string, string)[] Modules(string type) =>
    [
        ("Other", ModuleWorkspace.StandardModule("Other", $"Public Far As {type}")),
        ("Enums", ModuleWorkspace.StandardModule("Enums", "Public Enum Color", "    Red", "End Enum")),
    ];

    private static string Program(string type, string statements) => ModuleWorkspace.StandardModule("Program",
        "Option Explicit",
        $"Private Declare PtrSafe Function Api Lib \"kernel32\" () As {type}",
        "Private Declare PtrSafe Sub ApiLong Lib \"kernel32\" (ByVal given As Long)",
        "Private Type Row",
        $"    Cell As {type}",
        "End Type",
        $"Private Const ModuleConst As {type} = 5",
        $"Public Function FunctionOf() As {type}",
        "End Function",
        $"Public Property Get PropertyOf() As {type}",
        "End Property",
        $"Public Function ArrayOf() As {type}()",
        "End Function",
        "Public Function EnumFunction() As Color",
        "End Function",

        "Private Sub TakeLong(ByVal given As Long)",
        "End Sub",
        "Private Sub TakePtr(ByVal given As LongPtr)",
        "End Sub",
        "Private Sub TakeVariant(ByVal given As Variant)",
        "End Sub",
        "Private Sub TakeVariantByRef(ByRef given As Variant)",
        "End Sub",
        "Private Sub TakeMany(ParamArray given() As Variant)",
        "End Sub",
        "Public Sub Main()",
        "    Body 0",
        "End Sub",
        $"Private Sub Body(ByVal param As {type})",
        "    Dim p As LongPtr, p2 As LongPtr, n As Long, m As LongLong, v As Variant, s As String, d As Double, cu As Currency",
        $"    Dim a(1) As {type}, r As Row, o As Holder, k As Keeper, c As Collection, late As Object",
        "    Set o = New Holder",
        "    Set k = New Keeper",
        "    Set c = New Collection",
        string.Join("\r\n", statements.Split('|').Select(statement => $"    {statement}")),
        "End Sub");

    private static AnalyzerFinding[] FindingsOf(string source, Uri document, ModuleSemanticsDto model)
        => [.. new LongPtrDependsOnBitnessAnalyzer().Analyze(new ModuleAnalysisContext(document, new ModuleParser().Parse(document, source), model))];

    private static async Task<(ModuleSemanticsDto Model, string Program, string[] Errors)> LoadAsync(string type, string statements, bool is64Bit)
    {
        var program = Program(type, statements);
        string[] errors = [];
        var payload = await ModuleWorkspace.SemanticsAsync(Classes(type), program, modules: Modules(type),
            environment: profile => profile with { Is64Bit = is64Bit }, loadErrors: found => errors = found);

        return (payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == "Program"), program, errors);
    }

    // the findings of a program, one that compiles when it says so.
    private static async Task<int> CountAsync(string type, string statements, bool is64Bit, bool compiles)
    {
        var (model, program, errors) = await LoadAsync(type, statements, is64Bit);
        if (compiles)
        {
            Assert.IsEmpty(errors, $"{type}, {(is64Bit ? 64 : 32)}-bit: {string.Join(" / ", errors)}");
        }

        return FindingsOf(program, Document, model).Length;
    }

    // what is returned by what the program declares (fromDeclaration) is not reported when it is declared As LongLong.
    [TestMethod]
    [DataRow("n = FunctionOf()", 0, 1, true, false)]
    [DataRow("n = PropertyOf", 0, 1, true, false)]
    [DataRow("n = Api()", 0, 1, true, false)]
    [DataRow("n = VarPtr(n)", 0, 1, false, false)]
    [DataRow("n = StrPtr(s)", 0, 1, false, false)]
    [DataRow("n = ObjPtr(o)", 0, 1, false, false)]
    [DataRow("m = FunctionOf()", 1, 1, true, true)]
    [DataRow("v = FunctionOf()", 1, 1, true, true)]
    [DataRow("v = PropertyOf", 1, 1, true, true)]
    [DataRow("v = Api()", 1, 1, true, true)]
    [DataRow("v = VarPtr(n)", 1, 1, false, true)]
    [DataRow("v = StrPtr(s)", 1, 1, false, true)]
    [DataRow("v = ObjPtr(o)", 1, 1, false, true)]
    [DataRow("s = TypeName(FunctionOf())", 1, 1, true, true)]
    [DataRow("n = VarType(o.Handle)", 1, 1, true, true)]
    [DataRow("v = k", 1, 1, true, true)]
    [DataRow("v = (k)", 1, 1, true, true)]
    [DataRow("s = TypeName((k))", 1, 1, true, true)]
    [DataRow("v = o.Handle", 1, 1, true, true)]
    [DataRow("v = o.Kept", 1, 1, true, true)]
    [DataRow("With o|v = .Handle|End With", 1, 1, true, true)]
    [DataRow("With o|v = .Kept|End With", 1, 1, true, true)]
    [DataRow("With late|With o|v = .Kept|End With|End With", 1, 1, true, true)]
    [DataRow("v = o.Both", 1, 1, true, true)]
    [DataRow("TakeLong AddressOf Main", 0, 1, false, false)]
    [DataRow("ApiLong AddressOf Main", 0, 1, false, false)]
    [DataRow("ApiLong FunctionOf()", 0, 1, true, true)]
    [DataRow("TakeVariant FunctionOf()", 1, 1, true, true)]
    [DataRow("TakeVariantByRef FunctionOf()", 1, 1, true, true)]
    [DataRow("TakeMany FunctionOf()", 1, 1, true, true)]
    [DataRow("v = Array(FunctionOf())", 1, 1, true, true)]
    [DataRow("c.Add FunctionOf()", 1, 1, true, true)]
    [DataRow("v = (FunctionOf())", 1, 1, true, true)]
    [DataRow("v = ((FunctionOf()))", 1, 1, true, true)]
    [DataRow("For v = FunctionOf() To 10|Next", 1, 1, true, true)]
    [DataRow("o.VariantProperty = FunctionOf()", 1, 1, true, true)]
    public async Task AReturnedLongPtr_GivenToWhatShowsItsType_IsAHint(string statements, int in64Bit, int in32Bit, bool fromDeclaration, bool compiles64)
    {
        Assert.AreEqual(in64Bit, await CountAsync("LongPtr", statements, is64Bit: true, compiles64), "64-bit");
        Assert.AreEqual(in32Bit, await CountAsync("LongPtr", statements, is64Bit: false, compiles: true), "32-bit");
        if (fromDeclaration)
        {
            Assert.AreEqual(0, await CountAsync("LongLong", statements, is64Bit: true, compiles: false), "As LongLong, 64-bit");
            Assert.AreEqual(0, await CountAsync("LongLong", statements, is64Bit: false, compiles: false), "As LongLong, 32-bit");
        }
    }

    [TestMethod]
    [DataRow("n = p", false)]
    [DataRow("n = CLngPtr(5)", false)]
    [DataRow("v = CLngPtr(5)", true)]
    [DataRow("v = Array(VBA.CLngPtr(5), (CLngPtr(0)))", true)]
    [DataRow("v = p", true)]
    [DataRow("s = TypeName(p)", true)]
    [DataRow("v = param", true)]
    [DataRow("v = ModuleConst", true)]
    [DataRow("v = a(1)", true)]
    [DataRow("v = r.Cell", true)]
    [DataRow("v = Other.Far", true)]
    [DataRow("p = FunctionOf()", true)]
    [DataRow("TakePtr FunctionOf()", true)]
    [DataRow("o.PtrProperty = FunctionOf()", true)]
    [DataRow("For p = FunctionOf() To 10|Next", true)]
    [DataRow("p = p2|p = 0|v = 0", true)]
    [DataRow("v = FunctionOf() + 1", true)]
    [DataRow("v = -FunctionOf()", true)]
    [DataRow("v = FunctionOf() = 0", true)]
    [DataRow("If FunctionOf() = 0 Then|End If", true)]
    [DataRow("Debug.Print FunctionOf()", true)]
    [DataRow("s = \"\" & FunctionOf()", true)]
    [DataRow("s = FunctionOf()", true)]
    [DataRow("s = CStr(FunctionOf())", true)]
    [DataRow("s = Hex$(FunctionOf())", true)]
    [DataRow("n = CLng(FunctionOf())", true)]
    [DataRow("MsgBox FunctionOf()", true)]
    [DataRow("d = FunctionOf()", true)]
    [DataRow("cu = FunctionOf()", false)]
    [DataRow("s = TypeName(k)", true)]
    [DataRow("TakeVariant k", true)]
    [DataRow("Set v = k", true)]
    [DataRow("v = ArrayOf()", true)]
    [DataRow("v = ArrayOf()(1)", true)]
    [DataRow("v = EnumFunction()", true)]
    [DataRow("late.Anything = FunctionOf()", true)]
    public async Task AValueWhoseTypeTheTextSays_OrThatShowsNoType_IsNotReported(string statements, bool compiles64)
    {
        Assert.AreEqual(0, await CountAsync("LongPtr", statements, is64Bit: true, compiles64), "64-bit");
        Assert.AreEqual(0, await CountAsync("LongPtr", statements, is64Bit: false, compiles: true), "32-bit");
    }

    // a function's name in its own body is its variable; written as a call, it is one.
    [TestMethod]
    public async Task AFunctionsOwnName_IsItsVariable_AndACallOfItIsACall()
    {
        var program = ModuleWorkspace.StandardModule("Program",
            "Public Function Own() As LongPtr",
            "    Dim v As Variant",
            "    v = Own",
            "    v = Own()",
            "End Function");
        var payload = await ModuleWorkspace.SemanticsAsync([], program);

        var finding = FindingsOf(program, Document, payload.Modules.Single()).Single();

        Assert.AreEqual(4, finding.Range.Start.Line);
    }

    // Holder.Work reads Me.Kept and, in a With Me block, .Kept: variables of its module. Me.Handle is a call, and the one hint.
    [TestMethod]
    public async Task MesPublicField_IsAVariableOfTheModule()
    {
        var holder = Classes("LongPtr")[0];
        var payload = await ModuleWorkspace.SemanticsAsync(Classes("LongPtr"), ModuleWorkspace.StandardModule("Program"), modules: Modules("LongPtr"));
        var model = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == "Holder");

        var finding = FindingsOf(holder.Item2, new Uri(Path.Combine(ModuleWorkspace.Root, "Holder.cls")), model).Single();

        Assert.Contains("Handle", finding.Message);
    }

    [TestMethod]
    [DataRow(true, "LongLong", "Long", 32, DisplayName = "64-bit")]
    [DataRow(false, "Long", "LongLong", 64, DisplayName = "32-bit")]
    public async Task TheMessage_NamesTheTypeHere_AndTheOneInTheOtherBitness(bool is64Bit, string here, string there, int otherBitness)
    {
        var (model, program, _) = await LoadAsync("LongPtr", "v = FunctionOf()", is64Bit);

        var finding = FindingsOf(program, Document, model).Single();

        Assert.AreEqual(RDCoreDiagnosticId.LongPtrDependsOnBitness.ToCode(), finding.Code);
        Assert.AreEqual(
            string.Format(CultureInfo.CurrentUICulture, RDCoreDiagnosticsResources.LongPtrDependsOnBitness_Message, "FunctionOf", here, there, otherBitness),
            finding.Message);
    }

    // the error of the 64-bit program's `n = FunctionOf()`, moved over the value `v` is given.
    [TestMethod]
    public async Task AValueACompileErrorOverlaps_IsNotReported()
    {
        var (model, program, _) = await LoadAsync("LongPtr", "v = FunctionOf()|n = FunctionOf()", is64Bit: true);
        var range = FindingsOf(program, Document, model).Single().Range;
        var error = model.Procedures.SelectMany(procedure => procedure.CompileErrors).First();

        var moved = model with
        {
            Procedures =
            [
                .. model.Procedures.Select(procedure => procedure with
                {
                    CompileErrors = [error with { Location = error.Location with { Range = range } }],
                }),
            ],
        };

        Assert.IsEmpty(FindingsOf(program, Document, moved));
    }

    [TestMethod]
    public async Task AHostThatDoesNotSayTheBitness_HasNothingReported()
    {
        var (model, program, _) = await LoadAsync("LongPtr", "v = FunctionOf()", is64Bit: true);

        Assert.IsEmpty(FindingsOf(program, Document, model with { Is64Bit = null }));
    }
}
