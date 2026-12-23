using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.CLI.Host.Handlers;
using RDCore.Parsing;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Semantics;
using RDCore.Tests.Cli;

namespace RDCore.Tests.Diagnostics;

/// <summary>
/// An analyzer tells <c>LongPtr</c> from the type it is an alias of (<strong>MS-VBAL §2.2</strong>): the facts it is sent name each declared type as it is
/// declared and say whether it is <c>LongPtr</c>, though the two are one type to every conversion and call.
/// </summary>
/// <remarks>
/// The analyzer of these tests reports a <c>LongPtr</c> given to a <c>LongLong</c>, which compiles for 64-bit only. It is given what a real one is: the syntax
/// tree, and the facts as they were serialized.
/// </remarks>
[TestClass]
public sealed class LongPtrOnTheWireTests
{
    private sealed class LongPtrGivenToALongLong : IModuleAnalyzer
    {
        private static readonly RDCoreDiagnosticCode Code = new("TST", 1);

        public IReadOnlyList<RDCoreDiagnosticCode> Codes => [Code];

        public IEnumerable<AnalyzerFinding> Analyze(ModuleAnalysisContext context)
        {
            var procedures = context.Semantics!.Procedures;
            var facts = procedures.SelectMany(procedure => procedure.Expressions).DistinctBy(fact => fact.Node).ToDictionary(fact => fact.Node);

            var assigned = context.ParseResult.SyntaxTree!.Descendants().OfType<AssignmentStatementNode>()
                .Where(assignment => facts.TryGetValue(assignment.Target.Identity, out var target) && IsALongLong(target))
                .Select(assignment => assignment.Value.Identity);
            var given = procedures.SelectMany(procedure => procedure.Arguments ?? [])
                .Where(argument => argument.ParameterDeclaredType == VBTypeNames.VBLongLong && argument.ParameterIsLongPtr == false)
                .Select(argument => argument.Argument);

            return assigned.Concat(given)
                .Select(node => facts.GetValueOrDefault(node))
                .OfType<ExpressionFactDto>()
                .Where(fact => fact.IsLongPtr == true)
                .Select(fact => new AnalyzerFinding(Code, fact.Location.Range, DiagnosticSeverity.Warning, "LongPtr given to a LongLong"));
        }

        // what a Property Let is given is what a target that names one is written as.
        private static bool IsALongLong(ExpressionFactDto target) => target.LetValueType is { } value
            ? value == VBTypeNames.VBLongLong && target.LetValueIsLongPtr == false
            : target.DeclaredType == VBTypeNames.VBLongLong && target.IsLongPtr == false;
    }

    private static readonly Uri Document = new(Path.Combine(ModuleWorkspace.Root, "Program.bas"));

    private static string Holder(string type) => ModuleWorkspace.ClassModule("Holder", $"Public Kept As {type}");

    private static string Other(string type) => ModuleWorkspace.StandardModule("Other", $"Public Far As {type}");

    // everything the statements read is declared as the type; what they write, and what Take and TakeAll take, is a LongLong.
    private static string Program(string type, params string[] statements) => ModuleWorkspace.StandardModule("Program",
        "Option Explicit",
        "Private Type Row",
        $"    Cell As {type}",
        $"    Cells(1) As {type}",
        $"    More() As {type}",
        "End Type",
        $"Private Const ModuleConst As {type} = 5",
        $"Private moduleVar As {type}",
        $"Private moduleGrown() As {type}",
        "Private moduleRow As Row",
        $"Public Property Get PropertyOf() As {type}",
        "End Property",
        $"Public Function FunctionOf() As {type}",
        "End Function",
        "Private Sub Take(ByVal given As LongLong)",
        "End Sub",
        "Private Sub TakeAll(ByRef given() As LongLong)",
        "End Sub",
        "Public Sub Main()",
        "    Body 0",
        "End Sub",
        $"Private Sub Body(ByVal param As {type})",
        $"    Const OwnConst As {type} = 5",
        $"    Static held As {type}",
        $"    Dim own As {type}, fixedOnes(1) As {type}, grown() As {type}",
        "    Dim r As Row, c As Holder, o As Object, n As LongLong, m As LongLong, numbers() As LongLong, others() As LongLong",
        // the LongLong is seen first, so a type found by its equal would be the LongLong.
        "    n = m",
        "    numbers = others",
        string.Join("\r\n", statements.Select(statement => $"    {statement}")),
        "End Sub");

