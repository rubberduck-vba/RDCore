using Microsoft.Extensions.Logging;
using OmniSharp.Extensions.JsonRpc;
using OmniSharp.Extensions.JsonRpc.Server;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.SDK;
using RDCore.SDK.Client;
using RDCore.SDK.Platform.Protocol;

namespace RDCore.LanguageServer.Runtime;

// how a client's request is forwarded to an extension, for every path that does: the answer the client gets when the extension cannot give one.
internal static class ExtensionRequests
{
    // what a client's request waits for before it goes to an extension: the workspace the platform was brought up with is defined in the host, and the
    // edits made before the request are loaded, so that what the extension runs or reads is what the editor shows. This is waited for before the request is
    // forwarded, while the extension is not busy with it: a refresh may need an extension's diagnostics to be over.
    public static async Task WorkspaceLoadedAsync(IWorkspaceDocumentService documents, ISymbolSyncService symbols, IDocumentLifecycleService lifecycle,
        CancellationToken token)
    {
        if (documents.WorkspaceRoot.Length == 0)
        {
            return;
        }

        await symbols.WorkspaceDefinedAsync(token);
        try
        {
            await lifecycle.WhenAllLoadedAsync(token);
        }
        catch (Exception failed) when (failed is not OperationCanceledException)
        {
            throw new RpcErrorException(ErrorCodes.RequestFailed, error: null!, failed.Message);
        }
    }

    // an extension that exited, before the request or while it was answered, answers it as failed and never leaves it waiting; one that refuses it has
    // its code and its reason passed on; a request the client cancelled is cancelled, whatever its extension made of that. Waiting for the extension
    // to be ready is part of the request: what ends it is answered the same way.
    public static async Task<T> ForwardAsync<T>(IRDCoreClientApp extension, string method, ILogger logger, Func<CancellationToken, Task<T>> send,
        CancellationToken token)
    {
        try
        {
            await extension.WaitForReadyAsync(token);
            return await send(token).RelayedAsync();
        }
        catch (Exception cancelled) when (token.IsCancellationRequested && cancelled is not OperationCanceledException)
        {
            // an answer of the extension's, or its exit, that the client no longer wants: OmniSharp answers a cancellation RequestCancelled.
            throw new OperationCanceledException(cancelled.Message, cancelled, token);
        }
        catch (Exception lost) when (lost is SdkException or InvalidOperationException)
        {
            logger.LogWarning("🧩 {method} was not answered by {extension}: {reason}", method, Title(extension), lost.Message);
            throw new RpcErrorException(ErrorCodes.RequestFailed, error: null!, $"The extension '{Title(extension)}' did not answer '{method}': it exited.");
        }
    }

    public static string Title(IRDCoreClientApp extension) => extension.ExtensionInfo?.Title ?? "an extension";
}
