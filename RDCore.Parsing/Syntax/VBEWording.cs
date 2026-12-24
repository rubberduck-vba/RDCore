using Antlr4.Runtime;
using Antlr4.Runtime.Atn;
using Antlr4.Runtime.Misc;
using RDCore.SDK.Model.Source;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.SDK.Model.Errors;

namespace RDCore.Parsing.Syntax;

/// <summary>
/// What MS-VBA says of a syntax error the grammar reports, and where it puts the caret (RD-VBAL §2.6.1): in the body of a procedure, or in the header of a
/// procedure after another, <c>Syntax error</c>, over the whole line; in a declaration of the module or the header of its first procedure,
/// <c>Expected: …</c>, at the token where what it expects is missing.
/// </summary>
/// <remarks>
/// MS-VBA compiles the module from its first procedure on, line by line, and says of a line it cannot read only that it is a syntax error: from the start of
/// the line, its indentation, label or line number, to its last character, its comment and the lines it continues on included. The declarations of the
/// module and the header of its first procedure it reads token by token, and says what it expected where it found something else: an identifier, a type
/// name, an expression, the end of the statement, and so on. Where the grammar does not tell which of those it expected, the error is
/// <c>Syntax error</c> at the token. A few lines MS-VBA words by what the line is (<c>OfTheLine</c>).
/// </remarks>
internal static class VBEWording
{
    /// <summary>
    /// What MS-VBA says of the syntax error the parse found at a token, and where, in the coordinates of the parse's own text.
    /// </summary>
    /// <param name="parser">The parser that found the error, as it is when it reports it.</param>
    /// <param name="offending">The token the parse failed at.</param>
    /// <param name="exception">The exception the parse raised for the error, if it raised one.</param>
    /// <param name="afterAProcedure">Whether the text parsed is of the module after one of its procedures, a part of it parsed on its own.</param>
    /// <returns>The range MS-VBA marks, its message, and the error's id when MS-VBA's message is not that of a syntax error.</returns>
    public static (SourcePosition Start, SourcePosition End, string Message, VBCompileErrorId? Id) Of(Parser parser, IToken offending,
        RecognitionException? exception, bool afterAProcedure)
    {
        var tokens = (ITokenStream)parser.InputStream;
        var context = exception?.Context as ParserRuleContext ?? parser.Context;
        if (OfTheLine(tokens, context, offending, afterAProcedure) is { } said)
        {
            return said;
        }

        if (afterAProcedure || ReadLineByLine(context, offending))
        {
            var (start, end) = LineOf(tokens, offending);
            return (start, end, Exceptions.VBCompileError_SyntaxError_Verbose, null);
        }

        var at = new SourcePosition(offending.Line - 1, offending.Column);
        var to = EndsAStatement(offending.Type) ? at : EndOf(offending);
        return (at, to, Expected(parser, tokens, offending, context, exception) ?? Exceptions.VBCompileError_SyntaxError_Verbose, null);
    }

    /// <summary>
    /// Whether MS-VBA words the line of a token by what the line is, and says nothing else of it: in <c>Dim As Long</c>, <c>As</c> is not the name of a
    /// variable.
    /// </summary>
    public static bool IsWordedByItsLine(ITokenStream tokens, RuleContext context, IToken offending, bool afterAProcedure)
        => OfTheLine(tokens, context, offending, afterAProcedure) is not null;

