using RDCore.SDK.Model.Symbols.Operators;
﻿using Antlr4.Runtime;
using Antlr4.Runtime.Misc;
using Antlr4.Runtime.Tree;
using RDCore.Parsing;
using RDCore.Parsing.Syntax;
using RDCore.SDK;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Directives;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using RDCore.Runtime.LanguageCore.Errors;
using IntrinsicVBTypes = RDCore.SDK.Model.Types.IntrinsicVBTypes;
using VBTypeNames = RDCore.SDK.Model.Types.VBTypeNames;

namespace RDCore.Parsing.AST;

/// <summary>
/// A <em>listener</em> that builds the AST nodes representing all the directives and declarations in a module.
/// </summary>
/// <param name="moduleNode">The root AST module node.</param>
/// <param name="errors">Collects the token-semantic syntax errors this pass raises (e.g. literal overflow).</param>
internal class DeclarationsParseTreeListener(Uri sourceUri, ModuleNode moduleNode, ErrorListener errors) : VBAParserBaseListener, ISyntaxNodeProvider
{
    private readonly Uri _rootUri = sourceUri;
    private readonly ModuleNode _root = moduleNode;
    private readonly ErrorListener _errors = errors;
    private readonly Stack<DeclarationNodeBuilder> _builderStack = new([new(sourceUri, moduleNode.Identity)]);
    private DeclarationNodeBuilder CurrentBuilder => _builderStack.Peek();

    private SyntaxNodeId GetCurrentNodeId() => CurrentBuilder.AllocateChildId();

    public ImmutableArray<SyntaxNode> SyntaxNodes => [BuildModuleNode()];

    /// <summary>
    /// The number the module's next child id is given: where a part of the module parsed after this one starts numbering its nodes.
    /// </summary>
    public int NextModuleChildId
    {
        get => _builderStack.Last().NextChildId;
        set => _builderStack.Last().NextChildId = value;
    }

    /// <summary>
    /// Where the text the listener walks starts in the document: what a position read off a token, rather than off a rule the tree was anchored at, is offset by.
    /// </summary>
    public SourcePosition Anchor { get; init; }

    /// <summary>
    /// Tells the year of a date literal that has none.
    /// </summary>
    public required TimeProvider Clock { get; init; }

    // pathological nesting recurses through the expression rule to an uncatchable stack overflow;
    // this turns it into a catchable exception the boundary net degrades to a located failure.
    public override void EnterEveryRule([NotNull] ParserRuleContext context)
        => RuntimeHelpers.EnsureSufficientExecutionStack();

    // Every expression the grammar read leaves one node. This runs after the expression's own Exit handler: one that built nothing (a date literal that cannot
    // be read as a date) is kept as the text it is, and is a syntax error, so that the statement, the argument or the clause it is in is never
    // left out without a word.
    //
    // An expression a binary operator the parse could not read is written right after, at the end of its statement (ModuleParser.MarkDanglingOperators): the
    // operation, its right operand missing, is kept unbuilt with the expression in it, and not the expression alone, as if it were all the statement said.
    public override void ExitEveryRule([NotNull] ParserRuleContext context)
    {
        if (context is not VBAParser.ExpressionContext expression || !IsDeclarationPassExpression)
        {
            return;
        }

        if (!IsBuilt(expression) && !WasRefused(expression) && !IsInTrivia(expression))
        {
            ReportLeftOut(expression);
            CurrentBuilder.AddChild(BuildUnbuiltExpressionTrivia(expression, 0));
        }

        if (expression is { DanglingOperator: var (@operator, text) })
        {
            CurrentBuilder.AddChild(new UnbuiltExpressionTriviaNode(GetCurrentNodeId(), expression.GetSourceLocation(_rootUri, @operator), text,
                CurrentBuilder.PopLastChildren(1)));
        }
    }

    // whether the last node built is the expression's: it begins where the expression does, or after (the operand of a unary +). One that begins before is
    // what is written before the expression.
    private bool IsBuilt(VBAParser.ExpressionContext expression)
        => expression.Start is not { } start
            || CurrentBuilder.LastChild is { } last
                && last.SourceLocation.Range.Start.CompareTo(new SourcePosition(start.Line - 1, start.Column).AnchoredAt(expression.AnchorOffset)) >= 0;

    // whether the grammar did not read all of a rule: the parse reported an error there, and what is left of it builds what it can.
    private static bool WasRefused(IParseTree node)
        => node is IErrorNode or ParserRuleContext { exception: not null }
            || Enumerable.Range(0, node.ChildCount).Any(index => WasRefused(node.GetChild(index)));

    // an annotation is a comment, and the designer's part of a form module is not code: neither has a syntax error of the module.
    private static bool IsInTrivia(RuleContext? context)
    {
        for (; context is not null; context = context.Parent)
        {
            if (context is VBAParser.AnnotationContext or VBAParser.ModuleConfigContext)
            {
                return true;
            }
        }

        return false;
    }

    // reports what the grammar read and the tree leaves out. A statement has one syntax error: none is added to one that has an error already.
    private void ReportLeftOut(VBABaseParserRuleContext context)
    {
        if (!WasRefused(context) && !_errors.HasAnErrorInTheStatementOf(context))
        {
            _errors.Report(context.GetSourceLocation(_rootUri), VBCompileErrorId.SyntaxError, Exceptions.VBCompileError_SyntaxError_Verbose);
        }
    }

    public ModuleNode BuildModuleNode()
    {
        // ANTLR error recovery can leave scopes open (an Enter with no matching Exit); unwind to the
        // module builder so a module with syntax errors still yields whatever declarations parsed.
        while (_builderStack.Count > 1)
        {
            _builderStack.Pop();
        }
        return _root with { Children = [.. CurrentBuilder.GetChildren] };
    }

    private void OnEnterParent()
    {
        _builderStack.Push(new(_rootUri, GetCurrentNodeId()));
    }

    private void OnExitParent(Func<DeclarationNodeBuilder, SyntaxNode> provider)
    {
        // error recovery can fire an Exit with no matching Enter — never pop the module builder.
        if (_builderStack.Count <= 1)
        {
            return;
        }
        var node = provider.Invoke(_builderStack.Pop());
        CurrentBuilder.AddChild(node);
    }

    private bool _isInsideProcedure = false;
    private bool _isAfterArgsList = false;
    // `booleanExpression` is only ever an `If`/`ElseIf` condition (MS-VBAL §5.4.2.8) — narrow enough
    // to opt back into expression capture inside a procedure body without the general statement-body
    // pass this flag is waiting on (see EnterArgList's remarks).
    private int _isCapturingConditionExpression = 0;
    // `While`/`Do` (top form)/`With`'s own expression is a bare `expression` with no wrapper rule
    // like `booleanExpression` to hook — capture stays enabled from the construct's own Enter until
    // the very next `block` starts, which can only ever be that construct's own body (the expression
    // can't itself contain a block-bearing construct). EnterBlock only ever decrements what one of
    // these constructs incremented; a procedure body's own `block` never touches this counter.
    private int _isCapturingLoopHeaderExpression = 0;
    // a Const's value is part of its declaration wherever the declaration is, so a procedure-local one
    // needs the same capture window a condition expression gets: without it the declaration node came
    // out carrying only its As-type clause, and the constant had no value anywhere in the AST at all.
    private int _isCapturingConstantExpression = 0;
    // an annotation's arguments are its own wherever it is written: without this window, one in a procedure's body had none, and '@Ignore RDC00315
    // there read as an '@Ignore of every code.
    private int _isCapturingAnnotationArguments = 0;
    private bool IsDeclarationPassExpression => !_isInsideProcedure || !_isAfterArgsList
        || _isCapturingConditionExpression > 0 || _isCapturingLoopHeaderExpression > 0
        || _isCapturingConstantExpression > 0 || _isCapturingAnnotationArguments > 0;

    public override void EnterBooleanExpression([NotNull] VBAParser.BooleanExpressionContext context)
        => _isCapturingConditionExpression++;
    public override void ExitBooleanExpression([NotNull] VBAParser.BooleanExpressionContext context)
        => _isCapturingConditionExpression--;

    public override void EnterBlock([NotNull] VBAParser.BlockContext context)
    {
        if (_isCapturingLoopHeaderExpression > 0)
        {
            _isCapturingLoopHeaderExpression--;
        }
    }

    private void OnModuleOptionDirective(SourceLocation location, ModuleOptions value) 
        => CurrentBuilder.AddChild(new ModuleOptionDirectiveNode(GetCurrentNodeId(), location, value));
    private void OnTypeDefDirective(string token, SourceLocation location, IEnumerable<(char from, char? to)> mappings, DefTypeUniversalPrefixMapping? universalMapping = default)
    {
        var prefixMappings = (universalMapping is null ? [] : new[] { universalMapping }).Concat(
            mappings.Select(map => new DefTypePrefixMapping(map.from, map.to))).ToImmutableArray();
        CurrentBuilder.AddChild(new TypeDefDirectiveNode(GetCurrentNodeId(), location, token, prefixMappings));
    }

    public override void EnterAttributeStmt([NotNull] VBAParser.AttributeStmtContext context)
        => OnEnterParent();
    public override void ExitAttributeStmt([NotNull] VBAParser.AttributeStmtContext context)
        => OnExitParent(builder => builder.BuildAttributeDirective(context));
    // Trivia - the source that is not code: the file header, comments, annotations - is not a child of the node it sits beside, since it can be anywhere
    // (after any statement, inside a continued line) and the nodes' own shapes do not make room for it. It is kept apart, in document order, and whatever
    // expression the walk built inside it (the 1.0 of VERSION 1.0 CLASS, an annotation's argument) is kept with it and not left among the module's nodes.
    private readonly List<SyntaxNode> _trivia = [];
    private readonly List<AnnotationTriviaNode> _annotationsOfLine = [];
    private readonly HashSet<int> _erasedPlusSigns = [];

    /// <summary>The trivia of the module, in the order it is written.</summary>
    public ImmutableArray<SyntaxNode> Trivia
        => [.. _trivia.OrderBy(node => node.SourceLocation.Range.Start).ThenByDescending(node => node.SourceLocation.Range.End)];

    private void OnExitTrivia(SyntaxNode node)
    {
        // error recovery can fire an Exit with no matching Enter — never pop the module builder.
        if (_builderStack.Count > 1)
        {
            _builderStack.Pop();
            _trivia.Add(node);
        }
    }

    public override void EnterModuleHeader([NotNull] VBAParser.ModuleHeaderContext context)
        => OnEnterParent();
    public override void ExitModuleHeader([NotNull] VBAParser.ModuleHeaderContext context)
        => OnExitTrivia(BuildModuleHeaderTrivia(context));
    public override void EnterModuleConfigReferences([NotNull] VBAParser.ModuleConfigReferencesContext context)
        => OnEnterParent();
    public override void ExitModuleConfigReferences([NotNull] VBAParser.ModuleConfigReferencesContext context)
        => OnExitTrivia(BuildModuleHeaderTrivia(context));
    public override void EnterModuleConfig([NotNull] VBAParser.ModuleConfigContext context)
    {
        if (context.Parent is not VBAParser.ModuleConfigContext)
        {
            OnEnterParent();
        }
    }
    public override void ExitModuleConfig([NotNull] VBAParser.ModuleConfigContext context)
    {
        if (context.Parent is not VBAParser.ModuleConfigContext)
        {
            OnExitTrivia(BuildModuleHeaderTrivia(context));
        }
    }
    private ModuleHeaderTriviaNode BuildModuleHeaderTrivia(VBABaseParserRuleContext context)
        => new(GetCurrentNodeId(), context.GetSourceLocation(_rootUri), context.GetText());

    // An annotation line is a comment, as MS-VBA sees it, and is kept as one; each annotation on it is also a node of its own, inside the comment's range. The
    // annotations are read from the comment's tokens (AnnotationLineReader), and walked here as a part of the module, before the comment's own node.
    public override void ExitComment([NotNull] VBAParser.CommentContext context)
    {
        var line = AnnotationLineReader.Read(context, RuleDepthCeiling);
        if (line is not null)
        {
            ParseTreeWalker.Default.Walk(new AnchorOffsetListener(context.AnchorOffset), line.List);
            ParseTreeWalker.Default.Walk(this, line.List);
        }

        _trivia.Add(new CommentTriviaNode(GetCurrentNodeId(), context.GetSourceLocation(_rootUri), context.GetText()));
        // the text left over is the line's: every annotation of the line has it.
        _trivia.AddRange(_annotationsOfLine.Select(annotation => annotation with { Leftover = line?.Leftover }));
        _annotationsOfLine.Clear();
    }
    public override void ExitRemComment([NotNull] VBAParser.RemCommentContext context)
        => _trivia.Add(new CommentTriviaNode(GetCurrentNodeId(), context.GetSourceLocation(_rootUri), context.GetText()));

    /// <summary>
    /// How many rules the parse of an annotation line may be inside at once: the module parser's own (<see cref="ModuleParser.RuleDepthCeiling"/>).
    /// </summary>
    public int RuleDepthCeiling { get; init; } = StackDepthGuardListener.MaxRuleDepth;

    // Its arguments are its own, wherever it is written: in a procedure's body too, where the walk builds no other expression.
    public override void EnterAnnotation([NotNull] VBAParser.AnnotationContext context)
    {
        _isCapturingAnnotationArguments++;
        OnEnterParent();
    }
    public override void ExitAnnotation([NotNull] VBAParser.AnnotationContext context)
    {
        _isCapturingAnnotationArguments--;
        if (_builderStack.Count > 1)
        {
            // a comma after the last argument writes none: only an argument left out before a written one is a position of the list.
            var builder = _builderStack.Pop();
            while (builder.PeekLastChildren(1) is [MissingArgumentNode])
            {
                builder.PopLastChildren(1);
            }
            _annotationsOfLine.Add(builder.BuildAnnotationTriviaNode(context, AnnotationLocation(context)));
        }
    }
    public override void ExitOmittedAnnotationArg([NotNull] VBAParser.OmittedAnnotationArgContext context)
        => OnExpression(new MissingArgumentNode(GetCurrentNodeId(), context.GetSourceLocation(_rootUri)));

    // The annotation is what is written from its @ to the end of its name or of its arguments.
    private SourceLocation AnnotationLocation(VBAParser.AnnotationContext context)
    {
        var name = context.annotationName().SourceRange;
        var end = ((VBABaseParserRuleContext?)context.annotationArgList())?.SourceRange.End ?? name.End;
        return new(_rootUri, new SourceRange(new SourcePosition(name.Start.Line, Math.Max(0, name.Start.Character - 1)), end));
    }

    public override void ExitOptionBaseStmt([NotNull] VBAParser.OptionBaseStmtContext context)
    {
        // the number literal was already built as an expression when the walk left it; it is the directive's own operand, not a node of the module.
        if (CurrentBuilder.PeekLastChildren(1) is [LiteralExpressionNode])
        {
            CurrentBuilder.PopLastChildren(1);
        }
        var location = context.GetSourceLocation(_rootUri);
        // Option Base only accepts a bare 0 or 1; anything else the grammar's numberLiteral admits
        // (hex/oct/float, a suffix, an out-of-range value) is not base 1 and must not throw here. The parser reports a value that is refused.
        var isBase1 = int.TryParse(context.numberLiteral()?.GetText(), out var value) && value == 1;
        OnModuleOptionDirective(location, isBase1 ? ModuleOptions.OptionBase1 : ModuleOptions.OptionBase0);
    }
    public override void ExitOptionCompareStmt([NotNull] VBAParser.OptionCompareStmtContext context)
    {
        var location = context.GetSourceLocation(_rootUri);
        var value = context.TEXT() is not null ? ModuleOptions.OptionCompareText
                : context.DATABASE() is not null ? ModuleOptions.OptionCompareDatabase
                : ModuleOptions.OptionCompareBinary;

        OnModuleOptionDirective(location, value);
    }
    public override void ExitOptionExplicitStmt([NotNull] VBAParser.OptionExplicitStmtContext context)
    {
        var location = context.GetSourceLocation(_rootUri);
        OnModuleOptionDirective(location, ModuleOptions.OptionExplicit);
    }
    public override void ExitOptionPrivateModuleStmt([NotNull] VBAParser.OptionPrivateModuleStmtContext context)
    {
        var location = context.GetSourceLocation(_rootUri);
        OnModuleOptionDirective(location, ModuleOptions.OptionPrivateModule);
    }
    public override void ExitDefDirective([NotNull] VBAParser.DefDirectiveContext context)
    {
        var token = context.defType().GetText();
        var location = context.GetSourceLocation(_rootUri);

        DefTypeUniversalPrefixMapping? universalMapping = default;
        var mappings = new List<(char, char?)>([]);
        foreach (var spec in context.letterSpec())
        {
            if (spec.universalLetterRange() is not null)
            {
                universalMapping = new();
            }
            else if(spec.letterRange() is VBAParser.LetterRangeContext rangeContext)
            {
                var from = rangeContext.singleLetter()[0].GetText()[0];
                var to = rangeContext.singleLetter()[1].GetText()[0];
                mappings.Add(new(from, to));
            }
            else if (spec.singleLetter() is VBAParser.SingleLetterContext specContext)
            {
                mappings.Add(new(specContext.GetText()[0], null));
            }
        }
        OnTypeDefDirective(token, location, mappings, universalMapping);
    }

