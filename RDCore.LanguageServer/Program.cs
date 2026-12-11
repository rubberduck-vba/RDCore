using System.Runtime.CompilerServices;
using RDCore.SDK.Server;
using RDCore.SDK.Client;

[assembly: InternalsVisibleTo("RDCore.Tests")]
[assembly: InternalsVisibleTo("DynamicProxyGenAssembly2")]

// platform capabilities the language server provides to a connected client:
[assembly: ProvidesCorePlatformClientCapability<SessionStatus>]
[assembly: ProvidesCorePlatformClientCapability<SessionExecute>]
[assembly: ProvidesCorePlatformClientCapability<SessionDiscard>]
[assembly: ProvidesCorePlatformClientCapability<ProgramDebugging>]
[assembly: ProvidesCorePlatformClientCapability<SessionAnalyze>]
[assembly: ProvidesCorePlatformClientCapability<SessionCompletion>]
[assembly: ProvidesCorePlatformClientCapability<SessionSignatureHelp>]
[assembly: ProvidesCorePlatformClientCapability<SessionSemanticTokens>]
[assembly: ProvidesCorePlatformClientCapability<SessionMemoryAccess>]
// it relays the dialogs of the program that runs in the environment host to a client that answers them:
[assembly: ProvidesCorePlatformClientCapability<SessionInteraction>]
// and the stops of the handlers of events that run while no program runs to a client that takes them:
[assembly: ProvidesCorePlatformClientCapability<SessionStops>]
// and asks a client that reads them for the indenter settings its user had in Rubberduck, and to take the ones it maps:
[assembly: ProvidesCorePlatformClientCapability<RubberduckIndenterSettings>]
// and says what a refactoring asks, to a client that shows a dialog of its own before it is applied:
[assembly: ProvidesCorePlatformClientCapability<Refactoring>]
// and serves the tools an assistant calls (rdcore/tools/list, rdcore/tools/call):
[assembly: ProvidesCorePlatformClientCapability<AssistantTools>]
namespace RDCore.LanguageServer;

public class Program
{
    public static async Task<int> Main(string[] args)
    {
        RDCore.SDK.Logging.StartupTimeline.Mark("main");
        // a form ported to RDForms declares what its .xaml does, as RDForms reads it: the parse of its .rdform is given that form.
        RDCore.SDK.Workspace.Forms.FormDesigner.Register(RDCore.Forms.Xaml.FormXamlDocumentReader.Instance);

        // the same platform, spoken to by a debugger client over standard input and output.
        if (RDCore.LanguageServer.Debugging.DebugAdapterEntry.IsRequested(args))
        {
            var adapterCode = await RDCore.LanguageServer.Debugging.DebugAdapterEntry.RunAsync(args);
            ProcessWatchdog.Arm(adapterCode);
            return adapterCode;
        }

        return await new CoreLanguageServerHost().RunMainAsync(args);
    }
}
