using RDCore.LanguageServer.Services.Workspace;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Directives;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Workspace.Forms;
using RDCore.Symbols;
using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace RDCore.LanguageServer.Symbols;

// a module of a project, and the text its parse is of: null when that is not known, and the module may then write any name.
internal sealed record class ModuleText(ParsedModule Module, string? Text);

// which modules a change of what a project's modules declare can change the meaning of. A module refers to a declaration by writing its name, so one that writes
// none of the names that changed, nor any of a declaration made of one, means what it did. Whatever is not known to be told by a name is every module's.
internal static class AffectedModules
{
    // the modules, by name, whose code can mean something else among the modules as they are now than among those of before; null for every module.
    public static IReadOnlySet<string>? Of(IReadOnlyList<ModuleText> before, IReadOnlyList<ModuleText> now)
    {
        // two modules of one name are the workspace's to report, and are not told apart here.
        var earlier = new Dictionary<string, ParsedModule>(StringComparer.OrdinalIgnoreCase);
        if (before.Count != now.Count || !before.All(each => earlier.TryAdd(each.Module.Name, each.Module))
            || now.DistinctBy(each => each.Module.Name, StringComparer.OrdinalIgnoreCase).Count() != now.Count)
        {
            return null;
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var touched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (module, _) in now)
        {
            if (!earlier.TryGetValue(module.Name, out var was) || was.Kind != module.Kind || was.Directives != module.Directives
                || was.Parse.SyntaxTree is null || module.Parse.SyntaxTree is null)
            {
                return null;
            }

            if (!ReferenceEquals(was.Parse, module.Parse))
            {
                if (ChangedNames(was.Parse, module.Parse) is not { } changed)
                {
                    return null;
                }

                names.UnionWith(changed);
                if (changed.Count > 0)
                {
                    touched.Add(module.Name);
                }

                // what a form's designer declares is told by the form's name too: a module that writes it is loaded, whatever it does with the form.
                if (Declarations.Of(was.Parse).Controls.Overlaps(changed) || Declarations.Of(module.Parse).Controls.Overlaps(changed))
                {
                    names.Add(module.Name);
                }
            }
        }

        // a declaration made of one that changed is another declaration too: a record of a record, a constant of a constant, a function of an enumeration.
        for (var known = -1; known != names.Count;)
        {
            known = names.Count;
            foreach (var (module, _) in now)
            {
                foreach (var declaration in Declarations.Of(module.Parse).All.Where(each => each.Mentions.Overlaps(names)))
                {
                    // code reaches a default member and an enumerator without a name: x(1), For Each.
                    if (declaration.IsReachedUnnamed)
                    {
                        return null;
                    }

                    names.UnionWith(declaration.Names);
                    touched.Add(module.Name);
                }
            }
        }

        var written = names.Select(PartsOf).ToList();
        if (written.Any(parts => parts is null))
        {
            return null;
        }

        // a class says which members of an interface it lacks without writing them.
        for (var known = -1; known != touched.Count;)
        {
            known = touched.Count;
            touched.UnionWith(now.Where(each => Declarations.Of(each.Module.Parse).Interfaces.Overlaps(touched)).Select(each => each.Module.Name));
        }

        // a member CallByName calls is named when the program runs.
        touched.UnionWith(now.Where(each => each.Text is null || WordsOf(each.Text) is var words
                && (words.Contains("CallByName") || written.Any(parts => parts!.All(words.Contains))))
            .Select(each => each.Module.Name));
        return touched;
    }