    public override void EnterImplementsStmt([NotNull] VBAParser.ImplementsStmtContext context) 
        => OnEnterParent();
    public override void ExitImplementsStmt([NotNull] VBAParser.ImplementsStmtContext context)
        => OnExitParent(builder => builder.BuildImplementsDirective(context));


    public override void EnterDeclareStmt([NotNull] VBAParser.DeclareStmtContext context)
        => OnEnterParent();
    public override void ExitDeclareStmt([NotNull] VBAParser.DeclareStmtContext context)
        => OnExitParent(builder => builder.BuildExternalDeclaration(context));

    public override void EnterEventStmt([NotNull] VBAParser.EventStmtContext context)
        => OnEnterParent();
    public override void ExitEventStmt([NotNull] VBAParser.EventStmtContext context)
        => OnExitParent(builder => builder.BuildEventDeclaration(context));

    public override void EnterUdtDeclaration([NotNull] VBAParser.UdtDeclarationContext context)
        => OnEnterParent();
    public override void ExitUdtDeclaration([NotNull] VBAParser.UdtDeclarationContext context)
        => OnExitParent(builder => builder.BuildUserDefinedTypeDeclaration(context));

    public override void EnterUdtMember([NotNull] VBAParser.UdtMemberContext context)
        => OnEnterParent();
    public override void ExitUdtMember([NotNull] VBAParser.UdtMemberContext context)
    {
        // a field can be a fixed-size array (MS-VBAL §5.2.3.3), whose bounds are captured as a variable's are.
        var arrayDim = context.untypedNameMemberDeclaration()?.optionalArrayClause()?.arrayDim();
        var bounds = CaptureDimBounds(arrayDim);
        OnExitParent(builder => builder.BuildUserDefinedTypeMember(context, arrayDim, bounds));
    }

    public override void EnterEnumerationStmt([NotNull] VBAParser.EnumerationStmtContext context)
        => OnEnterParent();
    public override void ExitEnumerationStmt([NotNull] VBAParser.EnumerationStmtContext context)
        => OnExitParent(builder => builder.BuildEnumDeclaration(context));

    public override void EnterEnumerationStmt_Constant([NotNull] VBAParser.EnumerationStmt_ConstantContext context)
        => OnEnterParent();

    public override void ExitEnumerationStmt_Constant([NotNull] VBAParser.EnumerationStmt_ConstantContext context)
        => OnExitParent(builder => builder.BuildEnumConstDeclaration(context));

    public override void EnterVariableSubStmt([NotNull] VBAParser.VariableSubStmtContext context)
        => OnEnterParent();
    public override void ExitVariableSubStmt([NotNull] VBAParser.VariableSubStmtContext context)
    {
        // recovery can leave Parent.Parent not pointing at the VariableStmt that carries the
        // visibility / Static token (`variableStmt : (DIM | STATIC | variableVisibility) ...`).
        var parent = context.Parent?.Parent as VBAParser.VariableStmtContext;
        var modifier = NodeBuilder.ParseAccessModifier(parent?.variableVisibility()?.GetText());
        var isStatic = parent?.STATIC() is not null;

        // the bounds of a fixed-size array are constant expressions (MS-VBAL §5.2.3.1.3), which only the listener can walk
        // into nodes. Captured before the declaration's own builder is popped, over a subtree this Exit has already passed.
        var isFirst = (context.Parent as VBAParser.VariableListStmtContext)?.variableSubStmt(0) == context;

        // a declarator the parse found no name in (Dim For As Long) declares nothing, and is kept as the text it is, as a statement no rule reads is: the
        // statement, for its first declarator.
        if (context.identifier() is null)
        {
            VBABaseParserRuleContext unread = isFirst && parent is not null ? parent : context;
            var (written, text) = ThroughTheRestOfTheStatement(unread);
            OnExitParent(_ => new UnbuiltStatementTriviaNode(GetCurrentNodeId(), written, text, []));
            return;
        }

        var bounds = CaptureDimBounds(context.arrayDim());
        var location = DeclaratorLocation(context, parent, isFirst);
        OnExitParent(builder => builder.BuildVariableDeclaration(context, modifier, isStatic, location, bounds));
    }

    // A rule the parse stopped in, with the tokens after it that the recovery read as the rest of its statement (`As Long` after `Dim For`): they are the
    // statement's, to its end, wherever in the tree the recovery put them. A declarator's are its own up to the comma before the next one.
    private (SourceLocation Location, string Text) ThroughTheRestOfTheStatement(VBABaseParserRuleContext rule)
    {
        ITerminalNode? last = null;
        var declarator = rule is VBAParser.VariableSubStmtContext;
        for (IParseTree child = rule; child.Parent is ParserRuleContext ancestor; child = ancestor)
        {
            var index = ancestor.children.IndexOf(child);
            foreach (var sibling in ancestor.children.Skip(index + 1))
            {
                foreach (var terminal in TerminalsOf(sibling))
                {
                    if (terminal.Symbol.Type is VBALexer.NEWLINE or VBALexer.COLON or VBALexer.SINGLEQUOTE or VBALexer.REM or TokenConstants.Eof
                        || declarator && terminal.Symbol.Type == VBALexer.COMMA)
                    {
                        return Through(rule, last);
                    }

                    if (terminal.Symbol.Type is not (VBALexer.WS or VBALexer.LINE_CONTINUATION))
                    {
                        last = terminal;
                    }
                }
            }

            // the end of the statement is the sibling of the statement itself, in its block or its module's declarations.
            if (child is VBAParser.BlockStmtContext or VBAParser.ModuleDeclarationsElementContext)
            {
                break;
            }
        }

        return Through(rule, last);
    }

    private (SourceLocation Location, string Text) Through(VBABaseParserRuleContext rule, ITerminalNode? last)
        => last is null || rule.Start is null
            ? (rule.GetSourceLocation(_rootUri), rule.GetText())
            : (rule.GetSourceLocation(_rootUri, last.Symbol), rule.Start.InputStream.GetText(Interval.Of(rule.Start.StartIndex, last.Symbol.StopIndex)));

    private static IEnumerable<ITerminalNode> TerminalsOf(IParseTree node)
    {
        if (node is ITerminalNode terminal)
        {
            yield return terminal;
            yield break;
        }

        for (var i = 0; i < node.ChildCount; i++)
        {
            foreach (var descendant in TerminalsOf(node.GetChild(i)))
            {
                yield return descendant;
            }
        }
    }

    // Where a declarator is written. The keywords of a statement (`Dim`, `Static`, `Private Const`) are in front of the first of its declarators and belong to no other,
    // so the first one's range begins where the statement does: the source is the text of its nodes, keywords included.
    private SourceLocation DeclaratorLocation(VBABaseParserRuleContext declarator, VBABaseParserRuleContext? statement, bool isFirst)
    {
        var range = declarator.SourceRange;
        return new(_rootUri, isFirst && statement is not null ? new SourceRange(statement.SourceRange.Start, range.End) : range);
    }

    // `dim-spec = [lower-bound "To"] upper-bound`, one per dimension; none for a dynamic array.
    private ImmutableArray<(ExpressionNode? Lower, ExpressionNode? Upper)> CaptureDimBounds(VBAParser.ArrayDimContext? arrayDim)
    {
        if (arrayDim?.boundsList() is not { } boundsList)
        {
            return [];
        }

        var dimensions = ImmutableArray.CreateBuilder<(ExpressionNode?, ExpressionNode?)>();
        foreach (var spec in boundsList.dimSpec())
        {
            dimensions.Add((
                CaptureIsolatedExpression(spec.lowerBound()?.constantExpression()?.expression()),
                CaptureIsolatedExpression(spec.upperBound()?.constantExpression()?.expression())));
        }

        return dimensions.ToImmutable();
    }

    public override void EnterConstSubStmt([NotNull] VBAParser.ConstSubStmtContext context)
    {
        _isCapturingConstantExpression++;
        OnEnterParent();
    }
    public override void ExitConstSubStmt([NotNull] VBAParser.ConstSubStmtContext context)
    {
        _isCapturingConstantExpression--;
        var parent = context.Parent as VBAParser.ConstStmtContext;
        var modifier = NodeBuilder.ParseAccessModifier(parent?.variableVisibility()?.GetText());
        var location = DeclaratorLocation(context, parent, parent?.constSubStmt(0) == context);
        OnExitParent(builder => builder.BuildConstDeclaration(context, _isInsideProcedure ? ConstKind.Local : ConstKind.ModuleMember, modifier, location));
    }

    // one node per `ReDim` target, built wherever the statement parses — no position guard, like
    // every other declaration listener: the AST has to round-trip, and a `ReDim` outside a
    // procedure body is a downstream compile error ("Only comments may appear after End Sub…"), not
    // a syntax error and not a reason to drop the node. (Today the grammar can't recover a stray
    // statement between members, so the context is only reached inside a procedure body. Nested
    // inside If/ElseIf/Else/While/Do/For/ForEach/Select Case it parents to that branch's own Body —
    // SymbolBuilder.BuildLocals walks the whole body, not just the member's immediate children, to
    // still find it.)
    public override void EnterRedimVariableDeclaration([NotNull] VBAParser.RedimVariableDeclarationContext context)
        => OnEnterParent();
    public override void ExitRedimVariableDeclaration([NotNull] VBAParser.RedimVariableDeclarationContext context)
    {
        // recovery can leave Parent.Parent not pointing at the redimStmt that carries `Preserve`.
        var statement = context.Parent?.Parent as VBAParser.RedimStmtContext;
        var isPreserve = statement?.PRESERVE() is not null;
        var location = DeclaratorLocation(context, statement, (context.Parent as VBAParser.RedimDeclarationListContext)?.redimVariableDeclaration(0) == context);

        // the bounds are captured here rather than inside the builder because a ReDim's are ordinary
        // run-time expressions (MS-VBAL §5.4.3.3) and only the listener can walk a subtree into nodes. This
        // runs before the redim's own builder is popped, over a subtree this Exit has already passed.
        var bounds = CaptureRedimBounds(context);

        // the target is an expression - `a`, `obj.Buffer`, `.Buffer` - to evaluate for the array it holds and to write the new one back through.
        var target = CaptureIsolatedExpression(IndexedCallee(context.expression()));

        OnExitParent(builder => builder.BuildRedimDeclaration(context, isPreserve, bounds, target, location));
    }

    // the callee of an `x(...)` index expression, whichever of the two index shapes it took.
    private static VBAParser.LExpressionContext? IndexedCallee(VBAParser.ExpressionContext? expression)
        => (expression as VBAParser.LExprContext)?.lExpression() switch
        {
            VBAParser.IndexExprContext index => index.lExpression(),
            VBAParser.WhitespaceIndexExprContext index => index.lExpression(),
            _ => null,
        };

    // `dynamic-dim-spec = [dynamic-lower-bound "To"] dynamic-upper-bound`, one per dimension. They arrive as
    // an index expression's argument list, `x(1 To n)` being indistinguishable from a call until the ReDim
    // keyword says otherwise.
    private ImmutableArray<RedimDimensionNode> CaptureRedimBounds(VBAParser.RedimVariableDeclarationContext context)
    {
        if (IndexedArguments(context.expression()) is not { } arguments)
        {
            return [];
        }

        var dimensions = ImmutableArray.CreateBuilder<RedimDimensionNode>();
        foreach (var argument in arguments)
        {
            if (argument.positionalArgument()?.argumentExpression() is not { } expression)
            {
                // a named argument, or one left out among others, is not a dimension. `ReDim a()` writes none, and leaves none out.
                if (argument.missingArgument() is null || arguments.Length > 1)
                {
                    ReportLeftOut(argument);
                }

                continue;
            }

            // `lower To upper`, or the upper bound alone.
            var upperBound = expression.upperBoundArgumentExpression();
            var lower = upperBound is null ? null : CaptureIsolatedExpression(expression.expression());
            var upper = CaptureIsolatedExpression(upperBound?.expression() ?? expression.expression());

            if (upper is not null)
            {
                dimensions.Add(new RedimDimensionNode(
                    GetCurrentNodeId(), argument.GetSourceLocation(_rootUri), lower, upper));
            }
            else
            {
                // `ReDim a(AddressOf F)`: not a dimension either.
                ReportLeftOut(argument);
            }
        }

        return dimensions.ToImmutable();
    }

    // the argument list of an `x(...)` index expression, whichever of the two index shapes it took.
    private static VBAParser.ArgumentContext[]? IndexedArguments(VBAParser.ExpressionContext? expression)
        => ((expression as VBAParser.LExprContext)?.lExpression() switch
        {
            VBAParser.IndexExprContext index => index.argumentList(),
            VBAParser.WhitespaceIndexExprContext index => index.argumentList(),
            _ => null,
        })?.argument();

    // `If`/`ElseIf`/`Else` (MS-VBAL §5.4.2.8) — each branch's own scope collects its condition (when
    // it has one) followed by whatever the branch body captures today (declarations only; the general
    // statement-body pass is still to come). A branch missing its condition (recovery) builds nothing,
    // matching ExitAsTypeClause's "don't build a broken node" precedent.
    public override void EnterIfStmt([NotNull] VBAParser.IfStmtContext context)
        => OnEnterParent();
    public override void ExitIfStmt([NotNull] VBAParser.IfStmtContext context)
        => OnExitParentIfBuilt(builder => builder.BuildIfBlock(context));

    public override void EnterElseIfBlock([NotNull] VBAParser.ElseIfBlockContext context)
        => OnEnterParent();
    public override void ExitElseIfBlock([NotNull] VBAParser.ElseIfBlockContext context)
        => OnExitParentIfBuilt(builder => builder.BuildElseIfBlock(context));

    public override void EnterElseBlock([NotNull] VBAParser.ElseBlockContext context)
        => OnEnterParent();
    public override void ExitElseBlock([NotNull] VBAParser.ElseBlockContext context)
        => OnExitParent(builder => builder.BuildElseBlock(context));

    // Single-line `If` (MS-VBAL §5.4.2.9) — same push/pop-a-scope technique as the block form above,
    // so the condition and Then/Else bodies build the exact same way with no extra capture logic.
    // `LabelGoTo` is read directly from `context` here (not via an Enter/Exit hook on `listOrLabel`
    // itself) because an Enter callback fires before the rule's own children exist yet — same reason
    // ExitStatementLabelDefinition reads its `lineNumberLabel` straight off the context below.
    public override void EnterIfWithNonEmptyThen([NotNull] VBAParser.IfWithNonEmptyThenContext context)
        => OnEnterParent();
    public override void ExitIfWithNonEmptyThen([NotNull] VBAParser.IfWithNonEmptyThenContext context)
    {
        var labelGoTo = LabelGoTo(context.listOrLabel()?.lineNumberLabel());
        OnExitParentIfBuilt(builder => builder.BuildInlineIfStatement(context, labelGoTo));
    }

    public override void EnterIfWithEmptyThen([NotNull] VBAParser.IfWithEmptyThenContext context)
        => OnEnterParent();
    public override void ExitIfWithEmptyThen([NotNull] VBAParser.IfWithEmptyThenContext context)
        => OnExitParentIfBuilt(builder => builder.BuildInlineIfStatement(context, null));

    public override void EnterSingleLineElseClause([NotNull] VBAParser.SingleLineElseClauseContext context)
        => OnEnterParent();
    public override void ExitSingleLineElseClause([NotNull] VBAParser.SingleLineElseClauseContext context)
    {
        var labelGoTo = LabelGoTo(context.listOrLabel()?.lineNumberLabel());
        OnExitParent(builder => builder.BuildInlineElseBlock(context, labelGoTo));
    }

    // `If x Then 100` / its Else-branch equivalent: MS-VBAL specifies a bare line-number target as
    // equivalent to a GoTo statement targeting that line — synthesized directly, since `lineNumberLabel`
    // is a bare signed number, never reached through the normal `expression` chain.
    //
    // Known, deliberately-unfixed residual (adversarial review PRs #208-224, "worth knowing"): the id
    // this mints is allocated HERE, after any real `sameLineStatement`s that precede it in source have
    // already consumed their own slots — but the resulting GoToStatementNode is then *prepended* to the
    // body ahead of them (see BuildInlineIfStatement/BuildInlineElseBlock). Its id therefore sorts AFTER
    // a statement it textually precedes. Ids stay globally unique either way (verified in
    // SyntaxNodeIdUniquenessTests), so this is an ordering quirk, not a correctness bug — but fixing it
    // properly needs the label's slot reserved at EnterListOrLabel time, before any sameLineStatement
    // can claim one, and single-line If can nest inside its own Then-branch (`If a Then If b Then y`),
    // so a single reserved-id field would get clobbered by the inner statement's own reservation before
    // the outer one consumes it — a stack, keyed to the same Enter/Exit pair as the reservation, is the
    // right fix and wasn't judged worth the added state for how rare "a bare line-number label followed
    // by more colon-separated statements" is in practice.
    private GoToStatementNode? LabelGoTo(VBAParser.LineNumberLabelContext? context)
    {
        if (context is null)
        {
            return null;
        }

        var location = context.GetSourceLocation(_rootUri);
        var (value, overflow) = NumericLiteral.Resolve(context.numberLiteral()?.GetText() ?? string.Empty);
        if (overflow)
        {
            _errors.Report(location, VBCompileErrorId.NumericLiteralOverflow, Exceptions.VBCompileError_NumericLiteralOverflow_Verbose);
        }
        if (context.MINUS() is not null && NumericLiteral.Negate(value) is { } negated)
        {
            value = negated;
        }

        var id = GetCurrentNodeId();
        return new GoToStatementNode(id, location, new LiteralExpressionNode(id.Add(0), location, value));
    }