    // the lines MS-VBA says more of than a syntax error, or what it expected, by what the whole line is (recorded in Excel); none for any other.
    private static (SourcePosition Start, SourcePosition End, string Message, VBCompileErrorId? Id)? OfTheLine(ITokenStream tokens, RuleContext? context,
        IToken offending, bool afterAProcedure)
    {
        switch (StatementOf(tokens, offending))
        {
            // Dim As Long: MS-VBA marks the line with its end.
            case [{ Type: VBALexer.DIM }, { Type: VBALexer.AS }, _, ..] when ReadLineByLine(context, offending):
                var (start, end) = LineOf(tokens, offending);
                return Told(VBCompileErrorId.StatementInvalidOutsideTypeBlock, start, WithItsLineEnd(tokens, offending, end));
            // a name alone in a Type, a number alone in an Enum.
            case [{ Type: VBALexer.IDENTIFIER } name] when IsALineOf<VBAParser.UdtDeclarationContext>(context, name):
                return Told(VBCompileErrorId.StatementInvalidInsideTypeBlock, new(name.Line - 1, name.Column), EndOf(name));
            case [{ Type: VBALexer.INTEGERLITERAL } number] when IsALineOf<VBAParser.EnumerationStmtContext>(context, number):
                return Told(VBCompileErrorId.InvalidInsideEnum, new(number.Line - 1, number.Column), EndOf(number));
            case [{ Type: VBALexer.OPTION } option] when !afterAProcedure && !ReadLineByLine(context, offending):
                return (EndOf(option), EndOf(option), Exceptions.VBCompileError_ExpectedBaseOrCompareOrExplicitOrPrivate_Verbose, null);
            default:
                return null;
        }

        static (SourcePosition, SourcePosition, string, VBCompileErrorId?) Told(VBCompileErrorId id, SourcePosition from, SourcePosition to)
            => (from, to, VBCompileErrorInfo.GetErrorString(id), id);
    }

    // the significant tokens of the statement the parse failed in, which the offending token may be the end of.
    private static List<IToken> StatementOf(ITokenStream tokens, IToken offending)
    {
        var at = offending.TokenIndex >= 0 ? offending.TokenIndex : tokens.Index;
        if (EndsAStatement(tokens.Get(at).Type))
        {
            at--;
        }

        // back to the line end or the colon before it, not to a comment's quote: the words of a comment are not a statement.
        while (at > 0 && tokens.Get(at - 1).Type is not (VBALexer.NEWLINE or VBALexer.COLON))
        {
            at--;
        }

        var statement = new List<IToken>();
        for (; at >= 0 && at < tokens.Size && !EndsAStatement(tokens.Get(at).Type); at++)
        {
            if (tokens.Get(at).Type is not (VBALexer.WS or VBALexer.LINE_CONTINUATION))
            {
                statement.Add(tokens.Get(at));
            }
        }

        return statement;
    }

    // whether the token is on a line of the block the rule reads, after the line its declaration begins on.
    private static bool IsALineOf<TBlock>(RuleContext? context, IToken token)
        where TBlock : ParserRuleContext
    {
        for (; context is not null; context = context.Parent)
        {
            if (context is TBlock block)
            {
                return token.Line > block.Start.Line;
            }
        }

        return false;
    }

    // the start of the line after the one the token is on; the end given when the text ends with that line.
    private static SourcePosition WithItsLineEnd(ITokenStream tokens, IToken offending, SourcePosition end)
    {
        for (var at = offending.TokenIndex; at >= 0 && at < tokens.Size; at++)
        {
            if (tokens.Get(at) is { Type: VBALexer.NEWLINE } lineEnd)
            {
                return new SourcePosition(lineEnd.Line, 0);
            }
        }

        return end;
    }

    /// <summary>
    /// What MS-VBA says of a name the grammar reads in a procedure's header where MS-VBA expects an identifier, and where: <c>Expected: identifier</c> over
    /// the name in the header of the module's first procedure, <c>Syntax error</c> over the whole line in the header of a procedure after another.
    /// </summary>
    /// <param name="tokens">The tokens of the parse.</param>
    /// <param name="name">The name, in the parse's tree.</param>
    /// <param name="afterAProcedure">Whether the text parsed is of the module after one of its procedures, a part of it parsed on its own.</param>
    /// <returns>The range MS-VBA marks, in the coordinates of the parse's own text, and its message.</returns>
    public static (SourcePosition Start, SourcePosition End, string Message) OfAName(ITokenStream tokens, ParserRuleContext name, bool afterAProcedure)
        => OfAName(tokens, name, name.Start, name.Stop, afterAProcedure);

