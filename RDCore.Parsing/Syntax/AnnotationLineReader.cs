using Antlr4.Runtime;
using Antlr4.Runtime.Misc;
using Antlr4.Runtime.Tree;

namespace RDCore.Parsing.Syntax;

/// <summary>
/// Reads the annotations of a comment (<strong>RD-VBAL §3.0.1.1</strong>): the longest run of the comment's first tokens that is an annotation list, read by
/// a parse of its own that starts at the grammar's <c>annotationLine</c> rule. The tokens after that run are the rest of the comment, whatever they are:
/// <c>'@Authorize "Admins" admins only</c> is the annotation <c>@Authorize "Admins"</c>, and the comment <c>admins only</c>.
/// </summary>
/// <remarks>
/// No rule of a module reads an annotation list: one that did would have to take any token after an expression, and the module's SLL prediction would then
/// end every expression before any token, which changes how invalid statements are recovered.
/// </remarks>
internal static class AnnotationLineReader
{
    /// <summary>
    /// The annotation list a comment begins with, or none when the comment writes none.
    /// </summary>
    /// <param name="comment">The comment, from its <c>'</c>, as the module's grammar read it.</param>
    /// <param name="ruleDepthCeiling">How many rules the parse may be inside at once: the module parser's own (<see cref="StackDepthGuardListener"/>).</param>
    public static VBAParser.AnnotationListContext? Read(VBAParser.CommentContext comment, int ruleDepthCeiling)
    {
        t_parses = 0;
        if (comment.commentBody() is not { ChildCount: > 0 } body || body.GetChild(0) is not ITerminalNode { Symbol.Type: VBAParser.AT })
        {
            return null;
        }

        // the module's tokens, as tokens a stream can't number: a stream numbers each token it reads that it can, and the module's tokens keep the numbers the
        // module's own stream gave them, which the walk tells them apart by.
        var tokens = Tokens(comment).Select(token => (IToken)new ModuleToken(token)).ToList();

        // the parentheses still open after each run of the tokens, and its @s. An annotation's own parenthesis may be left open ('@A("x"), but an argument's
        // never is, and each annotation has an @: a run that leaves more open than it has @s, or closes one it didn't open, is not an annotation list.
        var open = new int[tokens.Count + 1];
        var ats = new int[tokens.Count + 1];
        for (var i = 0; i < tokens.Count; i++)
        {
            open[i + 1] = open[i] + tokens[i].Type switch { VBAParser.LPAREN => 1, VBAParser.RPAREN => -1, _ => 0 };
            ats[i + 1] = ats[i] + (tokens[i].Type == VBAParser.AT ? 1 : 0);
        }

        // the longest run first. A parse that fails looked at no token past the furthest one it read, and fails the same way on any longer run of them: the
        // next run to try ends before that token.
        var end = tokens.Count;
        while (end >= MinimumLength)
        {
            if (open[end] < 0 || open[end] > ats[end])
            {
                end--;
                continue;
            }

            t_parses++;
            var stream = new FurthestReadTokenStream(new ListTokenSource(tokens.GetRange(0, end)));
            var parser = new VBAParser(stream) { ErrorHandler = new BailErrorStrategy() };
            parser.RemoveErrorListeners();
            // an argument nested past the ceiling is as deep as the module's parse reads, which stops the parse of the module as the module's own grammar did.
            parser.AddParseListener(new StackDepthGuardListener(ruleDepthCeiling));
            try
            {
                return parser.annotationLine().annotationList();
            }
            catch (ParseCanceledException)
            {
                end = Math.Min(end - 1, stream.Furthest);
            }
        }

        return null;
    }

    // ' @ and a name.
    private const int MinimumLength = 3;

    [ThreadStatic]
    private static int t_parses;

    /// <summary>
    /// How many runs of its tokens the last comment this thread read was parsed as: what a guard of the reader's work counts, where a clock would count the
    /// machine.
    /// </summary>
    internal static int ParsesOfLastRead => t_parses;

    // the comment's tokens, its ' first: a token the module's parse made up to recover from an error is none of them.
    private static IEnumerable<IToken> Tokens(IParseTree node) => node switch
    {
        ITerminalNode { Symbol: { TokenIndex: >= 0 } token } => [token],
        ITerminalNode => [],
        _ => Enumerable.Range(0, node.ChildCount).SelectMany(i => Tokens(node.GetChild(i))),
    };

    // a token of the module, which no stream numbers again.
    private sealed class ModuleToken(IToken token) : IToken
    {
        public string Text => token.Text;
        public int Type => token.Type;
        public int Line => token.Line;
        public int Column => token.Column;
        public int Channel => token.Channel;
        public int TokenIndex => token.TokenIndex;
        public int StartIndex => token.StartIndex;
        public int StopIndex => token.StopIndex;
        public ITokenSource TokenSource => token.TokenSource;
        public ICharStream InputStream => token.InputStream;
        public override string ToString() => token.ToString() ?? string.Empty;
    }

    // a token stream that knows the furthest token the parser has looked at.
    private sealed class FurthestReadTokenStream(ITokenSource source) : CommonTokenStream(source)
    {
        public int Furthest { get; private set; } = -1;

        // after the look: the stream knows where it is once it has read its first token. Every token of a comment is on the default channel, so the token k
        // ahead is k - 1 after the current one.
        public override int La(int i)
        {
            var type = base.La(i);
            Read(i);
            return type;
        }

        public override IToken Lt(int k)
        {
            var token = base.Lt(k);
            Read(k);
            return token;
        }

        private void Read(int ahead)
        {
            if (ahead > 0)
            {
                Furthest = Math.Max(Furthest, Index + ahead - 1);
            }
        }
    }
}