    // `While...Wend` (MS-VBAL 5.4.2.18). The condition has no wrapper rule, so
    // _isCapturingLoopHeaderExpression (cleared by the loop's own EnterBlock) opts it into capture.
    public override void EnterWhileWendStmt([NotNull] VBAParser.WhileWendStmtContext context)
    {
        OnEnterParent();
        _isCapturingLoopHeaderExpression++;
    }
    public override void ExitWhileWendStmt([NotNull] VBAParser.WhileWendStmtContext context)
    {
        OnExitParentIfBuilt(builder => builder.BuildWhileWendStatement(context));
        // recovery can reach Exit without the body's Block ever starting (and so never consuming the
        // increment above) — clear defensively rather than let a stale "capturing" state leak forward.
        _isCapturingLoopHeaderExpression = 0;
    }

    // `With...End With` (MS-VBAL 5.4.2.21) — same shape and same capture trick as While: a bare
    // expression always precedes the body's block, with no ambiguity to resolve at Exit.
    public override void EnterWithStmt([NotNull] VBAParser.WithStmtContext context)
    {
        OnEnterParent();
        _isCapturingLoopHeaderExpression++;
    }
    public override void ExitWithStmt([NotNull] VBAParser.WithStmtContext context)
    {
        OnExitParentIfBuilt(builder => builder.BuildWithStatement(context));
        _isCapturingLoopHeaderExpression = 0;
    }

    // `Do...Loop` (MS-VBAL 5.4.2.5-7): one grammar rule, three unlabeled alternatives (no condition;
    // condition before the body; condition after it) dispatched here into 5 node types. Which
    // alternative matched isn't knowable at Enter (nothing has been parsed yet), and the trailing form
    // puts its condition *after* the body's own block — so the "capture until the next EnterBlock"
    // trick doesn't fit. Instead the condition, if any, is captured once everything is known, at Exit.
    public override void EnterDoLoopStmt([NotNull] VBAParser.DoLoopStmtContext context)
        => OnEnterParent();
    public override void ExitDoLoopStmt([NotNull] VBAParser.DoLoopStmtContext context)
        => OnExitParentIfBuilt(builder => builder.BuildDoLoopStatement(context, CaptureIsolatedExpression(context.expression())));

    // `For...Next` (MS-VBAL 5.4.2.9). The control-variable assignment `i = 1` is parsed as ONE
    // `expression` — the grammar's own comment explains why ("expression EQ expression refactored to
    // expression to allow SLL") — so it arrives as a top-level `=` VBBinaryOperatorExpressionNode that
    // BuildForStatement splits into Control (Left) / Start (Right). The body uses `unterminatedBlock`,
    // not `block`, and can be entirely absent (an empty-bodied loop) — a live capture window bounded
    // by its Enter isn't reliable there, so CaptureIsolatedExpression handles all four expressions.
    public override void EnterForNextStmt([NotNull] VBAParser.ForNextStmtContext context)
        => OnEnterParent();
    public override void ExitForNextStmt([NotNull] VBAParser.ForNextStmtContext context)
    {
        var assignment = CaptureIsolatedExpression(context.expression(0));
        var end = CaptureIsolatedExpression(context.expression(1));
        var step = CaptureIsolatedExpression(context.stepStmt()?.expression());
        var next = CaptureIsolatedExpression(context.expression(2));
        OnExitParentIfBuilt(builder => builder.BuildForStatement(context, assignment, end, step, next));

        // `For i To 3`: the grammar reads any expression before the To, and only one that assigns the control variable makes a loop.
        if (assignment is not null && DeclarationNodeBuilder.ControlAndStart(assignment) is null)
        {
            ReportLeftOut(context.expression(0));
        }
    }

    // `For Each...Next` (MS-VBAL 5.4.2.9). Same body/capture shape as For; no assignment to split —
    // the control variable and the collection are two independent expressions.
    public override void EnterForEachStmt([NotNull] VBAParser.ForEachStmtContext context)
        => OnEnterParent();
    public override void ExitForEachStmt([NotNull] VBAParser.ForEachStmtContext context)
    {
        var control = CaptureIsolatedExpression(context.expression(0));
        var collection = CaptureIsolatedExpression(context.expression(1));
        var next = CaptureIsolatedExpression(context.expression(2));
        OnExitParentIfBuilt(builder => builder.BuildForEachStatement(context, control, collection, next));
    }

    // `Select Case` (MS-VBAL 5.4.2.10). Every expression here — the control expression, and each
    // Case line's range clause(s) — uses CaptureIsolatedExpression uniformly: a Case line can carry
    // several comma-separated range clauses with no single reliable boundary rule between them, so
    // the live-window trick doesn't fit any better here than it did for Do/For.
    public override void EnterSelectCaseStmt([NotNull] VBAParser.SelectCaseStmtContext context)
        => OnEnterParent();
    public override void ExitSelectCaseStmt([NotNull] VBAParser.SelectCaseStmtContext context)
        => OnExitParentIfBuilt(builder => builder.BuildSelectCaseStatement(context, CaptureIsolatedExpression(context.selectExpression()?.expression())));

    public override void EnterCaseClause([NotNull] VBAParser.CaseClauseContext context)
        => OnEnterParent();
    public override void ExitCaseClause([NotNull] VBAParser.CaseClauseContext context)
    {
        var rangeClauses = context.rangeClause()
            .Select(CaptureRangeClause)
            .Where(clause => clause is not null)
            .Select(clause => clause!)
            .ToImmutableArray();
        OnExitParentIfBuilt(builder => builder.BuildCaseExpression(context, rangeClauses));
    }

    public override void EnterCaseElseClause([NotNull] VBAParser.CaseElseClauseContext context)
        => OnEnterParent();
    public override void ExitCaseElseClause([NotNull] VBAParser.CaseElseClauseContext context)
        => OnExitParent(builder => builder.BuildCaseElseClause(context));

    // A `rangeClause` is one of three independent shapes (MS-VBAL 5.4.2.10): a `To` range, a
    // comparison, or a plain value. `_children`-position-based IDs don't apply here (these clauses are
    // never added to a builder's children — they're returned, since a Case line can have several), so
    // each clause gets its own id nested under the case clause's own current slot.
    private CaseRangeClauseNode? CaptureRangeClause(VBAParser.RangeClauseContext context, int index)
    {
        var id = GetCurrentNodeId().Add(index);
        var location = context.GetSourceLocation(_rootUri);

        if (context.selectStartValue() is { } startValue && context.selectEndValue() is { } endValue)
        {
            var start = CaptureIsolatedExpression(startValue.expression());
            var end = CaptureIsolatedExpression(endValue.expression());
            return start is null || end is null ? null : new CaseToRangeClauseNode(id, location, start, end);
        }
        if (context.comparisonOperator() is { } comparison)
        {
            var value = CaptureIsolatedExpression(context.expression());
            return value is null ? null : new CaseComparisonRangeClauseNode(id, location, ToComparisonToken(comparison), value);
        }

        var plainValue = CaptureIsolatedExpression(context.expression());
        return plainValue is null ? null : new CaseValueRangeClauseNode(id, location, plainValue);
    }

    private static string ToComparisonToken(VBAParser.ComparisonOperatorContext context)
        => context.EQ() is not null ? Tokens.CompareEqualOp
            : context.NEQ() is not null ? Tokens.CompareNotEqualOp
            : context.GT() is not null ? Tokens.CompareGreaterThanOp
            : context.GEQ() is not null ? Tokens.CompareGreaterThanOrEqualOp
            : context.LT() is not null ? Tokens.CompareLessThanOp
            : context.LEQ() is not null ? Tokens.CompareLessThanOrEqualOp
            : context.IS() is not null ? Tokens.CompareIsOp
            : context.LIKE() is not null ? Tokens.CompareLikeOp
            : context.GetText();

    // Fixed-keyword statements with a positional argument list (MS-VBAL §5.4.5 File Statements, plus
    // Erase/Name/RaiseEvent) — none of these have a body, so unlike every other construct in this
    // listener there's no scope to push: the node is built directly and added to whatever's currently
    // the active builder (OnExpression), exactly like a leaf expression would be. A capture that comes
    // back null (an optional argument genuinely absent, or a deep recovery failure) is simply omitted
    // from Inputs rather than aborting the whole statement — these arguments don't gate one another.
    public override void ExitEraseStmt([NotNull] VBAParser.EraseStmtContext context)
        => OnKeywordStatement(Tokens.Erase, context, [.. context.expression().Select(CaptureIsolatedExpression)]);

    public override void ExitNameStmt([NotNull] VBAParser.NameStmtContext context)
        => OnKeywordStatement(Tokens.Name, context, CaptureIsolatedExpression(context.expression(0)), CaptureIsolatedExpression(context.expression(1)));

    // the event name is a bare identifier, not an expression — synthesized directly as a
    // SimpleNameExpressionNode rather than routed through CaptureIsolatedExpression. Same double-
    // invocation quirk as ExitOnErrorStmt: a bare `RaiseEvent` first calls Exit with
    // context.exception set (identifier() null, harmless), then again after recovery with exception
    // cleared and identifier() non-null but an EMPTY, zero-width rule match (Start.TokenIndex >
    // Stop.TokenIndex) standing in for the name the source never had — GetText() reliably reports ""
    // for that synthesized span, unlike a real (however short) identifier.
    public override void ExitRaiseEventStmt([NotNull] VBAParser.RaiseEventStmtContext context)
    {
        if (context.exception is not null)
        {
            return;
        }
        if (context.identifier() is not { } identifier || identifier.GetText().Length == 0)
        {
            // a bare `RaiseEvent` with no name (recovery) — the grammar's own event name is mandatory.
            CurrentBuilder.AddChild(BuildUnbuiltStatementTrivia(context));
            return;
        }
        var id = GetCurrentNodeId();
        var eventName = new SimpleNameExpressionNode(id.Add(0), identifier.GetSourceLocation(_rootUri), identifier.Name(), identifier.TypeHint(), identifier.IsBracketed());
        var arguments = context.eventArgumentList()?.eventArgument().Select((argument, index) => CaptureEventArgument(id.Add(0).Add(index), argument)) ?? [];
        var inputs = new ExpressionNode?[] { eventName }.Concat(arguments).Where(input => input is not null).Cast<SyntaxNode>().ToImmutableArray();
        CurrentBuilder.AddChild(new KeywordStatementNode(id, context.GetSourceLocation(_rootUri), Tokens.RaiseEvent, inputs));
    }

    // MS-VBAL §5.4.2.20: `event-argument = expression` - there is no ByVal in it, and RaiseEvent is never the invocation of
    // an external procedure, the only argument list §5.6.13.1 lets one into. So the keyword is a token the grammar of
    // this statement cannot place: a syntax error. It stays in the tree all the same, as it does anywhere it is written.
    private ExpressionNode? CaptureEventArgument(SyntaxNodeId id, VBAParser.EventArgumentContext argument)
    {
        var expression = CaptureIsolatedExpression(argument.expression());
        if (argument.BYVAL() is null)
        {
            return expression;
        }

        _errors.Report(argument.GetSourceLocation(_rootUri), VBCompileErrorId.SyntaxError, Exceptions.VBCompileError_RaiseEventByVal_Verbose);
        return expression is null ? null : new ByValArgumentExpressionNode(id, argument.GetSourceLocation(_rootUri), expression);
    }

    public override void ExitCloseStmt([NotNull] VBAParser.CloseStmtContext context)
        => OnKeywordStatement(Tokens.Close, context, CaptureFileNumbers(context.fileNumberList()));

    // End (not a MS-VBAL-numbered statement), Stop (§5.4.2.11), and Exit (§5.4.2.5/.7/.17-19) are all
    // keyword-only, zero-argument statements: same KeywordStatementNode shape as Close, no dedicated
    // node type needed.
    public override void ExitEndStmt([NotNull] VBAParser.EndStmtContext context)
        => OnKeywordStatement(Tokens.End, context);

    public override void ExitStopStmt([NotNull] VBAParser.StopStmtContext context)
        => OnKeywordStatement(Tokens.Stop, context);

    public override void ExitExitStmt([NotNull] VBAParser.ExitStmtContext context)
    {
        var token = context.EXIT_DO() is not null ? Tokens.ExitDo
            : context.EXIT_FOR() is not null ? Tokens.ExitFor
            : context.EXIT_FUNCTION() is not null ? Tokens.ExitFunction
            : context.EXIT_PROPERTY() is not null ? Tokens.ExitProperty
            : context.EXIT_SUB() is not null ? Tokens.ExitSub
            : context.GetText();
        OnKeywordStatement(token, context);
    }

    // GoTo/GoSub/Return (MS-VBAL §5.4.2.12/.14/.15) — simple, unconditional branching statements.
    public override void ExitGoToStmt([NotNull] VBAParser.GoToStmtContext context)
    {
        if (CaptureIsolatedExpression(context.expression()) is not { } label)
        {
            return;
        }
        CurrentBuilder.AddChild(new GoToStatementNode(GetCurrentNodeId(), context.GetSourceLocation(_rootUri), label));
    }

    public override void ExitGoSubStmt([NotNull] VBAParser.GoSubStmtContext context)
    {
        if (CaptureIsolatedExpression(context.expression()) is not { } label)
        {
            return;
        }
        CurrentBuilder.AddChild(new GoSubStatementNode(GetCurrentNodeId(), context.GetSourceLocation(_rootUri), label));
    }

    public override void ExitReturnStmt([NotNull] VBAParser.ReturnStmtContext context)
        => CurrentBuilder.AddChild(new ReturnStatementNode(GetCurrentNodeId(), context.GetSourceLocation(_rootUri)));

    // On...GoTo/On...GoSub (§5.4.2.13/.16): `On expression GoTo|GoSub label (, label)*`. expression(0)
    // is the selector; every remaining expression() is a label, same "just an expression naming or
    // numbering one" convention as GoTo/GoSub's own single-label form above.
    public override void ExitOnGoToStmt([NotNull] VBAParser.OnGoToStmtContext context)
    {
        var expressions = context.expression();
        if (CaptureIsolatedExpression(expressions.FirstOrDefault()) is not { } selector)
        {
            return;
        }
        var labels = expressions.Skip(1).Select(CaptureIsolatedExpression).OfType<ExpressionNode>().ToImmutableArray();
        CurrentBuilder.AddChild(new OnGoToStatementNode(GetCurrentNodeId(), context.GetSourceLocation(_rootUri), selector, labels));
    }

    public override void ExitOnGoSubStmt([NotNull] VBAParser.OnGoSubStmtContext context)
    {
        var expressions = context.expression();
        if (CaptureIsolatedExpression(expressions.FirstOrDefault()) is not { } selector)
        {
            return;
        }
        var labels = expressions.Skip(1).Select(CaptureIsolatedExpression).OfType<ExpressionNode>().ToImmutableArray();
        CurrentBuilder.AddChild(new OnGoSubStatementNode(GetCurrentNodeId(), context.GetSourceLocation(_rootUri), selector, labels));
    }

    // `On Error GoTo <label>` and `On Error Resume Next` (MS-VBAL §5.4.4.1) are the same grammar
    // rule's two alternatives — `GOTO()` is non-null only for the former. A source missing `Next`
    // (e.g. bare `On Error Resume`) makes ANTLR invoke this Exit callback TWICE: once with the real
    // InputMismatchException on `context.exception` (harmless - the first guard below returns), then
    // again after recovery, with `exception` cleared and a synthesized `<missing NEXT>` token standing
    // in for the one the source never had. That second call is the trap: `RESUME()`/`NEXT()` are both
    // non-null, so a plain null-check doesn't catch it — only `Symbol.TokenIndex` does, since a
    // synthesized token is never actually lexed from the input (real tokens are always >= 0). Without
    // both guards, that shape fabricated a full OnErrorResumeStatementNode the source never said,
    // alongside the real syntax error — confirmed via `On Local Error Resume` (no `Next`).
    public override void ExitOnErrorStmt([NotNull] VBAParser.OnErrorStmtContext context)
    {
        if (context.exception is not null)
        {
            return;
        }
        if (context.GOTO() is not null)
        {
            if (CaptureIsolatedExpression(context.expression()) is not { } label)
            {
                CurrentBuilder.AddChild(BuildUnbuiltStatementTrivia(context));
                return;
            }
            CurrentBuilder.AddChild(new OnErrorGoToStatementNode(GetCurrentNodeId(), context.GetSourceLocation(_rootUri), label, context.ON_LOCAL_ERROR() is not null));
            return;
        }
        if (context.RESUME() is null || context.NEXT() is not { Symbol.TokenIndex: >= 0 })
        {
            CurrentBuilder.AddChild(BuildUnbuiltStatementTrivia(context));
            return;
        }
        CurrentBuilder.AddChild(new OnErrorResumeStatementNode(GetCurrentNodeId(), context.GetSourceLocation(_rootUri), context.ON_LOCAL_ERROR() is not null));
    }

    // Bare `Resume`, `Resume <label>`, and `Resume Next` (MS-VBAL §5.4.4.2) are the same grammar
    // rule's three shapes — `NEXT()` non-null picks the dedicated ResumeNextStatementNode, otherwise
    // the (possibly absent) label expression rides on the general ResumeStatementNode.
    public override void ExitResumeStmt([NotNull] VBAParser.ResumeStmtContext context)
    {
        if (context.NEXT() is not null)
        {
            CurrentBuilder.AddChild(new ResumeNextStatementNode(GetCurrentNodeId(), context.GetSourceLocation(_rootUri)));
            return;
        }
        var label = CaptureIsolatedExpression(context.expression());
        CurrentBuilder.AddChild(new ResumeStatementNode(GetCurrentNodeId(), context.GetSourceLocation(_rootUri), label));
    }

