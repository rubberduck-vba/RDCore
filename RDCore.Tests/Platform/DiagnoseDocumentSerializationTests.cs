using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Serialization;
using RDCore.Parsing;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Platform.Protocol;
using Range = OmniSharp.Extensions.LanguageServer.Protocol.Models.Range;
using RDCore.SDK.Extensibility.Diagnostics;

namespace RDCore.Tests.Platform;

/// <summary>
/// <see cref="DiagnoseDocumentPayload"/> carries a polymorphic <c>ModuleParseResult</c> to a provider
/// extension, so it rides a <see cref="PlatformJson"/> string; the
/// <see cref="DiagnoseDocumentResult"/> comes back as plain LSP <see cref="Diagnostic"/>s the
/// transport's own (Newtonsoft) serializer round-trips.
/// </summary>
[TestCategory(TestCategories.Wide)]
[TestClass]
public sealed class DiagnoseDocumentSerializationTests
{
    // legal VBA a #If splits mid-statement - a block statement's header inside a body, which is not parsed yet - so the two-stage parser yields an AST plus
    // located syntax errors — exactly the payload shape a provider has to round-trip.
    private const string SplitConditionalModule = """
        Public Sub F(ByVal x As Long)
        #If VBA7 Then
            If x > 0 Then
        #Else
            If x < 0 Then
        #End If
                x = 1
            End If
        End Sub
        """;

    private const string CleanModule = "Option Explicit\r\n\r\nPublic Sub DoNothing()\r\nEnd Sub\r\n";

    [TestMethod]
    public void DiagnoseDocumentPayload_RoundTripsWithItsAstAndSyntaxErrors()
    {
        var uri = TestUri.TestModuleUri();
        var parseResult = new ModuleParser().Parse(uri, SplitConditionalModule);
        Assert.IsFalse(parseResult.IsSuccess, "the fixture must produce syntax errors");
        Assert.IsNotEmpty(parseResult.SyntaxErrors);

        var original = new DiagnoseDocumentPayload(uri, SourceVersion: 4, parseResult);

        var once = PlatformJson.Deserialize<DiagnoseDocumentPayload>(PlatformJson.Serialize(original));
        var twice = PlatformJson.Deserialize<DiagnoseDocumentPayload>(PlatformJson.Serialize(once));

        Assert.AreEqual(
            PlatformJson.Serialize(once), PlatformJson.Serialize(twice),
            "serialization is not stable across a round trip");

        Assert.AreEqual(uri, once.DocumentUri);
        Assert.AreEqual(4, once.SourceVersion);
        Assert.IsNotNull(once.ParseResult.SyntaxTree, "the polymorphic AST must survive the round trip");
        Assert.AreEqual(parseResult.SyntaxErrors.Length, once.ParseResult.SyntaxErrors.Length);
        Assert.AreEqual(parseResult.SyntaxErrors[0].ErrorId, once.ParseResult.SyntaxErrors[0].ErrorId);
        Assert.AreEqual(parseResult.SyntaxErrors[0].Location, once.ParseResult.SyntaxErrors[0].Location);
    }

    [TestMethod]
    public void DiagnoseDocumentPayload_RoundTripsACleanParse()
    {
        var uri = TestUri.TestModuleUri();
        var parseResult = new ModuleParser().Parse(uri, CleanModule);
        Assert.IsTrue(parseResult.IsSuccess);

        var once = PlatformJson.Deserialize<DiagnoseDocumentPayload>(
            PlatformJson.Serialize(new DiagnoseDocumentPayload(uri, 1, parseResult)));

        Assert.IsTrue(once.ParseResult.IsSuccess);
        Assert.IsEmpty(once.ParseResult.SyntaxErrors);
        Assert.IsNotNull(once.ParseResult.SyntaxTree);
    }

    [TestMethod]
    public void DiagnoseDocumentResult_RoundTripsThroughTheLspSerializer()
    {
        var original = new DiagnoseDocumentResult
        {
            SourceVersion = 4,
            Diagnostics = new Container<Diagnostic>(
                new Diagnostic
                {
                    Code = new DiagnosticCode("VBC01027"),
                    CodeDescription = new CodeDescription { Href = new Uri("https://rubberduck-vba.github.io/RDCore/diagnostics/vbc01027.html") },
                    Severity = DiagnosticSeverity.Error,
                    Source = "RDCore",
                    Message = "Syntax error",
                    Range = new Range(new Position(3, 0), new Position(3, 5)),
                },
                new Diagnostic
                {
                    Code = new DiagnosticCode("VBC01027"),
                    Severity = DiagnosticSeverity.Error,
                    Source = "RDCore",
                    Message = "Syntax error",
                    Range = new Range(new Position(1, 0), new Position(1, 5)),
                }),
        };

        var json = LspSerializer.Instance.SerializeObject(original);
        var result = LspSerializer.Instance.DeserializeObject<DiagnoseDocumentResult>(json);

        Assert.AreEqual(4, result.SourceVersion);
        Assert.AreEqual(2, result.Diagnostics.Count());

        var first = result.Diagnostics.First();
        Assert.AreEqual("VBC01027", first.Code!.Value.String);
        Assert.AreEqual("https://rubberduck-vba.github.io/RDCore/diagnostics/vbc01027.html", first.CodeDescription!.Href.ToString());
        Assert.AreEqual(DiagnosticSeverity.Error, first.Severity);
        Assert.AreEqual(new Range(new Position(3, 0), new Position(3, 5)), first.Range);
    }

