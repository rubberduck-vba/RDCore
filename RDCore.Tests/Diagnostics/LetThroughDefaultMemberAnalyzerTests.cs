using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics;
using RDCore.Diagnostics.Analyzers;
using RDCore.Parsing;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.Tests.Cli;

namespace RDCore.Tests.Diagnostics;

/// <summary>
/// <c>RDC11045</c> and <c>RDC11046</c>: a <c>Let</c> that MS-VBAL and MS-VBA treat differently (<strong>MS-VBAL §5.4.3.8</strong>), reported as a warning
/// at the expression that names the target.
/// </summary>
[TestClass]
public sealed class LetThroughDefaultMemberAnalyzerTests
{
    private static readonly (string, string)[] Classes =
    [
        ("Leaf", ModuleWorkspace.ClassModule("Leaf",
            "Private mV As Long",
            "Public Property Get Value() As Long", "Attribute Value.VB_UserMemId = 0", "Value = mV", "End Property",
            "Public Property Let Value(ByVal n As Long)", "mV = n", "End Property")),
        ("ReadOnly", ModuleWorkspace.ClassModule("ReadOnly",
            "Public Property Get Value() As Long", "Attribute Value.VB_UserMemId = 0", "Value = 7", "End Property")),
        ("MakesLeaf", ModuleWorkspace.ClassModule("MakesLeaf",
            "Public Function Make() As Leaf", "Attribute Make.VB_UserMemId = 0", "Set Make = New Leaf", "End Function")),
        ("ToLeaf", ModuleWorkspace.ClassModule("ToLeaf",
            "Public Property Get Child() As Leaf", "Attribute Child.VB_UserMemId = 0", "Set Child = New Leaf", "End Property",
            "Public Sub Poke()", "Me = 5", "End Sub")),
        ("Holder", ModuleWorkspace.ClassModule("Holder",
            "Private mV As Variant",
            "Public Property Get Held() As Variant", "Held = mV", "End Property",
            "Public Property Get Kept() As Variant", "Kept = mV", "End Property",
            "Public Property Let Kept(ByVal v As Variant)", "mV = v", "End Property",
            "Public Function Made() As Variant", "End Function",
            "Public Sub Reset()", "Held = 0", "End Sub")),
        ("Bare", ModuleWorkspace.ClassModule("Bare", "Public Tag As Long")),
        ("Shelf", ModuleWorkspace.ClassModule("Shelf",
            "Private mBare As New Bare",
            "Public Property Get Item() As Bare", "Set Item = mBare", "End Property",
            "Public Function Make() As Bare", "Set Make = mBare", "End Function",
            "Public Property Get Stored() As Bare", "Set Stored = mBare", "End Property",
            "Public Property Let Stored(ByVal n As Long)", "mBare.Tag = n", "End Property",
            "Public Property Get Reader() As ReadOnly", "Set Reader = New ReadOnly", "End Property")),
    ];

