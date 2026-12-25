using Antlr4.Runtime;
using RDCore.Parsing.Syntax;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Source;
using System.Collections.Immutable;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Parsing;

/// <summary>
/// The structure of the blocks of a module's procedures - <c>For</c>/<c>Next</c>, <c>Do</c>/<c>Loop</c>, block <c>If</c>/<c>End If</c>,
/// <c>Select Case</c>/<c>End Select</c>, <c>With</c>/<c>End With</c> - and the first statement that does not fit it, as MS-VBA reports it (Excel-verified):
/// <c>Next without For</c>, <c>Block If without End If</c>, and so on.
/// </summary>
/// <remarks>
/// The grammar refuses a module whose blocks do not match, at whatever token it can no longer parse - often the end of the procedure - and with what it
/// expected instead, which says little of what is wrong. This reads the statements that open and close blocks, one procedure at a time, and says which
/// one has nothing to close or is not closed. What it does not know MS-VBA's message for (an unclosed <c>While</c>) it leaves to the grammar's error.
/// </remarks>
internal static class BlockStructureScanner
{
    private enum Block { For, Do, While, If, Select, With }

    /// <summary>
    /// What a block error does to the grammar's errors of its statement.
    /// </summary>
    public enum GrammarError
    {
        /// <summary>
        /// The block error replaces them.
        /// </summary>
        Replaced,

        /// <summary>
        /// A block not closed: where the grammar cannot read the header of a block open there, or a line after it in the procedure, its error at the first such
        /// line stays and the block error is not reported.
        /// </summary>
        GivesWayToALineThatCannotBeRead,

        /// <summary>
        /// The block error is reported where MS-VBA marks the grammar's error.
        /// </summary>
        GivesItsPlace,
    }

    /// <summary>
    /// A block error, with the extent of its statement: its first token, the end of its last one, and the token that ends it (a line end or a colon).
    /// </summary>
    public readonly record struct BlockError(
        VBSyntaxErrorInfo Error, GrammarError Grammar, SourcePosition Start, SourcePosition End, SourcePosition Terminator)
    {
        /// <summary>
        /// Of a block not closed: where the outermost block open with it starts.
        /// </summary>
        public SourcePosition OutermostStart { get; init; }

        /// <summary>
        /// Of a block not closed: where the statement that ends its procedure starts.
        /// </summary>
        public SourcePosition ProcedureEnd { get; init; }
    }

    private readonly record struct Statement(List<IToken> Tokens, bool Modified, IToken? Terminator);

