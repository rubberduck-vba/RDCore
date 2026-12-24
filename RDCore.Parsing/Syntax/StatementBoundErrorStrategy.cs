using Antlr4.Runtime;
using Antlr4.Runtime.Atn;
using Antlr4.Runtime.Misc;
using Antlr4.Runtime.Tree;

namespace RDCore.Parsing.Syntax;

/// <summary>
/// ANTLR's recovery from a syntax error, which never reads past the end of the statement the error is in: it deletes no line end, colon, comment or end of
/// the module, and stops at one where it skips tokens to resynchronize.
/// </summary>
/// <remarks>
/// After <c>a = 1 +</c>, the parse expects an operand, and finds the line end. ANTLR's default recovery deletes it as an extraneous token when the token after
/// it is one the parse expects, and reads the next line as the rest of the expression: <c>a = 1 +</c> then <c>b = 2</c> would parse as <c>a = (1 + b) = 2</c>,
/// with no node for the next statement. This strategy ends the statement with the error at its own end, and reads the next one on its own.
/// <para>
/// An error inside a statement stays in it too. The rest of the line after the error is read as the statement's, so the block goes on after it
/// (<c>Dim For As Long</c>, where the name is recovered from before <c>As</c>). A statement that begins with a word no statement begins with is read as a
/// statement no rule reads, to its end (<c>Mod = 1</c>), in a block and in the body of a <c>For</c>, and its label is read as a label
/// (<c>L1: Mod = 1</c>). A word that ends a block or begins a procedure is still recovered from where it is.
/// </para>
/// <para>
/// The header of a <c>For</c> or a <c>For Each</c> that ends with a binary operator the parse leaves unread (<c>For i = 1 To 2 -</c>), or with more
/// operators after it (<c>For i = 1 To 2 - -</c>), is reported at the first operator, and the operators are tokens no rule reads: the loop goes on to its
/// body and its <c>Next</c>. A binary operator right before <c>Then</c>, <c>To</c>, or a <c>Step</c> and its value (<c>If x - Then</c>,
/// <c>For i = 1 - To 2</c>) is taken off the parser's channel before the parse (<see cref="TakeOffOperatorsBeforeAWordOfAHeader"/>), and reported where
/// the parse passes it: the block is read as it is written.
/// </para>
/// <para>
/// A parse with no syntax error never enters recovery, so this strategy does not change it.
/// </para>
/// </remarks>
internal sealed class StatementBoundErrorStrategy : DefaultErrorStrategy
{
    // what ends a statement, as recovery sees it: the end of a statement, a comment's included, or the end of the module.
    internal static bool EndsAStatement(int type) => BeginsAnEndOfStatement(type) || type == TokenConstants.Eof;

    // a procedure's header is never one token too many either: where End Sub is missing, deleting `Sub` would read the procedure after it as the rest of
    // this one.
    protected override IToken SingleTokenDeletion(Parser recognizer)
        => EndsAStatement(((ITokenStream)recognizer.InputStream).La(1)) || VBABaseParser.BeginsAProcedureHeader((ITokenStream)recognizer.InputStream)
            ? null!
            : base.SingleTokenDeletion(recognizer);

    // whether the error the parse recovers from is one it reported: no error is reported until a token is read after the one it recovered from.
    private bool _reported;

    public override void ReportError(Parser recognizer, RecognitionException e)
    {
        _reported = !InErrorRecoveryMode(recognizer);
        Reporting(recognizer, e.OffendingToken);
        base.ReportError(recognizer, e);
    }

    protected override void ReportUnwantedToken(Parser recognizer)
    {
        Reporting(recognizer);
        base.ReportUnwantedToken(recognizer);
    }

    protected override void ReportMissingToken(Parser recognizer)
    {
        Reporting(recognizer);
        base.ReportMissingToken(recognizer);
    }

    // the index of the token the last error the parse reported is at; -1 before the first.
    private int _lastReportedAt = -1;

    // an error is reported at the token it is at (the next one, for a token missing or unwanted), unless the parse is still recovering from one, which it
    // reports nothing more of.
    private void Reporting(Parser recognizer, IToken? at = null)
    {
        if (!InErrorRecoveryMode(recognizer))
        {
            _lastReportedAt = at is { TokenIndex: >= 0 } ? at.TokenIndex : ((ITokenStream)recognizer.InputStream).Index;
        }
    }

    // whether the last error reported is in the statement whose end is read, on its one line: the error is at or after the statement's first token, and no end
    // of a statement is between that token and the next one. A block whose end is missing (Do While x, then End Sub where its Loop is) is a statement of
    // several lines, and the error at the end of it is no part of a line of its own: the token it is at is what follows the block.
    private bool InTheStatementItEnds(VBAParser parser, VBAParser.EndOfStatementContext end)
    {
        var stream = (ITokenStream)parser.InputStream;
        var start = StartOfTheStatementBefore(end);
        if (_lastReportedAt < 0 || start < 0 || _lastReportedAt < start || _lastReportedAt > stream.Index)
        {
            return false;
        }

        for (var index = start; index < stream.Index; index++)
        {
            if (EndsAStatement(stream.Get(index).Type))
            {
                return false;
            }
        }

        return true;
    }

    // the first token of what the end of a statement ends: the rule read before it, in the rule that reads both. The label before a statement is not part of
    // it, and its colon ends no statement (L1: Dim For As Long).
    private static int StartOfTheStatementBefore(VBAParser.EndOfStatementContext end)
    {
        if (end.Parent is not ParserRuleContext parent)
        {
            return -1;
        }

        var at = parent.children?.IndexOf(end) ?? -1;
        var before = at > 0 ? parent.children![at - 1] as ParserRuleContext : null;
        if (before is VBAParser.BlockStmtContext { } labelled && labelled.statementLabelDefinition() is { Stop: { } label })
        {
            return labelled.mainBlockStmt() is { Start.TokenIndex: >= 0 } statement ? statement.Start.TokenIndex : label.TokenIndex + 1;
        }

        return before is { Start.TokenIndex: >= 0 } ? before.Start.TokenIndex : parent.Start?.TokenIndex ?? -1;
    }

