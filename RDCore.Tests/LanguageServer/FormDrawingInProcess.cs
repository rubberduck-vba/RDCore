using RDCore.External.Forms.RDForms;
using RDCore.LanguageServer.Designer;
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
        return Encoding.UTF8.GetString(answers.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public void Dispose()
    {
    }
}
