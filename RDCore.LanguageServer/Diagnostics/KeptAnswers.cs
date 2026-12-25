using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.SDK.Client;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Workspace;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace RDCore.LanguageServer.Diagnostics;

// the last answer of a provider about each module of a document at each phase, with a hash of what it was asked, so that it is not asked the same again.
// The caller keeps only the answers of a provider that answers from what it is sent and its own settings. Nothing foreign is called while the lock is held.
internal sealed class KeptAnswers
{
    // what a question is about, apart from what is in it.
    public readonly record struct Question(IRDCoreClientApp Provider, Uri Document, string Module, AnalysisPhase Phase);

    private sealed record Answer(byte[] Input, PlatformInitializeResult Incarnation, IReadOnlyList<Diagnostic> Found);

    private readonly Lock _gate = new();
    private readonly Dictionary<Uri, Dictionary<Question, Answer>> _documents = [];
    private long _epoch;

    // moves when anything is forgotten: an answer to a question asked before is not kept after.
    public long Epoch
    {
        get
        {
            lock (_gate)
            {
                return _epoch;
            }
        }
    }

    // the documents something is held of.
    public IReadOnlyList<Uri> Documents
    {
        get
        {
            lock (_gate)
            {
                return [.. _documents.Keys];
            }
        }
    }

    // a hash of the payload, as the provider is sent it, and of the project's references. The payload's string is hashed where it is, with no copy.
    public static byte[] InputOf(string payload, IReadOnlyList<RDCoreReference> references)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(MemoryMarshal.AsBytes(payload.AsSpan()));
        hash.AppendData(MemoryMarshal.AsBytes(JsonSerializer.Serialize(references, SyntaxNodeJson.Options).AsSpan()));
        return hash.GetHashAndReset();
    }

    // what was found when the same was asked of the same run of the provider.
    public IReadOnlyList<Diagnostic>? Find(Question question, byte[] input, PlatformInitializeResult incarnation)
    {
        lock (_gate)
        {
            return _documents.TryGetValue(question.Document, out var kept) && kept.TryGetValue(question, out var answer)
                && ReferenceEquals(answer.Incarnation, incarnation) && answer.Input.AsSpan().SequenceEqual(input)
                    ? answer.Found
                    : null;
        }
    }

    public void Keep(Question question, long epoch, byte[] input, PlatformInitializeResult incarnation, IReadOnlyList<Diagnostic> found)
    {
        lock (_gate)
        {
            if (epoch != _epoch)
            {
                return;
            }

            if (!_documents.TryGetValue(question.Document, out var kept))
            {
                _documents[question.Document] = kept = [];
            }

            kept[question] = new Answer(input, incarnation, found);
        }
    }

    // lets go of what is held of the modules a document no longer declares: a block that was renamed or taken out.
    public void Declares(Uri document, IReadOnlySet<string> modules)
    {
        lock (_gate)
        {
            if (_documents.TryGetValue(document, out var kept))
            {
                foreach (var gone in kept.Keys.Where(question => !modules.Contains(question.Module)).ToList())
                {
                    kept.Remove(gone);
                }
            }
        }
    }

    // lets go of what is held of a document there is no more, which takes nothing from an answer on its way about another.
    public void Drop(Uri document)
    {
        lock (_gate)
        {
            _documents.Remove(document);
        }
    }

    public void Forget(Uri? document = null)
    {
        lock (_gate)
        {
            _epoch++;
            if (document is null)
            {
                _documents.Clear();
            }
            else
            {
                _documents.Remove(document);
            }
        }
    }
}