    // what a statement's end begins with, but the end of the module: a line end, a colon, a comment.
    private static bool BeginsAnEndOfStatement(int type) => type is VBALexer.NEWLINE or VBALexer.COLON or VBALexer.SINGLEQUOTE or VBALexer.REM;

    // where the end of a statement was expected and something else is written (a = 1 -: the parse reads a = 1, and the - is no end of it), what is left of
    // the line is tokens no rule reads, and the end of the statement is read after them, as it is written, its comment included. Without it, the statements
    // of the block would end there, and what follows the block would be expected on the next line: the end of the procedure, after which the rest of the
    // procedure would be skipped.
    public override void Recover(Parser recognizer, RecognitionException e)
    {
        var reported = _reported;

        // a second error at the token of the first, in a rule recovered from there before, makes ANTLR consume the token, so that a loop cannot fail at it
        // forever. A procedure's header and its End Sub are never that token: the rules the parse returns to read them, the procedure's End Sub and the
        // module's next procedure, and consuming one would make the procedure run into the next.
        var stream = (ITokenStream)recognizer.InputStream;
        if (VBABaseParser.BeginsAProcedureHeader(stream) || stream.La(1) is VBALexer.END_SUB or VBALexer.END_FUNCTION or VBALexer.END_PROPERTY)
        {
            lastErrorIndex = -1;
        }

        base.Recover(recognizer, e);
        if (recognizer is not VBAParser { Context: VBAParser.EndOfStatementContext end } parser)
        {
            return;
        }

        // only an error of the statement's own: one the parse reports, after a statement read to its end, or one it does not report after an error of the same
        // statement, on its line, that it recovered from (Dim For As Long: the name is recovered from before As, and the statement ends there). An error it does
        // not report after an error of an earlier statement - in a block it left at the error, in the procedure before the next one - is followed by no rest of
        // a statement's line, and neither is the next procedure's header.
        if (!reported && !InTheStatementItEnds(parser, end) || VBABaseParser.BeginsAProcedureHeader(stream))
        {
            return;
        }

        while (stream.La(1) != TokenConstants.Eof && !BeginsAnEndOfStatement(stream.La(1)))
        {
            parser.Consume();
        }

        // read from where endOfStatement reads it, as the rule's own code does: a full-context prediction in it goes back to the rule through that state.
        while (BeginsAnEndOfStatement(stream.La(1)))
        {
            parser.State = ReadsAnEndOfStatement;
            parser.individualNonEOFEndOfStatement();
        }
    }

    // where a statement of a block begins with a token no statement begins with, and that ends no block (Mod = 1), the block would end there, and what
    // follows the block would be expected at that token: the end of the procedure, after which the rest of the procedure would be skipped. The statement is
    // read as one no rule reads (a = 1-), to its end, and the block goes on after it. So is each such statement that follows it: the block decides on the
    // next statement without calling this again.
    public override void Sync(Parser recognizer)
    {
        if (recognizer is VBAParser { Context: VBAParser.BlockContext block } parser && !InErrorRecoveryMode(parser)
            && BeginsAStatementOfTheBlock(parser.Interpreter.atn.states[parser.State]) && BeginsNoStatement(parser))
        {
            do
            {
                ReadAStatementNoRuleReads(parser, block);
            }
            while (!InErrorRecoveryMode(parser) && BeginsNoStatement(parser));

            return;
        }

        // where a line of the module's declarations, or one after a procedure, begins with a token nothing there begins with (x = 1 before the first procedure,
        // Loop after an End Sub), the declarations or the procedures would end there, and the rest of the module would be read as tokens no rule reads, its
        // procedures with it. The line is read as an element of the module no rule reads, to its end, and the module goes on after it.
        if (recognizer is VBAParser { Context: VBAParser.ModuleDeclarationsContext or VBAParser.ModuleBodyContext } module && !InErrorRecoveryMode(module)
            && ReadsAnElementOfTheModule(module.Interpreter.atn.states[module.State]) && BeginsNoElementOfTheModule(module))
        {
            var decision = module.State;
            do
            {
                ReadAnElementNoRuleReads(module, (ParserRuleContext)module.Context);
                module.State = decision;
            }
            while (!InErrorRecoveryMode(module) && BeginsNoElementOfTheModule(module));

            return;
        }

        // where a line of a Type or an Enum begins with a token nothing there begins with (a number alone), the declaration would end there, and its End Type
        // or End Enum would be a second error. The line is read as tokens no rule reads, and the declaration goes on after it.
        if (recognizer is VBAParser { Context: VBAParser.EnumerationStmtContext or VBAParser.UdtMemberListContext } members && !InErrorRecoveryMode(members)
            && ReadsAMember(members.Interpreter.atn.states[members.State]) && BeginsNoMember(members) && IsClosed(members))
        {
            var decision = members.State;
            var first = members.Interpreter.atn.states[decision] is PlusBlockStartState;
            do
            {
                ReadALineNoMemberReads(members, (ParserRuleContext)members.Context);
                members.State = decision;
            }
            while (!InErrorRecoveryMode(members) && BeginsNoMember(members));

            // a Type's first member is read without a decision: with no member written, its failure at End Type is part of the line's error.
            var stream = (ITokenStream)members.InputStream;
            if (first && stream.La(PastTheBlanks(stream, 1)) == VBALexer.END_TYPE)
            {
                BeginErrorCondition(members);
            }

            return;
        }

        // the rest of the line of a statement of a For, after an error inside it that the parse recovers from (Dim For As Long): the statement's, as Recover
        // reads it in a block. The For would otherwise decide on it, and end there. A procedure's header is no statement of the For: it ends the procedure.
        if (recognizer is VBAParser { Context: VBAParser.ForNextStmtContext or VBAParser.ForEachStmtContext } recovering && InErrorRecoveryMode(recovering)
            && BeginsAStatementOfTheFor(recovering.Interpreter.atn.states[recovering.State]) && recovering.Context.children?[^1] is VBAParser.BlockStmtContext
            && TheLastErrorIsOnThisLine((ITokenStream)recovering.InputStream) && !VBABaseParser.BeginsAProcedureHeader((ITokenStream)recovering.InputStream))
        {
            var stream = (ITokenStream)recovering.InputStream;
            while (!EndsAStatement(stream.La(1)))
            {
                recovering.Consume();
            }
        }

        if (recognizer is VBAParser { Context: VBAParser.ForNextStmtContext or VBAParser.ForEachStmtContext } loop && !InErrorRecoveryMode(loop))
        {
            if (DanglingOperatorAhead(loop) is { } operators)
            {
                ReadADanglingOperatorOfTheHeader(loop, operators);
            }

            // a For's statements are no block: the loop decides on the end of a statement and the statement after it together, and decides on neither when
            // that statement begins with a token no statement begins with. Each such statement is read after its end, as the For reads a statement of it.
            if (BeginsAStatementOfTheFor(loop.Interpreter.atn.states[loop.State]))
            {
                var decision = loop.State;
                while (BeginsNoStatementAfterTheEnd(loop))
                {
                    ReadAStatementNoRuleReadsOfTheFor(loop, (ParserRuleContext)loop.Context);
                    loop.State = decision;
                }
            }
        }

        base.Sync(recognizer);
    }

