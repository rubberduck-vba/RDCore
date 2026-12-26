using RDCore.Diagnostics;
using RDCore.Diagnostics.Analyzers;
using RDCore.Diagnostics.Model;
using RDCore.Parsing;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Semantics;
using RDCore.SDK.Semantics.Flags;
using RDCore.Tests.Cli;

namespace RDCore.Tests.Diagnostics;

/// <summary>
/// What is stated and reported of an object whose class has a default property with a <c>Property Let</c> and no <c>Property Get</c>
/// (<strong>MS-VBAL §5.4.3.8</strong>): a <c>Let</c> to it assigns the property, and a value read of it is not one.
/// </summary>
[TestClass]
public sealed class LetOnlyDefaultPropertyDiagnosticsTests
{
    private static readonly (string, string)[] Classes =
    [
        ("LetOnly", ModuleWorkspace.ClassModule("LetOnly",
            "Public Property Let V(ByVal x As Variant)", "Attribute V.VB_UserMemId = 0", "End Property")),
        ("Bare", ModuleWorkspace.ClassModule("Bare", "Public Tag As Long")),
        ("TakesBareAt", ModuleWorkspace.ClassModule("TakesBareAt",
            "Public Property Let V(ByVal i As Long, ByVal x As Bare)", "Attribute V.VB_UserMemId = 0", "End Property")),
        ("Leaf", ModuleWorkspace.ClassModule("Leaf",
            "Public Property Get Value() As Long", "Attribute Value.VB_UserMemId = 0", "End Property",
            "Public Property Let Value(ByVal n As Long)", "End Property")),
    ];

    private static async Task<ModuleAnalysisContext> AnalyzedAsync(string statement)
    {
        var program = "Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\nOn Error Resume Next\r\n"
            + "Dim h As New LetOnly, n As LetOnly, b As New Bare, t As New TakesBareAt, f As New Leaf, x As Variant\r\n" + $"{statement}\r\nEnd Sub\r\n";
        var payload = await ModuleWorkspace.SemanticsAsync(Classes, program);
        var model = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == "Program");
        var uri = new Uri(Path.Combine(ModuleWorkspace.Root, "Program.bas"));
        return new ModuleAnalysisContext(uri, new ModuleParser().Parse(uri, program), model);
    }

    [TestMethod]
    [DataRow("h = 5", 0, DisplayName = "a value, to the object")]
    [DataRow("t(1) = b", 0, DisplayName = "an object of a class with no default member, to the object given an argument")]
    [DataRow("b = 5", 1, DisplayName = "control: a class with no default member")]
    public async Task ALetThatCallsALetOnlyDefaultProperty_IsNotReportedAsRDC11050(string statement, int expected)
        => Assert.HasCount(expected, new LetToAnObjectWithNoDefaultMemberAnalyzer().Analyze(await AnalyzedAsync(statement)).ToArray());

    [TestMethod]
    [DataRow("n = 5", DisplayName = "the variable is Nothing: only what the code declares is known")]
    [DataRow("h = 5", DisplayName = "the variable holds an object, whose property the Let calls")]
    public async Task ALetToTheObject_IsReportedAsAnImplicitAccessOfItsDefaultProperty(string statement)
    {
        var finding = Assert.ContainsSingle(new ImplicitDefaultMemberAccessAnalyzer().Analyze(await AnalyzedAsync(statement)));

        StringAssert.Contains(finding.Message, "'V'");
    }

    // nothing gives a value: RDC11015 says so, and RDC00119, which says that the default member gives it, does not.
    [TestMethod]
    public async Task TheObjectReadAsAValue_IsReportedAsAnObjectWithNoValue_AndNotAsAnImplicitRead()
    {
        var context = await AnalyzedAsync("x = h");

        Assert.IsEmpty(new ImplicitDefaultMemberAccessAnalyzer().Analyze(context).ToArray());
        var finding = Assert.ContainsSingle(new ValueOfObjectWithNoDefaultMemberAnalyzer().Analyze(context));
        Assert.AreEqual(RDCoreDiagnosticId.ValueOfObjectWithNoDefaultMember, finding.Id);
        StringAssert.Contains(finding.Message, "Property Get");
    }

    // the fix that names both default members would read the one that has no Property Get.
    [TestMethod]
    [DataRow("f = h", false, DisplayName = "the value's default property has no Property Get")]
    [DataRow("n = f", true, DisplayName = "the target's has none")]
    public async Task AnObjectLetToAnObject_IsOfferedBothNames_OnlyWhereTheValueCanBeRead(string statement, bool offered)
    {
        var finding = Assert.ContainsSingle(new SuspiciousLetAssignmentAnalyzer().Analyze(await AnalyzedAsync(statement)));

        Assert.AreEqual(offered, (finding.Fixes?.Edits ?? []).Any(fix => fix.Title == RDCoreDiagnosticsResources.SuspiciousLetAssignment_Fix));
    }

    [TestMethod]
    public async Task TheFactOfTheObject_HasTheDefaultPropertyThatIsAssigned()
    {
        var context = await AnalyzedAsync("h = 5");

        var member = context.Semantics!.Procedures.SelectMany(procedure => procedure.Expressions)
            .Where(fact => fact.DeclaredType == "LetOnly").Select(fact => fact.DefaultMember).First(found => found is not null);
        Assert.AreEqual(new DefaultMemberFact("V", ExpressionClassification.Property, PropertyAccessors.Let, 0), member);
    }

    [TestMethod]
    public async Task TheFactOfTheObjectGivenAnArgument_IsBoundToThePropertyLet()
    {
        var context = await AnalyzedAsync("t(1) = b");

        var call = context.Semantics!.Procedures.SelectMany(procedure => procedure.Expressions)
            .Single(fact => fact.Flags.HasFlag(ValueExpressionSemanticFlags.ProcedureCall));
        Assert.AreEqual(PropertyAccessors.Let, call.Accessors);
        Assert.AreEqual("V", SymbolUri.NameOf(call.Binding!));
    }
}
