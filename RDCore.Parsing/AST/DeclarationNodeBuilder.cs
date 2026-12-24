using Antlr4.Runtime.Tree;
using RDCore.Parsing.Syntax;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Directives;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Values.Intrinsic;
using System.Collections.Immutable;
using System.Linq;

namespace RDCore.Parsing.AST;

internal class DeclarationNodeBuilder(Uri rootUri, SyntaxNodeId nodeId) : NodeBuilder(rootUri, nodeId)
{
    public SyntaxNode BuildAttributeDirective(VBAParser.AttributeStmtContext context)
    {
        // the name may be member-qualified (`Attribute Foo.VB_Description = …`).
        var identifiers = (context.attributeName()?.GetText() ?? string.Empty).Split('.');
        var name = identifiers.Length == 1 ? identifiers[0] : identifiers.Last();
        var qualifier = identifiers.Length == 2 ? identifiers[0] : null;

        // read the value straight from the parse tree — the declarations pass does not collect a
        // procedure body's expressions, so a member-level attribute has no child value node.
        var value = string.Join(", ", context.attributeValue().Select(node => node.GetText()));

        return new AttributeDirectiveNode(NodeId, context.GetSourceLocation(_rootUri), name, value, qualifier);
    }
    public SyntaxNode BuildImplementsDirective(VBAParser.ImplementsStmtContext context)
    {
        // `Implements` with no name (half-typed / recovery) leaves no collected child expression.
        var nameExpression = _children.Count > 0 ? _children[0] as ExpressionNode : null;
        return new ImplementsDirectiveNode(NodeId, context.GetSourceLocation(_rootUri), nameExpression);
    }

    public SyntaxNode BuildExternalDeclaration(VBAParser.DeclareStmtContext context)
    {
        var name = context.identifier().Name();
        var kind = context.FUNCTION() is not null ? MemberKind.ExternalFunction : MemberKind.ExternalProcedure;
        var isPtrSafe = context.PTRSAFE() is not null;
        // `Declare Sub Foo Lib` with the string half-typed: recovery inserts a synthetic STRINGLITERAL
        // whose text is "<missing STRINGLITERAL>". That is not a library name.
        // MS-VBAL §5.2.3.5 names "the data value of the <STRING> element": the delimiters are not the library's name, and a doubled quote is one.
        var literals = context.STRINGLITERAL();
        var lib = (literals.Length > 0 ? literals[0].RealText() is { } libText ? VBStringValue.FromLiteralToken(libText).Value : null : null) ?? string.Empty;
        var alias = literals.Length > 1 && literals[1].RealText() is { } aliasText ? VBStringValue.FromLiteralToken(aliasText).Value : null;

        var location = context.GetSourceLocation(_rootUri);
        var modifier = ParseAccessModifier(context.visibility()?.GetText());

        return new ExternalMemberDeclarationNode(
            NodeId, 
            location, 
            [.. _children],
            name, 
            lib, 
            isPtrSafe,
            kind,
            alias,
            modifier,
            context.identifier().TypeHint(),
            context.identifier().SourceRange)
        {
            TypeHintRange = context.identifier().TypeHintRange(),
        };
    }
    public SyntaxNode BuildEventDeclaration(VBAParser.EventStmtContext context)
    {
        var name = context.identifier().Name();
        var modifier = ParseAccessModifier(context.visibility()?.GetText());

        return new MemberDeclarationNode(
            NodeId,
            context.GetSourceLocation(_rootUri),
            [.. _children],
            name,
            MemberKind.Event,
            modifier,
            NameRange: context.identifier().SourceRange);
    }
    public SyntaxNode BuildUserDefinedTypeDeclaration(VBAParser.UdtDeclarationContext context)
    {
        var name = context.untypedIdentifier().Name();
        var modifier = ParseAccessModifier(context.visibility()?.GetText());

        return new MemberDeclarationNode(
            NodeId,
            context.GetSourceLocation(_rootUri),
            [.. _children],
            name,
            MemberKind.UserDefinedType,
            modifier,
            NameRange: context.untypedIdentifier().SourceRange);
    }
    public SyntaxNode BuildUserDefinedTypeMember(
        VBAParser.UdtMemberContext context, VBAParser.ArrayDimContext? arrayDim, ImmutableArray<(ExpressionNode? Lower, ExpressionNode? Upper)> boundExpressions)
    {
        var name = context.Name();
        var children = _children.ToList();
        if (arrayDim is not null)
        {
            children.Add(BuildArrayBounds(arrayDim, children.Count, boundExpressions));
        }

        return new MemberDeclarationNode(
            NodeId,
            context.GetSourceLocation(_rootUri),
            [.. children],
            name,
            MemberKind.UserDefinedTypeField,
            AccessModifier.Implicit,
            NameRange: context.reservedNameMemberDeclaration()?.unrestrictedIdentifier().SourceRange ?? context.untypedNameMemberDeclaration()?.untypedIdentifier().SourceRange);
    }

