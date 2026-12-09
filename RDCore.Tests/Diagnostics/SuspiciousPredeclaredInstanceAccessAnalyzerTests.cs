using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics;
using RDCore.Diagnostics.Analyzers;
using RDCore.Parsing;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.Tests.Cli;

namespace RDCore.Tests.Diagnostics;

/// <summary>
/// The code of a predeclared class that names its own default instance (<c>RDC00410</c>), where the object running the code is <c>Me</c>.
/// </summary>
[TestClass]
public sealed class SuspiciousPredeclaredInstanceAccessAnalyzerTests
{
    // the findings in the class module Factory, as the host models it in a workspace with a Program module that uses it.
    private static async Task<AnalyzerFinding[]> FactoryAsync(params string[] body)
    {
        var source = ModuleWorkspace.ClassModule("Factory", body);
        var payload = await ModuleWorkspace.SemanticsAsync([("Factory", source)], ModuleWorkspace.StandardModule("Program", "Public Sub Main()", "End Sub"));
        var model = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == "Factory");
        var uri = new Uri(Path.Combine(ModuleWorkspace.Root, "Factory.cls"));
        var parsed = new ModuleParser().Parse(uri, source);
        Assert.IsEmpty(parsed.SyntaxErrors, string.Join("; ", parsed.SyntaxErrors.Select(error => error.Verbose)));
        return [.. new SuspiciousPredeclaredInstanceAccessAnalyzer().Analyze(new ModuleAnalysisContext(uri, parsed, model))];
    }

    [TestMethod]
    public async Task APredeclaredClassNamingItsDefaultInstance_IsFound_AndNotMeOrTheClassAsAType()
    {
        var findings = await FactoryAsync(
            "Attribute VB_PredeclaredId = True",
            "Option Explicit",
            "Public Function Create() As Factory",
            "    Set Create = New Factory",
            "    Factory.Init",
            "    Me.Init",
            "    Init",
            "End Function",
            "Public Sub Init()",
            "End Sub");

        CollectionAssert.AreEqual(new[] { 9 }, findings.Select(finding => finding.Range.Start.Line).ToArray(), "a class module's source has five lines of header");
        Assert.IsTrue(findings.All(finding => finding.Id == RDCoreDiagnosticId.SuspiciousPredeclaredInstanceAccess && finding.Severity == DiagnosticSeverity.Warning));
        StringAssert.Contains(findings[0].Message, "'Factory'");
    }

    [TestMethod]
    public async Task AClassThatIsNotPredeclared_HasNoDefaultInstanceToName()
        => Assert.IsEmpty(await FactoryAsync(
            "Option Explicit",
            "Public Function Create() As Factory",
            "    Set Create = New Factory",
            "End Function"));

    // a class that names its default instance beside the line under test: the one finding is the control's, so that a row with no finding is not an
    // analysis that found nothing anywhere.
    private static async Task<(AnalyzerFinding[] Findings, int ControlLine)> WithControlAsync(params string[] lines)
    {
        string[] body =
        [
            "Attribute VB_PredeclaredId = True",
            "Option Explicit",
            "Public Child As Factory",
            "Public Sub Foo(ByVal First As Object, ByVal Second As Object)",
            "End Sub",
            "Public Sub Init()",
            "End Sub",
            "Public Sub Control()",
            "    Factory.Init",
            "End Sub",
            "Public Sub UnderTest(ByVal Other As Object)",
            .. lines,
            "End Sub",
        ];
        return (await FactoryAsync(body), 5 + Array.IndexOf(body, "    Factory.Init"));
    }

    [TestMethod]
    [DataRow("    Factory.Init", DisplayName = "the plain case: the class's own default instance")]
    [DataRow("    Foo Factory, Other", DisplayName = "an argument list that does not include Me")]
    [DataRow("    Factory.Init\n    Me.Init", DisplayName = "Me in the next statement")]
    public async Task TheDefaultInstanceNamedWithoutMe_IsFound(string line)
    {
        var (findings, controlLine) = await WithControlAsync(line.Split('\n'));

        Assert.HasCount(2, findings);
        Assert.AreEqual(controlLine, findings[0].Range.Start.Line);
    }

    [TestMethod]
    [DataRow("    Set Factory.Child = Me", DisplayName = "assigned beside Me")]
    [DataRow("    Foo Me, Factory", DisplayName = "an argument list with Me, without parentheses")]
    [DataRow("    Call Foo(Me, Factory)", DisplayName = "an argument list with Me, in parentheses")]
    [DataRow("    Foo Factory, Me", DisplayName = "Me after the class name")]
    [DataRow("    If Me Is Factory Then", DisplayName = "compared to Me")]
    [DataRow("    Set Other = IIf(Me Is Factory, Me, Nothing)", DisplayName = "compared to Me inside a call")]
    public async Task TheDefaultInstanceNamedBesideMe_IsNotFound(string line)
    {
        var (findings, controlLine) = await WithControlAsync(line, line.TrimStart().StartsWith("If", StringComparison.Ordinal) ? "    End If" : "    ' ");

        CollectionAssert.AreEqual(new[] { controlLine }, findings.Select(finding => finding.Range.Start.Line).ToArray());
    }

    [TestMethod]
    [DataRow("    Debug.Print TypeName(Factory)", DisplayName = "the argument of TypeName")]
    [DataRow("    Debug.Print TypeName(Factory.Child)", DisplayName = "a member of the class, as the argument of TypeName")]
    public async Task TheDefaultInstanceGivenToTypeName_IsNotFound(string line)
    {
        var (findings, controlLine) = await WithControlAsync(line);

        CollectionAssert.AreEqual(new[] { controlLine }, findings.Select(finding => finding.Range.Start.Line).ToArray());
    }

    [TestMethod]
    public async Task TheClassNamedAsTheTypeOfATypeOfTest_IsNotFound()
    {
        var (findings, controlLine) = await WithControlAsync("    If TypeOf Other Is Factory Then", "    End If");

        CollectionAssert.AreEqual(new[] { controlLine }, findings.Select(finding => finding.Range.Start.Line).ToArray());
    }
}