    private static async Task<AnalyzerFinding[]> FindingsAsync(IModuleAnalyzer analyzer, string declaration, string statement)
    {
        var program = $"Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\nOn Error Resume Next\r\n{declaration}\r\n{statement}\r\nEnd Sub\r\n";
        var payload = await ModuleWorkspace.SemanticsAsync(Classes, program);
        var model = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == "Program");
        var uri = new Uri(Path.Combine(ModuleWorkspace.Root, "Program.bas"));
        return [.. analyzer.Analyze(new ModuleAnalysisContext(uri, new ModuleParser().Parse(uri, program), model))];
    }

    // the findings of the analyzer in a class module of Classes, each with the line it is on.
    private static async Task<(AnalyzerFinding Finding, string Line)[]> ClassFindingsAsync(IModuleAnalyzer analyzer, string className)
    {
        var payload = await ModuleWorkspace.SemanticsAsync(Classes, "Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\nEnd Sub\r\n");
        var model = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == className);
        var source = Classes.Single(module => module.Item1 == className).Item2;
        var uri = new Uri(Path.Combine(ModuleWorkspace.Root, $"{className}.cls"));
        var lines = source.Split("\r\n");
        return [.. analyzer.Analyze(new ModuleAnalysisContext(uri, new ModuleParser().Parse(uri, source), model))
            .Select(finding => (finding, lines[finding.Range.Start.Line]))];
    }

    [TestMethod]
    [DataRow("Dim r As New ReadOnly", "r = 5", "r", DisplayName = "a Property Get default member")]
    [DataRow("Dim t As New ToLeaf", "t = 5", "t", DisplayName = "a Property Get default member that returns an object")]
    [DataRow("Dim m As New MakesLeaf", "m = 5", "m", DisplayName = "a function default member")]
    [DataRow("Dim s As New Shelf", "s.Reader = 5", "Reader", DisplayName = "a Property Get with no Property Let that returns such a class")]
    public async Task ALetToADefaultMemberWithNoPropertyLet_IsAWarningNamingTheTarget(string declaration, string statement, string name)
    {
        var code = RDCoreDiagnosticId.LetToADefaultMemberWithNoPropertyLet.ToCode();
        var findings = await FindingsAsync(new LetToADefaultMemberWithNoPropertyLetAnalyzer(), declaration, statement);
        var finding = Assert.ContainsSingle(findings.Where(finding => finding.Code == code));

        // the statement is line 4, counted from 0, of the program FindingsAsync builds, and the finding covers its target, the expression left of " = "
        var target = statement[..statement.IndexOf(" = ", StringComparison.Ordinal)];
        Assert.AreEqual((4, 0, 4, target.Length),
            (finding.Range.Start.Line, finding.Range.Start.Character, finding.Range.End.Line, finding.Range.End.Character), $"at '{target}'");
        Assert.AreEqual(DiagnosticSeverity.Warning, finding.Severity);
        StringAssert.Contains(finding.Message, $"'{name}'");
    }

    // Poke assigns its own object, whose default member, Child, has no Property Let.
    [TestMethod]
    public async Task ALetToMe_IsAWarningAtMe()
    {
        var finding = Assert.ContainsSingle(await ClassFindingsAsync(new LetToADefaultMemberWithNoPropertyLetAnalyzer(), "ToLeaf"));

        Assert.AreEqual("Me = 5", finding.Line);
        Assert.AreEqual((0, 2), (finding.Finding.Range.Start.Character, finding.Finding.Range.End.Character));
        Assert.AreEqual(RDCoreDiagnosticId.LetToADefaultMemberWithNoPropertyLet.ToCode(), finding.Finding.Code);
    }

    [TestMethod]
    [DataRow("Dim t As New ToLeaf", "t.Child = 5", DisplayName = "a Property Get that returns a class whose default member has a Property Let")]
    [DataRow("Dim l As New Leaf", "l = 5", DisplayName = "a default member with a Property Let")]
    [DataRow("Dim r As New ReadOnly", "Debug.Print r", DisplayName = "a read")]
    [DataRow("Dim o As Object", "Set o = New ReadOnly: o = 5", DisplayName = "an Object")]
    [DataRow("Dim r As New ReadOnly", "r() = 5", DisplayName = "an empty argument list")]
    [DataRow("Dim r(1) As ReadOnly", "r(0) = 5", DisplayName = "an element of an array")]
    public async Task ALetThatMSVBACompiles_IsNotReportedAsRDC11045(string declaration, string statement)
        => Assert.IsEmpty(await FindingsAsync(new LetToADefaultMemberWithNoPropertyLetAnalyzer(), declaration, statement));

    [TestMethod]
    [DataRow("h.Held = 5", "Held", "451", DisplayName = "a Property Get with no Property Let")]
    [DataRow("h.Made = 5", "Made", "450", DisplayName = "a function")]
    public async Task ALetToAVariantGetOrFunction_IsAWarningNamingTheMember(string statement, string name, string error)
    {
        var finding = Assert.ContainsSingle(await FindingsAsync(new LetThroughAVariantGetOrFunctionAnalyzer(), "Dim h As New Holder", statement));

        Assert.AreEqual(RDCoreDiagnosticId.LetThroughAVariantGetOrFunction.ToCode(), finding.Code);
        Assert.AreEqual(DiagnosticSeverity.Warning, finding.Severity);
        StringAssert.Contains(finding.Message, $"'{name}'");
        StringAssert.Contains(finding.Message, error);
    }

    [TestMethod]
    [DataRow("h.Kept = 5", DisplayName = "a Property Get with a Property Let")]
    [DataRow("Debug.Print h.Held", DisplayName = "a read")]
    public async Task ALetThatNamesAPropertyLet_IsNotReportedAsRDC11046(string statement)
        => Assert.IsEmpty(await FindingsAsync(new LetThroughAVariantGetOrFunctionAnalyzer(), "Dim h As New Holder", statement));

    // Held assigns its own result (Held = mV), which MS-VBAL §5.4.3.8 allows; Reset, another member of the class, assigns Held (Held = 0).
    [TestMethod]
    public async Task TheResultOfAVariantGet_AssignedInItsOwnBody_IsNotReportedAsRDC11046()
    {
        var finding = Assert.ContainsSingle(await ClassFindingsAsync(new LetThroughAVariantGetOrFunctionAnalyzer(), "Holder"));

        Assert.AreEqual("Held = 0", finding.Line);
    }

    // MS-VBA (observed in Excel): each compiles, and raises 438 when it runs (91 for Nothing), as MS-VBAL §5.4.3.8 does.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("Dim b As New Bare", "b = 5", "b", DisplayName = "a variable")]
    [DataRow("Dim b As New Bare", "Let b = 5", "b", DisplayName = "an explicit Let")]
    [DataRow("Dim b As Bare", "b = 5", "b", DisplayName = "a variable that holds Nothing")]
    [DataRow("Dim s As New Shelf", "s.Item = 5", "Item", DisplayName = "a Property Get with no Property Let")]
    [DataRow("Dim s As New Shelf", "s.Item() = 5", "Item", DisplayName = "a Property Get given an empty argument list")]
    [DataRow("Dim s As New Shelf", "s.Make = 5", "Make", DisplayName = "a function")]
    [DataRow("Dim a(1) As Bare", "a(0) = 5", "a", DisplayName = "an element of an array")]
    public async Task ALetToAnObjectWithNoDefaultMember_IsAWarningNamingTheTargetAndItsClass(string declaration, string statement, string name)
    {
        var finding = Assert.ContainsSingle(await FindingsAsync(new LetToAnObjectWithNoDefaultMemberAnalyzer(), declaration, statement));

        Assert.AreEqual(RDCoreDiagnosticId.LetToAnObjectWithNoDefaultMember.ToCode(), finding.Code);
        Assert.AreEqual(DiagnosticSeverity.Warning, finding.Severity);
        StringAssert.Contains(finding.Message, $"'{name}' is of class 'Bare'");
    }

    [TestMethod]
    [DataRow("Dim s As New Shelf", "s.Stored = 5", DisplayName = "a property with a Property Let")]
    [DataRow("Dim l As New Leaf", "l = 5", DisplayName = "a class with a default member")]
    [DataRow("Dim b As New Bare", "b.Tag = 5", DisplayName = "a member named")]
    [DataRow("Dim b As New Bare", "Set b = New Bare", DisplayName = "a Set")]
    [DataRow("Dim o As Object", "Set o = New Bare: o = 5", DisplayName = "an Object, whose class is known only at run time")]
    [DataRow("Dim v As Variant", "Set v = New Bare: v = 5", DisplayName = "a Variant")]
    [DataRow("Dim n As Long", "Err = 5", DisplayName = "a library class with a default member")]
    public async Task ALetThatAssignsADefaultMemberOrNoObject_IsNotReportedAsRDC11050(string declaration, string statement)
        => Assert.IsEmpty(await FindingsAsync(new LetToAnObjectWithNoDefaultMemberAnalyzer(), declaration, statement));
}
