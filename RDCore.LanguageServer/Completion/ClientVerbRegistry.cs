using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using RDCore.SDK.Platform.Commands;

namespace RDCore.LanguageServer.Completion;

/// <summary>
/// The verbs of the client's own commands, as it registered them (<c>rdcore/session/commands</c>): what the arguments typed after one are completed by.
/// </summary>
internal sealed class ClientVerbRegistry
{
    // by every spelling of each verb: what is typed is a name or an alias.
    private readonly ConcurrentDictionary<string, VerbDescriptor> _bySpelling = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, VerbDescriptor> _byName = new(StringComparer.OrdinalIgnoreCase);

    // a verb registered again replaces the one before it, by its name and by each of its aliases.
    public int Register(IEnumerable<VerbDescriptor> verbs)
    {
        foreach (var verb in verbs)
        {
            if (_byName.TryGetValue(verb.Name, out var previous))
            {
                foreach (var spelling in previous.Aliases)
                {
                    _bySpelling.TryRemove(spelling, out _);
                }
            }

            _byName[verb.Name] = verb;
            foreach (var spelling in verb.Aliases.Prepend(verb.Name))
            {
                _bySpelling[spelling] = verb;
            }
        }

        return _byName.Count;
    }

    public bool TryGet(string name, [NotNullWhen(true)] out VerbDescriptor? verb) => _bySpelling.TryGetValue(name, out verb);
}
