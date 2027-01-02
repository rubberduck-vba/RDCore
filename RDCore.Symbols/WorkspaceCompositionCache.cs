using RDCore.SDK.Model;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Workspace;

namespace RDCore.Symbols;

/// <summary>
/// The compositions of a workspace made last (<see cref="WorkspaceSymbolResolver.ComposeWithScopes"/>), reused for as long as what they are made of is the
/// same: what tooling asks of the workspace at each key - a completion list, a signature, a rename - is asked of the same modules most of the time.
/// </summary>
/// <remarks>
/// <para>
/// A composition is a function of the parses of the modules, the libraries, the resolver it falls back to and how undeclared names are declared, and nothing
/// else. It is reused when each of those is the very one it was made of: a parse is the same parse, and not one equal to it - a document's parse is
/// kept for as long as its text is (<c>ParsingClientService</c>), and so is a fragment's. A module whose text changed has another parse, and the workspace is
/// composed again.
/// </para>
/// <para>
/// A composition holds the symbols of the whole workspace: only the few made last are kept. What a composition's scope tree has resolved is true of that
/// tree, and stays with it (<see cref="ScopeTree"/>).
/// </para>
/// <para>
/// Of the compositions of a project as its modules are, only the last is kept: nothing asks again for one made before a module changed. It counts among the
/// few, and replacing it pushes out no other composition, such as one of a module with a line being typed.
/// </para>
/// </remarks>
/// <param name="capacity">How many compositions are kept: those used last.</param>
public sealed class WorkspaceCompositionCache(int capacity = WorkspaceCompositionCache.DefaultCapacity)
{
    /// <summary>
    /// How many compositions are kept unless said otherwise: a few - the module with the line being typed taken out, and with a member access put in its
    /// place, and the workspace a rename composes.
    /// </summary>
    public const int DefaultCapacity = 4;

    private readonly object _sync = new();
    private readonly LinkedList<Kept> _recent = new();

    /// <summary>How many times a composition was made, rather than reused: what tells a cache that works from one that does not.</summary>
    public int Composed { get; private set; }

    // how many compositions are kept now.
    internal int Held
    {
        get
        {
            lock (_sync)
            {
                return _recent.Count;
            }
        }
    }

    /// <summary>
    /// The composition of the workspace (<see cref="WorkspaceSymbolResolver.ComposeWithScopes"/>): the one made last of the very same modules, or a new one.
    /// </summary>
    /// <param name="workspaceRoot">The workspace.</param>
    /// <param name="modules">The modules, each with the parse it is composed of.</param>
    /// <param name="fallback">The resolver the workspace falls back to.</param>
    /// <param name="projectName">The project's name, when it is known.</param>
    /// <param name="implicitScope">Where a name that is not declared is declared.</param>
    /// <param name="libraries">The symbols of the libraries the project references.</param>
    /// <param name="documentHosts">What host document each document module is the code of, by its name.</param>
    /// <param name="directives">The directives of each assembled module, by its name, which its tree does not state.</param>
    /// <param name="is64Bit">The pointer width of the environment the workspace is composed for.</param>
    public WorkspaceComposition GetOrCompose(
        Uri workspaceRoot, IReadOnlyList<(Uri ModuleUri, ModuleType ModuleType, ModuleParseResult Parse)> modules, ISymbolResolver fallback,
        bool is64Bit, string? projectName = null, ImplicitDeclarationScope implicitScope = ImplicitDeclarationScope.Procedure,
        IReadOnlyList<Symbol>? libraries = null, IReadOnlyDictionary<string, DocClassType>? documentHosts = null,
        IReadOnlyDictionary<string, ModuleDirectives>? directives = null)
        => GetOrCompose(workspaceRoot,
            new Key(workspaceRoot.AbsoluteUri, projectName, implicitScope, fallback, libraries, modules, documentHosts, directives, is64Bit), asItIs: false);

    // the composition of the project's modules as they are, with nothing changed for a request: it takes the place of the previous such one of the same root
    // and project name. The parameters are those of GetOrCompose.
    internal WorkspaceComposition GetOrComposeAsItIs(
        Uri workspaceRoot, IReadOnlyList<(Uri ModuleUri, ModuleType ModuleType, ModuleParseResult Parse)> modules, ISymbolResolver fallback,
        bool is64Bit, string? projectName, ImplicitDeclarationScope implicitScope, IReadOnlyList<Symbol>? libraries,
        IReadOnlyDictionary<string, DocClassType>? documentHosts, IReadOnlyDictionary<string, ModuleDirectives>? directives)
        => GetOrCompose(workspaceRoot,
            new Key(workspaceRoot.AbsoluteUri, projectName, implicitScope, fallback, libraries, modules, documentHosts, directives, is64Bit), asItIs: true);

    // keeps what was made of a composition with it, in the place of what was kept before: it is let go of when the composition is. Nothing is kept of a
    // composition that is no longer here.
    internal void KeepWith(WorkspaceComposition composition, object made)
    {
        lock (_sync)
        {
            if (_recent.FirstOrDefault(kept => ReferenceEquals(kept.Composition.ScopeTree, composition.ScopeTree)) is { } found)
            {
                found.Made = made;
            }
        }
    }

