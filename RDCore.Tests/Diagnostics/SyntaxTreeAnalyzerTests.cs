using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics.Analyzers;
using RDCore.Parsing;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Extensibility.Diagnostics;
using Microsoft.Extensions.Options;
using RDCore.Diagnostics;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.Tests.Symbols;

namespace RDCore.Tests.Diagnostics;

/// <summary>
/// The analyzers that read how a module is written: each is given the source of a module, and says what is worth saying about it.
/// </summary>
[TestClass]
public sealed class SyntaxTreeAnalyzerTests
{
    private static AnalyzerFinding[] Run(IModuleAnalyzer analyzer, string source) => Run(analyzer, source, TestUri.TestModuleUri());

    private static AnalyzerFinding[] Run(IModuleAnalyzer analyzer, string source, Uri uri)
    {
        var parseResult = new ModuleParser().Parse(uri, source);
        Assert.IsEmpty(parseResult.SyntaxErrors, $"the source is valid: {string.Join("; ", parseResult.SyntaxErrors.Select(error => $"{error.Location.Range.Start}: {error.Description} {error.Verbose}"))}");
        return [.. analyzer.Analyze(new ModuleAnalysisContext(uri, parseResult, null)).OrderBy(finding => finding.Range.Start)];
    }

    private static int[] Lines(AnalyzerFinding[] findings) => [.. findings.Select(finding => finding.Range.Start.Line)];

    // the module with the directives of the #If branch that holds the line marked as the parsing service marks those of a dead one.
    private static AnalyzerFinding[] RunWithDeadBranch(IModuleAnalyzer analyzer, string source, string deadLine)
    {
        var uri = TestUri.TestModuleUri();
        var parse = new ModuleParser().Parse(uri, source);
        parse = parse.WithExcludedDirectives(TestDeadBranches.HoldingLine(parse, source, deadLine));
        return [.. analyzer.Analyze(new ModuleAnalysisContext(uri, parse, null))];
    }

    // declarations in the blocks of every kind of structured statement: the lines that say `MARK` are the ones an analyzer is expected to find.
    private const string Nested = """
        Public Sub Work(ByVal c As Boolean, ByVal n As Long, ByVal target As Object)
            If c Then
                Dim a As Integer 'MARK
            ElseIf Not c Then
                Dim b As Integer 'MARK
            Else
                Dim d As Integer 'MARK
            End If
            For n = 1 To 2
                Dim e As Integer 'MARK
            Next
            Do While c
                Dim f As Integer 'MARK
            Loop
            While c
                Dim g As Integer 'MARK
            Wend
            Select Case n
            Case 1
                Dim h As Integer 'MARK
            Case Else
                Dim j As Integer 'MARK
            End Select
            With target
                Dim k As Integer 'MARK
            End With
        End Sub
        """;

    private static int[] Marked(string source)
        => [.. source.Split('\n').Select((line, index) => (line, index)).Where(entry => entry.line.Contains("'MARK", StringComparison.Ordinal)).Select(entry => entry.index)];

    [TestMethod]
    public void ADeclarationInTheBlockOfAStructuredStatement_IsAnalyzedLikeAnyOther()
        => CollectionAssert.AreEqual(Marked(Nested), Lines(Run(new IntegerDataTypeAnalyzer(), Nested)));

    [TestMethod]
    public void AVariableWithoutATypeInABlock_IsAVariantToo()
        => CollectionAssert.AreEqual(
            Marked(Nested), Lines(Run(new ImplicitVariantDeclarationAnalyzer(), Nested.Replace(" As Integer", string.Empty))));

    [TestMethod]
    public void SeveralDeclarationsOfOneStatementInABlock_AreOneFinding_AndTheStatementsOfTwoBlocksAreNotOne()
    {
        var source = Nested.Replace(" As Integer", ", other As Long");

        CollectionAssert.AreEqual(Marked(Nested), Lines(Run(new MultipleDeclarationsAnalyzer(), source)));
    }