    public SyntaxNode BuildEnumDeclaration(VBAParser.EnumerationStmtContext context)
    {
        var name = context.identifier().Name();

        var modifier = ParseAccessModifier(context.visibility()?.GetText());
        
        return new MemberDeclarationNode(
            NodeId,
            context.GetSourceLocation(_rootUri),
            [.. _children],
            name,
            MemberKind.Enum,
            modifier,
            NameRange: context.identifier().SourceRange);
    }
    public SyntaxNode BuildParameterDeclaration(VBAParser.ArgContext context, bool isPropertyWriterMember = false, bool isLast = false)
    {
        var name = context.unrestrictedIdentifier().Name();

        var kind = context.BYVAL() is not null ? ParameterKind.ExplicitByVal
            : context.BYREF() is not null ? ParameterKind.ExplicitByRef
                : isPropertyWriterMember && isLast
                    ? ParameterKind.ImplicitByVal
                    : ParameterKind.ImplicitByRef;
        
        return new ParameterDeclarationNode(
                    NodeId,
                    context.GetSourceLocation(_rootUri),
                    name,
                    kind,
                    context.OPTIONAL() is not null,
                    context.PARAMARRAY() is not null,
                    [.. _children],
                    // `Items() As Long`: the parentheses after the name make it an array.
                    context.LPAREN() is not null,
                    context.unrestrictedIdentifier().TypeHint(),
                    NameRange: context.unrestrictedIdentifier().SourceRange)
        {
            OptionalRange = KeywordRange(context, context.OPTIONAL()),
            PassingRange = KeywordRange(context, context.BYVAL() ?? context.BYREF()),
            ParamArrayRange = KeywordRange(context, context.PARAMARRAY()),
            TypeHintRange = context.unrestrictedIdentifier().TypeHintRange(),
        };
    }

    // where a keyword of the rule is written, across the line continuation a keyword of two words can be written with; none when it is not written, or
    // when the parse made it up to recover from an error.
    private static SourceRange? KeywordRange(VBABaseParserRuleContext context, ITerminalNode? keyword)
        => keyword?.Symbol is { TokenIndex: >= 0, Text: { Length: > 0 } text } token ? context.RangeWithin(token, 0, text.Length) : null;