    // whether the last error reported is on the line the parse is at: no end of a statement is between the token it is at and the next one.
    private bool TheLastErrorIsOnThisLine(ITokenStream stream)
    {
        if (_lastReportedAt < 0 || _lastReportedAt > stream.Index)
        {
            return false;
        }

        for (var index = _lastReportedAt; index < stream.Index; index++)
        {
            if (EndsAStatement(stream.Get(index).Type))
            {
                return false;
            }
        }

        return true;
    }

    // the states where a For decides whether a statement of it begins: before its first, and after each.
    private static bool BeginsAStatementOfTheFor(ATNState state)
        => state.ruleIndex is VBAParser.RULE_forNextStmt or VBAParser.RULE_forEachStmt && state is StarLoopEntryState or StarLoopbackState;

    // whether the end of a statement is next, and the token after it begins no statement, ends no block, begins no procedure and goes on with no For.
    private static bool BeginsNoStatementAfterTheEnd(Parser parser)
    {
        var stream = (ITokenStream)parser.InputStream;
        var at = PastTheBlanks(stream, 1);
        if (!BeginsAnEndOfStatement(stream.La(at)))
        {
            return false;
        }

        while (BeginsAnEndOfStatement(stream.La(at)))
        {
            // a comment is the rest of its line.
            if (stream.La(at) is VBALexer.SINGLEQUOTE or VBALexer.REM)
            {
                while (stream.La(at) is not (VBALexer.NEWLINE or TokenConstants.Eof))
                {
                    at++;
                }
            }

            at = PastTheBlanks(stream, at + 1);
        }

        var next = stream.La(PastALabel(stream, at));
        return next != TokenConstants.Eof && !BeginsOrEndsAStatementOrABlock.Contains(next) && !GoesOnWithAFor.Contains(next);
    }

    // what a For reads after the end of a statement of it: a statement, the label before its Next, its Next.
    private static readonly IntervalSet GoesOnWithAFor = TokensAfterAnEndOfStatementOfAFor();

    private static IntervalSet TokensAfterAnEndOfStatementOfAFor()
    {
        var atn = VBAParser._ATN;
        var end = atn.ruleToStartState[VBAParser.RULE_endOfStatement];
        var tokens = new IntervalSet();
        foreach (var state in atn.states)
        {
            if (state.ruleIndex is not (VBAParser.RULE_forNextStmt or VBAParser.RULE_forEachStmt))
            {
                continue;
            }

            for (var i = 0; i < state.NumberOfTransitions; i++)
            {
                if (state.Transition(i) is RuleTransition transition && transition.target == end)
                {
                    tokens.AddAll(atn.NextTokens(transition.followState));
                }
            }
        }

        return tokens;
    }

    // the end of the statement before is read, then the statement, a mainBlockStmt of the tokens no rule reads, as a statement of the For, reported at its first
    // token; the end of the statement after it is the For's to read.
    private void ReadAStatementNoRuleReadsOfTheFor(VBAParser parser, ParserRuleContext loop)
    {
        var stream = (ITokenStream)parser.InputStream;
        var (readsTheEnd, readsTheStatement) = loop is VBAParser.ForNextStmtContext
            ? (ForNextReadsTheEndOfAStatement, ForNextReadsAStatement)
            : (ForEachReadsTheEndOfAStatement, ForEachReadsAStatement);

        parser.EnterRule(new VBAParser.EndOfStatementContext(loop, readsTheEnd), readsTheEnd, VBAParser.RULE_endOfStatement);
        while (BeginsAnEndOfStatement(stream.La(PastTheBlanks(stream, 1))))
        {
            parser.State = ReadsAnEndOfStatement;
            parser.individualNonEOFEndOfStatement();
        }

        parser.ExitRule();

        parser.State = readsTheStatement;
        ReadAStatementNoRuleReads(parser, loop, readsTheStatement);
    }

    // a blockStmt of the rule, its label read as the rule reads one, and a mainBlockStmt of the tokens no rule reads: reported at its first token, and the
    // tokens up to its end are read as the error's, until the end of the statement ends it.
    private void ReadAStatementNoRuleReads(VBAParser parser, ParserRuleContext rule, int readsTheStatement)
    {
        var stream = (ITokenStream)parser.InputStream;
        var labelled = PastALabel(stream, 1) > 1;
        if (!labelled)
        {
            ReportUnwantedToken(parser);
        }

        var statement = new VBAParser.BlockStmtContext(rule, readsTheStatement);
        parser.EnterRule(statement, readsTheStatement, VBAParser.RULE_blockStmt);
        var readsTheMainStatement = ReadsTheStatement;
        if (labelled)
        {
            parser.State = ReadsTheLabel;
            parser.statementLabelDefinition();
            if (stream.La(1) is VBALexer.WS or VBALexer.LINE_CONTINUATION)
            {
                parser.State = ReadsTheBlanksAfterTheLabel;
                parser.whiteSpace();
            }

            readsTheMainStatement = ReadsTheStatementAfterTheLabel;
            parser.State = readsTheMainStatement;
            ReportUnwantedToken(parser);
        }

        // the statement ends at its last token: the blanks after it are the end of the statement's, which reads them before a comment (Mod = 1 ' c).
        parser.EnterRule(new VBAParser.MainBlockStmtContext(statement, readsTheMainStatement), readsTheMainStatement, VBAParser.RULE_mainBlockStmt);
        while (!EndsAStatement(stream.La(1)) && !BeginsAnEndOfStatement(stream.La(PastTheBlanks(stream, 1))))
        {
            parser.Consume();
        }

        parser.ExitRule();
        parser.ExitRule();
    }

