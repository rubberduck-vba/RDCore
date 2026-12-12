using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.LanguageServer.Diagnostics;
using RDCore.LanguageServer.Services.Refactoring;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Server.ProtocolExtensions;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// The check every refactoring makes of the code it is asked to work on: which of the editor's diagnostics a selection holds.
/// </summary>
[TestClass]
public sealed class UncompiledSelectionTests
{
    private static readonly Uri Document = new("file:///c:/ws/Module1.bas");

    private static Diagnostic Shown(string code, int line, int from, int to, DiagnosticSeverity severity = DiagnosticSeverity.Error)
        => new() { Code = code, Severity = severity, Message = "m", Range = new SourceRange(line, from, line, to).ToLsp() };

    private static IDocumentDiagnosticsService Editor(params Diagnostic[] shown)
    {
        var service = Substitute.For<IDocumentDiagnosticsService>();
        service.GetPhaseAsync(Document, AnalysisPhase.Static, Arg.Any<CancellationToken>()).Returns(DocumentDiagnosticsResult.Fresh(1, shown));
        return service;
    }

    [TestMethod]
    public async Task ACompileError_InTheSelection_IsFound_AndTheFirstByPositionIsTheOneNamed()
    {
        var found = await UncompiledSelection.FirstErrorInAsync(
            Editor(Shown("VBC00002", 6, 4, 9), Shown("VBC00001", 5, 4, 9)), Document, new SourceRange(4, 0, 8, 0), CancellationToken.None);

        Assert.AreEqual("VBC00001", found?.Code?.String);
    }

    [TestMethod]
    [DataRow(2, 0, 5, 4, DisplayName = "the selection ends where the error starts")]
    [DataRow(5, 9, 7, 0, DisplayName = "the selection starts where the error ends")]
    [DataRow(0, 0, 4, 0, DisplayName = "the selection is of the lines before")]
    public async Task AnError_TheSelectionOnlyTouches_IsNotInIt(int fromLine, int fromCharacter, int toLine, int toCharacter)
    {
        var found = await UncompiledSelection.FirstErrorInAsync(
            Editor(Shown("VBC00001", 5, 4, 9)), Document, new SourceRange(fromLine, fromCharacter, toLine, toCharacter), CancellationToken.None);

        Assert.IsNull(found);
    }

    [TestMethod]
    public async Task ACursor_InAnError_IsInIt()
    {
        var found = await UncompiledSelection.FirstErrorInAsync(Editor(Shown("VBC00001", 5, 4, 9)), Document, new SourceRange(5, 6, 5, 6), CancellationToken.None);

        Assert.IsNotNull(found);
    }

    [TestMethod]
    [DataRow("RDC01001", DiagnosticSeverity.Error, DisplayName = "an analyzer's finding is not a compile error")]
    [DataRow("VBR00011", DiagnosticSeverity.Error, DisplayName = "a run-time error is not a compile error")]
    [DataRow("VBC00001", DiagnosticSeverity.Warning, DisplayName = "a warning does not stop the code compiling")]
    public async Task AFinding_ThatIsNoCompileError_IsNotFound(string code, DiagnosticSeverity severity)
    {
        var found = await UncompiledSelection.FirstErrorInAsync(
            Editor(Shown(code, 5, 4, 9, severity)), Document, new SourceRange(4, 0, 8, 0), CancellationToken.None);

        Assert.IsNull(found);
    }

    [TestMethod]
    public async Task WithNoDiagnosticsToAsk_NothingIsFound()
        => Assert.IsNull(await UncompiledSelection.FirstErrorInAsync(null, Document, new SourceRange(4, 0, 8, 0), CancellationToken.None));
}