    // a header's parameter list, its ( through its ); none when the header has none, or when its ) is missing.
    private static SourceRange? ParameterListRange(VBAParser.ArgListContext? list)
        => list?.RPAREN()?.Symbol is { TokenIndex: >= 0 } ? list.SourceRange : null;
    public SyntaxNode BuildPropertyGetDeclaration(VBAParser.PropertyGetStmtContext context)
    {
        var name = context.functionName().Name();

        var modifier = ParseAccessModifier(context.visibility()?.GetText());

        return new MemberDeclarationNode(
            NodeId,
            context.GetSourceLocation(_rootUri),
            [.. _children], 
            name,
            MemberKind.PropertyGet,
            modifier,
            IsStatic: context.STATIC() is not null,
            TypeHint: context.functionName().identifier().TypeHint(),
            NameRange: context.functionName().identifier().SourceRange)
        {
            ParameterListRange = ParameterListRange(context.argList()),
            EndRange = KeywordRange(context, context.END_PROPERTY()),
            TypeHintRange = context.functionName().identifier().TypeHintRange(),
        };
    }
    public SyntaxNode BuildPropertyLetDeclaration(VBAParser.PropertyLetStmtContext context)
    {
        var name = context.subroutineName().Name();

        var modifier = ParseAccessModifier(context.visibility()?.GetText());

        return new MemberDeclarationNode(
            NodeId,
            context.GetSourceLocation(_rootUri),
            [.. _children],
            name,
            MemberKind.PropertyLet,
            modifier,
            IsStatic: context.STATIC() is not null,
            NameRange: context.subroutineName().identifier().SourceRange)
        {
            ParameterListRange = ParameterListRange(context.argList()),
            EndRange = KeywordRange(context, context.END_PROPERTY()),
        };
    }
    public SyntaxNode BuildPropertySetDeclaration(VBAParser.PropertySetStmtContext context)
    {
        var name = context.subroutineName().Name();

        var modifier = ParseAccessModifier(context.visibility()?.GetText());

        return new MemberDeclarationNode(
            NodeId,
            context.GetSourceLocation(_rootUri),
            [.. _children],
            name,
            MemberKind.PropertySet,
            modifier,
            IsStatic: context.STATIC() is not null,
            NameRange: context.subroutineName().identifier().SourceRange)
        {
            ParameterListRange = ParameterListRange(context.argList()),
            EndRange = KeywordRange(context, context.END_PROPERTY()),
        };
    }
    public SyntaxNode BuildProcedureDeclaration(VBAParser.SubStmtContext context)
    {
        var name = context.subroutineName().Name();

        var modifier = ParseAccessModifier(context.visibility()?.GetText());

        return new MemberDeclarationNode(
            NodeId,
            context.GetSourceLocation(_rootUri),
            [.. _children],
            name,
            MemberKind.Procedure,
            modifier,
            IsStatic: context.STATIC() is not null,
            NameRange: context.subroutineName().identifier().SourceRange)
        {
            ParameterListRange = ParameterListRange(context.argList()),
            EndRange = KeywordRange(context, context.END_SUB()),
        };
    }
    public SyntaxNode BuildFunctionDeclaration(VBAParser.FunctionStmtContext context)
    {
        var name = context.functionName().Name();

        var modifier = ParseAccessModifier(context.visibility()?.GetText());

        return new MemberDeclarationNode(
            NodeId,
            context.GetSourceLocation(_rootUri),
            [.. _children],
            name,
            MemberKind.Function,
            modifier,
            IsStatic: context.STATIC() is not null,
            TypeHint: context.functionName().identifier().TypeHint(),
            NameRange: context.functionName().identifier().SourceRange)
        {
            ParameterListRange = ParameterListRange(context.argList()),
            EndRange = KeywordRange(context, context.END_FUNCTION()),
            TypeHintRange = context.functionName().identifier().TypeHintRange(),
        };
    }

    /// <param name="boundExpressions">
    /// The array-dim bounds as expressions, one pair per dimension, which only the listener can walk a subtree into; empty
    /// when the declaration has none.
    /// </param>
    /// <param name="location">Where the declaration is written, which for the first variable of a statement begins with the keywords in front of it.</param>
    public SyntaxNode BuildVariableDeclaration(
        VBAParser.VariableSubStmtContext context, AccessModifier modifier, bool isStatic, SourceLocation location,
        ImmutableArray<(ExpressionNode? Lower, ExpressionNode? Upper)> boundExpressions = default)
    {
        // the name can be an IDENTIFIER, a keyword (`Dim Name As String`) or a bracketed foreign
        // name — take the text the way the member builders do, not IDENTIFIER().Symbol.
        var typeHint = context.identifier().TypeHint();
        var name = context.identifier().Name();

        var isWithEvents = context.WITHEVENTS() is not null;

        // the declarations pass does not collect a procedure body's expressions, so the array-dim
        // bounds are read straight from the parse tree (as `BuildAttributeDirective` reads its value).
        var children = _children.ToList();
        if (context.arrayDim() is { } arrayDim)
        {
            children.Add(BuildArrayBounds(arrayDim, children.Count, boundExpressions));
        }

        return new VariableDeclarationNode(
            NodeId,
            location,
            name,
            [.. children],
            modifier,
            typeHint,
            isWithEvents,
            isStatic,
            context.identifier().SourceRange)
        {
            TypeHintRange = context.identifier().TypeHintRange(),
        };
    }

