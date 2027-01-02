using Microsoft.Extensions.Logging;
using RDCore.Forms.Design;
using RDCore.SDK.Client;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Server;
using System.Collections.Concurrent;
using System.Text.Json;

namespace RDCore.LanguageServer.Designer;

// the forms as they are shown: the one process that draws them, started by the first request and again by the one that follows its end. It answers one request
// at a time; of those that wait and ask the same of a document, only the last is answered. Each goes with the folder of the document's project, where the
// pictures that a form names by their path are.
internal sealed class FormDrawing(Func<IFormDrawingChild> start, Func<Uri?, string?> projectFolderOf, ILogger<FormDrawing> logger, TimeSpan? limit = null) : IDisposable
{
    // a form is drawn in milliseconds, and the process starts in seconds: one that takes longer than this never answers.
    private readonly TimeSpan _limit = limit ?? TimeSpan.FromSeconds(30);
    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly ConcurrentDictionary<Question, long> _last = new();
    private long _requests;
    private IFormDrawingChild? _child;
    private volatile bool _disposed;

    // what a newer request replaces an older one by: the picture of a document, or where controls can go in one container of it. A client keeps the answer
    // about each container it drags over, so a question about another one replaces nothing.
    private sealed record Question(string Method, string Document, DesignerControlName? Container = null, int? Page = null);

    // the answers are null when the process could not give one. A request that a newer one replaced ends with ContentModified.
    public Task<DesignerShowResult?> DrawAsync(DesignerShowParams request, CancellationToken token)
        => AnswerAsync<DesignerShowResult>(RDCorePlatformProtocol.DesignerShow, request.Uri, request, new Question(RDCorePlatformProtocol.DesignerShow, DocumentOf(request)), token);

    public Task<DesignerDropResult?> DropAsync(DesignerDropParams request, CancellationToken token)
        => AnswerAsync<DesignerDropResult>(RDCorePlatformProtocol.DesignerDrop, request.Uri, request,
            new Question(RDCorePlatformProtocol.DesignerDrop, DocumentOf(request), request.Container, request.Page), token);

    // an edit that needs the places of the picture. Each is the user's: none replaces another.
    public Task<DesignEdit?> EditAsync(DesignerEditParams request, CancellationToken token)
        => AnswerAsync<DesignEdit>(RDCorePlatformProtocol.DesignerEdit, request.Uri, request, null, token);

    private static string DocumentOf(DesignerShowParams request) => request.Uri?.ToString() ?? string.Empty;

    private async Task<TResult?> AnswerAsync<TResult>(string method, Uri? document, object request, Question? question, CancellationToken token) where TResult : class
    {
        var number = Interlocked.Increment(ref _requests);
        if (question is not null)
        {
            _ = _last.AddOrUpdate(question, number, (_, last) => Math.Max(last, number));
        }

        try
        {
            await _turn.WaitAsync(token);
            try
            {
                if (question is not null && !(_last.TryGetValue(question, out var last) && last == number))
                {
                    throw IncomingDocumentChanges.ContentModified();
                }

                // the requests are numbered as they arrive, on the thread that reads them, which goes on to the next one here.
                await Task.Yield();
                // an answer is always read, whoever still waits for it: the next one read is the next request's.
                // JSON has no tab of its own on a line: FormDrawingServer splits the three there.
                return await AskAsync<TResult>(string.Join('\t', method, JsonSerializer.Serialize(projectFolderOf(document)),
                    JsonSerializer.Serialize(request, request.GetType(), RDCorePlatformJson.Options)));
            }
            finally
            {
                _ = _turn.Release();
            }
        }
        finally
        {
            // the last one to ask it leaves nothing behind: an older one that still waits is replaced all the same.
            if (question is not null)
            {
                _ = _last.TryRemove(new KeyValuePair<Question, long>(question, number));
            }
        }
    }

    private async Task<TResult?> AskAsync<TResult>(string request) where TResult : class
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        try
        {
            _child ??= start();
            if (await _child.AskAsync(request).WaitAsync(_limit) is { } answer)
            {
                return JsonSerializer.Deserialize<TResult>(answer, RDCorePlatformJson.Options);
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
