using Microsoft.Extensions.Logging;
using RDCore.SDK.Client;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Server;
using System.Collections.Concurrent;
using System.Text.Json;

namespace RDCore.LanguageServer.Designer;

// the pictures of the forms: the one process that draws them, started by the first request and again by the one that follows its end. It draws one form at a
// time; of the requests that wait, only the last of each document is drawn.
internal sealed class FormDrawing(Func<IFormDrawingChild> start, ILogger<FormDrawing> logger, TimeSpan? limit = null) : IDisposable
{
    // a form is drawn in milliseconds, and the process starts in seconds: one that takes longer than this never answers.
    private readonly TimeSpan _limit = limit ?? TimeSpan.FromSeconds(30);
    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly ConcurrentDictionary<string, long> _last = new(StringComparer.Ordinal);
    private long _requests;
    private IFormDrawingChild? _child;
    private volatile bool _disposed;

    // the picture, or null when the form could not be drawn. A request that a newer one of its document replaced ends with ContentModified; one that is
    // not replaced, which an edit needs, replaces none either.
    public async Task<DesignerShowResult?> DrawAsync(DesignerShowParams request, CancellationToken token, bool isReplaced = true)
    {
        var document = request.Uri?.ToString() ?? string.Empty;
        var number = Interlocked.Increment(ref _requests);
        if (isReplaced)
        {
            _ = _last.AddOrUpdate(document, number, (_, last) => Math.Max(last, number));
        }

        await _turn.WaitAsync(token);
        try
        {
            if (isReplaced && _last[document] != number)
            {
                throw IncomingDocumentChanges.ContentModified();
            }

            // an answer is always read, whoever still waits for it: the next one read is the next request's.
            return await AskAsync(JsonSerializer.Serialize(request, request.GetType(), RDCorePlatformJson.Options));
        }
        finally
        {
            _ = _turn.Release();
        }
    }

    private async Task<DesignerShowResult?> AskAsync(string request)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        try
        {
            _child ??= start();
            if (await _child.AskAsync(request).WaitAsync(_limit) is { } answer)
            {
                return JsonSerializer.Deserialize<DesignerShowResult>(answer, RDCorePlatformJson.Options);
            }

            logger.LogError("The process that draws forms ended before it answered.");
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "The process that draws forms did not answer.");
        }

        _child?.Dispose();
        _child = null;
        return null;
    }

    public void Dispose()
    {
        _disposed = true;
        _child?.Dispose();
    }
}