    [TestMethod]
    public void AModuleThatDidNotParse_HasNothingToSayAboutHowItIsWritten()
    {
        var uri = TestUri.TestModuleUri();
        var failed = SDK.Model.AST.ModuleParseResult.Failed(new SourceLocation(uri, default), "no");

        Assert.IsEmpty(new IntegerDataTypeAnalyzer().Analyze(new ModuleAnalysisContext(uri, failed, null)));
    }

    #region RDC00102 Option Base

    [TestMethod]
    public void OptionBase1_IsAHint_AtTheDirective()
    {
        var finding = Run(new OptionBaseAnalyzer(), "Option Explicit\nOption Base 1\n").Single();

        Assert.AreEqual(RDCoreDiagnosticId.ImplicitNonDefaultArrayBase, finding.Id);
        Assert.AreEqual(DiagnosticSeverity.Hint, finding.Severity);
        Assert.AreEqual(1, finding.Range.Start.Line);
    }

    [TestMethod]
    [DataRow("Option Base 0\n")]
    [DataRow("Option Explicit\n")]
    public void TheDefaultBase_AndNoBase_AreNotReported(string source)
        => Assert.IsEmpty(Run(new OptionBaseAnalyzer(), source));

    // MS-VBAL §3.4: a directive of a branch that is not live is not part of the module.
    [TestMethod]
    public void AnOptionBaseOfADeadBranch_IsNotReported_AndTheLiveOneIs()
    {
        var findings = RunWithDeadBranch(new OptionBaseAnalyzer(), "#If A Then\r\nOption Base 1\r\n#Else\r\nOption Base 1\r\n#End If\r\n", "Option Base 1");

        CollectionAssert.AreEqual(new[] { 3 }, Lines(findings));
    }

    #endregion

    #region RDC00103 Def<Type>

    [TestMethod]
    public void EveryDefTypeDirective_IsAHint_AndNamesTheDirectiveAsWritten()
    {
        var findings = Run(new TypeDefDirectiveAnalyzer(), "DefInt A-C\nDefStr S\nPublic Sub Work()\nEnd Sub\n");

        CollectionAssert.AreEqual(new[] { 0, 1 }, Lines(findings));
        Assert.IsTrue(findings.All(finding => finding is { Id: RDCoreDiagnosticId.ImplicitTypeDeclarationsEnabled, Severity: DiagnosticSeverity.Hint }));
        StringAssert.Contains(findings[0].Message, "DefInt");
        StringAssert.Contains(findings[1].Message, "DefStr");
    }

    // MS-VBAL §3.4: a directive of a branch that is not live is not part of the module.
    [TestMethod]
    public void ADefTypeOfADeadBranch_IsNotReported_AndTheLiveOneIs()
    {
        var findings = RunWithDeadBranch(new TypeDefDirectiveAnalyzer(), "#If A Then\r\nDefInt A-C\r\n#End If\r\nDefStr S\r\n", "DefInt");

        CollectionAssert.AreEqual(new[] { 3 }, Lines(findings));
    }

    #endregion

    #region RDC00104 implicit ByRef

    [TestMethod]
    public void AParameterThatStatesNoMechanism_IsPassedByReference_AndSuggestsSayingSo()
    {
        var findings = Run(new ImplicitByRefModifierAnalyzer(Options.Create(new DiagnosticsOptions())), """
            Public Sub Work(a, ByVal b As Long, ByRef c As Long, Optional d, e As Integer, ParamArray rest())
            End Sub
            """);

        CollectionAssert.AreEqual(new[] { "a", "d", "e" }, findings.Select(finding => finding.Message.Split('\'')[1]).ToArray());
        Assert.IsTrue(findings.All(finding => finding is { Id: RDCoreDiagnosticId.ImplicitByRefModifier, Severity: DiagnosticSeverity.Information }));
    }

