using Microsoft.Extensions.Logging;
using OmniSharp.Extensions.JsonRpc;
using OmniSharp.Extensions.JsonRpc.Server;
using RDCore.SDK;
using RDCore.SDK.Client;

namespace RDCore.LanguageServer.Runtime;

// how a client's request is forwarded to an extension, for every path that does: the answer the client gets when the extension cannot give one.
internal static class ExtensionRequests
{
    // an extension that exited, before the request or while it was answered, answers it as failed and never leaves it waiting; one that refuses it has
    // its code and its reason passed on; a request the client cancelled is cancelled, whatever its extension made of that. Waiting for the extension
    // to be ready is part of the request: what ends it is answered the same way.
    public static async Task<T> ForwardAsync<T>(IRDCoreClientApp extension, string method, ILogger logger, Func<CancellationToken, Task<T>> send,
        CancellationToken token)
    {
        try
        {
            await extension.WaitForReadyAsync(token);
            return await send(token);
        }
        catch (Exception cancelled) when (token.IsCancellationRequested && cancelled is not OperationCanceledException)
        {
            // an answer of the extension's, or its exit, that the client no longer wants: OmniSharp answers a cancellation RequestCancelled.
            throw new OperationCanceledException(cancelled.Message, cancelled, token);
        }
        catch (RequestException refused)
        {
            throw new RpcErrorException(refused.ErrorCode, error: null!, refused.Message);
        }
        catch (Exception lost) when (lost is SdkException or InvalidOperationException)
        {
            logger.LogWarning("🧩 {method} was not answered by {extension}: {reason}", method, Title(extension), lost.Message);
            throw new RpcErrorException(ErrorCodes.RequestFailed, error: null!, $"The extension '{Title(extension)}' did not answer '{method}': it exited.");
        }
    }

    public static string Title(IRDCoreClientApp extension) => extension.ExtensionInfo?.Title ?? "an extension";
}