    /// <summary>
    /// The block-structure errors of a module: one, at most, for each procedure - the first statement that does not fit, as MS-VBA stops at it.
    /// </summary>
    /// <param name="uri">The module.</param>
    /// <param name="source">Its source, as it is parsed.</param>
    /// <param name="anchorOffset">Where the source starts in the document.</param>
    public static ImmutableArray<BlockError> Scan(Uri uri, string source, SourcePosition anchorOffset)
    {
        var lexer = new VBALexer(new AntlrInputStream(source));
        lexer.RemoveErrorListeners();
        var errors = ImmutableArray.CreateBuilder<BlockError>();
        var open = new Stack<(Block Block, Statement At)>();
        var broken = false;
        var module = new ModuleLevel();

        foreach (var read in Statements(lexer.GetAllTokens()))
        {
            var statement = read.Tokens;
            var first = statement[0];
            switch (first.Type)
            {
                // outside a procedure, Property with no Get, Let or Set (which the lexer reads as a name) is the header of a procedure the grammar cannot read
                // (a syntax error), and the End Property after it ends that procedure.
                case VBALexer.SUB or VBALexer.FUNCTION or VBALexer.PROPERTY_GET or VBALexer.PROPERTY_LET or VBALexer.PROPERTY_SET:
                case VBALexer.IDENTIFIER when !module.InProcedure && string.Equals(first.Text, "Property", StringComparison.OrdinalIgnoreCase):
                    open.Clear();
                    broken = false;
                    module.Enter(first.Type);
                    continue;
                case VBALexer.END_SUB or VBALexer.END_FUNCTION or VBALexer.END_PROPERTY:
                    if (!broken && open.Count > 0 && Unclosed(open.Peek().Block) is { } unclosed)
                    {
                        errors.Add(Error(uri, open.Peek().At, unclosed, GrammarError.GivesWayToALineThatCannotBeRead, anchorOffset) with
                        {
                            OutermostStart = StartOf(open.Last().At.Tokens[0], anchorOffset),
                            ProcedureEnd = StartOf(first, anchorOffset),
                        });
                    }
                    else if (!broken && open.Count == 0 && first.Type == VBALexer.END_FUNCTION && module is { InProcedure: true, Opener: VBALexer.SUB })
                    {
                        errors.Add(Error(uri, read, VBCompileErrorId.ExpectedEndSub, GrammarError.GivesItsPlace, anchorOffset));
                    }

                    open.Clear();
                    broken = false;
                    module.Leave();
                    continue;
            }

            if (!module.InProcedure)
            {
                if (module.Refuses(statement, read.Modified) is { } refused)
                {
                    errors.Add(Error(uri, read, refused, GrammarError.Replaced, anchorOffset));
                }

                continue;
            }

            // a statement written with a modifier is a declaration (Static x As Long), which opens and closes no block: Static For As Long is no For, and is
            // the grammar's error.
            if (broken || read.Modified)
            {
                continue;
            }

            var mismatch = first.Type switch
            {
                VBALexer.FOR => Open(open, Block.For, read),
                VBALexer.DO => Open(open, Block.Do, read),
                VBALexer.WHILE => Open(open, Block.While, read),
                VBALexer.SELECT => Open(open, Block.Select, read),
                VBALexer.WITH => Open(open, Block.With, read),
                VBALexer.IF when statement[^1].Type == VBALexer.THEN => Open(open, Block.If, read),
                // Next 1 with no For open is the grammar's error, a line MS-VBA cannot read.
                VBALexer.NEXT when open.Count == 0 && statement is [_, { Type: VBALexer.INTEGERLITERAL }] => new Fits(null),
                VBALexer.NEXT => CloseLoops(open, statement),
                VBALexer.LOOP => Close(open, Block.Do, VBCompileErrorId.LoopWithoutDo),
                VBALexer.WEND => Close(open, Block.While, VBCompileErrorId.WendWithoutWhile),
                VBALexer.END_IF => Close(open, Block.If, VBCompileErrorId.EndIfWithoutBlockIf),
                VBALexer.END_SELECT => Close(open, Block.Select, VBCompileErrorId.EndSelectWithoutSelectCase),
                VBALexer.END_WITH => Close(open, Block.With, VBCompileErrorId.EndWithWithoutWith),
                VBALexer.ELSE => Within(open, Block.If, VBCompileErrorId.ElseWithoutIf),
                // ElseIf <condition> Then with no If anywhere around it; a malformed ElseIf is the grammar's.
                VBALexer.ELSEIF when statement.Count > 2 && statement[^1].Type == VBALexer.THEN && open.All(block => block.Block != Block.If)
                    => new Fits(VBCompileErrorId.ElseWithoutIf, GrammarError.GivesItsPlace),
                VBALexer.ELSEIF => Within(open, Block.If, null),
                VBALexer.CASE => Within(open, Block.Select, VBCompileErrorId.CaseWithoutSelectCase),
                _ => Fits.Yes,
            };

            if (!ReferenceEquals(mismatch, Fits.Yes))
            {
                broken = true;
                if (mismatch.Id is { } id)
                {
                    errors.Add(Error(uri, read, id, mismatch.Grammar, anchorOffset));
                }
            }
        }

        return errors.ToImmutable();
    }

    // what is written outside the procedures of a module (MS-VBAL §5.1): declarations, before the first procedure - a statement that runs there is "Invalid
    // outside procedure", and anything but a procedure after one is "Only comments may appear after End Sub, End Function, or End Property" (MS-VBA, Excel-
    // verified). A class module's header, its attributes and the members of a Type or an Enum are none of these. One error for each stretch of statements
    // that are refused, as the grammar can tell nothing apart in it.
    private sealed class ModuleLevel
    {
        private bool _afterProcedure;
        private bool _inHeader;
        private bool _inTypeOrEnum;
        private bool _refused;