    // the states of blockStmt whose transitions are the rules that read a label, the blanks after it, and the statement after them.
    private static readonly int ReadsTheLabel = StateOfTheRuleTransition(VBAParser.RULE_blockStmt, VBAParser.RULE_statementLabelDefinition);
    private static readonly int ReadsTheBlanksAfterTheLabel = StateOfTheRuleTransition(VBAParser.RULE_blockStmt, VBAParser.RULE_whiteSpace);
    private static readonly int ReadsTheStatementAfterTheLabel
        = StateOfTheRuleTransitionAfter(VBAParser.RULE_blockStmt, VBAParser.RULE_statementLabelDefinition, VBAParser.RULE_mainBlockStmt);

    // the states of a For whose transitions are the rules that read a statement of it and the end of the statement before it.
    private static readonly int ForNextReadsAStatement = StateOfTheRuleTransition(VBAParser.RULE_forNextStmt, VBAParser.RULE_blockStmt);
    private static readonly int ForEachReadsAStatement = StateOfTheRuleTransition(VBAParser.RULE_forEachStmt, VBAParser.RULE_blockStmt);
    private static readonly int ForNextReadsTheEndOfAStatement
        = StateOfTheRuleTransitionBefore(VBAParser.RULE_forNextStmt, VBAParser.RULE_endOfStatement, VBAParser.RULE_blockStmt);
    private static readonly int ForEachReadsTheEndOfAStatement
        = StateOfTheRuleTransitionBefore(VBAParser.RULE_forEachStmt, VBAParser.RULE_endOfStatement, VBAParser.RULE_blockStmt);

    // the state of the rule whose transition is the rule called, when the rule called next is the other.
    private static int StateOfTheRuleTransitionBefore(int rule, int called, int next)
    {
        var then = VBAParser._ATN.ruleToStartState[next];
        foreach (var call in RuleTransitions(rule, called))
        {
            if (CallingState(call.Transition.followState, then) >= 0)
            {
                return call.State;
            }
        }

        throw new InvalidOperationException($"No state of rule {rule} calls rule {called}, then rule {next}.");
    }

    // the state of the rule whose transition is the rule called, when the rule called before it is the other.
    private static int StateOfTheRuleTransitionAfter(int rule, int before, int called)
    {
        var start = VBAParser._ATN.ruleToStartState[called];
        foreach (var call in RuleTransitions(rule, before))
        {
            if (CallingState(call.Transition.followState, start) is >= 0 and var state)
            {
                return state;
            }
        }

        throw new InvalidOperationException($"No state of rule {rule} calls rule {called} after rule {before}.");
    }

    private static IEnumerable<(int State, RuleTransition Transition)> RuleTransitions(int rule, int called)
    {
        var atn = VBAParser._ATN;
        var start = atn.ruleToStartState[called];
        foreach (var state in atn.states)
        {
            if (state.ruleIndex != rule)
            {
                continue;
            }

            for (var i = 0; i < state.NumberOfTransitions; i++)
            {
                if (state.Transition(i) is RuleTransition transition && transition.target == start)
                {
                    yield return (state.stateNumber, transition);
                }
            }
        }
    }

    // the state whose transition calls the rule, past the epsilon transitions from the state; -1 when there is none.
    private static int CallingState(ATNState state, ATNState start, HashSet<int>? seen = null)
    {
        seen ??= [];
        if (!seen.Add(state.stateNumber))
        {
            return -1;
        }

        for (var i = 0; i < state.NumberOfTransitions; i++)
        {
            switch (state.Transition(i))
            {
                case RuleTransition call when call.target == start:
                    return state.stateNumber;
                case EpsilonTransition epsilon when CallingState(epsilon.target, start, seen) is >= 0 and var calling:
                    return calling;
            }
        }

        return -1;
    }

    private static int PastTheBlanks(ITokenStream stream, int at)
    {
        while (stream.La(at) is VBALexer.WS or VBALexer.LINE_CONTINUATION)
        {
            at++;
        }

        return at;
    }

    // the states where the block decides whether a statement of it begins: before its first, and after each.
    private static bool BeginsAStatementOfTheBlock(ATNState state)
        => state.ruleIndex == VBAParser.RULE_block && state is StarLoopEntryState or StarLoopbackState;

    // whether the next token begins no statement, begins or ends no procedure and ends no statement, and ends no block this one is in: a token that begins the
    // procedure after one with no end (Public Sub after a missing End Sub) is recovered from where it is, and so is one that ends a block around this one,
    // whose end this block is missing (End With after a Do with no Loop, a Loop in an If with no End If inside a Do). One that ends no block around it (a Loop
    // with no Do, in a With) is a statement no rule reads: the block would otherwise end there, and the procedure skip past its End Sub to the next one.
    private bool BeginsNoStatement(Parser parser)
    {
        var stream = (ITokenStream)parser.InputStream;
        var at = PastALabel(stream, 1);
        var next = stream.La(at);
        if (EndsAStatement(next) || BeginsAStatementOfABlock.Contains(next) || BeginsOrEndsAProcedure.Contains(next))
        {
            return false;
        }

        return EndsABlock.Contains(next) ? !GetErrorRecoverySet(parser).Contains(next) : at > 1 || !parser.GetExpectedTokens().Contains(next);
    }