    // MS-VBAL 5.2.3.1.3 Array Dim: `( [ boundsList ] )`. No boundsList -> dynamic array; each
    // dimSpec is `[ constantExpression To ] constantExpression`. Bounds are kept as verbatim text —
    // they may reference `Const`s and an omitted lower bound follows `Option Base`, both resolved
    // by a later semantic pass.
    private ArrayBoundsNode BuildArrayBounds(
        VBAParser.ArrayDimContext context, int childIndex, ImmutableArray<(ExpressionNode? Lower, ExpressionNode? Upper)> expressions)
    {
        var location = context.GetSourceLocation(_rootUri);
        var identity = NodeId.Add(childIndex);

        if (context.boundsList() is not { } boundsList)
        {
            return new ArrayBoundsNode(identity, location, []);
        }

        var bounds = boundsList.dimSpec().Select((spec, index) => new ArrayDimensionBound(
            spec.lowerBound()?.constantExpression()?.GetText()?.Trim(),
            spec.upperBound()?.constantExpression()?.GetText()?.Trim() ?? string.Empty,
            expressions.IsDefault || index >= expressions.Length ? null : expressions[index].Lower,
            expressions.IsDefault || index >= expressions.Length ? null : expressions[index].Upper));

        return new ArrayBoundsNode(identity, location, [.. bounds]);
    }

    /// <param name="location">Where the declaration is written, which for the first target of a statement begins with the <c>ReDim</c> (and <c>Preserve</c>) in front of it.</param>
    public SyntaxNode BuildRedimDeclaration(
        VBAParser.RedimVariableDeclarationContext context, bool isPreserve, ImmutableArray<RedimDimensionNode> bounds,
        ExpressionNode? target, SourceLocation location)
    {
        var (name, typeHint) = RedimTarget(context.expression());

        // ExitAsTypeClause has already put the optional `As` clause node in _children. The bounds were
        // captured by the listener, which is the only thing that can turn a subtree into expression nodes.
        var children = _children.ToList();
        children.Add(new RedimBoundsNode(
            NodeId.Add(children.Count), context.GetSourceLocation(_rootUri), bounds));

        // the target is the expression the array is read from and written back through. A recovered parse can leave the listener with none to
        // capture, and the name is then all there is of it.
        target ??= new SimpleNameExpressionNode(NodeId.Add(children.Count), context.GetSourceLocation(_rootUri), name, typeHint);

        return new RedimDeclarationNode(
            NodeId,
            location,
            target,
            [.. children],
            isPreserve,
            typeHint);
    }

    // the ReDim target is an index expression `lExpression '(' argumentList ')'`; take the callee's name, and the type-declaration character of a simple name.
    private static (string Name, string? TypeHint) RedimTarget(VBAParser.ExpressionContext? expression)
        => Indexed(expression).Callee switch
        {
            VBAParser.SimpleNameExprContext simple => (simple.identifier().Name(), simple.identifier().TypeHint()),
            VBAParser.MemberAccessExprContext member => (member.unrestrictedIdentifier().Name(), member.unrestrictedIdentifier().TypeHint()),
            VBAParser.WithMemberAccessExprContext withMember => (withMember.unrestrictedIdentifier().Name(), withMember.unrestrictedIdentifier().TypeHint()),
            { } other => (other.GetText(), null),
            _ => (expression?.GetText() ?? string.Empty, null),
        };


    // the callee `lExpression` and argument list of an `x(...)` index expression, or (null, null).
    private static (VBAParser.LExpressionContext? Callee, VBAParser.ArgumentListContext? Arguments) Indexed(VBAParser.ExpressionContext? expression)
        => (expression as VBAParser.LExprContext)?.lExpression() switch
        {
            VBAParser.IndexExprContext index => (index.lExpression(), index.argumentList()),
            VBAParser.WhitespaceIndexExprContext index => (index.lExpression(), index.argumentList()),
            _ => (null, null),
        };

