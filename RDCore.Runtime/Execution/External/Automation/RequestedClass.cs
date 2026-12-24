using RDCore.External.Automation;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Runtime.Execution.External.Automation;

// the class of the object a call asks for by name (CreateObject, GetObject, New of a library's class): every name it is known by, which a rule of the
// execution policy can name it with, as the machine that makes the object resolves what the call gives. A file's path names no class.
internal readonly record struct RequestedClass(IReadOnlyList<string> Names, bool IsKnown)
{
    // no class named: a file is opened by its own.
    private static readonly RequestedClass None = new([], IsKnown: true);

    // what a prefix is read without at its end: the system finds a name with a backslash after it.
    private static readonly char[] Ignored = [' ', '\t', '\\'];

    public static RequestedClass Of(ExternalCallRequest request, IAutomationServer server)
        => (request.Obtains?.ProgId ?? request.Creates?.GetProperty(SymbolProperties.ProgId)) is { Length: > 0 } progId
            // a name no class has is compared as it is written, and the server says that nothing has it.
            ? Named(progId, server) with { IsKnown = true }
            : request.Obtains is { Source: ExternalObjectSource.File, PathName: { } path } ? OfPath(path, server) : None;

    // the class a moniker names, as the system reads its text: up to a null character, its prefix a class's name. new: and clsid: name the class after them,
    // and any other prefix is the class that reads the rest. They come before the prefixes that are registered, since they are too, and so is file:.
    private static RequestedClass OfPath(string path, IAutomationServer server)
    {
        var text = path.Split('\0', 2)[0].Trim();
        if (text.StartsWith('@') && OfMarkedPrefix(text, server) is { } marked)
        {
            return marked;
        }

        var colon = text.IndexOf(':');
        var prefix = colon < 0 ? string.Empty : text[..colon].TrimEnd(Ignored);
        if (prefix.Length < 2 || prefix.IndexOfAny(['/', '\\', '!']) >= 0)
        {
            return None;
        }

        var rest = text[(colon + 1)..].Trim();
        return prefix.ToUpperInvariant() switch
        {
            "FILE" or "HTTP" or "HTTPS" => None,
            "NEW" => Named(rest, server),
            "CLSID" => Guid.TryParse(rest.TrimEnd(':'), out var classId) ? Named(classId.ToString("B"), server) : new([], IsKnown: false),
            _ => OfPrefix(prefix, rest, server),
        };
    }

    // @name and the rest, the other way to write a prefix: the name is as long as its characters are a ProgID's. Null when no class has it: a file's name.
    private static RequestedClass? OfMarkedPrefix(string text, IAutomationServer server)
    {
        var prefix = string.Concat(text.Skip(1).TakeWhile(character => char.IsLetterOrDigit(character) || character == '.'));
        var rest = text[(prefix.Length + 1)..];
        if (prefix.Length == 0 || server.RegisteredNamesOf(prefix) is null)
        {
            return null;
        }

        return prefix.ToUpperInvariant() is "NEW" or "CLSID" ? new([], IsKnown: false) : OfPrefix(prefix, rest, server);
    }

    // the class that reads the rest, which can go on to name another: that one can't be told from the text.
    private static RequestedClass OfPrefix(string prefix, string rest, IAutomationServer server)
    {
        var reader = Named(prefix, server);
        rest = string.Concat(rest.Split(Ignored));
        return rest.Contains("new:", StringComparison.OrdinalIgnoreCase) || rest.Contains("clsid:", StringComparison.OrdinalIgnoreCase)
            ? reader with { IsKnown = false }
            : reader;
    }

    private static RequestedClass Named(string name, IAutomationServer server)
        => name.Length > 0 && server.RegisteredNamesOf(name) is { } registered ? new([name, .. registered], IsKnown: true) : new([name], IsKnown: false);
}