    // where the statement at the token begins, past the label at the start of its line, its blanks included (L1: Mod = 1, 20 Mod = 2); at the token when it
    // begins with none.
    private static int PastALabel(ITokenStream stream, int at)
    {
        if (!IsAtLineStart(stream, at))
        {
            return at;
        }

        var number = stream.La(at) == VBALexer.MINUS ? at + 1 : at;
        if (stream.La(number) is VBALexer.HEXLITERAL or VBALexer.OCTLITERAL or VBALexer.FLOATLITERAL or VBALexer.INTEGERLITERAL)
        {
            var after = PastTheBlanks(stream, number + 1);
            if (stream.La(after) == VBALexer.COLON)
            {
                return PastTheBlanks(stream, after + 1);
            }

            // a line number, then blanks, a name and its colon.
            return after > number + 1 ? PastANameAndItsColon(stream, after) : after;
        }

        return PastANameAndItsColon(stream, at);
    }

    // past a name, its colon and the blanks after it, when they are next; at the token otherwise.
    private static int PastANameAndItsColon(ITokenStream stream, int at)
    {
        if (!BeginsALabel.Contains(stream.La(at)) || NoLabelName.Contains(stream.La(at)))
        {
            return at;
        }

        var colon = PastTheBlanks(stream, at + 1);
        return stream.La(colon) == VBALexer.COLON ? PastTheBlanks(stream, colon + 1) : at;
    }

    // what a label's name begins with, and the words that are no label's name: what the predicate of legalLabelIdentifier refuses.
    private static readonly IntervalSet BeginsALabel = VBAParser._ATN.NextTokens(VBAParser._ATN.ruleToStartState[VBAParser.RULE_legalLabelIdentifier]);
    private static readonly IntervalSet NoLabelName = new(VBALexer.DOEVENTS, VBALexer.END, VBALexer.CLOSE, VBALexer.ELSE, VBALexer.LOOP, VBALexer.NEXT,
        VBALexer.RANDOMIZE, VBALexer.REM, VBALexer.RESUME, VBALexer.RETURN, VBALexer.STOP, VBALexer.WEND);

    // whether the token is the first of its line, but for the blanks before it: where a label is, as statementLabelDefinition has it.
    private static bool IsAtLineStart(ITokenStream stream, int at)
    {
        // the token before it, as an index of the stream: the next token's is the stream's.
        var before = stream.Index + at - 2;
        while (before >= 0 && stream.Get(before).Type == VBALexer.WS)
        {
            before--;
        }

        return before >= 0 && stream.Get(before).Type is VBALexer.NEWLINE or VBALexer.LINE_CONTINUATION;
    }

    // the words a procedure's header begins with, and the ends of a procedure: a block in a procedure never reads them.
    private static readonly IntervalSet BeginsOrEndsAProcedure = new(VBALexer.SUB, VBALexer.FUNCTION, VBALexer.PROPERTY_GET, VBALexer.PROPERTY_LET,
        VBALexer.PROPERTY_SET, VBALexer.PUBLIC, VBALexer.PRIVATE, VBALexer.FRIEND, VBALexer.STATIC, VBALexer.END_SUB, VBALexer.END_FUNCTION, VBALexer.END_PROPERTY);

    private static readonly IntervalSet BeginsAStatementOfABlock = VBAParser._ATN.states
        .Where(state => state.ruleIndex == VBAParser.RULE_block && state is StarLoopEntryState)
        .Aggregate(new IntervalSet(), (tokens, state) => { tokens.AddAll(VBAParser._ATN.NextTokens(state)); return tokens; });

    // what follows a block in any rule: the words that end one (End If, Loop, Case, End With...).
    private static readonly IntervalSet EndsABlock = TokensAfterABlock();

    private static IntervalSet TokensAfterABlock()
    {
        var atn = VBAParser._ATN;
        var tokens = new IntervalSet();
        var block = atn.ruleToStartState[VBAParser.RULE_block];
        foreach (var state in atn.states)
        {
            for (var i = 0; i < state.NumberOfTransitions; i++)
            {
                if (state.Transition(i) is RuleTransition transition && transition.target == block)
                {
                    tokens.AddAll(atn.NextTokens(transition.followState));
                }
            }
        }

        return tokens;
    }

    // what a statement of a block begins with, what follows a block in any rule, and what begins or ends a procedure: after the sets it is made of, which are
    // initialized in the order they are written.
    private static readonly IntervalSet BeginsOrEndsAStatementOrABlock = new IntervalSet().AddAll(BeginsOrEndsAProcedure).AddAll(BeginsAStatementOfABlock)
        .AddAll(EndsABlock);

    // the statement is a statement of the block, a mainBlockStmt of the tokens no rule reads - the node of a statement no rule reads - and its end is read
    // after it, as the block reads the end of each of its statements.
    private void ReadAStatementNoRuleReads(VBAParser parser, VBAParser.BlockContext block)
    {
        var decision = parser.State;
        var stream = (ITokenStream)parser.InputStream;

        // each context is invoked from the state that calls its rule, as the rule's own code invokes it: a full-context prediction goes back through it.
        ReadAStatementNoRuleReads(parser, block, ReadsAStatementOfTheBlock);

        if (BeginsAnEndOfStatement(stream.La(PastTheBlanks(stream, 1))))
        {
            parser.EnterRule(new VBAParser.EndOfStatementContext(block, ReadsTheEndOfAStatementOfTheBlock), ReadsAnEndOfStatement, VBAParser.RULE_endOfStatement);
            while (BeginsAnEndOfStatement(stream.La(PastTheBlanks(stream, 1))))
            {
                parser.State = ReadsAnEndOfStatement;
                parser.individualNonEOFEndOfStatement();
            }

            parser.ExitRule();
        }

        parser.State = decision;
    }

    // the states where the module's declarations, or its procedures, decide whether an element of them begins: before the first, and after each.
    private static bool ReadsAnElementOfTheModule(ATNState state)
        => state.ruleIndex is VBAParser.RULE_moduleDeclarations or VBAParser.RULE_moduleBody && state is StarLoopEntryState or StarLoopbackState;

    // whether the line begins, past its blanks, with a token nothing the parse reads there begins with: no element of the module, nor what comes after the
    // declarations or the procedures, nor the end of a statement or of the module.
    private static bool BeginsNoElementOfTheModule(Parser parser)
    {
        var stream = (ITokenStream)parser.InputStream;
        var next = stream.La(PastTheBlanks(stream, 1));
        return !EndsAStatement(next) && !parser.GetExpectedTokens().Contains(next);
    }

