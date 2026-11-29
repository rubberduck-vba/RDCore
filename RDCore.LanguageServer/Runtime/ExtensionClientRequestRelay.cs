using Microsoft.Extensions.Logging;
using OmniSharp.Extensions.JsonRpc;
using OmniSharp.Extensions.JsonRpc.Server;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.SDK;
using RDCore.SDK.Client;
using RDCore.SDK.Extensibility;
using RDCore.SDK.Platform;
using RDCore.SDK.Server;
using System.Text.Json;

namespace RDCore.LanguageServer.Runtime;

// the protocols of the extensions' own (ExtensionInfo.ClientRequests): what a client sends under an extension's prefix goes to that extension, and the
// notifications the extension declares go to the client. The language server reads none of what it relays.
internal interface IExtensionClientRequestRelay
{
    // the language server's handlers, one per method a client sends, of the protocols the platform relays.
    void Configure(IRDCoreLSPHandlerConfigurationBuilder builder);

    // the handlers of an extension's connection, one per notification it declares.
    void ConfigureExtension(IRDCoreLSPHandlerConfigurationBuilder builder, ExtensionInfo extension);

    void Attach(IResponseRouter client);
}

internal sealed class ExtensionClientRequestRelay(IPlatformOrchestrationService orchestration, IWorkspaceDocumentService documents,
    ISymbolSyncService symbols, ILogger<ExtensionClientRequestRelay> logger) : IExtensionClientRequestRelay
{
    // LSP "RequestFailed": a refusal whose message reaches the client as it is.
    private const int RequestFailedCode = -32803;

    private volatile IResponseRouter? _client;

    // the extension each relayed method is relayed for, decided once every extension is registered.
    private volatile IReadOnlyDictionary<string, IRDCoreClientApp>? _relayed;

    public void Attach(IResponseRouter client) => _client = client;

    public void Configure(IRDCoreLSPHandlerConfigurationBuilder builder)
    {
        var relayed = new Dictionary<string, IRDCoreClientApp>(StringComparer.Ordinal);
        foreach (var (extension, protocol) in Relayed())
        {
            foreach (var method in protocol.Requests)
            {
                builder.WithJsonRequest(method, (parameters, token) => ForwardRequestAsync(extension, method, parameters, token));
            }

            foreach (var method in protocol.ClientNotifications)
            {
                builder.WithJsonNotification(method, (parameters, token) => ForwardNotificationAsync(extension, method, parameters, token));
            }

            foreach (var method in protocol.Methods)
            {
                relayed[method] = extension;
            }

            logger.LogInformation("🧩 {extension} serves {prefix}", Title(extension), protocol.Prefix);
        }

        _relayed = relayed;
    }

    public void ConfigureExtension(IRDCoreLSPHandlerConfigurationBuilder builder, ExtensionInfo extension)
    {
        // every notification the manifest declares is heard; one of a protocol the platform does not relay goes no further.
        foreach (var method in extension.ClientRequests.SelectMany(protocol => protocol.Notifications).Distinct(StringComparer.Ordinal))
        {
            builder.WithJsonNotification(method, (parameters, _) =>
            {
                RelayNotification(extension, method, parameters);
                return Task.CompletedTask;
            });
        }
    }

    // the protocols relayed, in the order the extensions were discovered: one whose prefix is not an extension's to take, or overlaps the prefix of a
    // protocol relayed before it, is not, and the log says why; its extension runs without it.
    private IEnumerable<(IRDCoreClientApp Extension, ExtensionClientRequests Protocol)> Relayed()
    {
        var taken = new List<(IRDCoreClientApp Extension, string Prefix)>();
        foreach (var extension in orchestration.Extensions)
        {
            foreach (var protocol in extension.ExtensionInfo?.ClientRequests ?? [])
            {
                var refused = protocol.Refusal() ?? taken.Where(other => ClientRequestPrefixes.Overlap(other.Prefix, protocol.Prefix))
                    .Select(other => $"The prefix '{protocol.Prefix}' overlaps '{other.Prefix}', which {Title(other.Extension)} serves.")
                    .FirstOrDefault();
                if (refused is not null)
                {
                    logger.LogWarning("🧩 {extension} runs without the requests it serves under {prefix}: {reason}",
                        Title(extension), protocol.Prefix, refused);
                    continue;
                }

                taken.Add((extension, protocol.Prefix));
                yield return (extension, protocol);
            }
        }
    }

    // a client's request goes to the extension once the workspace the platform was brought up with is defined in the host, as a verb's does.
    private async Task<JsonElement?> ForwardRequestAsync(IRDCoreClientApp extension, string method, JsonElement? parameters, CancellationToken token)
    {
        if (documents.WorkspaceRoot.Length > 0)
        {
            await symbols.WorkspaceDefinedAsync(token);
        }

        try
        {
            await extension.WaitForReadyAsync(token);
            return await extension.Channel.SendRequestAsync(method, parameters, token);
        }
        catch (RequestException refused) when (!token.IsCancellationRequested)
        {
            // the extension's refusal is the client's: the same code, and the same reason.
            throw new RpcErrorException(refused.ErrorCode, error: null!, refused.Message);
        }
        catch (Exception lost) when (lost is SdkException or InvalidOperationException && !token.IsCancellationRequested)
        {
            // the extension exited, before the request or while it was answered: the request is answered, never left waiting.
            logger.LogWarning("🧩 {method} was not answered by {extension}: {reason}", method, Title(extension), lost.Message);
            throw new RpcErrorException(RequestFailedCode, error: null!, $"The extension '{Title(extension)}' did not answer '{method}': it exited.");
        }
    }

    private async Task ForwardNotificationAsync(IRDCoreClientApp extension, string method, JsonElement? parameters, CancellationToken token)
    {
        try
        {
            await extension.WaitForReadyAsync(token);
            await extension.Channel.SendNotificationAsync(method, parameters, token);
        }
        catch (Exception exception) when (exception is SdkException or InvalidOperationException && !token.IsCancellationRequested)
        {
            logger.LogWarning("🧩 {method} did not reach {extension}: {reason}", method, Title(extension), exception.Message);
        }
    }

    private void RelayNotification(ExtensionInfo extension, string method, JsonElement? parameters)
    {
        if (_relayed?.TryGetValue(method, out var relayed) != true || !ReferenceEquals(relayed!.ExtensionInfo, extension))
        {
            logger.LogWarning("🧩 {method} from {extension} is not relayed: no protocol the platform relays for it declares it", method, extension.Title);
            return;
        }

        _client?.SendJsonNotification(method, parameters);
    }

    private static string Title(IRDCoreClientApp extension) => extension.ExtensionInfo?.Title ?? "an extension";
}
