using RDCore.External.Forms.RDForms;
using RDCore.LanguageServer.Designer;
using System.IO.Abstractions;
using System.Text;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// The server that draws forms, in the tests' own process, headless: it makes the form anew for each request.
/// </summary>
internal sealed class FormDrawingInProcess : IFormDrawingChild
{
    public Task<string?> AskAsync(string request) => Task.FromResult<string?>(Answers(request).Single());

    /// <summary>
    /// What the server answers requests it gets one after the other, as one process does.
    /// </summary>
    public static IReadOnlyList<string> Answers(params string[] requests)
    {
        using var answers = new MemoryStream();
        using var asked = new MemoryStream(Encoding.UTF8.GetBytes(string.Concat(requests.Select(request => request + "\n"))));
        FormDrawingServer.Run(asked, answers);
        return LinesOf(answers);
    }

    /// <summary>
    /// What the server answers requests about the files of a file system, and what happens before it reads each of them.
    /// </summary>
    public static IReadOnlyList<string> Answers(IFileSystem files, params (Action? Before, string Request)[] requests)
    {
        using var answers = new MemoryStream();
        using var asked = new Requests(requests);
        FormDrawingServer.Run(asked, answers, files);
        return LinesOf(answers);
    }

    private static string[] LinesOf(MemoryStream answers)
        => Encoding.UTF8.GetString(answers.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    // one request at a time: the server reads the next only once it answered the one before.
    private sealed class Requests((Action? Before, string Request)[] requests) : MemoryStream
    {
        private int _next;

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (Position == Length && _next < requests.Length)
            {
                var (before, request) = requests[_next++];
                before?.Invoke();
                SetLength(0);
                Write(Encoding.UTF8.GetBytes(request + "\n"));
                Position = 0;
            }

            return base.Read(buffer, offset, count);
        }
    }

    public void Dispose()
    {
    }
}