    /// <param name="location">Where the declaration is written, which for the first constant of a statement begins with the keywords in front of it.</param>
    public SyntaxNode BuildConstDeclaration(VBAParser.ConstSubStmtContext context, ConstKind kind, AccessModifier modifier, SourceLocation location)
    {
        var typeHint = context.identifier().TypeHint();
        var name = context.identifier().Name();

        return new ConstantDeclarationNode(
            NodeId,
            location,
            name,
            kind,
            [.. _children],
            modifier,
            typeHint,
            context.identifier().SourceRange)
        {
            TypeHintRange = context.identifier().TypeHintRange(),
        };
    }

    public SyntaxNode BuildConditionalExpression(VBAParser.ExpressionContext context)
        => new ConditionalExpressionNode(NodeId, context.GetSourceLocation(_rootUri), [.. _children]);

    // the condition is always the first child collected in this branch's own scope (booleanExpression
    // is visited before the branch's body); a completed ElseIf/Else branch arrives as one already-built
    // child (its own Exit having popped its own scope), never interleaved with the body it followed.
    public SyntaxNode? BuildIfBlock(VBAParser.IfStmtContext context)
    {
        if (_children.Count == 0 || _children[0] is not ExpressionNode condition)
        {
            // a half-typed `If` with no condition (recovery) leaves nothing to anchor the branch on.
            return null;
        }

        var elseIfBlocks = _children.OfType<ElseIfBlockStatementNode>().ToImmutableArray();
        var elseBlock = _children.OfType<ElseBlockStatementNode>().SingleOrDefault();
        var body = _children.Skip(1)
            .Where(child => child is not ElseIfBlockStatementNode && child is not ElseBlockStatementNode)
            .ToImmutableArray();

        return new IfBlockStatementNode(NodeId, context.GetSourceLocation(_rootUri), condition, new StatementBlock(body), elseIfBlocks, elseBlock);
    }

    public SyntaxNode? BuildElseIfBlock(VBAParser.ElseIfBlockContext context)
    {
        if (_children.Count == 0 || _children[0] is not ExpressionNode condition)
        {
            return null;
        }

        var body = _children.Skip(1).ToImmutableArray();
        return new ElseIfBlockStatementNode(NodeId, context.GetClauseLocation(_rootUri), condition, new StatementBlock(body));
    }

    public SyntaxNode BuildElseBlock(VBAParser.ElseBlockContext context)
        => new ElseBlockStatementNode(NodeId, context.GetClauseLocation(_rootUri), new StatementBlock([.. _children]));

    // single-line If's Else branch (MS-VBAL §5.4.2.9) reuses ElseBlockStatementNode — same shape
    // (just a StatementBlock, no condition of its own) as the block If's Else. `labelGoTo` (a bare
    // line-number target's synthesized equivalent) always precedes any real statements, per grammar.
    public SyntaxNode BuildInlineElseBlock(VBABaseParserRuleContext context, GoToStatementNode? labelGoTo)
    {
        var body = labelGoTo is null ? (IEnumerable<SyntaxNode>)_children : [labelGoTo, .. _children];
        return new ElseBlockStatementNode(NodeId, context.GetSourceLocation(_rootUri), new StatementBlock([.. body]));
    }

    public SyntaxNode? BuildInlineIfStatement(VBABaseParserRuleContext context, GoToStatementNode? labelGoTo)
    {
        if (_children.Count == 0 || _children[0] is not ExpressionNode condition)
        {
            // a half-typed single-line `If` with no condition (recovery) leaves nothing to anchor on.
            return null;
        }

        var elseBlock = _children.OfType<ElseBlockStatementNode>().SingleOrDefault();
        var rest = _children.Skip(1).Where(child => child is not ElseBlockStatementNode);
        var thenBody = labelGoTo is null ? rest : new SyntaxNode[] { labelGoTo }.Concat(rest);

        return new InlineIfStatementNode(NodeId, context.GetSourceLocation(_rootUri), condition, new StatementBlock([.. thenBody]), elseBlock?.Body);
    }