        public bool InProcedure { get; private set; }

        // the keyword the header of the procedure the module is in begins with.
        public int Opener { get; private set; }

        public void Enter(int opener)
        {
            InProcedure = true;
            Opener = opener;
            _refused = false;
        }

        public void Leave()
        {
            InProcedure = false;
            _afterProcedure = true;
        }

        public VBCompileErrorId? Refuses(List<IToken> statement, bool modified)
        {
            var first = statement[0].Type;
            if (_inHeader)
            {
                _inHeader = !(first == VBALexer.END && statement.Count == 1);
                return null;
            }

            if (_inTypeOrEnum)
            {
                _inTypeOrEnum = first is not (VBALexer.END_TYPE or VBALexer.END_ENUM);
                return null;
            }

            if (first is VBALexer.VERSION or VBALexer.ATTRIBUTE)
            {
                return null;
            }

            if (first == VBALexer.BEGIN)
            {
                _inHeader = true;
                return null;
            }

            _inTypeOrEnum = first is VBALexer.TYPE or VBALexer.ENUM;
            var refused = _afterProcedure ? VBCompileErrorId.OnlyCommentsAfterEndProcedure
                // Option alone is the grammar's error, which says what it expected.
                : modified || IsDeclaration(first) || first == VBALexer.OPTION && statement.Count == 1 ? (VBCompileErrorId?)null
                : VBCompileErrorId.InvalidOutsideProcedure;
            if (refused is null)
            {
                _refused = false;
                return null;
            }

            var firstOfStretch = !_refused;
            _refused = true;
            return firstOfStretch ? refused : null;
        }

        private static bool IsDeclaration(int token) => token is VBALexer.DIM or VBALexer.CONST or VBALexer.DECLARE or VBALexer.TYPE or VBALexer.ENUM
            or VBALexer.EVENT or VBALexer.IMPLEMENTS or VBALexer.OPTION_BASE or VBALexer.OPTION_EXPLICIT or VBALexer.OPTION_COMPARE
            or VBALexer.OPTION_PRIVATE_MODULE or VBALexer.DEFBOOL or VBALexer.DEFBYTE or VBALexer.DEFDATE or VBALexer.DEFDBL or VBALexer.DEFCUR
            or VBALexer.DEFINT or VBALexer.DEFLNG or VBALexer.DEFLNGLNG or VBALexer.DEFLNGPTR or VBALexer.DEFOBJ or VBALexer.DEFSNG or VBALexer.DEFSTR
            or VBALexer.DEFVAR;
    }

    // whether a statement fits the blocks open around it; when it does not, MS-VBA's error for it, if it is one this knows.
    private sealed record class Fits(VBCompileErrorId? Id, GrammarError Grammar = GrammarError.Replaced)
    {
        public static readonly Fits Yes = new((VBCompileErrorId?)null);
    }

    private static Fits Open(Stack<(Block, Statement)> open, Block block, Statement statement)
    {
        open.Push((block, statement));
        return Fits.Yes;
    }

    private static Fits Close(Stack<(Block Block, Statement)> open, Block block, VBCompileErrorId? error)
    {
        if (open.Count > 0 && open.Peek().Block == block)
        {
            open.Pop();
            return Fits.Yes;
        }

        return new Fits(error);
    }

    private static Fits Within(Stack<(Block Block, Statement)> open, Block block, VBCompileErrorId? error)
        => open.Count > 0 && open.Peek().Block == block ? Fits.Yes : new Fits(error);

    // `Next` closes one For loop, and `Next j, i` one for each variable it names.
    private static Fits CloseLoops(Stack<(Block Block, Statement)> open, List<IToken> statement)
    {
        var loops = 1 + statement.Count(token => token.Type == VBALexer.COMMA);
        for (var loop = 0; loop < loops; loop++)
        {
            if (Close(open, Block.For, VBCompileErrorId.NextWithoutFor) is { Id: not null } mismatch)
            {
                return mismatch;
            }
        }

        return Fits.Yes;
    }

