using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.Values.Abstract;
using System.Collections.Immutable;

namespace RDCore.Runtime.Semantics;

/// <summary>
/// The runtime context a <see cref="RuntimeExpressionEvaluator"/> evaluates an expression against —
/// the runtime analogue of <c>StaticEvaluationContext</c>.
/// </summary>
/// <param name="Scope">
/// The scope a <c>SimpleName</c>, <c>Me</c>, <c>New</c>, or with-relative <c>MemberAccess</c>/
/// <c>DictionaryAccess</c> resolves from — the currently executing procedure's own <c>Uri</c>. Not
/// derived from the current call-stack frame: <c>ICallStackFrame.StaticSymbol</c> carries no scope
/// <c>Uri</c> of its own (it is always anchored to <c>StaticSymbol.GlobalUri</c>), so whatever creates
/// the frame — which already knows the real procedure <c>Uri</c> — is the one place this can come from
/// today, pending the procedure-invocation machinery that would let a frame carry it itself.
/// </param>
/// <param name="EnclosingWithTarget">
/// The innermost enclosing <c>With</c> block's target value (<strong>MS-VBAL §5.6.15</strong>), or
/// <c>null</c> when the expression being evaluated is not inside any <c>With</c> block. A with-relative
/// access (<c>.Member</c>/<c>!Member</c>) resolves against this.
/// </param>
/// <param name="EnclosingWithTargetExpression">
/// The expression the enclosing <c>With</c> block's target was written as, which says how it is declared: an object a
/// <c>With</c> holds is a value, and a value carries the object and nothing of the type its variable was declared as. What
/// a with-relative member is looked up in - a class, or an interface of it (<strong>MS-VBAL §5.3.1.9</strong>) - is decided by that.
/// </param>
/// <param name="ConditionalConstant">
/// The value of the module's own conditional-compilation constant of that name (<strong>MS-VBAL §3.4.1</strong>), or <see langword="null"/> when the module
/// declares none: what a <c>cc-expression</c> that names one is evaluated with, ahead of the project-level constants that the module's own shadow.
/// <see langword="null"/> - the default - states no module: only the project's constants are there.
/// </param>
/// <param name="EnclosingWithBlock">
/// When the enclosing <c>With</c> block's target is a record a variable holds, the block that record is in, as the block found it when it began: the
/// innermost resizable array its expression subscripts, else the record or the array the variable at its root holds. A place named from the block
/// (<c>.Y</c>) is in it, and a <c>Declare</c> is given the place where it is there. <see langword="null"/> outside such a block.
/// </param>
/// <param name="EnclosingWithExpressions">
/// The expressions of the <c>With</c> blocks the expression is written in, outermost first, the innermost block's being
/// <paramref name="EnclosingWithTargetExpression"/>: a block's own expression (<c>.P</c>) is typed in the blocks around it. Default outside a block, and
/// where only the innermost is known.
/// </param>
public readonly record struct RuntimeEvaluationContext(
    Uri Scope, VBTypedValue? EnclosingWithTarget = null, ExpressionNode? EnclosingWithTargetExpression = null,
    Func<string, VBTypedValue?>? ConditionalConstant = null, object? EnclosingWithBlock = null,
    ImmutableArray<ExpressionNode> EnclosingWithExpressions = default);