    // an element of the module's declarations or of its procedures, of the tokens no rule reads - reported at its first token, and read to its end - and the
    // end of its statement after it, as the module reads the end of each of its elements.
    private void ReadAnElementNoRuleReads(VBAParser parser, ParserRuleContext module)
    {
        var stream = (ITokenStream)parser.InputStream;
        var declarations = module is VBAParser.ModuleDeclarationsContext;
        var (readsTheElement, readsItsEnd) = declarations
            ? (DeclarationsReadAnElement, DeclarationsReadTheEndOfAnElement)
            : (ProceduresReadAnElement, ProceduresReadTheEndOfAnElement);

        ReportUnwantedToken(parser);
        ParserRuleContext element = declarations
            ? new VBAParser.ModuleDeclarationsElementContext(module, readsTheElement)
            : new VBAParser.ModuleBodyElementContext(module, readsTheElement);
        parser.EnterRule(element, readsTheElement, element.RuleIndex);
        while (!EndsAStatement(stream.La(1)) && !BeginsAnEndOfStatement(stream.La(PastTheBlanks(stream, 1))))
        {
            parser.Consume();
        }

        parser.ExitRule();

        ReadTheEndOfAStatement(parser, module, readsItsEnd);
    }

    // the states where an Enum, or a Type's list of members, decides whether a member begins: before the first, and after each.
    private static bool ReadsAMember(ATNState state)
        => state.ruleIndex is VBAParser.RULE_enumerationStmt or VBAParser.RULE_udtMemberList
            && state is StarLoopEntryState or StarLoopbackState or PlusBlockStartState or PlusLoopbackState;

    // whether the line begins, past its blanks, with a token no member begins with, that does not end the declaration, and that nothing of the module begins
    // with: a line that begins an element of the module (Dim, Public) is left to the module, as where End Type or End Enum is missing.
    private static bool BeginsNoMember(Parser parser)
    {
        var stream = (ITokenStream)parser.InputStream;
        var next = stream.La(PastTheBlanks(stream, 1));
        return !EndsAStatement(next) && !parser.GetExpectedTokens().Contains(next) && !BeginsOrEndsSomethingOfTheModule.Contains(next);
    }

    // whether the declaration's own End Type or End Enum is written: before a procedure or a declaration ends, and before another Type or Enum begins. Where
    // it is missing, the declaration is left at the line: what follows would otherwise be read as its members (in a Type, Sub is a member's name).
    private static bool IsClosed(VBAParser parser)
    {
        var stream = (ITokenStream)parser.InputStream;
        var end = parser.Context is VBAParser.EnumerationStmtContext ? VBALexer.END_ENUM : VBALexer.END_TYPE;

        // read by index, as IsObjectPrintWithOutputList does: La(i) walks i tokens on each call.
        (stream as BufferedTokenStream)?.Fill();
        for (var index = stream.Index; ; index++)
        {
            // an End Type or an End Enum in a comment ends nothing.
            if (stream.Get(index).Type is VBALexer.SINGLEQUOTE or VBALexer.REM)
            {
                while (stream.Get(index).Type is not (VBALexer.NEWLINE or TokenConstants.Eof))
                {
                    index++;
                }
            }

            var type = stream.Get(index).Type;
            if (type is TokenConstants.Eof or VBALexer.END_SUB or VBALexer.END_FUNCTION or VBALexer.END_PROPERTY or VBALexer.END_TYPE or VBALexer.END_ENUM)
            {
                return type == end;
            }

            if (type is VBALexer.NEWLINE or VBALexer.COLON && BeginsATypeOrAnEnum(stream, index + 1))
            {
                return false;
            }
        }
    }

    // whether the statement at the index is the header of a Type or an Enum, with or without its visibility. A member of a Type may be named Type or Enum
    // (Type As Long, Type(1) As Long), and one of an Enum too (Type = 1): a header has a blank and the declaration's name after the word.
    private static bool BeginsATypeOrAnEnum(ITokenStream stream, int index)
    {
        index = PastTheBlanksAt(stream, index);
        if (stream.Get(index).Type is VBALexer.PUBLIC or VBALexer.PRIVATE or VBALexer.GLOBAL or VBALexer.FRIEND)
        {
            index = PastTheBlanksAt(stream, index + 1);
        }

        if (stream.Get(index).Type is not (VBALexer.TYPE or VBALexer.ENUM)
            || stream.Get(index + 1).Type is not (VBALexer.WS or VBALexer.LINE_CONTINUATION))
        {
            return false;
        }

        var next = stream.Get(PastTheBlanksAt(stream, index + 1)).Type;
        return !EndsAStatement(next) && next is not (VBALexer.AS or VBALexer.LPAREN or VBALexer.EQ);
    }

    private static int PastTheBlanksAt(ITokenStream stream, int index)
    {
        while (stream.Get(index).Type is VBALexer.WS or VBALexer.LINE_CONTINUATION)
        {
            index++;
        }

        return index;
    }

    // a line of a Type or an Enum, of tokens no rule reads - reported at its first token, and read to its end - and the end of its statement after it.
    private void ReadALineNoMemberReads(VBAParser parser, ParserRuleContext declaration)
    {
        var stream = (ITokenStream)parser.InputStream;

        ReportUnwantedToken(parser);
        while (!EndsAStatement(stream.La(1)) && !BeginsAnEndOfStatement(stream.La(PastTheBlanks(stream, 1))))
        {
            parser.Consume();
        }

        ReadTheEndOfAStatement(parser, declaration,
            declaration is VBAParser.EnumerationStmtContext ? AnEnumReadsTheEndOfAStatement : AUdtMemberListReadsTheEndOfAStatement);
    }

    // the end of a statement, when one is next, read as the rule reads one from its state.
    private static void ReadTheEndOfAStatement(VBAParser parser, ParserRuleContext rule, int readsTheEnd)
    {
        var stream = (ITokenStream)parser.InputStream;
        if (!BeginsAnEndOfStatement(stream.La(PastTheBlanks(stream, 1))))
        {
            return;
        }

        parser.EnterRule(new VBAParser.EndOfStatementContext(rule, readsTheEnd), ReadsAnEndOfStatement, VBAParser.RULE_endOfStatement);
        while (BeginsAnEndOfStatement(stream.La(PastTheBlanks(stream, 1))))
        {
            parser.State = ReadsAnEndOfStatement;
            parser.individualNonEOFEndOfStatement();
        }

        parser.ExitRule();
    }

