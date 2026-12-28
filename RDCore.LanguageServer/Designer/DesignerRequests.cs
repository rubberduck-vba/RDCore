using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using OmniSharp.Extensions.LanguageServer.Protocol.Server.Capabilities;
using RDCore.SDK.Client;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Server;
using System.Text.Json;

namespace RDCore.LanguageServer.Designer;

// rdcore/designer/*: what a form designer asks. Each request has the whole text of the form's document, and nothing is kept of it but the picture's process.
internal sealed class DesignerRequests(FormDrawing drawing, ILogger<DesignerRequests> logger)
{
    // the messages are the Protocols package's, read and written as a client that has only that package does.
    public void Configure(IRDCoreLSPHandlerConfigurationBuilder builder)
    {
        Answer<DesignerShowParams, DesignerShowResult>(RDCorePlatformProtocol.DesignerShow, ShowAsync);

        void Answer<TParams, TResult>(string method, Func<TParams, CancellationToken, Task<TResult>> handler) where TParams : new()
            => builder.WithJsonRequest(method, async (parameters, token) => JsonSerializer.SerializeToElement(
                await handler(parameters is { } sent ? sent.Deserialize<TParams>(RDCorePlatformJson.Options) ?? new() : new(), token), RDCorePlatformJson.Options));
    }

    // says in the answer to initialize which of the requests are answered.
    public static void Declare(ServerCapabilities capabilities)
    {
        capabilities.Experimental ??= new Dictionary<string, JToken>();
        capabilities.Experimental[RDCorePlatformProtocol.DesignerCapability] = JToken.Parse(
            JsonSerializer.Serialize(new DesignerServerCapability { Version = DesignerServerCapability.Preview }, RDCorePlatformJson.Options));
    }

    public async Task<DesignerShowResult> ShowAsync(DesignerShowParams request, CancellationToken token)
    {
        if (request.Scale is not (> 0 and <= 8))
        {
            logger.LogWarning("rdcore/designer/show: a form is not drawn at scale {scale}.", request.Scale);
            return new DesignerShowResult { Problem = DesignerMessages.CannotDraw };
        }

        return await drawing.DrawAsync(request, token) is not { } shown ? new DesignerShowResult { Problem = DesignerMessages.CannotDraw }
            : shown.Picture is null ? shown with { Problem = DesignerMessages.NoForm }
            : shown;
    }
}