    public override void ExitErrorStmt([NotNull] VBAParser.ErrorStmtContext context)
    {
        if (CaptureIsolatedExpression(context.expression()) is not { } number)
        {
            return;
        }
        CurrentBuilder.AddChild(new ErrorStatementNode(GetCurrentNodeId(), context.GetSourceLocation(_rootUri), number));
    }

    // a statement no alternative reads - `a = 1-`, `If x = 1 - Then` - is tokens no rule read, and is kept as the text it is: the syntax error is reported
    // where the parse stopped, and the statement does not vanish from the tree.
    public override void ExitMainBlockStmt([NotNull] VBAParser.MainBlockStmtContext context)
    {
        if (context.ChildCount > 0 && context.children.All(child => child is IErrorNode))
        {
            CurrentBuilder.AddChild(BuildUnbuiltStatementTrivia(context));
        }
    }

    // so is a statement written outside the procedures (x = 1 before the first one, Loop after an End Sub): it is kept where it is written, in the module.
    public override void ExitModuleDeclarationsElement([NotNull] VBAParser.ModuleDeclarationsElementContext context)
    {
        if (context.ChildCount > 0 && context.children.All(child => child is IErrorNode))
        {
            CurrentBuilder.AddChild(BuildUnbuiltStatementTrivia(context));
        }
    }

    public override void ExitModuleBodyElement([NotNull] VBAParser.ModuleBodyElementContext context)
    {
        if (context.ChildCount > 0 && context.children.All(child => child is IErrorNode))
        {
            CurrentBuilder.AddChild(BuildUnbuiltStatementTrivia(context));
        }
    }

    // Let (MS-VBAL §5.4.3.8) and Set (§5.4.3.9) share one shape: both are `[keyword] lExpression =
    // expression`, and only their static/runtime coercion semantics differ, not their syntax.
    public override void ExitLetStmt([NotNull] VBAParser.LetStmtContext context)
        => BuildAssignmentStatement(context, context.LET() is not null ? AssignmentKind.ExplicitLet : AssignmentKind.ImplicitLet, context.lExpression(), context.expression());

    public override void ExitSetStmt([NotNull] VBAParser.SetStmtContext context)
        => BuildAssignmentStatement(context, AssignmentKind.Set, context.lExpression(), context.expression());

    // LSet (§5.4.3.6) and RSet (§5.4.3.7) are also `keyword target = expression`, so they reuse the
    // same node — their target is grammatically a plain `expression`, not `lExpression` like Let/Set
    // (MS-VBAL calls it a `bound-variable-expression`; static semantics narrow it later), so
    // BuildAssignmentStatement's target parameter takes the shared base context type both admit.
    public override void ExitLsetStmt([NotNull] VBAParser.LsetStmtContext context)
        => BuildAssignmentStatement(context, AssignmentKind.LSet, context.expression(0), context.expression(1));

    public override void ExitRsetStmt([NotNull] VBAParser.RsetStmtContext context)
        => BuildAssignmentStatement(context, AssignmentKind.RSet, context.expression(0), context.expression(1));

    private void BuildAssignmentStatement(VBABaseParserRuleContext context, AssignmentKind kind, VBABaseParserRuleContext? targetContext, VBABaseParserRuleContext? valueContext)
    {
        if (CaptureIsolatedExpression(targetContext) is not { } target || CaptureIsolatedExpression(valueContext) is not { } value)
        {
            return;
        }
        CurrentBuilder.AddChild(new AssignmentStatementNode(GetCurrentNodeId(), context.GetSourceLocation(_rootUri), kind, target, value));
    }

    // Mid/MidB/Mid$/MidB$ (§5.4.3.5): `modeSpecifier(target, start[, length]) = value`. The grammar
    // admits only one optional middle expression, so `expression()`'s length alone (2 vs. 3) tells
    // start/length/value apart without needing the comma count too. IsByteMode and IsStringInput are
    // independent flags off the same modeSpecifier - the $ suffix doesn't change the runtime span
    // mechanics §5.4.3.5 itself describes, but it still has to survive into the node (see
    // MidStatementNode's own remarks: it mirrors the Mid/Mid$ function overloads' VBVariant/VBString
    // split for static semantics).
    public override void ExitMidStatement([NotNull] VBAParser.MidStatementContext context)
    {
        var expressions = context.expression();
        var lengthContext = expressions.Length == 3 ? expressions[1] : null;
        if (CaptureIsolatedExpression(context.lExpression()) is not { } target
            || CaptureIsolatedExpression(expressions[0]) is not { } start)
        {
            return;
        }
        var length = CaptureIsolatedExpression(lengthContext);
        if (CaptureIsolatedExpression(expressions[^1]) is not { } value)
        {
            return;
        }
        var modeSpecifier = context.modeSpecifier();
        var isByteMode = modeSpecifier.MIDB() is not null;
        var isStringInput = modeSpecifier.DOLLAR() is not null;
        CurrentBuilder.AddChild(new MidStatementNode(GetCurrentNodeId(), context.GetSourceLocation(_rootUri), isByteMode, isStringInput, target, start, length, value));
    }

    // `Call`/bare-call (MS-VBAL §5.4.2.1). `Call Foo(1, 2)` carries its arguments inside the callee's
    // own lExpression tree (an IndexExpressionNode) — the statement's own Arguments stays empty. Only
    // the bare form (`Foo 1, 2`, no `Call`, no parens) has a separate statement-level argument list;
    // `Call` grants no such shape (it always requires the parenthesized form).
    public override void ExitCallStmt([NotNull] VBAParser.CallStmtContext context)
    {
        // `Debug.Assert(x) = 0`: the callee is written out in the grammar, and the one argument is the comparison. See AsDebugStatement.
        if (context.debugAssertTarget() is { } assertTarget)
        {
            if (CaptureIsolated(context.argumentList()).Cast<ExpressionNode>().ToImmutableArray() is [var condition])
            {
                CurrentBuilder.AddChild(AsDebugAssert(
                    GetCurrentNodeId(), context.GetSourceLocation(_rootUri), condition,
                    assertTarget.debugObject().SourceRange, assertTarget.debugAssertMember().SourceRange));
            }
            else
            {
                // `Debug.Assert(x) = 0, 1`: Assert has one argument.
                ReportLeftOut(context);
                CurrentBuilder.AddChild(BuildUnbuiltStatementTrivia(context));
            }

            return;
        }

        // `Seek #1, 5#`: the lexer reads the file number and the value as one date, as MS-VBA's does, and what is left is the keyword of a statement called with
        // a date. No procedure has that name, and MS-VBA refuses the statement (recorded in Excel).
        if (context.CALL() is null && context.lExpression() is VBAParser.SimpleNameExprContext { Start: { } word }
            && ReservedDeclarationNameCollector.StatementKeywords.Contains(word.Type)
            && context.argumentList()?.argument(0)?.Start?.Type == VBAParser.DATELITERAL)
        {
            ReportLeftOut(context);
            CurrentBuilder.AddChild(BuildUnbuiltStatementTrivia(context));
            return;
        }

        if (CaptureIsolatedExpression(context.lExpression()) is not { } callee)
        {
            return;
        }
        var arguments = CaptureIsolated(context.argumentList()).Cast<ExpressionNode>().ToImmutableArray();
        var location = context.GetSourceLocation(_rootUri);

        // Without `Call`, a name followed by one parenthesized expression is the bare call with that one argument - `Foo(5)` is `Foo (5)`, whatever is between the name and
        // the parenthesis: the parentheses are the grouping operator, and not an argument list, which only `Call` has (MS-VBAL 5.4.2.1). The argument is then what
        // `Foo (5)` has, the result of the grouping, and is passed by value.
        if (context.CALL() is null && arguments.IsEmpty && callee is IndexExpressionNode { Arguments: [var only] } index
            && only is not (NamedArgumentNode or MissingArgumentNode or AddressOfExpressionNode)
            && context.lExpression() is VBAParser.IndexExprContext indexContext && indexContext.LPAREN()?.Symbol is { } open)
        {
            var grouped = new SourceLocation(_rootUri, new SourceRange(new SourcePosition(open.Line - 1, open.Column).AnchoredAt(Anchor),
                index.SourceLocation.Range.End));
            callee = index.Callee;
            arguments = [new VBUnaryOperatorExpressionNode(OperatorSymbolNames.UnaryLetCoerceOp, GetCurrentNodeId(), grouped, [only])];
        }
        else if (context.CALL() is null && arguments.IsEmpty && callee is IndexExpressionNode { Arguments.Length: > 0 } stray
            && context.lExpression() is VBAParser.IndexExprContext strayContext && strayContext.LPAREN()?.Symbol is { } strayOpen)
        {
            // Anything else in parentheses after the name - two arguments, a named one, a missing one, and no argument at all: `Foo()` is a list of one argument that is
            // missing, to the grammar, and it is a syntax error in MS-VBA - is an argument list, and without `Call` there is none to write (MS-VBAL 5.4.2.1). It stays in
            // the tree as it is written, as every statement that is a syntax error does.
            _errors.Report(
                new SourceLocation(_rootUri, new SourceRange(new SourcePosition(strayOpen.Line - 1, strayOpen.Column).AnchoredAt(Anchor),
                    stray.SourceLocation.Range.End)),
                VBCompileErrorId.SyntaxError,
                Exceptions.VBCompileError_CallArgumentsNeedCall_Verbose);
        }

        CurrentBuilder.AddChild(
            AsDebugStatement(GetCurrentNodeId(), location, callee, context.lExpression(), context.argumentList(), arguments)
            ?? new CallStatementNode(GetCurrentNodeId(), location, callee, arguments, context.CALL() is not null));
    }

    // A call against the Debug object is its own statement, not a call to anything nameable. It has to
    // be told apart here rather than left to a later pass, because lowering leaves these out entirely
    // in a build where the DEBUG conditional compilation constant is false - and a qualified call that
    // looks like every other qualified call cannot be left out that way. See DebugStatementNode.
    //
    // Debug.Print arrives as an objectPrintExpr (its output list is not an argument list). Debug.Assert
    // is an ordinary call, so its argument arrives one of two ways: parenthesized, it rides inside the
    // callee's own IndexExpressionNode; bare, it is the statement's own argument list.
    //
    // A Debug.Print with arguments is a syntax error the parse recovered from: it read the output list to the
    // last item it could, and what is after it as the arguments of a call (`Debug.Print 1; 2 +` is a print of
    // `1;` and an argument `2 +`, unbuilt). They are the items the statement is written with, kept as items: see AsPrintItems.
    //
    // The statement keeps where Debug and its member are written, which is what a hover on either binds: the owner and the member of the callee, and for
    // Debug.Print, whose callee keeps no place for its Print, the printMethod of the callee as the parse read it.
    private StatementNode? AsDebugStatement(
        SyntaxNodeId identity, SourceLocation location, ExpressionNode callee, VBAParser.LExpressionContext? written, VBAParser.ArgumentListContext? list,
        ImmutableArray<ExpressionNode> arguments)
        => callee switch
        {
            ObjectPrintExpressionNode print when IsDebugObject(print.Owner)
                => new DebugPrintStatementNode(identity, location, [.. print.Items, .. AsPrintItems(list, arguments)])
                {
                    ObjectRange = print.Owner.SourceLocation.Range,
                    MemberRange = (written as VBAParser.ObjectPrintExprContext)?.printMethod()?.SourceRange,
                },

            IndexExpressionNode { Callee: MemberAccessExpressionNode member, Arguments: [var argument] }
                when IsDebugMember(member, Tokens.Assert)
                => AsDebugAssert(identity, location, argument, member.Owner!.SourceLocation.Range, member.Member.SourceLocation.Range),

            MemberAccessExpressionNode member when IsDebugMember(member, Tokens.Assert) && arguments is [var argument]
                => AsDebugAssert(identity, location, argument, member.Owner!.SourceLocation.Range, member.Member.SourceLocation.Range),

            _ => null,
        };

    // The one place a Debug.Assert statement is made: from the callee the parse read as an expression, or from the callee the grammar writes out for
    // `Debug.Assert(x) = 0` (callStmt, debugAssertTarget), where lExpression would have taken `Debug.Assert(x)` as the callee.
    private static DebugAssertStatementNode AsDebugAssert(
        SyntaxNodeId identity, SourceLocation location, ExpressionNode condition, SourceRange objectRange, SourceRange memberRange)
        => new(identity, location, condition) { ObjectRange = objectRange, MemberRange = memberRange };

    // The arguments of a call that are the rest of an output list, as its items. A comma between two arguments is the separator it is in the list. A missing
    // argument is no item: it is the blank before a comma, or after the output list before a comment. An argument that is `Spc(n)`, `Tab(n)` or `Tab` is the
    // clause it is in an output list, where it can be nothing else (MS-VBAL 5.4.5.8.1).
    private IEnumerable<PrintOutputItemNode> AsPrintItems(VBAParser.ArgumentListContext? list, ImmutableArray<ExpressionNode> arguments)
    {
        var commas = list?.COMMA() ?? [];
        var separated = commas.Length == arguments.Length - 1;
        for (var index = 0; index < arguments.Length; index++)
        {
            if (separated && index > 0)
            {
                var comma = commas[index - 1].Symbol;
                var range = new SourceRange(new SourcePosition(comma.Line - 1, comma.Column).AnchoredAt(Anchor), new SourcePosition(comma.Line - 1, comma.Column + 1).AnchoredAt(Anchor));
                yield return new PrintOutputItemNode(GetCurrentNodeId(), new SourceLocation(_rootUri, range), null, ",");
            }
            if (arguments[index] is var argument and not MissingArgumentNode)
            {
                yield return new PrintOutputItemNode(GetCurrentNodeId(), argument.SourceLocation, AsPrintClause(argument), Separator: null);
            }
        }
    }

    private ExpressionNode AsPrintClause(ExpressionNode argument)
        => argument switch
        {
            IndexExpressionNode { Callee: SimpleNameExpressionNode name, Arguments: [var count] }
                when IsNamed(name, Tokens.Spc) && count is not (NamedArgumentNode or MissingArgumentNode)
                => new PrintSpcClauseNode(GetCurrentNodeId(), argument.SourceLocation, count),

            IndexExpressionNode { Callee: SimpleNameExpressionNode name, Arguments: [var column] }
                when IsNamed(name, Tokens.Tab) && column is not (NamedArgumentNode or MissingArgumentNode)
                => new PrintTabClauseNode(GetCurrentNodeId(), argument.SourceLocation, column),

            SimpleNameExpressionNode name when IsNamed(name, Tokens.Tab)
                => new PrintTabClauseNode(GetCurrentNodeId(), argument.SourceLocation, null),

            _ => argument,
        };

    private static bool IsNamed(SimpleNameExpressionNode name, string token)
        => string.Equals(name.IdentifierName, token, StringComparison.OrdinalIgnoreCase);

    private static bool IsDebugMember(MemberAccessExpressionNode member, string name)
        => IsDebugObject(member.Owner)
            && string.Equals(member.Member.IdentifierName, name, StringComparison.OrdinalIgnoreCase);

    private static bool IsDebugObject(ExpressionNode? owner)
        => owner is SimpleNameExpressionNode simpleName
            && string.Equals(simpleName.IdentifierName, Tokens.Debug, StringComparison.OrdinalIgnoreCase);

    public override void ExitSeekStmt([NotNull] VBAParser.SeekStmtContext context)
        => OnKeywordStatement(Tokens.Seek, context, CaptureFileNumber(context.fileNumber()), CaptureIsolatedExpression(context.position()?.expression()));

    public override void ExitLockStmt([NotNull] VBAParser.LockStmtContext context)
        => OnFileLockStatement(Tokens.Lock, context, context.fileNumber(), context.recordRange());

    public override void ExitUnlockStmt([NotNull] VBAParser.UnlockStmtContext context)
        => OnFileLockStatement(Tokens.Unlock, context, context.fileNumber(), context.recordRange());

    public override void ExitGetStmt([NotNull] VBAParser.GetStmtContext context)
        => OnKeywordStatement(Tokens.Get, context, CaptureFileNumber(context.fileNumber()), CaptureIsolatedExpression(context.recordNumber()?.expression()), CaptureIsolatedExpression(context.variable()?.expression()));

    public override void ExitPutStmt([NotNull] VBAParser.PutStmtContext context)
        => OnKeywordStatement(Tokens.Put, context, CaptureFileNumber(context.fileNumber()), CaptureIsolatedExpression(context.recordNumber()?.expression()), CaptureIsolatedExpression(context.data()?.expression()));

    public override void ExitLineInputStmt([NotNull] VBAParser.LineInputStmtContext context)
        => OnKeywordStatement(Tokens.LineInput, context, CaptureMarkedFileNumber(context.markedFileNumber()), CaptureIsolatedExpression(context.variableName()?.expression()));

    public override void ExitWidthStmt([NotNull] VBAParser.WidthStmtContext context)
        => OnKeywordStatement(Tokens.Width, context, CaptureMarkedFileNumber(context.markedFileNumber()), CaptureIsolatedExpression(context.lineWidth()?.expression()));