    [TestMethod]
    public void TheValueParameterOfAPropertyLetOrSet_IsPassedByValue_AndIsNotReported()
        => Assert.IsEmpty(Run(new ImplicitByRefModifierAnalyzer(Options.Create(new DiagnosticsOptions())), "Property Let Item(ByVal i As Long, v As Long)\nEnd Property\nProperty Set Obj(v As Object)\nEnd Property\n")
            .Where(finding => !finding.Message.Contains("'i'")));

    [TestMethod]
    public void TheParametersOfAnEventAndOfADeclare_AreReportedLikeAnyOther()
    {
        var findings = Run(new ImplicitByRefModifierAnalyzer(Options.Create(new DiagnosticsOptions())), "Event Fired(a)\nDeclare Function Beep Lib \"kernel32\" (dwMs As Long) As Long\n");

        CollectionAssert.AreEqual(new[] { 0, 1 }, Lines(findings));
    }

    #endregion

    #region RDC00105 implicit Public

    [TestMethod]
    public void AMemberThatStatesNoAccess_IsPublic_AndIsReportedAtItsName()
    {
        var findings = Run(new ImplicitPublicMemberAnalyzer(), """
            Dim field As Long
            Enum Colors
                Red
            End Enum
            Type Pt
                X As Long
            End Type
            Event Fired()
            Declare Function Beep Lib "kernel32" () As Long
            Sub A()
            End Sub
            Private Sub B()
            End Sub
            Public Function C() As Long
            End Function
            Function D() As Long
            End Function
            Property Get E() As Long
            End Property
            """);

        CollectionAssert.AreEqual(new[] { "Colors", "Pt", "Fired", "Beep", "A", "D", "E" }, findings.Select(finding => finding.Message.Split('\'')[1]).ToArray());
        Assert.IsTrue(findings.All(finding => finding is { Id: RDCoreDiagnosticId.ImplicitPublicMember, Severity: DiagnosticSeverity.Information }));
        Assert.AreEqual(new SourceRange(new SourcePosition(9, 4), new SourcePosition(9, 5)), findings[4].Range, "the name and not the whole procedure");
    }

    #endregion

    #region RDC00106 implicit Variant declaration

    [TestMethod]
    public void AVariableOrParameterWithoutAType_IsAVariant_AndSuggestsSayingSo()
    {
        var findings = Run(new ImplicitVariantDeclarationAnalyzer(), """
            Private field
            Public Sub Work(x, y As Long, z%, Optional w = 1)
                Dim local1, local2 As Long
                Dim typed As Long, hinted$
                Static counter
                Dim items(1 To 3)
            End Sub
            """);

        CollectionAssert.AreEqual(
            new[] { "field", "x", "w", "local1", "counter", "items" },
            findings.Select(finding => finding.Message.Split('\'')[1]).ToArray());
        Assert.IsTrue(findings.All(finding => finding is { Id: RDCoreDiagnosticId.ImplicitVariantDeclaration, Severity: DiagnosticSeverity.Information }));
    }

    [TestMethod]
    public void ANameADefTypeCovers_IsNotAVariant()
    {
        var findings = Run(new ImplicitVariantDeclarationAnalyzer(), """
            DefInt A-C
            DefVar V
            Public Sub Work(a, other, vv)
                Dim b, c1, d
            End Sub
            """);

        CollectionAssert.AreEqual(new[] { "other", "vv", "d" }, findings.Select(finding => finding.Message.Split('\'')[1]).ToArray(),
            "a, b, c1 are Integers; other and d are Variants; vv is a Variant by DefVar");
    }

    [TestMethod]
    public void AConstant_TakesItsTypeFromItsValue_AndIsNotReported()
        => Assert.IsEmpty(Run(new ImplicitVariantDeclarationAnalyzer(), "Const K = 1\nPublic Sub Work()\n    Const L = 2\nEnd Sub\n"));

    #endregion

    #region RDC00107 implicit Variant return type