    /// <summary>
    /// The same for a name written with the tokens <paramref name="first"/> to <paramref name="last"/> of the rule <paramref name="name"/>.
    /// </summary>
    public static (SourcePosition Start, SourcePosition End, string Message) OfAName(ITokenStream tokens, ParserRuleContext name, IToken first, IToken last,
        bool afterAProcedure)
    {
        if (afterAProcedure || ReadLineByLine(name, first))
        {
            var (start, end) = LineOf(tokens, first);
            return (start, end, Exceptions.VBCompileError_SyntaxError_Verbose);
        }

        return (new SourcePosition(first.Line - 1, first.Column), EndOf(last), Exceptions.VBCompileError_ExpectedIdentifier_Verbose);
    }

    // whether MS-VBA reads the line the token is on line by line: in the block of a procedure, after its header where the parse failed to read the block's
    // end, or anywhere after the header of the module's first procedure (a procedure after another, its header included).
    private static bool ReadLineByLine(RuleContext? context, IToken offending)
    {
        for (var outer = context; outer is not null; outer = outer.Parent)
        {
            switch (outer)
            {
                case VBAParser.BlockContext:
                    return true;
                case ParserRuleContext procedure when IsAProcedure(procedure) && AfterTheHeaderOf(procedure, offending):
                    return true;
                case VBAParser.ModuleContext module:
                    return module.moduleBody()?.moduleBodyElement(0)?.children?.OfType<ParserRuleContext>().FirstOrDefault(IsAProcedure) is { } first
                        && AfterTheHeaderOf(first, offending);
            }
        }

        return false;
    }

    // the procedure a rule is in, if it is in one.
    public static ParserRuleContext? ProcedureOf(RuleContext? context)
    {
        for (; context is not null; context = context.Parent)
        {
            if (context is ParserRuleContext procedure && IsAProcedure(procedure))
            {
                return procedure;
            }
        }

        return null;
    }

    private static bool IsAProcedure(ParserRuleContext context)
        => context is VBAParser.SubStmtContext or VBAParser.FunctionStmtContext or VBAParser.PropertyGetStmtContext or VBAParser.PropertyLetStmtContext
            or VBAParser.PropertySetStmtContext;

    // whether the token is after the header of the procedure: after the end of its first statement.
    private static bool AfterTheHeaderOf(ParserRuleContext procedure, IToken offending)
        => procedure.GetChild<VBAParser.EndOfStatementContext>(0)?.Stop is { } end && offending.TokenIndex > end.TokenIndex;

    // the line the token is on, as MS-VBA marks it: from its start to its last character that is no blank, through the lines it continues on.
    private static (SourcePosition Start, SourcePosition End) LineOf(ITokenStream tokens, IToken offending)
    {
        var index = offending.TokenIndex >= 0 ? offending.TokenIndex : tokens.Index;
        var first = index;
        while (first > 0 && tokens.Get(first - 1).Type != VBALexer.NEWLINE)
        {
            first--;
        }

        var start = new SourcePosition(tokens.Get(first).Line - 1, 0);
        var last = -1;
        for (var at = first; at < tokens.Size && tokens.Get(at).Type is not (VBALexer.NEWLINE or TokenConstants.Eof); at++)
        {
            if (tokens.Get(at).Type != VBALexer.WS)
            {
                last = at;
            }
        }

        return (start, last < 0 ? start : EndOf(tokens.Get(last)));
    }

    // where a token ends: after its last character, on the line after it when that character ends a line (a line continuation).
    private static SourcePosition EndOf(IToken token)
    {
        var text = token.Text ?? string.Empty;
        var lastBreak = text.LastIndexOf('\n');
        return lastBreak < 0
            ? new SourcePosition(token.Line - 1, token.Column + text.Length)
            : new SourcePosition(token.Line - 1 + text.Count(character => character == '\n'), text.Length - lastBreak - 1);
    }