    public SyntaxNode? BuildWhileWendStatement(VBAParser.WhileWendStmtContext context)
    {
        if (_children.Count == 0 || _children[0] is not ExpressionNode condition)
        {
            return null;
        }

        var body = _children.Skip(1).ToImmutableArray();
        return new WhileWendStatementNode(NodeId, context.GetSourceLocation(_rootUri), condition, new StatementBlock(body));
    }

    public SyntaxNode? BuildWithStatement(VBAParser.WithStmtContext context)
    {
        if (_children.Count == 0 || _children[0] is not ExpressionNode withExpression)
        {
            return null;
        }

        var body = _children.Skip(1).ToImmutableArray();
        return new WithStatementNode(NodeId, context.GetSourceLocation(_rootUri), withExpression, new StatementBlock(body));
    }

    // the condition, if any, was captured separately (CaptureIsolatedExpression) rather than through
    // this builder's own scope — everything already sitting in _children is body content only.
    public SyntaxNode? BuildDoLoopStatement(VBAParser.DoLoopStmtContext context, ExpressionNode? condition)
    {
        var body = new StatementBlock([.. _children]);

        if (context.expression() is not { } conditionContext)
        {
            // no WHILE/UNTIL at all: a plain `Do...Loop`, infinite unless the body itself exits.
            return new DoLoopStatementNode(NodeId, context.GetSourceLocation(_rootUri), body);
        }
        if (condition is null || context.block() is not { } blockContext)
        {
            // a WHILE/UNTIL token was present but its expression didn't resolve, or the body itself
            // didn't recover (both are ANTLR error-recovery states) — nothing usable to anchor a real
            // Do/Loop node on, but the body may already hold several real statements: wrap the whole
            // loop (source text + already-parsed body) in trivia instead of discarding them outright, as it is written.
            var (written, text) = context.Written(_rootUri);
            return new UnbuiltStatementTriviaNode(NodeId, written, text, body.Children);
        }

        var isUntil = context.UNTIL() is not null;
        var isBottomCondition = conditionContext.Start.TokenIndex > blockContext.Start.TokenIndex;
        var location = context.GetSourceLocation(_rootUri);

        return (isBottomCondition, isUntil) switch
        {
            (false, false) => new DoWhileLoopStatementNode(NodeId, location, condition, body),
            (false, true) => new DoUntilLoopStatementNode(NodeId, location, condition, body),
            (true, false) => new DoLoopWhileStatementNode(NodeId, location, condition, body),
            (true, true) => new DoLoopUntilStatementNode(NodeId, location, condition, body),
        };
    }

    // `assignment` is the control variable's `i = 1` clause, captured as one expression (the grammar
    // refactored `expression EQ expression` into a single `expression` for SLL — see EnterForNextStmt's
    // remarks) — split into Control/Start at its first `=` (ControlAndStart). `step` is
    // already the resolved Step expression (or null: no Step clause, MS-VBAL's implicit default of 1
    // is a runtime concern, not this node's).
    public SyntaxNode? BuildForStatement(VBAParser.ForNextStmtContext context, ExpressionNode? assignment, ExpressionNode? end, ExpressionNode? step, ExpressionNode? next = null)
    {
        if (ControlAndStart(assignment) is not { } assigned || end is null)
        {
            // recovery: the control-variable assignment or the end-value didn't resolve.
            return null;
        }

        var body = new StatementBlock([.. _children]);
        return new ForStatementNode(NodeId, context.GetSourceLocation(_rootUri), assigned.Control, assigned.Start, end, step, body) { NextExpression = next };
    }