    // what a block still open at the end of its procedure is reported as; null for one whose message is not known.
    private static VBCompileErrorId? Unclosed(Block block) => block switch
    {
        Block.For => VBCompileErrorId.ForWithoutNext,
        Block.Do => VBCompileErrorId.DoWithoutLoop,
        Block.If => VBCompileErrorId.BlockIfWithoutEndIf,
        Block.Select => VBCompileErrorId.SelectCaseWithoutEndSelect,
        Block.With => VBCompileErrorId.ExpectedEndWith,
        _ => null,
    };

    private static SourcePosition StartOf(IToken token, SourcePosition anchorOffset)
        => new SourcePosition(token.Line - 1, token.Column).AnchoredAt(anchorOffset);

    private static BlockError Error(Uri uri, Statement statement, VBCompileErrorId id, GrammarError grammar, SourcePosition anchorOffset)
    {
        var first = statement.Tokens[0];
        var last = statement.Tokens[^1];
        var start = StartOf(first, anchorOffset);
        var end = PositionOf(last.Line, last.Column + last.Text.Length);
        var terminator = statement.Terminator is { } ending ? PositionOf(ending.Line, ending.Column) : end;
        var error = VBSyntaxErrorInfo.For(id, new SourceLocation(uri, new SourceRange(start, start)), first.Text);
        return new BlockError(error, grammar, start, end, terminator);

        SourcePosition PositionOf(int line, int column) => new SourcePosition(line - 1, column).AnchoredAt(anchorOffset);
    }

    // the statements of the source, each as its significant tokens: a statement ends at the end of its line or at a colon. A comment is not one, a line
    // number or a label before a statement is not part of it, and a single-line If - with the statements after its Then - is one statement. The modifiers
    // a declaration is written with (Public, Private...) are not what it declares, and are said apart: a statement that has them is a declaration.
    private static IEnumerable<Statement> Statements(IList<IToken> tokens)
    {
        var statement = new List<IToken>();
        var modified = false;
        var inComment = false;
        var inSingleLineIf = false;
        foreach (var token in tokens)
        {
            switch (token.Type)
            {
                case VBALexer.NEWLINE:
                    inComment = false;
                    inSingleLineIf = false;
                    if (statement.Count > 0)
                    {
                        yield return new(statement, modified, token);
                    }

                    statement = [];
                    modified = false;
                    continue;
                case VBALexer.WS or VBALexer.LINE_CONTINUATION:
                    continue;
            }

            if (inComment)
            {
                continue;
            }

            if (token.Type == VBALexer.SINGLEQUOTE || token.Type == VBALexer.REM && statement.Count == 0)
            {
                inComment = true;
                continue;
            }

            if (token.Type == VBALexer.COLON && !inSingleLineIf)
            {
                if (statement.Count > 0)
                {
                    yield return new(statement, modified, token);
                }

                statement = [];
                modified = false;
                continue;
            }

            // a line number before the statement.
            if (statement.Count == 0 && token.Type == VBALexer.INTEGERLITERAL)
            {
                continue;
            }

            // what follows the Then of a single-line If is the If's, to the end of the line.
            if (token.Type == VBALexer.THEN && statement.Count > 0 && statement[0].Type == VBALexer.IF)
            {
                statement.Add(token);
                inSingleLineIf = true;
                continue;
            }

            if (inSingleLineIf)
            {
                // the If is single-line: a token after its Then makes it so, and the statement is no block If.
                if (statement[^1].Type == VBALexer.THEN)
                {
                    statement.Add(token);
                }

                continue;
            }

            if (statement.Count == 0 && token.Type is VBALexer.PUBLIC or VBALexer.PRIVATE or VBALexer.FRIEND or VBALexer.STATIC or VBALexer.GLOBAL)
            {
                modified = true;
                continue;
            }

            statement.Add(token);
        }

        if (statement.Count > 0)
        {
            yield return new(statement, modified, null);
        }
    }
}