    [TestMethod]
    public void AFunctionWithoutAReturnType_ReturnsAVariant()
    {
        var findings = Run(new ImplicitVariantReturnTypeAnalyzer(), """
            Declare Function Beep Lib "kernel32" ()
            Function A()
            End Function
            Function B() As Long
            End Function
            Function C$()
            End Function
            Property Get D()
            End Property
            Sub E()
            End Sub
            """);

        CollectionAssert.AreEqual(new[] { "Beep", "A", "D" }, findings.Select(finding => finding.Message.Split('\'')[1]).ToArray());
        Assert.IsTrue(findings.All(finding => finding is { Id: RDCoreDiagnosticId.ImplicitVariantReturnType, Severity: DiagnosticSeverity.Information }));
    }

    [TestMethod]
    public void AFunctionADefTypeCovers_DoesNotReturnAVariant()
        => Assert.IsEmpty(Run(new ImplicitVariantReturnTypeAnalyzer(), "DefLng F\nFunction Foo()\nEnd Function\n"));

    #endregion

    #region RDC00201 Integer

    [TestMethod]
    public void AsInteger_IsSuggestedToBeALong_InEveryDeclarationButADeclare()
    {
        var findings = Run(new IntegerDataTypeAnalyzer(), """
            Private a As Integer
            Private b As VBA.Integer
            Private c As Long
            Private d As Excel.Integer
            Private e() As Integer
            Type Pt
                X As Integer
            End Type
            Declare Function Beep Lib "kernel32" (ByVal n As Integer) As Integer
            Public Function Calc(ByVal n As integer) As Integer
                Dim local As Integer
            End Function
            """);

        CollectionAssert.AreEqual(new[] { 0, 1, 4, 6, 9, 9, 10 }, Lines(findings));
        Assert.IsTrue(findings.All(finding => finding is { Id: RDCoreDiagnosticId.IntegerDataTypeDeclaration, Severity: DiagnosticSeverity.Information }));
    }

    [TestMethod]
    [DataRow("%", true)]
    [DataRow("&", false)]
    [DataRow("^", false)]
    [DataRow("!", false)]
    [DataRow("#", false)]
    [DataRow("@", false)]
    [DataRow("$", false)]
    public void ATypeCharacter_DeclaresAnInteger_OnlyWhenItIsThePercentSign(string hint, bool isInteger)
    {
        var findings = Run(new IntegerDataTypeAnalyzer(), $"""
            Private Declare Function Beep{hint} Lib "kernel32" (ByVal n{hint})
            Private n{hint}
            Private Const c{hint} = 1
            Public Function Calc{hint}(ByVal p{hint})
                Dim local{hint}
            End Function
            """);

        CollectionAssert.AreEqual(isInteger ? new[] { 1, 2, 3, 3, 4 } : Array.Empty<int>(), Lines(findings));
    }

    [TestMethod]
    public void TheFindingOfATypeCharacter_IsTheNameItIsWrittenWith()
    {
        var finding = Run(new IntegerDataTypeAnalyzer(), "Private count%\n").Single();

        Assert.AreEqual(new SourceRange(0, 8, 0, 14), finding.Range);
    }

    #endregion

    #region RDC00202 module-level Dim

    [TestMethod]
    public void ADimAtTheModuleLevel_IsOneFindingForTheStatement()
    {
        var findings = Run(new ModuleScopeDimAnalyzer(), """
            Dim a As Long, b
            Private c
            Public d
            Dim e
            Public Sub Work()
                Dim local
            End Sub
            """);

        CollectionAssert.AreEqual(new[] { 0, 3 }, Lines(findings));
        Assert.AreEqual(0, findings[0].Range.End.Line, "the statement and not only its first variable");
        Assert.IsGreaterThan(findings[0].Range.Start.Character + "Dim a As Long".Length, findings[0].Range.End.Character);
        Assert.IsTrue(findings.All(finding => finding is { Id: RDCoreDiagnosticId.ModuleScopeDimDeclaration, Severity: DiagnosticSeverity.Information }));
    }

    #endregion

    #region RDC11033 and RDC11034 names where MS-VBA and MS-VBAL 3.3.5.2 differ