    /// <summary>
    /// The control variable of a <c>For</c> and the value it starts at, of the one expression the grammar reads the two as; none when it assigns nothing.
    /// </summary>
    /// <remarks>
    /// The first <c>=</c> is the assignment, and all that is written after it is the value: an operator that binds no tighter than <c>=</c> does has read the
    /// assignment as its left operand (<c>i = a Or b</c> is read as <c>(i = a) Or b</c>), and the value is put back together as <c>a Or b</c>.
    /// </remarks>
    /// <param name="assignment">
    /// The expression written before the <c>To</c>.
    /// </param>
    internal static (ExpressionNode Control, ExpressionNode Start)? ControlAndStart(ExpressionNode? assignment)
    {
        var operations = new List<VBBinaryOperatorExpressionNode>();
        for (var operand = assignment; operand is VBBinaryOperatorExpressionNode operation; operand = operation.Left)
        {
            operations.Add(operation);
        }

        var first = operations.FindLastIndex(operation => operation.Token == Tokens.CompareEqualOp);
        if (first < 0)
        {
            return null;
        }

        var start = operations[first].Right;
        for (var index = first - 1; index >= 0; index--)
        {
            var operation = operations[index];
            var range = new SourceRange(start.SourceLocation.Range.Start, operation.SourceLocation.Range.End);
            start = new VBBinaryOperatorExpressionNode(operation.Token, operation.Identity, new SourceLocation(operation.SourceLocation.Uri, range), start, operation.Right)
            {
                OperatorLocation = operation.OperatorLocation,
            };
        }

        return (operations[first].Left, start);
    }

    public SyntaxNode? BuildForEachStatement(VBAParser.ForEachStmtContext context, ExpressionNode? control, ExpressionNode? collection, ExpressionNode? next = null)
    {
        if (control is null || collection is null)
        {
            return null;
        }

        var body = new StatementBlock([.. _children]);
        return new ForEachStatementNode(NodeId, context.GetSourceLocation(_rootUri), control, collection, body) { NextExpression = next };
    }

    // _children here is purely Case/Case Else blocks, added directly as they're each fully built by
    // their own Exit handler — never body statements (a selectCaseStmt has no statements of its own).
    public SyntaxNode? BuildSelectCaseStatement(VBAParser.SelectCaseStmtContext context, ExpressionNode? controlExpression)
    {
        if (controlExpression is null)
        {
            return null;
        }

        var caseExpressionBlocks = _children.OfType<CaseExpressionStatementNode>().ToImmutableArray();
        var caseElseBlock = _children.OfType<CaseElseClauseStatementNode>().SingleOrDefault();
        return new SelectCaseStatementNode(NodeId, context.GetSourceLocation(_rootUri), controlExpression, caseExpressionBlocks, caseElseBlock);
    }

    public SyntaxNode BuildCaseExpression(VBAParser.CaseClauseContext context, ImmutableArray<CaseRangeClauseNode> rangeClauses)
        => new CaseExpressionStatementNode(NodeId, context.GetClauseLocation(_rootUri), rangeClauses, new StatementBlock([.. _children]));

    public SyntaxNode BuildCaseElseClause(VBAParser.CaseElseClauseContext context)
        => new CaseElseClauseStatementNode(NodeId, context.GetClauseLocation(_rootUri), new StatementBlock([.. _children]));

    public AnnotationTriviaNode BuildAnnotationTriviaNode(VBAParser.AnnotationContext context, SourceLocation location)
        => new(NodeId, location, context.annotationName()?.GetText() ?? string.Empty, [.. _children])
        {
            HasParentheses = context.annotationArgList()?.LPAREN() is not null,
        };

    public SyntaxNode BuildEnumConstDeclaration(VBAParser.EnumerationStmt_ConstantContext context)
    {
        var name = context.identifier().Name();

        var location = context.GetSourceLocation(_rootUri);
        // an enum constant inherits the enclosing Enum's visibility; recovery can leave Parent not
        // pointing at an EnumerationStmt.
        var parent = context.Parent as VBAParser.EnumerationStmtContext;
        var modifier = ParseAccessModifier(parent?.visibility()?.GetText());

        return new ConstantDeclarationNode(
            NodeId,
            location, 
            name, 
            ConstKind.EnumMember,
            [.. _children],
            modifier,
            NameRange: context.identifier().SourceRange);
    }
}
