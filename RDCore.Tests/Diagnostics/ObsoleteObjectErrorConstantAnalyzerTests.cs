using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics;
using RDCore.Diagnostics.Analyzers;
using RDCore.Parsing;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.Tests.Cli;

namespace RDCore.Tests.Diagnostics;

/// <summary>
/// <c>RDC00318</c>: the <c>VBA</c> library's <c>vbObjectError</c> (<strong>MS-VBAL §6.1.2.2</strong>) is deprecated in RD-VBA, where an application error
/// never clashes with a run-time error (<strong>RD-VBAL §2.6.3</strong>). The constant keeps its value and what it does; a hint reports each use of the
/// library's constant, and none of a constant of the project's of that name.
/// </summary>
[TestClass]
public sealed class ObsoleteObjectErrorConstantAnalyzerTests
{
    private static readonly Uri Document = new(Path.Combine(ModuleWorkspace.Root, "Program.bas"));

    private const long ObjectError = -2147221504;

    private static string Program(params string[] body)
        => $"Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\n{string.Join("\r\n", body)}\r\nEnd Sub\r\n";

    private static async Task<AnalyzerFinding[]> FindingsAsync(string program, IReadOnlyList<(string Name, string Source)>? modules = null)
    {
        var payload = await ModuleWorkspace.SemanticsAsync([], program, modules: modules);
        var model = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == "Program");
        return [.. new ObsoleteObjectErrorConstantAnalyzer().Analyze(new ModuleAnalysisContext(Document, new ModuleParser().Parse(Document, program), model))];
    }

    // the deprecation is a hint only: the constant keeps its value, and an error raised with it keeps its number.
    [TestMethod]
    public async Task TheConstant_KeepsItsValue_AndAnErrorRaisedWithIt_ItsNumber()
    {
        var output = await ModuleWorkspace.RunAsync([], Program(
            "Debug.Print vbObjectError",
            "On Error Resume Next",
            "Err.Raise vbObjectError + 513",
            "Debug.Print Err.Number"));

        CollectionAssert.AreEqual(new[] { $"{ObjectError}", $"{ObjectError + 513}" }, output.Select(line => line.Trim()).ToArray());
    }

    [TestMethod]
    [DataRow("vbObjectError", DisplayName = "unqualified")]
    [DataRow("VBA.vbObjectError", DisplayName = "qualified by the library")]
    [DataRow("VBA.Constants.vbObjectError", DisplayName = "qualified by the library and its module")]
    public async Task TheLibrarysConstant_IsAHint_AtItsUse(string written)
    {
        var line = $"    Err.Raise {written} + 513";

        var finding = Assert.ContainsSingle(await FindingsAsync(Program("On Error Resume Next", line)));

        Assert.AreEqual(RDCoreDiagnosticId.ObsoleteObjectErrorConstant, finding.Id);
        Assert.AreEqual(DiagnosticSeverity.Hint, finding.Severity);
        Assert.AreEqual(3, finding.Range.Start.Line);
        Assert.AreEqual(line.IndexOf(written, StringComparison.Ordinal), finding.Range.Start.Character);
        Assert.AreEqual(line.IndexOf(written, StringComparison.Ordinal) + written.Length, finding.Range.End.Character);
    }

    // a constant of the project's of the name is its own: the project's name hides the library's (MS-VBAL §5.6.10), and nothing is reported of it.
    [TestMethod]
    public async Task AConstantOfTheProjectsOfThatName_IsNotReported()
    {
        (string, string)[] modules = [("Mine", "Attribute VB_Name = \"Mine\"\r\nPublic Const vbObjectError As Long = 7\r\n")];
        var program = Program("Debug.Print vbObjectError + 1", "Debug.Print Mine.vbObjectError");

        Assert.IsEmpty(await FindingsAsync(program, modules));
        // premise: the name is the project's here, and the library's where the project declares none.
        Assert.IsNotEmpty(await FindingsAsync(program.Replace("Mine.vbObjectError", "VBA.vbObjectError", StringComparison.Ordinal), modules));
    }
}