    [TestMethod]
    public void AnEnumMemberNamedWithAReservedNameMSVBACompiles_IsAWarningAtTheName()
    {
        var findings = Run(new DeclarationNameDivergenceAnalyzer(), """
            Private Enum E
                Date
                DoEvents
                CDec
                Other
                [Date]
            End Enum
            """);

        CollectionAssert.AreEqual(new[] { 1, 2, 3 }, Lines(findings));
        Assert.IsTrue(findings.All(finding => finding is { Id: RDCoreDiagnosticId.ReservedNameAcceptedByMSVBA, Severity: DiagnosticSeverity.Warning }));
        Assert.AreEqual(new SourceRange(new SourcePosition(2, 4), new SourcePosition(2, 4 + "DoEvents".Length)), findings[1].Range, "the name");
        StringAssert.Contains(findings[0].Message, "Date");
    }

    [TestMethod]
    public void ANameMSVBARefusesThatTheSpecificationAllows_IsAWarningAtTheName()
    {
        var findings = Run(new DeclarationNameDivergenceAnalyzer(), """
            Private Type T
                Me As Long
                Long As Long
                Len As Long
            End Type
            Private Enum E
                Name
            End Enum
            Public Sub Work(ByVal Long As Long)
                Dim [Long] As Long
                Dim Name As String
            End Sub
            Public Sub Other()
                Dim Long As Long
            End Sub
            """);

        CollectionAssert.AreEqual(new[] { 1, 6, 8, 13 }, Lines(findings));
        Assert.IsTrue(findings.All(finding => finding is { Id: RDCoreDiagnosticId.NameRefusedByMSVBA, Severity: DiagnosticSeverity.Warning }));
        Assert.AreEqual(new SourceRange(new SourcePosition(13, 8), new SourcePosition(13, 8 + "Long".Length)), findings[3].Range, "the name");
    }

    // MS-VBA refuses each of these as the name of anything but a member of a user-defined type (observed in Excel), as it does Long.
    [TestMethod]
    [DataRow("Boolean")]
    [DataRow("Byte")]
    [DataRow("Currency")]
    [DataRow("Double")]
    [DataRow("Integer")]
    [DataRow("LongLong")]
    [DataRow("LongPtr")]
    [DataRow("Single")]
    [DataRow("Variant")]
    [DataRow("Local")]
    [DataRow("integer", DisplayName = "integer, written in lower case")]
    public void ANameMSVBARefusesButAsATypeMember_IsAWarningAtTheName_ButAsATypeMember(string name)
    {
        var findings = Run(new DeclarationNameDivergenceAnalyzer(), $"""
            Private Type T
                {name} As Long
            End Type
            Private Enum E
                {name}
            End Enum
            Private {name} As Long
            Public Function {name}(ByVal {name} As Long) As Long
                Const {name} As Long = 1
                Dim [{name}] As Long
            End Function
            """);

        CollectionAssert.AreEqual(new[] { 4, 6, 7, 7, 8 }, Lines(findings));
        Assert.IsTrue(findings.All(finding => finding is { Id: RDCoreDiagnosticId.NameRefusedByMSVBA, Severity: DiagnosticSeverity.Warning }));
        Assert.AreEqual(new SourceRange(new SourcePosition(8, 10), new SourcePosition(8, 10 + name.Length)), findings[4].Range, "the name");
        StringAssert.Contains(findings[0].Message, name);
    }

    [TestMethod]
    [DataRow("Object", DisplayName = "Object, which is no reserved type identifier")]
    [DataRow("Foo")]
    public void ANameMSVBACompiles_IsNoWarning(string name)
    {
        var findings = Run(new DeclarationNameDivergenceAnalyzer(), $"""
            Private Enum E
                {name}
            End Enum
            Private {name} As Long
            Public Sub Work(ByVal {name} As Long)
            End Sub
            """);

        Assert.IsEmpty(findings);
    }