    public override void ExitInputStmt([NotNull] VBAParser.InputStmtContext context)
        => OnKeywordStatement(Tokens.Input, context, [CaptureMarkedFileNumber(context.markedFileNumber()), .. CaptureInputList(context.inputList())]);

    // `Print`/`Write` (MS-VBAL §5.4.5.8-9) and the object-relative bare form don't fit
    // KeywordStatementNode's plain expression-list shape (an output list has Spc/Tab clauses and
    // ;/, separators with real formatting semantics — deliberately not resolved here, only captured).
    // These are leaf statements like every other KeywordStatement, so nothing lands in CurrentBuilder
    // ambiently — CaptureIsolated re-walks the file number and the whole output list explicitly.
    public override void ExitPrintStmt([NotNull] VBAParser.PrintStmtContext context)
        => BuildPrintStatement(context, Tokens.Print, context.markedFileNumber()?.expression(), context.outputList());

    public override void ExitWriteStmt([NotNull] VBAParser.WriteStmtContext context)
        => BuildPrintStatement(context, Tokens.Write, context.markedFileNumber()?.expression(), context.outputList());

    public override void ExitUnqualifiedObjectPrintStmt([NotNull] VBAParser.UnqualifiedObjectPrintStmtContext context)
        => BuildPrintStatement(context, Tokens.Print, null, context.outputList());

    private void BuildPrintStatement(VBABaseParserRuleContext context, string token, VBAParser.ExpressionContext? fileNumberExpression, VBAParser.OutputListContext? outputList)
    {
        var fileNumber = CaptureIsolatedExpression(fileNumberExpression);
        var items = CaptureIsolated(outputList).Cast<PrintOutputItemNode>().ToImmutableArray();
        CurrentBuilder.AddChild(new PrintStatementNode(GetCurrentNodeId(), context.GetSourceLocation(_rootUri), token, fileNumber, items));
    }

    // The graphics statements (RD-VBAL, see GraphicsMethodStatementNode) are the four "special form" rules of the grammar. Each has the object it draws on in front,
    // coordinate pairs that are no expressions, and arguments that may be left out between commas - and none of that fits the shape of a call, which is why the
    // parser used to build nothing at all for them.
    public override void ExitCircleSpecialForm([NotNull] VBAParser.CircleSpecialFormContext context)
    {
        var (target, isWithRelative, arguments) = SplitReceiver(context.DOT(), context.expression());
        BuildGraphicsStatement(
            context, Tokens.Circle,
            target, isWithRelative,
            context.tuple(), context.CIRCLE().Symbol.TokenIndex, [context.STEP()],
            second: null, beforeSecond: 0, secondSteps: [],
            context.COMMA(), arguments, lineOption: null);
    }

    public override void ExitPSetSpecialForm([NotNull] VBAParser.PSetSpecialFormContext context)
    {
        var (target, isWithRelative, arguments) = SplitReceiver(context.DOT(), context.expression());
        BuildGraphicsStatement(
            context, Tokens.PSet,
            target, isWithRelative,
            context.tuple(), context.PSET().Symbol.TokenIndex, [context.STEP()],
            second: null, beforeSecond: 0, secondSteps: [],
            context.COMMA() is { } comma ? [comma] : [], arguments, lineOption: null);
    }

    public override void ExitScaleSpecialForm([NotNull] VBAParser.ScaleSpecialFormContext context)
    {
        var tuples = context.tuple();
        var (target, isWithRelative, _) = SplitReceiver(context.DOT(), context.expression() is { } receiver ? [receiver] : []);
        BuildGraphicsStatement(
            context, Tokens.Scale,
            target, isWithRelative,
            tuples.ElementAtOrDefault(0), context.SCALE().Symbol.TokenIndex, [],
            tuples.ElementAtOrDefault(1), context.MINUS()?.Symbol.TokenIndex ?? 0, [],
            [], [], lineOption: null);
    }

    // `Line` is not a keyword, so the grammar reads the object and the word together as one l-expression: `Line`, `Form1.Line` or - inside a With block - `.Line`.
    public override void ExitLineSpecialForm([NotNull] VBAParser.LineSpecialFormContext context)
    {
        var callee = context.lExpression();

        // the rule takes any l-expression before the coordinates, and only the word Line makes it this statement; anything else stays the text it was.
        if (!callee.GetText().EndsWith(Tokens.Line, StringComparison.OrdinalIgnoreCase))
        {
            ReportLeftOut(context);
            CurrentBuilder.AddChild(BuildUnbuiltStatementTrivia(context));
            return;
        }

        (VBABaseParserRuleContext? target, bool isWithRelative) = callee switch
        {
            VBAParser.MemberAccessExprContext access => (access.lExpression(), false),
            VBAParser.WithMemberAccessExprContext => (null, true),
            _ => (null, false),
        };

        var tuples = context.tuple();
        var steps = context.STEP();
        var minus = context.MINUS().Symbol.TokenIndex;
        // the first point is optional, and the second is not: with one tuple it is the second, and it is what follows the minus sign.
        var hasStart = tuples.Length > 1;
        BuildGraphicsStatement(
            context, Tokens.Line,
            target, isWithRelative,
            hasStart ? tuples[0] : null, callee.Stop.TokenIndex, steps,
            tuples.LastOrDefault(), minus, steps,
            // only the first comma has a color after it: the second one is followed by the B or BF.
            context.COMMA().Take(1).ToArray(), context.expression() is { } color ? [color] : [], context.lineSpecialFormOption()?.GetText());
    }

    // What stands before the dot is the object, if anything does; a dot with nothing before it is the object of the enclosing With block. The rest of the
    // expressions are the statement's own arguments.
    private static (VBAParser.ExpressionContext? Target, bool IsWithRelative, VBAParser.ExpressionContext[] Remaining) SplitReceiver(
        ITerminalNode? dot, VBAParser.ExpressionContext[] expressions)
    {
        if (dot is null)
        {
            return (null, false, expressions);
        }

        var target = expressions.FirstOrDefault(expression => expression.Start.TokenIndex < dot.Symbol.TokenIndex);
        return (target, target is null, target is null ? expressions : [.. expressions.Where(expression => expression != target)]);
    }

    private void BuildGraphicsStatement(
        VBABaseParserRuleContext context, string token,
        VBABaseParserRuleContext? target, bool isWithRelative,
        VBAParser.TupleContext? first, int beforeFirst, ITerminalNode?[] firstSteps,
        VBAParser.TupleContext? second, int beforeSecond, ITerminalNode?[] secondSteps,
        ITerminalNode[] commas, VBAParser.ExpressionContext[] expressions, string? lineOption)
    {
        var id = GetCurrentNodeId();
        var capturedTarget = CaptureIsolatedExpression(target);
        var from = CaptureGraphicsPoint(id.Add(0), first, beforeFirst, firstSteps);
        var to = CaptureGraphicsPoint(id.Add(1), second, beforeSecond, secondSteps);

        // a malformed statement - a coordinate pair that recovery left without a coordinate, or an object that did not come out as an expression - is still the
        // source text it was. A Line may leave its first point out, and a Scale both its corners.
        if ((target is not null && capturedTarget is null)
            || (first is not null && from is null) || (second is not null && to is null)
            || (token != Tokens.Line && first is null && !(token == Tokens.Scale && second is null)))
        {
            CurrentBuilder.AddChild(BuildUnbuiltStatementTrivia(context));
            return;
        }

        // an argument is the expression after its own comma; one that is left out leaves no node, so each is found by where it stands between the commas.
        var arguments = commas.Select((comma, index) =>
        {
            var nextComma = index + 1 < commas.Length ? commas[index + 1].Symbol.TokenIndex : int.MaxValue;
            var written = expressions.FirstOrDefault(e => e.Start.TokenIndex > comma.Symbol.TokenIndex && e.Start.TokenIndex < nextComma);
            return written is null ? null : CaptureIsolatedExpression(written);
        }).ToImmutableArray();

        CurrentBuilder.AddChild(new GraphicsMethodStatementNode(
            id, context.GetSourceLocation(_rootUri), token, capturedTarget, isWithRelative, from, to, arguments, lineOption));
    }

    // The Step keyword is written before the parenthesis and after whatever comes before the pair, so it is the one that stands between the two.
    private GraphicsPointNode? CaptureGraphicsPoint(SyntaxNodeId id, VBAParser.TupleContext? tuple, int after, ITerminalNode?[] steps)
    {
        if (tuple is null)
        {
            return null;
        }

        var x = CaptureIsolatedExpression(tuple.expression(0));
        var y = CaptureIsolatedExpression(tuple.expression(1));
        if (x is null || y is null)
        {
            return null;
        }

        var isRelative = steps.Any(step => step is not null && step.Symbol.TokenIndex > after && step.Symbol.TokenIndex < tuple.Start.TokenIndex);
        return new GraphicsPointNode(id, tuple.GetSourceLocation(_rootUri), isRelative, x, y);
    }

    // `Open` (MS-VBAL §5.4.5.1) needs its own shape — Mode/Access/Lock are keyword choices, not
    // expressions, so it can't ride KeywordStatementNode like the rest of the file statements.
    public override void ExitOpenStmt([NotNull] VBAParser.OpenStmtContext context)
    {
        if (CaptureIsolatedExpression(context.pathName()?.expression()) is not { } pathName
            || CaptureFileNumber(context.fileNumber()) is not { } fileNumber)
        {
            // both required; recovery left one of them unresolved — don't build a broken node.
            return;
        }

        var mode = context.modeClause()?.fileMode() switch
        {
            null => (VBFileMode?)null,
            { } m when m.APPEND() is not null => VBFileMode.Append,
            { } m when m.BINARY() is not null => VBFileMode.Binary,
            { } m when m.INPUT() is not null => VBFileMode.Input,
            { } m when m.OUTPUT() is not null => VBFileMode.Output,
            _ => VBFileMode.Random,
        };
        var access = context.accessClause()?.access() switch
        {
            null => (VBFileAccessMode?)null,
            { } a when a.READ() is not null => VBFileAccessMode.Read,
            { } a when a.WRITE() is not null => VBFileAccessMode.Write,
            _ => VBFileAccessMode.ReadWrite,
        };
        var @lock = context.@lock() switch
        {
            null => (VBFileLockMode?)null,
            { } l when l.SHARED() is not null => VBFileLockMode.Shared,
            { } l when l.LOCK_READ() is not null => VBFileLockMode.Read,
            { } l when l.LOCK_WRITE() is not null => VBFileLockMode.Write,
            _ => VBFileLockMode.ReadWrite,
        };
        var recordLength = CaptureIsolatedExpression(context.lenClause()?.recLength()?.expression());

        CurrentBuilder.AddChild(new OpenStatementNode(GetCurrentNodeId(), context.GetSourceLocation(_rootUri), pathName, mode, access, @lock, fileNumber, recordLength));
    }

    private void OnKeywordStatement(string token, VBABaseParserRuleContext context, params ExpressionNode?[] inputs)
    {
        var resolvedInputs = inputs.Where(input => input is not null).Cast<SyntaxNode>().ToImmutableArray();
        CurrentBuilder.AddChild(new KeywordStatementNode(GetCurrentNodeId(), context.GetSourceLocation(_rootUri), token, resolvedInputs));
    }

    // `fileNumber` is `#expression | expression` (MS-VBAL 5.4.5.1.1) — the `#` mark is pure syntax,
    // never modeled separately; either shape resolves to the same underlying expression.
    private ExpressionNode? CaptureFileNumber(VBAParser.FileNumberContext? context)
        => CaptureIsolatedExpression(context?.markedFileNumber()?.expression() ?? context?.unmarkedFileNumber()?.expression());

    private ExpressionNode? CaptureMarkedFileNumber(VBAParser.MarkedFileNumberContext? context)
        => CaptureIsolatedExpression(context?.expression());

    private ExpressionNode?[] CaptureFileNumbers(VBAParser.FileNumberListContext? context)
        => context is null ? [] : [.. context.fileNumber().Select(CaptureFileNumber)];

    private ExpressionNode?[] CaptureInputList(VBAParser.InputListContext? context)
        => context is null ? [] : [.. context.inputVariable().Select(v => CaptureIsolatedExpression(v.expression()))];

    // `recordRange` (MS-VBAL 5.4.5.4) is `start`, `start To end`, or `To end` — three shapes, and which end of
    // the range an expression is cannot be read off a flat list of them, because `Lock #1, 5` and
    // `Lock #1, To 5` each carry exactly one. FileLockStatementNode keeps the two ends apart by name instead.
    private void OnFileLockStatement(
        string token, VBABaseParserRuleContext context,
        VBAParser.FileNumberContext? fileNumber, VBAParser.RecordRangeContext? recordRange)
    {
        if (CaptureFileNumber(fileNumber) is not { } number)
        {
            return;
        }

        CurrentBuilder.AddChild(new FileLockStatementNode(
            GetCurrentNodeId(), context.GetSourceLocation(_rootUri), token, number,
            CaptureIsolatedExpression(recordRange?.startRecordNumber()?.expression()),
            CaptureIsolatedExpression(recordRange?.endRecordNumber()?.expression())));
    }

    // Re-walks an already-parsed, self-contained subtree in isolation, with capture enabled just for
    // that walk, into its own fresh scope. Safe because this only ever runs from an Exit handler — by
    // then the outer walk has already fully visited (and moved past) this subtree, so this touches a
    // finished, static tree, not one still being built. Existing Exit* operator/lExpression handlers
    // (PopLastChildren-based) don't care whether a matching Enter fired first, so they combine
    // correctly under this nested walk's ordering exactly as they do under the outer one's. Not tied
    // to `expression` specifically — an `lExpression` or `argumentList` subtree walks exactly the same
    // way, so this accepts any rule context (`CallStatementNode`'s callee/arguments need both).
    private ImmutableArray<SyntaxNode> CaptureIsolated(VBABaseParserRuleContext? context)
    {
        if (context is null)
        {
            return [];
        }

        OnEnterParent();
        _isCapturingConditionExpression++;
        ParseTreeWalker.Default.Walk(this, context);
        _isCapturingConditionExpression--;
        return [.. _builderStack.Pop().GetChildren];
    }

    private ExpressionNode? CaptureIsolatedExpression(VBABaseParserRuleContext? context)
        => CaptureIsolated(context).LastOrDefault() as ExpressionNode;

    // like OnExitParent, but the provider may decline to build a node at all (a branch whose
    // condition recovery left incomplete) rather than always producing one.
    private void OnExitParentIfBuilt(Func<DeclarationNodeBuilder, SyntaxNode?> provider)
    {
        if (_builderStack.Count <= 1)
        {
            return;
        }
        if (provider.Invoke(_builderStack.Pop()) is { } node)
        {
            CurrentBuilder.AddChild(node);
        }
    }

    private bool _isPropertyWriterMember = false;
    private void OnEnterProcedure(bool isPropertyWriter = false)
    {
        _isInsideProcedure = true;
        _isAfterArgsList = false;
        _isPropertyWriterMember = isPropertyWriter;
        OnEnterParent();
    }
    private void OnExitProcedure(Func<DeclarationNodeBuilder, SyntaxNode> provider)
    {
        OnExitParent(provider);
        _isInsideProcedure = false;
        _isAfterArgsList = false;
        _isPropertyWriterMember = false;
    }

    public override void EnterPropertyGetStmt([NotNull] VBAParser.PropertyGetStmtContext context)
        => OnEnterProcedure();

    public override void ExitPropertyGetStmt([NotNull] VBAParser.PropertyGetStmtContext context) 
        => OnExitProcedure(builder => builder.BuildPropertyGetDeclaration(context));

    public override void EnterPropertyLetStmt([NotNull] VBAParser.PropertyLetStmtContext context) 
        => OnEnterProcedure(isPropertyWriter: true);
    public override void ExitPropertyLetStmt([NotNull] VBAParser.PropertyLetStmtContext context) 
        => OnExitProcedure(builder => builder.BuildPropertyLetDeclaration(context));
    public override void EnterPropertySetStmt([NotNull] VBAParser.PropertySetStmtContext context) 
        => OnEnterProcedure(isPropertyWriter: true);
    public override void ExitPropertySetStmt([NotNull] VBAParser.PropertySetStmtContext context) 
        => OnExitProcedure(builder => builder.BuildPropertySetDeclaration(context));

    public override void EnterSubStmt([NotNull] VBAParser.SubStmtContext context)
        => OnEnterProcedure();
    public override void ExitSubStmt([NotNull] VBAParser.SubStmtContext context)
        => OnExitProcedure(builder => builder.BuildProcedureDeclaration(context));

    public override void EnterFunctionStmt([NotNull] VBAParser.FunctionStmtContext context)
        => OnEnterProcedure();
    public override void ExitFunctionStmt([NotNull] VBAParser.FunctionStmtContext context)
        => OnExitProcedure(builder => builder.BuildFunctionDeclaration(context));

    private void OnExpression(ExpressionNode expression) => CurrentBuilder.AddChild(expression);

    // the number of children the builder had when each As clause being walked began. The type the clause names is written as an expression
    // (`Object`, `Thing`, `Excel.Range`, `Widget()`), but it is not an expression of the declaration: the AsTypeExpressionNode is the type, and what the
    // expression handlers built of it is dropped, whatever its shape.
    private readonly Stack<int> _asTypeClauseStarts = new();

    public override void EnterAsTypeClause([NotNull] VBAParser.AsTypeClauseContext context)
        => _asTypeClauseStarts.Push(CurrentBuilder.ChildCount);

