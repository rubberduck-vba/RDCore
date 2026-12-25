using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics;
using RDCore.Diagnostics.Analyzers;
using RDCore.Parsing;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.Symbols;
using RDCore.Tests.Cli;
using RDCore.Tests.Platform;

namespace RDCore.Tests.Diagnostics;

/// <summary>
/// <c>RDC11048</c> and <c>RDC11057</c> (MS-VBAL §5.6.12, §5.3.1.1): a late-bound call of a <c>Friend</c> member from its own project, and of a
/// <c>Private</c> accessor from outside its class: hints, reported only where the class of the object is known.
/// </summary>
[TestClass]
public sealed class LateBoundAccessibilityAnalyzerTests
{
    private static readonly (string, string) Other = ("Other", ModuleWorkspace.ClassModule("Other", "Option Explicit",
        "Public N As Long"));

    // Box, whose Go method has the lines given.
    private static string Box(params string[] go) => ModuleWorkspace.ClassModule("Box",
    [
        "Option Explicit",
        "Public Tag As Long",
        "Public Property Get N() As Long", "End Property",
        "Private Property Let N(ByVal v As Long)", "End Property",
        "Public Property Get T() As Object", "End Property",
        "Private Property Set T(ByVal v As Object)", "End Property",
        "Private Property Get P() As Long", "End Property",
        "Public Property Let P(ByVal v As Long)", "End Property",
        "Private Property Get S() As Object", "End Property",
        "Public Property Set S(ByVal v As Object)", "End Property",
        "Public Property Get F() As Long", "End Property",
        "Friend Property Let F(ByVal v As Long)", "End Property",
        "Friend Sub Reset()", "End Sub",
        "Friend Property Get Q() As Long", "End Property",
        "Friend Property Let Q(ByVal v As Long)", "End Property",
        "Public Sub Go()", .. go, "End Sub",
    ]);

    // the findings of a module of the workspace: Program, whose Main has the body's lines, separated by '|', or Box, whose Go has them.
    private static async Task<AnalyzerFinding[]> FindingsAsync(string body, string parameters = "", bool inBox = false)
    {
        var lines = body.Split('|');
        var box = Box(inBox ? lines : []);
        var program = $"Attribute VB_Name = \"Program\"\r\nOption Explicit\r\nPublic Sub Main({parameters})\r\n"
            + $"{string.Join("\r\n", inBox ? [] : lines)}\r\nEnd Sub\r\nPrivate Sub Show(ByVal o As Object)\r\nEnd Sub\r\n";
        var payload = await ModuleWorkspace.SemanticsAsync([("Box", box), Other], program);
        var (name, file, source) = inBox ? ("Box", "Box.cls", box) : ("Program", "Program.bas", program);
        var model = payload.Modules.Single(module => SymbolUri.ModuleNameOf(module.Module) == name);

        // the syntax nodes are identified by their document's address, which is the one the host parsed.
        var uri = Wire.FileUri(Path.Combine(ModuleWorkspace.Root, file));
        return [.. new LateBoundAccessibilityAnalyzer().Analyze(new ModuleAnalysisContext(uri, new ModuleParser().Parse(uri, source), model))];
    }

    [TestMethod]
    [DataRow("o.N = 5", "N", "Property Let", DisplayName = "a Let of a Private Property Let")]
    [DataRow("Set o.T = Nothing", "T", "Property Set", DisplayName = "a Set of a Private Property Set")]
    [DataRow("Dim x As Variant|x = o.P", "P", "Property Get", DisplayName = "a read of a Private Property Get")]
    [DataRow("o.S = 5", "S", "Property Get", DisplayName = "a Let of a property with no Property Let runs its Private Get")]
    [DataRow("With o|.N = 5|End With", "N", "Property Let", DisplayName = "the object of a With block")]
    public async Task APrivateAccessorTheCallRuns_IsReportedAsRDC11057(string body, string member, string accessor)
    {
        var finding = Assert.ContainsSingle(await FindingsAsync($"Dim o As Object|Set o = New Box|{body}"));

        Assert.AreEqual(RDCoreDiagnosticId.LateBoundInaccessibleAccessor.ToCode(), finding.Code);
        Assert.AreEqual(DiagnosticSeverity.Hint, finding.Severity);
        StringAssert.Contains(finding.Message, $"'{member}'");
        StringAssert.Contains(finding.Message, accessor);
        StringAssert.Contains(finding.Message, "Private");
    }

    [TestMethod]
    [DataRow("o.Reset", "Reset", DisplayName = "a Friend Sub")]
    [DataRow("Dim x As Variant|x = o.Q", "Q", DisplayName = "a read of a Friend property")]
    [DataRow("o.Q = 5", "Q", DisplayName = "a Let of a Friend property")]
    public async Task AFriendMemberCalledFromItsProject_IsReportedAsRDC11048(string body, string member)
    {
        var finding = Assert.ContainsSingle(await FindingsAsync($"Dim o As Object|Set o = New Box|{body}"));

        Assert.AreEqual(RDCoreDiagnosticId.LateBoundFriendMemberAccess.ToCode(), finding.Code);
        Assert.AreEqual(DiagnosticSeverity.Hint, finding.Severity);
        StringAssert.Contains(finding.Message, $"'{member}'");
        StringAssert.Contains(finding.Message, "438");
    }

    [TestMethod]
    [DataRow("Dim x As Variant|Set o = New Box|x = o.N", DisplayName = "the accessor that runs is the Public Get")]
    [DataRow("Set o = New Box|o.Nope 1", DisplayName = "no member of the name")]
    [DataRow("Set o = New Box|o.P = 5", DisplayName = "the accessor that runs is the Public Let")]
    [DataRow("Set o = New Box|o.Tag = 1", DisplayName = "a Public variable")]
    [DataRow("Set o = New Box|o.F = 5", DisplayName = "a Friend accessor beside a Public one, in its own project")]
    [DataRow("Set o = New Box|Set o.Q = Nothing", DisplayName = "a Set of a property that has no Property Set")]
    [DataRow("Set o = New Box|Set o = New Other|o.N = 5", DisplayName = "one of the classes has the member Public")]
    [DataRow("Set o = New Box|Show o|o.N = 5|o.Reset", DisplayName = "a variable given to a procedure")]
    [DataRow("Dim b As Box|Set b = New Box|b.Reset", DisplayName = "a variable declared as the class")]
    public async Task ACallThatNeedsNoHint_IsNotReported(string body)
        => Assert.IsEmpty(await FindingsAsync($"Dim o As Object|{body}"));

    [TestMethod]
    public async Task ACallOnAnObjectGivenAsAnArgument_IsNotReported()
        => Assert.IsEmpty(await FindingsAsync("o.N = 5|o.Reset", parameters: "ByVal o As Object"));

    [TestMethod]
    public async Task APrivateAccessorRunFromItsOwnClass_IsNotReported()
        => Assert.IsEmpty(await FindingsAsync("Dim o As Object|Set o = Me|o.N = 5", inBox: true));

    [TestMethod]
    public async Task AFriendMemberCalledLateByItsOwnClass_IsReportedAsRDC11048()
        => Assert.AreEqual(RDCoreDiagnosticId.LateBoundFriendMemberAccess.ToCode(),
            Assert.ContainsSingle(await FindingsAsync("Dim o As Object|Set o = Me|o.Reset", inBox: true)).Code);
}