    // a module's own name (MS-VBAL §4.2), which MS-VBA refuses to rename a module to or import it with (observed in Excel): at its VB_Name, or at the
    // start of a module its file names. A reserved-identifier (Shared, Circle) is RDC11054, and no RDC11034.
    [TestMethod]
    [DataRow("Long")]
    [DataRow("Variant")]
    [DataRow("Local")]
    [DataRow("integer", DisplayName = "integer, written in lower case")]
    public void AModuleNamedWithANameMSVBARefuses_IsAWarningAtItsName(string name)
    {
        var findings = Run(new DeclarationNameDivergenceAnalyzer(), $"""
            Attribute VB_Name = "{name}"
            Public Sub Work()
            End Sub
            """);

        var finding = Assert.ContainsSingle(findings);
        Assert.AreEqual(RDCoreDiagnosticId.NameRefusedByMSVBA, finding.Id);
        Assert.AreEqual(DiagnosticSeverity.Warning, finding.Severity);
        Assert.AreEqual(0, finding.Range.Start.Line, "the VB_Name");
        StringAssert.Contains(finding.Message, $"'{name}'");
        StringAssert.Contains(finding.Message, "module");
    }

    [TestMethod]
    public void AModuleItsFileNamesWithANameMSVBARefuses_IsAWarningAtItsStart()
    {
        var findings = Run(new DeclarationNameDivergenceAnalyzer(), """
            Public Sub Work()
            End Sub
            """, new Uri(Path.Combine(Path.GetTempPath(), "rdcore-module-names", "Long.bas")));

        var finding = Assert.ContainsSingle(findings);
        Assert.AreEqual(RDCoreDiagnosticId.NameRefusedByMSVBA, finding.Id);
        Assert.AreEqual(new SourceRange(0, 0, 0, 0), finding.Range);
    }

    // MS-VBAL §4.2: a module's name SHOULD NOT be a reserved-identifier: a warning at its VB_Name, and the module loads.
    [TestMethod]
    [DataRow("Shared")]
    [DataRow("Circle", DisplayName = "Circle, a special-form")]
    [DataRow("dim", DisplayName = "dim, a statement-keyword in lower case")]
    public void AModuleNamedWithAReservedIdentifier_IsAWarningAtItsName(string name)
    {
        var findings = Run(new DeclarationNameDivergenceAnalyzer(), $"""
            Attribute VB_Name = "{name}"
            Public Sub Work()
            End Sub
            """);

        var finding = Assert.ContainsSingle(findings);
        Assert.AreEqual(RDCoreDiagnosticId.ModuleNamedWithAReservedIdentifier, finding.Id);
        Assert.AreEqual(DiagnosticSeverity.Warning, finding.Severity);
        Assert.AreEqual(0, finding.Range.Start.Line, "the VB_Name");
        StringAssert.Contains(finding.Message, $"'{name}'");
    }

    [TestMethod]
    public void AModuleItsFileNamesWithAReservedIdentifier_IsAWarningAtItsStart()
    {
        var findings = Run(new DeclarationNameDivergenceAnalyzer(), """
            Public Sub Work()
            End Sub
            """, new Uri(Path.Combine(Path.GetTempPath(), "rdcore-module-names", "Shared.bas")));

        var finding = Assert.ContainsSingle(findings);
        Assert.AreEqual(RDCoreDiagnosticId.ModuleNamedWithAReservedIdentifier, finding.Id);
        Assert.AreEqual(new SourceRange(0, 0, 0, 0), finding.Range);
    }

    [TestMethod]
    [DataRow("Name", DisplayName = "Name, which MS-VBA accepts")]
    [DataRow("Shapes")]
    public void AModuleNamedWithANameMSVBAAcceptsOrTheSpecificationReserves_IsNoWarning(string name)
    {
        var findings = Run(new DeclarationNameDivergenceAnalyzer(), $"""
            Attribute VB_Name = "{name}"
            Public Sub Work()
            End Sub
            """);

        Assert.IsEmpty(findings);
    }

    #endregion

    #region RDC00203 multi-line parameter