    // what was kept with a composition (KeepWith) and is the one looked for; its composition is then the one used last. None when it was let go of.
    internal T? Find<T>(Func<T, bool> isSought) where T : class
    {
        lock (_sync)
        {
            for (var node = _recent.First; node is not null; node = node.Next)
            {
                if (node.Value.Made is T made && isSought(made))
                {
                    _recent.Remove(node);
                    _recent.AddFirst(node);
                    return made;
                }
            }

            return null;
        }
    }

    private WorkspaceComposition GetOrCompose(Uri workspaceRoot, Key key, bool asItIs)
    {
        lock (_sync)
        {
            for (var node = _recent.First; node is not null; node = node.Next)
            {
                if (node.Value.Key.IsMadeOfTheSame(key))
                {
                    _recent.Remove(node);
                    KeepFirst(node, asItIs);
                    return node.Value.Composition;
                }
            }
        }

        // a workspace is composed outside the lock: two requests that miss compose it each, and the one stored last is kept.
        var composition = WorkspaceSymbolResolver.ComposeWithScopes(workspaceRoot, key.Modules, key.Fallback, key.Is64Bit, key.ProjectName,
            key.ImplicitScope, key.Libraries, key.DocumentHosts, key.Directives);
        lock (_sync)
        {
            Composed++;
            KeepFirst(new LinkedListNode<Kept>(new Kept(key, composition)), asItIs);
            while (_recent.Count > Math.Max(1, capacity))
            {
                _recent.RemoveLast();
            }
        }

        return composition;
    }

    // puts a node that is not in the list at its head, under the lock. With asItIs, the previous composition of the same project as it is is removed first,
    // which frees its place before the list is cut to its capacity.
    private void KeepFirst(LinkedListNode<Kept> node, bool asItIs)
    {
        if (asItIs)
        {
            for (var other = _recent.First; other is not null;)
            {
                var next = other.Next;
                if (other.Value.IsAsItIs && other.Value.Key.IsOfTheSameProject(node.Value.Key))
                {
                    _recent.Remove(other);
                }

                other = next;
            }

            node.Value.IsAsItIs = true;
        }

        _recent.AddFirst(node);
    }

    // a composition that is kept, and whether it was asked for as its project as it is.
    private sealed class Kept(Key key, WorkspaceComposition composition)
    {
        public Key Key { get; } = key;

        public WorkspaceComposition Composition { get; } = composition;

        public bool IsAsItIs { get; set; }

        public object? Made { get; set; }
    }

    // what a composition is made of; the parses, the libraries and the resolver are compared as the objects they are.
    private sealed record class Key(
        string Root, string? ProjectName, ImplicitDeclarationScope ImplicitScope, ISymbolResolver Fallback, IReadOnlyList<Symbol>? Libraries,
        IReadOnlyList<(Uri ModuleUri, ModuleType ModuleType, ModuleParseResult Parse)> Modules, IReadOnlyDictionary<string, DocClassType>? DocumentHosts,
        IReadOnlyDictionary<string, ModuleDirectives>? Directives, bool Is64Bit)
    {
        public bool IsOfTheSameProject(Key other) => Root == other.Root && ProjectName == other.ProjectName;

        public bool IsMadeOfTheSame(Key other)
        {
            if (Root != other.Root || Is64Bit != other.Is64Bit || ProjectName != other.ProjectName || ImplicitScope != other.ImplicitScope
                || !ReferenceEquals(Fallback, other.Fallback) || !ReferenceEquals(Libraries, other.Libraries) || Modules.Count != other.Modules.Count
                || !SameHosts(DocumentHosts, other.DocumentHosts) || !SameDirectives(Directives, other.Directives))
            {
                return false;
            }

            for (var index = 0; index < Modules.Count; index++)
            {
                var (uri, type, parse) = Modules[index];
                var (otherUri, otherType, otherParse) = other.Modules[index];
                if (type != otherType || !ReferenceEquals(parse, otherParse) || uri.AbsoluteUri != otherUri.AbsoluteUri)
                {
                    return false;
                }
            }

            return true;
        }

        // the hosts are compared by what they say: each request builds its own.
        private static bool SameHosts(IReadOnlyDictionary<string, DocClassType>? hosts, IReadOnlyDictionary<string, DocClassType>? other)
            => (hosts?.Count ?? 0) == (other?.Count ?? 0)
                && (hosts ?? new Dictionary<string, DocClassType>()).All(entry => other is not null && other.TryGetValue(entry.Key, out var super) && super == entry.Value);

        // the directives too: each request assembles its own.
        private static bool SameDirectives(IReadOnlyDictionary<string, ModuleDirectives>? directives, IReadOnlyDictionary<string, ModuleDirectives>? other)
            => (directives?.Count ?? 0) == (other?.Count ?? 0)
                && (directives ?? new Dictionary<string, ModuleDirectives>()).All(entry => other is not null && other.TryGetValue(entry.Key, out var stated)
                    && stated == entry.Value);
    }
}
