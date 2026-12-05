using NSubstitute;
using RDCore.CLI.App.Repl;
using RDCore.Diagnostics.Analyzers;
using RDCore.Parsing;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Workspace;
using RDCore.Tests.Cli;
using System.IO.Abstractions.TestingHelpers;

namespace RDCore.Tests.Cli.Repl;

/// <summary>
/// The shell's program is one module of the host: the document the shell opens for it and the module it runs and has analyzed are the same module, and not
/// two copies of the same code that hide each other's members and say every finding twice.
/// </summary>
[TestClass]
public sealed class ReplBufferModuleTests
{
    // what the host holds of the buffer: the module the shell runs and has analyzed, and the document it opened for it unless that is the same module. The
    // sources are what each module was given.
    private static async Task<(SemanticsPayload Host, Dictionary<string, string> Sources)> HostOfTheBufferAsync(params string[] lines)
    {
        using var workspace = await ReplWorkspace.CreateAsync(new MockFileSystem(), Substitute.For<IProjectFileWriter>());
        var buffer = new ReplProgram();
        for (var number = 0; number < lines.Length; number++)
        {
            buffer.Store((number + 1) * 10, lines[number]);
        }

        var body = buffer.ToModuleSource();
        var document = Path.GetFileNameWithoutExtension(workspace.ListingPath);
        var sources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [ReplProgram.ModuleName] = ModuleWorkspace.StandardModule(ReplProgram.ModuleName, body),
            [document] = ModuleWorkspace.StandardModule(document, body),
        };

        var documents = sources.Where(module => !string.Equals(module.Key, ReplProgram.ModuleName, StringComparison.OrdinalIgnoreCase))
            .Select(module => (module.Key, module.Value)).ToArray();
        return (await ModuleWorkspace.SemanticsAsync([], sources[ReplProgram.ModuleName], modules: documents), sources);
    }

    private static AnalyzerFinding[] ShadowingIn((SemanticsPayload Host, Dictionary<string, string> Sources) buffer)
        => [.. buffer.Host.Modules.SelectMany(model =>
        {
            var name = SymbolUri.ModuleNameOf(model.Module);
            var uri = new Uri(Path.Combine(ModuleWorkspace.Root, $"{name}.bas"));
            return new ShadowedDeclarationAnalyzer().Analyze(new ModuleAnalysisContext(uri, new ModuleParser().Parse(uri, buffer.Sources[name]), model));
        })];

    [TestMethod]
    public async Task TheBuffer_IsOneModuleOfTheHost_WithOneProcedureOfTheEntryPointsName()
    {
        var (host, _) = await HostOfTheBufferAsync("x = 1");

        var declaring = host.Modules.Where(model => model.Declarations.Any(declaration => declaration.Name == BasicProgramText.EntryPointName)).ToArray();

        Assert.HasCount(1, declaring, string.Join(", ", declaring.Select(model => model.Module)));
    }

    [TestMethod]
    public async Task TheEntryPointOfTheBuffer_HidesNothing_AsNoOtherModuleDeclaresIt()
    {
        var findings = ShadowingIn(await HostOfTheBufferAsync("x = 1"));

        Assert.IsEmpty(findings, string.Join("; ", findings.Select(finding => finding.Message)));
    }

    [TestMethod]
    public async Task ALocalOfTheBuffer_ThatHidesAMember_IsFoundOnce()
    {
        var findings = ShadowingIn(await HostOfTheBufferAsync("Dim Left As Long", "Left = 1"));

        Assert.HasCount(1, findings, string.Join("; ", findings.Select(finding => finding.Message)));
    }
}