    private static bool EndsAStatement(int type) => StatementBoundErrorStrategy.EndsAStatement(type);

    // the rules that read a name, a type, an expression, and the end of a statement.
    private static readonly HashSet<int> Names =
    [
        VBAParser.RULE_identifier, VBAParser.RULE_untypedIdentifier, VBAParser.RULE_typedIdentifier, VBAParser.RULE_identifierValue,
        VBAParser.RULE_unrestrictedIdentifier, VBAParser.RULE_subroutineName, VBAParser.RULE_functionName, VBAParser.RULE_foreignName,
    ];

    private static readonly HashSet<int> Types = [VBAParser.RULE_type, VBAParser.RULE_baseType, VBAParser.RULE_complexType];

    private static readonly HashSet<int> EndsOfStatement =
        [VBAParser.RULE_endOfStatement, VBAParser.RULE_endOfLine, VBAParser.RULE_individualNonEOFEndOfStatement];

    // what MS-VBA says it expected where the parse failed at the token, outside a procedure's body; none where the grammar does not tell.
    private static string? Expected(Parser parser, ITokenStream tokens, IToken offending, ParserRuleContext? context, RecognitionException? exception)
    {
        // Property, then no Get, Let or Set: the lexer reads Property Get as one token, and Property alone as a name.
        var before = TokenBefore(tokens, offending);
        if (before is not null && string.Equals(before.Text, "Property", StringComparison.OrdinalIgnoreCase))
        {
            return Exceptions.VBCompileError_ExpectedGetOrLetOrSet_Verbose;
        }

        // MS-VBAL §5.3.1.1: Friend declares a procedure only, not a variable, a constant or a WithEvents variable.
        if (before is { Type: VBALexer.FRIEND })
        {
            return Exceptions.VBCompileError_ExpectedSubOrFunctionOrProperty_Verbose;
        }

        // a word after the visibility of a declaration is the name of a variable or a constant, which it cannot be (Private Scale As Double): the parse's
        // dead ends are the procedures', which no word but their own keyword begins.
        if (before is { Type: VBALexer.PRIVATE or VBALexer.PUBLIC or VBALexer.GLOBAL or VBALexer.DIM } && char.IsLetter(offending.Text[0]))
        {
            return Exceptions.VBCompileError_ExpectedIdentifier_Verbose;
        }

        var (rules, next) = Ahead(parser, exception);
        next.AddAll(ExpectedTokens(parser, exception));
        if (next.Contains(VBALexer.COMMA) && next.Contains(VBALexer.RPAREN))
        {
            return Exceptions.VBCompileError_ExpectedListSeparatorOrParenthesis_Verbose;
        }

        // Lib, Text and Binary are keywords a name can be: where a name can be read, they are no keyword it expected.
        var name = next.Contains(VBALexer.IDENTIFIER);
        if (!name && next.Contains(VBALexer.LIB))
        {
            return Exceptions.VBCompileError_ExpectedLib_Verbose;
        }

        if (!name && next.Contains(VBALexer.TEXT) && next.Contains(VBALexer.BINARY))
        {
            return Exceptions.VBCompileError_ExpectedTextOrBinary_Verbose;
        }

        // an expression can begin with the name of a built-in type (TypeOf x Is Long), and a type is no expression.
        if (rules.Contains(VBAParser.RULE_expression))
        {
            return Exceptions.VBCompileError_ExpectedExpression_Verbose;
        }

        if (rules.Overlaps(Types))
        {
            return CanBeNew(context) ? Exceptions.VBCompileError_ExpectedNewOrTypeName_Verbose : Exceptions.VBCompileError_ExpectedTypeName_Verbose;
        }

        if (rules.Overlaps(Names))
        {
            return Exceptions.VBCompileError_ExpectedIdentifier_Verbose;
        }

        return rules.Overlaps(EndsOfStatement) ? Exceptions.VBCompileError_ExpectedEndOfStatement_Verbose : null;
    }

