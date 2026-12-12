using System.Collections.Immutable;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics;
using RDCore.Diagnostics.Analyzers;
using RDCore.Parsing;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Runtime;
using RDCore.SDK.Semantics;
using RDCore.SDK.Server.Configuration;
using RDCore.Tests.Cli;

namespace RDCore.Tests.Diagnostics;

/// <summary>
/// <c>RDC01027</c>: a <c>Declare</c> of a library the execution policy trusts, whose calls a program run in its own process makes in the external host all
/// the same, for the reason the environment host states. Nothing is called: the host reads the module as it loads it.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.2.3.5 External Procedure Declaration")]
[TestCategory(TestCategories.Slow)]
public sealed class TrustedLibraryCalledInTheExternalHostTests
{
    private const string Trusted = "kernel32";

    private const string NotTrusted = "user32";

    private static string Program(string statement, string more = "") => "Attribute VB_Name = \"Program\"\r\n" + string.Join("\r\n",
        [
            $"Private Declare PtrSafe Function GetTickCount Lib \"{Trusted}\" () As Long",
            more,
            "Public Sub Main()",
            statement,
            "End Sub",
        ]) + "\r\n";

    // the module as the host loads it, under a policy that trusts one library, with a profile of the process's bitness or of the other.
    private static async Task<(ImmutableArray<TrustedDeclareFact> Facts, AnalyzerFinding[] Findings)> AnalyzeAsync(
        string program, bool otherBitness = false, string? refused = null)
    {
        var imports = new SdkLibraryImportsRuleOptions { TrustedLibraries = [Trusted] };
        if (refused is not null)
        {
            imports.Rules[$"{Trusted}!{refused}"] = new() { Mode = ExecutionPolicyMode.Block };
        }

        var payload = await ModuleWorkspace.SemanticsAsync([], program, environment: profile => profile with
        {
            Is64Bit = Environment.Is64BitProcess != otherBitness,
            Policy = new SdkExecutionPolicyOptions { LibraryImports = imports }.ToPolicy(),
        });
        var model = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == "Program");
        var uri = new Uri(Path.Combine(ModuleWorkspace.Root, "Program.bas"));
        AnalyzerFinding[] findings = [.. new TrustedLibraryCalledInTheExternalHostAnalyzer()
            .Analyze(new ModuleAnalysisContext(uri, new ModuleParser().Parse(uri, program), model))];
        Assert.IsTrue(findings.All(finding => finding.Code == RDCoreDiagnosticId.TrustedLibraryCalledInTheExternalHost.ToCode()
            && finding.Severity == DiagnosticSeverity.Hint), "a finding of the analyzer is a hint of its code");
        return (model.TrustedDeclaresKeptExternal ?? [], findings);
    }

    // the text a finding's range covers.
    private static string TextOf(string program, AnalyzerFinding finding)
    {
        var line = program.Split("\r\n")[finding.Range.Start.Line];
        return line[finding.Range.Start.Character..finding.Range.End.Character];
    }

    [TestMethod]
    public async Task EveryLibraryTrusted_NoAddressGiven_RaisesNothing()
    {
        var (facts, findings) = await AnalyzeAsync(Program("Debug.Print GetTickCount"));

        Assert.IsEmpty(facts);
        Assert.IsEmpty(findings);
    }

    [TestMethod]
    public async Task AProfileOfTheOtherBitness_RaisesTheHintOnTheTrustedDeclaresName()
    {
        var program = Program("Debug.Print GetTickCount");

        var (facts, findings) = await AnalyzeAsync(program, otherBitness: true);

        Assert.AreEqual(TrustedDeclareHostReason.OtherBitness, facts.Single().Reason);
        Assert.AreEqual("GetTickCount", TextOf(program, findings.Single()));
        Assert.Contains(Trusted, findings.Single().Message);
    }

    [TestMethod]
    [DataRow("Dim n As Long: Debug.Print VarPtr(n)", "VarPtr")]
    [DataRow("Dim s As String: Debug.Print StrPtr(s)", "StrPtr")]
    public async Task CodeThatGivesAnAddress_RaisesTheHintNamingIt(string statement, string site)
    {
        var (facts, findings) = await AnalyzeAsync(Program(statement));

        Assert.AreEqual(TrustedDeclareHostReason.GivesAnAddress, facts.Single().Reason);
        Assert.Contains(site, findings.Single().Message);
    }

    [TestMethod]
    public async Task ALibraryNotTrusted_DeclaredAndNeverCalled_RaisesTheHintOnTheTrustedDeclareOnly()
    {
        var program = Program("Debug.Print GetTickCount", $"Private Declare PtrSafe Function GetDesktopWindow Lib \"{NotTrusted}\" () As LongPtr");

        var (facts, findings) = await AnalyzeAsync(program);

        Assert.AreEqual(TrustedDeclareHostReason.UntrustedLibraryDeclared, facts.Single().Reason);
        Assert.AreEqual("GetTickCount", TextOf(program, findings.Single()));
        Assert.Contains(NotTrusted, findings.Single().Message);
    }

    [TestMethod]
    public async Task AFunctionOfTheTrustedLibraryThePolicyRefuses_RaisesTheHintOnTheOthersOnly()
    {
        var program = Program("Debug.Print GetTickCount", $"Private Declare PtrSafe Sub Sleep Lib \"{Trusted}\" (ByVal milliseconds As Long)");

        var (facts, findings) = await AnalyzeAsync(program, refused: "Sleep");

        Assert.AreEqual(TrustedDeclareHostReason.UntrustedLibraryDeclared, facts.Single().Reason);
        Assert.AreEqual("GetTickCount", TextOf(program, findings.Single()));
        Assert.Contains($"Sleep ({Trusted})", findings.Single().Message);
    }

    // a Lib that names no file is loaded as written, which the settings cannot name: it is not trusted.
    [TestMethod]
    public async Task ADeclareWhoseLibNamesNoFile_CountsAsNotTrusted()
    {
        var program = Program("Debug.Print GetTickCount", "Private Declare PtrSafe Sub Nameless Lib \".dll\" ()");

        var (facts, findings) = await AnalyzeAsync(program);

        Assert.AreEqual(TrustedDeclareHostReason.UntrustedLibraryDeclared, facts.Single().Reason);
        Assert.Contains(".dll", findings.Single().Message);
    }

    [TestMethod]
    public async Task NoTrustedLibraryDeclared_RaisesNothing()
    {
        var program = Program("Debug.Print GetTickCount").Replace($"Lib \"{Trusted}\"", $"Lib \"{NotTrusted}\"");

        var (facts, findings) = await AnalyzeAsync(program, otherBitness: true);

        Assert.IsEmpty(facts);
        Assert.IsEmpty(findings);
    }
}