    // what an element of the module begins with, and what begins or ends a procedure, a Type or an Enum.
    private static readonly IntervalSet BeginsOrEndsSomethingOfTheModule = new IntervalSet()
        .AddAll(VBAParser._ATN.NextTokens(VBAParser._ATN.ruleToStartState[VBAParser.RULE_moduleDeclarationsElement]))
        .AddAll(VBAParser._ATN.NextTokens(VBAParser._ATN.ruleToStartState[VBAParser.RULE_moduleBodyElement]))
        .AddAll(BeginsOrEndsAProcedure)
        .AddAll(new IntervalSet(VBALexer.END_TYPE, VBALexer.END_ENUM));

    private static readonly int AnEnumReadsTheEndOfAStatement = StateOfTheRuleTransition(VBAParser.RULE_enumerationStmt, VBAParser.RULE_endOfStatement);
    private static readonly int AUdtMemberListReadsTheEndOfAStatement = StateOfTheRuleTransition(VBAParser.RULE_udtMemberList, VBAParser.RULE_endOfStatement);

    // the states of the module's declarations and of its procedures whose transitions are the rules that read an element of them and the end of its statement.
    private static readonly int DeclarationsReadAnElement = StateOfTheRuleTransition(VBAParser.RULE_moduleDeclarations, VBAParser.RULE_moduleDeclarationsElement);
    private static readonly int DeclarationsReadTheEndOfAnElement = StateOfTheRuleTransition(VBAParser.RULE_moduleDeclarations, VBAParser.RULE_endOfStatement);
    private static readonly int ProceduresReadAnElement = StateOfTheRuleTransition(VBAParser.RULE_moduleBody, VBAParser.RULE_moduleBodyElement);
    private static readonly int ProceduresReadTheEndOfAnElement = StateOfTheRuleTransition(VBAParser.RULE_moduleBody, VBAParser.RULE_endOfStatement);

    // the states of block whose transitions are the rules that read a statement of it and the end of that statement, and the state of blockStmt whose
    // transition is the rule that reads the statement itself.
    private static readonly int ReadsAStatementOfTheBlock = StateOfTheRuleTransition(VBAParser.RULE_block, VBAParser.RULE_blockStmt);
    private static readonly int ReadsTheEndOfAStatementOfTheBlock = StateOfTheRuleTransition(VBAParser.RULE_block, VBAParser.RULE_endOfStatement);
    private static readonly int ReadsTheStatement = RuleTransitions(VBAParser.RULE_blockStmt, VBAParser.RULE_mainBlockStmt).Select(call => call.State)
        .First(state => state != StateOfTheRuleTransitionAfter(VBAParser.RULE_blockStmt, VBAParser.RULE_statementLabelDefinition, VBAParser.RULE_mainBlockStmt));

    // the state of endOfStatement whose transition is the rule that reads one end of a statement.
    private static readonly int ReadsAnEndOfStatement = StateOfTheRuleTransition(VBAParser.RULE_endOfStatement, VBAParser.RULE_individualNonEOFEndOfStatement);

    private static int StateOfTheRuleTransition(int rule, int called)
    {
        var atn = VBAParser._ATN;
        var start = atn.ruleToStartState[called];
        foreach (var state in atn.states)
        {
            if (state.ruleIndex != rule)
            {
                continue;
            }

            for (var i = 0; i < state.NumberOfTransitions; i++)
            {
                if (state.Transition(i) is RuleTransition transition && transition.target == start)
                {
                    return state.stateNumber;
                }
            }
        }

        throw new InvalidOperationException($"No state of rule {rule} calls rule {called}.");
    }

    // a For's header that ends with a binary operator the parse leaves unread (For i = 1 To 2 -), or with more operators after it (For i = 1 To 2 - -):
    // the decision after its last expression looks past the operator to the end of the line, and fails, and the For would end there, with no body and no
    // Next: the procedure's recovery would then skip to the next procedure. The operators are tokens no rule reads, reported at the first, and the For goes
    // on to its body.
    private void ReadADanglingOperatorOfTheHeader(VBAParser parser, (int At, int Through) operators)
    {
        var stream = (ITokenStream)parser.InputStream;
        var @operator = stream.Lt(operators.At);
        BeginErrorCondition(parser);
        parser.NotifyErrorListeners(@operator,
            $"extraneous input {GetTokenErrorDisplay(@operator)} expecting {GetExpectedTokens(parser).ToString(parser.Vocabulary)}", null);
        for (var i = 0; i < operators.Through; i++)
        {
            parser.Consume();
        }

        EndErrorCondition(parser);
    }

    // how far ahead, past the blanks, a binary operator is that the parse does not expect here, and the last of the operators after it, when the end of the
    // statement follows them; none otherwise.
    private static (int At, int Through)? DanglingOperatorAhead(Parser parser)
    {
        var stream = (ITokenStream)parser.InputStream;
        var at = PastTheBlanks(stream, 1);
        if (!ModuleParser.BinaryOperators.Contains(stream.La(at)) || parser.GetExpectedTokens().Contains(stream.La(at)))
        {
            return null;
        }

        var through = at;
        for (var next = PastTheBlanks(stream, at + 1); ModuleParser.BinaryOperators.Contains(stream.La(next)) || stream.La(next) is VBALexer.NOT;
            next = PastTheBlanks(stream, next + 1))
        {
            through = next;
        }

        return EndsAStatement(stream.La(PastTheBlanks(stream, through + 1))) ? (at, through) : null;
    }