    // the tokens the parse expected where it failed, its context's included; none where it cannot tell.
    private static IntervalSet ExpectedTokens(Parser parser, RecognitionException? exception)
    {
        try
        {
            return exception is not null && exception.OffendingState >= 0 ? exception.GetExpectedTokens() : parser.GetExpectedTokens();
        }
        catch (ArgumentException)
        {
            return new IntervalSet();
        }
    }

    // a type a variable is declared with can be a New one: As, and no New after it yet. A parameter's, a function's and a record field's cannot.
    private static bool CanBeNew(RuleContext? context)
    {
        for (; context is not null; context = context.Parent)
        {
            switch (context)
            {
                case VBAParser.AsTypeClauseContext clause when clause.NEW() is not null:
                    return false;
                case VBAParser.VariableSubStmtContext:
                    return true;
                case VBAParser.ArgContext or VBAParser.ModuleDeclarationsElementContext:
                    return false;
            }
        }

        return false;
    }

    // the rules the parse was in, or was about to enter, where it needed the token it failed at, and the tokens it could have read there, past the blanks:
    // from the states the prediction ended in where no alternative was viable, or from the state the parse failed in.
    private static (HashSet<int> Rules, IntervalSet Tokens) Ahead(Parser parser, RecognitionException? exception)
    {
        var atn = parser.Interpreter.atn;
        var pending = new Stack<(ATNState State, PredictionContext? Context)>();
        if (exception is NoViableAltException { DeadEndConfigs: { Count: > 0 } configs })
        {
            foreach (var config in configs)
            {
                pending.Push((config.State, config.Context));
            }
        }
        else if ((exception?.OffendingState ?? parser.State) is >= 0 and var at)
        {
            var context = exception?.Context ?? parser.Context;
            pending.Push((atn.states[at], context is null ? null : PredictionContext.FromRuleContext(atn, context)));
        }

        var rules = new HashSet<int>();
        var next = new IntervalSet();
        var seen = new HashSet<int>();
        while (pending.TryPop(out var item))
        {
            var (state, called) = item;
            if (!seen.Add(state.stateNumber))
            {
                continue;
            }

            // a rule's end goes back to every place the rule is called from: what follows it is what follows where the parse called it from.
            rules.Add(state.ruleIndex);
            if (state is RuleStopState)
            {
                for (var i = 0; called is not null && i < called.Size; i++)
                {
                    if (called.GetReturnState(i) is var follow && follow >= 0 && follow < atn.states.Count)
                    {
                        pending.Push((atn.states[follow], called.GetParent(i)));
                    }
                }

                continue;
            }

            for (var i = 0; i < state.NumberOfTransitions; i++)
            {
                switch (state.Transition(i))
                {
                    // the blanks before what comes next are no part of it.
                    case RuleTransition { target.ruleIndex: VBAParser.RULE_whiteSpace } blanks:
                        pending.Push((blanks.followState, called));
                        break;
                    case RuleTransition call:
                        pending.Push((call.target, called?.GetChild(call.followState.stateNumber)));
                        break;
                    case { IsEpsilon: true } epsilon:
                        pending.Push((epsilon.target, called));
                        break;
                    case var token when token.Label is { } label:
                        if (label.Contains(VBALexer.WS) || label.Contains(VBALexer.LINE_CONTINUATION))
                        {
                            pending.Push((token.target, called));
                        }
                        else
                        {
                            next.AddAll(label);
                        }

                        break;
                }
            }
        }

        return (rules, next);
    }

    // the token before the one given, past the blanks; none at the start of the module.
    private static IToken? TokenBefore(ITokenStream tokens, IToken token)
    {
        for (var at = (token.TokenIndex >= 0 ? token.TokenIndex : tokens.Index) - 1; at >= 0; at--)
        {
            if (tokens.Get(at) is { Type: not (VBALexer.WS or VBALexer.LINE_CONTINUATION) } before)
            {
                return before;
            }
        }

        return null;
    }
}