    private static AnalyzerFinding[] FindingsOf(string program, SemanticsPayload payload)
    {
        var model = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == "Program");
        return [.. new LongPtrGivenToALongLong().Analyze(new ModuleAnalysisContext(Document, new ModuleParser().Parse(Document, program), model))];
    }

    private static async Task<int> CountAsync(string type, string statement, bool is64Bit = true)
    {
        var program = Program(type, statement);
        string[] errors = [];
        var payload = await ModuleWorkspace.SemanticsAsync([("Holder", Holder(type))], program, modules: [("Other", Other(type))],
            environment: profile => profile with { Is64Bit = is64Bit }, loadErrors: found => errors = found);

        Assert.IsEmpty(errors, $"{type}, {(is64Bit ? 64 : 32)}-bit: {string.Join(" / ", errors)}");
        return FindingsOf(program, payload).Length;
    }

    [TestMethod]
    [DataRow("n = own", DisplayName = "a local variable")]
    [DataRow("n = held", DisplayName = "a Static")]
    [DataRow("n = param", DisplayName = "a parameter")]
    [DataRow("n = moduleVar", DisplayName = "a variable of the module")]
    [DataRow("n = Other.Far", DisplayName = "a variable of another module")]
    [DataRow("n = c.Kept", DisplayName = "a field of a class")]
    [DataRow("n = r.Cell", DisplayName = "a field of a record")]
    [DataRow("n = ModuleConst", DisplayName = "a constant of the module")]
    [DataRow("n = OwnConst", DisplayName = "a constant of the procedure")]
    [DataRow("n = PropertyOf", DisplayName = "a property")]
    [DataRow("n = FunctionOf()", DisplayName = "a function")]
    [DataRow("n = fixedOnes(1)", DisplayName = "an element of a fixed-size array")]
    [DataRow("n = grown(1)", DisplayName = "an element of a resizable array")]
    [DataRow("n = r.Cells(1)", DisplayName = "an element of a record's fixed-size array")]
    [DataRow("n = r.More(1)", DisplayName = "an element of a record's resizable array")]
    [DataRow("Take own", DisplayName = "an argument")]
    public async Task WhatIsDeclaredAsLongPtr_IsToldFromALongLong(string statement)
    {
        foreach (var is64Bit in new[] { true, false })
        {
            Assert.AreEqual(1, await CountAsync("LongPtr", statement, is64Bit), $"declared As LongPtr, {(is64Bit ? 64 : 32)}-bit");
            Assert.AreEqual(0, await CountAsync("LongLong", statement, is64Bit), $"declared As LongLong, {(is64Bit ? 64 : 32)}-bit");
        }
    }

    // a whole array of LongPtr is an array of LongLong in a 64-bit environment only.
    [TestMethod]
    [DataRow("numbers = grown", DisplayName = "an array")]
    [DataRow("numbers = r.More", DisplayName = "an array of a record")]
    [DataRow("TakeAll grown", DisplayName = "an array argument")]
    public async Task AnArrayDeclaredAsLongPtr_IsToldFromOneOfLongLong(string statement)
    {
        Assert.AreEqual(1, await CountAsync("LongPtr", statement), "declared As LongPtr");
        Assert.AreEqual(0, await CountAsync("LongLong", statement), "declared As LongLong");
    }

    [TestMethod]
    [DataRow("n = CLngPtr(5)", 1, DisplayName = "CLngPtr")]
    [DataRow("n = VarPtr(m)", 1, DisplayName = "VarPtr")]
    [DataRow("n = StrPtr(\"a\")", 1, DisplayName = "StrPtr")]
    [DataRow("n = ObjPtr(o)", 1, DisplayName = "ObjPtr")]
    [DataRow("Take AddressOf Main", 1, DisplayName = "AddressOf")]
    public async Task WhatReturnsALongPtr_IsToldFromALongLong(string statement, int expected)
    {
        Assert.AreEqual(expected, await CountAsync("LongLong", statement, is64Bit: true), "64-bit");
        Assert.AreEqual(expected, await CountAsync("LongLong", statement, is64Bit: false), "32-bit");
    }

    [TestMethod]
    public async Task WhatReturnsALongLong_IsNotALongPtr() => Assert.AreEqual(0, await CountAsync("LongLong", "n = CLngLng(5)"));

    // a declaration nothing reads is told from what it is declared as alone.
    [TestMethod]
    [DataRow("LongPtr", true, true, DisplayName = "LongPtr, 64-bit")]
    [DataRow("LongPtr", false, true, DisplayName = "LongPtr, 32-bit")]
    [DataRow("LongLong", true, false, DisplayName = "LongLong, 64-bit")]
    [DataRow("LongLong", false, false, DisplayName = "LongLong, 32-bit")]
    public async Task EachDeclaration_SaysWhetherItIsLongPtr(string type, bool is64Bit, bool expected)
    {
        var program = ModuleWorkspace.StandardModule("Program",
            "Option Explicit",
            "Private Type Row",
            $"    Cell As {type}",
            $"    Cells(1) As {type}",
            $"    More() As {type}",
            "End Type",
            $"Private Const ModuleConst As {type} = 5",
            $"Private moduleVar As {type}",
            $"Private moduleFixed(1) As {type}",
            $"Private moduleGrown() As {type}",
            $"Public Property Get PropertyOf() As {type}",
            "End Property",
            $"Public Function FunctionOf(ByVal param As {type}) As {type}",
            "End Function",
            "Public Sub Main()",
            $"    Const OwnConst As {type} = 5",
            $"    Static held As {type}",
            $"    Dim own As {type}, fixedOnes(1) As {type}, grown() As {type}",
            "End Sub");
        var payload = await ModuleWorkspace.SemanticsAsync([("Holder", Holder(type))], program, environment: profile => profile with { Is64Bit = is64Bit });

        var declarations = payload.Modules.SelectMany(module => module.Declarations).ToArray();
        foreach (var name in new[]
        {
            "ModuleConst", "moduleVar", "moduleFixed", "moduleGrown", "PropertyOf", "FunctionOf", "param", "OwnConst", "held", "own", "fixedOnes", "grown", "Kept",
            "Cell", "Cells", "More",
        })
        {
            Assert.AreEqual((bool?)expected, declarations.Single(declaration => declaration.Name == name).IsLongPtr, name);
        }
    }

    // one declaration stands for a property, its first accessor as written: it says what the Property Get returns, whichever that is.
    [TestMethod]
    [DataRow("LongPtr", true, true, DisplayName = "LongPtr, 64-bit")]
    [DataRow("LongPtr", false, true, DisplayName = "LongPtr, 32-bit")]
    [DataRow("LongLong", true, false, DisplayName = "LongLong, 64-bit")]
    [DataRow("LongLong", false, false, DisplayName = "LongLong, 32-bit")]
    public async Task APropertysDeclaration_SaysWhatItsGetReturns(string type, bool is64Bit, bool expected)
    {
        var program = ModuleWorkspace.StandardModule("Program",
            "Option Explicit",
            $"Public Property Let LetFirst(ByVal value As {type})",
            "End Property",
            $"Public Property Get LetFirst() As {type}",
            "End Property",
            "Public Property Set SetFirst(ByVal value As Holder)",
            "End Property",
            "Public Property Get SetFirst() As Holder",
            "End Property",
            $"Public Property Get GetFirst() As {type}",
            "End Property",
            $"Public Property Let GetFirst(ByVal value As {type})",
            "End Property",
            "Public Sub Main()",
            "End Sub");
        var payload = await ModuleWorkspace.SemanticsAsync([("Holder", Holder(type))], program, environment: profile => profile with { Is64Bit = is64Bit });
        var declarations = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == "Program").Declarations;

        (string?, DeclaredTypeKind?, bool?) Of(string name) => declarations.Where(declaration => declaration.Name == name)
            .Select(declaration => (declaration.DeclaredType, declaration.TypeKind, declaration.IsLongPtr)).Single();

        Assert.AreEqual((type, DeclaredTypeKind.Intrinsic, expected), Of("LetFirst"));
        Assert.AreEqual((type, DeclaredTypeKind.Intrinsic, expected), Of("GetFirst"));
        Assert.AreEqual(("Holder", DeclaredTypeKind.Class, false), Of("SetFirst"));
    }

    [TestMethod]
    [DataRow(true, DisplayName = "64-bit")]
    [DataRow(false, DisplayName = "32-bit")]
    public async Task AConversion_SaysWhichSideIsLongPtr(bool is64Bit)
    {
        var program = ModuleWorkspace.StandardModule("Program",
            "Option Explicit",
            "Public Sub Main()",
            "    Dim p As LongPtr, d As Double, i As Integer",
            "    d = p",
            "    p = i",
            "End Sub");
        var payload = await ModuleWorkspace.SemanticsAsync([], program, environment: profile => profile with { Is64Bit = is64Bit });
        var conversions = payload.Modules.Single().Procedures.SelectMany(procedure => procedure.Runtime?.Conversions ?? [])
            .Select(conversion => (conversion.SourceIsLongPtr, conversion.DestinationIsLongPtr)).ToArray();

        CollectionAssert.Contains(conversions, ((bool?)true, (bool?)false), "d = p");
        CollectionAssert.Contains(conversions, ((bool?)false, (bool?)true), "p = i");
    }

    // the two are equal types, so an edit from one to the other changes no variable; what is said of each is what it is declared as now.
    [TestMethod]
    [DataRow("LongLong", "LongPtr", false, DisplayName = "to LongPtr")]
    [DataRow("LongPtr", "LongLong", false, DisplayName = "to LongLong")]
    [DataRow("LongLong", "LongPtr", true, DisplayName = "to LongPtr, while a program is in progress")]
    [DataRow("LongPtr", "LongLong", true, DisplayName = "to LongLong, while a program is in progress")]
    public async Task AnEditFromOneNameToTheOther_IsWhatIsSaid(string before, string after, bool inProgress)
    {
        string[] statements =
        [
            "n = own", "n = held", "n = param", "n = moduleVar", "n = Other.Far", "n = c.Kept", "n = r.Cell", "n = moduleRow.Cell", "n = ModuleConst", "n = OwnConst",
            "n = PropertyOf", "n = FunctionOf()", "n = fixedOnes(1)", "n = r.Cells(1)", "numbers = grown", "numbers = moduleGrown", "numbers = moduleRow.More",
        ];
        int CountOf(string type) => type == "LongPtr" ? statements.Length : 0;

        var (first, edited) = (Program(before, statements), Program(after, statements));
        await ModuleWorkspace.WithHostAsync([("Holder", Holder(before))], first, async provider =>
        {
            async Task<SemanticsPayload> SemanticsAsync()
                => PlatformJson.Deserialize<SemanticsPayload>((await new HostSemanticsHandler(provider, Substitute.For<IProjectAnalysisSessions>())
                    .Handle(new HostSemanticsParams { ModuleName = "Program" }, CancellationToken.None)).Json)!;

            Assert.HasCount(CountOf(before), FindingsOf(first, await SemanticsAsync()));

            provider.Session.Symbols.HoldsStoredValues = inProgress;
            var errors = await ModuleWorkspace.ReloadAsync(provider, ("Holder", ModuleType.ClassModule, Holder(after)), ("Other", ModuleType.StdModule, Other(after)),
                ("Program", ModuleType.StdModule, edited));

            Assert.IsEmpty(errors, string.Join(" / ", errors));
            Assert.IsEmpty(provider.Session.Symbols.HeldDefinitions, "a variable of an equal type is the variable it was");
            Assert.HasCount(CountOf(after), FindingsOf(edited, await SemanticsAsync()));
        }, modules: [("Other", Other(before))]);
    }
}