    // the names whose declarations differ; null when something else a module tells the others does, or one of them is reached without its name.
    private static HashSet<string>? ChangedNames(ModuleParseResult before, ModuleParseResult now)
    {
        // which declarations of a module with directives are compiled is the host's to say, and moving one to another branch changes nothing it says. The
        // controls of a form are in no branch.
        var (was, declared) = (Declarations.Of(before), Declarations.Of(now));
        var isSame = before.PrecompilerTrivia.IsEmpty && now.PrecompilerTrivia.IsEmpty ? was.Rest == declared.Rest : CodeOf(before) == CodeOf(now);
        if (!isSame || FormOf(before) != FormOf(now))
        {
            return null;
        }

        var (left, right) = (was.ByName(), declared.ByName());
        var names = left.Keys.Union(right.Keys, StringComparer.OrdinalIgnoreCase)
            .Where(name => left.GetValueOrDefault(name) != right.GetValueOrDefault(name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return was.All.Concat(declared.All).Any(each => each.IsReachedUnnamed && each.Names.Any(names.Contains)) ? null : names;
    }

    // what the code of a module tells the others, and not its designer.
    private static string? CodeOf(ModuleParseResult parse) => ModuleSurface.Of(parse with { Designer = null })?.Declarations;

    // what a designer says a form is, which decides the members its class has besides its controls (SymbolBuilder.BuildFormMembers) and its base class. Its
    // properties and its state are read by the load of the form's own module alone.
    private static (string Name, FormDesignerKind Kind, FormControlClass Class)? FormOf(ModuleParseResult parse)
        => parse.Designer is { } designer ? (designer.Name, designer.Kind, designer.Class) : null;

    // the words of a name between its underscores: x_Changed handles an event Changed, and IFoo_Bar implements Bar. Null for a name that is not a plain word.
    private static string[]? PartsOf(string name)
        => name.All(IsOfAWord) && name.Split('_', StringSplitOptions.RemoveEmptyEntries) is { Length: > 0 } parts ? parts : null;

    private static bool IsOfAWord(char character) => character == '_' || char.IsLetterOrDigit(character);

    private static readonly ConditionalWeakTable<string, IReadOnlySet<string>> Words = [];

    // every word a text writes, in a comment or a string too, split at its underscores.
    private static IReadOnlySet<string> WordsOf(string text) => Words.GetValue(text, static text =>
    {
        var words = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var added = words.GetAlternateLookup<ReadOnlySpan<char>>();
        var start = 0;
        for (var index = 0; index <= text.Length; index++)
        {
            if (index == text.Length || !char.IsLetterOrDigit(text[index]))
            {
                if (index > start)
                {
                    added.Add(text.AsSpan(start, index - start));
                }

                start = index + 1;
            }
        }

        return words;
    });

    // a declaration of a module: the names it declares - an enumeration's or a record's members with it, since the value of one follows from another - what it
    // says, and the names it is made of.
    private sealed record class Declaration(string[] Names, string Description, FrozenSet<string> Mentions)
    {
        public bool IsReachedUnnamed { get; } = Description.Contains("UserMemId", StringComparison.OrdinalIgnoreCase);
    }

    // what a module tells the others, taken apart: its declarations, with the controls of a form, which are members of its class; and the rest - its options,
    // its attributes, its Implements, its annotations, and any node that is not known to be a declaration.
    private sealed record class Declarations(
        IReadOnlyList<Declaration> All, IReadOnlySet<string> Controls, string Rest, IReadOnlySet<string> Interfaces)
    {
        private static readonly ConditionalWeakTable<ModuleParseResult, Declarations> Kept = [];

        public static Declarations Of(ModuleParseResult parse) => Kept.GetValue(parse, Read);

        public Dictionary<string, string> ByName()
            => All.SelectMany(each => each.Names.Select(name => (Name: name, each.Description))).GroupBy(each => each.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(named => named.Key, named => string.Concat(named.Select(each => each.Description)), StringComparer.OrdinalIgnoreCase);

        private static Declarations Read(ModuleParseResult parse)
        {
            var tree = parse.SyntaxTree!;
            var all = new List<Declaration>();
            var rest = new List<SyntaxNode>();
            foreach (var node in tree.Children)
            {
                if (NamesOf(node) is not { Length: > 0 } names || names.Contains(string.Empty))
                {
                    rest.Add(node);
                    continue;
                }

                var header = HeaderOf(node);
                var description = Described(parse with { Trivia = [] }, [header]);
                all.Add(new Declaration(names, description,
                    DeclarationUsage.NamesIn(header).Concat(SaidIn.Matches(description).Select(match => match.Value)).ToFrozenSet(StringComparer.OrdinalIgnoreCase)));
            }

            // where a control is and what is set of it are not told: they are no other module's to see.
            var controls = parse.Designer?.DeclaredControls().ToList() ?? [];
            all.AddRange(controls.Select(control => new Declaration(
                [control.Name], $"Control {control.Name} {control.Class}{(control.Index is null ? "" : "()")}\n",
                new[] { control.Class.Name }.OfType<string>().ToFrozenSet(StringComparer.OrdinalIgnoreCase))));

            return new Declarations(all, controls.Select(control => control.Name).ToHashSet(StringComparer.OrdinalIgnoreCase), Described(parse, rest),
                tree.GetImplementedInterfaceNames().Select(name => name[(name.LastIndexOf('.') + 1)..]).ToHashSet(StringComparer.OrdinalIgnoreCase));
        }

        private static string Described(ModuleParseResult parse, IEnumerable<SyntaxNode> nodes)
            => ModuleSurface.Of(parse with { SyntaxTree = parse.SyntaxTree! with { Children = [.. nodes] }, PrecompilerTrivia = [], Designer = null })!.Declarations;

        private static string[] NamesOf(SyntaxNode node) => node switch
        {
            MemberDeclarationNode { MemberKind: MemberKind.Enum or MemberKind.UserDefinedType } type
                => [type.Name, .. type.Children.SelectMany(NamesOf)],
            MemberDeclarationNode member => [member.Name],
            VariableDeclarationNode variable => [variable.Name],
            ConstantDeclarationNode constant => [constant.Name],
            AttributeDirectiveNode { Binding: { } member } => [member],
            _ => [],
        };

        // a procedure without its body, which no other module sees.
        private static SyntaxNode HeaderOf(SyntaxNode node)
            => node is MemberDeclarationNode member && member.MemberKind.IsProcedure()
                ? member with
                {
                    Children = [.. member.Children.Where(child =>
                        child is not (StatementNode or VariableDeclarationNode or ConstantDeclarationNode or LineLabelNode))],
                }
                : node;

        // the words a description says a declaration with - a declared type is one of them, and no node that names it - without the kind of node that starts a
        // line and the names of its properties, which an equals sign follows. NamesIn has those of text the parser could not read.
        private static readonly Regex SaidIn = new(@"(?<![\p{L}\p{Nd}_])(?<!^)\p{L}[\p{L}\p{Nd}_]*(?![\p{L}\p{Nd}_=])",
            RegexOptions.CultureInvariant | RegexOptions.Multiline);
    }
}