    /// <summary>
    /// Takes off the parser's channel each binary operator written right after an operand and right before a word of a block's header that no operand is:
    /// <c>Then</c> (<c>If x - Then</c>), <c>To</c> (<c>For i = 1 - To 2</c>), and a <c>Step</c> followed by its value (<c>For i = 1 To 2 - Step 1</c>).
    /// </summary>
    /// <remarks>
    /// The decision that reads the block looks past the operator to the end of the line, and fails: the block is no block, its body is read as statements of
    /// the block around it, and its end is a word that ends no block there. Without the operator, the header is the header it is, and the block is read as
    /// it is written; the operator is the one error of its statement (<see cref="OperatorsTakenOffReporter"/>). Valid code has no such operator:
    /// <c>Then</c> and <c>To</c> are reserved words (MS-VBAL §3.3.5.2), and an operation whose right operand is a variable named <c>Step</c> is followed by
    /// the end of the header, or by the For's own <c>Step</c>.
    /// </remarks>
    /// <param name="tokens">The module's tokens, before the parse reads them.</param>
    /// <returns>The operators taken off, in the order they are written.</returns>
    internal static IReadOnlyList<IToken> TakeOffOperatorsBeforeAWordOfAHeader(CommonTokenStream tokens)
    {
        tokens.Fill();
        var all = tokens.GetTokens();
        var taken = new List<IToken>();
        for (var index = 0; index < all.Count; index++)
        {
            if (!ModuleParser.BinaryOperators.Contains(all[index].Type) || !EndsAnOperand(Significant(all, index, -1)))
            {
                continue;
            }

            var word = Significant(all, index, +1);
            var beforeAHeaderWord = word?.Type switch
            {
                VBALexer.THEN or VBALexer.TO => true,
                VBALexer.STEP => IsTheValueOfAStep(all, word.TokenIndex),
                _ => false,
            };

            if (beforeAHeaderWord && all[index] is CommonToken token)
            {
                token.Channel = TokenConstants.HiddenChannel;
                taken.Add(token);
            }
        }

        return taken;
    }

    // the token next to the one at the index, past the blanks, in the direction; none past the start or the end of the module.
    private static IToken? Significant(IList<IToken> tokens, int index, int direction)
    {
        for (var at = index + direction; at >= 0 && at < tokens.Count; at += direction)
        {
            if (tokens[at].Type is not (VBALexer.WS or VBALexer.LINE_CONTINUATION))
            {
                return tokens[at];
            }
        }

        return null;
    }

    // whether an operand can end with the token: a name, a literal, a closing parenthesis or bracket. A word that begins an expression or a statement, an
    // operator, an opening parenthesis and a comma end none: the operator after them is unary, or the start of what is written.
    private static bool EndsAnOperand(IToken? token)
        => token is not null && !ModuleParser.BinaryOperators.Contains(token.Type) && !EndsAStatement(token.Type) && token.Type is not (VBALexer.LPAREN
            or VBALexer.COMMA or VBALexer.NOT or VBALexer.ADDRESSOF or VBALexer.NEW or VBALexer.TYPEOF or VBALexer.IF or VBALexer.ELSEIF or VBALexer.FOR
            or VBALexer.EACH or VBALexer.IN or VBALexer.TO or VBALexer.STEP or VBALexer.THEN or VBALexer.CASE or VBALexer.SELECT or VBALexer.WHILE
            or VBALexer.UNTIL or VBALexer.DO);

    // whether the Step at the index is a Step and its value: something follows it in its statement, and no other Step does. A Step that another Step
    // follows is a variable, the right operand of the operation.
    private static bool IsTheValueOfAStep(IList<IToken> tokens, int step)
    {
        if (Significant(tokens, step, +1) is not { } value || EndsAStatement(value.Type))
        {
            return false;
        }

        for (var at = step + 1; at < tokens.Count && !EndsAStatement(tokens[at].Type); at++)
        {
            if (tokens[at].Type == VBALexer.STEP)
            {
                return false;
            }
        }

        return true;
    }

    // nor a procedure's header, which begins the next procedure.
    protected override void ConsumeUntil(Parser recognizer, IntervalSet set)
    {
        var stream = (ITokenStream)recognizer.InputStream;
        for (var type = stream.La(1); !EndsAStatement(type) && !set.Contains(type) && !VBABaseParser.BeginsAProcedureHeader(stream); type = stream.La(1))
        {
            recognizer.Consume();
        }
    }
}

/// <summary>
/// Reports each operator <see cref="StatementBoundErrorStrategy.TakeOffOperatorsBeforeAWordOfAHeader"/> took off the parser's channel, where the parse
/// passes it: before the first token it reads after the operator, so the errors are in the order of their positions, and one statement has one error.
/// </summary>
/// <param name="parser">The parser whose parse passes the operators, and that reports them.</param>
/// <param name="operators">The operators taken off, in the order they are written.</param>
internal sealed class OperatorsTakenOffReporter(Parser parser, IReadOnlyList<IToken> operators) : IParseTreeListener
{
    private int _next;

    public void VisitTerminal(ITerminalNode node) => ReportBefore(node.Symbol.TokenIndex);

    public void VisitErrorNode(IErrorNode node) => ReportBefore(node.Symbol.TokenIndex);

    public void EnterEveryRule(ParserRuleContext ctx) { }

    public void ExitEveryRule(ParserRuleContext ctx) { }

    /// <summary>
    /// Reports the operators the parse did not pass: those after the last token it read.
    /// </summary>
    public void ReportTheRest() => ReportBefore(int.MaxValue);

    // a token the parse made up for one missing is at no index, and passes nothing.
    private void ReportBefore(int index)
    {
        while (_next < operators.Count && index > operators[_next].TokenIndex)
        {
            var @operator = operators[_next++];
            var word = ((ITokenStream)parser.InputStream).Get(NextOnTheChannel(@operator.TokenIndex));
            parser.NotifyErrorListeners(@operator, $"extraneous input '{@operator.Text}' before '{word.Text}'", null);
        }
    }

    // the index of the first token after the one at the index that the parser reads.
    private int NextOnTheChannel(int index)
    {
        var stream = (ITokenStream)parser.InputStream;
        var at = index + 1;
        while (at < stream.Size - 1 && (stream.Get(at).Channel != TokenConstants.DefaultChannel || stream.Get(at).Type is VBALexer.WS or VBALexer.LINE_CONTINUATION))
        {
            at++;
        }

        return at;
    }
}