    public override void ExitAsTypeClause([NotNull] VBAParser.AsTypeClauseContext context)
    {
        if (_asTypeClauseStarts.TryPop(out var start) && CurrentBuilder.ChildCount > start)
        {
            CurrentBuilder.PopLastChildren(CurrentBuilder.ChildCount - start);
        }

        // a body-level `ReDim x(1) As Long` carries an asTypeClause; `EnterRedimVariableDeclaration`
        // has pushed a builder for it, so this node now lands on that RedimDeclarationNode (not the
        // enclosing member) — no special-casing needed here.

        // `As` with no type token (half-typed / recovery): the LL error listener already located the
        // "missing type" error — just don't build a broken node.
        if (context.type() is not { } type)
        {
            return;
        }

        // recovery can still leave `type` synthetic: a "<missing …>" placeholder (`Dim a As, b As
        // Long`), or the bare NEW keyword for `As New` with no class name (via complexType's ctNewExpr).
        var typeText = type.GetText();

        // `type` is `(baseType | complexType) ( '(' ')' )?` — keep the trailing array-of `()`
        // (`As Long()`) off the name; IsArrayDef carries it. A name that is no keyword - a class, Object,
        // a qualified type - is a complexType, whose lExpression reads `Widget()` as an index expression
        // with no argument before the trailing `()` can match: that empty index is the array-of `()` too.
        var isArrayOfAComplexType = type.LPAREN() is null
            && type.complexType() is VBAParser.CtLExprContext complex
            && complex.lExpression() is VBAParser.IndexExprContext index
            && string.IsNullOrWhiteSpace(index.argumentList()?.GetText());
        if ((type.LPAREN() is not null || isArrayOfAComplexType) && typeText.LastIndexOf('(') is var paren and >= 0)
        {
            typeText = typeText[..paren].TrimEnd();
        }
        if (IdentifierNameExtensions.IsRecoveryPlaceholder(typeText)
            || string.IsNullOrEmpty(typeText)
            || string.Equals(typeText, "New", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var location = context.GetSourceLocation(_rootUri);
        var value = typeText.Split('.');

        // the qualifier is everything before the name: `Project1.Module2` is the module of a project, a qualifier of two parts.
        var qualifier = value.Length > 1 ? string.Join('.', value[..^1]) : null;
        var name = BareTypeName(value.Last(), qualifier);

        // MS-VBAL 5.2.3.1.4: `String * n` - the length is kept as written, a number or the name of a constant, for the symbols to make a fixed-length string of.
        var length = context.fieldLength() is { } fieldLength
            ? (fieldLength.numberLiteral()?.GetText() ?? fieldLength.identifierValue()?.GetText())
            : null;

        // a name in brackets may hold a dot ([A.B]), which the split above takes for two parts: the places are not those of its names.
        var (nameRange, qualifierRanges) = NamePlacesOf(type);
        var isPlaced = (qualifierRanges?.Count ?? 0) == value.Length - 1;
        OnExpression(new AsTypeExpressionNode(GetCurrentNodeId(), location, name, qualifier,
            AsAutoObject: context.NEW() is not null,
            IsArrayDef: type.LPAREN() is not null || isArrayOfAComplexType,
            FixedLength: length)
        {
            NameRange = isPlaced ? nameRange : null,
            QualifierRanges = isPlaced ? qualifierRanges : null,
            FixedLengthRange = context.fieldLength()?.identifierValue()?.SourceRange is { IsEmpty: false } lengthRange ? lengthRange : null,
        });
    }

    // where the name of a type is written, and each part of its qualifier; none where the clause has no name to place (As (Foo), As Me.X, a token that recovery made up).
    private static (SourceRange? Name, IReadOnlyList<SourceRange>? Qualifier) NamePlacesOf(VBAParser.TypeContext type)
    {
        if (type.baseType() is { } baseType)
        {
            return (baseType.SourceRange, null);
        }

        if (type.complexType() is VBAParser.CtBuiltInTypeExprContext builtIn)
        {
            return (builtIn.builtInType()?.SourceRange, null);
        }

        var written = (type.complexType() as VBAParser.CtLExprContext)?.lExpression();
        if (written is VBAParser.IndexExprContext index)
        {
            written = index.lExpression();
        }

        if (written is VBAParser.SimpleNameExprContext simple)
        {
            return (simple.identifier()?.SourceRange is { IsEmpty: false } alone ? alone : null, null);
        }

        SourceRange? name = null;
        var qualifier = new List<SourceRange>();
        for (; written is VBAParser.MemberAccessExprContext access; written = access.lExpression())
        {
            if (access.unrestrictedIdentifier()?.SourceRange is not { IsEmpty: false } member)
            {
                return default;
            }

            if (name is null)
            {
                name = member;
            }
            else
            {
                qualifier.Insert(0, member);
            }
        }

        if (name is null || (written as VBAParser.SimpleNameExprContext)?.identifier()?.SourceRange is not { IsEmpty: false } first)
        {
            return default;
        }

        qualifier.Insert(0, first);
        return (name, qualifier);
    }

    // MS-VBAL §3.3.5.3, §5.6.16.7: an intrinsic type named in brackets after As is that name, `[Long]` for Long. Decimal is left as written: it is no reserved
    // type identifier (§3.3.5.2), so `[Decimal]` stays an unknown type and must not start to compile. The node holds any other bracketed or qualified name as
    // written.
    private static string BareTypeName(string name, string? qualifier)
        => qualifier is null && name is ['[', .., ']'] && name[1..^1] is var bare && IntrinsicVBTypes.IsIntrinsic(bare)
            && !string.Equals(bare, VBTypeNames.VBDecimal, StringComparison.OrdinalIgnoreCase)
                ? bare
                : name;

    public override void ExitSimpleNameExpr([NotNull] VBAParser.SimpleNameExprContext context)
    {
        if (!IsDeclarationPassExpression)
        {
            return;
        }
        // every link of this chain is optional on a recovered parse — `x = a$b` and `Foo Left$x` both
        // reach here with a typedIdentifier carrying no untypedIdentifier. An NRE here is not contained
        // to the expression: it unwinds the whole walk, and the module comes back with none of its
        // members at all, the valid procedures after the bad line included.
        var identifier = context.identifier();
        var value = identifier?.untypedIdentifier()?.GetText()
            ?? identifier?.typedIdentifier()?.untypedIdentifier()?.GetText();
        if (value is null)
        {
            // no readable name, so there is no name to build a node around. The parse has already
            // recorded a syntax error here, which is what makes this a non-event rather than silence.
            return;
        }

        // a name in brackets is the name without them, as a declaration's is (MS-VBAL §3.3.5.3): the node says it was written in them.
        var isBracketed = identifier.IsBracketed();
        var location = context.GetSourceLocation(_rootUri);
        OnExpression(new SimpleNameExpressionNode(GetCurrentNodeId(), location, isBracketed ? identifier.Name() : value, identifier.TypeHint(), isBracketed));
    }

    // MS-VBAL §3.3.5.3: an intrinsic type written where an expression is - after TypeOf ... Is, or where a value is. It is no value, and the static semantics
    // refuse it there; it is built all the same, so that the refusal is where it was written rather than the name silently missing from the expression.
    // `Object` is no reserved-type-identifier: MS-VBA reads it as a name, and so does this.
    public override void ExitBuiltInTypeExpr([NotNull] VBAParser.BuiltInTypeExprContext context)
    {
        if (!IsDeclarationPassExpression)
        {
            return;
        }

        var builtInType = context.builtInType();
        var location = context.GetSourceLocation(_rootUri);
        var isBracketed = builtInType.L_SQUARE_BRACKET() is not null;
        if (builtInType.OBJECT() is { } objectToken)
        {
            OnExpression(new SimpleNameExpressionNode(GetCurrentNodeId(), location, objectToken.GetText()));
            return;
        }

        if (builtInType.baseType() is { } baseType)
        {
            OnExpression(new BuiltInTypeExpressionNode(GetCurrentNodeId(), location, baseType.GetText(), isBracketed));
        }
    }

    // `lExpression` (MS-VBAL §5.6.10-16) is left-recursive, same as `expression` — every alternative
    // below follows the same no-Enter-override, PopLastChildren-at-Exit discipline as the operators
    // above (see that block's own remarks on why it stays even though ModuleParser is walk-based now).
    // `expression`'s own `lExpr` label needs no handler of its own: whatever this
    // listener builds here IS already the expression result, passed through transparently (same as
    // `parenthesizedExpr`) — confirmed by ExitSimpleNameExpr already working everywhere `expression`
    // is expected, with no `ExitLExpr` override anywhere.
    public override void ExitInstanceExpr([NotNull] VBAParser.InstanceExprContext context)
    {
        if (!IsDeclarationPassExpression)
        {
            return;
        }
        OnExpression(new InstanceExpressionNode(GetCurrentNodeId(), context.GetSourceLocation(_rootUri)));
    }

    public override void ExitMemberAccessExpr([NotNull] VBAParser.MemberAccessExprContext context)
    {
        if (!IsDeclarationPassExpression)
        {
            return;
        }
        if (CurrentBuilder.LastChild is not ExpressionNode owner || context.unrestrictedIdentifier() is not { } identifier)
        {
            // recovery left the owner unbuilt or the member name absent (a lone trailing `.`) — wrap
            // whatever legitimately parsed content is there in trivia instead of pop-and-discard, or
            // leaving it as a loose sibling silently misrepresenting the source (e.g. `x = Foo.` used
            // to leave a bare "Foo" reading back as `x = Foo`, same erasure shape as New/TypeOf...Is).
            CurrentBuilder.AddChild(BuildUnbuiltExpressionTrivia(context, 1));
            return;
        }
        CurrentBuilder.PopLastChildren(1);
        var id = GetCurrentNodeId();
        var member = new SimpleNameExpressionNode(id.Add(0), identifier.GetSourceLocation(_rootUri), identifier.Name(), identifier.TypeHint(), identifier.IsBracketed());
        CurrentBuilder.AddChild(new MemberAccessExpressionNode(id, context.GetSourceLocation(_rootUri), owner, member));
    }

    public override void ExitWithMemberAccessExpr([NotNull] VBAParser.WithMemberAccessExprContext context)
    {
        if (!IsDeclarationPassExpression)
        {
            return;
        }
        if (context.unrestrictedIdentifier() is not { } identifier)
        {
            // a lone `.` with no member name (recovery) - no owner to reclaim in this with-relative form.
            CurrentBuilder.AddChild(BuildUnbuiltExpressionTrivia(context, 0));
            return;
        }
        var id = GetCurrentNodeId();
        var member = new SimpleNameExpressionNode(id.Add(0), identifier.GetSourceLocation(_rootUri), identifier.Name(), identifier.TypeHint(), identifier.IsBracketed());
        CurrentBuilder.AddChild(new MemberAccessExpressionNode(id, context.GetSourceLocation(_rootUri), null, member));
    }

    public override void ExitDictionaryAccessExpr([NotNull] VBAParser.DictionaryAccessExprContext context)
    {
        if (!IsDeclarationPassExpression)
        {
            return;
        }
        if (CurrentBuilder.LastChild is not ExpressionNode owner || context.unrestrictedIdentifier() is not { } identifier)
        {
            CurrentBuilder.AddChild(BuildUnbuiltExpressionTrivia(context, 1));
            return;
        }
        CurrentBuilder.PopLastChildren(1);
        var id = GetCurrentNodeId();
        var member = new SimpleNameExpressionNode(id.Add(0), identifier.GetSourceLocation(_rootUri), identifier.Name(), identifier.TypeHint(), identifier.IsBracketed());
        CurrentBuilder.AddChild(new DictionaryAccessExpressionNode(id, context.GetSourceLocation(_rootUri), owner, member));
    }

    public override void ExitWithDictionaryAccessExpr([NotNull] VBAParser.WithDictionaryAccessExprContext context)
    {
        if (!IsDeclarationPassExpression)
        {
            return;
        }
        if (context.unrestrictedIdentifier() is not { } identifier)
        {
            // a lone `!` with no member name (recovery) - no owner to reclaim in this with-relative form.
            CurrentBuilder.AddChild(BuildUnbuiltExpressionTrivia(context, 0));
            return;
        }
        var id = GetCurrentNodeId();
        var member = new SimpleNameExpressionNode(id.Add(0), identifier.GetSourceLocation(_rootUri), identifier.Name(), identifier.TypeHint(), identifier.IsBracketed());
        CurrentBuilder.AddChild(new DictionaryAccessExpressionNode(id, context.GetSourceLocation(_rootUri), null, member));
    }

    // `indexExpr`/`whitespaceIndexExpr` (MS-VBAL §5.6.13) — identical shape, differing only by a
    // line-continuation token that carries no AST meaning. The callee is always exactly one already-
    // built node (whatever built it added itself, depth-first, same as any operator's operand); each
    // argument slot — positional, named, missing, or AddressOf — likewise always contributes exactly
    // one node (see ExitNamedArgument/ExitMissingArgument/ExitAddressOfExpression below), so the total
    // to reclaim is always 1 + the argument count, known directly from the grammar.
    public override void ExitIndexExpr([NotNull] VBAParser.IndexExprContext context)
        => BuildIndexExpression(context, context.argumentList());
    public override void ExitWhitespaceIndexExpr([NotNull] VBAParser.WhitespaceIndexExprContext context)
        => BuildIndexExpression(context, context.argumentList());

    private void BuildIndexExpression(VBABaseParserRuleContext context, VBAParser.ArgumentListContext? argumentList)
    {
        if (!IsDeclarationPassExpression)
        {
            return;
        }
        var argumentCount = argumentList?.argument().Length ?? 0;
        var peeked = CurrentBuilder.PeekLastChildren(1 + argumentCount);
        if (peeked.Length != 1 + argumentCount || peeked[0] is not ExpressionNode callee || peeked.Skip(1).Any(node => node is not ExpressionNode))
        {
            // recovery left fewer/wrong-shaped children than the grammar guarantees — wrap whatever IS
            // there in an UnbuiltExpressionTriviaNode rather than pop-and-discard legitimately parsed
            // content into a broken node, or leave it as a loose sibling misrepresenting the source.
            CurrentBuilder.AddChild(BuildUnbuiltExpressionTrivia(context, 1 + argumentCount));
            return;
        }
        CurrentBuilder.PopLastChildren(peeked.Length);
        var arguments = peeked.Skip(1).Cast<ExpressionNode>().ToImmutableArray();

        // MS-VBAL 3.3.5.2: the LBound/UBound special forms are keywords the grammar lets through as identifiers,
        // so what reaches here is an index expression on a name that is not one. The array is the construct's own
        // operand rather than an argument to a call, and the name it was written with is dropped with the callee.
        if (ArrayBoundKeywordOf(context) is { } kind && IsArrayBoundOperands(arguments))
        {
            CurrentBuilder.AddChild(new ArrayBoundExpressionNode(
                GetCurrentNodeId(), context.GetSourceLocation(_rootUri), kind, arguments[0], arguments.Length > 1 ? arguments[1] : null));
            return;
        }

        // the Array keyword, written unqualified: `Array(1, 2, 3)` is the construct, whose lower bound follows Option Base,
        // and `VBA.Array(1, 2, 3)` is not - that is a call of the library's member, which reaches here as a member access
        // and is left as one. The empty parentheses are one omitted argument to the grammar, which is no element either.
        if (KeywordOf(context)?.ARRAY() is not null)
        {
            var elements = arguments is [MissingArgumentNode] ? [] : arguments;
            if (elements.All(element => element is not (NamedArgumentNode or MissingArgumentNode)))
            {
                CurrentBuilder.AddChild(new ArrayExpressionNode(GetCurrentNodeId(), context.GetSourceLocation(_rootUri), elements));
                return;
            }
        }

        // MS-VBAL 5.6.10 binds the name Left by the number of arguments it is called with, so a simple name callee carries it.
        var called = callee is SimpleNameExpressionNode name ? name with { IndexArgumentCount = arguments.Length } : callee;
        CurrentBuilder.AddChild(new IndexExpressionNode(GetCurrentNodeId(), context.GetSourceLocation(_rootUri), called, arguments));
    }

    // the keyword a call is written on, by token: a name written [UBound], or typed with a hint, or a member called that, is
    // an ordinary name and stays one.
    private static VBAParser.KeywordContext? KeywordOf(VBABaseParserRuleContext context)
    {
        var callee = context switch
        {
            VBAParser.IndexExprContext index => index.lExpression(),
            VBAParser.WhitespaceIndexExprContext spaced => spaced.lExpression(),
            _ => null,
        };

        if (callee is not VBAParser.SimpleNameExprContext { } name || name.identifier()?.typedIdentifier() is not null)
        {
            return null;
        }

        return name.identifier()?.untypedIdentifier()?.identifierValue()?.keyword();
    }

    private static ArrayBoundKind? ArrayBoundKeywordOf(VBABaseParserRuleContext context)
    {
        var keyword = KeywordOf(context);
        return keyword?.LBOUND() is not null ? ArrayBoundKind.Lower
            : keyword?.UBOUND() is not null ? ArrayBoundKind.Upper
            : null;
    }

    // one array and, optionally, the dimension: both positional. Anything else - no operand, three, a named or
    // omitted one - is not this construct, and is left for the rules about calls to say what is wrong with it.
    private static bool IsArrayBoundOperands(ImmutableArray<ExpressionNode> arguments)
        => arguments.Length is 1 or 2 && arguments.All(argument => argument is not (NamedArgumentNode or MissingArgumentNode));

    // a positional argument's own `expression` (or ByVal-marked expression) flows through
    // transparently, same as `expression`'s `lExpr` alternative — no handler needed here. Only the
    // other three MS-VBAL §5.6.13.1 argument forms need to wrap what their own inner expression (if
    // any) already added, so every argument slot still contributes exactly one node.
    public override void ExitNamedArgument([NotNull] VBAParser.NamedArgumentContext context)
    {
        if (!IsDeclarationPassExpression)
        {
            return;
        }
        if (CurrentBuilder.PeekLastChildren(1) is not [ExpressionNode value])
        {
            CurrentBuilder.AddChild(BuildUnbuiltExpressionTrivia(context, 1));
            return;
        }
        CurrentBuilder.PopLastChildren(1);
        CurrentBuilder.AddChild(new NamedArgumentNode(GetCurrentNodeId(), context.GetSourceLocation(_rootUri), context.unrestrictedIdentifier().Name(), value));
    }

    // MS-VBAL §5.6.13.1: `ByVal` flags the one argument as passed by value. It is a token of the source and stays one
    // in the tree: dropped, `Foo ByVal x` was `Foo x`, an argument aliased to a ByRef parameter where it was written
    // not to be. Whether it is valid is the callee's to say (only an external procedure's argument list may have it).
    public override void ExitArgumentExpression([NotNull] VBAParser.ArgumentExpressionContext context)
    {
        if (!IsDeclarationPassExpression || context.BYVAL() is null)
        {
            return;
        }
        if (CurrentBuilder.PeekLastChildren(1) is not [ExpressionNode operand])
        {
            CurrentBuilder.AddChild(BuildUnbuiltExpressionTrivia(context, 1));
            return;
        }
        CurrentBuilder.PopLastChildren(1);
        CurrentBuilder.AddChild(new ByValArgumentExpressionNode(GetCurrentNodeId(), context.GetSourceLocation(_rootUri), operand));
    }

    public override void ExitMissingArgument([NotNull] VBAParser.MissingArgumentContext context)
    {
        if (!IsDeclarationPassExpression)
        {
            return;
        }
        OnExpression(new MissingArgumentNode(GetCurrentNodeId(), context.GetSourceLocation(_rootUri)));
    }

    public override void ExitAddressOfExpression([NotNull] VBAParser.AddressOfExpressionContext context)
    {
        if (!IsDeclarationPassExpression)
        {
            return;
        }
        if (CurrentBuilder.PeekLastChildren(1) is not [ExpressionNode target])
        {
            CurrentBuilder.AddChild(BuildUnbuiltExpressionTrivia(context, 1));
            return;
        }
        CurrentBuilder.PopLastChildren(1);
        CurrentBuilder.AddChild(new AddressOfExpressionNode(GetCurrentNodeId(), context.GetSourceLocation(_rootUri), target));
    }

    // `objectPrintExpr` (MS-VBAL §5.6, e.g. `Debug.Print "x"`) is part of the lExpression family —
    // same left-recursive PopLastChildren discipline as ExitIndexExpr, since it recurses on the owner.
    // Its own outputList is captured live here (not via CaptureIsolated) because this only ever fires
    // from within an already-active capture region (whatever triggered it, e.g. CallStatementNode's
    // own isolated re-walk of its callee).
    public override void ExitObjectPrintExpr([NotNull] VBAParser.ObjectPrintExprContext context)
    {
        if (!IsDeclarationPassExpression)
        {
            return;
        }
        var itemCount = context.outputList()?.outputSegment().Sum(segment => segment.outputItem().Length + segment.outputPosition().Length) ?? 0;
        var peeked = CurrentBuilder.PeekLastChildren(1 + itemCount);
        if (peeked.Length != 1 + itemCount || peeked[0] is not ExpressionNode owner || peeked.Skip(1).Any(node => node is not PrintOutputItemNode))
        {
            CurrentBuilder.AddChild(BuildUnbuiltExpressionTrivia(context, 1 + itemCount));
            return;
        }
        CurrentBuilder.PopLastChildren(peeked.Length);
        var items = peeked.Skip(1).Cast<PrintOutputItemNode>().ToImmutableArray();
        CurrentBuilder.AddChild(new ObjectPrintExpressionNode(GetCurrentNodeId(), context.GetSourceLocation(_rootUri), owner, items));
    }

    // `Spc`/`Tab` (MS-VBAL §5.4.5.8.1) — neither rule recurses on itself, so either could take an
    // Enter/scope-push, but PopLastChildren works without one and stays consistent with the rest of
    // this family.
    public override void ExitSpcClause([NotNull] VBAParser.SpcClauseContext context)
    {
        if (!IsDeclarationPassExpression)
        {
            return;
        }
        if (CurrentBuilder.PeekLastChildren(1) is not [ExpressionNode count])
        {
            CurrentBuilder.AddChild(BuildUnbuiltExpressionTrivia(context, 1));
            return;
        }
        CurrentBuilder.PopLastChildren(1);
        CurrentBuilder.AddChild(new PrintSpcClauseNode(GetCurrentNodeId(), context.GetSourceLocation(_rootUri), count));
    }

    public override void ExitTabClause([NotNull] VBAParser.TabClauseContext context)
    {
        if (!IsDeclarationPassExpression)
        {
            return;
        }
        ExpressionNode? column = null;
        if (context.tabNumberClause() is { } tabNumberClause)
        {
            // a null column is legitimately `Tab()` bare - only wrap in trivia when the number clause
            // is present in the source but its own expression didn't build; a bare PrintTabClauseNode
            // with column=null there would misrepresent it as the empty form instead of a broken one.
            if (CurrentBuilder.PeekLastChildren(1) is [ExpressionNode value])
            {
                CurrentBuilder.PopLastChildren(1);
                column = value;
            }
            else
            {
                column = BuildUnbuiltExpressionTrivia(tabNumberClause, 1);
            }
        }
        CurrentBuilder.AddChild(new PrintTabClauseNode(GetCurrentNodeId(), context.GetSourceLocation(_rootUri), column));
    }

    // an outputItem is a value, and an outputPosition a separator: each is a PrintOutputItemNode of its own - whichever of outputClause's 3 forms fired
    // (Spc/Tab/plain expression) already contributed exactly one node, same invariant as an index expression's arguments.
    public override void ExitOutputItem([NotNull] VBAParser.OutputItemContext context)
    {
        if (!IsDeclarationPassExpression)
        {
            return;
        }
        // only wrap in trivia when the output clause's own expression didn't build.
        ExpressionNode value;
        if (CurrentBuilder.PeekLastChildren(1) is [ExpressionNode popped])
        {
            CurrentBuilder.PopLastChildren(1);
            value = popped;
        }
        else
        {
            value = BuildUnbuiltExpressionTrivia(context.outputClause(), 1);
        }
        CurrentBuilder.AddChild(new PrintOutputItemNode(GetCurrentNodeId(), context.GetSourceLocation(_rootUri), value, null));
    }

    public override void ExitOutputPosition([NotNull] VBAParser.OutputPositionContext context)
    {
        if (!IsDeclarationPassExpression)
        {
            return;
        }
        var separator = context.charPosition().SEMICOLON() is not null ? ";" : ",";
        CurrentBuilder.AddChild(new PrintOutputItemNode(GetCurrentNodeId(), context.GetSourceLocation(_rootUri), null, separator));
    }

    public override void ExitLiteralIdentifier([NotNull] VBAParser.LiteralIdentifierContext context)
    {
        if (!IsDeclarationPassExpression)
        {
            return;
        }

        var location = context.GetSourceLocation(_rootUri);
        if (context.booleanLiteralIdentifier() is VBAParser.BooleanLiteralIdentifierContext boolLiteralContext)
        {
            if (boolLiteralContext.FALSE() is not null)
            {
                OnExpression(new LiteralExpressionNode(GetCurrentNodeId(), location, VBBooleanValue.False));
            }
            else if (boolLiteralContext.TRUE() is not null)
            {
                OnExpression(new LiteralExpressionNode(GetCurrentNodeId(), location, VBBooleanValue.True));
            }
        }
        else if (context.objectLiteralIdentifier() is VBAParser.ObjectLiteralIdentifierContext objLiteralContext)
        {
            if (objLiteralContext.NOTHING() is not null)
            {
                OnExpression(new LiteralExpressionNode(GetCurrentNodeId(), location, VBObjectValue.Nothing));
            }
        }
        else if (context.variantLiteralIdentifier() is VBAParser.VariantLiteralIdentifierContext variantLiteralContext)
        {
            if (variantLiteralContext.EMPTY() is not null)
            {
                OnExpression(new LiteralExpressionNode(GetCurrentNodeId(), location, VBEmptyValue.Empty));
            }
            else if (variantLiteralContext.NULL() is not null)
            {
                // the grammar has always had it — `variantLiteralIdentifier : EMPTY | NULL` — and this branch
                // did not, so `Null` parsed to no node at all and then evaluated to an internal error. It is a
                // Variant subtype rather than an object, which is why it belongs here and not beside Nothing:
                // Nothing is the absent *reference*, Null the absent *value*.
                OnExpression(new LiteralExpressionNode(GetCurrentNodeId(), location, VBNullValue.Null));
            }
        }
    }
    public override void ExitNumberLiteral([NotNull] VBAParser.NumberLiteralContext context)
    {
        if (!IsDeclarationPassExpression)
        {
            return;
        }

        var location = context.GetSourceLocation(_rootUri);
        var token = (context.INTEGERLITERAL() ?? context.FLOATLITERAL() ?? context.HEXLITERAL() ?? context.OCTLITERAL())?.GetText()
            ?? string.Empty;

        var (value, overflow) = NumericLiteral.Resolve(token);
        if (overflow)
        {
            _errors.Report(location, VBCompileErrorId.NumericLiteralOverflow, Exceptions.VBCompileError_NumericLiteralOverflow_Verbose);
        }
        OnExpression(new LiteralExpressionNode(GetCurrentNodeId(), location, value) { Spelling = token.Length > 0 ? token : null });
    }
    // Operator alternatives of `expression` (a left-recursive rule) have no Enter override, so none of
    // the handlers below use one: each operator's operands are, at Exit time, always exactly the last
    // N nodes already added to whatever builder is currently active (nothing else can have
    // interleaved, since expression subtrees resolve depth-first) — PopLastChildren reclaims them.
    // This discipline predates ModuleParser's switch to a post-parse ParseTreeWalker (a live
    // AddParseListener fires Exit *before* Enter on a left-recursive alternative — the opposite of
    // every ordinary rule — which no Enter-scoped push/pop could survive); it stays because it's still
    // needed for the OTHER reason it was already built to handle: ANTLR's own error recovery can leave
    // an operator with too few operands (`a = 1 +`) or a non-expression sitting where one's expected —
    // peek the shape first, then fall back to an UnbuiltExpressionTriviaNode (source text + whatever
    // operand(s) WERE there) instead of leaving the operand(s) as loose siblings: `a = 1 +` used to
    // leave a bare "1" sitting where the assignment's own capture would silently adopt it as if
    // `a = 1` were the complete, correct statement — the same erasure/misrepresentation shape as
    // New/TypeOf...Is, just one level up (see that fix's remarks).
    private SyntaxNode BuildUnary(string token, VBABaseParserRuleContext context, SourceLocation? operatorLocation = null)
    {
        if (CurrentBuilder.PeekLastChildren(1) is not [ExpressionNode])
        {
            return BuildUnbuiltExpressionTrivia(context, 1);
        }
        return new VBUnaryOperatorExpressionNode(token, GetCurrentNodeId(), context.GetSourceLocation(_rootUri), CurrentBuilder.PopLastChildren(1))
        {
            OperatorLocation = operatorLocation,
        };
    }
    private SyntaxNode BuildBinary(string token, VBABaseParserRuleContext context)
    {
        // an operation the parse read without its right operand holds its left one alone: the node before that is the one before the operation (in
        // `Print #1, 1; 2 +`, the `;`), and not an operand of it.
        var operands = context.children?.Count(child => child is VBAParser.ExpressionContext) ?? 0;
        if (operands < 2 || CurrentBuilder.PeekLastChildren(2) is not [ExpressionNode, ExpressionNode])
        {
            return BuildUnbuiltExpressionTrivia(context, Math.Min(operands, 2));
        }
        return new VBBinaryOperatorExpressionNode(token, GetCurrentNodeId(), context.GetSourceLocation(_rootUri), CurrentBuilder.PopLastChildren(2))
        {
            OperatorLocation = OperatorLocationOf(context),
        };
    }

    // an operator is one token, and the only one its alternative holds itself: the operands and the whitespace around it are rules. A token the parse made
    // up to recover from an error is not in the source.
    private SourceLocation? OperatorLocationOf(VBABaseParserRuleContext context)
        => context.children?.OfType<ITerminalNode>().FirstOrDefault(node => node is not IErrorNode && node.Symbol.TokenIndex >= 0) is { } op
            ? new SourceLocation(_rootUri, context.RangeOf(op.Symbol))
            : null;
    private void AddIfBuilt(SyntaxNode? node)
    {
        if (node is not null)
        {
            CurrentBuilder.AddChild(node);
        }
    }

    public override void ExitNewExpr([NotNull] VBAParser.NewExprContext context)
    {
        if (!IsDeclarationPassExpression)
        {
            return;
        }
        AddIfBuilt(BuildNew(context));
    }

    private SyntaxNode BuildNew(VBABaseParserRuleContext context)
    {
        if (CurrentBuilder.PeekLastChildren(1) is not [ExpressionNode typeExpression])
        {
            return BuildUnbuiltExpressionTrivia(context, 1);
        }
        CurrentBuilder.PopLastChildren(1);
        return new NewExpressionNode(GetCurrentNodeId(), context.GetSourceLocation(_rootUri), typeExpression);
    }

    // `TypeOf <expr>` (MS-VBAL §5.6.9.4) is its own `expression` alternative purely to keep the grammar
    // SLL — on its own it isn't a complete construct, it only ever means something as the left operand
    // of the `Is <type>` that always follows (see ExitRelationalOp's TypeOf...Is branch, which unwraps
    // this trivia and pairs its one input with the right-hand type expression into a real
    // TypeOfIsExpressionNode). Wrap the inner operand in an UnbuiltExpressionTriviaNode here regardless:
    // in the well-formed case ExitRelationalOp unwraps it immediately and it never survives into the
    // final tree; in a recovery case where no `Is <type>` follows, this is what stops the operand from
    // leaking straight up as a bare, wrongly-meaning value instead of a visibly-unbuilt one.
    public override void ExitTypeofexpr([NotNull] VBAParser.TypeofexprContext context)
        => AddUnbuiltExpressionTriviaIfActive(context, 1);

    private void AddUnbuiltExpressionTriviaIfActive(VBABaseParserRuleContext context, int maxInputs)
    {
        if (!IsDeclarationPassExpression)
        {
            return;
        }
        CurrentBuilder.AddChild(BuildUnbuiltExpressionTrivia(context, maxInputs));
    }

    // the expression is kept as it is written: the blanks the parse read after it, for what it found missing (`2 +`, then a comment), and a token it made up
    // for one missing, are no part of it.
    private UnbuiltExpressionTriviaNode BuildUnbuiltExpressionTrivia(VBABaseParserRuleContext context, int maxInputs)
    {
        var inputs = CurrentBuilder.PopLastChildren(maxInputs);
        var (location, text) = context.Written(_rootUri);
        return new UnbuiltExpressionTriviaNode(GetCurrentNodeId(), location, text, inputs);
    }

    // statement-position counterpart of BuildUnbuiltExpressionTrivia — same rationale (a required
    // sub-expression/identifier missing under recovery must not silently vanish, since that's still
    // reconstructable source text), for guards that sit at statement level instead of inside an
    // expression tree (a bare `RaiseEvent`, an `On Error` shape recovery left incomplete). It ends at its last token, as an unbuilt expression does.
    private UnbuiltStatementTriviaNode BuildUnbuiltStatementTrivia(VBABaseParserRuleContext context, int maxInputs = 0)
    {
        var inputs = CurrentBuilder.PopLastChildren(maxInputs);
        var (location, text) = context.Written(_rootUri);
        return new UnbuiltStatementTriviaNode(GetCurrentNodeId(), location, text, inputs);
    }

    public override void ExitUnaryMinusOp([NotNull] VBAParser.UnaryMinusOpContext context)
    {
        if (!IsDeclarationPassExpression)
        {
            return;
        }

        // VBA has no negative-literal token; `Const N = -1` is MINUS over the literal 1 — fold the
        // sign into a bare literal operand instead of wrapping it in an operator node. The literal is
        // then written where the sign and the digits are: `-5`, not `5`.
        if (CurrentBuilder.LastChild is LiteralExpressionNode literal && NumericLiteral.Negate(literal.StaticValue) is { } negated)
        {
            CurrentBuilder.UpdateLastChild(literal with { StaticValue = negated, SourceLocation = context.GetSourceLocation(_rootUri) });
            return;
        }
        AddIfBuilt(BuildUnary(Tokens.NegationOp, context, OperatorLocationOf(context)));
    }

    // RD-VBAL §5.6.9.3: a unary + is no operator - the VBE erases it - and builds no node: the operand is the node it is, and every rule reads it as if
    // the + were not written (`+"1"` is the String "1", and `Foo +x` passes x by reference). The + is trivia, kept once however many walks read it: an
    // expression captured for its statement is walked again.
    public override void ExitUnaryPlusOp([NotNull] VBAParser.UnaryPlusOpContext context)
    {
        var plus = context.PLUS().Symbol;
        if (_erasedPlusSigns.Add(plus.TokenIndex))
        {
            _trivia.Add(new ErasedPlusTriviaNode(GetCurrentNodeId(), new SourceLocation(_rootUri, context.RangeOf(plus))));
        }
    }

    // MS-VBAL §3.2.2: a line continuation is no code, and builds no node: it is trivia, kept once however many walks read it. One stands between two tokens,
    // a token of its own; the lexer reads one inside a keyword of two words (`End _` then `If`) as a part of that keyword's token, which says which keyword.
    // A comment that ends with one goes on to the next line: what is in it is the comment's, and no continuation of the code.
    public override void VisitTerminal([NotNull] ITerminalNode node)
    {
        if (node.Symbol is not { TokenIndex: >= 0, Text: { Length: > 0 } text } token || node.Parent is not VBABaseParserRuleContext context
            || context is VBAParser.CommentBodyContext || text.AsSpan().IndexOfAny("\n\u2028\u2029") < 0 || !_lineContinuations.Add(token.TokenIndex))
        {
            return;
        }

        if (token.Type == VBAParser.LINE_CONTINUATION)
        {
            _trivia.Add(new LineContinuationTriviaNode(GetCurrentNodeId(), new SourceLocation(_rootUri, context.RangeWithin(token, 0, text.Length))));
            return;
        }

        if (!KeywordAcrossLines.IsMatch(text))
        {
            return;
        }

        var keyword = BlanksOfAKeyword.Replace(text, " ");
        foreach (Match continuation in ContinuationInAKeyword.Matches(text))
        {
            _trivia.Add(new LineContinuationTriviaNode(GetCurrentNodeId(), new SourceLocation(_rootUri, context.RangeWithin(token, continuation.Index, continuation.Length)), keyword));
        }
    }

    private readonly HashSet<int> _lineContinuations = [];

    // a line continuation as the lexer reads one (LINE_CONTINUATION), with the blanks that begin the next line, except the blank that starts another continuation
    // on that line. A keyword across lines is its words, with blanks and line continuations between them.
    private const string Continuation = @"[ \t]_[ \t]*(?:\r?\n|[\u2028\u2029])[ \t]*?(?=[ \t]_[ \t]*(?:\r?\n|[\u2028\u2029])|[^ \t\r\n\u2028\u2029])";
    private static readonly Regex ContinuationInAKeyword = new(Continuation, RegexOptions.CultureInvariant);
    private static readonly Regex BlanksOfAKeyword = new($@"(?:{Continuation}|[ \t])+", RegexOptions.CultureInvariant);
    private static readonly Regex KeywordAcrossLines = new($@"^[A-Za-z]+(?:(?:{Continuation}|[ \t])+[A-Za-z]+)+$", RegexOptions.CultureInvariant);

    // MS-VBAL 5.6.6: a parenthesized expression is a value expression — its parentheses are an operator,
    // not punctuation, and this builds it. Erasing them made `Foo (x)` and `Foo x` the same tree, so an
    // argument written to be passed by value was aliased to a ByRef parameter and mutated the caller's
    // variable. What this operator yields is a value bound to nothing, which is what there being nothing
    // to alias means; no rule anywhere says "forced ByVal".
    // One syntax, two operators (RD-VBAL §5.6.6), as `=` is an assignment or a comparison: around an operand of an operator - or around what is already
    // in parentheses - they group it, and are the precedence operator; anywhere else - an argument, the value of an assignment, a condition - they
    // let-coerce what they enclose. Either is the simple data value of what it encloses. What TypeOf tests is no operand in parentheses at all (MS-VBA:
    // "Syntax error"), which the static semantics say; the tree keeps it as written.
    public override void ExitParenthesizedExpr([NotNull] VBAParser.ParenthesizedExprContext context)
    {
        if (!IsDeclarationPassExpression)
        {
            return;
        }

        var token = IsOperandOfAnOperator(context) ? OperatorSymbolNames.UnaryArithmeticPrecedenceOp : OperatorSymbolNames.UnaryLetCoerceOp;
        AddIfBuilt(BuildUnary(token, context));
    }

    // a unary + before the parentheses is no operator: what encloses it decides, as if it were not written (`Foo +(x)` is `Foo (x)`).
    private static bool IsOperandOfAnOperator(VBAParser.ParenthesizedExprContext context)
    {
        var parent = context.Parent;
        while (parent is VBAParser.UnaryPlusOpContext)
        {
            parent = parent.Parent;
        }
        return parent is VBAParser.PowOpContext or VBAParser.UnaryMinusOpContext or VBAParser.MultOpContext or VBAParser.IntDivOpContext
            or VBAParser.ModOpContext or VBAParser.AddOpContext or VBAParser.ConcatOpContext or VBAParser.RelationalOpContext
            or VBAParser.LogicalNotOpContext or VBAParser.LogicalAndOpContext or VBAParser.LogicalOrOpContext or VBAParser.LogicalXorOpContext
            or VBAParser.LogicalEqvOpContext or VBAParser.LogicalImpOpContext or VBAParser.ParenthesizedExprContext or VBAParser.TypeofexprContext;
    }

    public override void ExitPowOp([NotNull] VBAParser.PowOpContext context)
    {
        if (!IsDeclarationPassExpression)
        {
            return;
        }
        AddIfBuilt(BuildBinary(Tokens.PowerOp, context));
    }

    public override void ExitMultOp([NotNull] VBAParser.MultOpContext context)
    {
        if (!IsDeclarationPassExpression)
        {
            return;
        }
        var token = context.DIV() is not null ? Tokens.DivisionOp : Tokens.MultiplicationOp;
        AddIfBuilt(BuildBinary(token, context));
    }

    public override void ExitIntDivOp([NotNull] VBAParser.IntDivOpContext context)
    {
        if (!IsDeclarationPassExpression)
        {
            return;
        }
        AddIfBuilt(BuildBinary(Tokens.IntegerDivisionOp, context));
    }

    public override void ExitModOp([NotNull] VBAParser.ModOpContext context)
    {
        if (!IsDeclarationPassExpression)
        {
            return;
        }
        AddIfBuilt(BuildBinary(Tokens.ModuloOp, context));
    }

    public override void ExitAddOp([NotNull] VBAParser.AddOpContext context)
    {
        if (!IsDeclarationPassExpression)
        {
            return;
        }
        var token = context.MINUS() is not null ? Tokens.SubtractionOp : Tokens.AdditionOp;
        AddIfBuilt(BuildBinary(token, context));
    }

    public override void ExitConcatOp([NotNull] VBAParser.ConcatOpContext context)
    {
        if (!IsDeclarationPassExpression)
        {
            return;
        }
        AddIfBuilt(BuildBinary(Tokens.ConcatOp, context));
    }

    public override void ExitRelationalOp([NotNull] VBAParser.RelationalOpContext context)
    {
        if (!IsDeclarationPassExpression)
        {
            return;
        }

        // `TypeOf <expr> Is <type>` (MS-VBAL §5.6.9.4) arrives here as an ordinary IS relationalOp
        // whose left operand is grammatically a typeofexpr (see that Exit override's own remarks) —
        // recognized from the parse-tree shape itself, not from anything on the builder stack. A unary + before the TypeOf builds no node, and the left
        // operand is the TypeOf it is written before (`+TypeOf o Is Collection`).
        if (context.IS() is not null && WithoutUnaryPlus(context.expression(0)) is VBAParser.TypeofexprContext)
        {
            AddIfBuilt(BuildTypeOfIs(context));
            return;
        }

        var token = context.EQ() is not null ? Tokens.CompareEqualOp
            : context.NEQ() is not null ? Tokens.CompareNotEqualOp
            : context.GT() is not null ? Tokens.CompareGreaterThanOp
            : context.GEQ() is not null ? Tokens.CompareGreaterThanOrEqualOp
            : context.LT() is not null ? Tokens.CompareLessThanOp
            : context.LEQ() is not null ? Tokens.CompareLessThanOrEqualOp
            : context.IS() is not null ? Tokens.CompareIsOp
            : context.LIKE() is not null ? Tokens.CompareLikeOp
            : context.GetText();
        AddIfBuilt(BuildBinary(token, context));
    }

    // the expression a unary + is written before, however many there are: the + is no operator, and the expression is what a rule reads.
    private static VBAParser.ExpressionContext WithoutUnaryPlus(VBAParser.ExpressionContext expression)
    {
        while (expression is VBAParser.UnaryPlusOpContext plus)
        {
            expression = plus.expression();
        }
        return expression;
    }

    // ExitTypeofexpr always wraps its operand in an UnbuiltExpressionTriviaNode with exactly one input
    // (see its own remarks); unwrap that here and pair the operand with the right-hand type expression.
    // A shape mismatch (recovery left either side incomplete) falls back to the same lossless trivia
    // wrapping every other operator guard uses, rather than building a TypeOfIsExpressionNode missing
    // a required operand.
    private SyntaxNode BuildTypeOfIs(VBAParser.RelationalOpContext context)
    {
        if (CurrentBuilder.PeekLastChildren(2) is not [UnbuiltExpressionTriviaNode { Inputs: [ExpressionNode operand] }, ExpressionNode typeExpression])
        {
            return BuildUnbuiltExpressionTrivia(context, 2);
        }

        CurrentBuilder.PopLastChildren(2);
        return new TypeOfIsExpressionNode(GetCurrentNodeId(), context.GetSourceLocation(_rootUri), operand, typeExpression);
    }

    public override void ExitLogicalNotOp([NotNull] VBAParser.LogicalNotOpContext context)
    {
        if (!IsDeclarationPassExpression)
        {
            return;
        }
        // `Not` is unary — one operand.
        AddIfBuilt(BuildUnary(Tokens.LogicalNotOp, context, OperatorLocationOf(context)));
    }

    public override void ExitLogicalAndOp([NotNull] VBAParser.LogicalAndOpContext context)
    {
        if (!IsDeclarationPassExpression)
        {
            return;
        }
        AddIfBuilt(BuildBinary(Tokens.LogicalAndOp, context));
    }

    public override void ExitLogicalOrOp([NotNull] VBAParser.LogicalOrOpContext context)
    {
        if (!IsDeclarationPassExpression)
        {
            return;
        }
        AddIfBuilt(BuildBinary(Tokens.LogicalOrOp, context));
    }

    public override void ExitLogicalXorOp([NotNull] VBAParser.LogicalXorOpContext context)
    {
        if (!IsDeclarationPassExpression)
        {
            return;
        }
        AddIfBuilt(BuildBinary(Tokens.LogicalXOrOp, context));
    }

    public override void ExitLogicalEqvOp([NotNull] VBAParser.LogicalEqvOpContext context)
    {
        if (!IsDeclarationPassExpression)
        {
            return;
        }
        AddIfBuilt(BuildBinary(Tokens.LogicalEqvOp, context));
    }

    public override void ExitLogicalImpOp([NotNull] VBAParser.LogicalImpOpContext context)
    {
        if (!IsDeclarationPassExpression)
        {
            return;
        }
        AddIfBuilt(BuildBinary(Tokens.LogicalImpOp, context));
    }
    public override void ExitLiteralExpression([NotNull] VBAParser.LiteralExpressionContext context)
    {
        if (!IsDeclarationPassExpression)
        {
            return;
        }

        var location = context.GetSourceLocation(_rootUri);
        if (context.DATELITERAL() is ITerminalNode dateLiteral)
        {
            // a text that cannot be read as a date builds nothing here: the expression it is reports it (ExitEveryRule).
            if (DateLiteral.Read(dateLiteral.Symbol.Text, Clock) is { } date)
            {
                OnExpression(new LiteralExpressionNode(GetCurrentNodeId(), location, date) { Spelling = dateLiteral.Symbol.Text });
            }
        }
        else if (context.STRINGLITERAL() is ITerminalNode stringLiteral)
        {
            // MS-VBAL 3.3.4: a doubled double-quote stands for one U+0022 in the data value. Slicing the
            // delimiters off the token text alone left every embedded quote doubled in the literal's
            // value, which is then what every consumer of the node downstream printed and compared.
            OnExpression(new LiteralExpressionNode(
                GetCurrentNodeId(),
                location,
                VBStringValue.FromLiteralToken(stringLiteral.Symbol.Text)) { Spelling = stringLiteral.Symbol.Text });
        }
    }

    private int _parameterIndex = 0;

    public override void EnterArgList([NotNull] VBAParser.ArgListContext context)
    {
        _parameterIndex = 0;
        _isAfterArgsList = false;
    }
    public override void ExitArgList([NotNull] VBAParser.ArgListContext context)
    {
        _parameterIndex = 0;
        _isAfterArgsList = true;
        // NOTE: do NOT set _isInsideProcedure here. It is already set by OnEnterProcedure for a real
        // Sub/Function/Property body; a Declare or Event has an argList but no body, and setting it
        // here left the flag poisoned (declaration-pass expression capture off) for every module-level
        // declaration between a Declare/Event and the next procedure. This whole flag disappears once
        // the listener also builds statement nodes (TokenSemanticsListener).

        if (_isPropertyWriterMember)
        {
            if (CurrentBuilder.LastChild is ParameterDeclarationNode node
                && node.ParameterKind != ParameterKind.ExplicitByVal)
            {
                // we cannot do this before knowing how many parameters there are,
                // because it's only applicable to the RHS/value parameter (last).
                CurrentBuilder.UpdateLastChild(
                    node with { ParameterKind = ParameterKind.ImplicitByVal, IsByRefIgnored = node.ParameterKind == ParameterKind.ExplicitByRef });
            }
        }
    }
    public override void EnterArg([NotNull] VBAParser.ArgContext context)
        => OnEnterParent();
    public override void ExitArg([NotNull] VBAParser.ArgContext context)
    {
        var isPropertyWriter = _isPropertyWriterMember;
        OnExitParent(builder => builder.BuildParameterDeclaration(context, isPropertyWriter));
        _parameterIndex++;
    }

    public override void ExitStatementLabelDefinition([NotNull] VBAParser.StatementLabelDefinitionContext context)
    {
        string? name = default;
        var labelLocation = context.GetSourceLocation(_rootUri);
        var lineNumberLocation = labelLocation;

        VBAParser.LineNumberLabelContext? numberContext = null;
        if (context.standaloneLineNumberLabel() is { } standalone)
        {
            // `10:` - the colon is part of the label as written.
            numberContext = standalone.lineNumberLabel();
            lineNumberLocation = standalone.GetSourceLocation(_rootUri);
        }
        else if (context.combinedLabels() is { } combined)
        {
            numberContext = combined.lineNumberLabel();
            lineNumberLocation = numberContext.GetSourceLocation(_rootUri);
        }

        var identifierLabel = context.identifierStatementLabel() ?? context.combinedLabels()?.identifierStatementLabel();
        SourceRange? nameRange = null;
        var isBracketed = false;
        if (identifierLabel?.legalLabelIdentifier()?.identifier() is { } labelIdentifier)
        {
            // `Label:` - the colon is part of the label as written, and not of its name; the name of `[Try Again]:` is the one `GoTo [Try Again]` names.
            labelLocation = identifierLabel.GetSourceLocation(_rootUri);
            name = labelIdentifier.Name();
            isBracketed = labelIdentifier.IsBracketed();
            nameRange = labelIdentifier.GetSourceLocation(_rootUri).Range;
        }

        var number = numberContext is null ? null : LineNumber(numberContext);
        if (numberContext is not null)
        {
            // a line number the language has no such thing as (a fraction) is the text it was and still not nothing.
            CurrentBuilder.AddChild(number.HasValue
                ? new LineNumberNode(GetCurrentNodeId(), lineNumberLocation, number.Value)
                : new UnbuiltStatementTriviaNode(GetCurrentNodeId(), lineNumberLocation, numberContext.GetText(), []));
        }
        if (name is not null)
        {
            CurrentBuilder.AddChild(new LineLabelNode(GetCurrentNodeId(), labelLocation, name) { NameRange = nameRange, IsBracketed = isBracketed });
        }

        // lineNumberLabel is `MINUS? numberLiteral`: VBE can prettify &HFFFFFFFF into -1, which is a legal line number, so a sign and the other radixes are read.
        static int? LineNumber(VBAParser.LineNumberLabelContext context)
        {
            var text = context.numberLiteral()?.GetText();
            if (text is null)
            {
                return null;
            }

            long magnitude;
            if (text.StartsWith("&H", StringComparison.OrdinalIgnoreCase))
            {
                text = text[2..].TrimEnd('&');
                if (!long.TryParse(text, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out magnitude))
                {
                    return null;
                }
            }
            else if (text.StartsWith("&O", StringComparison.OrdinalIgnoreCase) || (text.Length > 1 && text[0] == '&' && char.IsDigit(text[1])))
            {
                try
                {
                    magnitude = Convert.ToInt64(text.TrimStart('&').TrimStart('O', 'o').TrimEnd('&'), 8);
                }
                catch (Exception exception) when (exception is FormatException or OverflowException or ArgumentException)
                {
                    return null;
                }
            }
            else if (!long.TryParse(text, out magnitude))
            {
                return null;
            }

            var value = context.MINUS() is null ? magnitude : -magnitude;
            return value is >= int.MinValue and <= int.MaxValue ? (int)value : null;
        }
    }
}