    [TestMethod]
    public void AParameterBrokenOverLines_IsReported_AndAListWithOneOnEachLineIsNot()
    {
        var findings = Run(new MultilineParameterAnalyzer(), """
            Public Sub Work(ByVal a _
                As Long, _
                b As Long, _
                c As Long)
            End Sub
            """);

        var finding = findings.Single();
        Assert.AreEqual(RDCoreDiagnosticId.MultilineParameterDeclaration, finding.Id);
        Assert.AreEqual(DiagnosticSeverity.Information, finding.Severity);
        StringAssert.Contains(finding.Message, "'a'");
    }

    #endregion

    #region RDC00204 multiple declarations

    [TestMethod]
    public void AStatementThatDeclaresSeveralNames_IsOneFinding_AndSeveralStatementsAreNot()
    {
        var findings = Run(new MultipleDeclarationsAnalyzer(), """
            Private x%, y As Integer
            Enum Colors
                Red
                Green
            End Enum
            Public Sub Work()
                Dim a, b As Long
                Dim c As Long: Dim d As Long
                Const K = 1, L = 2
                Dim alone As Long
            End Sub
            """);

        CollectionAssert.AreEqual(new[] { 0, 6, 8 }, Lines(findings));
        Assert.IsTrue(findings.All(finding => finding is { Id: RDCoreDiagnosticId.MultipleDeclarations, Severity: DiagnosticSeverity.Information }));
        Assert.AreEqual(findings[1].Range.Start.Line, findings[1].Range.End.Line, "the statement, on its one line");
        Assert.AreEqual(new SourcePosition(6, 4), findings[1].Range.Start, "from the keyword that starts it");
    }

    [TestMethod]
    public void AModuleLevelDimOfSeveralNames_IsTheModuleLevelDimFinding_UntilItIsPrivate()
    {
        const string source = """
            Dim a, b As Long
            Private c, d As Long
            Public Sub Work()
                Dim e, f As Long
            End Sub
            """;

        CollectionAssert.AreEqual(new[] { 0 }, Lines(Run(new ModuleScopeDimAnalyzer(), source)), "RDC00202 has the Dim statement");
        CollectionAssert.AreEqual(new[] { 1, 3 }, Lines(Run(new MultipleDeclarationsAnalyzer(), source)), "RDC00204 steps aside on it");
        CollectionAssert.AreEqual(new[] { 0, 1, 3 }, Lines(Run(new MultipleDeclarationsAnalyzer(), source.Replace("Dim a", "Private a"))), "and has it once it is Private");
    }

    [TestMethod]
    [DataRow("Dim WithEvents app As Application, n As Long", false, DisplayName = "several names, one WithEvents: no fix, it would not split")]
    [DataRow("Dim WithEvents app As Application", true, DisplayName = "one WithEvents name: written Private")]
    public void AModuleLevelDimWithAWithEventsVariable_IsFixedOnlyWhenNothingIsLeftToSplit(string declaration, bool isFixed)
    {
        var finding = Run(new ModuleScopeDimAnalyzer(), $"{declaration}\r\n").Single();

        Assert.AreEqual(isFixed, finding.Fixes?.Edits.SingleOrDefault()is not null);
    }

    #endregion

    #region RDC00205 misleading ByRef

    [TestMethod]
    public void ByRefOnThePropertyValueParameter_IsMisleading()
    {
        var findings = Run(new MisleadingByRefParameterAnalyzer(), """
            Property Let A(i As Long, ByRef v As Long)
            End Property
            Property Set B(ByRef v As Object)
            End Property
            Property Let C(ByVal v As Long)
            End Property
            Property Let D(v As Long)
            End Property
            Sub E(ByRef v As Long)
            End Sub
            """);

        CollectionAssert.AreEqual(new[] { 0, 2 }, Lines(findings));
        Assert.IsTrue(findings.All(finding => finding is { Id: RDCoreDiagnosticId.MisleadingByRefParameter, Severity: DiagnosticSeverity.Information }));
        StringAssert.Contains(findings[0].Message, "'v'");
    }

    #endregion
}
