using RDCore.SDK.Client;
using RDCore.SDK.Extensibility;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Server;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("RDCore.Tests")]
[assembly: InternalsVisibleTo("RDCore.Benchmarks")]

// advertised so `rdc.exe describe-ext` records it in this extension's manifest; the diagnostics
// extension will contribute a diagnose verb once the extension command path is built out.
[assembly: ProvidesCorePlatformClientCapability<CliCommand>]

// marks this extension a diagnostics provider: the language server fans textDocument/diagnostic
// pulls out to it over rdcore/diagnostics/document.
[assembly: ProvidesCorePlatformClientCapability<DiagnoseDocument>]

// and of the projects of the workspace, over rdcore/diagnostics/project, which the language server reports against each project's .rdproj.
[assembly: ProvidesCorePlatformClientCapability<DiagnoseProject>]

// the core diagnostics are reported under RDC codes: no other extension of the platform is started with that prefix.
[assembly: DiagnosticPrefix(RDCoreDiagnosticCode.CorePrefix)]

namespace RDCore.Diagnostics;

public class Program
{
    public static Task<int> Main(string[] args)
    {
        RDCore.SDK.Logging.StartupTimeline.Mark("main");
        return new CoreDiagnosticsAppHost().RunMainAsync(args);
    }
}
