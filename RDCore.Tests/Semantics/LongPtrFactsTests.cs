using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Semantics;
using RDCore.SDK.Semantics.Facts;
using RDCore.Tests.Cli;

namespace RDCore.Tests.Semantics;

/// <summary>
/// What the host states of <c>LongPtr</c> (MS-VBAL §2.2) on the facts it sends: the bitness of the environment, the type of each declaration and parameter,
/// and whether a type is <c>LongPtr</c>.
/// </summary>
[TestClass]
public sealed class LongPtrFactsTests
{
    private static async Task<ModuleSemanticsDto> ModelAsync(string program, bool is64Bit = true, (string, string)[]? classes = null,
        (string, string)[]? modules = null)
    {
        string[] errors = [];
        var payload = await ModuleWorkspace.SemanticsAsync(classes ?? [], program, modules: modules, environment: profile => profile with { Is64Bit = is64Bit },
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

    // the type LongPtr is an alias of in the environment (MS-VBAL §2.2).
    private static string OwnTypeOf(bool is64Bit) => is64Bit ? "LongLong" : "Long";

    [TestMethod]
    [DataRow(true, true, DisplayName = "64-bit, the LongPtr first")]
    [DataRow(true, false, DisplayName = "64-bit, the LongPtr last")]
    [DataRow(false, true, DisplayName = "32-bit, the LongPtr first")]
    [DataRow(false, false, DisplayName = "32-bit, the LongPtr last")]
    public async Task AVariantGivenBothNamesOfOneType_IsReadAsLongPtr(bool is64Bit, bool longPtrFirst)
    {
        var model = await ModelAsync(ModuleWorkspace.StandardModule("Program",
            "Public Sub Main()",
            $"    Dim c As Boolean, p As LongPtr, own As {OwnTypeOf(is64Bit)}, v As Variant, d As Double",
            longPtrFirst ? "    If c Then v = p Else v = own" : "    If c Then v = own Else v = p",
            "    d = v",
            "End Sub"), is64Bit);
        var procedure = model.Procedures.Single();

        Assert.AreEqual("LongPtr", procedure.VariantReads!.Value.Single().Subtypes.OnlySubtype);
        var read = procedure.Runtime!.Conversions.Single(conversion => conversion is { Site: ConversionSite.Assignment, Destination: "Double" });
        Assert.AreEqual(("LongPtr", (bool?)true), (read.Source, read.SourceIsLongPtr));
    }

    // the conversions of the statement, where v holds what p or own does: those to a Double of what is not one, and those parentheses make.
    private static async Task<(ConversionFactDto[] ToDouble, ConversionFactDto[] OfParentheses)> ReadingBothNamesAsync(
        bool is64Bit, bool longPtrFirst, params string[] statement)
    {
        var model = await ModelAsync(ModuleWorkspace.StandardModule("Program",
        [
            "Public Sub Main()",
            $"    Dim c As Boolean, p As LongPtr, own As {OwnTypeOf(is64Bit)}, v As Variant, d As Double",
            longPtrFirst ? "    If c Then v = p Else v = own" : "    If c Then v = own Else v = p",
            .. statement,
            "End Sub",
        ]), is64Bit);
        var conversions = model.Procedures.Single().Runtime!.Conversions;

        return ([.. conversions.Where(conversion => conversion is { Destination: "Double", Source: not "Double" })],
            [.. conversions.Where(conversion => conversion.Site is ConversionSite.OperatorOperand)]);
    }

    // MS-VBAL §5.6.6: the declared type of a parenthesized expression is that of the expression it encloses.
    [TestMethod]
    [DataRow(true, true, DisplayName = "64-bit, the LongPtr first")]
    [DataRow(true, false, DisplayName = "64-bit, the LongPtr last")]
    [DataRow(false, true, DisplayName = "32-bit, the LongPtr first")]
    [DataRow(false, false, DisplayName = "32-bit, the LongPtr last")]
    public async Task AVariantReadInParentheses_IsReadAsLongPtr(bool is64Bit, bool longPtrFirst)
    {
        foreach (var value in new[] { "(v)", "((v))" })
        {
            var (assigned, enclosed) = await ReadingBothNamesAsync(is64Bit, longPtrFirst, $"    d = {value}");

            Assert.AreEqual(("LongPtr", (bool?)true), (assigned.Single().Source, assigned.Single().SourceIsLongPtr), value);
            Assert.IsNotEmpty(enclosed, $"{value}: the parentheses convert what they enclose");
            Assert.IsTrue(enclosed.All(conversion => conversion is
                { Source: "LongPtr", SourceIsLongPtr: true, Destination: "LongPtr", DestinationIsLongPtr: true }), $"{value}: what they enclose");
        }
    }

    // MS-VBAL §5.6.9: an operation has a type of its own, which is not its operand's.
    [TestMethod]
    [DataRow(true, DisplayName = "64-bit")]
    [DataRow(false, DisplayName = "32-bit")]
    public async Task TheResultOfAUnaryOperator_IsNotLongPtr(bool is64Bit)
    {
        foreach (var value in new[] { "-v", "Not v", "-(v)", "-p", "Not p", "-(p)" })
        {
            var (assigned, operands) = await ReadingBothNamesAsync(is64Bit, true, $"    d = {value}");

            Assert.AreEqual((OwnTypeOf(is64Bit), (bool?)false), (assigned.Single(conversion => conversion.Site is ConversionSite.Assignment).Source,
                assigned.Single(conversion => conversion.Site is ConversionSite.Assignment).SourceIsLongPtr), value);
            // the operand is converted to the type of the operation; only what parentheses enclose keeps its own.
            Assert.HasCount(value.Contains('(') ? 1 : 0, operands.Where(conversion => conversion.DestinationIsLongPtr == true), $"{value}: the operands");
        }
    }

    [TestMethod]
    [DataRow(true, DisplayName = "64-bit")]
    [DataRow(false, DisplayName = "32-bit")]
    public async Task ALongPtrInParentheses_IsDeclaredLongPtr(bool is64Bit)
    {
        foreach (var value in new[] { "(p)", "((p))" })
        {
            var model = await ModelAsync(ModuleWorkspace.StandardModule("Program",
                "Public Sub Main()",
                "    Dim o As Object, p As LongPtr, v As Variant, d As Double, s As String",
                $"    d = {value}",
                $"    o.Report {value}",
                $"    undeclared = {value}",
                $"    v = {value}",
                "    s = v",
                $"    Select Case {value}",
                "    Case d",
                "    End Select",
                "End Sub"), is64Bit);
            var procedure = model.Procedures.Single();
            var conversions = procedure.Runtime!.Conversions;
            var longPtr = new DeclaredTypeFact[] { new("LongPtr", false, true) };

            var assigned = conversions.Single(conversion => conversion is { Site: ConversionSite.Assignment, Destination: "Double" });
            Assert.AreEqual(("LongPtr", (bool?)true), (assigned.Source, assigned.SourceIsLongPtr), $"d = {value}");
            CollectionAssert.AreEqual(longPtr, procedure.DeferredMembers!.Value.Single().Uses.Single().ArgumentDeclaredTypes!.Value.ToArray(), $"o.Report {value}");
            CollectionAssert.AreEqual(longPtr, procedure.DeferredSymbols!.Value.Single().CandidateTypes!.Value.ToArray(), $"undeclared = {value}");
            var read = procedure.VariantReads!.Value.Single().Subtypes;
            Assert.AreEqual(("LongPtr", (bool?)true), (read.OnlySubtype, read.HasLongPtr), $"v = {value}");
            var clause = conversions.Single(conversion => conversion is { Site: ConversionSite.CaseTest, Source: "Double" });
            Assert.AreEqual(("LongPtr", (bool?)true), (clause.Destination, clause.DestinationIsLongPtr), $"Select Case {value}");
        }
    }

    // the value of the parentheses is a LongPtr, and what it is converted to is the selector's type.
    [TestMethod]
    [DataRow(true, DisplayName = "64-bit")]
    [DataRow(false, DisplayName = "32-bit")]
    public async Task ALongPtrInParentheses_IsConvertedToTheTypeItIsGivenTo(bool is64Bit)
    {
        var model = await ModelAsync(ModuleWorkspace.StandardModule("Program",
            "Public Sub Main()",
            $"    Dim p As LongPtr, own As {OwnTypeOf(is64Bit)}",
            "    Select Case own",
            "    Case (p)",
            "    End Select",
            "End Sub"), is64Bit);
        var clause = model.Procedures.Single().Runtime!.Conversions.Single(conversion => conversion.Site is ConversionSite.CaseTest);

        Assert.AreEqual(("LongPtr", OwnTypeOf(is64Bit)), (clause.Source, clause.Destination));
    }

    [TestMethod]
    [DataRow(true, true, DisplayName = "64-bit, the LongPtr first")]
    [DataRow(true, false, DisplayName = "64-bit, the LongPtr last")]
    [DataRow(false, true, DisplayName = "32-bit, the LongPtr first")]
    [DataRow(false, false, DisplayName = "32-bit, the LongPtr last")]
    public async Task AVariantThatIsASelector_IsReadAsLongPtr(bool is64Bit, bool longPtrFirst)
    {
        foreach (var selector in new[] { "v", "(v)", "((v))" })
        {
            foreach (var clause in new[] { "d", "Is > d", "d To d" })
            {
                var (compared, _) = await ReadingBothNamesAsync(is64Bit, longPtrFirst, $"    Select Case {selector}", $"    Case {clause}", "    End Select");

                Assert.IsNotEmpty(compared, $"{selector}, {clause}: the selector is converted to be compared");
                Assert.IsTrue(compared.All(conversion => conversion is { Site: ConversionSite.CaseTest, Source: "LongPtr", SourceIsLongPtr: true }),
                    $"{selector}, {clause}");
            }
        }
    }

    [TestMethod]
    [DataRow(true, DisplayName = "64-bit")]
    [DataRow(false, DisplayName = "32-bit")]
    public async Task AVariantGivenNoLongPtr_IsNotReadAsOne(bool is64Bit)
    {
        var own = OwnTypeOf(is64Bit);
        var model = await ModelAsync(ModuleWorkspace.StandardModule("Program",
            "Public Sub Main()",
            $"    Dim p As LongPtr, own As {own}, v As Variant, d As Double",
            "    p = 1",
            "    v = own",
            "    d = v",
            "End Sub"), is64Bit);

        var read = model.Procedures.Single().Runtime!.Conversions
            .Single(conversion => conversion is { Site: ConversionSite.Assignment, Destination: "Double" });
        Assert.AreEqual((own, (bool?)false), (read.Source, read.SourceIsLongPtr));
    }

    [TestMethod]
    [DataRow(true, DisplayName = "64-bit")]
    [DataRow(false, DisplayName = "32-bit")]
    public async Task ALateBoundCall_SaysWhatEachArgumentIsDeclaredAs(bool is64Bit)
    {
        var own = OwnTypeOf(is64Bit);
        var model = await ModelAsync(ModuleWorkspace.StandardModule("Program",
            "Public Sub Main()",
            $"    Dim o As Object, p As LongPtr, many() As LongPtr, own As {own}, v As Variant, d As Double",
            "    o.Report p, many, own, v",
            "    d = o.Total(p)",
            "    d = o.Count()",
            "End Sub"), is64Bit);
        DeclaredTypeFact[] ArgumentsOf(string member) => [.. model.Procedures.Single().DeferredMembers!.Value
            .Single(fact => fact.Member == member).Uses.Single().ArgumentDeclaredTypes!.Value];

        CollectionAssert.AreEqual(
            new DeclaredTypeFact[] { new("LongPtr", false, true), new("LongPtr", true, true), new(own, false, false), new("Variant", false, false) },
            ArgumentsOf("Report"));
        CollectionAssert.AreEqual(new DeclaredTypeFact[] { new("LongPtr", false, true) }, ArgumentsOf("Total"));
        Assert.IsEmpty(ArgumentsOf("Count"));
    }

    [TestMethod]
    [DataRow(true, DisplayName = "64-bit")]
    [DataRow(false, DisplayName = "32-bit")]
    public async Task TheCandidatesOfWhatNothingDeclares_AreToldByTheirElements_AndLongPtr(bool is64Bit)
    {
        var own = OwnTypeOf(is64Bit);
        var model = await ModelAsync(ModuleWorkspace.StandardModule("Program",
            "Public Sub Main()",
            $"    Dim o As Object, p As LongPtr, many() As LongPtr, own As {own}, others() As {own}, s As String",
            "    undeclared = s",
            "    undeclared = others",
            "    undeclared = many",
            "    undeclared = own",
            "    undeclared = p",
            "    o.Handle = own",
            "    o.Handle = p",
            "End Sub"), is64Bit);
        var procedure = model.Procedures.Single();

        CollectionAssert.AreEqual(
            new DeclaredTypeFact[] { new("LongPtr", false, true), new("LongPtr", true, true), new("String", false, false) },
            procedure.DeferredSymbols!.Value.Single().CandidateTypes!.Value.ToArray());
        CollectionAssert.AreEqual(
            new DeclaredTypeFact[] { new("LongPtr", false, true) }, procedure.DeferredMembers!.Value.Single().CandidateTypes!.Value.ToArray());
    }

    // an Enum is not an intrinsic type: a name passed to a parameter of one is given no candidate.
    [TestMethod]
    [DataRow(true, DisplayName = "64-bit")]
    [DataRow(false, DisplayName = "32-bit")]
    public async Task ANamePassedToALongPtrParameter_IsGivenLongPtr_AndNoneByAnEnumParameter(bool is64Bit)
    {
        var model = await ModelAsync(ModuleWorkspace.StandardModule("Program",
            "Private Sub Take(ByVal given As LongPtr)",
            "End Sub",
            "Private Sub TakeEnum(ByVal given As Color)",
            "End Sub",
            "Public Sub Main()",
            "    Take pointer",
            "    TakeEnum choice",
            "End Sub"), is64Bit, modules: [("Other", ModuleWorkspace.StandardModule("Other", "Public Enum Color", "    Red", "End Enum"))]);
        DeferredSymbolFact SymbolNamed(string name)
            => model.Procedures.SelectMany(procedure => procedure.DeferredSymbols ?? []).Single(symbol => symbol.Name == name);

        CollectionAssert.AreEqual(new DeclaredTypeFact[] { new("LongPtr", false, true) }, SymbolNamed("pointer").CandidateTypes!.Value.ToArray());
        Assert.AreEqual("LongPtr", SymbolNamed("pointer").Resolved);
        Assert.IsEmpty(SymbolNamed("choice").Candidates);
    }

    // MS-VBAL §2.2: a parameter's LongPtr is the one of the environment the code is read for, and one candidate with the type it is an alias of there.
    [TestMethod]
    [DataRow(true, DisplayName = "64-bit")]
    [DataRow(false, DisplayName = "32-bit")]
    public async Task ANameGivenTheTypeLongPtrIsAnAliasOf_AndPassedToALongPtrParameter_IsALongPtr(bool is64Bit)
    {
        var model = await ModelAsync(ModuleWorkspace.StandardModule("Program",
            "Private Sub Take(ByVal given As LongPtr)",
            "End Sub",
            "Public Sub Main()",
            $"    Dim own As {OwnTypeOf(is64Bit)}",
            "    pointer = own",
            "    Take pointer",
            "End Sub"), is64Bit);
        var pointer = model.Procedures.SelectMany(procedure => procedure.DeferredSymbols ?? []).Single();

        CollectionAssert.AreEqual(new DeclaredTypeFact[] { new("LongPtr", false, true) }, pointer.CandidateTypes!.Value.ToArray());
        Assert.AreEqual("LongPtr", pointer.Resolved);
    }
}