    [TestMethod]
    public void DiagnoseProjectModulesPayload_RoundTripsEachModuleWithItsAstAndKind()
    {
        var orders = new Uri("file:///c:/ws/Orders.cls");
        var helpers = new Uri("file:///c:/ws/Helpers.bas");
        var original = new DiagnoseProjectModulesPayload(new Uri("file:///c:/ws/.rdproj"), new RDCore.SDK.Workspace.RDCoreProject { Name = "Billing" },
        [
            new DiagnoseDocumentPayload(orders, 3, new ModuleParser().Parse(orders, CleanModule)) { ModuleKind = ModuleType.ClassModule },
            new DiagnoseDocumentPayload(helpers, 5, new ModuleParser().Parse(helpers, SplitConditionalModule)) { ModuleKind = ModuleType.StdModule },
        ], AnalysisPhase.Static)
        { DisabledCodes = [new RDCoreDiagnosticCode("XYZ", 5)], HasSemantics = false };

        var once = PlatformJson.Deserialize<DiagnoseProjectModulesPayload>(PlatformJson.Serialize(original));

        Assert.AreEqual(PlatformJson.Serialize(original), PlatformJson.Serialize(once), "serialization is not stable across a round trip");
        Assert.AreEqual(("Billing", AnalysisPhase.Static, "XYZ00005"), (once.Project.Name, once.Phase, once.DisabledCodes.Single().ToString()));
        CollectionAssert.AreEqual(
            new object[] { (orders, 3, ModuleType.ClassModule, true), (helpers, 5, ModuleType.StdModule, false) },
            once.Modules
                .Select(module => (object)(module.DocumentUri, module.SourceVersion, module.ModuleKind!.Value, module.ParseResult.IsSuccess))
                .ToArray());
        Assert.IsNotNull(once.Modules[1].ParseResult.SyntaxTree, "the polymorphic AST of each module must survive the round trip");
        Assert.AreEqual(false, once.HasSemantics);
    }

    // none, some phases, and not said are three answers: what is not said is what an extension built on an older SDK writes.
    [TestMethod]
    [DataRow(null)]
    [DataRow((AnalysisPhase)0)]
    [DataRow(AnalysisPhase.Runtime)]
    public void ThePhasesAnExtensionWantsTheSemanticsIn_RoundTripThroughTheLspSerializer(AnalysisPhase? phases)
    {
        var json = LspSerializer.Instance.SerializeObject(new DiagnoseProjectModulesResult { SemanticsFor = phases });

        Assert.AreEqual(phases, LspSerializer.Instance.DeserializeObject<DiagnoseProjectModulesResult>(json).SemanticsFor);
    }

    [TestMethod]
    public void AResultThatDoesNotNameThePhases_ReadsAsNotSaid()
        => Assert.IsNull(LspSerializer.Instance.DeserializeObject<DiagnoseProjectModulesResult>("""{"modules":[]}""").SemanticsFor);

    [TestMethod]
    public void DiagnoseProjectModulesResult_RoundTripsThroughTheLspSerializer()
    {
        var original = new DiagnoseProjectModulesResult
        {
            Modules = new Container<ModuleDiagnostics>(
                new ModuleDiagnostics
                {
                    Document = new Uri("file:///c:/ws/Orders.cls"),
                    SourceVersion = 3,
                    Diagnostics = new Container<Diagnostic>(new Diagnostic
                    {
                        Code = new DiagnosticCode("XYZ00005"),
                        Severity = DiagnosticSeverity.Error,
                        Message = "Twice.",
                        Range = new Range(new Position(2, 0), new Position(2, 4)),
                    }),
                }),
        };

        var result = LspSerializer.Instance.DeserializeObject<DiagnoseProjectModulesResult>(LspSerializer.Instance.SerializeObject(original));

        var module = result.Modules.Single();
        Assert.AreEqual((new Uri("file:///c:/ws/Orders.cls"), 3), (module.Document, module.SourceVersion));
        var diagnostic = module.Diagnostics.Single();
        Assert.AreEqual(("XYZ00005", "Twice."), (diagnostic.Code!.Value.String, diagnostic.Message));
        Assert.AreEqual(new Range(new Position(2, 0), new Position(2, 4)), diagnostic.Range);
    }
}
